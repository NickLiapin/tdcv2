//! How the in-memory engine derives a column the way the streaming engine does.
//!
//! The two engines were built on different ideas of randomness. Engine 1 threaded one PRNG
//! through every sequence in declaration order, so a column's values depended on how many
//! draws the columns before it had made; engines 2 and 3 derive each cell from
//! `(seed, stream_id, row)` and are independent of one another. Two architectures, and no seed
//! could ever make them agree.
//!
//! This module is engine 1 adopting the second scheme — the port of the reference's
//! `sequence/per-row.ts`, with the same names so the two can be read side by side.
//!
//! Rust cannot copy the shared `Env` per column the way the other ports copy their context,
//! so the column's identity travels beside it as a [`Stream`]. Absent, everything falls back
//! to the sequential PRNG, which is what an inline generator or a nested pack body wants.
//!
//! A column over part of the rows — a `parent=` child, a `<mix>` case, a `<switch>` or `if=`
//! branch — is built over the list of the rows it covers, in the order of the file. A row's
//! place in that list is its number, and the streaming engine counts the same number
//! (`stream_domain`).

use std::sync::Arc;

use super::EngineResult;
use crate::distribution::deck::{self, Deck};
use crate::model::Gen;
use crate::prng::{seekable, Sfc32};

/// The column a build belongs to: the seed it derives from, its name on the wire, and — when
/// it does not cover every row — the ABSOLUTE row each drawn position belongs to.
#[derive(Clone, Debug)]
pub struct Stream {
    pub seed: String,
    pub id: String,
    /// `None` means the column covers every row, so position and row are the same number.
    pub rows: Option<Vec<usize>>,
    /// This stream belongs to a ONE-ROW build — a pack generator's body, built for a single row
    /// of the column that names it. Anything only correct across a whole column has to refuse
    /// here rather than plan a quota over one row.
    pub one_row: bool,
    /// This stream builds a sequence INSIDE a pack body. The reference gives a
    /// body's inner sequences no stream identity, so its plain-list layout never
    /// fires there — a plain pack or file drawn inside a body stays a per-row
    /// pick, and this flag is how the same rule is stated here.
    pub in_body: bool,
    /// Set while building a column that takes part in a uniq — a field of a compound
    /// `uniq="true"`, or a member of a `<uniq>` group. Its layouts are then dealt WHOLE-RUN
    /// ([`deck::deck_for_whole_run`]) over the positions being built instead of in windows: uniq
    /// rearranges the run as a whole, and a small group is only feasible when each share is exact
    /// over it. See [`layout_deck`].
    pub whole_run: bool,
    /// The rows of the whole run this column belongs to, when that is not the run the engine was
    /// configured for — a sequence inside a pack body, whose run is the body's. A body built for
    /// a column reports it as its `_total`.
    pub total: Option<usize>,
}

impl Stream {
    pub fn new(seed: &str, id: &str) -> Self {
        Self {
            in_body: false,
            seed: seed.to_string(),
            id: id.to_string(),
            rows: None,
            one_row: false,
            whole_run: false,
            total: None,
        }
    }

    /// A build with no column of its own that is still dealt over the whole run: the fields of a
    /// compound `uniq="true"` drawn again. Its layouts take their key from the PRNG, as any build
    /// without a column does.
    pub fn redrawn_over_the_run(seed: &str) -> Self {
        Self::new(seed, "").dealt_whole_run(true)
    }

    /// The same stream, marked as one row of a bigger build.
    #[must_use]
    pub fn for_one_row(mut self) -> Self {
        self.one_row = true;
        self
    }

    /// The same stream, marked as building inside a pack body.
    pub fn for_body(mut self) -> Self {
        self.in_body = true;
        self
    }

    /// The same stream under a different name, keeping the row list.
    pub fn named(&self, id: &str) -> Self {
        Self {
            in_body: self.in_body,
            seed: self.seed.clone(),
            id: id.to_string(),
            rows: self.rows.clone(),
            one_row: self.one_row,
            whole_run: self.whole_run,
            total: self.total,
        }
    }

    /// A column whose drawn positions are known rows outright — a `<mix>` case, whose rows are
    /// neither a contiguous run nor a mask over the whole set but whichever rows the deck gave
    /// it.
    pub fn with_rows(seed: &str, id: &str, rows: Vec<usize>) -> Self {
        Self {
            in_body: false,
            seed: seed.to_string(),
            id: id.to_string(),
            rows: Some(rows),
            one_row: false,
            whole_run: false,
            total: None,
        }
    }

    /// The same build over a subset of its rows under another name — a `<mix>` case, a
    /// `<switch>` branch: everything else (one row or not, inside a body, whole-run, the run it
    /// belongs to) carries over, as a derived context does in the reference.
    pub fn with_subset(&self, id: &str, rows: Vec<usize>) -> Self {
        Self {
            in_body: self.in_body,
            seed: self.seed.clone(),
            id: id.to_string(),
            rows: Some(rows),
            one_row: self.one_row,
            whole_run: self.whole_run,
            total: self.total,
        }
    }

