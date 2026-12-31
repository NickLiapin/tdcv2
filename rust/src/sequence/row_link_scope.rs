//! Over which rows a `row="K"` link counts its lines.
//!
//! Every field of a link reads one line on one output row, so a link that reaches over the whole
//! run is counted over the run. A link whose fields all stand on the same group of rows — under
//! one `parent=`, or in one `<case>` or `if=` branch — is counted over that group, as any other
//! list there is: its lines come up equally often among the rows that read them. Counted over the
//! run it would read whichever cards fell on the group's rows, and the shares would drift.

use std::collections::{BTreeMap, BTreeSet};

use crate::format::whitespace::Trimmed;
use crate::model::config::{Case, CasePart, Gen, Item, Mix, SequenceSpec, Source, Switch};

/// The mark of a link counted over its group. Kept among the attributes, under a name no config
/// can write, because a generator is rebuilt in places with only its attributes carried over.
const BY_GROUP: &str = "#by-group";

/// Is this linked generator's file line asked by the row's number in its group?
pub(crate) fn counts_by_group(attrs: &BTreeMap<String, String>) -> bool {
    attrs.contains_key(BY_GROUP)
}

/// Marks every link of one table — the run's columns, or a pool's — that stays in one group.
pub(crate) fn mark_group_links(specs: &mut [SequenceSpec]) {
    let mut links: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
    for spec in specs.iter_mut() {
        each_gen(spec, &mut |gen, scope| {
            if let Some(key) = link_of(gen) {
                links.entry(key).or_default().insert(scope.to_string());
            }
        });
    }
    if links.is_empty() {
        return;
    }
    for spec in specs.iter_mut() {
        each_gen(spec, &mut |gen, _| {
            let Some(scopes) = link_of(gen).and_then(|key| links.get(&key)) else {
                return;
            };
            if scopes.len() == 1 && !scopes.contains("") {
                gen.attrs.insert(BY_GROUP.to_string(), "true".to_string());
            } else {
                gen.attrs.remove(BY_GROUP);
            }
        });
    }
}

/// The key of a linked file generator.
fn link_of(gen: &Gen) -> Option<String> {
    let key = gen.attrs.get("row").map(|key| key.trimmed())?;
    (gen.gen_type == "file" && !key.is_empty()).then(|| key.to_string())
}

/// Every generator of a sequence beside the name of the group of rows it stands on.
///
/// The columns of one `parent=` stand on the same rows whichever sequence they are in; a branch's
/// rows are its own.
fn each_gen(spec: &mut SequenceSpec, see: &mut dyn FnMut(&mut Gen, &str)) {
    let shared = spec.parent.as_deref().unwrap_or("").trimmed().to_string();
    let own = format!("{}/", spec.name);
    match &mut spec.source {
        Source::Gen(gen) => see(gen, &shared),
        Source::Fields(fields) => {
            for field in fields {
                see(&mut field.gen, &shared);
            }
        }
        Source::Items(items) => {
            for item in items {
                match item {
                    Item::Gen(gen) => see(gen, &shared),
                    Item::Field(field) => see(&mut field.gen, &shared),
                    Item::Text(_) | Item::Constant { .. } => {}
                }
            }
        }
        Source::Branches(branches, _) => {
            for (b, branch) in branches.iter_mut().enumerate() {
                see(&mut branch.gen, &format!("{own}/{b}"));
            }
        }
        Source::Mix(mix) => in_mix(mix, &own, see),
        Source::Switch(switch) => in_switch(switch, &own, see),
        // A pool that lives per row is a table of its own, marked where its body is read.
        Source::Compute(_) | Source::RowPool(_) => {}
    }
}

fn in_mix(mix: &mut Mix, scope: &str, see: &mut dyn FnMut(&mut Gen, &str)) {
    for (c, body) in mix.cases.iter_mut().enumerate() {
        in_case(body, &format!("{scope}/{c}"), see);
    }
}

fn in_switch(switch: &mut Switch, scope: &str, see: &mut dyn FnMut(&mut Gen, &str)) {
    for (e, entry) in switch.entries.iter_mut().enumerate() {
        in_case(&mut entry.value, &format!("{scope}/{e}"), see);
    }
    if let Some(body) = &mut switch.fallback {
        in_case(body, &format!("{scope}/-1"), see);
    }
}

fn in_case(body: &mut Case, scope: &str, see: &mut dyn FnMut(&mut Gen, &str)) {
    for (p, part) in body.parts.iter_mut().enumerate() {
        match part {
            CasePart::Gen(gen) => see(gen, scope),
            CasePart::Mix(mix) => in_mix(mix, &format!("{scope}/{p}"), see),
            CasePart::Switch(switch) => in_switch(switch, &format!("{scope}/{p}"), see),
            CasePart::Text(_) => {}
        }
    }
}
