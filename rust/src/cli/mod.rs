//! `tdcv2` — the command line.
//!
//! The library is the recommended way to embed TDC; this exists so that a `.tdc`
//! file can be run without writing a program around it, and so that a Rust user
//! never needs another language's toolchain to do it. The surface deliberately
//! matches the TypeScript, C#, Java and Python CLIs flag for flag: the same
//! config run through any of them must behave the same way, including its exit
//! codes. `fixtures/cross-language/cli.json` is where that is written down.
//!
//! Exit codes: 0 fine, 1 the run failed (an invalid config), 2 the command line
//! itself was wrong.
//!
//! Everything is written through the two writers passed in rather than through
//! `println!`, so the whole CLI can be driven by a test without spawning a
//! process.

pub mod args;
pub mod examples_generated;
pub mod init;
pub mod pack;
pub mod pack_picker;

use std::io::Write;

use crate::errors::{render, Diagnostic, Severity};
use crate::tdc::{Options, Tdc, TdcError};

pub const VERSION: &str = env!("CARGO_PKG_VERSION");

const HELP: &str = r#"tdcv2 — The Data Constructor

Usage:
  tdcv2 <input.tdc> [options]       Generate data from a config
  tdcv2 init [--global]             Set up a config (asks where; --yes for defaults)
  tdcv2 pack [list|add|remove <id>] Install / remove data packs (menu with no args)
  tdcv2 check [--brief] <input.tdc> Validate a config without generating anything
                                   (--brief: one line per diagnostic, no excerpt)
  tdcv2 format [-w] <file.tdc>      Pretty-print a config (-w writes it in place)

Options:
  -o, --output <path>      Write generated content to <path> (default: stdout)
  --seed <seed>            Override the seed declared in <env>
  --count <n>              Override the count declared in <env>
  --locale <loc>           Override the default locale (default: en)
  --now <date>             Pin the clock date generators read as "now" —
                           YYYY-MM-DD or YYYY-MM-DDTHH:mm:ss, always UTC.
                           Without it the run reads the real clock, so a config
                           using today / now / b_day cannot be reproduced later
  --data-path <dir>        Add a data folder for @data/... sources (repeatable)
  --jobs <n>               Accepted and ignored here: this build runs on one
                           thread. The flag never changes the output in any
                           implementation, only how long a large run takes
  --mode <memory|disk>     Advanced. disk (default): bounded memory, scales to
                           any size — TDC picks the streaming or exact engine
                           automatically from the config. memory: the small,
                           in-RAM engine (an escape hatch; does not scale)
  --disk                   Shortcut for --mode disk (already the default)
  --progress               Write <output>.progress — a small JSON status file
                           refreshed about once a second (phase, rows done,
                           percent). Needs -o. Poll it, or watch its mtime as
                           a heartbeat: not updated for minutes = not running
  --engine <1|2|3>         Advanced: force a specific engine
  --stream                 Legacy alias for --engine 2
  -h, --help               Show this message
  -v, --version            Show version and exit

Data paths also come from tdcv2.config.json (nearest one up from the .tdc file)
and ~/.config/tdcv2/config.json — { "dataPaths": [...], "locale": ".." }.
Order of priority: --data-path > project config > global config > bundled packs.

See https://github.com/NickLiapin/tdcv2 for the DSL reference.

"#;

/// Run the CLI. Returns the exit code rather than exiting, so tests can drive it.
pub fn run(
    argv: &[String],
    stdout: &mut dyn Write,
    stderr: &mut dyn Write,
) -> std::io::Result<i32> {
    let cwd = std::env::current_dir()
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_else(|_| ".".to_string());

    // init and pack take the working directory as their subject rather than a
    // file, which is why they are dispatched by name here instead of going
    // through the option parser.
    match argv.first().map(String::as_str) {
        Some("init") => return init::run(&argv[1..], &cwd, stdout, stderr),
        Some("pack") => return pack::run(&argv[1..], &cwd, stdout, stderr),
        Some("check") => return check(&argv[1..], stderr),
        Some("format") => return format(&argv[1..], stdout, stderr),
        _ => {}
    }

    let options = match args::parse(argv) {
        Ok(options) => options,
        Err(e) => {
            fail(stderr, &e.0, true)?;
            return Ok(2);
        }
    };

    if options.help {
        write!(stdout, "{HELP}")?;
        return Ok(0);
    }
    if options.version {
        writeln!(stdout, "tdcv2 {VERSION}")?;
        return Ok(0);
    }
    let Some(input) = options.input.clone() else {
        fail(stderr, "input file is required", true)?;
        return Ok(2);
    };

    generate(&options, &input, stdout, stderr)
}

