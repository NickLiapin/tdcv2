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

use std::borrow::Cow;
use std::collections::BTreeSet;

use crate::model::{Config, Gen, Item, Mix, SequenceSpec, Source};
use crate::output::column_type::{ColumnType, Kind, TypeError};

/// One declared column: its name, the text it renders from, and its type if it
/// declared one.
#[derive(Clone, Debug)]
pub struct Declared {
    pub name: String,
    pub template: String,
    pub ty: Option<ColumnType>,
}

/// What a `${{…}}` reference reads: the name to type, the config whose
/// sequences it lives among, and whether the config can leave its cell empty.
pub struct ColumnSource<'a> {
    pub name: String,
    pub config: Cow<'a, Config>,
    /// `parent=` or an `if=` with no fallback somewhere on the way.
    pub blank: bool,
    /// A per-row pool's field: the column is a LIST of what `name` would be.
    pub list: bool,
}

/// A column's type, resolved.
///
/// `None` for a column with no declared type whose source cannot be told
/// confidently — the caller falls back to text, which never corrupts anything.
///
/// A cell the config may leave empty (`parent=`, an `if=` with no fallback) is
/// a NULL rather than a reason to stop: the column was never declared
/// required. A list has no NULL of its own — an empty cell is an empty list.
pub fn resolve(column: &Declared, config: &Config) -> Option<ColumnType> {
    if let Some(ty) = &column.ty {
        return Some(ty.clone());
    }
    let source = column_source(&column.template, config)?;
    let ty = derive_output(&source.name, &source.config);
    // `Lines.qty` reads one value per member of the row's own pool: a list of whatever `qty`
    // is — of text when that is itself a list, since a list of lists has no column. A list has
    // no NULL of its own: a row with no members is an empty list.
    if source.list {
        let element = ty
            .filter(|t| !t.is_repeated())
            .map_or_else(|| "string".to_string(), |t| spell(&t));
        return ColumnType::parse_output(&format!("[]{element}")).ok();
    }
    if !source.blank {
        return ty;
    }
    match ty {
        None => ColumnType::parse("string|null").ok(),
        Some(ty) if ty.is_repeated() => Some(ty),
        Some(mut ty) => {
            ty.nullable = true;
            Some(ty)
        }
    }
}

/// The source a column's template reads, when it is exactly one reference.
pub fn column_source<'a>(template: &str, config: &'a Config) -> Option<ColumnSource<'a>> {
    let inject = config.inject.as_deref().unwrap_or("${{%}}");
    let name = sole_reference(template, inject)?;
    follow(&name, Cow::Borrowed(config))
}

/// Follow `name` to the spec that feeds it.
///
/// A plain name is itself; `Ref.field` steps through a pool reference into the
/// pool's own sequences (and on, for `Seen.at.city`), or into a compound
/// sequence's named field. `None` when a step leads nowhere — the caller then
/// falls back to text.
fn follow<'a>(name: &str, config: Cow<'a, Config>) -> Option<ColumnSource<'a>> {
    if let Some(own) = spec_named(name, &config) {
        let blank = can_be_blank(own);
        return Some(ColumnSource {
            name: name.to_string(),
            config,
            blank,
            list: false,
        });
    }
    let Some((head_name, rest)) = name.split_once('.') else {
        return Some(ColumnSource {
            name: name.to_string(),
            config,
            blank: false,
            list: false,
        });
    };
    let head = spec_named(head_name, &config)?;
    if let Source::RowPool(row_pool) = &head.source {
        let mut scope = config.as_ref().clone();
        scope.sequences = row_pool.pool.sequences.clone();
        let inner = follow(rest, Cow::Owned(scope))?;
        return Some(ColumnSource {
            list: true,
            ..inner
        });
    }
    let blank = can_be_blank(head);
    if let Source::Gen(gen) = &head.source {
        if gen.gen_type == "pool" {
            let target = gen.attr_or("value", "").trim();
            let pool = config.pools.iter().find(|pool| pool.name == target)?;
            let mut scope = config.as_ref().clone();
            scope.sequences = pool.sequences.clone();
            let inner = follow(rest, Cow::Owned(scope))?;
            return Some(ColumnSource {
                blank: inner.blank || blank,
                ..inner
            });
        }
    }
    let field = match &head.source {
        Source::Fields(fields) => fields.iter().find(|f| f.name == rest),
        Source::Items(items) => items.iter().find_map(|item| match item {
            Item::Field(f) if f.name == rest => Some(f),
            _ => None,
        }),
        _ => None,
    }?;
    // The field is typed as a sequence of its own, beside the ones it may read.
    let own = SequenceSpec {
        name: rest.to_string(),
        parent: None,
        source: Source::Gen(field.gen.clone()),
        distinct_groups: Vec::new(),
        uniq: false,
    };
    let mut scope = config.as_ref().clone();
    scope.sequences.insert(0, own);
    Some(ColumnSource {
        name: rest.to_string(),
        config: Cow::Owned(scope),
        blank,
        list: false,
    })
}

