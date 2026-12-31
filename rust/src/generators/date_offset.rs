//! `<gen type="date" of="Admitted" plus="3..10d">` — a date measured from another date.
//!
//! The interval is in almost every real record — admitted and discharged, ordered
//! and shipped, issued and expires, the start and end of a shift — and it could
//! not be said at all. Two independent date columns put the discharge BEFORE the
//! admission on a third of the rows, and the workaround people reach for,
//! non-overlapping windows ("admitted in January, discharged April to June"),
//! throws away exactly what the interval is for: its length, and how that length
//! is distributed. "Most stay a week, a few stay months" had no way to be written.
//!
//! A generator sees no other column, by design — that is what makes a column's
//! values a function of the seed and the row index alone. This reads a sibling,
//! so it is resolved in the engine beside `running` and `stat`, in declaration
//! order, which is also why `of=` must name a column declared ABOVE it.

use std::collections::BTreeMap;

use crate::date::calendar::{
    add_step, apply_offset, parse_column_offset, parse_offset, ColumnOffset, OffsetSpec,
};
use crate::date::kept::{drawn_date, keep_date, parts_of};
use crate::date::{format, in_printable_years, parse, PlainDateTime};
use crate::engine::{invalid, EngineResult};
use crate::format::whitespace::Trimmed;
use crate::generators::rand;
use crate::prng::{seekable, Sfc32};

/// The column this date is measured from, or `""` when the generator did not say.
pub fn source_of(attrs: &BTreeMap<String, String>) -> &str {
    attrs.get("of").map(|s| s.trimmed()).unwrap_or("")
}

/// True when this `<gen type="date">` is an offset rather than a draw.
pub fn is_offset(gen_type: &str, attrs: &BTreeMap<String, String>) -> bool {
    gen_type == "date" && !source_of(attrs).is_empty()
}

/// The date behind a cell: its instant, [`NO_DATE`], or `None` when no date generator made the cell
/// and its text is all there is to read.
pub type Instant = Option<i64>;

/// The cell came from a date generator and holds no date: `missing=` blanked it. Not the same as
/// no instant at all: `missing_as="N/A"` prints a word nobody may mistake for a date that TDC
/// failed to read. No date has this value: it lies outside every calendar.
pub const NO_DATE: i64 = i64::MIN;

/// An offset column: the rendered cells, and the instants behind them when a
/// third column measures from this one.
pub type OffsetColumn = (Vec<Option<String>>, Option<Vec<Instant>>);

/// The offset column, and its own instants when a third column measures from it.
///
/// A RANGED `plus=` draws each row's step from the column's own stream keyed by the
/// row — see [`offset_steps`] — and `plus="7d"` is a fixed distance that draws nothing.
///
/// A row whose source is empty — outside a parent filter, or a source that was
/// itself filtered — stays empty. There is no date to measure from, and inventing
/// one would put a value in a cell the config said should have none.
///
/// `kept` is the `parent=` filter: the caller blanks the rows it rejects afterwards,
/// and a row about to be blanked has no date to refuse for leaving the calendar.
#[allow(clippy::too_many_arguments)]
pub fn build(
    name: &str,
    attrs: &BTreeMap<String, String>,
    source: &[Option<String>],
    instants: Option<&[Instant]>,
    count: usize,
    seed: &str,
    locale: Option<&str>,
    keep_instants: bool,
    columns: &BTreeMap<String, Vec<Option<String>>>,
    kept: &dyn Fn(usize) -> bool,
) -> EngineResult<OffsetColumn> {
    let plus = attrs.get("plus").map(String::as_str);
    let parsed = parse_offset(plus);
    let by_column = if parsed.is_ok() {
        None
    } else {
        parse_column_offset(plus)
    };
    let distance = by_column.as_ref().and_then(|c| columns.get(&c.column));
    // A bad plus=, or a column nobody declared, is a diagnostic, not a crash.
    if (parsed.is_err() && by_column.is_none()) || (by_column.is_some() && distance.is_none()) {
        return Ok((vec![None; count], None));
    }

    let fmt = attrs.get("format").map(|s| s.trimmed()).unwrap_or("");
    let fmt = if fmt.is_empty() { "L" } else { fmt };
    // Its own `local=` first, as on any other date: the offset is a date this column prints,
    // and the language it prints in is the column's to choose, not the environment's.
    let print_in = attrs.get("local").map(String::as_str).or(locale);
    let mut values: Vec<Option<String>> = vec![None; count];
    // An offset is itself a date this engine produced, so it keeps its own value
    // when a THIRD column measures from it — signed, expires a year later, remind
    // a month before that.
    let mut own: Option<Vec<Instant>> = keep_instants.then(|| vec![None; count]);
    let parts = if keep_instants {
        parts_of(Some(fmt))
    } else {
        0
    };

    for (i, cell) in values.iter_mut().enumerate().take(count) {
        let Some(text) = source.get(i).and_then(Option::as_deref) else {
            continue;
        };
        if text.trimmed().is_empty() {
            continue;
        }
        let instant = instants.and_then(|kept| kept.get(i).copied().flatten());
        let Some(start) = start_of_row(name, attrs, instant, text)? else {
            continue;
        };
        let landed = match (&by_column, distance, parsed) {
            (Some(by), Some(distance), _) => {
                let cell = distance.get(i).and_then(Option::as_deref);
                let Some(steps) = steps_from_column(name, by, cell, i)? else {
                    continue;
                };
                add_step(start, by.unit, steps)
            }
            (_, _, Ok(offset)) => apply_offset(start, offset, offset_steps(offset, seed, name, i)),
            _ => continue,
        };
        if !in_printable_years(landed) {
            // A row the parent filter blanks has no date to refuse.
            if !kept(i) {
                continue;
            }
            return outside_the_calendar(name, i);
        }
        if let Some(sink) = own.as_mut() {
            sink[i] = Some(keep_date(landed, parts));
        }
        *cell = Some(format::format(landed, Some(fmt), print_in));
    }
    Ok((values, own))
}

