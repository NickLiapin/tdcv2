//! The typed columns a `<block>` declares, and the types they carry.
//!
//! A `<data>` with a `name` is a column; one without is decorative text and
//! columnar output ignores it. Which `<line>` it sits on does not matter — the
//! columns are every named `<data>` in document order. That keeps the text block
//! and the schema the same construct, so a config gains typed output without
//! learning a second way to describe itself.
//!
//! A column's type is resolved in one order, and the order is the point: an
//! explicit `type=` wins; failing that, the generator feeding the column is
//! asked; failing that, it is text. Nothing is ever guessed from the rendered
//! values, because that is exactly how `007` turns into `7`.

use std::collections::BTreeSet;

use crate::format::whitespace::Trimmed;
use crate::generators::{accumulate, counter, imperfections, number};
use crate::model::{Gen, Mix, Source};
use crate::output::blank_cells::BlankCells;
use crate::output::column_source::{flag_owner, named, resolve, writes_flag, MadeBy, Scope};
use crate::output::column_type::{ColumnType, TypeError};

/// One declared column: its name, the text it renders from, and its type if it
/// declared one.
#[derive(Clone, Debug)]
pub struct Declared {
    pub name: String,
    pub template: String,
    pub ty: Option<ColumnType>,
}

/// The type of a `<data>` column that declared none; `sole` is the one name its text consists of.
///
/// Asked of the generator that feeds it, and text when that does not say: we never guess from
/// values, and a string never corrupts data. The column is nullable when the config can leave its
/// cell empty — such a row is a NULL, not a reason to stop, because nobody declared the column
/// required.
///
/// A generator that repeats, and a field of a per-row pool, put several values in one cell: that is
/// a LIST of whatever a single value would have been, its elements text when they cannot be told. A
/// list has no NULL of its own, an empty cell being an empty list; its ELEMENTS are nullable where
/// one of them can be empty.
pub fn infer<'a>(
    template: &str,
    sole: Option<&str>,
    scope: &Scope<'a>,
    blanks: &BlankCells<'a>,
) -> ColumnType {
    let Some(source) = sole.and_then(|name| resolve(name, scope, blanks.pools)) else {
        return scalar("string", blanks.template(template, scope));
    };
    let kind = source
        .made
        .or_else(|| kind_of(&source.name, &source.scope, true))
        .unwrap_or("string");
    let repeats = separator_of(&source.name, &source.scope).is_some()
        || holds_flag_list(&source.name, &source.scope);
    if source.list {
        // A member that holds a list of its own is one element here, its values joined.
        return list_of(if repeats { "string" } else { kind }, blanks.value(&source));
    }
    if repeats {
        return list_of(kind, blanks.element(&source));
    }
    scalar(kind, blanks.template(template, scope))
}

fn scalar(kind: &str, nullable: bool) -> ColumnType {
    let ty = ColumnType::parse(kind).expect("an inferred type is one the parser knows");
    ColumnType { nullable, ..ty }
}

fn list_of(element: &str, nullable: bool) -> ColumnType {
    let null = if nullable { "|null" } else { "" };
    ColumnType::parse_output(&format!("[]{element}{null}"))
        .expect("an inferred type is one the parser knows")
}

/// The single sequence a template refers to, when it is exactly one substitution
/// and nothing else (`${{Id}}`).
///
/// Composite text has no single source type: `${{First}} ${{Last}}` is a
/// sentence, not a number that happens to be spelled with a space in it.
pub fn sole_reference(template: &str, inject: &str) -> Option<String> {
    let marker = inject.find('%')?;
    let prefix = &inject[..marker];
    let suffix = &inject[marker + 1..];
    let text = template.trimmed();
    if !text.starts_with(prefix) || !text.ends_with(suffix) {
        return None;
    }

    let inner = &text[prefix.len()..text.len() - suffix.len()];
    // A second marker means more than one substitution, or literal text between
    // them.
    if inner.is_empty() || inner.contains(prefix) || inner.contains('|') {
        return None;
    }
    Some(inner.trimmed().to_string())
}

