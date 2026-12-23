//! Which sequences of a pack body a rule reads, and which sequences those read in turn.
//!
//! A `<valid>` guard that turns a row down can only be answered by drawing again something it
//! reads. Everything else in the body has to stay as it was laid out: a share spread over a hundred
//! rows is exact because of where each value stands, and a value drawn again on its own lands
//! wherever chance puts it.
//!
//! Sequences are named by their place in the body, so a set of them is a set of numbers.

use std::collections::BTreeSet;

use super::drawn_values::drawn_name;
use crate::model::{Mix, SequenceSpec, Source};
use crate::packs::body_walk::{case_texts_of, gens_of, mixes_of, switches_of};
use crate::parser::ast::Element;

/// The attributes of a `<gen>` that never name another column. Any other may: `missing_when=`,
/// `of=`, `plus=`, and every parameter of a distribution, which takes an expression.
const OWN: [&str; 3] = ["type", "name", "value"];

/// Every name a `<compute>` or a `<valid>` tree asks for with `<field name="…">`.
pub(super) fn field_names_in(node: &Element) -> Vec<String> {
    let mut names = Vec::new();
    for child in &node.children {
        if child.name == "field" {
            names.extend(child.attr_value("name").map(str::to_string));
        }
        names.extend(field_names_in(child));
    }
    names
}

/// Every text of a sequence that may name another one.
fn reading_texts(spec: &SequenceSpec) -> Vec<String> {
    let mut texts: Vec<String> = spec.parent.clone().into_iter().collect();
    match &spec.source {
        Source::Compute(tree) => texts.extend(field_names_in(tree)),
        Source::Branches(branches, _) => {
            texts.extend(branches.iter().filter_map(|branch| branch.if_expr.clone()));
        }
        _ => {}
    }
    texts.extend(switches_of(spec).iter().map(|switch| switch.on.clone()));
    texts.extend(case_texts_of(spec).into_iter().map(str::to_string));
    for gen in gens_of(spec) {
        let reading = |(key, _): &(&String, &String)| !OWN.contains(&key.as_str());
        texts.extend(gen.attrs.iter().filter(reading).map(|(_, v)| v.clone()));
    }
    texts
}

/// Is `name` written in `text` as a word of its own?
fn mentions(text: &str, name: &str) -> bool {
    let in_word = |c: char| c.is_alphanumeric() || c == '_';
    !name.is_empty()
        && text.match_indices(name).any(|(at, _)| {
            !text[..at].chars().next_back().is_some_and(in_word)
                && !text[at + name.len()..].chars().next().is_some_and(in_word)
        })
}

/// The names a sequence is read by: its own, and the flag columns written inside it.
fn names_of(spec: &SequenceSpec) -> Vec<&str> {
    let of_gens = gens_of(spec)
        .into_iter()
        .filter_map(|gen| gen.attr("anomaly_flag"));
    let of_mixes = mixes_of(spec)
        .into_iter()
        .filter_map(|mix: &Mix| mix.flag.as_deref());
    std::iter::once(spec.name.as_str())
        .chain(of_gens.chain(of_mixes).map(str::trim))
        .filter(|name| !name.is_empty())
        .collect()
}

/// Is this column one the sequence builds: its value, a field, a flag, what it drew?
pub(super) fn owns_column(spec: &SequenceSpec, column: &str) -> bool {
    column == drawn_name(&spec.name)
        || names_of(spec).into_iter().any(|name| {
            column
                .strip_prefix(name)
                .is_some_and(|rest| rest.is_empty() || rest.starts_with('.'))
        })
}

fn reads_any(texts: &[String], spec: &SequenceSpec) -> bool {
    names_of(spec)
        .into_iter()
        .any(|name| texts.iter().any(|text| mentions(text, name)))
}

/// The sequences the texts read, and those they read, however many steps away.
pub(super) fn read_by(texts: Vec<String>, specs: &[SequenceSpec]) -> BTreeSet<usize> {
    let mut read = BTreeSet::new();
    let mut pending = vec![texts];
    while let Some(from) = pending.pop() {
        for (at, spec) in specs.iter().enumerate() {
            if !read.contains(&at) && reads_any(&from, spec) {
                read.insert(at);
                pending.push(reading_texts(spec));
            }
        }
    }
    read
}

/// The sequences that read any of the sources, however many steps away: one of them may be there.
pub(super) fn readers_of(sources: &[usize], specs: &[SequenceSpec]) -> BTreeSet<usize> {
    let mut reached: BTreeSet<usize> = sources.iter().copied().collect();
    let mut readers = BTreeSet::new();
    // One pass is enough: a sequence reads only what is declared above it.
    for (at, spec) in specs.iter().enumerate() {
        let texts = reading_texts(spec);
        if reached
            .iter()
            .any(|&source| reads_any(&texts, &specs[source]))
        {
            reached.insert(at);
            readers.insert(at);
        }
    }
    readers
}