/// What to say when the config named on the command line is not there.
///
/// Byte-identical in all five: it is one command with five front ends, and a
/// reader who hits this in one must not get less help in the next.
pub fn missing_config_message(file: &str) -> String {
    format!(
        "tdcv2: no config file at \"{file}\"\n\n  `tdcv2 init` writes a config and three worked examples into this folder,\n  then prints the command that runs the first one.\n"
    )
}

/// The `--progress` status file: one small JSON object, rewritten in place.
///
/// Written atomically (temp + rename) so a poller never reads half a JSON, and
/// throttled to about once a second so watching costs nothing. On success the
/// last write says `"phase":"done"` with the wall-clock seconds the run took.
///
/// REWRITTEN at least once a second whether or not the work has anything new to
/// say — the last state again, with a fresh `updatedAt` — so that a file which
/// has not moved for minutes really does mean the process is gone. It used to
/// mean no such thing: nothing wrote unless a phase reported, and a phase that
/// is working reports nothing, so a healthy run could leave the file untouched
/// for over two minutes.
struct StatusFile {
    path: String,
    started_at: u128,
    /// Shared with the heartbeat thread: when the last write happened, and what
    /// it said, so the beat can repeat it with a fresh stamp.
    state: std::sync::Arc<std::sync::Mutex<(u128, Option<String>)>>,
    stop: std::sync::Arc<std::sync::atomic::AtomicBool>,
}

impl StatusFile {
    fn new(path: String) -> Self {
        let started_at = millis_now();
        let file = Self {
            path,
            started_at,
            state: std::sync::Arc::new(std::sync::Mutex::new((0, None))),
            stop: std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
        };
        // The file exists from the first moment, under a phase that is TRUE. A
        // watcher that finds no file cannot tell "not started yet" from "died",
        // and this moment used to be marked `render` — a phase still ahead.
        file.write(&format!(
            "{{\"phase\":\"starting\",\"percent\":0,\"startedAt\":{started_at},\
             \"updatedAt\":{started_at},\"pid\":{}}}",
            std::process::id()
        ));

        let path = file.path.clone();
        let state = std::sync::Arc::clone(&file.state);
        let stop = std::sync::Arc::clone(&file.stop);
        std::thread::spawn(move || {
            while !stop.load(std::sync::atomic::Ordering::Relaxed) {
                std::thread::sleep(std::time::Duration::from_millis(1000));
                if stop.load(std::sync::atomic::Ordering::Relaxed) {
                    break;
                }
                let now = millis_now();
                let mut guard = match state.lock() {
                    Ok(guard) => guard,
                    Err(_) => break,
                };
                if now - guard.0 < 1000 {
                    continue;
                }
                let Some(last) = guard.1.clone() else {
                    continue;
                };
                // The same object with a new stamp: `updatedAt` is the last field
                // before `pid`, so the tail is rebuilt rather than parsed.
                let refreshed = match last.rfind(",\"updatedAt\":") {
                    Some(cut) => format!(
                        "{}{}{}",
                        &last[..cut],
                        format_args!(",\"updatedAt\":{now}"),
                        &last[cut..][last[cut..].find(",\"pid\"").unwrap_or(0)..]
                    ),
                    None => last,
                };
                let tmp = Self::temporary(&path);
                if std::fs::write(&tmp, format!("{refreshed}\n")).is_ok() {
                    let _ = std::fs::rename(&tmp, &path);
                }
                guard.0 = now;
                guard.1 = Some(refreshed);
            }
        });
        file
    }

    /// Named by the process: another run writing the same output has a status of its own to rename.
    fn temporary(path: &str) -> String {
        format!("{path}.{}.tmp", std::process::id())
    }

