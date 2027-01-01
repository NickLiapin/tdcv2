//! `missing=`, `anomaly=` and the formatting for the streaming engines: a column finished a row at a
//! time, with its `anomaly_flag=` and its dates beside it.
//!
//! The decks are the ones the in-memory engine deals from ([`modifiers`](super::modifiers)). What a
//! row needs beside them is a number: its own in the group of rows the column has, or, under
//! `missing_when=`, how many of the rows above it the condition picked. That one is counted from the
//! first row, as the rows of an `if=` branch are, unless a deck answers it.
//!
//! Nothing here holds the engine: whoever reads a cell hands in what is asked of the row
//! ([`Reading`]). The port of the reference's `sequence/stream-modifiers.ts`.

use std::cell::{Cell, RefCell};
use std::rc::Rc;

use super::if_branch_key::if_branch_values;
use super::modifiers::{label_of, Fate, FateDecks, Modifiers, RawList};
use super::per_row::Draws;
use super::row_pool::Rows;
use super::stream_domain::{Domain, ParentCapable};
use super::EngineResult;
use crate::distribution::tally::Tally;
use crate::generators::date_offset::{Instant, NO_DATE};
use crate::generators::repeat::{self, Deal};
use crate::model::{Branch, Gen};
use crate::sequence::bound_columns::reads_own_value;

/// Where a column stands: its stream, its rows, and the columns beside it.
pub(super) struct Place<'a, 'p> {
    pub stream_id: &'a str,
    pub seed: &'a str,
    pub domain: Domain,
    /// The columns whose deck answers a condition on them; `None` for any other name.
    pub dealt: &'a dyn Fn(&str) -> Option<&'p ParentCapable>,
    pub is_column: &'a dyn Fn(&str) -> bool,
}

/// What a cell asks of the run while it is being read.
pub(super) struct Reading<'a> {
    pub rows: &'a dyn Rows,
    /// The value of a row as it is drawn; `None` for a row without one.
    pub raw: &'a dyn Fn(i32) -> EngineResult<Option<String>>,
    /// Does the condition of `missing_when=` pick this value of the row?
    pub eligible: &'a dyn Fn(&str, i32, &str) -> EngineResult<bool>,
}

/// Everything the attributes of a generator do to its values once they are drawn.
#[derive(Debug)]
pub(super) struct Finishing {
    gen_type: String,
    own: Modifiers,
    decks: FateDecks,
    domain: Domain,
    /// Of a column with `repeat=`: how a list is joined, and the lengths dealt to the rows of this
    /// column, whose slots number the elements.
    lists: Option<(repeat::Spec, Deal)>,
    /// The rows the condition of `missing_when=` picks.
    picked: Option<Picked>,
    raw: LastRow<Rc<str>>,
    value: LastRow<Rc<Value>>,
    list: LastRow<Rc<List>>,
}

/// One value and what it was dealt.
#[derive(Debug)]
struct Value {
    raw: String,
    fate: Fate,
}

/// A finished list, and the label of each of its elements.
#[derive(Debug)]
pub(super) struct List {
    text: String,
    labels: String,
}

/// The rows a condition picks, numbered in the order of the file.
#[derive(Debug)]
enum Picked {
    /// It is about one dealt list, whose deck answers it: nothing is counted.
    Dealt(Domain),
    /// Asked about every row, picked or not. The row last asked about is kept: it is asked once for
    /// the cell and once for its number.
    Counted(Tally, Cell<Option<(i32, bool)>>),
}

/// What was answered about the last row asked about: a cell, its flag and its date are read one after
/// another.
#[derive(Debug)]
struct LastRow<T>(RefCell<Option<(i32, Option<T>)>>);

impl<T> Default for LastRow<T> {
    fn default() -> Self {
        Self(RefCell::new(None))
    }
}

impl<T: Clone> LastRow<T> {
    fn get(&self, row: i32) -> Option<Option<T>> {
        let seen = self.0.borrow();
        let (_, answer) = seen.as_ref().filter(|(of, _)| *of == row)?;
        Some(answer.clone())
    }

    fn keep(&self, row: i32, answer: Option<T>) -> Option<T> {
        *self.0.borrow_mut() = Some((row, answer.clone()));
        answer
    }
}

