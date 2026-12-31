//! Strict parsing for the dates a config writes by hand.
//!
//! Strict on purpose. A lenient parser would read `2026-02-30` as 2 March and
//! generate data that looks fine until someone tries to explain where March came
//! from. The separator has to match itself too, so `2026-01/01` is an error
//! rather than a guess.
//!
//! The reference states the shape as a regular expression:
//!
//! ```text
//! ^(\d{4})([./-])(\d{2})\2(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.(\d{1,3}))?)?)?$
//! ```
//!
//! Read by hand here, since the crate has no regex dependency. The `\2` — the
//! second separator matching the first — is the part a hand-written reader is
//! most likely to drop, so it is checked explicitly below.

use super::{days_in_month, in_printable_years, PlainDateTime};
use crate::engine::{invalid, EngineResult};
use crate::format::whitespace::Trimmed;

/// A parsed value plus whether the text carried a time — which decides the
/// default precision.
#[derive(Clone, Copy, Debug)]
pub struct Parsed {
    pub value: PlainDateTime,
    pub has_time: bool,
}

#[derive(Clone, Copy, Debug)]
pub struct Range {
    pub start: Parsed,
    pub end: Parsed,
}

pub fn date_time(source: &str) -> EngineResult<Parsed> {
    let text: Vec<char> = source.trimmed().chars().collect();
    let bad = || {
        invalid(&format!(
            "date: invalid date \"{source}\" (expected YYYY-MM-DD or YYYY-MM-DDTHH:mm:ss)"
        ))
    };

    // YYYY sep MM sep DD — ten characters, and the two separators must be the
    // same one.
    if text.len() < 10 {
        return bad();
    }
    let sep = text[4];
    if !matches!(sep, '.' | '/' | '-') || text[7] != sep {
        return bad();
    }
    let (Some(year), Some(month), Some(day)) = (
        digits(&text, 0, 4),
        digits(&text, 5, 2),
        digits(&text, 8, 2),
    ) else {
        return bad();
    };

    let mut value = PlainDateTime::date(year, month, day);
    let mut has_time = false;
    let mut at = 10;

    if at < text.len() {
        // `T` or a space, then HH:mm — all or nothing.
        if !matches!(text[at], 'T' | ' ') || text.len() < at + 6 || text[at + 3] != ':' {
            return bad();
        }
        let (Some(hour), Some(minute)) = (digits(&text, at + 1, 2), digits(&text, at + 4, 2))
        else {
            return bad();
        };
        has_time = true;
        value.hour = hour;
        value.minute = minute;
        at += 6;

        if at < text.len() {
            if text[at] != ':' || text.len() < at + 3 {
                return bad();
            }
            let Some(second) = digits(&text, at + 1, 2) else {
                return bad();
            };
            value.second = second;
            at += 3;

            if at < text.len() {
                // ".5" means 500 milliseconds, not 5 — pad on the right, never
                // the left.
                let fraction: String = text[at + 1..].iter().collect();
                if text[at] != '.' || fraction.is_empty() || fraction.len() > 3 {
                    return bad();
                }
                let Some(ms) = digits(&text, at + 1, fraction.len()) else {
                    return bad();
                };
                value.millisecond = ms * 10_i32.pow(3 - fraction.len() as u32);
                at = text.len();
            }
        }
    }
    if at != text.len() {
        return bad();
    }

    assert_valid(value, source)?;
    Ok(Parsed { value, has_time })
}

/// The older `range="1990.01.01 - 2000.12.31"` spelling, as `date.range` takes
/// it.
///
/// Dots and a dash rather than the `..` the `date` generator uses. Two spellings
/// for one idea is not a design anyone would choose, but the old one is in
/// configs already and silently rejecting them would be worse than carrying it.
pub fn legacy_range(source: &str) -> EngineResult<Range> {
    let text = source.trimmed();
    let bad = || invalid(&format!("date.range: invalid range attribute \"{source}\""));

    // `^(\d{4}\.\d{2}\.\d{2})\s*-\s*(\d{4}\.\d{2}\.\d{2})$` — both halves are a
    // fixed ten characters, so the dash is found rather than searched for.
    let chars: Vec<char> = text.chars().collect();
    if chars.len() < 21 {
        return bad();
    }
    let (left, rest) = chars.split_at(10);
    let middle: String = rest[..rest.len() - 10].iter().collect();
    let right: String = rest[rest.len() - 10..].iter().collect();

    let (before, after) = match middle.split_once('-') {
        Some(halves) => halves,
        None => return bad(),
    };
    if !before.trimmed().is_empty() || !after.trimmed().is_empty() {
        return bad();
    }
    let left: String = left.iter().collect();
    if !dotted(&left) || !dotted(&right) {
        return bad();
    }

    let (Ok(start), Ok(end)) = (date_time(&left), date_time(&right)) else {
        return bad();
    };
    Ok(Range { start, end })
}

/// `\d{4}\.\d{2}\.\d{2}` — dots only, unlike the general reader.
fn dotted(text: &str) -> bool {
    let chars: Vec<char> = text.chars().collect();
    chars.len() == 10
        && chars[4] == '.'
        && chars[7] == '.'
        && [0, 1, 2, 3, 5, 6, 8, 9]
            .iter()
            .all(|i| chars[*i].is_ascii_digit())
}

pub fn range(source: &str) -> EngineResult<Range> {
    let parts: Vec<&str> = source.split("..").collect();
    if parts.len() != 2 {
        return invalid(&format!(
            "date: invalid range \"{source}\" (expected START..END)"
        ));
    }
    Ok(Range {
        start: date_time(parts[0])?,
        end: date_time(parts[1])?,
    })
}

/// `count` digits starting at `from`, or `None` when any of them is not one.
fn digits(text: &[char], from: usize, count: usize) -> Option<i32> {
    let slice = text.get(from..from + count)?;
    if !slice.iter().all(char::is_ascii_digit) {
        return None;
    }
    slice.iter().collect::<String>().parse().ok()
}

fn assert_valid(v: PlainDateTime, source: &str) -> EngineResult<()> {
    // Four digits read 0000 as readily as 2026, and year 0 is no year a date can print with
    // or the calendar has an agreed day in — `from="0000-01-01"` walked on into `0000-10-18`.
    // Refused where it is written, as the reference refuses it.
    if !in_printable_years(v) {
        return invalid(&format!("date: invalid year in \"{source}\""));
    }
    if v.month < 1 || v.month > 12 {
        return invalid(&format!("date: invalid month in \"{source}\""));
    }
    if v.day < 1 || v.day > days_in_month(v.year, v.month) {
        return invalid(&format!("date: invalid day in \"{source}\""));
    }
    if v.hour > 23 || v.minute > 59 || v.second > 59 {
        return invalid(&format!("date: invalid time in \"{source}\""));
    }
    Ok(())
}
