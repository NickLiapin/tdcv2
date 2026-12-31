//! Walking a date range instead of drawing from it: `step=` and `weekdays=`.
//!
//! A step is EITHER a fixed span or a calendar span, and never both. The
//! distinction is not pedantry: `15m` is always 900 000 milliseconds, while
//! `1mo` is 28, 29, 30 or 31 days depending on where you start. They compose
//! within their own group — `1h30m`, `1y6mo` — and refuse to compose across it,
//! because "one month and fifteen days" depends on which is applied first, and a
//! config whose meaning turns on an invisible ordering is worse than one that
//! will not parse. Allowing the mix later is easy; changing what it already
//! means is not.

use super::{
    days_in_month, from_epoch_millis, to_epoch_millis, weekday, PlainDateTime, MS_PER_DAY,
};
use crate::format::whitespace::Trimmed;

const MS_PER_SECOND: i64 = 1000;

/// The furthest from the epoch [`add_step`] lands, in milliseconds: about 146 million years,
/// far outside any printable year, and well inside what `from_epoch_millis` can take apart
/// without overflowing.
const FAR_MS: i64 = i64::MAX / 2;

/// How far one row advances: milliseconds, or months. Exactly one is non-zero.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct StepSpec {
    pub ms: i64,
    pub months: i64,
}

/// Why a `step=` was refused.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StepError {
    /// A spelling this notation does not have.
    Syntax,
    /// A calendar unit and a fixed one in the same step.
    Mixed,
}

/// What a `step=` may say, for a diagnostic to quote.
pub const STEP_SYNTAX: &str = "15m, 1h30m, 2d, 3mo, 1y — units s, m, h, d, w, mo, y";

/// The default step of a walked axis: one day.
pub const DEFAULT_STEP: StepSpec = StepSpec {
    ms: MS_PER_DAY,
    months: 0,
};

/// Milliseconds in a fixed unit. `m` is MINUTE, as it is everywhere this
/// notation is used.
fn fixed_unit_ms(unit: &str) -> Option<i64> {
    match unit {
        "s" => Some(MS_PER_SECOND),
        "m" => Some(60 * MS_PER_SECOND),
        "h" => Some(3600 * MS_PER_SECOND),
        "d" => Some(MS_PER_DAY),
        "w" => Some(7 * MS_PER_DAY),
        _ => None,
    }
}

/// Months in a calendar unit.
///
/// `mo` rather than `m` because `m` is already the minute, and rather than `M`
/// because the difference between three minutes and three months would then rest
/// on the case of one letter — a distinction no reader checks and no tool that
/// normalizes case preserves.
fn calendar_unit_months(unit: &str) -> Option<i64> {
    match unit {
        "mo" => Some(1),
        "y" => Some(12),
        _ => None,
    }
}

/// The longest step, in milliseconds or months: 285 thousand years. Past the whole numbers a
/// double holds the five implementations would each walk it their own way.
const MAX_SAFE: i64 = 9_007_199_254_740_991;

