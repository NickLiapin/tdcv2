//! TDC344: `<`, `>`, `<=` or `>=` between values that have no order.
//!
//! The four compare numbers, and dates written year first ([`crate::expr::moment`]). Between
//! anything else they are false on every row, and nothing in the output says why: `Paid > Ordered`
//! over dates printed as `05/13/2024` marked no order as paid. What the config shows of that is
//! said here — the format a column prints its dates in, and a value written into the expression
//! itself.

use std::collections::BTreeMap;

use super::list_names::{body_of, name_of};
use super::{member_pool_ref, pool_member_nodes, Attrs};
use crate::date::{self, PlainDateTime};
use crate::expr::chain::chain_of;
use crate::expr::evaluate::js_number;
use crate::expr::moment::moment_of;
use crate::expr::Expr;
use crate::format::whitespace::Trimmed;
use crate::generators::imperfections::is_spikeable;
use crate::parser::ast::{Element, Kind};

/// A column that prints dates: what one looks like, and whether dates like it can be compared.
#[derive(Clone)]
pub(super) struct PrintedDate {
    sample: String,
    year_first: bool,
}

/// The columns that print dates, by every name an expression can read them under. `None` is a name
/// that says nothing: it prints something else, or two columns have it.
#[derive(Default)]
pub(super) struct DateColumns(BTreeMap<String, Option<PrintedDate>>);

/// A name, and the dates printed under it; `None` for a column that prints something else.
type Named = (String, Option<PrintedDate>);

/// Every part of it is told apart from every other, so a day in the month's place shows.
const SAMPLE: PlainDateTime = PlainDateTime {
    year: 2034,
    month: 11,
    day: 25,
    hour: 13,
    minute: 46,
    second: 58,
    millisecond: 0,
};

impl DateColumns {
    /// Every column of the config that prints dates, read from the row, from a pool or inside one.
    pub fn of(env: &Element, locale: &str) -> Self {
        let mut columns = Self::default();
        let mut by_pool: BTreeMap<String, Vec<Named>> = BTreeMap::new();
        for pool in &env.children {
            if pool.kind != Kind::OpenClose || pool.name != "pool" {
                continue;
            }
            let members = pool_member_nodes(pool);
            let fields = members.iter().flat_map(|m| dates_of(m, &by_pool, locale));
            let fields: Vec<Named> = fields.collect();
            for (field, date) in &fields {
                columns.add(field.clone(), date.clone());
                columns.add(format!("{}.{field}", name_of(pool)), date.clone());
            }
            by_pool.insert(name_of(pool).to_string(), fields);
        }
        for column in pool_member_nodes(env) {
            for (name, date) in dates_of(column, &by_pool, locale) {
                columns.add(name, date);
            }
        }
        columns
    }

    /// One name for two columns, a pool's field and the row's own, says nothing about either.
    fn add(&mut self, name: String, date: Option<PrintedDate>) {
        self.0
            .entry(name)
            .and_modify(|known| *known = None)
            .or_insert(date);
    }

    fn get<'a>(&'a self, node: &'a Expr) -> Option<(&'a str, &'a PrintedDate)> {
        let (Expr::Name(name) | Expr::Member(name)) = node else {
            return None;
        };
        Some((name, self.0.get(name)?.as_ref()?))
    }
}

/// The names one column is read by: its own, and one for each field.
fn dates_of(column: &Element, by_pool: &BTreeMap<String, Vec<Named>>, locale: &str) -> Vec<Named> {
    let name = name_of(column);
    if name.is_empty() {
        return Vec::new();
    }
    if column.name != "sequence" {
        return vec![(name.to_string(), None)];
    }
    if let Some(drawn) = member_pool_ref(column) {
        let fields = by_pool.get(&drawn).into_iter().flatten();
        let fields = fields.map(|(field, date)| (format!("{name}.{field}"), date.clone()));
        return std::iter::once((name.to_string(), None))
            .chain(fields)
            .collect();
    }
    let field_of = |part: &Element| match part.kind {
        Kind::Data => String::new(),
        _ => name_of(part).to_string(),
    };
    let parts = body_of(column);
    // Several parts are written one after another, and what they make is a text.
    let own: Vec<&&Element> = parts.iter().filter(|p| field_of(p).is_empty()).collect();
    let whole = match own[..] {
        [only] if only.attr("if").is_none() => printed_date(only, locale),
        _ => None,
    };
    let fields = parts.iter().filter(|part| !field_of(part).is_empty());
    let fields = fields.map(|part| {
        let field = format!("{name}.{}", field_of(part));
        (field, printed_date(part, locale))
    });
    std::iter::once((name.to_string(), whole))
        .chain(fields)
        .collect()
}