/// A sequence whose cell the config itself may leave empty on some rows.
fn can_be_blank(spec: &SequenceSpec) -> bool {
    if spec.parent.is_some() {
        return true;
    }
    matches!(&spec.source, Source::Branches(branches, _) if branches.iter().all(|b| b.if_expr.is_some()))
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
    let text = template.trim();
    if !text.starts_with(prefix) || !text.ends_with(suffix) {
        return None;
    }

    let inner = &text[prefix.len()..text.len() - suffix.len()];
    // A second marker means more than one substitution, or literal text between
    // them.
    if inner.is_empty() || inner.contains(prefix) || inner.contains('|') {
        return None;
    }
    Some(inner.trim().to_string())
}

/// The type of a column fed by `name`, as a LIST when its generator repeats.
///
/// A repeating generator puts several values in one cell, so the column is a
/// list of whatever one value would have been. When the element cannot be typed
/// the list survives anyway — `repeat` says this IS a list, and flattening it
/// back into comma-joined text would throw away structure that is known for
/// certain.
pub fn derive_output(name: &str, config: &Config) -> Option<ColumnType> {
    let element = derive(name, config);
    if separator_of(name, config).is_none() {
        return element;
    }
    let inner = match &element {
        Some(ty) => spell(ty),
        None => element_fallback(name, config),
    };
    ColumnType::parse_output(&format!("[]{inner}")).ok()
}

/// A column's type from the generator that feeds it, or `None` when it cannot be
/// told.
///
/// The reliable middle step: a column that came from `type="number"` with no
/// decimals is an int64, which is knowledge rather than inference. Everything
/// uncertain returns nothing and becomes text.
pub fn derive(name: &str, config: &Config) -> Option<ColumnType> {
    // A ground-truth flag column is minted by a gen's anomaly_flag or a
    // <mix flag=>, and is never declared as a <sequence> of its own — so it has
    // to be found by looking.
    for spec in &config.sequences {
        if let Source::Mix(mix) = &spec.source {
            if mix.flag.as_deref().map(str::trim) == Some(name) {
                return ColumnType::parse("bool").ok();
            }
        }
        for gen in gens_of(spec) {
            if gen.attr("anomaly_flag").map(str::trim) == Some(name) {
                return ColumnType::parse("bool").ok();
            }
        }
    }

    let named = spec_named(name, config)?;
    match &named.source {
        Source::Mix(mix) => derive_mix(mix, config),
        Source::Gen(gen) => derive_gen(gen, config),
        Source::Branches(branches, _) => agreed(branches.iter().map(|b| &b.gen), config),
        _ => None,
    }
}