    fn write(&self, payload: &str) {
        let tmp = Self::temporary(&self.path);
        // A status file nobody can write is not a reason to lose the run it describes.
        if std::fs::write(&tmp, format!("{payload}\n")).is_ok() {
            let _ = std::fs::rename(&tmp, &self.path);
        }
        if let Ok(mut guard) = self.state.lock() {
            guard.0 = millis_now();
            guard.1 = Some(payload.to_string());
        }
    }

    fn report(&self, phase: &str, done: usize, total: usize) {
        let now = millis_now();
        // A finished phase is always written, throttle or not — the same rule the
        // reference and Python keep. Several piles can finish inside one second,
        // and the throttle then dropped every report after the first, leaving the
        // file saying "1 of 44" while the run had moved on.
        let last_write = self.state.lock().map(|guard| guard.0).unwrap_or(0);
        if done != total && now - last_write < 1000 {
            return;
        }
        let percent = if total > 0 {
            (done as f64 / total as f64 * 1000.0).round() / 10.0
        } else {
            0.0
        };
        self.write(&format!(
            "{{\"phase\":\"{phase}\",\"done\":{done},\"total\":{total},\"percent\":{},\
             \"startedAt\":{},\"updatedAt\":{now},\"pid\":{}}}",
            number(percent),
            self.started_at,
            std::process::id()
        ));
    }

    fn finish(&self) {
        self.stop.store(true, std::sync::atomic::Ordering::Relaxed);
        let now = millis_now();
        self.write(&format!(
            "{{\"phase\":\"done\",\"percent\":100,\"startedAt\":{},\"updatedAt\":{now},\
             \"elapsedSeconds\":{},\"pid\":{}}}",
            self.started_at,
            ((now - self.started_at) as f64 / 1000.0).round() as u64,
            std::process::id()
        ));
    }
}

/// A whole percentage prints without its ".0", the way every other runtime writes it.
fn number(value: f64) -> String {
    if (value - value.round()).abs() < f64::EPSILON {
        format!("{}", value.round() as i64)
    } else {
        format!("{value}")
    }
}

fn millis_now() -> u128 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis())
        .unwrap_or(0)
}

