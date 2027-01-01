//! The engines: turning a [`Config`] into rows, and rows into text.
//!
//! There are three, as there are in the other four implementations — one
//! in-memory, one streaming, one exact-on-disk — and they agree byte for byte
//! on one seed, which `fixtures/cross-language/engines.json` checks. They differ
//! in what they can answer and what it costs in memory, so which engine a config
//! gets is still part of the contract: the router reads it off what the config
//! declares.
//!
//! [`memory`] streams nothing and answers instantly, [`stream`] holds one row,
//! and [`disk`] is [`stream`] with `uniq` built exactly — falling back to
//! [`memory`] for the configs that cannot be both exact and bounded.

mod body_reads;
pub mod branch_derived;
pub(crate) mod built_columns;
mod column_values;
mod date_keeper;
pub(crate) mod dealt_parts;
pub mod disk;
pub(crate) mod distinct_shares;
mod drawn_values;
mod dynamic_template;
mod each;
pub mod exact_uniq;
pub mod external_sort;
pub mod fingerprint;
mod group_members;
pub(crate) mod held_elements;
pub mod http_groups;
pub mod http_uniq;
pub mod if_branch_key;
pub mod memory;
pub mod modifiers;
mod no_rows;
mod pack_generator;
pub(crate) mod pack_redraw;
mod pack_valid;
pub mod per_row;
mod pool_picks;
pub mod redraw;
mod repeat_keyed;
mod repeat_shares;
pub mod router;
mod row_pool;
pub mod stream;
mod stream_domain;
mod stream_modifiers;
mod stream_partitions;
mod stream_refusals;
mod switch_branches;
mod uniq_pool;
pub mod uniq_simple;

use crate::format::whitespace::{self, Trimmed};
use crate::model::Config;
use crate::packs::DataPacks;

/// Why a run could not be produced.
///
/// The two are kept apart on purpose. **Unsupported** is a feature this
/// implementation has not reached yet and says so by name; **Invalid** is a
/// config that no implementation would accept. Only the second is a defect in
/// the config, and only the absence of the first is progress — the shared-case
/// harness counts them separately, because a port that quietly produced a
/// plausible-but-wrong column would otherwise look further along than one that
/// refused.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum EngineError {
    Unsupported(String),
    Invalid(String),
}

impl EngineError {
    pub fn message(&self) -> &str {
        match self {
            EngineError::Unsupported(m) | EngineError::Invalid(m) => m,
        }
    }
}

/// Both variants print the message they were given, and nothing else.
///
/// The variant is a routing fact — the disk engine matches on it to fall back —
/// not something to narrate to the user. Prefixing `Unsupported` here put "not
/// ported yet" in front of the streaming engine's DELIBERATE refusals, telling
/// people a design limit was unfinished work, and made the same refusal read
/// differently in Rust than in the other four implementations.
impl std::fmt::Display for EngineError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(self.message())
    }
}

impl std::error::Error for EngineError {}

pub type EngineResult<T> = Result<T, EngineError>;

/// Refuse by name, rather than approximate.
///
/// Every unported feature goes through here with the thing it is missing spelled
/// out, so the harness can group what is left and say which piece of work is the
/// biggest — rather than reporting a number and an impression.
pub fn unsupported<T>(what: &str) -> EngineResult<T> {
    Err(EngineError::Unsupported(what.to_string()))
}

/// A gap in THIS port, said in the words the other four use for the same gap.
///
/// Distinct from a streaming refusal, which is a limit of the engine rather than
/// of the port and words itself as the reference words it.
pub fn not_ported<T>(what: &str) -> EngineResult<T> {
    unsupported(&format!("{what} is not ported yet"))
}

pub fn invalid<T>(what: &str) -> EngineResult<T> {
    Err(EngineError::Invalid(what.to_string()))
}

