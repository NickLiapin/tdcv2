//! One `<gen type="http">` as a column of the run, fetched batch by batch.
//!
//! The rule `http` runs on: the column is cut into batches of `batch=` rows,
//! numbered by the ABSOLUTE row of the run — batch k is rows [k·N, (k+1)·N).
//! Wherever the generator sits — a sequence of its own, a `parent=` child, a
//! `<mix>` case, a field — row i reads answer i, and the service is asked only
//! for the batches somebody reads.
//!
//! The in-memory engine asks for a whole column of rows at once; a reader walking
//! row by row finds the batch already fetched or on the wire. Memory holds a few
//! batches, never the column.
//!
//! `parallel=` is how many batches may be on the wire together. The default, 1,
//! still overlaps the network with the engine's own work: the next batch is
//! requested the moment the current one arrives, while its rows are written.
//!
//! Mirrors `typescript/src/generators/http-column.ts`.

use std::cell::RefCell;
use std::collections::{BTreeMap, VecDeque};
use std::rc::Rc;
use std::thread::JoinHandle;

use crate::engine::{EngineError, EngineResult};
use crate::format::whitespace::Trimmed;
use crate::generators::http::{self, Batch, Failed, OnError};

/// Rows per request when `batch=` is absent — see the TypeScript twin for why.
pub const DEFAULT_BATCH: usize = 10_000;

/// Everything one http generator needs, resolved once per run.
#[derive(Clone, Debug)]
pub struct ColumnSpec {
    /// The column as the reader wrote it — `Hash`, or `Pay.ref` for a field.
    pub sequence: String,
    pub src: String,
    pub in_name: Option<String>,
    pub seed: String,
    pub secret: Option<String>,
    pub on_error: OnError,
    pub timeout_ms: i64,
    pub batch: usize,
    pub parallel: usize,
}

struct InFlight {
    handle: JoinHandle<Result<Vec<String>, Failed>>,
    offset: usize,
    count: usize,
}

pub struct HttpColumn {
    spec: ColumnSpec,
    total: usize,
    batches: usize,
    in_flight: BTreeMap<usize, InFlight>,
    /// Answered batches, oldest first; trimmed to `keep`.
    /// Shared rather than copied: a reader walking a batch row by row asks for it
    /// once per row, and a copy each time made a 10,000-row batch cost 10,000 copies.
    answered: VecDeque<(usize, Rc<Vec<String>>)>,
    keep: usize,
    /// Where answers go when the column is read more than once; `None` otherwise.
    kept: Option<KeptAnswers>,
}

/// Reads the `in=` column at an absolute row.
pub type InputAt<'a> = &'a dyn Fn(usize) -> String;

impl HttpColumn {
    pub fn new(spec: ColumnSpec, total: usize) -> Self {
        // A batch ends where the rows do: nothing past the run is asked for or kept.
        let most = total.max(1);
        let spec = ColumnSpec {
            batch: spec.batch.min(most),
            parallel: spec.parallel.min(most),
            ..spec
        };
        let batches = total.div_ceil(spec.batch);
        // The batch being read, the one before it (a reader may look one row back
        // across the seam) and everything already on the wire.
        let keep = spec.parallel + 2;
        Self {
            spec,
            total,
            batches,
            in_flight: BTreeMap::new(),
            answered: VecDeque::new(),
            keep,
            kept: None,
        }
    }

    /// The answer for one absolute row.
    pub fn value_at(&mut self, row: usize, input_at: InputAt) -> EngineResult<String> {
        let size = self.spec.batch;
        let k = row / size;
        let ahead = self.sequential_ahead(k);
        let values = self.batch(k, Some(k + 1), &ahead, input_at)?;
        Ok(values.get(row - k * size).cloned().unwrap_or_default())
    }

    /// The answers for these absolute rows, in the order given. Only the batches
    /// holding them are requested, in ascending order, each exactly once.
    pub fn values_at(&mut self, rows: &[usize], input_at: InputAt) -> EngineResult<Vec<String>> {
        let size = self.spec.batch;
        let mut needed: Vec<usize> = rows.iter().map(|row| row / size).collect();
        needed.sort_unstable();
        needed.dedup();
        let mut by_batch: BTreeMap<usize, Rc<Vec<String>>> = BTreeMap::new();
        for (i, &k) in needed.iter().enumerate() {
            let next = needed.get(i + 1).copied();
            let end = (i + self.spec.parallel).min(needed.len());
            let ahead: Vec<usize> = needed[(i + 1).min(end)..end].to_vec();
            let values = self.batch(k, next, &ahead, input_at)?;
            by_batch.insert(k, values);
        }
        Ok(rows
            .iter()
            .map(|&row| {
                let k = row / size;
                by_batch
                    .get(&k)
                    .and_then(|values| values.get(row - k * size))
                    .cloned()
                    .unwrap_or_default()
            })
            .collect())
    }

