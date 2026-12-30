//! Exact percentages and uniqueness at the same time, past the size of memory.
//!
//! The streaming engine can give unique combinations, but only uniform ones: its
//! mixed-radix index spreads rows evenly over the combination space by
//! construction. It can give exact percentages too. It cannot give both, because
//! the arrangement that satisfies one is not free to satisfy the other. The
//! in-memory engine does both by holding the whole table and repairing
//! collisions, which is precisely what stops working at scale.
//!
//! So: build each column with its exact quota the seekable way, then ask whether
//! the tuples happen to be distinct — a question a sort on disk can answer with
//! bounded memory. Usually they are, because a run of a million rows over a
//! space of billions collides by birthday odds, which is to say rarely. Then
//! nothing more is needed and the whole run stays O(1) in memory.
//!
//! When there are collisions there are few of them, so they can be repaired in
//! RAM: gather the colliding rows plus enough neighbours to give them somewhere
//! to move, learn which tuples already exist inside that small value space, and
//! rearrange the pool to avoid them. Only the pool's rows move, and only among
//! the pool's own values, so every column's totals come out exactly as declared.
//! A pool too tight to solve hands the config back to the in-memory engine
//! rather than shipping data that is nearly unique.

use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::Arc;

use super::uniq_pool::{arrange_across_blocks, arrange_each_block, PoolRows};
use super::{external_sort, fingerprint};
use crate::distribution::deck::{self, Deck};
use crate::engine::{invalid, EngineError, EngineResult};
use crate::sequence::uniq;
use crate::sequence::uniq_blocks::RowKey;
use crate::sequence::uniq_redraw::{redraw_repeats, redrawn_cell_at, Redraws, UniqCells};

/// Separates a tuple's columns. Control characters cannot appear in a generated
/// value.
pub const JOIN: char = '\u{1}';

/// The block of the rows that are not in the group at all: they give nothing and take nothing. A
/// control character no generated value can hold, so such a row's tuple is its own as well.
pub const OUTSIDE_BLOCK: &str = "\u{0}";

/// Which rows may trade values with each other.
///
/// A `<switch>` member draws from a different list depending on another column, so a male row's
/// first name is not a value a female row is allowed to hold; without this the repair would keep the
/// tuple unique and stop the record making sense.
pub struct Blocks<'a> {
    pub block_of: &'a dyn Fn(i32) -> String,
    /// What two rows of different blocks must agree on to trade each column; `None` when every value
    /// stays in its block.
    pub each: Option<&'a [Option<RowKey<'a>>]>,
}

/// Separates a key from its row index in a sortable record. NUL sorts below
/// everything.
const SEP: char = '\u{0}';

/// Enough digits for any run: the index is padded so byte order is also numeric
/// order.
const INDEX_WIDTH: usize = 16;

/// The pool repair is quadratic; past this many collisions, the config is
/// pathological.
/// Anything that can answer "is this tuple taken?" — an exact set, or the disk ledger.
pub trait Membership {
    fn has(&mut self, key: &str) -> bool;
}

impl Membership for BTreeSet<String> {
    fn has(&mut self, key: &str) -> bool {
        self.contains(key)
    }
}

impl Membership for HashSet<String> {
    fn has(&mut self, key: &str) -> bool {
        self.contains(key)
    }
}

impl Membership for fingerprint::Ledger {
    fn has(&mut self, key: &str) -> bool {
        fingerprint::Ledger::has(self, key)
    }
}

/// How many colliding rows the bounded repair takes on, for a run of `count`.
///
/// A flat cap was written when the repair was quadratic in its pool. It is not
/// any more, and collisions grow as the SQUARE of the run — so a flat cap
/// doomed every sufficiently large run. A thousandth of the rows keeps the
/// repair pool in tens of megabytes at any size, and the floor keeps small runs
/// as permissive as they were.
fn max_repair_rows_for(count: i32) -> usize {
    (count as usize / 1000).max(20_000)
}