fn generate(
    options: &args::Options,
    input: &str,
    stdout: &mut dyn Write,
    stderr: &mut dyn Write,
) -> std::io::Result<i32> {
    // Checked here rather than left to the reader: this is the first error a
    // newcomer can hit and it used to be the worst one in the product — a raw
    // `No such file or directory (os error 2)` with no code, no hint and no
    // mention of the command that would have created something to run.
    if !std::path::Path::new(input).exists() {
        write!(stderr, "{}", missing_config_message(input))?;
        return Ok(1);
    }

    let status = if options.progress {
        let Some(output) = &options.output else {
            writeln!(
                stderr,
                "tdcv2: --progress needs -o (the status file lives beside the output)"
            )?;
            return Ok(2);
        };
        Some(std::rc::Rc::new(StatusFile::new(format!(
            "{output}.progress"
        ))))
    } else {
        None
    };

    // Gathered rather than written from the hook: the hook is kept by the plan
    // and so must own what it holds, while `stderr` is only lent to this call.
    // Written out the moment the build that said them returns — before the run's
    // first byte, and before any error that followed them.
    let notes: std::rc::Rc<std::cell::RefCell<Vec<String>>> = std::rc::Rc::default();
    let built = Options {
        config_file: Some(input.to_string()),
        count: options.count,
        seed: options.seed.clone(),
        locale: options.locale.clone(),
        now_millis: options.now,
        data_paths: options.data_paths.clone(),
        engine: options.engine,
        mode: options.mode.clone(),
        on_progress: status.clone().map(|file| {
            crate::tdc::ProgressHook(std::rc::Rc::new(
                move |phase: &str, done: usize, total: usize| {
                    file.report(phase, done, total);
                },
            ))
        }),
        on_note: Some(crate::tdc::NoteHook(std::rc::Rc::new({
            let notes = notes.clone();
            move |message: &str| notes.borrow_mut().push(message.to_string())
        }))),
        ..Options::default()
    };

    // Planned rather than built, so the memory question below is asked before
    // the memory is spent.
    let plan = match Tdc::plan(built) {
        Ok(plan) => plan,
        Err(e) => {
            report_run_error(stderr, &e, input)?;
            return Ok(1);
        }
    };

    report(
        stderr,
        &for_the_run(plan.diagnostics()),
        input,
        Some(plan.source()),
        false,
    )?;

    // A run with no seed anywhere gets a random one. Print it, or the output
    // cannot be reproduced — which is the one promise the whole library is built
    // to keep.
    let seed = plan.seed();
    if seed.generated {
        note(
            stderr,
            &format!(
                "no seed specified — using random seed \"{}\". Re-run with --seed \"{}\" to \
                 reproduce this exact output.",
                seed.value, seed.value
            ),
        )?;
    }

    // Engine 3 asked for by name, on a config only engine 1 can build: engine 1
    // runs it, and the run says so. It used to happen in silence, so a time or a
    // memory reading taken under `--engine 3` was quietly one of engine 1.
    let choice = plan.engine_choice();
    if choice.downgraded {
        note(
            stderr,
            &format!(
                "note: engine 3 cannot build this config, so engine 1 (in memory) runs it: {}",
                choice.why
            ),
        )?;
    }

    // Ask what the run will cost before starting it. A config that cannot fit
    // says so in a millisecond here and takes minutes to say so by thrashing.
    //
    // A run on a streaming engine is NOT materialised — it is written a row at a
    // time, to a file or to stdout, like the other four implementations — so it
    // is not charged for a whole-output string it never builds. The in-memory
    // engine is: it holds the run by design, and its text is built whole.
    let materialized = plan.engine() == 1;
    if let Some(budget) = plan.preflight(materialized) {
        report_one(stderr, &budget, input, Some(plan.source()))?;
        if budget.severity == Severity::Error {
            return Ok(1);
        }
    }

    // Only a number that was TYPED and cannot be honoured is worth a line.
    if options.jobs.is_some_and(|jobs| jobs > 1) {
        if let Some(refusal) = plan.split_refusal() {
            note(stderr, &format!("{refusal}. Running single-threaded."))?;
        }
    }

    // The streaming path never builds the run: the rows go straight into the
    // file, or to stdout, as they appear. Anything it declines — Parquet, the
    // in-memory engine, a config a streaming engine refuses — falls through to
    // the ordinary route below, which produces the same bytes by a costlier
    // road.
    if let Some(path) = &options.output {
        // Parquet first: it has its own way of avoiding the materialisation,
        // and `write_streaming` declines it outright.
        match plan.write_parquet(std::path::Path::new(path)) {
            Ok(true) => {
                if let Some(file) = &status {
                    file.finish();
                }
                return Ok(0);
            }
            Ok(false) => {}
            Err(e) => {
                fail(stderr, &e.to_string(), false)?;
                return Ok(1);
            }
        }
        match plan.write_streaming(std::path::Path::new(path)) {
            Ok(true) => {
                if let Some(file) = &status {
                    file.finish();
                }
                return Ok(0);
            }
            Ok(false) => {}
            Err(e) => {
                fail(stderr, &e.to_string(), false)?;
                return Ok(1);
            }
        }
    } else {
        // `| gzip` is how a big run is meant to be used, so stdout streams too.
        // A closed pipe comes back as the outer error and ends the run quietly,
        // as it always has; a row that fails leaves the rows before it already
        // flushed, so they reach the reader before the complaint does.
        match plan.write_streaming_to(stdout)? {
            Ok(true) => return Ok(0),
            Ok(false) => {}
            Err(e) => {
                report_run_error(stderr, &e, input)?;
                return Ok(1);
            }
        }
    }

    let built = plan.build();
    for message in notes.borrow_mut().drain(..) {
        note(stderr, &format!("note: {message}"))?;
    }
    let data = match built {
        Ok(data) => data,
        Err(e) => {
            report_run_error(stderr, &e, input)?;
            return Ok(1);
        }
    };

    let written = match &options.output {
        Some(path) => data.write_file(path),
        None => {
            write!(stdout, "{}", data.text())?;
            Ok(())
        }
    };
    if let Err(e) = written {
        fail(stderr, &e.to_string(), false)?;
        return Ok(1);
    }

    if let Some(file) = &status {
        file.finish();
    }

    Ok(0)
}

