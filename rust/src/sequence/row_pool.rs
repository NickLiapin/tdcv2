//! `<pool per="row">` — a pool built again for every row, with that row's own number of members.
//!
//! An order and its lines, a patient and their visits, a customer and their addresses: a record
//! that owns a list of records, each with several fields. A run-wide pool already builds such a
//! record — a member reads another pool, computes a formula, walks a date — but builds ONE table
//! for the whole run. This builds one per row, from the same body, by the same machinery, so
//! nothing a member may hold has to be learnt twice.
//!
//! What lives here is what the validator and the engines both read: the three spellings of
//! `count=`, the seed a row draws its table from, the size a row gets, and the names the row
//! reads the pool back by. Building a table needs the in-memory builder and lives beside it
//! (`engine::row_pool`).
//!
//! ── Why rows stay independent ────────────────────────────────────────────────
//!
//! Row r's table is drawn from `<seed>#pool:<Name>#<r+1>` and nothing else: no state carried
//! from the row before. That is what keeps a row seekable — row 900,000,000 builds its lines
//! without the rows before it — and so what lets the streaming engines produce the bytes the
//! in-memory engine does.

use std::collections::{BTreeMap, BTreeSet};

use crate::format::whitespace::Trimmed;
use crate::model::{Field, RowPoolCount, RowPoolSpec, SequenceSpec, Source};
use crate::prng::seekable;
use crate::sequence::composed::named_fields;
use crate::sequence::list_items::{list_separator, spec_holds_list};
use crate::sequence::pool::{self, PoolTable};

/// The most members one row's pool may hold. Only that row's table is in memory at a time.
pub const ROW_POOL_MAX_MEMBERS: usize = 10_000;

/// True when a `<pool>` says how long its table lasts — `per=` (a row, or a column's value) or
/// `renew=` (until the next row where a condition holds). Without either it is built once.
///
/// Any value counts here, the wrong ones included: a `per="day"` pool with no column `day` is
/// refused by the validator (TDC317), and reading it as a run-wide pool meanwhile would build a
/// table nobody asked for.
pub fn declares_lifetime(attrs: &BTreeMap<String, String>) -> bool {
    attrs.contains_key("per") || attrs.contains_key("renew")
}

/// Read `count=` as one of the three spellings, or `None` when it is none of them — a
/// fraction, a range that counts down, a size past [`ROW_POOL_MAX_MEMBERS`], or anything that is
/// not a number and not a name. Whether a name is a column declared above is the validator's
/// question, not this one's.
pub fn parse_count(raw: Option<&str>) -> Option<RowPoolCount> {
    let text = raw.unwrap_or("").trimmed();
    if whole(text) {
        let n = text.parse::<usize>().ok()?;
        return (n <= ROW_POOL_MAX_MEMBERS).then_some(RowPoolCount::Fixed(n));
    }
    if let Some((lo, hi)) = text.split_once("..") {
        if !whole(lo) || !whole(hi) {
            return None;
        }
        let (lo, hi) = (lo.parse::<usize>().ok()?, hi.parse::<usize>().ok()?);
        return (lo <= hi && hi <= ROW_POOL_MAX_MEMBERS).then_some(RowPoolCount::Range(lo, hi));
    }
    plain_name(text).then(|| RowPoolCount::Column(text.to_string()))
}

/// `[0-9]+` — digits and nothing else, so `+3`, `3.0` and ` 3` are not counts.
fn whole(text: &str) -> bool {
    !text.is_empty() && text.bytes().all(|b| b.is_ascii_digit())
}

/// `[A-Za-z_][A-Za-z0-9_]*` — a column name, with no dot: a field of a record is not a size.
pub fn plain_name(text: &str) -> bool {
    let mut chars = text.chars();
    match chars.next() {
        Some(c) if c.is_ascii_alphabetic() || c == '_' => {}
        _ => return false,
    }
    chars.all(|c| c.is_ascii_alphanumeric() || c == '_')
}

/// The seed row `row` (counted from 0) draws its table from. Part of the cross-language contract.
pub fn row_seed(seed: &str, name: &str, row: usize) -> String {
    format!("{seed}#pool:{name}#{}", row + 1)
}

/// The seed a `per="Day"` pool draws the table of one value from: `<seed>#pool:<Name>#=<value>`,
/// the value as the cell prints it. Part of the cross-language contract. A `renew=` group's table
/// takes [`row_seed`] of the group's first row — the seed a per-row pool would give that row.
pub fn value_seed(seed: &str, name: &str, value: &str) -> String {
    format!("{seed}#pool:{name}#={value}")
}

/// How many members a group's table gets.
///
/// A range draws from the table's own seed, so every row of a group — and under `per=` every row
/// holding the value, wherever it is — gets the same size. A column is read on the group's first
/// row (`first`); the validator refuses one under `per=` (TDC318), where no one row decides.
pub fn size_of_group(
    spec: &RowPoolSpec,
    table_seed: &str,
    first: usize,
    cell: &dyn Fn(&str) -> Option<String>,
) -> Result<usize, String> {
    match &spec.count {
        Some(RowPoolCount::Range(lo, hi)) => {
            let span = (hi - lo + 1) as i32;
            Ok(lo + seekable::next_int(table_seed, "pool-size", 0, span) as usize)
        }
        // A fixed size and a column read on one row are the per-row rule, on the first row.
        _ => size_of_row(spec, "", first, cell),
    }
}