    /// A one-row build of `row` under `(seed, id)` — one element of a repeat, one row of a
    /// number's length group — with no column around it to inherit from.
    pub fn for_row(seed: &str, id: &str, row: usize) -> Self {
        Self::with_rows(seed, id, vec![row]).for_one_row()
    }

    /// The same stream, belonging to a run of `total` rows (see [`Stream::total`]).
    #[must_use]
    pub fn in_run_of(mut self, total: Option<usize>) -> Self {
        self.total = total;
        self
    }

    /// The same stream, building ONE row of its column — `row` — the way a per-row build or one
    /// element of a repeat does, marked as one row.
    #[must_use]
    pub fn at_row(&self, id: &str, row: usize) -> Self {
        Self {
            in_body: self.in_body,
            seed: self.seed.clone(),
            id: id.to_string(),
            rows: Some(vec![row]),
            one_row: true,
            whole_run: false,
            total: self.total,
        }
    }

    /// The same stream, dealing its layouts whole-run when `on` (see [`Stream::whole_run`]).
    #[must_use]
    pub fn dealt_whole_run(mut self, on: bool) -> Self {
        self.whole_run = on;
        self
    }

    /// The absolute row a drawn position belongs to.
    ///
    /// Layouts, counters and walks go by the POSITION: it is the row's number inside its group,
    /// which the streaming engine counts for itself. Their
    /// random draws are keyed by the row instead, which is why the two numbers have to be told
    /// apart — and so is a time axis (timeseries, a pattern stretched over the run), whose row 7
    /// is row 7 of the run whichever subset produced it.
    pub fn row_at(&self, position: usize) -> usize {
        match &self.rows {
            Some(rows) => rows.get(position).copied().unwrap_or(position),
            None => position,
        }
    }
}

/// The absolute rows a mask lets through, in row order.
pub fn rows_of(mask: &[bool]) -> Vec<usize> {
    mask.iter()
        .enumerate()
        .filter(|(_, on)| **on)
        .map(|(i, _)| i)
        .collect()
}

/// Generators whose value for a row depends on nothing but that row.
///
/// A generator is off this list when its column is a PLAN rather than a series of draws.
/// `text` is the clearest case: even an UNWEIGHTED list is spread evenly over the column and
/// permuted, never picked independently per row, so [`exact_text_layout`] handles it instead.
/// The rest are conditional and checked in [`per_row_buildable`].
const PER_ROW_TYPES: [&str; 7] = [
    "number",
    "regex",
    "symbol",
    "date",
    "template",
    "file",
    "advanced_regex",
];

/// Types the streaming engine builds INLINE — it reads the row's position rather than deriving
/// a value from the row — and whose `anomaly=`/`missing=` draws it therefore takes from
/// dedicated `#anom` and `#miss` streams instead of from the generator's own.
pub const INLINE_ANOMALY_TYPES: [&str; 5] =
    ["text", "increment", "decrement", "timeseries", "pattern"];

pub fn is_inline_anomaly(gen_type: &str) -> bool {
    INLINE_ANOMALY_TYPES.contains(&gen_type)
}

/// Whether a build over `stream` takes its `anomaly=`/`missing=` draws off the column's `#anom`
/// and `#miss` streams, keyed by the row, rather than off the PRNG it was handed.
///
/// The inline types always do. So does every column built WHOLE — a pack, a file, a share a pack
/// body declares, a number's length groups, a walk in order — because the streaming engines lay
/// those out and then apply both modifiers on the keyed streams, a row at a time. Drawn off the
/// column's running PRNG instead, this engine blanked and spiked other rows than they did. Only a
/// ONE-ROW build draws them off its own PRNG: that PRNG is the row's seekable stream, which is
/// exactly what the streaming engines hand the same build.
///
/// An http column is the exception that is not laid out: the streaming engines resolve it a row
/// at a time through the one-row build, so its modifiers follow that build's stream.
pub fn keys_modifier_draws(gen_type: &str, stream: &Stream) -> bool {
    is_inline_anomaly(gen_type) || (!stream.one_row && gen_type != "http")
}