/// `step="15m"`, `step="1h30m"`, `step="3mo"`, `step="2"` — how far a row moves.
///
/// A bare number means DAYS, the default unit, so `step="2"` is every other day.
/// A unit may appear once: `1h30m1h` is a typo, and summing it would hide the
/// typo rather than report it.
pub fn parse_step(raw: Option<&str>) -> Result<StepSpec, StepError> {
    let value = raw.unwrap_or("").trimmed().to_ascii_lowercase();
    if value.is_empty() {
        return Ok(DEFAULT_STEP);
    }
    if value.chars().all(|c| c.is_ascii_digit()) {
        let days: i64 = value.parse().map_err(|_| StepError::Syntax)?;
        return if (1..=MAX_SAFE / MS_PER_DAY).contains(&days) {
            Ok(StepSpec {
                ms: days * MS_PER_DAY,
                months: 0,
            })
        } else {
            Err(StepError::Syntax)
        };
    }

    let mut ms = 0i64;
    let mut months = 0i64;
    let mut seen: Vec<String> = Vec::new();
    let bytes = value.as_bytes();
    let mut at = 0usize;
    while at < bytes.len() {
        let digits_from = at;
        while at < bytes.len() && bytes[at].is_ascii_digit() {
            at += 1;
        }
        if at == digits_from {
            return Err(StepError::Syntax);
        }
        let count: i64 = value[digits_from..at]
            .parse()
            .map_err(|_| StepError::Syntax)?;

        let unit_from = at;
        while at < bytes.len() && bytes[at].is_ascii_alphabetic() {
            at += 1;
        }
        let unit = &value[unit_from..at];
        if unit.is_empty() {
            return Err(StepError::Syntax);
        }
        if seen.iter().any(|u| u == unit) {
            return Err(StepError::Syntax);
        }
        seen.push(unit.to_string());

        // Saturating, so a step too long to hold stays too long rather than wrapping into
        // a short one — or into zero, which reads as no step at all.
        if let Some(per) = fixed_unit_ms(unit) {
            ms = ms.saturating_add(count.saturating_mul(per));
        } else if let Some(per) = calendar_unit_months(unit) {
            months = months.saturating_add(count.saturating_mul(per));
        } else {
            return Err(StepError::Syntax);
        }
        if ms.saturating_add(months) > MAX_SAFE {
            return Err(StepError::Syntax);
        }
    }

    if ms > 0 && months > 0 {
        return Err(StepError::Mixed);
    }
    if ms == 0 && months == 0 {
        return Err(StepError::Syntax);
    }
    Ok(StepSpec { ms, months })
}

/// `start` advanced by `n` steps.
///
/// A calendar month has no fixed length, so stepping by month or year keeps the
/// DAY OF MONTH and clamps it to the last day of a shorter one: 31 January plus
/// one month is 28 February, not 3 March. That is the same rule
/// `subtract_utc_years` already applies to `person.b_day`, so the engine answers
/// one way about calendars rather than two.
///
/// The arithmetic saturates instead of wrapping. A distance read from a column, or a long
/// walk by a long step, can overflow, and a wrapped sum lands on an ordinary-looking date
/// with nothing to say it is wrong; saturated, it lands far outside the calendar, where the
/// caller's printable-years check refuses it out loud.
pub fn add_step(start: PlainDateTime, step: StepSpec, n: i64) -> PlainDateTime {
    if step.months == 0 {
        let ms = to_epoch_millis(start).saturating_add(n.saturating_mul(step.ms));
        return from_epoch_millis(ms.clamp(-FAR_MS, FAR_MS));
    }
    let months = (i64::from(start.year) * 12 + i64::from(start.month - 1))
        .saturating_add(n.saturating_mul(step.months));
    let year = i32::try_from(months.div_euclid(12)).unwrap_or(if months < 0 {
        i32::MIN
    } else {
        i32::MAX
    });
    let month = months.rem_euclid(12) as i32 + 1;
    PlainDateTime {
        year,
        month,
        day: start.day.min(days_in_month(year, month)),
        ..start
    }
}

/// How many steps fit in `start..end`, counting both ends.
///
/// Computed rather than counted, because a second-by-second span of a century is
/// a number no loop should walk. A fixed step divides; a calendar one is
/// estimated from the month difference and corrected by at most one, which is
/// what the clamping in `add_step` can cost.
pub fn steps_between(start: PlainDateTime, end: PlainDateTime, step: StepSpec) -> i64 {
    if step.months == 0 {
        let span = to_epoch_millis(end) - to_epoch_millis(start);
        return if span < 0 { 1 } else { span / step.ms + 1 };
    }
    let months =
        i64::from(end.year - start.year) * 12 + i64::from(end.month) - i64::from(start.month);
    let mut n = months.div_euclid(step.months);
    if n < 0 {
        return 1;
    }
    if to_epoch_millis(add_step(start, step, n)) > to_epoch_millis(end) {
        n -= 1;
    }
    n + 1
}

/// True when every row of this step lands on the same weekday.
///
/// A calendar step does, and so does any whole number of weeks — `14d` as much
/// as `2w`, which a test on the unit's NAME would have missed. A weekday filter
/// over such a step matches every row or none, so it is refused rather than
/// silently producing a full column or an empty one.
pub fn fixes_weekday(step: StepSpec) -> bool {
    step.months > 0 || step.ms % (7 * MS_PER_DAY) == 0
}