/// What one date generator prints; `None` when it is no date, or prints one as a number.
fn printed_date(gen: &Element, env_locale: &str) -> Option<PrintedDate> {
    let text = |name: &str| gen.attr_value(name).unwrap_or("").trimmed();
    if gen.kind == Kind::Data || gen.attr_value("type") != Some("date") {
        return None;
    }
    if gen.attr("mask").is_some() || !text("repeat").is_empty() {
        return None;
    }
    let format = Some(text("format"))
        .filter(|f| !f.is_empty())
        .unwrap_or("L");
    if has_open_bracket(format) {
        return None; // a format nobody can print has a diagnostic of its own
    }
    let locale = gen.attr_value("local").unwrap_or(env_locale);
    let sample = date::format::format(SAMPLE, Some(format), Some(locale));
    // `YYYYMMDD`, `M` and `HH` print numbers, and numbers they are to a comparison.
    if !js_number(&sample).is_nan() {
        return None;
    }
    let second = date::to_epoch_millis(SAMPLE) / 1000;
    let minute = second - i64::from(SAMPLE.second);
    let day = minute - i64::from(SAMPLE.minute * 60 + SAMPLE.hour * 3600);
    let year_first = moment_of(&sample).is_some_and(|m| [day, minute, second].contains(&m.seconds));
    Some(PrintedDate { sample, year_first })
}

/// A date printed with anything but digits in it.
///
/// `YYYY` and `YYYYMMDD` print numbers, and an anomaly multiplies those. A date measured with `of=`
/// refuses `anomaly=` for its own reason.
pub(super) fn prints_no_number(attrs: &Attrs) -> bool {
    let text = |name: &str| attrs.get(name).map_or("", String::as_str);
    let drawn = match text("type") {
        "date" => text("of").trimmed().is_empty(),
        // The two template paths the engine draws a date for itself.
        "template" => matches!(text("value"), "person.b_day" | "date.range"),
        _ => false,
    };
    let format = attrs.get("format").map_or("L", String::as_str);
    if !drawn || format.trimmed().is_empty() || has_open_bracket(format) {
        return false;
    }
    !is_spikeable(&date::format::format(SAMPLE, Some(format), Some("en")))
}

fn has_open_bracket(format: &str) -> bool {
    let mut rest = format;
    while let Some(open) = rest.find('[') {
        match rest[open..].find(']') {
            Some(close) => rest = &rest[open + close + 1..],
            None => return true,
        }
    }
    false
}

/// What TDC344 says of one comparison, message and hint: the first thing in it with no order.
pub(super) fn complaint(
    op: &str,
    left: &Expr,
    right: &Expr,
    dates: &DateColumns,
) -> Option<(String, String)> {
    if !matches!(op, "<" | ">" | "<=" | ">=") {
        return None;
    }
    column_complaint(op, left, right, dates).or_else(|| word_complaint(op, left, right))
}

/// A column whose dates cannot be compared, or that is compared with a number.
fn column_complaint(
    op: &str,
    left: &Expr,
    right: &Expr,
    dates: &DateColumns,
) -> Option<(String, String)> {
    for (side, other) in [(left, right), (right, left)] {
        let Some((column, date)) = dates.get(side) else {
            continue;
        };
        if !date.year_first {
            return Some((
                format!(
                    "\"{column}\" prints dates like {}, and \"{op}\" cannot put them in order",
                    date.sample
                ),
                format!(
                    "Dates are compared when they are written year first: give \"{column}\" \
                     format=\"YYYY-MM-DD\", or \"YYYY-MM-DD HH:mm\" to keep the time. To print it \
                     as it is, compare a second column: <gen type=\"date\" of=\"{column}\" \
                     plus=\"0d\" format=\"YYYY-MM-DD\"/>."
                ),
            ));
        }
        if is_number(other) {
            return Some((
                format!("\"{column}\" prints dates, and here \"{op}\" compares it with a number"),
                format!(
                    "Put the date in quotes: {column} {op} '2024-07-01'. Without them 2024-07-01 \
                     is a subtraction."
                ),
            ));
        }
    }
    None
}

/// A quoted text that is neither a number nor a date.
fn word_complaint(op: &str, left: &Expr, right: &Expr) -> Option<(String, String)> {
    [left, right].into_iter().find_map(|side| {
        let Expr::Str(word) = side else {
            return None;
        };
        if !js_number(word).is_nan() || moment_of(word).is_some() {
            return None;
        }
        Some((
            format!("\"{word}\" is neither a number nor a date, so \"{op}\" is false on every row"),
            "\"<\", \">\", \"<=\" and \">=\" compare numbers, and dates written year first: \
             '2024-07-01' or '2024-07-01 10:30'. To compare texts, use \"==\" or \"===\"."
                .to_string(),
        ))
    })
}

/// A number written out, or arithmetic over nothing but such numbers.
fn is_number(node: &Expr) -> bool {
    match node {
        Expr::Num(_) | Expr::Int(_) => true,
        Expr::Unary(_, operand) => is_number(operand),
        Expr::Binary(..) => {
            let chain = chain_of(node);
            is_number(chain.first) && chain.operators.iter().all(|next| is_number(next.right))
        }
        _ => false,
    }
}