/// How many colliding rows may be drawn again, for a run of `count`.
///
/// A row drawn again ([`uniq_redraw`](crate::sequence::uniq_redraw)) costs a few draws and one
/// number to remember, against the nine rows held as tuples that a rearranged one needs.
fn max_redrawn_rows_for(count: i32) -> usize {
    (count as usize / 50).max(200_000)
}

/// Rows past which the in-memory engine is NOT a fallback: past this it cannot
/// hold the table at all, so falling back fails after a long materialisation
/// rather than fast.
pub const IN_MEMORY_FALLBACK_MAX_ROWS: i32 = 20_000_000;

/// One uniq column: where it lands in the registry, its values, and the weights
/// of its deck.
pub struct Field {
    pub id: String,
    pub values: Vec<String>,
    pub weights: Arc<[u64]>,
}

/// A column of the finished arrangement.
///
/// A whole-run deck for the rows the construction left alone, plus the handful
/// the repair moved. Kept as data rather than as a closure so the stream engine
/// can hold it in its `Column` enum like any other.
#[derive(Clone, Debug)]
pub struct Resolver {
    values: Vec<String>,
    dealt: Deck,
    /// Rows the repair rearranged, and what they hold now.
    overrides: BTreeMap<i32, String>,
}

impl Resolver {
    pub fn value_at(&self, row: i32) -> String {
        if let Some(replaced) = self.overrides.get(&row) {
            return replaced.clone();
        }
        self.values[self.dealt.category_at(row.max(0) as u64)].clone()
    }
}

/// The exact construction collided and the bounded repair could not place every
/// row.
///
/// Its own error rather than a message, because the disk engine catches exactly
/// this and hands the config to the in-memory engine.
pub fn repair_needed(collisions: usize, label: &str) -> EngineError {
    repair_needed_at_least(collisions, label, false)
}

/// The same refusal, with the count named as a FLOOR rather than a total.
///
/// The scan that finds repeats stops as soon as it is past the cap, because
/// nothing it could find afterwards changes the answer. What it gives up is the
/// exact figure, and a number that is quietly 20,001 where the truth is
/// 1,618,803 is worse than no number: it invites someone to widen a column by a
/// little.
pub fn repair_needed_at_least(collisions: usize, label: &str, at_least: bool) -> EngineError {
    let rows = if at_least {
        format!("more than {collisions} rows")
    } else {
        format!("{collisions} row(s)")
    };
    EngineError::Unsupported(format!(
        "uniq {label} is too tight to repair without holding the whole table ({rows} \
         couldn't be placed) — run without mode=\"stream\" so the in-memory engine can arrange it."
    ))
}

/// The part of that sentence that identifies it, wherever it is quoted from.
const REPAIR_NEEDED_MARK: &str = "is too tight to repair without holding the whole table";

/// Whether an error is the repair giving up, and so the signal to fall back.
pub fn is_repair_needed(error: &EngineError) -> bool {
    matches!(error, EngineError::Unsupported(m) if m.contains(REPAIR_NEEDED_MARK))
}

/// A column as the repair sees it: the value it gives a row.
///
/// The quota walk below is one such column, and a stream engine's finished
/// column is another — an env-level `<uniq>` repairs sequences that were built
/// by every other path in the engine, so the repair cannot name their type.
pub type Source<'a> = Box<dyn Fn(i32) -> String + 'a>;

/// The rows the repair moved, and the values they hold now — one per column.
pub type Overrides = BTreeMap<i32, Vec<String>>;

/// How a uniq group was settled, by row.
#[derive(Debug, Default)]
pub struct Arrangement {
    /// The attempt whose draws the free cells of a row hold.
    pub drawn: HashMap<usize, usize>,
    /// The values of a row that traded; they stand over what it drew.
    pub moved: Overrides,
}

