//! Can workers of a run split over threads share a config that calls a web service without asking
//! twice?
//!
//! A group's rows are numbered from the first row of the run (`stream_domain`). Where a plain
//! list decides the group, a worker starting at row 50,000 knows how many came before from the
//! list's deck. Where anything else does — a condition, a subject that is a number or a service's
//! answer — it works the rows above out again. That costs time and nothing else, until one of the
//! columns it reads is a service's: then every worker would ask the service for every batch above
//! its own. Such a run stays on one thread.

use std::collections::BTreeSet;

use super::switch_branches::bodies;
use crate::format::interpolate::names_in;
use crate::format::whitespace::Trimmed;
use crate::model::{Case, CasePart, Gen, Item, SequenceSpec, Source};
use crate::packs::dynamic_address::is_dynamic_template;
use crate::parser::config_builder::DEFAULT_INJECT;
use crate::sequence::bound_columns::without_repeats;

/// Does a sequence count a group's rows from the first one, in a config with an http column?
pub fn counts_rows_beside_http(specs: &[SequenceSpec]) -> bool {
    let lists: BTreeSet<&str> = specs
        .iter()
        .filter(|spec| is_plain_list(spec))
        .map(|spec| spec.name.as_str())
        .collect();
    let counted = |on: &str| !lists.contains(on);
    specs
        .iter()
        .any(|spec| gens_of(spec).iter().any(|gen| gen.gen_type == "http"))
        && specs.iter().any(|spec| {
            parent_name(spec).is_some_and(counted)
                || match &spec.source {
                    Source::Branches(branches, _) => branches.iter().any(|b| b.if_expr.is_some()),
                    Source::Switch(sw) => counted(&sw.on),
                    _ => false,
                }
                || cases_of(spec).iter().any(|case| {
                    case.parts
                        .iter()
                        .any(|part| matches!(part, CasePart::Switch(_)))
                })
                || gens_of(spec)
                    .iter()
                    .any(|gen| is_dynamic_template(gen) && counts_addresses(spec, gen, &lists))
        })
}

/// Are the rows of each address of a `${{…}}` template counted from the first row? A plain list
/// that is all the address reads answers for the whole run; it says nothing about the rows of a
/// group, or about how many elements the rows of a repeating column hold.
fn counts_addresses(spec: &SequenceSpec, gen: &Gen, lists: &BTreeSet<&str>) -> bool {
    let whole_run = spec.parent.is_none()
        && matches!(
            spec.source,
            Source::Gen(_) | Source::Fields(_) | Source::Items(_)
        );
    let names = without_repeats(names_in(gen.attr_or("value", ""), DEFAULT_INJECT));
    !whole_run
        || !gen.attr_or("repeat", "").trimmed().is_empty()
        || !matches!(names.as_slice(), [name] if lists.contains(name.as_str()))
}

fn parent_name(spec: &SequenceSpec) -> Option<&str> {
    let reference = spec.parent.as_deref()?;
    Some(reference.split('.').next().unwrap_or_default())
}

/// One unfiltered list: the column whose deck says how many rows of a value came before.
fn is_plain_list(spec: &SequenceSpec) -> bool {
    spec.parent.is_none() && spec.gen().is_some_and(|gen| gen.gen_type == "text")
}

/// Every `<case>` body of a sequence, nested ones included.
fn cases_of(spec: &SequenceSpec) -> Vec<&Case> {
    fn walk<'a>(case: &'a Case, out: &mut Vec<&'a Case>) {
        out.push(case);
        for part in &case.parts {
            match part {
                CasePart::Mix(mix) => mix.cases.iter().for_each(|inner| walk(inner, out)),
                CasePart::Switch(sw) => bodies(sw).for_each(|(_, inner)| walk(inner, out)),
                CasePart::Text(_) | CasePart::Gen(_) => {}
            }
        }
    }
    let mut out = Vec::new();
    match &spec.source {
        Source::Mix(mix) => mix.cases.iter().for_each(|case| walk(case, &mut out)),
        Source::Switch(sw) => bodies(sw).for_each(|(_, case)| walk(case, &mut out)),
        _ => {}
    }
    out
}

/// Every generator of a sequence, wherever it is written.
fn gens_of(spec: &SequenceSpec) -> Vec<&Gen> {
    let mut out: Vec<&Gen> = match &spec.source {
        Source::Gen(gen) => vec![gen],
        Source::Fields(fields) => fields.iter().map(|field| &field.gen).collect(),
        Source::Items(items) => items
            .iter()
            .filter_map(|item| match item {
                Item::Field(field) => Some(&field.gen),
                Item::Gen(gen) => Some(gen),
                _ => None,
            })
            .collect(),
        Source::Branches(branches, _) => branches.iter().map(|branch| &branch.gen).collect(),
        _ => Vec::new(),
    };
    for case in cases_of(spec) {
        out.extend(case.parts.iter().filter_map(|part| match part {
            CasePart::Gen(gen) => Some(gen),
            _ => None,
        }));
    }
    out
}