/// Can this generator be built row by row?
///
/// A one-row build is refused, and only that: `one_row` says we are ALREADY inside one, not
/// that this column happens to hold a single row. The test used to be `count <= 1`, which
/// refused a genuine one-row column too — a run of `count="1"`, or a `<mix>` case whose quota
/// came to a single row. Those fell back to the threaded PRNG while the streaming engines drew
/// from the seekable stream, so one config produced two different datasets depending on which
/// engine ran it.
///
/// `weighted` and `whole_column` are decided by the caller, which is the only place that can
/// reach the pack registry without this module depending on it.
pub fn per_row_buildable(
    gen: &Gen,
    count: usize,
    weighted: bool,
    whole_column: bool,
    one_row: bool,
) -> bool {
    // `sample="exact"` on a quantile read is a PLAN too: every row takes its own point on
    // the sorted sample, and which point follows from a scatter over the whole column.
    // Built a row at a time it would see a count of one and hand every row the median.
    if gen.attrs.get("sample").map(|v| v.trim()) == Some("exact") {
        return false;
    }

    if count == 0 || one_row || !PER_ROW_TYPES.contains(&gen.gen_type.as_str()) {
        return false;
    }
    let attrs = &gen.attrs;
    // order="sequential" reads the position, never the randomness.
    if attrs.get("order").map(String::as_str) == Some("sequential") {
        return false;
    }
    // A weighted file column and a pack that declares shares are both exact quotas over the
    // whole column: the streaming engine lays them out the way it lays out weighted text.
    if attrs.contains_key("weight") || weighted || whole_column {
        return false;
    }
    // `row=` links several columns to ONE row of a file. That choice belongs to the row as a
    // whole, not to any single column reading from it.
    if !attrs.get("row").map(|r| r.trim()).unwrap_or("").is_empty() {
        return false;
    }
    // `percent=` on ANY type, not just text: a number can apportion its LENGTH groups the same
    // exact way (`length="2,10-12" percent="85,15"`).
    if attrs.contains_key("percent") {
        return false;
    }
    // `repeat=` apportions the LENGTHS exactly across the column. That plan is separate, and
    // taking this path would skip it.
    if attrs.contains_key("repeat") {
        return false;
    }
    true
}

/// The seed and stream a layout is keyed by.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Draws {
    pub seed: String,
    pub id: String,
}

/// The seed and stream a layout is keyed by.
///
/// A column's own, when the build has one and covers more than a single row — the same pair the
/// streaming engine keys the same column by, so both deal the same deck. A build that has no
/// column of its own (an inline generator inside a pack body, a field drawn again) or that is
/// building ONE row draws a key from its own PRNG instead.
///
/// The one-row case is the one that matters. A per-row build hands every row the column's
/// identity and a count of one; keyed by the column, every row would read card 0 of the same
/// window and get the same value. Drawn from the row's own stream, the key is the row's, and a
/// deck dealt once is an exactly weighted pick.
pub fn layout_draws(stream: Option<&Stream>, count: usize, prng: &mut Sfc32) -> Draws {
    match stream {
        Some(s) if !s.id.is_empty() && !(s.one_row && count == 1) => Draws {
            seed: s.seed.clone(),
            id: s.id.clone(),
        },
        // An sfc32 draw is a 32-bit integer over 2^32, so this is that integer exactly.
        _ => Draws {
            seed: deck::drawn_key(prng.next()).to_string(),
            id: "#drawn".to_string(),
        },
    }
}

/// Whether a layout over `count` positions of this build is dealt whole-run.
///
/// Only inside a uniq, and never for a ONE-ROW build: a row built on its own is a pick, and a
/// whole-run deck of one card would hand every such row the largest share.
pub fn deals_whole_run(stream: Option<&Stream>, count: usize) -> bool {
    stream.is_some_and(|s| s.whole_run && !(s.one_row && count == 1))
}

/// The deck a layout over `count` positions deals from, read at the position itself.
///
/// Windowed everywhere but inside a uniq; there, whole-run over the positions (see
/// [`deals_whole_run`]). A listed column, a `<mix>` and a number's length groups take their deck
/// from here, so each has one road whichever kind it gets.
pub fn layout_deck(
    stream: Option<&Stream>,
    count: usize,
    weights: &Arc<[u64]>,
    draws: &Draws,
) -> EngineResult<Deck> {
    if deals_whole_run(stream, count) {
        deck::deck_for_whole_run(count, weights, &draws.seed, &draws.id)
    } else {
        deck::deck_with(weights, deck::permute_key(&draws.seed, &draws.id))
    }
}

/// A list of values dealt from a deck, the way the streaming engine deals it.
///
/// `weights` are the deck's integer weights — a mask's ([`deck::percent_weights`]), a pack's line
/// counts, equal ones for a plain list. Position `i` gets card `i`, so nothing here reads `count`
/// except to know how many positions to fill: a longer run deals the same cards to the same rows
/// and more after them.
pub fn exact_text_layout(
    values: &[String],
    weights: &Arc<[u64]>,
    count: usize,
    stream: Option<&Stream>,
    prng: &mut Sfc32,
) -> EngineResult<Vec<String>> {
    if count == 0 {
        return Ok(Vec::new());
    }
    let deck = layout_deck(stream, count, weights, &layout_draws(stream, count, prng))?;
    Ok((0..count as u64)
        .map(|i| values.get(deck.category_at(i)).cloned().unwrap_or_default())
        .collect())
}

/// The uniform of row `i` on one of the column's own purpose streams (`#anom`, `#miss`).
pub fn purpose_draw(stream: &Stream, purpose: &str, row: usize) -> f64 {
    seekable::uniforms(
        &stream.seed,
        &format!("{}{}", stream.id, purpose),
        row as i32,
        1,
    )[0]
}

/// The generator a single row draws from.
pub fn row_generator(stream: &Stream, row: usize) -> Sfc32 {
    seekable::generator(&stream.seed, &stream.id, row as i32)
}
