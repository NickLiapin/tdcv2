//! The two things real data has that generated data usually does not: gaps and
//! outliers.
//!
//! Both are attributes on any `<gen>` rather than generator types of their own,
//! because both apply to whatever the generator produced. They run as a pass
//! over the finished column, **anomaly first and missing second** — so a value
//! can be spiked and then blanked, and a blanked value is never spiked
//! afterwards.
//!
//! Each takes exactly one draw per row when it is active and none at all when it
//! is not. That is what lets a config add `missing="0.1"` to one column without
//! changing any other.

use std::collections::BTreeMap;

use crate::engine::{invalid, EngineResult};
use crate::prng::Sfc32;

const DEFAULT_FACTOR: f64 = 10.0;

/// The value this row would have held, inside `missing_when`.
///
/// Named like the run's other built-ins (`_count`, `_first`, `_last`, `_total`) because it
/// is one: a name the language provides rather than one a config declares. The underscore
/// is what keeps it from colliding with a column.
pub const MISSING_VALUE_NAME: &str = "_value";

/// `missing="p"` with an optional `missing_as="NULL"` and `missing_when="..."`.
#[derive(Clone, Debug)]
pub struct Missing {
    pub probability: f64,
    pub token: String,
    /// Which rows are eligible at all. `None` means every row — MCAR.
    ///
    /// Kept as the source text rather than a parsed tree because the evaluator takes text,
    /// and because the streaming engine builds this spec per row: a tree parsed here would
    /// be parsed a million times instead of cached where the expression layer caches it.
    pub when: Option<String>,
}

/// `anomaly="p"` with an optional `anomaly_factor="10"`.
#[derive(Clone, Copy, Debug)]
pub struct Anomaly {
    pub probability: f64,
    pub factor: f64,
}

pub fn parse_missing(attrs: &BTreeMap<String, String>) -> EngineResult<Option<Missing>> {
    let Some(raw) = attrs.get("missing") else {
        return Ok(None);
    };
    if raw.trim().is_empty() {
        return Ok(None);
    }
    let when = attrs
        .get("missing_when")
        .map(|w| w.trim())
        .filter(|w| !w.is_empty())
        .map(str::to_string);
    Ok(Some(Missing {
        probability: probability(raw, "missing")?,
        token: attrs.get("missing_as").cloned().unwrap_or_default(),
        when,
    }))
}

pub fn parse_anomaly(attrs: &BTreeMap<String, String>) -> EngineResult<Option<Anomaly>> {
    let Some(raw) = attrs.get("anomaly") else {
        return Ok(None);
    };
    if raw.trim().is_empty() {
        return Ok(None);
    }
    let p = probability(raw, "anomaly")?;

    let factor = match attrs.get("anomaly_factor") {
        None => DEFAULT_FACTOR,
        Some(raw) if raw.trim().is_empty() => DEFAULT_FACTOR,
        Some(raw) => match raw.trim().parse::<f64>() {
            Ok(n) if n.is_finite() => n,
            _ => {
                return invalid(&format!(
                    "anomaly: anomaly_factor \"{raw}\" must be a number"
                ))
            }
        },
    };

    Ok(Some(Anomaly {
        probability: p,
        factor,
    }))
}

/// Blank each ELIGIBLE value with the given probability.
///
/// Real datasets have holes, and code that has only ever seen complete data
/// tends to fall over on the first one. `missing_when=` decides which rows are
/// eligible, and that one attribute is the whole difference between the three
/// mechanisms the literature names:
///
/// ```text
/// MCAR  missing="0.2"                                   every row eligible
/// MAR   missing="0.4" missing_when="Age < 30"           eligibility from ANOTHER column
/// MNAR  missing="0.5" missing_when="_value > 150000"    from the value itself
/// ```
///
/// `eligible` absent means every row is — MCAR. **The draw is made only for an
/// eligible row**, and that is deliberate: drawing for every row and discarding
/// the result would spend a number per row on a column that may never blank, and
/// would make the eligible rows' randomness depend on how many ineligible ones
/// came before — so widening a condition would change rows it does not cover.
pub fn apply_missing(
    values: &mut [String],
    spec: &Missing,
    prng: &mut Sfc32,
    mut eligible: Option<&mut dyn FnMut(usize, &str) -> EngineResult<bool>>,
) -> EngineResult<()> {
    if spec.probability <= 0.0 {
        // No draws at all when nothing can go missing, so `missing="0"` costs
        // nothing — and adding it does not move any later column.
        return Ok(());
    }
    for (i, value) in values.iter_mut().enumerate() {
        if let Some(covered) = eligible.as_deref_mut() {
            if !covered(i, value)? {
                continue;
            }
        }
        if prng.next() < spec.probability {
            value.clone_from(&spec.token);
        }
    }
    Ok(())
}