impl Finishing {
    /// `None` for a column of single values that prints what it drew.
    pub fn of(gen: &Gen, place: &Place<'_, '_>) -> EngineResult<Option<Self>> {
        let own = Modifiers::of(gen)?;
        let list = repeat::parse(&gen.attrs)?;
        if own.is_none() && list.is_none() {
            return Ok(None);
        }
        let own = own.unwrap_or_default();
        let (seed, id) = (place.seed, place.stream_id);
        let decks = own.decks_of(|| Draws {
            seed: seed.to_string(),
            id: id.to_string(),
        })?;
        let lists = match list {
            Some(spec) => {
                let deal = repeat::deal(&spec, seed, id)?;
                Some((spec, deal))
            }
            None => None,
        };
        let picked = own.when().filter(|_| lists.is_none());
        let picked = picked.map(|when| Picked::by(when, place));
        Ok(Some(Self {
            gen_type: gen.gen_type.clone(),
            own,
            decks,
            domain: place.domain.clone(),
            lists,
            picked,
            raw: LastRow::default(),
            value: LastRow::default(),
            list: LastRow::default(),
        }))
    }

    // ── one value a row ─────────────────────────────────────────────────────

    /// The value of a row as it is printed.
    pub fn value_at(&self, row: i32, of: &Reading<'_>) -> EngineResult<Option<String>> {
        if !self.own.deals() {
            let raw = (of.raw)(row)?;
            return raw.map(|raw| self.own.spelled(raw)).transpose();
        }
        Ok(match self.dealt_at(row, of)? {
            Some(value) => Some(self.own.printed(value.raw.clone(), value.fate)?.0),
            None => None,
        })
    }

    /// What `anomaly_flag=` says of it.
    pub fn label_at(&self, row: i32, of: &Reading<'_>) -> EngineResult<Option<String>> {
        Ok(match self.dealt_at(row, of)? {
            Some(value) => Some(label_of(self.own.printed(value.raw.clone(), value.fate)?.1)),
            None => None,
        })
    }

    /// The date behind it, when it was drawn with this one: a value left blank has none.
    pub fn date_at(&self, row: i32, drawn: Instant, of: &Reading<'_>) -> EngineResult<Instant> {
        if drawn.is_none() || !self.own.blanks() {
            return Ok(drawn);
        }
        let blank = self
            .dealt_at(row, of)?
            .is_some_and(|value| value.fate.blank);
        Ok(if blank { Some(NO_DATE) } else { drawn })
    }

    fn dealt_at(&self, row: i32, of: &Reading<'_>) -> EngineResult<Option<Rc<Value>>> {
        if let Some(seen) = self.value.get(row) {
            return Ok(seen);
        }
        // A row with no value has none to lose.
        let Some(raw) = self.raw_at(row, of)? else {
            return Ok(self.value.keep(row, None));
        };
        let spiked = self.is_spiked(row, of)?;
        let number = match &self.picked {
            _ if !self.own.blanks() => None,
            None => Some(self.domain.pop_index_at(row, of.rows)?.unwrap_or(0)),
            Some(picked) => self.picked_number(picked, row, of)?,
        };
        let fate = Fate {
            spiked,
            blank: number.is_some_and(|number| self.decks.is_blank(number)),
            eligible: None,
        };
        let raw = raw.to_string();
        Ok(self.value.keep(row, Some(Rc::new(Value { raw, fate }))))
    }

    fn is_spiked(&self, row: i32, of: &Reading<'_>) -> EngineResult<bool> {
        if !self.own.spikes() {
            return Ok(false);
        }
        let number = self.domain.pop_index_at(row, of.rows)?.unwrap_or(0);
        Ok(self.decks.is_spiked(number))
    }

    /// A condition on the value asks for it before the cell does.
    fn raw_at(&self, row: i32, of: &Reading<'_>) -> EngineResult<Option<Rc<str>>> {
        if let Some(seen) = self.raw.get(row) {
            return Ok(seen);
        }
        let raw = (of.raw)(row)?;
        Ok(self.raw.keep(row, raw.map(Rc::from)))
    }

    // ── which rows may go missing ───────────────────────────────────────────

    /// The number of the row among those the condition picks; `None` for one it does not pick.
    fn picked_number(
        &self,
        picked: &Picked,
        row: i32,
        of: &Reading<'_>,
    ) -> EngineResult<Option<u64>> {
        match picked {
            Picked::Dealt(rows) => rows.pop_index_at(row, of.rows),
            Picked::Counted(tally, last) => {
                if !self.picks(last, row, of)? {
                    return Ok(None);
                }
                let lane = |idx: u64| Ok(i32::from(self.picks(last, idx as i32, of)?) - 1);
                tally.before(row.max(0) as u64, &lane)
            }
        }
    }

