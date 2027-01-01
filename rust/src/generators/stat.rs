//! `<gen type="stat">` — one number for the WHOLE run, on every row.
//!
//! `accumulate=` totals a list inside one record. `<gen type="running">` totals a
//! column as it goes, so row i knows about rows 1..i. This is the third and last
//! axis: a row that knows something about EVERY row, including the ones after it.
//!
//! `sum`, `min` and `max` are the last value of the corresponding RUNNING column,
//! computed by [`accumulate::apply_column`]. That is not a shortcut — it is how
//! the two features are kept from drifting: the fixed-point scale rule, the
//! treatment of an empty cell and the "min returns the winning element's own
//! spelling" rule are written once and used twice.
//!
//! `mean`, `median` and `stddev` need not end, so without `decimals=` they are
//! computed in floating point over the numeric values — the same three formulas
//! the expression language's list functions use, including the POPULATION
//! standard deviation — and printed in full, because a mean that quietly lost
//! digits is worse than an ugly one. With `decimals=` a mean and a median are
//! divided out in whole numbers and rounded once, like the other three.

use std::cmp::Ordering;
use std::collections::BTreeMap;

use super::accumulate;
use crate::format::whitespace::Trimmed;
use crate::numbers;

/// What a statistic can be.
pub const OPS: [&str; 7] = ["sum", "mean", "median", "min", "max", "count", "stddev"];

/// Read `op=` where an unknown op simply means "none".
///
/// The engine path uses this one: by the time a value is drawn the validator has
/// already refused a misspelled op, so failing here would turn a reported
/// problem into a crash.
pub fn read_op(attrs: &BTreeMap<String, String>) -> Option<String> {
    let raw = attrs.get("op").map(|s| s.trimmed()).unwrap_or("");
    OPS.contains(&raw).then(|| raw.to_string())
}

/// The same, but strict — the validator's copy, which turns a bad op into a diagnostic.
pub fn parse_op(attrs: &BTreeMap<String, String>) -> Result<Option<String>, String> {
    let raw = attrs.get("op").map(|s| s.trimmed()).unwrap_or("");
    if raw.is_empty() {
        return Ok(None);
    }
    if !OPS.contains(&raw) {
        return Err(format!("op=\"{raw}\" is not one of {}", OPS.join(", ")));
    }
    Ok(Some(raw.to_string()))
}

/// `decimals=`, or `None` when the answer is printed at full precision.
pub fn parse_decimals(attrs: &BTreeMap<String, String>) -> Result<Option<usize>, String> {
    let raw = attrs.get("decimals").map(|s| s.trimmed()).unwrap_or("");
    if raw.is_empty() {
        return Ok(None);
    }
    let bad = || format!("decimals=\"{raw}\" is not a whole number from 0 to 10");
    let n: i64 = raw.parse().map_err(|_| bad())?;
    if !(0..=10).contains(&n) {
        return Err(bad());
    }
    Ok(Some(n as usize))
}

/// Refuse a column of words before any statistic is taken over it.
///
/// `count` counts cells and takes anything. Every other op is arithmetic, and it used to split:
/// `sum`, `min` and `max` went through the running total and refused `abc` in its words, while
/// `mean`, `median` and `stddev` printed `NaN` on every row with exit 0. One rule now, in the
/// statistic's own words, naming the first cell that is not a number. An empty cell is not a
/// word: a filtered or blanked row takes no part, as it never has.
pub fn refuse_non_numeric(
    name: &str,
    of: &str,
    op: &str,
    values: &[Option<String>],
) -> Result<(), String> {
    if op == "count" {
        return Ok(());
    }
    for value in values.iter().flatten() {
        let trimmed = value.trimmed();
        if trimmed.is_empty() || accumulate::is_number_text(trimmed) {
            continue;
        }
        return Err(format!(
            "stat (\"{name}\"): column \"{of}\" holds \"{value}\", which is not a number, so \
             op=\"{op}\" has nothing to compute. Take the statistic of a numeric column \u{2014} \
             op=\"count\" is the one that counts any cell."
        ));
    }
    Ok(())
}

/// The statistic itself, as the text that goes in every cell.
///
/// A cell the parent filter emptied does not take part — the same rule
/// `apply_column` follows, so a filtered column has one meaning across the three
/// features rather than three.
pub fn statistic(
    values: &[Option<String>],
    op: &str,
    decimals: Option<usize>,
) -> Result<String, String> {
    let present: Vec<&String> = values
        .iter()
        .filter_map(|v| v.as_ref())
        .filter(|v| !v.trimmed().is_empty())
        .collect();
    if op == "count" {
        return Ok(present.len().to_string());
    }
    if present.is_empty() {
        return Ok(String::new());
    }

    if op == "sum" || op == "min" || op == "max" {
        // The last value of the running column IS the total over every row, and
        // reusing it is what keeps the exact-decimal arithmetic from drifting. It runs
        // over the PRESENT cells: a cell `missing=` blanked holds "" rather than
        // nothing, and when it was the last one the total came out empty on every row.
        let kept: Vec<Option<String>> = present.iter().map(|v| Some((*v).clone())).collect();
        let running = accumulate::apply_column(&kept, op, None, None)?;
        let last = running.last().cloned().flatten().unwrap_or_default();
        return match decimals {
            None => Ok(last),
            Some(places) => accumulate::round_text(&last, places),
        };
    }

    match (decimals, op) {
        (Some(places), "mean") => return accumulate::mean_text(&present, places),
        (Some(places), "median") => return accumulate::median_text(&present, places),
        _ => {}
    }

    let figures: Vec<f64> = present.iter().map(|v| as_number(v)).collect();
    let answer = match op {
        "mean" => crate::decimals::average(&figures),
        "median" => median(&figures),
        _ => crate::decimals::standard_deviation(&figures),
    };
    Ok(match decimals {
        None => numbers::to_text(answer),
        Some(places) => fixed(answer, places),
    })
}

/// A cell as a number. The column it reads is numeric by construction, so this is
/// the plain parse the other four implementations make.
fn as_number(raw: &str) -> f64 {
    raw.trimmed().parse::<f64>().unwrap_or(f64::NAN)
}

fn median(values: &[f64]) -> f64 {
    let mut sorted = values.to_vec();
    sorted.sort_by(|a, b| a.partial_cmp(b).unwrap_or(Ordering::Equal));
    let half = sorted.len() / 2;
    if sorted.len() % 2 == 1 {
        sorted[half]
    } else {
        crate::decimals::average(&sorted[half - 1..=half])
    }
}

/// `decimals=` applied to a standard deviation, a square root that has no exact text.
fn fixed(value: f64, decimals: usize) -> String {
    numbers::to_fixed(value, decimals)
}