/// The rules for one generator, shared between a plain sequence and a mix's
/// cases.
fn derive_gen(gen: &Gen, config: &Config) -> Option<ColumnType> {
    // Output formatting rewrites the text, so the value is no longer of its raw
    // type.
    if gen.attrs.contains_key("mask") || gen.attrs.contains_key("case") {
        return None;
    }

    let nullable = gen.attr("missing").is_some_and(positive);
    // `missing_as="NULL"` prints a WORD where the value went missing, so the
    // column holds text — calling it int64 killed the run on the first missing
    // row.
    if nullable && !gen.attr_or("missing_as", "").is_empty() {
        return None;
    }

    match gen.gen_type.as_str() {
        // A pattern draws a NUMBER from a shape — `y_range="1..30"` is a range of
        // numbers whatever the curve looks like — so it types exactly like a
        // timeseries.
        "number" | "timeseries" | "pattern" => {
            with_nullable(if decimals(gen) > 0 { "double" } else { "int64" }, nullable)
        }
        "increment" | "decrement" => {
            // A counter is whole until the config says otherwise. `value="9.99"` or
            // `step="0.50"` — the fractional steps the counters page teaches — make every
            // cell fractional, and calling that an int64 does not merely mislabel it: the
            // Parquet writer refuses the first row and the run dies, on a config that
            // prints perfectly well as text.
            let fractional = is_fractional(gen.attr("value")) || is_fractional(gen.attr("step"));
            with_nullable(if fractional { "double" } else { "int64" }, nullable)
        }
        // A running total is the arithmetic of the column it reads, so its type
        // is that column's — recursively, since `of=` may name another derived
        // one. `decimals=` on the running gen itself makes it fractional
        // whatever the source was.
        "running" => {
            if decimals(gen) > 0 {
                return with_nullable("double", nullable);
            }
            numeric_source(gen.attr_or("of", ""), config, nullable)
        }
        // A statistic's type follows the OPERATION, which is declared. Counting
        // is whole by definition; a mean, a median and a standard deviation are
        // not, whatever they are computed from; a sum, a minimum and a maximum
        // keep the source column's type, the way `running` does.
        "stat" => {
            if decimals(gen) > 0 {
                return with_nullable("double", nullable);
            }
            match gen.attr_or("op", "").trim() {
                "count" => with_nullable("int64", nullable),
                "mean" | "median" | "stddev" => with_nullable("double", nullable),
                "sum" | "min" | "max" => numeric_source(gen.attr_or("of", ""), config, nullable),
                _ => None,
            }
        }
        // A formula's type is knowable exactly when the config declared how many
        // digits it wants, and not otherwise: `expr="A + 1"` is a whole number,
        // `expr="A / 2"` is not, and `expr="A > 5 ? over : under"` is a WORD. So
        // `decimals=` is the one honest signal, and without it the column stays
        // text — the same "never corrupt data" rule the rest of this file follows.
        "formula" => match declared_decimals(gen) {
            None => None,
            Some(places) => with_nullable(if places > 0 { "double" } else { "int64" }, nullable),
        },
        // A file is a bag of whatever the file holds, so an ordinary read stays
        // text. `read="quantile"` is the exception, and not by inspection of the
        // values: the file MUST be numeric or the run refuses, so the column is a
        // number by construction.
        //
        // Which number is decided by the config alone, because this layer never
        // opens the file. `decimals="0"` is the one declaration that promises
        // whole values; without it the precision comes from the source and may be
        // fractional, so the safe numeric answer is a double.
        "file" if gen.attr_or("read", "").trim() == "quantile" => with_nullable(
            if declared_decimals(gen) == Some(0) {
                "int64"
            } else {
                "double"
            },
            nullable,
        ),
        // The default rendering is locale-shaped (05/25/1996), not ISO, so a
        // date column is only safe to infer when the config asked for ISO.
        // Otherwise it stays text, and the author can still say type="date" if
        // they mean it.
        "date" if gen.attr("format") == Some("YYYY-MM-DD") => with_nullable("date", nullable),
        "template" if gen.attr_or("value", "").ends_with(".uuid") => {
            with_nullable("uuid", nullable)
        }
        _ => {
            let _ = config;
            None
        }
    }
}

/// A `<mix>` column's type, when every branch agrees on one.
///
/// Deliberately strict: each case must be exactly one generator, and all of them
/// must derive to the same type. A mix of a number and a word is text, and any
/// doubt falls back to text — the rule that keeps a leading zero from being
/// optimised away.
fn derive_mix(mix: &Mix, config: &Config) -> Option<ColumnType> {
    let mut gens = Vec::with_capacity(mix.cases.len());
    for case in &mix.cases {
        let [crate::model::CasePart::Gen(gen)] = case.parts.as_slice() else {
            return None;
        };
        gens.push(gen);
    }
    agreed(gens.into_iter(), config)
}

/// The one type every gen derives to, or `None` when one cannot be typed or two
/// disagree. A `<mix>`'s cases and an `if=` sequence's branches are both "one
/// of these gens per row", so both are typed by this rule.
fn agreed<'g>(gens: impl Iterator<Item = &'g Gen>, config: &Config) -> Option<ColumnType> {
    let mut agreed: Option<ColumnType> = None;
    for gen in gens {
        let ty = derive_gen(gen, config)?;
        match &agreed {
            None => agreed = Some(ty),
            Some(current) if current.kind == ty.kind && current.nullable == ty.nullable => {}
            Some(_) => return None,
        }
    }
    agreed
}