    fn picks(
        &self,
        last: &Cell<Option<(i32, bool)>>,
        row: i32,
        of: &Reading<'_>,
    ) -> EngineResult<bool> {
        if let Some((_, answer)) = last.get().filter(|(seen, _)| *seen == row) {
            return Ok(answer);
        }
        let answer = self.asks(row, of)?;
        last.set(Some((row, answer)));
        Ok(answer)
    }

    fn asks(&self, row: i32, of: &Reading<'_>) -> EngineResult<bool> {
        let Some(when) = self.own.when() else {
            return Ok(true);
        };
        if !self.domain.has(row, of.rows)? {
            return Ok(false);
        }
        if !reads_own_value(Some(when)) {
            return (of.eligible)(when, row, "");
        }
        let Some(raw) = self.raw_at(row, of)? else {
            return Ok(false);
        };
        let spiked = self.is_spiked(row, of)?;
        (of.eligible)(when, row, &self.own.after_spike(&raw, spiked))
    }

    // ── a list a row ────────────────────────────────────────────────────────

    /// The list of a row; `draw` makes it as it is drawn, for the finishing it is handed.
    pub fn list_at<'d>(
        &self,
        row: i32,
        rows: &dyn Rows,
        draw: impl FnOnce(&FinishList<'_>) -> EngineResult<Option<List>> + 'd,
    ) -> EngineResult<Option<Rc<List>>> {
        if let Some(seen) = self.list.get(row) {
            return Ok(seen);
        }
        let Some((spec, deal)) = &self.lists else {
            return Ok(None);
        };
        let start = match self.own.deals() {
            true => self.domain.slots_at(row, deal, rows)?,
            false => None,
        };
        let finish = FinishList {
            by: self,
            spec,
            start: start.map_or(0, |(_, start)| start),
        };
        let list = draw(&finish)?;
        Ok(self.list.keep(row, list.map(Rc::new)))
    }

    // ── what a cell drawn again keeps ───────────────────────────────────────

    /// What `anomaly=` and `missing=` dealt to the values of a row; `None` without either, and on a
    /// row without a value.
    pub fn fates_at(&self, row: i32, of: &Reading<'_>) -> EngineResult<Option<Rc<[Fate]>>> {
        if !self.decks.deal_any() {
            return Ok(None);
        }
        if let Some((_, deal)) = &self.lists {
            let slots = self.domain.slots_at(row, deal, of.rows)?;
            return Ok(slots.map(|(keep, start)| self.decks.of_list(keep, start)));
        }
        let Some(number) = self.domain.pop_index_at(row, of.rows)? else {
            return Ok(None);
        };
        // Noted where the condition asks about the value itself.
        let eligible = match &self.picked {
            Some(picked) if reads_own_value(self.own.when()) => {
                Some(self.picked_number(picked, row, of)?.is_some())
            }
            _ => None,
        };
        Ok(Some(self.decks.of_value(number, eligible)))
    }
}

/// Finishes the list of one row.
pub(super) struct FinishList<'a> {
    by: &'a Finishing,
    spec: &'a repeat::Spec,
    start: u64,
}

impl FinishList<'_> {
    pub fn of(&self, drawn: RawList<'_>) -> EngineResult<List> {
        let by = self.by;
        let own = &by.own;
        let finished = own.finish_list(&by.gen_type, drawn, &by.decks, self.start, None)?;
        Ok(List {
            text: finished.joined(self.spec)?,
            labels: finished.labels(&self.spec.separator),
        })
    }
}

impl List {
    pub fn text(&self) -> &str {
        &self.text
    }

    pub fn labels(&self) -> &str {
        &self.labels
    }
}

impl Picked {
    fn by(when: &str, place: &Place<'_, '_>) -> Self {
        let plain = |name: &str| (place.dealt)(name).filter(|subject| subject.plain);
        let only = [Branch {
            if_expr: Some(when.to_string()),
            gen: Gen::new("text", Default::default()),
        }];
        // A condition on one dealt list.
        let taken = match place.domain.is_full() {
            true => {
                let values = |name: &str| plain(name).map(|subject| subject.values.clone());
                if_branch_values(&only, 0, values, place.is_column)
            }
            false => None,
        };
        match taken.and_then(|taken| Some((plain(&taken.on)?, taken.values))) {
            Some((subject, values)) => Self::Dealt(
                subject
                    .split(|value| if values.contains(value) { 0 } else { -1 }, 1)
                    .domain(0, false),
            ),
            None => Self::Counted(Tally::counting(1), Cell::new(None)),
        }
    }
}
