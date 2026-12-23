//! What a build says about each of its cells beside the text: what joins the list the cell holds
//! ([`list_items`](super::list_items)) and the date it was printed from
//! ([`instants`](super::instants)).
//!
//! A `<mix>` and a `<switch>` hand their cells up through as many levels as the config nests them,
//! and both notes travel the same way: a note belongs to a cell only when ONE part made the whole
//! of it. A note nobody asked for is not collected — its list is `None`.

use super::list_items::{list_separator, Separator};
use crate::generators::date_offset::Instant;
use crate::model::Gen;

#[derive(Clone, Debug)]
pub struct CellNotes {
    pub separators: Option<Vec<Option<Separator>>>,
    pub instants: Option<Vec<Instant>>,
}

impl CellNotes {
    /// Empty notes over `count` cells of the kinds asked for; `None` when neither is.
    pub fn of(count: usize, lists: bool, dates: bool) -> Option<Self> {
        (lists || dates).then(|| Self {
            separators: lists.then(|| vec![None; count]),
            instants: dates.then(|| vec![None; count]),
        })
    }

    /// Empty notes of the same kinds over another number of cells.
    #[must_use]
    pub fn like(&self, count: usize) -> Self {
        Self {
            separators: self.separators.as_ref().map(|_| vec![None; count]),
            instants: self.instants.as_ref().map(|_| vec![None; count]),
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
    }
}