/// The separator of the generator feeding `name`, or `None` when it does not
/// repeat.
///
/// A list column splits its rendered text on exactly this, so the text view and
/// the typed view can never disagree about where one value ends and the next
/// begins.
pub fn separator_of(name: &str, config: &Config) -> Option<String> {
    let gen = spec_named(name, config)?.gen()?;
    if gen.attr_or("repeat", "").trim().is_empty() {
        return None;
    }
    Some(gen.attr_or("separator", ",").to_string())
}

/// The element type for a repeating generator whose values cannot be typed.
///
/// Text stays text, but `missing=` still makes the ELEMENT nullable — that is
/// what it blanks.
fn element_fallback(name: &str, config: &Config) -> String {
    let nullable = spec_named(name, config)
        .and_then(SequenceSpec::gen)
        .and_then(|gen| gen.attr("missing"))
        .is_some_and(positive);
    if nullable { "string|null" } else { "string" }.to_string()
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

fn spec_named<'a>(name: &str, config: &'a Config) -> Option<&'a SequenceSpec> {
    config.sequences.iter().find(|spec| spec.name == name)
}

fn gens_of(spec: &SequenceSpec) -> Vec<&Gen> {
    match &spec.source {
        Source::Gen(gen) => vec![gen],
        Source::Fields(fields) => fields.iter().map(|f| &f.gen).collect(),
        _ => Vec::new(),
    }
}

fn with_nullable(ty: &str, nullable: bool) -> Option<ColumnType> {
    let spelled = if nullable {
        format!("{ty}|null")
    } else {
        ty.to_string()
    };
    ColumnType::parse(&spelled).ok()
}

/// A resolved type written back out, so a list can be spelled around it.
fn spell(ty: &ColumnType) -> String {
    let head = match ty.kind {
        Kind::Decimal => format!("decimal({},{})", ty.precision, ty.scale),
        Kind::Bool => "bool".to_string(),
        Kind::Int32 => "int32".to_string(),
        Kind::Int64 => "int64".to_string(),
        Kind::UInt8 => "uint8".to_string(),
        Kind::UInt16 => "uint16".to_string(),
        Kind::UInt32 => "uint32".to_string(),
        Kind::UInt64 => "uint64".to_string(),
        Kind::Float => "float".to_string(),
        Kind::Float16 => "float16".to_string(),
        Kind::Double => "double".to_string(),
        Kind::String => "string".to_string(),
        Kind::Enum => "enum".to_string(),
        Kind::Date => "date".to_string(),
        Kind::Timestamp => "timestamp".to_string(),
        Kind::Uuid => "uuid".to_string(),
        Kind::Json => "json".to_string(),
        Kind::List => "list".to_string(),
        Kind::Map => "map".to_string(),
    };
    if ty.nullable {
        format!("{head}|null")
    } else {
        head
    }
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
    let text = raw.trim();
    if text.is_empty() {
        return None;
    }
    text.parse::<f64>()
        .ok()
        .filter(|v| v.is_finite())
        .map(|v| v as i32)
}

/// The type of the column `of=` names, when it is a number.
///
/// Anything else — or a source this file cannot type — stays text rather than
/// guessing: only a numeric source gives a numeric total.
fn numeric_source(of: &str, config: &Config, nullable: bool) -> Option<ColumnType> {
    let source = of.trim();
    if source.is_empty() {
        return None;
    }
    let from = derive(source, config)?;
    match from.kind {
        Kind::Int64 => with_nullable("int64", nullable),
        Kind::Double => with_nullable("double", nullable),
        _ => None,
    }
}

fn positive(raw: &str) -> bool {
    raw.trim().parse::<f64>().is_ok_and(|v| v > 0.0)
}

/// A written number with a fractional part — `9.99` and `0.50`, but not `10` or an
/// attribute that was never given.
fn is_fractional(text: Option<&str>) -> bool {
    let Some(body) = text.map(str::trim) else {
        return false;
    };
    if body.is_empty() {
        return false;
    }
    matches!(body.parse::<f64>(), Ok(v) if v.is_finite() && v.fract() != 0.0)
}
