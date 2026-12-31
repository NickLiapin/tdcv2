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
use crate::format::whitespace;
use crate::model::{Mix, SequenceSpec};
use crate::packs::body_walk::{case_texts_of, column_texts_of, gens_of, mentions, mixes_of};

/// Every text of a sequence that may name another one.
fn reading_texts(spec: &SequenceSpec) -> Vec<String> {
    let mut texts = column_texts_of(spec);
    texts.extend(case_texts_of(spec).into_iter().map(str::to_string));
    texts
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
        .chain(of_gens.chain(of_mixes).map(whitespace::trim))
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