    fn batch(
        &mut self,
        k: usize,
        next: Option<usize>,
        ahead: &[usize],
        input_at: InputAt,
    ) -> EngineResult<Rc<Vec<String>>> {
        if let Some((_, values)) = self.answered.iter().find(|(at, _)| *at == k) {
            return Ok(Rc::clone(values));
        }
        // Answered once already and kept: read back, never asked again.
        if let Some(back) = self.kept.as_mut().and_then(|kept| kept.read(k)) {
            let values = Rc::new(back);
            self.remember(k, Rc::clone(&values));
            return Ok(values);
        }
        // The batch being read always goes out — the limit governs what is sent
        // AHEAD, not what the reader is waiting for.
        self.send(k, true, input_at);
        for &j in ahead {
            self.send(j, false, input_at);
        }
        let Some(flight) = self.in_flight.remove(&k) else {
            return Ok(Rc::new(Vec::new()));
        };
        let values = Rc::new(self.answer(flight)?);
        if let Some(kept) = self.kept.as_mut() {
            kept.write(k, &values)?;
        }
        self.remember(k, Rc::clone(&values));
        if let Some(next) = next.filter(|&n| n < self.batches) {
            self.send(next, false, input_at);
        }
        Ok(values)
    }

    fn sequential_ahead(&self, k: usize) -> Vec<usize> {
        (k + 1..(k + self.spec.parallel).min(self.batches)).collect()
    }

    fn send(&mut self, k: usize, needed: bool, input_at: InputAt) {
        if k >= self.batches
            || self.in_flight.contains_key(&k)
            || self.answered.iter().any(|(at, _)| *at == k)
            || self.kept.as_ref().is_some_and(|kept| kept.has(k))
        {
            return;
        }
        // Never more than `parallel` out at once: a service that is not safe to
        // call concurrently gets exactly one request at a time under the default.
        if !needed && self.in_flight.len() >= self.spec.parallel {
            return;
        }
        let offset = k * self.spec.batch;
        let count = self.spec.batch.min(self.total - offset);
        let inputs: Option<Vec<String>> = self
            .spec
            .in_name
            .as_ref()
            .map(|_| (offset..offset + count).map(input_at).collect());
        let spec = self.spec.clone();
        let total = self.total;
        let handle = std::thread::spawn(move || {
            http::fetch(&Batch {
                src: &spec.src,
                count,
                offset,
                total,
                inputs: inputs.as_deref(),
                seed: Some(&spec.seed),
                on_error: spec.on_error,
                timeout_ms: spec.timeout_ms,
                secret: spec.secret.as_deref(),
            })
        });
        self.in_flight.insert(
            k,
            InFlight {
                handle,
                offset,
                count,
            },
        );
    }

    /// Wait for a batch, naming its rows in a failure when the column has several.
    fn answer(&self, flight: InFlight) -> EngineResult<Vec<String>> {
        let InFlight {
            handle,
            offset,
            count,
        } = flight;
        let result = handle.join().unwrap_or_else(|_| {
            Err(Failed {
                why: "could not be reached (the request thread stopped)".to_string(),
            })
        });
        result.map_err(|failed| {
            let place = if self.batches > 1 {
                format!(" (rows {offset}–{})", offset + count - 1)
            } else {
                String::new()
            };
            EngineError::Invalid(format!(
                "http service for sequence \"{}\" at {}{place} {}",
                self.spec.sequence, self.spec.src, failed.why
            ))
        })
    }

    fn remember(&mut self, k: usize, values: Rc<Vec<String>>) {
        self.answered.push_back((k, values));
        while self.answered.len() > self.keep {
            self.answered.pop_front();
        }
    }
}

/// A positive whole number from `batch=`/`parallel=`, or the default.
fn parse_count(raw: Option<&String>, fallback: usize) -> usize {
    raw.map(|s| s.trimmed())
        .filter(|s| !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit()))
        // Digits only, so what does not fit is past every run.
        .map(|s| s.parse::<usize>().unwrap_or(usize::MAX))
        .filter(|&n| n > 0)
        .unwrap_or(fallback)
}

/// The http columns of one run, one per generator and column, made on first use
/// and kept — so a reader building one row at a time reads the batches the
/// previous row fetched instead of asking again.
#[derive(Default)]
pub struct HttpSession {
    columns: RefCell<BTreeMap<(usize, String), Rc<RefCell<HttpColumn>>>>,
    /// Keep every answer, because the columns of the run are read more than once.
    keep_answers: bool,
}