/// Whether the config NAMED its engine rather than describing its constraint.
///
/// `engine="2"` and the older `mode="stream"` both say which engine to use, and
/// that makes a refusal the answer: quietly running somewhere else would hide
/// exactly what the author asked to be told. `mode="disk"` says what the run may
/// COST instead, so falling back to a slower engine still honours it.
pub fn engine_was_named(config: &Config) -> bool {
    config
        .engine
        .as_deref()
        .is_some_and(|e| !e.trimmed().is_empty())
        || config.mode.as_deref().map(whitespace::trim) == Some("stream")
}

/// Whether a streaming refusal may be answered by the in-memory engine instead.
///
/// The router sends a config to engine 2 on the evidence in the config; the
/// engine then discovers, while building its resolvers, that this particular
/// config needs the whole column after all — a running total is the plain case,
/// since row 900 000 000 IS the sum of everything before it. When nobody asked
/// for streaming by name, correct data matters more than the memory profile, so
/// the run moves to memory and the reader never learns there was a decision.
fn recoverable(config: &Config, error: &EngineError) -> bool {
    matches!(error, EngineError::Unsupported(_)) && !engine_was_named(config)
}

/// What a streaming engine's refusal means for this run: `Ok` builds it in
/// memory instead, `Err` is the error to report.
///
/// For a caller that drives engine 2 or 3 itself — writing a file or stdout a
/// row at a time — rather than through [`run_in_watched`], so the decision is
/// the same one whichever way the rows leave.
pub fn fallback_after(config: &Config, engine: u8, error: EngineError) -> EngineResult<()> {
    match engine {
        3 => disk::fallback_after(config, error, engine_was_named(config)),
        _ if recoverable(config, &error) => Ok(()),
        _ => Err(error),
    }
}

/// A finished run, seen from the outside: how many records, what they are
/// called, what a given record holds.
///
/// The only thing the engines have to agree on. One holds every column in memory
/// and answers instantly; another computes the value when asked and forgets it
/// again. A caller iterating rows cannot tell which it has, which is the point —
/// the engine is a performance decision, not a difference in the data.
pub trait RowSource {
    /// The number of records.
    fn count(&self) -> usize;

    /// The declared sequences, in declaration order; the built-in `_`-names are
    /// left out.
    fn sequence_names(&self) -> &[String];

    /// One value, or `None` when the sequence does not apply to that record.
    fn value(&self, column: &str, row: usize) -> Option<&str>;

    /// The whole run as text — what the config's `<block>` produces.
    fn text(&self) -> String;

    /// The elements of a column that can hold a list on one record, which the run knows better
    /// than its joined text does: a per-row pool's field keeps a member value holding a comma as
    /// ONE element, where splitting the text would make two. `None` for any other column.
    fn items(&self, _column: &str, _row: usize) -> Option<Vec<String>> {
        None
    }
}

/// Run a config and return its text.
///
/// The router decides which engine, and that decision is part of the contract
/// rather than an optimisation: an engine that cannot hold a whole column still
/// answers a config that needs one, by answering a smaller question a row at a
/// time — which comes out wrong in every row while looking perfectly plausible.
pub fn render(config: &Config, now_millis: i64) -> EngineResult<String> {
    render_in(config, now_millis, None)
}

