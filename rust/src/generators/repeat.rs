//! `repeat="N"` or `repeat="A..B"` — several values in one cell instead of one.
//!
//! A customer with three orders, a post with a handful of tags. The values are
//! joined by `separator` in text output, and `each=` on a line walks them.
//!
//! The whole difficulty is that a row has to be computable without computing the
//! rows before it. A variable number of values would mean a variable number of
//! draws, which breaks that. The way out is to decide the **lengths first**,
//! dealt from a deck: every window of the lengths deck then holds a known number
//! of value slots, so nothing is generated and discarded, and a row finds its
//! slice by counting inside its own window rather than over every row before it
//! (see [`deal`]).
//!
//! Deciding lengths first also keeps `percent=` exact. The obvious alternative —
//! give every row `max` slots and throw away the extras — spends quota on the
//! discarded slots, and a declared 50/50 split quietly stops coming out 50/50.

use std::collections::BTreeMap;
use std::convert::Infallible;
use std::sync::Arc;

use crate::distribution::deck::{self, Deck};
use crate::distribution::tally::Tally;
use crate::engine::{invalid, EngineError, EngineResult};
use crate::format::whitespace::{self, Trimmed};
use crate::numbers;

/// A ceiling, so one careless attribute cannot make a run a thousand times slower.
pub const MAX_REPEAT: i32 = 64;

pub const DEFAULT_SEPARATOR: &str = ",";

/// Bounded retries before a `distinct` draw admits it cannot find a fresh value.
pub const DISTINCT_MAX_TRIES: usize = 64;

#[derive(Clone, Debug)]
pub struct Spec {
    pub min: i32,
    pub max: i32,
    pub separator: String,
    /// `lengths=`: the share of rows that get each possible length, `min` first.
    ///
    /// Without it every length is equally likely, and exactly so — the lengths are dealt
    /// from a deck, which is the wrong shape for every real one-to-many
    /// relationship. The shares live HERE, in the spec, rather than in a per-row draw:
    /// a per-row count would make a row's draws depend on the rows before it.
    pub lengths: Option<Vec<f64>>,
    /// `accumulate=`: the list is replaced by its running total before joining.
    pub accumulate: Option<String>,
    /// `distinct=`: the row's values are drawn WITHOUT replacement.
    ///
    /// This changes the regime the column is built in, which is why `percent` is refused
    /// beside it. Ordinarily a listed column lays its values out over the whole run as an
    /// exact quota; under `distinct` it draws per row instead, because holding an exact
    /// whole-run quota AND a per-row guarantee at once costs either streaming or the
    /// randomness of the sample. Frequencies stay approximate, rows stay independent.
    pub distinct: bool,
}

/// `None` when the generator has no `repeat`, which is the ordinary case.
pub fn parse(attrs: &BTreeMap<String, String>) -> EngineResult<Option<Spec>> {
    let Some(raw) = attrs.get("repeat") else {
        return Ok(None);
    };
    if raw.trimmed().is_empty() {
        return Ok(None);
    }

    let text = raw.trimmed();
    let (min_text, max_text) = match text.find("..") {
        Some(dots) => (text[..dots].trimmed(), text[dots + 2..].trimmed()),
        None => (text, text),
    };

    let min = whole(min_text, raw, "minimum")?;
    let max = whole(max_text, raw, "maximum")?;
    if min < 0 {
        return invalid(&format!(
            "repeat: minimum of \"{raw}\" must not be negative"
        ));
    }
    if max < min {
        return invalid(&format!(
            "repeat: \"{raw}\" has its maximum below its minimum"
        ));
    }
    if max > MAX_REPEAT {
        return invalid(&format!(
            "repeat: maximum of \"{raw}\" must not exceed {MAX_REPEAT}"
        ));
    }

    Ok(Some(Spec {
        min,
        max,
        separator: attrs
            .get("separator")
            .cloned()
            .unwrap_or_else(|| DEFAULT_SEPARATOR.to_string()),
        lengths: parse_lengths(attrs.get("lengths").map(String::as_str), min, max)?,
        accumulate: super::accumulate::read(attrs),
        distinct: read_distinct(attrs),
    }))
}

/// `lengths="40,25,15,10,7,3"` — one share per possible length, `min` first.
///
/// Refused rather than repaired when the count is wrong or the shares do not sum to 100:
/// a fan-out written with five shares for six lengths is a config whose author had a
/// shape in mind, and guessing which of the six they forgot is the silent repair this
/// project spends its time removing. The sum rule is `percent=`'s, deliberately.
pub fn parse_lengths(raw: Option<&str>, min: i32, max: i32) -> EngineResult<Option<Vec<f64>>> {
    let Some(text) = raw.map(whitespace::trim).filter(|t| !t.is_empty()) else {
        return Ok(None);
    };
    let parts: Vec<&str> = text
        .split(',')
        .map(whitespace::trim)
        .filter(|p| !p.is_empty())
        .collect();
    let groups = (max - min + 1).max(1) as usize;
    if parts.len() != groups {
        return Err(EngineError::Invalid(format!(
            "lengths: {} share(s) for {groups} possible length(s) — repeat=\"{min}..{max}\" \
             can produce {min} to {max} values, so it needs one share for each",
            parts.len()
        )));
    }
    let mut values = Vec::with_capacity(parts.len());
    for (index, part) in parts.iter().enumerate() {
        let value: f64 = part.parse().unwrap_or(f64::NAN);
        if !value.is_finite() || value < 0.0 {
            return Err(EngineError::Invalid(format!(
                "lengths: share for length {} is not a number >= 0",
                min + index as i32
            )));
        }
        values.push(value);
    }
    let total: f64 = values.iter().sum();
    if (total - 100.0).abs() > 1e-9 {
        return Err(EngineError::Invalid(format!(
            "lengths: shares sum to {}, expected 100",
            numbers::to_text(total)
        )));
    }
    Ok(Some(values))
}

