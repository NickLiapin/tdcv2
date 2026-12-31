//! What a pack generator's body holds: every `<gen>` and `<mix>` in it, wherever it is written, every
//! text it interpolates, and every name such a text may use.
//!
//! A `<gen type="template">` inside a `<case>` draws from the very same list as one at the top of a
//! sequence, and a `percent=` there keeps a share all the same. Each rule that used to walk the body
//! for itself missed a different shape, so there is one walk and every rule reads it.

use std::collections::HashSet;

use crate::format::whitespace;
use crate::model::config::{Case, CasePart, Gen, Item, Mix, SequenceSpec, Source, Switch};
use crate::parser::ast::Element;

/// Every `<gen>`: a sequence's own, a field, a joined part, an `if=` branch, one in a case.
pub(crate) fn gens_of(spec: &SequenceSpec) -> Vec<&Gen> {
    match &spec.source {
        Source::Gen(gen) => vec![gen],
        Source::Fields(fields) => fields.iter().map(|field| &field.gen).collect(),
        Source::Items(items) => items
            .iter()
            .filter_map(|item| match item {
                Item::Gen(gen) => Some(gen),
                Item::Field(field) => Some(&field.gen),
                Item::Text(_) | Item::Constant { .. } => None,
            })
            .collect(),
        Source::Branches(branches, _) => branches.iter().map(|branch| &branch.gen).collect(),
        Source::Mix(_) | Source::Switch(_) => parts_of(spec)
            .into_iter()
            .filter_map(|part| match part {
                CasePart::Gen(gen) => Some(gen),
                _ => None,
            })
            .collect(),
        Source::Compute(_) => Vec::new(),
        Source::RowPool(row_pool) => row_pool.pool.sequences.iter().flat_map(gens_of).collect(),
    }
}

/// Every `<mix>`: the sequence itself, and one inside a case.
pub(crate) fn mixes_of(spec: &SequenceSpec) -> Vec<&Mix> {
    let own = match &spec.source {
        Source::Mix(mix) => Some(mix),
        _ => None,
    };
    let inside = parts_of(spec).into_iter().filter_map(|part| match part {
        CasePart::Mix(mix) => Some(&**mix),
        _ => None,
    });
    own.into_iter().chain(inside).collect()
}

/// Every `<switch>`: the sequence itself, and one inside a case.
pub(crate) fn switches_of(spec: &SequenceSpec) -> Vec<&Switch> {
    let own = match &spec.source {
        Source::Switch(switch) => Some(switch),
        _ => None,
    };
    let inside = parts_of(spec).into_iter().filter_map(|part| match part {
        CasePart::Switch(switch) => Some(&**switch),
        _ => None,
    });
    own.into_iter().chain(inside).collect()
}

/// Every `<data>` text written in a case, which interpolates as the output does.
pub(crate) fn case_texts_of(spec: &SequenceSpec) -> Vec<&str> {
    parts_of(spec)
        .into_iter()
        .filter_map(|part| match part {
            CasePart::Text(text) => Some(text.as_str()),
            _ => None,
        })
        .collect()
}

/// The attributes of a `<gen>` that never name a column. Any other may: `missing_when=`, `of=`,
/// `plus=`, and every parameter of a distribution, which takes an expression.
const OWN: [&str; 4] = ["type", "name", "value", "comment"];

/// Every name a `<compute>` or a `<valid>` tree asks for with `<field name="…">`.
pub(crate) fn field_names_in(node: &Element) -> Vec<String> {
    let mut names = Vec::new();
    for child in &node.children {
        if child.name == "field" {
            names.extend(child.attr_value("name").map(str::to_string));
        }
        names.extend(field_names_in(child));
    }
    names
}

/// Every text of a sequence that names columns as an expression does, without a marker.
pub(crate) fn column_texts_of(spec: &SequenceSpec) -> Vec<String> {
    let mut texts: Vec<String> = spec.parent.clone().into_iter().collect();
    match &spec.source {
        Source::Compute(tree) => texts.extend(field_names_in(tree)),
        Source::Branches(branches, _) => {
            texts.extend(branches.iter().filter_map(|branch| branch.if_expr.clone()));
        }
        _ => {}
    }
    texts.extend(switches_of(spec).iter().map(|switch| switch.on.clone()));
    for gen in gens_of(spec) {
        let reading = |(key, _): &(&String, &String)| !OWN.contains(&key.as_str());
        texts.extend(gen.attrs.iter().filter(reading).map(|(_, v)| v.clone()));
    }
    texts
}