/// Multiply selected values out of their normal range, for testing detectors and
/// pipelines against spikes.
///
/// A non-numeric value is selected but left alone: an outlier is a numeric idea,
/// and there is nothing sensible to do to the word "Tuesday". `flags`, when
/// supplied, records what HAPPENED — the printed value changed, see [`spike_of`] —
/// as the reference records it and as the streaming engines decide it a row at a
/// time. Recording the selection labelled a surname `true` beside the unchanged
/// surname, which is training data for a detector that teaches it something false,
/// and it made this engine disagree with the streaming ones on the same row.
///
/// Note that the draw happens on every row even when the probability is zero,
/// unlike [`apply_missing`]. That asymmetry is the reference's and is kept: the
/// two attributes are not symmetric in the stream, and matching one to the other
/// would shift every column after an `anomaly="0"`.
pub fn apply_anomaly(
    values: &mut [String],
    spec: Anomaly,
    prng: &mut Sfc32,
    mut flags: Option<&mut [bool]>,
) {
    for (i, value) in values.iter_mut().enumerate() {
        let selected = spec.probability > 0.0 && prng.next() < spec.probability;
        let outlier = if selected {
            spike_of(value, spec.factor)
        } else {
            None
        };
        if let Some(flags) = flags.as_deref_mut() {
            if let Some(flag) = flags.get_mut(i) {
                *flag = outlier.is_some();
            }
        }
        if let Some(outlier) = outlier {
            *value = outlier;
        }
    }
}

/// Whether an anomaly may spike this value at all: it is a plain decimal.
///
/// Only a plain decimal counts — an optional minus, ASCII digits, an optional
/// fraction, the reference's `^-?\d+(?:\.\d+)?$` — because that is the shape
/// [`keep_shape`] knows how to keep. Each host's own number parser says yes to a
/// different set, and every extra yes was a wrong answer: Rust's `parse::<f64>`
/// reads `1e3`, `+7`, `inf` and `NaN` (and the old trim let ` 5` in), JavaScript's
/// `Number` read an empty cell as 0 and `0x10` as hexadecimal, Python's `float`
/// reads `1_000`. One pattern, spelled the same in all five, is the only answer
/// they can share. Hand-written because the crate takes no dependencies.
pub fn is_spikeable(value: &str) -> bool {
    let bare = value.strip_prefix('-').unwrap_or(value);
    let (whole, fraction) = match bare.split_once('.') {
        Some((whole, fraction)) => (whole, Some(fraction)),
        None => (bare, None),
    };
    let digits = |part: &str| !part.is_empty() && part.bytes().all(|b| b.is_ascii_digit());
    digits(whole) && fraction.is_none_or(digits)
}

/// The outlier `value` becomes at `factor`, or `None` when the spike leaves it as it was: not
/// a plain decimal, or a product that prints the same — `0 × 10` is `0`, `0.00` stays `0.00`,
/// and a factor of 1 moves nothing at all.
///
/// `anomaly_flag` is true exactly where this answers, because the flag is the ground truth a
/// detector is graded on, and a row whose printed value did not move is not an outlier however
/// it was selected. The flag used to record the selection, so `0` sat beside `true` and
/// `anomaly_factor="1"` flagged every selected row of a column nothing had touched. Comparing
/// the TEXT rather than the number is the point: a factor of 0 turns `5` into `0` and is
/// flagged, while `0` itself is not.
///
/// Shared by every engine and every path that spikes — a column, a row at a time, one element
/// of a repeated cell — so the value and its flag are decided by the same answer everywhere.
pub fn spike_of(value: &str, factor: f64) -> Option<String> {
    if !is_spikeable(value) {
        // Not a number an anomaly may touch, so there is no outlier to make.
        return None;
    }
    let n = value.parse::<f64>().ok().filter(|n| n.is_finite())?;
    let outlier = keep_shape(value, n * factor);
    (outlier != value).then_some(outlier)
}