/// The refusal for an offset that carries row `i` past year 1 or year 9999.
///
/// Refused rather than printed: a four-digit year has no spelling for year 0 or year 10000,
/// and the calendar has no agreed day before year 1, so the answers that came out there —
/// `0000`, `00-1`, `10002`, a day apart between two implementations — were not dates anyone
/// could use.
pub fn outside_the_calendar<T>(column: &str, i: usize) -> EngineResult<T> {
    invalid(&format!(
        "date offset (\"{column}\"): on row {} the date lands outside the years 1 to 9999, \
         and a date prints with a four-digit year. Shorten plus=, or keep the column it is \
         measured from further from the edge of the calendar.",
        i + 1
    ))
}

/// The date a row is measured FROM, or `None` when the row has none.
///
/// Three readings, in this order:
///
/// 1. **The instant the cell was printed from.** A date this engine generated is
///    remembered, so the offset works from the value and `format=` is free to be
///    anything at all — the cell may read `March 2` or `02.03.2026` and the
///    arithmetic is the same either way.
/// 2. **A date generator's cell with no date in it** ([`NO_DATE`]). `missing="0.1"`
///    blanked it, perhaps with a word (`missing_as="N/A"`). The offset has nothing
///    to measure and the cell stays empty.
/// 3. **The text, read as ISO.** A cell no date generator made — a line of a file, a
///    word of a list — has only its spelling. The ISO form has one reading in every
///    locale, so it is accepted; anything else is refused rather than guessed at,
///    because `02/03/2026` is the 2nd of March in one locale and the 3rd of February
///    in another.
///
/// Asked cell by cell, because one column can hold both kinds: one `<case>` draws a date and the
/// other prints a fixed one.
pub fn start_of_row(
    name: &str,
    attrs: &BTreeMap<String, String>,
    instant: Instant,
    text: &str,
) -> EngineResult<Option<PlainDateTime>> {
    match instant {
        Some(NO_DATE) => return Ok(None),
        Some(kept) => return Ok(Some(drawn_date(kept))),
        None => {}
    }
    match parse::date_time(text.trimmed()) {
        Ok(parsed) => Ok(Some(parsed.value)),
        Err(_) => invalid(&format!(
            "date offset (\"{name}\"): \"{text}\" in column \"{}\" is not a date this can \
             measure from. A date TDC generated carries its own value and any format= works; \
             one read from a file or a pack has only its text, and only the ISO form \
             (YYYY-MM-DD) means the same thing in every locale.",
            source_of(attrs)
        )),
    }
}

/// The largest whole number every implementation reads exactly — JavaScript's safe integer.
const MAX_SAFE: u64 = 9_007_199_254_740_991;