const WEEKDAYS: [&str; 7] = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

/// What a `weekdays=` may say, for a diagnostic to quote.
pub fn weekday_names() -> String {
    WEEKDAYS.join(", ")
}

/// `weekdays="mon..fri"` or `weekdays="sun,wed"` — which weekdays an axis keeps.
///
/// `..` is the range operator everywhere else in the language, so it is the range
/// operator here. A SPAN wraps: `fri..mon` is Friday, Saturday, Sunday, Monday,
/// because a week is a circle and refusing to go round it would make half the
/// spans unwritable. Returns `None` on a name it does not know, so the caller can
/// say which.
pub fn parse_weekdays(raw: Option<&str>) -> Option<[bool; 7]> {
    let value = raw.unwrap_or("").trimmed().to_ascii_lowercase();
    if value.is_empty() {
        return None;
    }
    let mut keep = [false; 7];
    for part in value.split(',') {
        let span = part.trimmed();
        if span.is_empty() {
            return None;
        }
        match span.find("..") {
            None => keep[WEEKDAYS.iter().position(|d| *d == span)?] = true,
            Some(at) => {
                let first = WEEKDAYS.iter().position(|d| *d == span[..at].trimmed())?;
                let last = WEEKDAYS
                    .iter()
                    .position(|d| *d == span[at + 2..].trimmed())?;
                let mut day = first;
                loop {
                    keep[day] = true;
                    if day == last {
                        break;
                    }
                    day = (day + 1) % 7;
                }
            }
        }
    }
    Some(keep)
}

/// The weekday of a date, 0 = Sunday, matching [`parse_weekdays`].
pub fn weekday_of(value: PlainDateTime) -> usize {
    weekday(value)
}

/// A drawn offset: `lo..hi` steps of one unit. `lo == hi` is a fixed offset.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct OffsetSpec {
    pub lo: i64,
    pub hi: i64,
    /// One step, as `add_step` takes it — so the calendar clamping is shared.
    pub unit: StepSpec,
}

/// Why a `plus=` was refused.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum OffsetError {
    /// A spelling this notation does not have.
    Syntax,
    /// The low bound is above the high one.
    Order,
}

/// What a `plus=` may say, for a diagnostic to quote.
pub const OFFSET_SYNTAX: &str =
    "7d, 3..10d, 1..3mo, -5..-1d, or a column holding the number: Dur m — units s, m, h, d, w, mo, y";

/// `plus="3..10d"`, `plus="7d"`, `plus="-5..-1d"`, `plus="1..3mo"`.
///
/// A bare number means DAYS, matching `step=`. The low bound may not exceed the
/// high one: `10..3d` is a typo, and silently swapping it would hide the typo
/// rather than report it.
///
/// The unit sits at the end rather than on both sides because `3d..10d` invites
/// two DIFFERENT units, and "three days to two months" has no whole number of
/// steps to draw.
pub fn parse_offset(raw: Option<&str>) -> Result<OffsetSpec, OffsetError> {
    let value = raw.unwrap_or("").trimmed().to_ascii_lowercase();
    if value.is_empty() {
        return Err(OffsetError::Syntax);
    }
    // The unit, if any, is the trailing run of letters; the rest is `lo` or `lo..hi`.
    let split = value
        .find(|c: char| c.is_ascii_alphabetic())
        .unwrap_or(value.len());
    let (numbers, unit_name) = value.split_at(split);
    let unit_name = if unit_name.is_empty() { "d" } else { unit_name };

    let (lo_text, hi_text) = match numbers.find("..") {
        Some(at) => (&numbers[..at], &numbers[at + 2..]),
        None => (numbers, numbers),
    };
    let lo = parse_bound(lo_text)?;
    let hi = parse_bound(hi_text)?;
    if lo > hi {
        return Err(OffsetError::Order);
    }

    let unit = match fixed_unit_ms(unit_name) {
        Some(ms) => StepSpec { ms, months: 0 },
        None => match calendar_unit_months(unit_name) {
            Some(months) => StepSpec { ms: 0, months },
            None => return Err(OffsetError::Syntax),
        },
    };
    // One of the two is zero, so their sum is the length of one step.
    if lo.abs().max(hi.abs()) > MAX_SAFE / (unit.ms + unit.months) {
        return Err(OffsetError::Syntax);
    }
    Ok(OffsetSpec { lo, hi, unit })
}