/// The same, resolving a relative `src=` against the config file's own folder.
///
/// Not the working directory: the same config would then work from one shell and
/// fail from another, which is the difference between a config a team can share
/// and one that only runs where it was written.
pub fn render_in(config: &Config, now_millis: i64, base_dir: Option<&str>) -> EngineResult<String> {
    // Discovered rather than required: a config that draws from no pack at all
    // still runs on a machine that has none, and only engine 3 cannot proceed
    // without one.
    // Can the uniq groups cover `count` at all? Asked before an engine is chosen,
    // because the answer does not depend on which one runs. It used to be asked
    // inside the in-memory builder alone, so a config routed anywhere else got no
    // answer — an infeasible run went ahead instead of being turned away in
    // milliseconds. The check reads the SPECS; no column is built to answer it.
    memory::check_env_uniq_capacity(config, config.count.max(0) as usize)?;
    let packs = DataPacks::discover().ok();
    match router::resolve(config, packs.as_ref())? {
        1 => memory::render_in(config, now_millis, base_dir),
        2 => {
            let owned;
            let packs = match packs.as_ref() {
                Some(found) => found,
                None => {
                    owned = DataPacks::discover()?;
                    &owned
                }
            };
            match stream::render_in_packs(config, packs, now_millis, base_dir) {
                Err(e) if recoverable(config, &e) => {
                    memory::render_in(config, now_millis, base_dir)
                }
                other => other,
            }
        }
        3 => {
            let packs = match packs {
                Some(found) => found,
                None => DataPacks::discover()?,
            };
            // Named rather than routed to: the refusal is the answer, exactly as
            // it is for the streaming engine above.
            disk::render_in(
                config,
                &packs,
                now_millis,
                base_dir,
                engine_was_named(config),
            )
        }
        other => invalid(&format!("engine {other} does not exist")),
    }
}

/// Run a config and hand back the rows, whichever engine produced them.
///
/// What the facade calls. The result is owned rather than borrowed from the
/// engine so that a caller can hold it: engine 2 computes a value when asked and
/// forgets it again, which is exactly what [`RowSource`] cannot do, so the rows
/// it hands out are materialised at this boundary. Streaming callers use
/// [`render_in`], which is the path that keeps memory flat.
/// A run's progress channel, as the engines pass it around.
///
/// `None` is the ordinary case: nobody is watching, and the reports cost
/// nothing because they are never made. See [`crate::tdc::ProgressHook`] for
/// what the phases mean.
pub type Watch<'a> = Option<&'a dyn Fn(&str, usize, usize)>;

/// A run's channel for a sentence meant for the person running it, beside the
/// data rather than in it.
///
/// The engines never print: a library has no business writing to a stream it
/// does not own. They hand the sentence here, and whoever holds the stream —
/// the command line, with its `tdcv2: note: ` prefix — decides what reaches it.
/// See [`crate::tdc::NoteHook`] for when it is called.
pub type Notes<'a> = Option<&'a dyn Fn(&str)>;

pub fn run_in(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
) -> EngineResult<Box<dyn RowSource>> {
    run_in_watched(config, packs, now_millis, base_dir, None)
}

/// The same, reporting what it is doing as it goes.
pub fn run_in_watched(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
    on_progress: Watch<'_>,
) -> EngineResult<Box<dyn RowSource>> {
    run_in_noted(config, packs, now_millis, base_dir, on_progress, None)
}

/// The same, with somewhere to say what the person running it should know —
/// see [`Notes`].
pub fn run_in_noted(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
    on_progress: Watch<'_>,
    on_note: Notes<'_>,
) -> EngineResult<Box<dyn RowSource>> {
    // Can the uniq groups cover `count` at all? Asked before an engine is chosen,
    // because the answer does not depend on which one runs. It used to be asked
    // inside the in-memory builder alone, so a config routed anywhere else got no
    // answer — an infeasible run went ahead instead of being turned away in
    // milliseconds. The check reads the SPECS; no column is built to answer it.
    memory::check_env_uniq_capacity(config, config.count.max(0) as usize)?;
    match router::resolve(config, Some(packs))? {
        1 => Ok(Box::new(memory::run_in_watched(
            config,
            packs,
            now_millis,
            base_dir,
            on_progress,
        )?)),
        2 => match stream::rows_in_watched(config, packs, now_millis, base_dir, on_progress) {
            Ok(rows) => Ok(Box::new(rows)),
            Err(e) if recoverable(config, &e) => Ok(Box::new(memory::run_in_watched(
                config,
                packs,
                now_millis,
                base_dir,
                on_progress,
            )?)),
            Err(e) => Err(e),
        },
        3 => disk::rows_in_noted(
            config,
            packs,
            now_millis,
            base_dir,
            on_progress,
            engine_was_named(config),
            on_note,
        ),
        other => invalid(&format!("engine {other} does not exist")),
    }
}