/// How many steps row `i` moves when `plus=` names a column, or `None` when its
/// cell is empty — `missing=` blanked it, or a parent filter left the row without
/// one — and the date stays empty with it, as it does when the date it is
/// measured from is missing.
///
/// Only a whole number is a distance. A decimal is refused rather than rounded:
/// `1.5` hours is ninety minutes, and silently landing on one or two hours would
/// put a wrong time in a column that looks right. No draw is taken, so adding
/// such a column moves no other value.
pub fn steps_from_column(
    name: &str,
    offset: &ColumnOffset,
    cell: Option<&str>,
    i: usize,
) -> EngineResult<Option<i64>> {
    let text = cell.unwrap_or("").trimmed();
    if text.is_empty() {
        return Ok(None);
    }
    let digits = text.strip_prefix('-').unwrap_or(text);
    let whole = !digits.is_empty() && digits.bytes().all(|b| b.is_ascii_digit());
    match whole
        .then(|| text.parse::<i64>().ok())
        .flatten()
        .filter(|n| n.unsigned_abs() <= MAX_SAFE)
    {
        Some(n) => Ok(Some(offset.sign * n)),
        None => invalid(&format!(
            "date offset (\"{name}\"): \"{text}\" in column \"{}\" on row {} is not a whole \
             number. plus= reads the distance from that column, so it has to hold one — 15, -3, \
             120; for a fraction of an hour, count in minutes.",
            offset.column,
            i + 1
        )),
    }
}

/// How many steps row `i` of the offset column `column` moves under a ranged `plus=`.
///
/// The draw comes from the column's own stream keyed by the row — the scheme every other drawn
/// column uses. It used to come from the one stream the in-memory engine threads through the
/// whole config, in declaration order, which had two costs: another ranged offset added ABOVE
/// moved every value here, and row 5,000,000 could not be computed without the 4,999,999 before
/// it, so a config holding a date offset could not stream at all.
pub fn offset_steps(offset: OffsetSpec, seed: &str, column: &str, i: usize) -> i64 {
    draw_steps(
        offset,
        &mut seekable::generator(seed, column, i32::try_from(i).unwrap_or(i32::MAX)),
    )
}

/// The date row `row` of an offset lands on, measured from row `row` of its source and nothing
/// else — what the streaming engines compute a row at a time, with the draw the in-memory
/// engine makes for the same row, so the bytes are the same.
///
/// `name` is the column the messages name, `stream` the one a ranged `plus=` draws from (the
/// column itself, or a branch's own stream). `read` is a sibling's text on this row, `None`
/// for a column that does not exist or has no value here; `instant` is the date behind that text.
/// `None` back means the row has no date — no source, no distance, or a `plus=` the validator
/// reports.
#[allow(clippy::too_many_arguments)]
pub fn landed_at(
    name: &str,
    stream: &str,
    attrs: &BTreeMap<String, String>,
    seed: &str,
    row: usize,
    read: &dyn Fn(&str) -> EngineResult<Option<String>>,
    instant: &dyn Fn(&str) -> EngineResult<Instant>,
) -> EngineResult<Option<PlainDateTime>> {
    let of = source_of(attrs);
    let plus = attrs.get("plus").map(String::as_str);
    let parsed = parse_offset(plus);
    let by_column = if parsed.is_ok() {
        None
    } else {
        parse_column_offset(plus)
    };
    if parsed.is_err() && by_column.is_none() {
        return Ok(None);
    }
    let Some(text) = read(of)? else {
        return Ok(None);
    };
    if text.trimmed().is_empty() {
        return Ok(None);
    }
    let Some(start) = start_of_row(name, attrs, instant(of)?, &text)? else {
        return Ok(None);
    };
    let landed = match (&by_column, parsed) {
        (Some(by), _) => {
            let cell = read(&by.column)?;
            let Some(steps) = steps_from_column(name, by, cell.as_deref(), row)? else {
                return Ok(None);
            };
            add_step(start, by.unit, steps)
        }
        (None, Ok(offset)) => apply_offset(start, offset, offset_steps(offset, seed, stream, row)),
        (None, Err(_)) => return Ok(None),
    };
    if !in_printable_years(landed) {
        return outside_the_calendar(name, row);
    }
    Ok(Some(landed))
}

/// How many steps this row moves.
///
/// A fixed offset takes no draw, which is what lets `plus="7d"` be added to a
/// config without shifting any other column. A range takes one, or two when it
/// holds more steps than one draw can name (see `rand::offset`).
pub fn draw_steps(offset: OffsetSpec, prng: &mut Sfc32) -> i64 {
    if offset.lo == offset.hi {
        return offset.lo;
    }
    // Wide enough for any two bounds `plus=` parses: `-9e18..9e18` spans more than an i64
    // holds, and the step drawn from it is still one.
    let span = i128::from(offset.hi) - i128::from(offset.lo) + 1;
    let pick = rand::offset(prng, span);
    i64::try_from(i128::from(offset.lo) + pick).unwrap_or(offset.hi)
}