/// `tdcv2 check <file>` — the validator alone, for an editor or a pre-commit hook.
fn check(argv: &[String], stderr: &mut dyn Write) -> std::io::Result<i32> {
    // `--brief` prints one line per diagnostic and no source excerpt: an editor
    // listing errors in a panel wants rows, not a picture of the file.
    let brief = argv.iter().any(|a| a == "--brief");
    let files: Vec<&String> = argv.iter().filter(|a| !a.starts_with('-')).collect();
    let flags: Vec<&String> = argv.iter().filter(|a| a.starts_with('-')).collect();
    if flags.iter().any(|f| *f != "--brief") || files.len() != 1 {
        fail(stderr, "usage: tdcv2 check [--brief] <input.tdc>", false)?;
        return Ok(2);
    }
    let file = files[0];
    if !std::path::Path::new(file).exists() {
        write!(stderr, "{}", missing_config_message(file))?;
        return Ok(1);
    }

    // A PLAN, not a built run. `Tdc::from_file` here IS the finished run in this
    // implementation — every column materialised — so checking a config with a
    // `<gen type="http">` in it called the service, from a command whose own help
    // says it validates "without generating anything". The other four never did:
    // measured on a dead port, they printed "is valid" while this one reported a
    // connection failure. A check in CI must not reach a production service.
    let data = match Tdc::plan(Options {
        config_file: Some(file.clone()),
        ..Options::default()
    }) {
        Ok(data) => data,
        Err(e) => {
            report_error(stderr, &e, file, brief)?;
            return Ok(1);
        }
    };

    let problems = data.diagnostics();
    // The one refusal that needs the engine to answer: a config that names an
    // engine which cannot build it is not one the run accepts.
    if let Some(refusal) = data.engine_refusal() {
        let mut all = problems.to_vec();
        all.push(refusal);
        report(stderr, &all, file, Some(data.source()), brief)?;
        return Ok(1);
    }
    report(stderr, problems, file, Some(data.source()), brief)?;
    if problems.is_empty() {
        writeln!(stderr, "tdcv2: {file} is valid")?;
    }
    // Which engine will run it, and why — the full report only; `--brief` is a
    // format other programs read line by line, and this is not a diagnostic.
    if !brief {
        writeln!(stderr, "tdcv2: {}", data.engine_choice().describe())?;
    }
    Ok(0)
}

/// `tdcv2 format [-w] <file.tdc>` — pretty-print a config.
///
/// Prints to stdout by default; `-w` overwrites the file. A file with a syntax
/// error is reported and left alone: reformatting something that cannot be
/// parsed would be a guess about what the author meant.
fn format(argv: &[String], stdout: &mut dyn Write, stderr: &mut dyn Write) -> std::io::Result<i32> {
    let mut write = false;
    let mut files: Vec<&String> = Vec::new();
    for arg in argv {
        match arg.as_str() {
            "-w" | "--write" => write = true,
            "-h" | "--help" => {
                writeln!(stdout, "Usage: tdcv2 format [-w|--write] <file.tdc>")?;
                return Ok(0);
            }
            other if other.starts_with('-') => {
                fail(stderr, &format!("format: unknown option: {other}"), false)?;
                return Ok(2);
            }
            other if !files.is_empty() => {
                fail(
                    stderr,
                    &format!("format: unexpected argument: {other}"),
                    false,
                )?;
                return Ok(2);
            }
            _ => files.push(arg),
        }
    }

    if files.len() != 1 {
        fail(stderr, "format: a .tdc file is required", false)?;
        return Ok(2);
    }
    let file = files[0];
    if !std::path::Path::new(file).exists() {
        write!(stderr, "{}", missing_config_message(file))?;
        return Ok(1);
    }

    let source = match crate::format::plain_text::read_utf8(file) {
        Ok(source) => source,
        Err(e) => {
            let why = match e {
                crate::format::plain_text::Unread::Io(e) => e.to_string(),
                crate::format::plain_text::Unread::NotUtf8(why) => why,
            };
            fail(stderr, &format!("format: cannot read {file}: {why}"), false)?;
            return Ok(1);
        }
    };

    // Never format a file we cannot fully parse — report the syntax error
    // instead.
    let parsed = crate::parser::parse(&source);
    if !parsed.ok() {
        let syntax: Vec<Diagnostic> = parsed
            .problems
            .iter()
            .map(|p| {
                Diagnostic::error(
                    "TDC001",
                    p.message.clone(),
                    "",
                    crate::parser::lexer::Pos {
                        line: p.line,
                        column: p.column,
                    },
                )
            })
            .collect();
        report(stderr, &syntax, file, Some(&source), false)?;
        return Ok(1);
    }

    let formatted = crate::pretty::print(&parsed.tree);
    if !write {
        write!(stdout, "{formatted}")?;
        return Ok(0);
    }

    if formatted == source {
        note(stderr, &format!("{file} is already formatted"))?;
        return Ok(0);
    }
    let landed = crate::output::atomic::Pending::create(std::path::Path::new(file)).and_then(
        |(mut out, pending)| {
            out.write_all(formatted.as_bytes())?;
            drop(out);
            pending.commit()
        },
    );
    if let Err(e) = landed {
        fail(stderr, &format!("format: cannot write {file}: {e}"), false)?;
        return Ok(1);
    }
    note(stderr, &format!("formatted {file}"))?;
    Ok(0)
}