/// The same attributes without `repeat`, for building one element at a time.
pub fn without(attrs: &BTreeMap<String, String>) -> BTreeMap<String, String> {
    let mut result = attrs.clone();
    result.remove("repeat");
    result
}

/// Lengths first, then filling — the deal that makes a VARIABLE repeat keep exact percentages.
///
/// The naive way gives every row `max` slots and throws away the ones past `N`. The discarded
/// slots already consumed values, so the declared split stops coming out exact. Dealing the
/// lengths first removes the waste: a row's first slot is the number of values the rows above it
/// keep, so nothing dealt is thrown away and the values of a hundred slots stand side by side in
/// the file.
///
/// Rows stay independent because a full window of the lengths deck keeps a known number of
/// values: only the row's own window is counted, whatever the length of the run (see [`Tally`]).
#[derive(Clone, Debug)]
pub struct Deal {
    min: u64,
    /// Is there more than one length to deal?
    varies: bool,
    lengths: Deck,
    /// The values kept, counted down the rows: one lane, a card adding its length.
    slots: Tally,
}

impl Deal {
    /// Which of its lengths a list of `keep` values was dealt, the shortest being 0; `None` when it
    /// has one length only.
    pub fn pick(&self, keep: usize) -> Option<usize> {
        self.varies.then(|| keep - self.min as usize)
    }

    /// How many values the row at population index `p` keeps. Never counts, so a column whose
    /// elements are drawn off the row's own streams pays for no slot.
    pub fn keep_at(&self, p: u64) -> usize {
        match self.slots.card(p, &|idx| self.length_index(idx)) {
            Ok(j) => self.min as usize + j.max(0) as usize,
            Err(never) => match never {},
        }
    }

    /// How many values the row at population index `p` keeps, and its first value slot.
    pub fn at(&self, p: u64) -> (usize, u64) {
        match self.slots.before(p, &|idx| self.length_index(idx)) {
            Ok(start) => (self.keep_at(p), start.unwrap_or(0)),
            Err(never) => match never {},
        }
    }

    /// Which length row `idx` is dealt, `min` being 0. A deck answers for every row.
    fn length_index(&self, idx: u64) -> Result<i32, Infallible> {
        Ok(self.lengths.category_at(idx) as i32)
    }
}

/// How many values each position of a repeating column keeps, and where they start.
pub trait Lengths: std::fmt::Debug {
    /// How many values position `p` keeps, for a reader that has no use for the slots.
    fn keep_at(&self, p: u64) -> usize;
    /// How many values position `p` keeps, and its first value slot.
    fn at(&self, p: u64) -> (usize, u64);
}

impl Lengths for Deal {
    fn keep_at(&self, p: u64) -> usize {
        Self::keep_at(self, p)
    }

    fn at(&self, p: u64) -> (usize, u64) {
        Self::at(self, p)
    }
}

/// The lengths of some positions of a wider column, their elements numbered from the first of
/// them.
#[derive(Clone, Debug)]
pub struct LengthsAt {
    keeps: Vec<usize>,
    starts: Vec<u64>,
}

impl LengthsAt {
    pub fn of(positions: &[usize], lengths: &Deal) -> Self {
        let keeps: Vec<usize> = positions
            .iter()
            .map(|&p| lengths.keep_at(p as u64))
            .collect();
        let starts = keeps
            .iter()
            .scan(0, |start, &keep| {
                let at = *start;
                *start += keep as u64;
                Some(at)
            })
            .collect();
        Self { keeps, starts }
    }
}

impl Lengths for LengthsAt {
    fn keep_at(&self, p: u64) -> usize {
        self.keeps[p as usize]
    }

    fn at(&self, p: u64) -> (usize, u64) {
        (self.keeps[p as usize], self.starts[p as usize])
    }
}

/// The shares of the lengths of a repeat, the shortest first, as a deck's integer weights:
/// `lengths=` read by the decimal rule, equal ones without it.
pub fn length_weights(spec: &Spec) -> Arc<[u64]> {
    match &spec.lengths {
        Some(lengths) => Arc::from(deck::decimal_weights(lengths)),
        None => deck::equal_weights((spec.max - spec.min + 1).max(1) as usize),
    }
}

