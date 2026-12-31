//! A file read as a QUANTILE FUNCTION rather than as a bag of values.
//!
//! `<gen type="file" src="amounts.txt" read="quantile"/>` — the file is one measurement
//! per line, the engine sorts it once, and a row lands anywhere on that sorted ruler,
//! interpolating between two neighbours when it falls between them.
//!
//! ## Why this exists beside `weight=`
//!
//! A weighted read honours declared shares exactly and is the right answer for a
//! countable value. It can also only ever emit values that were written in the file:
//! stretch a thousand-line sample to a million rows and a thousand distinct values come
//! back with nothing between them — a comb, and for a MEASURED quantity that comb is
//! structure the real data never had.
//!
//! ## Why it fits the engine
//!
//! One uniform per row, and the answer depends on that row alone. So it streams, it
//! parallelises, and it needs no totals up front — unlike `weight=`, which is in-memory
//! precisely because an exact quota has to see the whole file first.

use std::collections::BTreeMap;

use crate::distribution::deck;
use crate::distribution::even_deal::EvenDeal;
use crate::engine::{EngineError, EngineResult};
use crate::format::whitespace::Trimmed;
use crate::numbers;
use crate::prng::seekable;

/// A source read as a quantile function: sorted values, and how they were written.
#[derive(Clone, Debug)]
pub struct Source {
    /// The sample, ascending. Duplicates are kept — they are what makes an atom.
    pub sorted: Vec<f64>,
    /// The most decimal places any line used, so the answer is written like the source.
    pub decimals: usize,
}

/// Parse and sort the file's values.
///
/// A line that is not a number is refused rather than skipped: dropping it would change
/// the very shape the file was chosen for, and silently. The message names the line,
/// because in a file of ten thousand numbers "one of them is not a number" is not an
/// answer anyone can act on.
pub fn source(values: &[String], src: &str) -> EngineResult<Source> {
    if values.is_empty() {
        return Err(EngineError::Invalid(format!(
            "file generator: read=\"quantile\" needs values, and \"{src}\" has none"
        )));
    }
    let mut sorted = Vec::with_capacity(values.len());
    let mut decimals = 0usize;
    for (index, raw) in values.iter().enumerate() {
        let text = crate::format::whitespace::trim(raw);
        let parsed: Option<f64> = if text.is_empty() {
            None
        } else {
            text.parse::<f64>().ok().filter(|v| v.is_finite())
        };
        let Some(value) = parsed else {
            return Err(EngineError::Invalid(format!(
                "file generator: read=\"quantile\" reads the file as measurements, and line \
                 {} of \"{src}\" is \"{raw}\", which is not a number. Every value has to be \
                 one, because the sorted sample IS the distribution.",
                index + 1
            )));
        };
        sorted.push(value);
        decimals = decimals.max(decimals_of(text));
    }
    sorted.sort_by(|a, b| a.partial_cmp(b).expect("finite"));
    Ok(Source { sorted, decimals })
}

/// As many places as the reference writes.
const MOST_DECIMALS: f64 = 100.0;

/// How many digits stand after the point once the number is written out: `12.50` is two, `12` is
/// none, and `1.5e-3` is four, because it is `0.0015`.
fn decimals_of(text: &str) -> usize {
    let (digits, exponent) = text.split_once(['e', 'E']).unwrap_or((text, "0"));
    let written = digits.find('.').map_or(0, |dot| digits.len() - dot - 1);
    let exponent: f64 = exponent.parse().unwrap_or(0.0);
    (written as f64 - exponent).clamp(0.0, MOST_DECIMALS) as usize
}

/// The value at probability `u`, interpolating between neighbours.
///
/// Each observation sits at `(i + 0.5) / n` — the MIDDLE of the slice of probability it
/// owns — rather than at `i / (n - 1)`, which is where the ENDS of the sample would be.
/// That is not a detail of taste: the end convention gives the smallest and largest
/// observations exactly half the weight they should have, because there is nothing on
/// the far side of them to ramp from. Measured on the reference before it was fixed,
/// over a hundred distinct values that each owe 1.000%: first 0.505%, middle 1.010%,
/// last 0.505%.
///
/// It is also the convention the ROW axis already uses, where row `i` reads
/// `(slot + 0.5) / count`. One rule on both axes.
pub fn at(sorted: &[f64], u: f64) -> f64 {
    let n = sorted.len();
    if n == 1 {
        return sorted[0];
    }
    let p = (u * n as f64 - 0.5).clamp(0.0, (n - 1) as f64);
    let lo = p.floor() as usize;
    let low = sorted[lo];
    if lo + 1 >= n {
        return sorted[n - 1];
    }
    let high = sorted[lo + 1];
    // A repeated value makes low == high, and the interpolation returns it unchanged —
    // that is how an atom keeps its plateau while everything around it stays continuous.
    low + (p - lo as f64) * (high - low)
}

/// The finished cell: written like the source unless the config said otherwise.
pub fn render(value: f64, decimals: usize) -> String {
    numbers::to_fixed(value, decimals)
}

/// How many strata of equal probability the exact sweep cuts the ruler into.
const STRATA: u64 = 100;

/// The key a column's strata are dealt with.
pub fn exact_key(seed: &str, stream_id: &str) -> u32 {
    deck::permute_key(seed, stream_id)
}

/// The EXACT sweep: rows are spread evenly over the ruler rather than thrown at it.
///
/// The ruler is cut into a hundred strata of equal probability, and the strata are a deck
/// dealt under [`exact_key`]: every window of a hundred rows takes each stratum once, in a fresh keyed
/// order, and row `idx` reads the stratum `s` it was dealt. Inside the stratum the row lands at a
/// jitter `U` drawn from its own `#qj` stream, so the point is `(s + U) / 100` — without the
/// jitter a column would only ever hold a hundred distinct values.
///
/// Nothing here reads the run's length: row `idx` reads the same point in a run of a hundred rows
/// and in a run of ten million, and every ten rows hold one row of each tenth of the distribution,
/// so a short file already has its shape. `idx` is the row's number among the rows the column is built
/// over, counted down the file, which both engines hand in alike.
pub fn exact_at(
    source: &Source,
    decimals: usize,
    key: u32,
    seed: &str,
    stream_id: &str,
    idx: u64,
) -> String {
    let jitter = seekable::next(seed, &format!("{stream_id}#qj"), idx as i32);
    let stratum = EvenDeal::of(STRATA).slot_at(idx, key);
    let u = (stratum as f64 + jitter) / STRATA as f64;
    render(at(&source.sorted, u), decimals)
}

/// `read="quantile"`: the file is a distribution, not a bag of values.
pub fn is_quantile(attrs: &BTreeMap<String, String>) -> bool {
    attrs.get("read").map(|v| v.trimmed()) == Some("quantile")
}

/// `sample="exact"`: cover the distribution evenly rather than draw from it.
pub fn is_exact_sample(attrs: &BTreeMap<String, String>) -> bool {
    attrs.get("sample").map(|v| v.trimmed()) == Some("exact")
}

/// `decimals=` when the config declared one, otherwise the source's own precision.
///
/// Interpolating between 31 and 40 gives 35.4, which is right for money and wrong for a
/// count of orders. Rather than guess, the answer is printed with the same number of
/// decimal places as the SOURCE.
pub fn decimals_for(attrs: &BTreeMap<String, String>, source: &Source) -> usize {
    match attrs.get("decimals").map(|v| v.trimmed()) {
        Some(raw) if !raw.is_empty() => raw.parse::<usize>().unwrap_or(source.decimals),
        _ => source.decimals,
    }
}
