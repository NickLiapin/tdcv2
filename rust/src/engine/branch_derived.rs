//! A formula or a date offset standing in a BRANCH — inside a `<case>`, or as one of the
//! `<gen if="…">` branches of a sequence — rather than as a whole column.
//!
//! Of the four derived constructs, these two read nothing but their own row. So a branch can
//! have them as cheaply as a whole column can: for each row the branch holds, compute that row.
//! Before this module, a date offset in a branch lost `of=` and `plus=` without a word and drew
//! an unrelated date, and a formula stopped the run with `<gen type="formula"> is not ported
//! yet` after `check` had called the config valid.
//!
//! `running`, `stat`, a formula that reads `prev()` and a pool reference are whole columns by
//! nature, and the validator keeps them out of branches (TDC295, TDC268). They never reach here.

use super::memory::{Env, Siblings};
use super::per_row::{self, Stream};
use super::EngineResult;
use crate::date::calendar::{add_step, apply_offset, parse_column_offset, parse_offset};
use crate::date::kept::{keep_date, parts_of};
use crate::date::{format, in_printable_years};
use crate::format::whitespace::Trimmed;
use crate::generators::date_offset::{self, Instant};
use crate::generators::formula;
use crate::model::Gen;
use crate::prng::Sfc32;

/// A formula, or a date measured from another column: the two that read only their row.
pub fn is_row_local(gen: &Gen) -> bool {
    gen.gen_type == "formula" || date_offset::is_offset(&gen.gen_type, &gen.attrs)
}

/// The branch's values, one per position. The rows are the branch's own, in the order of the
/// file, so the first row that fails is the one the streaming engines name. `siblings` is where a
/// row's other columns are read from, whichever engine holds them.
pub(super) fn values(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&Stream>,
    siblings: &dyn Siblings,
    instants: Option<&mut Vec<Instant>>,
) -> EngineResult<Vec<String>> {
    let row_of = |i: usize| stream.map_or(i, |s| s.row_at(i));
    let mut out = vec![String::new(); count];
    if gen.gen_type == "formula" {
        let source = gen.attrs.get("expr").map(|s| s.trimmed()).unwrap_or("");
        if source.is_empty() {
            return Ok(out); // no expr= — the validator reports it
        }
        let decimals = formula::decimals_of(&gen.attrs)?;
        for (i, cell) in out.iter_mut().enumerate() {
            let row = row_of(i);
            // A column this row does not have leaves the cell empty, as it does for a
            // formula that is a whole column: a zero nobody generated is not an answer.
            // No previous row: `prev()` makes a formula a whole column, which TDC295 keeps
            // out of a branch.
            *cell = formula::value_at_row(
                source,
                decimals,
                row,
                &|name| siblings.has(name),
                &|name| siblings.at(name, row),
                None,
                Some(&|name| siblings.list(name, row)),
            )?
            .unwrap_or_default();
        }
        return Ok(out);
    }

    // A date offset: the same measurement the whole-column offset makes, row by row. A ranged
    // `plus=` draws its step from the row's own stream — `(seed, stream, row)` — so the step a
    // row gets does not depend on which other rows the branch holds.
    let mut stamps: Vec<Instant> = vec![None; count];
    let source = date_offset::source_of(&gen.attrs).to_string();
    let plus = gen.attrs.get("plus").map(String::as_str);
    let parsed = parse_offset(plus);
    let by_column = if parsed.is_ok() {
        None
    } else {
        parse_column_offset(plus)
    };
    let readable = by_column.as_ref().is_none_or(|by| siblings.has(&by.column));
    if siblings.has(&source) && readable && (parsed.is_ok() || by_column.is_some()) {
        let fmt = gen.attrs.get("format").map(|s| s.trimmed()).unwrap_or("");
        let fmt = if fmt.is_empty() { "L" } else { fmt };
        let parts = parts_of(Some(fmt));
        // Its own `local=` first, as the whole-column offset reads it: the branch is a different
        // builder, and a language read in one of the two and not the other printed half a
        // column in the environment's.
        let print_in = gen
            .attrs
            .get("local")
            .map(String::as_str)
            .or(env.config.locale.as_deref());
        let column = stream
            .map(|s| s.id.split('#').next().unwrap_or("").to_string())
            .unwrap_or_default();
        for i in 0..count {
            let row = row_of(i);
            let Some(text) = siblings.at(&source, row) else {
                continue;
            };
            if text.trimmed().is_empty() {
                continue;
            }
            let instant = siblings.instant(&source, row);
            let Some(start) = date_offset::start_of_row(&column, &gen.attrs, instant, &text)?
            else {
                continue;
            };
            let landed = match (&by_column, parsed) {
                (Some(by), _) => {
                    let cell = siblings.at(&by.column, row);
                    let Some(steps) =
                        date_offset::steps_from_column(&column, by, cell.as_deref(), row)?
                    else {
                        continue;
                    };
                    add_step(start, by.unit, steps)
                }
                (None, Ok(offset)) => {
                    let steps = match stream {
                        Some(s) => {
                            date_offset::draw_steps(offset, &mut per_row::row_generator(s, row))
                        }
                        None => date_offset::draw_steps(offset, prng),
                    };
                    apply_offset(start, offset, steps)
                }
                (None, Err(_)) => continue,
            };
            if !in_printable_years(landed) {
                return date_offset::outside_the_calendar(&column, row);
            }
            stamps[i] = Some(keep_date(landed, parts));
            out[i] = format::format(landed, Some(fmt), print_in);
        }
    }
    if let Some(sink) = instants {
        sink.extend(stamps);
    }
    Ok(out)
}