/// Is `name` written in `text` as a word of its own?
pub(crate) fn mentions(text: &str, name: &str) -> bool {
    let in_word = |c: char| c.is_alphanumeric() || c == '_';
    !name.is_empty()
        && text.match_indices(name).any(|(at, _)| {
            !text[..at].chars().next_back().is_some_and(in_word)
                && !text[at + name.len()..].chars().next().is_some_and(in_word)
        })
}

/// The names an interpolation may use, and the fields of the sequences that are only fields.
pub(super) struct Names {
    /// Every name a text may print.
    pub known: HashSet<String>,
    /// A compound sequence has no value of its own: `${{Person}}` names it and prints nothing.
    pub valueless: Vec<(String, Vec<String>)>,
}

pub(super) fn names_of(specs: &[SequenceSpec]) -> Names {
    let mut known = HashSet::new();
    let mut valueless = Vec::new();
    for spec in specs {
        let mut fields: Vec<String> = Vec::new();
        // Whether something is joined into the sequence's own value: a part with no name is.
        let mut has_value = true;
        match &spec.source {
            Source::Fields(list) => {
                fields.extend(list.iter().map(|field| field.name.clone()));
                has_value = false;
            }
            Source::Items(items) => {
                has_value = false;
                for item in items {
                    match item {
                        Item::Field(field) => fields.push(field.name.clone()),
                        Item::Constant { name, .. } => fields.push(name.clone()),
                        Item::Gen(_) | Item::Text(_) => has_value = true,
                    }
                }
            }
            Source::Branches(_, constants) => {
                fields.extend(constants.iter().map(|constant| constant.name.clone()));
            }
            _ => {}
        }
        known.extend(fields.iter().map(|field| format!("{}.{field}", spec.name)));
        if has_value {
            known.insert(spec.name.clone());
        } else {
            valueless.push((spec.name.clone(), fields));
        }
        known.extend(flags_of(spec));
    }
    Names { known, valueless }
}

/// The flag columns written anywhere in a sequence, saying which rows were made anomalous.
fn flags_of(spec: &SequenceSpec) -> Vec<String> {
    let gens = gens_of(spec);
    let mixes = mixes_of(spec);
    gens.iter()
        .filter_map(|gen| gen.attr("anomaly_flag"))
        .chain(mixes.iter().filter_map(|mix| mix.flag.as_deref()))
        .map(whitespace::trim)
        .filter(|flag| !flag.is_empty())
        .map(str::to_string)
        .collect()
}

/// Every part of every case of the sequence, at any depth.
fn parts_of(spec: &SequenceSpec) -> Vec<&CasePart> {
    let mut found = Vec::new();
    match &spec.source {
        Source::Mix(mix) => parts_of_mix(mix, &mut found),
        Source::Switch(switch) => parts_of_switch(switch, &mut found),
        _ => {}
    }
    found
}

fn parts_of_mix<'a>(mix: &'a Mix, found: &mut Vec<&'a CasePart>) {
    for case in &mix.cases {
        parts_of_case(case, found);
    }
}

fn parts_of_switch<'a>(switch: &'a Switch, found: &mut Vec<&'a CasePart>) {
    for case in switch
        .entries
        .iter()
        .map(|entry| &entry.value)
        .chain(&switch.fallback)
    {
        parts_of_case(case, found);
    }
}

fn parts_of_case<'a>(case: &'a Case, found: &mut Vec<&'a CasePart>) {
    for part in &case.parts {
        found.push(part);
        match part {
            CasePart::Mix(mix) => parts_of_mix(mix, found),
            CasePart::Switch(switch) => parts_of_switch(switch, found),
            CasePart::Text(_) | CasePart::Gen(_) => {}
        }
    }
}