/// How many members row `row` gets.
///
/// A range draws from the pool's own stream, keyed by the row, so the size of row 7 does not
/// depend on how many rows were sized before it. A column is read as it stands on that row: a
/// blank cell — `missing=`, a parent that skipped the row — is no members, and anything that is
/// not a whole number from 0 to the limit is refused with the row named, because guessing a size
/// would print a list nobody asked for.
pub fn size_of_row(
    spec: &RowPoolSpec,
    seed: &str,
    row: usize,
    cell: &dyn Fn(&str) -> Option<String>,
) -> Result<usize, String> {
    let name = &spec.pool.name;
    match &spec.count {
        None => Ok(0),
        Some(RowPoolCount::Fixed(n)) => Ok(*n),
        Some(RowPoolCount::Range(lo, hi)) => {
            let span = (hi - lo + 1) as i32;
            let drawn =
                seekable::next_int(&pool::pool_seed(seed, name), "pool-size", row as i32, span);
            Ok(lo + drawn as usize)
        }
        Some(RowPoolCount::Column(column)) => {
            let held = cell(column).unwrap_or_default();
            let text = held.trimmed();
            if text.is_empty() {
                return Ok(0);
            }
            match text.parse::<usize>() {
                Ok(n) if whole(text) && n <= ROW_POOL_MAX_MEMBERS => Ok(n),
                _ => Err(format!(
                    "pool \"{name}\" on row {}: \"{text}\" in column \"{column}\" is not a whole \
                     number from 0 to {ROW_POOL_MAX_MEMBERS}.",
                    row + 1
                )),
            }
        }
    }
}

/// The fields a per-row pool publishes, in declaration order, worked out from its body rather
/// than from a built table — a row with no members has no table to ask.
///
/// The same rule the validator declares them by: a member's own name, a compound member's
/// `name.field`s, and for a member drawn from a run-wide pool that pool's fields under its name.
pub fn fields_of(spec: &RowPoolSpec, pools: &BTreeMap<String, PoolTable>) -> Vec<String> {
    let mut fields = Vec::new();
    for member in &spec.pool.sequences {
        if let Source::Gen(gen) = &member.source {
            if gen.gen_type == "pool" {
                let target = gen.attr_or("value", "").trimmed();
                for field in pools
                    .get(target)
                    .map(|t| t.fields.as_slice())
                    .unwrap_or_default()
                {
                    fields.push(format!("{}.{field}", member.name));
                }
                continue;
            }
        }
        fields.push(member.name.clone());
        for field in named_gens(member) {
            fields.push(format!("{}.{}", member.name, field.name));
        }
    }
    fields
}

/// The fields that can hold a list on ONE member, by the names [`fields_of`] gives them.
pub fn list_fields_of(spec: &RowPoolSpec, pools: &BTreeMap<String, PoolTable>) -> BTreeSet<String> {
    let mut lists = BTreeSet::new();
    for member in &spec.pool.sequences {
        if let Some(gen) = member.gen().filter(|gen| gen.gen_type == "pool") {
            if let Some(table) = pools.get(gen.attr_or("value", "").trimmed()) {
                let named = |field| format!("{}.{field}", member.name);
                lists.extend(table.lists.keys().map(named));
            }
            continue;
        }
        if spec_holds_list(member) {
            lists.insert(member.name.clone());
        }
        for field in named_gens(member) {
            if list_separator(&field.gen).is_some() {
                lists.insert(format!("{}.{}", member.name, field.name));
            }
        }
    }
    lists
}

/// A member's named gens, whether they are its whole body or stand among the parts of a composed
/// value.
fn named_gens(member: &SequenceSpec) -> Vec<&Field> {
    match &member.source {
        Source::Fields(compound) => compound.iter().collect(),
        Source::Items(items) => named_fields(items).collect(),
        _ => Vec::new(),
    }
}

/// The most members a row can get: the fixed count, the top of the range, or — sized by a
/// column — the top of that column's number range when its generator says one, and the limit
/// otherwise. It spaces out `_item_id` and says how many rows a `<distinct>` of the pool is dealt
/// over at once, so an overestimate costs gaps in the keys and more work a row.
pub fn max_members(spec: &RowPoolSpec, sequences: &[SequenceSpec]) -> usize {
    match &spec.count {
        None => 0,
        Some(RowPoolCount::Fixed(n)) => *n,
        Some(RowPoolCount::Range(_, hi)) => *hi,
        Some(RowPoolCount::Column(column)) => sequences
            .iter()
            .find(|s| &s.name == column)
            .and_then(SequenceSpec::gen)
            .filter(|gen| gen.gen_type == "number")
            .and_then(|gen| top_of_range(gen.attr_or("value", "")))
            .map_or(ROW_POOL_MAX_MEMBERS, |top| top.min(ROW_POOL_MAX_MEMBERS)),
    }
}

/// `lo..hi` with whole bounds, spaces allowed around both: the `hi`.
fn top_of_range(value: &str) -> Option<usize> {
    let (lo, hi) = value.trimmed().split_once("..")?;
    let (lo, hi) = (lo.trimmed(), hi.trimmed());
    (whole(lo) && whole(hi)).then(|| hi.parse::<usize>().ok())?
}

/// The refusal a row gets when its pool cannot be built because a `uniq="true"` reference asked
/// for more different members than the referenced pool holds — the run-wide message, with the
/// pool and the row in front.
pub fn on_row(pool_name: &str, row: usize, message: &str) -> String {
    format!("pool \"{pool_name}\" on row {}: {message}", row + 1)
}
