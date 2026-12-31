//! What a build says about each of its cells beside the text: what joins the list the cell holds
//! ([`list_items`](super::list_items)), the date it was printed from
//! ([`instants`](super::instants)), and what each part of it was dealt
//! ([`dealt_parts`](crate::engine::dealt_parts)).
//!
//! A `<mix>` and a `<switch>` hand their cells up through as many levels as the config nests them,
//! and the notes travel the same way. The first two belong to a cell only when ONE part made the
//! whole of it; the last collects every part. A note nobody asked for is not collected — its list
//! is `None`.

use super::list_items::{list_separator, Separator};
use crate::generators::date_offset::Instant;
use crate::model::Gen;

/// What one part of a cell was dealt: a `<mix>` its case, a `<gen>` what it made there.
#[derive(Clone, Debug, Default)]
pub struct DealtPart {
    /// The case, the length group of a number or the length of a list; `None` when none was dealt.
    pub pick: Option<usize>,
    /// What the generator printed; empty for a mix.
    pub text: String,
}

#[derive(Clone, Debug, Default)]
pub struct CellNotes {
    pub separators: Option<Vec<Option<Separator>>>,
    pub instants: Option<Vec<Instant>>,
    pub dealt: Option<Vec<Vec<DealtPart>>>,
}

impl CellNotes {
    /// Empty notes over `count` cells of the kinds asked for; `None` when none is.
    pub fn of(count: usize, lists: bool, dates: bool, parts: bool) -> Option<Self> {
        (lists || dates || parts).then(|| Self {
            separators: lists.then(|| vec![None; count]),
            instants: dates.then(|| vec![None; count]),
            dealt: parts.then(|| vec![Vec::new(); count]),
        })
    }

    /// Empty notes of the same kinds over another number of cells.
    #[must_use]
    pub fn like(&self, count: usize) -> Self {
        Self {
            separators: self.separators.as_ref().map(|_| vec![None; count]),
            instants: self.instants.as_ref().map(|_| vec![None; count]),
            dealt: self.dealt.as_ref().map(|_| vec![Vec::new(); count]),
        }
    }

    /// Build one part of these cells with the notes it may leave: all of them for the `sole` part
    /// of the value; any other says only what it was dealt.
    pub fn for_part<T>(
        notes: Option<&mut Self>,
        sole: bool,
        build: impl FnOnce(Option<&mut Self>) -> T,
    ) -> T {
        match notes {
            Some(notes) if !sole && notes.dealt.is_some() => {
                let mut own = Self {
                    dealt: notes.dealt.take(),
                    ..Self::default()
                };
                let built = build(Some(&mut own));
                notes.dealt = own.dealt;
                built
            }
            notes => build(notes.filter(|_| sole)),
        }
    }

    /// Say of every cell that `gen` made it, alone, from the date in `dates`.
    pub fn made(&mut self, gen: &Gen, dates: Vec<Instant>) {
        if let Some(separators) = &mut self.separators {
            separators.fill(list_separator(gen));
        }
        if let Some(instants) = &mut self.instants {
            *instants = dates;
        }
    }

    /// What `from` says of its cell `i` is what this says of its cell `at`.
    pub fn take(&mut self, at: usize, from: &Self, i: usize) {
        if let (Some(own), Some(theirs)) = (&mut self.separators, &from.separators) {
            own[at].clone_from(&theirs[i]);
        }
        if let (Some(own), Some(theirs)) = (&mut self.instants, &from.instants) {
            own[at] = theirs[i];
        }
        if let (Some(own), Some(theirs)) = (&mut self.dealt, &from.dealt) {
            own[at].extend_from_slice(&theirs[i]);
        }
    }
}
