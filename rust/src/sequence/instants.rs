//! The date behind a cell's text, for every shape that can print one.
//!
//! A date's cell is a RENDERING: `March 2` has lost the year, `2026-01-19` has lost the time. So a
//! column some `<gen type="date" of="…">` measures from keeps the instant it generated beside the
//! text, and the offset reads that. This holds whatever produced the cell — a plain column, a
//! field of a compound, a branch, a case, a member of a pool, a pack — because each builder hands
//! on the instant of the one `<gen>` that made the whole of the value, the way
//! [`list_items`](super::list_items) hands on a list's elements. A value put together from several
//! parts is a text, not a date.
//!
//! An instant is `None` when no date generator made the cell — its text is all there is to read —
//! and [`NO_DATE`](crate::generators::date_offset::NO_DATE) when one did and the cell holds no
//! date.
//!
//! Only a column that is measured from keeps anything ([`measured`]). A streaming column keeps
//! nothing at all: it draws the row again when it is asked.

use std::collections::{BTreeMap, BTreeSet};
use std::sync::Arc;

use crate::date::{format, from_epoch_millis, to_epoch_millis};
use crate::generators::date_offset::{self, Instant, NO_DATE};
use crate::model::{Case, CasePart, Config, Gen, Item, RowPoolSpec, SequenceSpec, Source, Switch};

/// Every column some date offset measures from, wherever the offset stands — a whole column, a
/// `<case>` at any depth, an `if=` branch, a member of a pool built inside the rows.
pub fn measured(specs: &[SequenceSpec]) -> BTreeSet<String> {
    let mut out = BTreeSet::new();
    visit_specs(specs, &mut out);
    out
}

fn visit_specs(specs: &[SequenceSpec], out: &mut BTreeSet<String>) {
    for spec in specs {
        match &spec.source {
            Source::Gen(gen) => visit(gen, out),
            Source::Branches(branches, _) => branches.iter().for_each(|b| visit(&b.gen, out)),
            Source::Mix(mix) => mix.cases.iter().for_each(|c| visit_case(c, out)),
            Source::Switch(sw) => visit_switch(sw, out),
            // A member of a per-row pool may measure from a column of its row — the visit after
            // the patient's own admission — so that column has to keep its instants too.
            Source::RowPool(row_pool) => visit_specs(&row_pool.pool.sequences, out),
            _ => {}
        }
    }
}

fn visit(gen: &Gen, out: &mut BTreeSet<String>) {
    if date_offset::is_offset(&gen.gen_type, &gen.attrs) {
        out.insert(date_offset::source_of(&gen.attrs).to_string());
    }
}

fn visit_case(case: &Case, out: &mut BTreeSet<String>) {
    for part in &case.parts {
        match part {
            CasePart::Gen(gen) => visit(gen, out),
            CasePart::Mix(mix) => mix.cases.iter().for_each(|c| visit_case(c, out)),
            CasePart::Switch(sw) => visit_switch(sw, out),
            CasePart::Text(_) => {}
        }
    }
}

fn visit_switch(sw: &Switch, out: &mut BTreeSet<String>) {
    sw.entries.iter().for_each(|e| visit_case(&e.value, out));
    if let Some(fallback) = &sw.fallback {
        visit_case(fallback, out);
    }
}

/// The `<gen>`s one of which makes the whole value of `column`, a sequence or a field of one.
fn value_gens<'a>(specs: &'a [SequenceSpec], column: &str) -> Vec<&'a Gen> {
    fn of_case<'a>(case: &'a Case, out: &mut Vec<&'a Gen>) {
        for part in &case.parts {
            match part {
                CasePart::Gen(gen) => out.push(gen),
                CasePart::Mix(mix) => mix.cases.iter().for_each(|c| of_case(c, out)),
                CasePart::Switch(sw) => of_switch(sw, out),
                CasePart::Text(_) => {}
            }
        }
    }
    fn of_switch<'a>(sw: &'a Switch, out: &mut Vec<&'a Gen>) {
        sw.entries.iter().for_each(|e| of_case(&e.value, out));
        if let Some(fallback) = &sw.fallback {
            of_case(fallback, out);
        }
    }
    let mut out = Vec::new();
    for spec in specs {
        let field = column
            .strip_prefix(spec.name.as_str())
            .and_then(|rest| rest.strip_prefix('.'));
        match &spec.source {
            Source::Fields(fields) => {
                out.extend(
                    fields
                        .iter()
                        .filter(|f| field == Some(&f.name))
                        .map(|f| &f.gen),
                );
            }
            Source::Items(items) => out.extend(items.iter().filter_map(|item| match item {
                Item::Field(f) if field == Some(&f.name) => Some(&f.gen),
                _ => None,
            })),
            _ if spec.name != column => {}
            Source::Gen(gen) => out.push(gen),
            Source::Branches(branches, _) => out.extend(branches.iter().map(|b| &b.gen)),
            Source::Mix(mix) => mix.cases.iter().for_each(|c| of_case(c, &mut out)),
            Source::Switch(sw) => of_switch(sw, &mut out),
            _ => {}
        }
    }
    out
}