/// The spike keeps the SHAPE of the value it replaced.
///
/// Multiplying and re-stringifying threw away everything the column had already been
/// rendered with — the zero padding length= asked for, and the decimal places decimals=
/// asked for — so the outlier rows were the only ones in the file with a different shape:
///
/// ```text
/// length="5"    00014 00046 00053 ...  and then  117
/// decimals="2"  85.66 40.97 11.52 ...  and then  6.445
/// ```
///
/// A column of fixed-width identifiers stopped being fixed width on exactly the rows a test
/// is about to exercise, and a column declared with decimals is typed a float in Parquet — a
/// third place is a value the declared type never promised. An outlier is meant to be far
/// from the others in VALUE, not in format.
///
/// So: the same number of decimal places, and at least the same digit width where the
/// column was zero-padded. The padding only ever adds, so a spike that genuinely
/// outgrew the width keeps its extra digits — which is the whole point of one.
fn keep_shape(original: &str, spiked: f64) -> String {
    let dot = original.find('.');
    let places = match dot {
        None => 0usize,
        Some(i) => original.len() - i - 1,
    };

    // Rounded on the SCALED integer, half away from zero, rather than by handing an
    // arbitrary product to a host formatter: `round` already means that everywhere else
    // in TDC, and it is the one rule all five spell the same.
    let scale = 10f64.powi(places as i32);
    let scaled = spiked * scale;
    let rounded = if scaled < 0.0 {
        -(-scaled + 0.5).floor()
    } else {
        (scaled + 0.5).floor()
    };
    let text = format!("{:.*}", places, rounded / scale);
    // A spike that rounds to zero prints as zero, without a sign, as `decimals=` prints it
    // everywhere else: `-3 × 0.1` is `0`, not `-0`, in all five.
    let text = match text.strip_prefix('-') {
        Some(rest) if rest.bytes().all(|b| b == b'0' || b == b'.') => rest.to_string(),
        _ => text,
    };

    // Only a value that was ZERO-PADDED has a width to preserve. `12.89` is five
    // characters wide because the number is, not because the column asked for five.
    let bare = original.strip_prefix('-').unwrap_or(original);
    let whole_part = match bare.find('.') {
        None => bare,
        Some(i) => &bare[..i],
    };
    if !whole_part.starts_with('0') || whole_part.len() < 2 {
        return text;
    }

    let negative = text.starts_with('-');
    let body = text.strip_prefix('-').unwrap_or(&text);
    let (whole, rest) = match body.find('.') {
        None => (body, ""),
        Some(i) => (&body[..i], &body[i..]),
    };
    let pad = whole_part.len().saturating_sub(whole.len());
    format!(
        "{}{}{}{}",
        if negative { "-" } else { "" },
        "0".repeat(pad),
        whole,
        rest
    )
}

fn probability(raw: &str, label: &str) -> EngineResult<f64> {
    match raw.trim().parse::<f64>() {
        Ok(p) if p.is_finite() && (0.0..=1.0).contains(&p) => Ok(p),
        _ => invalid(&format!(
            "{label}: probability \"{raw}\" must be a number in [0, 1]"
        )),
    }
}

#[cfg(test)]
mod tests {
    use super::{is_spikeable, spike_of};

    #[test]
    fn only_a_plain_decimal_is_spikeable() {
        for yes in ["12", "-3.50", "0", "007", "-0.5"] {
            assert!(is_spikeable(yes), "{yes:?} is a plain decimal");
        }
        // Each of these is a number to some host parser, and each spiked into something wrong.
        for no in [
            "", " 5", "5 ", "+7", "1e3", "0x10", "1_000", "Infinity", "inf", "NaN", "1.", ".5",
            "-", "1d", "١٢",
        ] {
            assert!(!is_spikeable(no), "{no:?} is not a plain decimal");
            assert_eq!(spike_of(no, 10.0), None, "{no:?} has no outlier");
        }
        assert_eq!(spike_of("-3.50", 10.0).as_deref(), Some("-35.00"));
    }

    #[test]
    fn a_spike_that_prints_the_same_is_no_outlier() {
        // The printed value did not move, so there is nothing for the flag to mark.
        for (value, factor) in [("0", 10.0), ("0.00", 10.0), ("007", 1.0), ("-2.5", 1.0)] {
            assert_eq!(spike_of(value, factor), None, "{value:?} x {factor}");
        }
        // Zero is a real spike for everything that was not already zero.
        assert_eq!(spike_of("5", 0.0).as_deref(), Some("0"));
        assert_eq!(spike_of("0", 0.0), None);
    }
}
