//! The date behind a cell, in one number: the instant that was drawn, and how much of it the cell
//! prints.
//!
//! A column that another one measures from keeps this beside its text. Most readers want the
//! instant. A `per="Day"` pool wants what the cell prints and nothing it does not, and only the
//! generator that made the cell knows its format: a template, a branch and a pool's member each
//! have one of their own, so the answer travels with the date.

use super::{format, from_epoch_millis, to_epoch_millis, PlainDateTime};
use crate::format::whitespace;

/// `printed_parts` answers 0 to 7. The years 1 to 9999 in milliseconds leave room for it.
const PARTS: i64 = 8;

/// How much of a date a cell with this `format=` prints; without one it is `L`.
pub fn parts_of(pattern: Option<&str>) -> usize {
    match pattern.map(whitespace::trim) {
        None | Some("") => format::printed_parts("L"),
        Some(pattern) => format::printed_parts(pattern),
    }
}

/// What a cell keeps of `value` when it prints the first `parts` parts of it.
pub fn keep_date(value: PlainDateTime, parts: usize) -> i64 {
    to_epoch_millis(value) * PARTS + parts as i64
}

/// The date that was drawn, whole.
pub fn drawn_date(kept: i64) -> PlainDateTime {
    from_epoch_millis(kept.div_euclid(PARTS))
}

/// The same cell keeping only what it prints: midnight for `YYYY-MM-DD`, the first of the month
/// for `YYYY-MM`. `None` when what it prints names no one date, as `DD.MM` does not.
pub fn as_printed(kept: i64) -> Option<i64> {
    match kept.rem_euclid(PARTS) as usize {
        0 => None,
        parts => Some(keep_date(
            format::keep_parts(drawn_date(kept), parts),
            parts,
        )),
    }
}