impl HttpSession {
    /// A session that keeps every answer when `keep_answers` is set.
    pub fn keeping(keep_answers: bool) -> Self {
        Self {
            columns: RefCell::default(),
            keep_answers,
        }
    }

    /// The column for this generator as `sequence` reads it.
    pub fn column(
        &self,
        gen_key: usize,
        sequence: &str,
        attrs: &BTreeMap<String, String>,
        env_seed: &str,
        base_dir: &str,
        total: usize,
    ) -> EngineResult<Rc<RefCell<HttpColumn>>> {
        let key = (gen_key, sequence.to_string());
        if let Some(known) = self.columns.borrow().get(&key) {
            return Ok(Rc::clone(known));
        }
        // Resolved per column and never cached: two sequences may sign with two
        // different secrets, and a config naming an unset variable should say so
        // in terms of the sequence the reader wrote.
        let secret = match attrs
            .get("secret")
            .map(|s| s.trimmed())
            .filter(|s| !s.is_empty())
        {
            None => None,
            Some(spec) => Some(
                http::resolve_secret(spec, std::path::Path::new(base_dir)).map_err(|why| {
                    EngineError::Invalid(format!("http service for sequence \"{sequence}\": {why}"))
                })?,
            ),
        };
        let spec = ColumnSpec {
            sequence: sequence.to_string(),
            src: attrs.get("src").cloned().unwrap_or_default(),
            in_name: attrs
                .get("in")
                .map(|s| s.trimmed().to_string())
                .filter(|s| !s.is_empty()),
            seed: http::seed_for(env_seed, sequence),
            secret,
            on_error: http::on_error(attrs),
            timeout_ms: http::timeout_ms(attrs.get("timeout").map(String::as_str)),
            batch: parse_count(attrs.get("batch"), DEFAULT_BATCH),
            parallel: parse_count(attrs.get("parallel"), 1),
        };
        let mut column = HttpColumn::new(spec, total);
        if self.keep_answers {
            column.kept = Some(KeptAnswers::default());
        }
        let made = Rc::new(RefCell::new(column));
        self.columns.borrow_mut().insert(key, Rc::clone(&made));
        Ok(made)
    }
}

/// Bytes of a column's answers held in memory before the rest go to a file.
const KEPT_IN_MEMORY: usize = 4 * 1024 * 1024;

/// Every answer of a column, for a column read more than once.
///
/// `uniq="true"` on an http column reads every answer to check them, then reads
/// them again to write the rows; and a `Tdc` holds the records and the text, which
/// are two reads. A column holds only its last few batches, and the service must be
/// asked once — a second request costs its time and, from a service that does not
/// answer alike twice, gives rows other than the ones already checked or handed out.
/// So each batch is kept here as it arrives: the first few megabytes in memory, so
/// that a small run needs no file, and the rest on disk. Answers are lines of the
/// reply, so none holds a newline, and one joins them. The file is removed when the
/// column is dropped.
#[derive(Default)]
struct KeptAnswers {
    file: Option<(std::fs::File, std::path::PathBuf)>,
    end: u64,
    held: usize,
    small: BTreeMap<usize, Vec<u8>>,
    place: BTreeMap<usize, (u64, usize)>,
}

impl KeptAnswers {
    fn has(&self, k: usize) -> bool {
        self.small.contains_key(&k) || self.place.contains_key(&k)
    }

    fn write(&mut self, k: usize, values: &[String]) -> EngineResult<()> {
        use std::io::{Seek, SeekFrom, Write};
        if self.has(k) {
            return Ok(());
        }
        let bytes = values.join("\n").into_bytes();
        if self.held + bytes.len() <= KEPT_IN_MEMORY {
            self.held += bytes.len();
            self.small.insert(k, bytes);
            return Ok(());
        }
        if self.file.is_none() {
            let path = std::env::temp_dir().join(format!(
                "tdc-http-{}-{}",
                std::process::id(),
                std::ptr::from_ref(self) as usize
            ));
            let file = std::fs::OpenOptions::new()
                .read(true)
                .write(true)
                .create(true)
                .truncate(true)
                .open(&path)
                .map_err(|e| EngineError::Invalid(format!("cannot keep http answers: {e}")))?;
            // Gone from the folder at once where the system allows an open file to be removed, so a
            // run stopped from outside leaves nothing; where it does not, when this is dropped.
            let _ = std::fs::remove_file(&path);
            self.file = Some((file, path));
        }
        let Some((file, _)) = self.file.as_mut() else {
            return Ok(());
        };
        file.seek(SeekFrom::Start(self.end))
            .and_then(|_| file.write_all(&bytes))
            .map_err(|e| EngineError::Invalid(format!("cannot keep http answers: {e}")))?;
        self.place.insert(k, (self.end, bytes.len()));
        self.end += bytes.len() as u64;
        Ok(())
    }