/// What a run prints of the validator's report: all of it but the missing seed.
///
/// A run that succeeds says which seed it drew, in words that also say how to draw
/// it again, and a run that fails wrote nothing to reproduce — so TDC309 would only
/// repeat the one or distract from the other. `check` prints it.
fn for_the_run(problems: &[Diagnostic]) -> Vec<Diagnostic> {
    problems
        .iter()
        .filter(|d| d.code != crate::validator::NO_SEED_CODE)
        .cloned()
        .collect()
}

/// A run's refusal: `report_error` without the missing seed — see `for_the_run`.
fn report_run_error(
    stderr: &mut dyn Write,
    error: &TdcError,
    filename: &str,
) -> std::io::Result<()> {
    match error {
        TdcError::Refused {
            diagnostics,
            source,
        } => report(
            stderr,
            &for_the_run(diagnostics),
            filename,
            Some(source),
            false,
        ),
        other => fail(stderr, &other.to_string(), false),
    }
}

/// A refusal, in the same block a warning would get. Anything else is one line —
/// there is no config position to point at.
fn report_error(
    stderr: &mut dyn Write,
    error: &TdcError,
    filename: &str,
    brief: bool,
) -> std::io::Result<()> {
    match error {
        TdcError::Refused {
            diagnostics,
            source,
        } => report(stderr, diagnostics, filename, Some(source), brief),
        other => fail(stderr, &other.to_string(), false),
    }
}

/// Diagnostics to stderr, so they stay out of a piped or redirected run's data.
fn report(
    stderr: &mut dyn Write,
    problems: &[Diagnostic],
    filename: &str,
    source: Option<&str>,
    brief: bool,
) -> std::io::Result<()> {
    if problems.is_empty() {
        return Ok(());
    }
    if brief {
        return writeln!(stderr, "{}", render::brief(problems));
    }
    writeln!(stderr, "{}", render::all(problems, source, filename, false))
}

/// One diagnostic that did not come from validation, so without the "n errors"
/// tally.
///
/// The tally counts a config's complaints. The preflight is a separate question
/// asked after the config passed, and folding it into the count would report a
/// valid config as an invalid one.
fn report_one(
    stderr: &mut dyn Write,
    problem: &Diagnostic,
    filename: &str,
    source: Option<&str>,
) -> std::io::Result<()> {
    writeln!(stderr, "{}", render::one(problem, source, filename, false))
}

fn fail(stderr: &mut dyn Write, message: &str, usage: bool) -> std::io::Result<()> {
    writeln!(stderr, "tdcv2: {message}")?;
    if usage {
        writeln!(stderr, "Run `tdcv2 --help` for usage.")?;
    }
    Ok(())
}

fn note(stderr: &mut dyn Write, message: &str) -> std::io::Result<()> {
    writeln!(stderr, "tdcv2: {message}")
}