/// A column's type from the generator that feeds it, or `None` when it cannot be told.
///
/// The reliable middle step: a column that came from `type="number"` with no decimals is an int64,
/// which is knowledge rather than inference. Everything uncertain returns nothing and becomes text.
/// Whether the column can be blank is [`BlankCells`]' question, not this one's.
///
/// `keep_zeros` is off for a sum: `007` is text in a column of its own, and still the number 7 when
/// it is added up.
fn kind_of(name: &str, scope: &Scope<'_>, keep_zeros: bool) -> Option<&'static str> {
    let Some(one) = named(name, scope) else {
        // A ground-truth flag column is minted by a gen's anomaly_flag or a <mix flag=>, and is
        // never declared as a <sequence> of its own.
        return flag_kind(name, scope);
    };
    match one.made_by {
        MadeBy::Field(gen) => gen_kind(gen, scope, keep_zeros),
        MadeBy::Text(_) => None,
        MadeBy::Spec(spec) => match &spec.source {
            Source::Gen(gen) => gen_kind(gen, scope, keep_zeros),
            Source::Mix(mix) => mix_kind(mix, scope, keep_zeros),
            Source::Branches(branches, _) => {
                agreed(branches.iter().map(|b| &b.gen), scope, keep_zeros)
            }
            _ => None,
        },
    }
}

/// The rules for one generator, shared between a plain sequence and a mix's cases.
fn gen_kind(gen: &Gen, scope: &Scope<'_>, keep_zeros: bool) -> Option<&'static str> {
    // Output formatting rewrites the text, so the value is no longer of its raw type.
    if gen.attrs.contains_key("mask") || gen.attrs.contains_key("case") {
        return None;
    }

    // `missing_as="NULL"` prints a WORD where the value went missing, so the column holds text —
    // calling it int64 killed the run on the first missing row.
    if let Ok(Some(missing)) = imperfections::parse_missing(&gen.attrs) {
        if missing.probability > 0.0 && !missing.token.is_empty() {
            return None;
        }
    }

    match gen.gen_type.as_str() {
        // `0000..9999` and `length="6"` ask for a width, and a number has none: `0970` would be
        // written as 970. The zeros are what the config asked for, so the column is text.
        "number" if keep_zeros && number::keeps_leading_zeros(&gen.attrs) => None,
        // A pattern draws a NUMBER from a shape — `y_range="1..30"` is a range of
        // numbers whatever the curve looks like — so it types exactly like a
        // timeseries.
        "number" | "timeseries" | "pattern" => {
            Some(if decimals(gen) > 0 { "double" } else { "int64" })
        }
        "increment" | "decrement" => {
            // A counter is whole until the config says otherwise. `value="9.99"` or
            // `step="0.50"` — the fractional steps the counters page teaches — make every
            // cell fractional, and calling that an int64 does not merely mislabel it: the
            // Parquet writer refuses the first row and the run dies, on a config that
            // prints perfectly well as text.
            let fractional =
                counter::of(&gen.attrs, gen.gen_type == "increment").is_ok_and(|c| c.decimals > 0);
            Some(if fractional { "double" } else { "int64" })
        }
        // A running total is the arithmetic of the column it reads, so its type
        // is that column's — recursively, since `of=` may name another derived
        // one. `decimals=` on the running gen itself makes it fractional
        // whatever the source was.
        "running" => {
            if decimals(gen) > 0 {
                return Some("double");
            }
            let sums = accumulate::read(&gen.attrs).as_deref() == Some("sum");
            numeric_kind(gen, scope, keep_zeros && !sums)
        }
        // A statistic's type follows the OPERATION, which is declared. Counting
        // is whole by definition; a mean, a median and a standard deviation are
        // not, whatever they are computed from; a sum, a minimum and a maximum
        // keep the source column's type, the way `running` does.
        "stat" => {
            if decimals(gen) > 0 {
                return Some("double");
            }
            match gen.attr_or("op", "").trimmed() {
                "count" => Some("int64"),
                "mean" | "median" | "stddev" => Some("double"),
                "sum" => numeric_kind(gen, scope, false),
                "min" | "max" => numeric_kind(gen, scope, keep_zeros),
                _ => None,
            }
        }
        // A formula's type is knowable exactly when the config declared how many
        // digits it wants, and not otherwise: `expr="A + 1"` is a whole number,
        // `expr="A / 2"` is not, and `expr="A > 5 ? over : under"` is a WORD. So
        // `decimals=` is the one honest signal, and without it the column stays
        // text — the same "never corrupt data" rule the rest of this file follows.
        "formula" => {
            declared_decimals(gen).map(|places| if places > 0 { "double" } else { "int64" })
        }
        // A file is a bag of whatever the file holds, so an ordinary read stays
        // text. `read="quantile"` is the exception, and not by inspection of the
        // values: the file MUST be numeric or the run refuses, so the column is a
        // number by construction.
        //
        // Which number is decided by the config alone, because this layer never
        // opens the file. `decimals="0"` is the one declaration that promises
        // whole values; without it the precision comes from the source and may be
        // fractional, so the safe numeric answer is a double.
        "file" if gen.attr_or("read", "").trimmed() == "quantile" => {
            let whole = declared_decimals(gen) == Some(0);
            Some(if whole { "int64" } else { "double" })
        }
        // The default rendering is locale-shaped (05/25/1996), not ISO, so a
        // date column is only safe to infer when the config asked for ISO.
        // Otherwise it stays text, and the author can still say type="date" if
        // they mean it.
        "date" if gen.attr("format") == Some("YYYY-MM-DD") => Some("date"),
        "template" if gen.attr_or("value", "").ends_with(".uuid") => Some("uuid"),
        _ => None,
    }
}

/// A `<mix>` column's type, when every branch agrees on one.
///
/// Deliberately strict: each case must be exactly one generator, and all of them
/// must derive to the same type. A mix of a number and a word is text, and any
/// doubt falls back to text — the rule that keeps a leading zero from being
/// optimised away.
fn mix_kind(mix: &Mix, scope: &Scope<'_>, keep_zeros: bool) -> Option<&'static str> {
    let mut gens = Vec::with_capacity(mix.cases.len());
    for case in &mix.cases {
        let [crate::model::CasePart::Gen(gen)] = case.parts.as_slice() else {
            return None;
        };
        gens.push(gen);
    }
    agreed(gens.into_iter(), scope, keep_zeros)
}

/// The one type every gen derives to, or `None` when one cannot be typed or two
/// disagree. A `<mix>`'s cases and an `if=` sequence's branches are both "one
/// of these gens per row", so both are typed by this rule. That one branch can be
/// blank and another cannot is no disagreement: the column is nullable.
fn agreed<'g>(
    mut gens: impl Iterator<Item = &'g Gen>,
    scope: &Scope<'_>,
    keep_zeros: bool,
) -> Option<&'static str> {
    // A branch that repeats puts a list in the cell, and `3,1` is no number.
    let kind = |gen: &Gen| {
        if repeats(gen) {
            None
        } else {
            gen_kind(gen, scope, keep_zeros)
        }
    };
    let first = kind(gens.next()?)?;
    gens.all(|gen| kind(gen) == Some(first)).then_some(first)
}

/// The separator of the generator feeding `name`, or `None` when it does not
/// repeat.
///
/// A list column splits its rendered text on exactly this, so the text view and
/// the typed view can never disagree about where one value ends and the next
/// begins.
pub fn separator_of(name: &str, scope: &Scope<'_>) -> Option<String> {
    let gen = named(name, scope)?.gen().filter(|gen| repeats(gen))?;
    Some(gen.attr_or("separator", ",").to_string())
}

/// Is `name` the `anomaly_flag` of a generator that repeats? Its cell holds a flag per element of
/// the value beside it.
pub fn holds_flag_list(name: &str, scope: &Scope<'_>) -> bool {
    named(name, scope).is_none()
        && flag_owner(name, scope)
            .and_then(|owner| owner.gen())
            .is_some_and(repeats)
}

/// A flag is true or false; one a branch writes per element is a list on some rows, so text.
fn flag_kind(name: &str, scope: &Scope<'_>) -> Option<&'static str> {
    let owner = flag_owner(name, scope)?;
    let lists = owner.branches().is_some_and(|branches| {
        branches
            .iter()
            .any(|branch| writes_flag(&branch.gen, name) && repeats(&branch.gen))
    });
    (!lists).then_some("bool")
}

fn repeats(gen: &Gen) -> bool {
    !gen.attr_or("repeat", "").trimmed().is_empty()
}

/// Refuse a duplicate name before anything is written — two columns cannot share
/// one.
pub fn check_unique(columns: &[Declared]) -> Result<(), TypeError> {
    let mut seen: BTreeSet<&str> = BTreeSet::new();
    for column in columns {
        if !seen.insert(&column.name) {
            return Err(TypeError(format!(
                "duplicate column name \"{}\"",
                column.name
            )));
        }
    }
    Ok(())
}

fn decimals(gen: &Gen) -> i32 {
    gen.attr_or("decimals", "0").parse::<f64>().unwrap_or(0.0) as i32
}

/// `decimals=` as the config WROTE it — `None` when it said nothing at all.
///
/// Different from [`decimals`], which reads an absent attribute as zero. Two
/// generators need the difference: a formula is typed only when the config
/// declared one, and a quantile read is whole only when it declared zero.
fn declared_decimals(gen: &Gen) -> Option<i32> {
    let raw = gen.attr_or("decimals", "");
    let text = raw.trimmed();
    if text.is_empty() {
        return None;
    }
    text.parse::<f64>()
        .ok()
        .filter(|v| v.is_finite())
        .map(|v| v as i32)
}

/// The type of a total or a statistic that keeps its source's own: a number, or not told.
fn numeric_kind(gen: &Gen, scope: &Scope<'_>, keep_zeros: bool) -> Option<&'static str> {
    let source = gen.attr_or("of", "").trimmed();
    kind_of(source, scope, keep_zeros).filter(|kind| matches!(*kind, "int64" | "double"))
}