    fn read(&mut self, k: usize) -> Option<Vec<String>> {
        use std::io::{Read, Seek, SeekFrom};
        if let Some(bytes) = self.small.get(&k) {
            return Some(lines(bytes));
        }
        let (at, length) = *self.place.get(&k)?;
        let (file, _) = self.file.as_mut()?;
        let mut bytes = vec![0u8; length];
        file.seek(SeekFrom::Start(at)).ok()?;
        file.read_exact(&mut bytes).ok()?;
        Some(lines(&bytes))
    }
}

/// The answers of one batch, as they were joined to be kept.
fn lines(bytes: &[u8]) -> Vec<String> {
    String::from_utf8_lossy(bytes)
        .split('\n')
        .map(str::to_string)
        .collect()
}

impl Drop for KeptAnswers {
    fn drop(&mut self) {
        if let Some((_, path)) = self.file.take() {
            let _ = std::fs::remove_file(path);
        }
    }
}

/// Each column an `http` sends as `in=`, and how many of its rows to keep.
///
/// A batch reads `batch=` rows of its input before the line that prints them gets there, and the
/// input column used to draw each of those rows again when it did: the password a service hashed
/// was generated twice. Keeping the batch being written, the ones on the wire and one more is
/// enough for every row to be drawn once.
pub fn input_windows(
    config: &crate::model::config::Config,
    rows: usize,
) -> BTreeMap<String, usize> {
    let mut out: BTreeMap<String, usize> = BTreeMap::new();
    for gen in http_gens(config) {
        let Some(name) = gen
            .attrs
            .get("in")
            .map(|s| s.trimmed())
            .filter(|s| !s.is_empty())
        else {
            continue;
        };
        let window = parse_count(gen.attrs.get("batch"), DEFAULT_BATCH)
            .saturating_mul(parse_count(gen.attrs.get("parallel"), 1).saturating_add(2))
            .min(rows);
        let kept = out.entry(name.to_owned()).or_insert(0);
        *kept = (*kept).max(window);
    }
    out
}

/// Every `<gen type="http">` in the run, wherever it sits — a sequence, a field, a part, an `if=`
/// branch, a `<mix>` or `<switch>` case.
fn http_gens(config: &crate::model::config::Config) -> Vec<&crate::model::config::Gen> {
    use crate::model::config::{Case, CasePart, Gen, Item, Mix, Source, Switch};
    fn gen<'a>(g: &'a Gen, out: &mut Vec<&'a Gen>) {
        if g.gen_type == "http" {
            out.push(g);
        }
    }
    fn case<'a>(c: &'a Case, out: &mut Vec<&'a Gen>) {
        for part in &c.parts {
            match part {
                CasePart::Gen(g) => gen(g, out),
                CasePart::Mix(m) => mix(m, out),
                CasePart::Switch(s) => switch(s, out),
                _ => {}
            }
        }
    }
    fn mix<'a>(m: &'a Mix, out: &mut Vec<&'a Gen>) {
        for c in &m.cases {
            case(c, out);
        }
    }
    fn switch<'a>(s: &'a Switch, out: &mut Vec<&'a Gen>) {
        for entry in &s.entries {
            case(&entry.value, out);
        }
        if let Some(fallback) = &s.fallback {
            case(fallback, out);
        }
    }
    let mut out = Vec::new();
    for spec in &config.sequences {
        match &spec.source {
            Source::Gen(g) => gen(g, &mut out),
            Source::Fields(fields) => fields.iter().for_each(|f| gen(&f.gen, &mut out)),
            Source::Items(items) => {
                for item in items {
                    match item {
                        Item::Field(f) => gen(&f.gen, &mut out),
                        Item::Gen(g) => gen(g, &mut out),
                        _ => {}
                    }
                }
            }
            Source::Branches(branches, _) => branches.iter().for_each(|b| gen(&b.gen, &mut out)),
            Source::Mix(m) => mix(m, &mut out),
            Source::Switch(s) => switch(s, &mut out),
            // A member of a per-row pool is built inside the row's own table, with a session of
            // its own; the run's session has no column of it to fetch.
            Source::Compute(_) | Source::RowPool(_) => {}
        }
    }
    out
}