/// The lengths deck of a repeat and the count of slots over it.
pub fn deal(spec: &Spec, seed: &str, stream_id: &str) -> EngineResult<Deal> {
    let groups = (spec.max - spec.min + 1).max(1) as usize;
    let lengths = deck::deck_with(
        &length_weights(spec),
        deck::permute_key(seed, &format!("{stream_id}#replen")),
    )?;
    let min = spec.min.max(0) as u64;
    let steps = (0..groups as u64).map(|j| min + j).collect();
    let slots = Tally::of_deck(&lengths, 1, vec![0; groups], Some(steps));
    Ok(Deal {
        min,
        varies: groups > 1,
        lengths,
        slots,
    })
}

/// The last step every repeat list goes through: accumulate, then join.
///
/// One function rather than three copies because there are three places a list becomes a
/// cell — one in the in-memory engine and two in the streaming one — and a running total
/// that appeared on one engine and not the other is the failure this shape prevents.
pub fn join(parts: &[String], spec: &Spec) -> EngineResult<String> {
    let running = match &spec.accumulate {
        Some(op) => match super::accumulate::apply(parts, op) {
            Ok(values) => values,
            Err(message) => return invalid(&message),
        },
        None => parts.to_vec(),
    };
    Ok(running.join(&spec.separator))
}

/// Split a cell back into the elements `each=` walks.
///
/// An empty cell is an EMPTY list, not a list holding one blank. Splitting `""`
/// would invent a phantom element and emit an order row for a customer who
/// placed none.
///
/// Nothing joins a list written with `separator=""`, so nothing marks where an element ends: the
/// cell reads as its characters.
pub fn split(cell: Option<&str>, separator: &str) -> Vec<String> {
    match cell {
        None | Some("") => Vec::new(),
        Some(cell) if separator.is_empty() => cell.chars().map(String::from).collect(),
        Some(cell) => cell.split(separator).map(str::to_string).collect(),
    }
}

/// The key for one element: card `card` (1-based), position `position` (1-based).
///
/// Each card owns a block of `stride` keys and each list owns a lane inside it.
/// Both parts are needed — a config with two repeating sequences writes both
/// into the same child table, and one shared counter would make their keys
/// collide.
///
/// Derived from the card index alone, so a row still resolves without knowing
/// anything about the rows before it. That leaves gaps when a card holds fewer
/// elements than its list allows, which is the deliberate trade: keys that
/// increase down the file read better in a dump than gapless keys that jump
/// around.
pub fn item_key(card: i64, position: i64, lane: i64, stride: i64) -> i64 {
    (card - 1) * stride + lane + position
}

fn whole(text: &str, raw: &str, label: &str) -> EngineResult<i32> {
    match text.parse::<i32>() {
        Ok(v) => Ok(v),
        Err(_) => invalid(&format!(
            "repeat: {label} of \"{raw}\" must be a whole number"
        )),
    }
}

/// `distinct="true"`. Anything but the two words is refused by the validator.
pub fn read_distinct(attrs: &BTreeMap<String, String>) -> bool {
    attrs.get("distinct").map(|v| v.trimmed()) == Some("true")
}

/// Draw `keep` DIFFERENT values from a weighted list, one uniform per pick.
///
/// Weights survive — a frequent name is still likelier to be picked first — but the exact
/// whole-run quota does not, which is the documented price of `distinct` and the reason
/// `percent` may not appear beside it.
///
/// Running out is an error rather than a short list: a cell quietly shorter than `repeat`
/// asked for is the silent-and-wrong outcome the feature exists to prevent.
pub fn draw_distinct(
    values: &[String],
    weights: &[f64],
    keep: usize,
    mut next_uniform: impl FnMut() -> f64,
    describe_pool: &str,
) -> EngineResult<Vec<String>> {
    if keep > values.len() {
        return invalid(&format!(
            "repeat with distinct=\"true\" asks for {keep} different values, but {describe_pool} holds only {}",
            values.len()
        ));
    }

    // Weighted draw without replacement: pick against the remaining weight, then swap the
    // winner out with the last live candidate. What remains is a pure function of the picks
    // already made, so the draw stays deterministic.
    let mut pool: Vec<String> = values.to_vec();
    let mut w: Vec<f64> = if weights.len() == values.len() {
        weights.to_vec()
    } else {
        vec![1.0; values.len()]
    };
    let mut total: f64 = w.iter().filter(|x| **x > 0.0).sum();

    let mut out: Vec<String> = Vec::with_capacity(keep);
    for picked in 0..keep {
        let size = pool.len() - picked;
        let mut index = size - 1;
        if total > 0.0 {
            let mut target = next_uniform() * total;
            for (i, weight) in w.iter().take(size).enumerate() {
                target -= weight.max(0.0);
                if target < 0.0 {
                    index = i;
                    break;
                }
            }
        } else {
            index = ((next_uniform() * size as f64) as usize).min(size - 1);
        }
        let chosen = pool[index].clone();
        total -= w[index].max(0.0);
        let last = size - 1;
        pool[index] = pool[last].clone();
        w[index] = w[last];
        pool[last] = chosen.clone();
        out.push(chosen);
    }
    Ok(out)
}