/// Build the uniq columns with exact shares, and make sure the tuples really are
/// distinct.
pub fn arrange(
    fields: &[Field],
    count: i32,
    seed: &str,
    label: &str,
    tmp_dir: &Path,
    on_progress: crate::engine::Watch<'_>,
) -> EngineResult<Vec<(String, Resolver)>> {
    // Whole-run, as every column of a uniq is dealt (see `deck_for_whole_run`): each share
    // exact over the run, the same columns the in-memory engine builds.
    let mut decks: Vec<Deck> = Vec::with_capacity(fields.len());
    for field in fields {
        decks.push(deck::deck_for_whole_run(
            count.max(0) as usize,
            &field.weights,
            seed,
            &field.id,
        )?);
    }

    let as_usize: Vec<Vec<usize>> = decks
        .iter()
        .map(|d| d.shape.q.iter().map(|&v| v as usize).collect())
        .collect();
    let upper = uniq::upper_bound(&as_usize);
    if count as usize > upper {
        return invalid(&format!(
            "uniq {label} is infeasible — its data supports at most {upper} distinct rows, but \
             {count} were requested. Widen a column's values or lower count."
        ));
    }

    let mut resolvers: Vec<Resolver> = Vec::with_capacity(fields.len());
    for (field, dealt) in fields.iter().zip(decks) {
        resolvers.push(Resolver {
            values: field.values.clone(),
            dealt,
            overrides: BTreeMap::new(),
        });
    }

    // If any column uses each of its values at most once, the tuple is unique by
    // that column alone. Worth checking: it turns the whole verification pass
    // into an inspection of a handful of integers, and a serial-number column
    // makes it true.
    if as_usize.iter().any(|c| c.iter().all(|v| *v <= 1)) {
        return Ok(named(fields, resolvers));
    }

    let overrides = {
        let sources: Vec<Source<'_>> = resolvers
            .iter()
            .map(|r| Box::new(move |row: i32| r.value_at(row)) as Source<'_>)
            .collect();
        repair(&sources, count, label, tmp_dir, None, on_progress, None)?.moved
    };
    for (row, values) in &overrides {
        for (j, resolver) in resolvers.iter_mut().enumerate() {
            resolver.overrides.insert(*row, values[j].clone());
        }
    }
    Ok(named(fields, resolvers))
}

fn named(fields: &[Field], resolvers: Vec<Resolver>) -> Vec<(String, Resolver)> {
    fields.iter().map(|f| f.id.clone()).zip(resolvers).collect()
}

/// Verify, and repair what the construction left colliding.
///
/// The repair moves a small pool of rows and nothing else. That is what keeps
/// the percentages exact: a value only ever changes hands between two rows of
/// the pool, so every column ends the pass with the multiset it started with.
///
/// `blocks` names which rows may trade values with each other. `None` means one
/// block holding everything, which is the ordinary case. `cells` are the cells of
/// the columns, by row, when some may be drawn again; then only the others move.
pub fn repair(
    sources: &[Source<'_>],
    count: i32,
    label: &str,
    tmp_dir: &Path,
    blocks: Option<&Blocks<'_>>,
    on_progress: crate::engine::Watch<'_>,
    cells: Option<&dyn UniqCells>,
) -> EngineResult<Arrangement> {
    repair_with_buckets(
        sources,
        count,
        label,
        tmp_dir,
        blocks,
        on_progress,
        cells,
        0,
    )
}

/// The same, with the pile count named instead of worked out from `count`.
///
/// `0` means work it out, which is what every production caller passes. A test names it, because
/// otherwise the fingerprint carrier is unreachable below a MILLION rows — and that left the whole
/// on-disk duplicate hunt, the part engine 3 leans on for exactly the runs nobody can hold in
/// memory, with no test at all in this port. The reference has carried the same knob for the same
/// reason since the carrier was written.
#[allow(clippy::too_many_arguments)]
pub fn repair_with_buckets(
    sources: &[Source<'_>],
    count: i32,
    label: &str,
    tmp_dir: &Path,
    blocks: Option<&Blocks<'_>>,
    on_progress: crate::engine::Watch<'_>,
    cells: Option<&dyn UniqCells>,
    fingerprint_buckets: usize,
) -> EngineResult<Arrangement> {
    // How the duplicates are hunted: by fingerprint on a large run, by tuple
    // text on a small one. The carrier is all that differs — the rows found are
    // the same either way, because a matching fingerprint is verified against
    // the true tuples before it is believed.
    let mut report = RepairReport::new(on_progress);
    let cap = max_repair_rows_for(count);
    let drawn_cap = cells.map_or(cap, |_| max_redrawn_rows_for(count));
    let scan = fingerprint_scan(
        sources,
        count,
        tmp_dir,
        on_progress,
        &mut report,
        fingerprint_buckets,
        drawn_cap,
    )?;

    let mut repeated: Vec<usize> = Vec::new();
    match &scan {
        Some(found) => repeated.extend(found.excess.iter().map(|row| *row as usize)),
        None => {
            // Keep the first row of every colliding group; the rest have to move.
            for group in duplicate_groups(sources, count, tmp_dir)? {
                repeated.extend(group.into_iter().skip(1).map(|row| row as usize));
            }
        }
    }

    if repeated.is_empty() {
        return Ok(Arrangement::default());
    }
    if repeated.len() > drawn_cap {
        // The fingerprint path stops counting once it is past the cap, so its
        // figure is a floor. Said as a floor; everywhere else it is exact.
        let partial = scan.as_ref().is_some_and(|found| found.partial);
        let named = if partial { drawn_cap } else { repeated.len() };
        return Err(repair_needed_at_least(named, label, partial));
    }
    repeated.sort_unstable();

    // A row with a cell that may be drawn again needs no other row: its record is asked for until
    // it is new, which is told by the records as they were drawn — the fingerprints on a large run.
    let Redraws { drawn, left, tight } = match cells {
        None => Redraws {
            left: repeated,
            ..Redraws::default()
        },
        Some(cells) => {
            let mut records: Option<Box<dyn Membership>> = None;
            redraw_repeats(&repeated, sources.len(), cells, |key| {
                let records = match &mut records {
                    Some(records) => records,
                    none => none.insert(match &scan {
                        Some(found) => Box::new(found.ledger(HashSet::new())?),
                        None => Box::new(
                            (0..count)
                                .map(|row| key_at(sources, row))
                                .collect::<HashSet<String>>(),
                        ),
                    }),
                };
                Ok(records.has(key))
            })?
        }
    };
    if tight || left.len() > cap {
        return Err(repair_needed(left.len(), label));
    }
    if left.is_empty() {
        report.finish();
        let moved = Overrides::new();
        return Ok(Arrangement { drawn, moved });
    }
    let excess: Vec<i32> = left.into_iter().map(|row| row as i32).collect();

    // The columns with those cells drawn again. Each of them was drawn once already, to be compared,
    // so there is no failure left to meet here.
    let again = |m: usize, row: i32| {
        let cell = redrawn_cell_at(cells?, m, &drawn, row as usize);
        cell.ok().flatten().map(|cell| cell.value)
    };
    let again = &again;
    let settled: Vec<Source<'_>> = sources
        .iter()
        .enumerate()
        .map(|(m, source)| {
            Box::new(move |row: i32| again(m, row).unwrap_or_else(|| source(row))) as Source<'_>
        })
        .collect();
    let run = Run {
        sources: &settled,
        count,
        drawn: &drawn,
        blocks,
        scan: &scan,
    };

    // The colliding rows on their own often lack the variety to move — a lone
    // duplicate can only re-form the tuple it already has. So the pool takes in
    // donor rows sampled across the run, which gives the arrangement room
    // without letting any value leave the pool.
    let donor_target = ((count as usize).saturating_sub(excess.len())).min(8 * excess.len() + 24);
    let mut in_pool: BTreeSet<i32> = excess.iter().copied().collect();
    match blocks {
        _ if donor_target == 0 => {}
        None => {
            let stride = (count as usize / donor_target).max(1) as i32;
            let mut i = 0i32;
            while i < count && in_pool.len() - excess.len() < donor_target {
                in_pool.insert(i);
                i += stride;
            }
        }
        Some(Blocks { block_of, .. }) => {
            // Donors have to come from the row's OWN block, or they arrive
            // holding values it is not allowed to take. Wanted per block, in
            // proportion to how many of its rows have to move.
            let mut wanted: BTreeMap<String, usize> = BTreeMap::new();
            for row in &excess {
                *wanted.entry(block_of(*row)).or_insert(0) += 8;
            }
            for left in wanted.values_mut() {
                *left += 24;
            }
            let stride = (count as usize / donor_target.max(1)).max(1) as i32;
            let mut i = 0i32;
            while i < count {
                if !in_pool.contains(&i) {
                    if let Some(left) = wanted.get_mut(&block_of(i)) {
                        if *left > 0 {
                            *left -= 1;
                            in_pool.insert(i);
                        }
                    }
                }
                i += stride;
            }
        }
    }

    let mut moved = run.settle(&in_pool, None, &mut report)?;
    if let (None, Some(Blocks { block_of, each })) = (&moved, blocks) {
        if each.is_some() {
            // The rows of a block have nothing left to trade, and a column may ask less than the
            // block does: its value may come from any row of its class. Every row is looked at when
            // the even walk does not meet enough of them: the children of one parent value can be a
            // few rows of thousands.
            let stride = (count as usize / donor_target.max(1)).max(1);
            let outside: Vec<i32> = (0..stride)
                .flat_map(|first| (first..count as usize).step_by(stride))
                .map(|i| i as i32)
                .filter(|i| !in_pool.contains(i) && block_of(*i) != OUTSIDE_BLOCK)
                .take(donor_target)
                .collect();
            in_pool.extend(outside);
            moved = run.settle(&in_pool, *each, &mut report)?;
        }
    }
    let Some(moved) = moved else {
        return Err(repair_needed(excess.len(), label));
    };
    report.finish();
    drop(settled);
    Ok(Arrangement { drawn, moved })
}

/// A run whose last repeats are to trade values.
struct Run<'a, 's> {
    /// The columns, the cells drawn again in their places.
    sources: &'a [Source<'s>],
    count: i32,
    /// The rows some cell of which was drawn again.
    drawn: &'a HashMap<usize, usize>,
    blocks: Option<&'a Blocks<'a>>,
    scan: &'a Option<FingerprintScan>,
}

impl Run<'_, '_> {
    /// The new values of the pool's rows, or `None` when no arrangement was found: block by block,
    /// or across them when `each` says how far a column may go.
    fn settle(
        &self,
        in_pool: &BTreeSet<i32>,
        each: Option<&[Option<RowKey<'_>>]>,
        report: &mut RepairReport<'_>,
    ) -> EngineResult<Option<Overrides>> {
        let rows: Vec<usize> = in_pool.iter().map(|row| *row as usize).collect();
        report.step(rows.len());
        let pool_columns: Vec<Vec<String>> = self
            .sources
            .iter()
            .map(|source| in_pool.iter().map(|row| source(*row)).collect())
            .collect();

        // "Is this tuple taken?" — answered one of two ways.
        //
        // Large run: no structure at all. The sorted fingerprint piles on disk ARE
        // the ledger, and a query is a binary search. Small run: derive every row's
        // tuple once more and hold the ones inside the pool's value space in an
        // exact set, exactly as before.
        let mut taken: Box<dyn Membership> = match self.scan {
            Some(found) => {
                // A row drawn again left the record its fingerprint was taken of, and holds another.
                let moving = rows.iter().chain(self.drawn.keys()).copied().collect();
                let elsewhere = self.drawn.keys().map(|row| *row as i32);
                Box::new(Redrawn {
                    ledger: found.ledger(moving)?,
                    again: elsewhere
                        .filter(|row| !in_pool.contains(row))
                        .map(|row| key_at(self.sources, row))
                        .collect(),
                })
            }
            None => Box::new(taken_outside(
                self.sources,
                self.count,
                in_pool,
                &pool_columns,
            )),
        };
        let pool = PoolRows {
            rows: &rows,
            block_of: self.blocks.map(|blocks| blocks.block_of),
        };
        let arranged = match each {
            None => arrange_each_block(&pool_columns, &pool, taken.as_mut(), report),
            Some(each) => arrange_across_blocks(&pool_columns, &pool, each, taken.as_mut(), report),
        };
        Ok(arranged.map(|columns| {
            let record = |m: usize| columns.iter().map(|column| column[m].clone()).collect();
            in_pool
                .iter()
                .enumerate()
                .map(|(m, row)| (*row, record(m)))
                .collect()
        }))
    }
}

/// The records of a large run once some rows were drawn again: the fingerprints of the others, and
/// what those rows hold now.
struct Redrawn {
    ledger: fingerprint::Ledger,
    again: HashSet<String>,
}

impl Membership for Redrawn {
    fn has(&mut self, key: &str) -> bool {
        self.again.contains(key) || self.ledger.has(key)
    }
}

/// The record of one row, as the text it is compared by.
fn key_at(sources: &[Source<'_>], row: i32) -> String {
    let mut key = String::new();
    for (j, source) in sources.iter().enumerate() {
        if j > 0 {
            key.push(JOIN);
        }
        key.push_str(&source(row));
    }
    key
}

/// The records of the rows outside the pool that the pool's own values could make, held exactly.
fn taken_outside(
    sources: &[Source<'_>],
    count: i32,
    in_pool: &BTreeSet<i32>,
    pool_columns: &[Vec<String>],
) -> BTreeSet<String> {
    let pool_space: Vec<BTreeSet<&String>> = pool_columns
        .iter()
        .map(|column| column.iter().collect())
        .collect();
    let mut exact: BTreeSet<String> = BTreeSet::new();
    for i in (0..count).filter(|i| !in_pool.contains(i)) {
        let mut key = String::new();
        let mut in_space = true;
        for (j, source) in sources.iter().enumerate() {
            let value = source(i);
            if !pool_space[j].contains(&value) {
                in_space = false;
                break;
            }
            if j > 0 {
                key.push(JOIN);
            }
            key.push_str(&value);
        }
        if in_space {
            exact.insert(key);
        }
    }
    exact
}

/// The groups of rows whose tuples are identical, in bounded memory.
///
/// Sorting is what makes this affordable: equal keys end up adjacent, so the
/// scan holds one group rather than a set of every tuple seen. The row index is
/// padded to a fixed width and appended after a NUL, which makes plain byte
/// order the same as ordering by key and then by row — no record has to be
/// parsed to be compared.
/// What the fingerprint hunt produced: the sorted piles, their home, the rows.
struct FingerprintScan {
    sorted_paths: Vec<PathBuf>,
    directory: PathBuf,
    excess: Vec<i32>,
    /// True when the verify stopped at the cap, so `excess` is a floor.
    partial: bool,
}

impl FingerprintScan {
    /// The records of the run but for the rows `moving`.
    fn ledger(&self, moving: HashSet<usize>) -> EngineResult<fingerprint::Ledger> {
        fingerprint::Ledger::open(&self.sorted_paths, moving)
            .map_err(|e| EngineError::Unsupported(format!("uniq fingerprint ledger: {e}")))
    }
}

/// The piles are the ledger the arrangement asks, so they go when it is done, however it ended.
impl Drop for FingerprintScan {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.directory);
    }
}

/// Hunt duplicates by fingerprint, or return None to leave the text path in charge.
///
/// Every row's tuple is hashed into a 13-byte record routed straight to its
/// pile; each pile is sorted as raw bytes; groups sharing a hash are
/// CANDIDATES. Verification then recomputes the true tuples for those few rows,
/// so a 64-bit collision costs one recomputation and never a false duplicate —
/// the rows returned are exactly the ones the text sort would name.
fn fingerprint_scan(
    sources: &[Source<'_>],
    count: i32,
    tmp_dir: &Path,
    on_progress: crate::engine::Watch<'_>,
    report: &mut RepairReport<'_>,
    buckets_named: usize,
    // Past this many repeats the caller refuses whatever the exact figure is, so the verify is told
    // where the answer stops mattering.
    stop_after: usize,
) -> EngineResult<Option<FingerprintScan>> {
    let cores = std::thread::available_parallelism()
        .map(std::num::NonZeroUsize::get)
        .unwrap_or(1);
    let buckets = if buckets_named > 0 {
        buckets_named
    } else {
        fingerprint::bucket_count_for(count as u64, cores)
    };
    if buckets < 2 {
        return Ok(None);
    }

    let directory = fingerprint::new_dir(tmp_dir, "tdc-fp")
        .map_err(|e| EngineError::Unsupported(format!("uniq fingerprint dir: {e}")))?;

    let join = JOIN.to_string();
    let functions: Vec<Box<dyn Fn(usize) -> String + '_>> = sources
        .iter()
        .map(|source| {
            Box::new(move |row: usize| source(row as i32)) as Box<dyn Fn(usize) -> String>
        })
        .collect();

    let raw_paths = fingerprint::write_piles(
        &functions,
        0,
        count as usize,
        &directory,
        "raw",
        buckets,
        &join,
        on_progress,
    )
    .map_err(|e| EngineError::Unsupported(format!("uniq fingerprint scan: {e}")))?;

    let mut sorted_paths = Vec::with_capacity(buckets);
    let mut candidates: Vec<Vec<usize>> = Vec::new();
    for (b, raw) in raw_paths.iter().enumerate() {
        if let Some(report) = on_progress {
            report("uniq-sort", b, buckets);
        }
        let out = directory.join(format!("sorted-{b}"));
        fingerprint::sort_files(std::slice::from_ref(raw), &out, &directory)
            .map_err(|e| EngineError::Unsupported(format!("uniq fingerprint sort: {e}")))?;
        let _ = std::fs::remove_file(raw);
        candidates.extend(
            fingerprint::candidate_groups(&out)
                .map_err(|e| EngineError::Unsupported(format!("uniq candidates: {e}")))?,
        );
        sorted_paths.push(out);
    }

    let excess = verify(sources, &candidates, report, stop_after);
    let partial = excess.len() > stop_after;
    Ok(Some(FingerprintScan {
        sorted_paths,
        directory,
        excess,
        partial,
    }))
}

/// One rising scale for the whole `uniq-repair` phase.
///
/// The repair is several steps with different units: candidate groups to check
/// here, pool rows to prepare there, then a deal repeated per sweep. Reported
/// straight, each step would restart the counter at zero, and a bar drawn from
/// the phase would jump backwards every time one ended — which reads as a bug,
/// not as progress.
///
/// So the steps are added up. Each declares its size, the phase's total grows to
/// hold it, and `done` only ever rises. The total is not known in advance and is
/// not meant to be: it is what has been taken on so far.
pub(crate) struct RepairReport<'a> {
    on_progress: crate::engine::Watch<'a>,
    base: usize,
    size: usize,
}

impl<'a> RepairReport<'a> {
    pub(crate) fn new(on_progress: crate::engine::Watch<'a>) -> Self {
        Self {
            on_progress,
            base: 0,
            size: 0,
        }
    }

    fn emit(&self, done: usize) {
        if let Some(report) = self.on_progress {
            report("uniq-repair", done, self.base + self.size);
        }
    }

    /// Take on a step of `next` units. Ends the previous one.
    pub(crate) fn step(&mut self, next: usize) {
        self.base += self.size;
        self.size = next;
        self.emit(self.base);
    }

    /// `done` units into the current step.
    pub(crate) fn at(&self, done: usize) {
        self.emit(self.base + done);
    }

    /// Close the phase full, so a watcher sees it end rather than stall.
    pub(crate) fn finish(&self) {
        self.emit(self.base + self.size);
    }
}

/// Keep only the rows whose tuples GENUINELY repeat, lowest row of each group spared.
/// Verification on its own, so a caller can hand it candidate groups of its own making.
///
/// At test sizes a real 64-bit collision never happens, so the only way to prove this step does
/// anything is to forge one: rows whose tuples DIFFER, handed over as if their hashes had matched.
/// Nothing may come back. The reference exports its own for the same reason.
pub fn verify_candidates(sources: &[Source<'_>], candidates: &[Vec<usize>]) -> Vec<i32> {
    let mut report = RepairReport::new(None);
    verify(sources, candidates, &mut report, usize::MAX)
}

fn verify(
    sources: &[Source<'_>],
    candidates: &[Vec<usize>],
    report: &mut RepairReport<'_>,
    stop_after: usize,
) -> Vec<i32> {
    let mut excess: Vec<i32> = Vec::new();
    report.step(candidates.len());
    // Reported, because this is where a large run goes quiet: every candidate group costs a
    // tuple recomputed per row to tell a real duplicate from a hash collision, and there can be
    // a hundred thousand of them — tens of seconds saying nothing.
    let report_every = (candidates.len() / 200).max(1);
    for (done, group) in candidates.iter().enumerate() {
        if done % report_every == 0 {
            report.at(done);
        }
        let mut by_key: BTreeMap<String, Vec<i32>> = BTreeMap::new();
        for row in group {
            let key = key_at(sources, *row as i32);
            by_key.entry(key).or_default().push(*row as i32);
        }
        for (_, mut rows) in by_key {
            if rows.len() < 2 {
                continue; // a hash collision, not a duplicate
            }
            rows.sort_unstable();
            excess.extend(rows.into_iter().skip(1));
        }
        // Past the cap the run falls back to the in-memory engine whatever the
        // exact figure is, and finding it out costs a tuple recomputed per row for
        // every remaining group. On a config that misses the cap by two orders of
        // magnitude — 1,618,803 rows against 20,000 — the reference measured
        // 6.79 s to finish counting against 0.08 s to stop here.
        if excess.len() > stop_after {
            break;
        }
    }
    excess.sort_unstable();
    excess
}

fn duplicate_groups(
    sources: &[Source<'_>],
    count: i32,
    tmp_dir: &Path,
) -> EngineResult<Vec<Vec<i32>>> {
    let records = (0..count).map(|i| {
        let mut key = key_at(sources, i);
        key.push(SEP);
        key.push_str(&format!("{i:0>INDEX_WIDTH$}"));
        key
    });

    let mut sorted = external_sort::sort(records, 0, tmp_dir)?;
    let mut groups: Vec<Vec<i32>> = Vec::new();
    let mut current: Option<String> = None;
    let mut group: Vec<i32> = Vec::new();

    while let Some(record) = sorted.take()? {
        let Some(split) = record.rfind(SEP) else {
            return invalid("engine 3: a sorted uniq record lost its separator");
        };
        let key = record[..split].to_string();
        // The index is zero-padded so byte order is numeric order; leading zeros
        // parse without help.
        let Ok(index) = record[split + 1..].parse::<i32>() else {
            return invalid("engine 3: a sorted uniq record has no row index");
        };
        push_group(&mut groups, &mut group, &mut current, Some(key), index);
    }

    if group.len() >= 2 {
        groups.push(group);
    }
    Ok(groups)
}

fn push_group(
    groups: &mut Vec<Vec<i32>>,
    group: &mut Vec<i32>,
    current: &mut Option<String>,
    key: Option<String>,
    index: i32,
) {
    if current.as_deref() != key.as_deref() {
        if group.len() >= 2 {
            groups.push(std::mem::take(group));
        }
        group.clear();
        *current = key;
    }
    group.push(index);
}

#[cfg(test)]
mod tests {
    use super::RepairReport;
    use std::cell::RefCell;

    /// The scale itself, tested where it is written: a new step lifts the floor
    /// instead of resetting it, and the phase closes full.
    #[test]
    fn a_new_step_lifts_the_floor_instead_of_resetting_it() {
        let seen: RefCell<Vec<(String, usize, usize)>> = RefCell::new(Vec::new());
        let hook = |phase: &str, done: usize, total: usize| {
            seen.borrow_mut().push((phase.to_string(), done, total));
        };
        let mut report = RepairReport::new(Some(&hook));

        report.step(3);
        report.at(1);
        report.at(2);
        report.step(5);
        report.at(1);
        report.finish();

        let got: Vec<(usize, usize)> = seen.borrow().iter().map(|t| (t.1, t.2)).collect();
        assert_eq!(
            got,
            vec![
                (0, 3), // three units taken on
                (1, 3),
                (2, 3),
                (3, 8), // the first step is behind us, five more taken on
                (4, 8),
                (8, 8), // closed full
            ]
        );
        assert!(seen.borrow().iter().all(|t| t.0 == "uniq-repair"));
    }

    #[test]
    fn no_listener_no_work() {
        let mut report = RepairReport::new(None);
        report.step(2);
        report.at(1);
        report.finish();
    }
}