/// How much of its date `column` prints (`format::printed_parts`), when every `<gen>` that can
/// make it prints the same; 0 when it names no one day, or a format this column does not say: a
/// pack's, or another pool's.
pub fn parts_printed(specs: &[SequenceSpec], column: &str) -> usize {
    let parts: BTreeSet<usize> = value_gens(specs, column)
        .into_iter()
        // A word or a line of a file has no instant to cut.
        .filter(|gen| matches!(gen.gen_type.as_str(), "date" | "template" | "pool"))
        .map(|gen| match gen.attr_or("format", "").trim() {
            _ if gen.gen_type != "date" => 0,
            "" => format::printed_parts("L"),
            pattern => format::printed_parts(pattern),
        })
        .collect();
    if parts.len() == 1 {
        parts.into_iter().next().unwrap_or(0)
    } else {
        0
    }
}

/// The date a `per="Day"` pool's members measure from: the one Day prints, and nothing it does not.
///
/// Its rows share a table because they print the same Day, and each drew a time of its own that the
/// cell does not show; measured from that, the table would be the first row's to ask. With
/// `format="YYYY-MM-DD"` that is midnight, with `format="YYYY-MM"` the first of the month. With
/// `parts` 0 the cell is read as text.
pub fn as_printed(drawn: Instant, parts: usize) -> Instant {
    match drawn {
        None | Some(NO_DATE) => drawn,
        Some(_) if parts == 0 => None,
        Some(ms) => Some(to_epoch_millis(format::keep_parts(
            from_epoch_millis(ms),
            parts,
        ))),
    }
}

/// The fields of `pool` that `measured` reads through the references among `specs`: with
/// `<gen type="pool" value="Doctors"/>` named `Doc`, the column `Doc.hired` is the field `hired`.
fn measured_fields(
    pool: &str,
    specs: &[SequenceSpec],
    measured: &BTreeSet<String>,
) -> BTreeSet<String> {
    let mut fields = BTreeSet::new();
    for spec in specs {
        let reads = matches!(&spec.source, Source::Gen(gen)
            if gen.gen_type == "pool" && gen.attr_or("value", "").trim() == pool);
        if !reads {
            continue;
        }
        let of_member = |name: &String| {
            let field = name.strip_prefix(spec.name.as_str())?.strip_prefix('.')?;
            Some(field.to_string())
        };
        fields.extend(measured.iter().filter_map(of_member));
    }
    fields
}

/// The dates a pool keeps: `measured` names the columns something measures from while its members
/// are built, `kept` the fields somebody outside measures from through a reference.
#[derive(Clone, Debug, Default)]
pub struct PoolDates {
    pub measured: Arc<BTreeSet<String>>,
    pub kept: BTreeSet<String>,
}

impl PoolDates {
    pub fn new(members: &[SequenceSpec], kept: BTreeSet<String>) -> Self {
        let mut inside = measured(members);
        inside.extend(kept.iter().cloned());
        Self {
            measured: Arc::new(inside),
            kept,
        }
    }

    /// The dates of a pool built inside the rows of `run`. Worked out once for the pool, not once
    /// for each table.
    pub fn of_row_pool(spec: &RowPoolSpec, run: &Config) -> Self {
        let in_rows = measured(&run.sequences);
        let kept = measured_fields(&spec.pool.name, &run.sequences, &in_rows);
        Self::new(&spec.pool.sequences, kept)
    }
}

/// For each run-wide pool, the fields measured from by the rows, by the pools built inside the
/// rows, and by the pools declared below it. Worked from the last pool up, because a pool sees
/// only the ones above it.
pub fn measured_pool_fields(config: &Config) -> BTreeMap<String, BTreeSet<String>> {
    let mut readers: Vec<(&[SequenceSpec], Arc<BTreeSet<String>>)> =
        vec![(&config.sequences, Arc::new(measured(&config.sequences)))];
    for spec in &config.sequences {
        if let Source::RowPool(row_pool) = &spec.source {
            let dates = PoolDates::of_row_pool(row_pool, config);
            readers.push((&row_pool.pool.sequences, dates.measured));
        }
    }
    let mut wanted = BTreeMap::new();
    for pool in config.pools.iter().rev() {
        let mut fields = BTreeSet::new();
        for (specs, measured) in &readers {
            fields.extend(measured_fields(&pool.name, specs, measured));
        }
        let dates = PoolDates::new(&pool.sequences, fields);
        readers.push((&pool.sequences, dates.measured));
        wanted.insert(pool.name.clone(), dates.kept);
    }
    wanted
}

/// One instant per value built: a builder that made no date wrote none, and its cells are texts.
pub fn fill(instants: &mut Vec<Instant>, count: usize) {
    if instants.len() < count {
        instants.resize(count, None);
    }
}

/// The one instant a build of one value kept, or `None` when it kept none.
pub fn only(one: &[Instant]) -> Instant {
    one.first().copied().flatten()
}

/// The instants laid over the real rows exactly as the values are: a filtered column builds
/// compacted and is spread afterwards, and an offset must not measure row 3 from row 1's date.
pub fn over(rows: &[usize], built: &[Instant], count: usize) -> Vec<Instant> {
    let mut out = vec![None; count];
    for (&row, instant) in rows.iter().zip(built) {
        out[row] = *instant;
    }
    out
}