/// One bound of an offset: an optional minus and at least one digit, nothing else.
fn parse_bound(text: &str) -> Result<i64, OffsetError> {
    let digits = text.strip_prefix('-').unwrap_or(text);
    if digits.is_empty() || !digits.chars().all(|c| c.is_ascii_digit()) {
        return Err(OffsetError::Syntax);
    }
    match text.parse::<i64>() {
        Ok(n) if n.unsigned_abs() <= MAX_SAFE as u64 => Ok(n),
        _ => Err(OffsetError::Syntax),
    }
}

/// `plus="Dur m"`: the distance read from a column, row by row, in one unit.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ColumnOffset {
    pub column: String,
    /// `-1` for `plus="-Lead d"`, which measures backwards.
    pub sign: i64,
    pub unit: StepSpec,
}

/// `plus="Dur m"`, `plus="-Lead d"`, `plus="Shift.hours h"` — how far, from a column.
///
/// The end of an appointment is its start plus ITS OWN length, and a length that
/// differs per row could not be said: a literal is the same distance on every row,
/// and a range is drawn, not read. A name followed by a unit reads the distance
/// from that column instead. A bare name means days, as a bare number does.
/// `None` when `raw` is not this shape — it may still be a literal, which
/// [`parse_offset`] reads first. The shape is the reference's
/// `^(-?)([A-Za-z_][A-Za-z0-9_.]*)(?: +([Mm][Oo]|[SsMmHhDdWwYy]))?$`.
pub fn parse_column_offset(raw: Option<&str>) -> Option<ColumnOffset> {
    let value = raw.unwrap_or("").trimmed();
    let (sign, rest) = match value.strip_prefix('-') {
        Some(rest) => (-1, rest),
        None => (1, value),
    };
    let (column, unit_name) = match rest.find(' ') {
        Some(at) => (&rest[..at], rest[at..].trim_start_matches(' ')),
        None => (rest, "d"),
    };
    let mut chars = column.chars();
    let first_ok = chars
        .next()
        .is_some_and(|c| c.is_ascii_alphabetic() || c == '_');
    if !first_ok || !chars.all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '.') {
        return None;
    }
    let unit_name = unit_name.to_ascii_lowercase();
    if unit_name != "mo" && !(unit_name.len() == 1 && "smhdwy".contains(unit_name.as_str())) {
        return None;
    }
    let unit = match fixed_unit_ms(&unit_name) {
        Some(ms) => StepSpec { ms, months: 0 },
        None => StepSpec {
            ms: 0,
            months: calendar_unit_months(&unit_name)?,
        },
    };
    Some(ColumnOffset {
        column: column.to_string(),
        sign,
        unit,
    })
}

/// The source date moved by `n` steps of the offset's unit.
pub fn apply_offset(start: PlainDateTime, offset: OffsetSpec, n: i64) -> PlainDateTime {
    add_step(start, offset.unit, n)
}

#[cfg(test)]
mod offset_tests {
    use super::*;

    #[test]
    fn an_offset_is_read_the_way_the_reference_reads_it() {
        assert_eq!(parse_offset(Some("3..10d")).unwrap().lo, 3);
        assert_eq!(parse_offset(Some("3..10d")).unwrap().hi, 10);
        assert_eq!(parse_offset(Some("7d")).unwrap().lo, 7);
        // A bare number means days, matching `step=`.
        assert_eq!(parse_offset(Some("45")).unwrap().unit.ms, MS_PER_DAY);
        assert_eq!(parse_offset(Some("1..3mo")).unwrap().unit.months, 1);
        assert_eq!(parse_offset(Some("-5..-1d")).unwrap().lo, -5);
        // Largest first is a typo, not a range to be turned around silently.
        assert_eq!(parse_offset(Some("10..3d")), Err(OffsetError::Order));
        assert_eq!(parse_offset(Some("3q")), Err(OffsetError::Syntax));
        assert_eq!(parse_offset(Some("")), Err(OffsetError::Syntax));
        assert_eq!(parse_offset(None), Err(OffsetError::Syntax));
    }
}
