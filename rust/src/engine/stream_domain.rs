//! Which rows a streaming column is built over, and how they are numbered: all of them, the rows
//! a `parent=` value selects, a `<mix>` or `<switch>` case's, an `if=` branch's.
//!
//! One rule for every one of them: a group's rows are numbered 0, 1, 2 … in the order of the
//! file. A share inside the group is dealt from a deck read at those numbers, so it is exact on
//! every full window of the group's rows as they stand in the file. The in-memory engine has the
//! rows in hand and gets the same numbers by counting them; here they come from a [`Tally`].
//!
//! Nothing here holds the engine. A group no deck decides asks its question of [`Rows`], which
//! every method takes from its caller, and no cell of a partition is borrowed while the question
//! is being answered — it may itself read another partition.

use std::cell::{Cell, OnceCell, RefCell};
use std::collections::{BTreeMap, HashMap};
use std::rc::Rc;
use std::sync::Arc;

use super::distinct_shares::JointDecks;
use super::row_pool::Rows;
use super::stream::here;
use super::EngineResult;
use crate::distribution::deck::{self, Deck};
use crate::distribution::tally::Tally;
use crate::format::whitespace::Trimmed;
use crate::generators::repeat::Deal;
use crate::model::SequenceSpec;

/// The rows a column is built over.
#[derive(Clone, Debug)]
pub(super) struct Domain {
    of: DomainOf,
    /// The column takes part in a uniq: its layouts are dealt whole-run
    /// ([`deck::deck_for_whole_run`]) over [`Domain::size`] rows. The one place a size is a layout
    /// input — see `per_row::Stream::whole_run` for why uniq keeps it.
    pub whole_run: bool,
}

#[derive(Clone, Debug)]
enum DomainOf {
    /// Every row of a run this long, each its own number.
    All(u64),
    /// One part of a partition.
    Part(Rc<Partition>, i32),
    /// The rows of one address of a repeating `${{…}}` template. A list is read by the place of
    /// its elements, never by the row's number, so a row's number here is the row.
    Elements(Rc<Places>, i32),
}

/// Where the elements of a repeating column stand when its rows are split by address: the column
/// deals its lengths over all its rows, and the elements of each address are numbered down the
/// file.
#[derive(Debug)]
pub(super) struct Places {
    whose: Rc<Partition>,
    over: Domain,
    lengths: Deal,
    /// One more than the most a row keeps: a row's card is its part and what it keeps in one.
    width: usize,
    elements: Tally,
}

impl Places {
    pub fn of(whose: Rc<Partition>, over: Domain, lengths: Deal, most: usize) -> Rc<Self> {
        Rc::new(Self {
            whose,
            over,
            lengths,
            width: most + 1,
            elements: Tally::adding(most + 1),
        })
    }

    /// The rows of address `part`.
    pub fn domain(self: &Rc<Self>, part: usize, whole_run: bool) -> Domain {
        Domain {
            of: DomainOf::Elements(self.clone(), part as i32),
            whole_run,
        }
    }

    fn keep_at(&self, i: i32, rows: &dyn Rows) -> EngineResult<usize> {
        let number = self.over.pop_index_at(i, rows)?.unwrap_or(0);
        Ok(self.lengths.keep_at(number))
    }

    fn start_of(&self, i: i32, rows: &dyn Rows) -> EngineResult<u64> {
        let card_at = |row: u64| -> EngineResult<i32> {
            let part = self.whose.part_at(row as i32, rows)?;
            if part < 0 {
                return Ok(-1);
            }
            Ok(part * self.width as i32 + self.keep_at(row as i32, rows)? as i32)
        };
        let start = self.elements.before(i.max(0) as u64, &card_at)?;
        Ok(start.unwrap_or(0))
    }
}

impl Domain {
    /// The whole run: every row is its own number.
    pub fn full(count: i32, whole_run: bool) -> Self {
        Self {
            of: DomainOf::All(count.max(0) as u64),
            whole_run,
        }
    }

    /// The same rows, dealt whole-run when `on`.
    pub fn dealt_whole_run(self, on: bool) -> Self {
        Self {
            whole_run: on,
            ..self
        }
    }

    /// Is every row of the run in it?
    pub fn is_full(&self) -> bool {
        matches!(self.of, DomainOf::All(_))
    }

    /// Is row `i` one of them? Never counts, so a column that needs no number pays for none.
    pub fn has(&self, i: i32, rows: &dyn Rows) -> EngineResult<bool> {
        match &self.of {
            DomainOf::All(_) => Ok(true),
            DomainOf::Part(partition, part) => Ok(partition.part_at(i, rows)? == *part),
            DomainOf::Elements(places, part) => Ok(places.whose.part_at(i, rows)? == *part),
        }
    }

    /// Row `i`'s number among them, in file order; `None` when it is not one of them.
    pub fn pop_index_at(&self, i: i32, rows: &dyn Rows) -> EngineResult<Option<u64>> {
        match &self.of {
            DomainOf::All(_) => Ok(Some(i.max(0) as u64)),
            DomainOf::Part(partition, part) => partition.number_at(i, *part, rows),
            DomainOf::Elements(..) => Ok(self.has(i, rows)?.then_some(i.max(0) as u64)),
        }
    }

    /// How many values row `i` of a repeating column keeps, `None` when it is not one of these.
    /// `own` are the lengths dealt over these rows, for a column nothing wider dealt them to.
    pub fn keep_at(&self, i: i32, own: &Deal, rows: &dyn Rows) -> EngineResult<Option<usize>> {
        let Some(p) = self.pop_index_at(i, rows)? else {
            return Ok(None);
        };
        Ok(Some(match &self.of {
            DomainOf::Elements(places, _) => places.keep_at(i, rows)?,
            _ => own.keep_at(p),
        }))
    }

    /// The same, and the first value slot of the row.
    pub fn slots_at(
        &self,
        i: i32,
        own: &Deal,
        rows: &dyn Rows,
    ) -> EngineResult<Option<(usize, u64)>> {
        let Some(p) = self.pop_index_at(i, rows)? else {
            return Ok(None);
        };
        Ok(Some(match &self.of {
            DomainOf::Elements(places, _) => (places.keep_at(i, rows)?, places.start_of(i, rows)?),
            _ => own.at(p),
        }))
    }

    /// How many of the run's rows are in it. Reads the whole run where no deck answers it.
    pub fn size(&self, rows: &dyn Rows) -> EngineResult<u64> {
        match &self.of {
            DomainOf::All(count) => Ok(*count),
            DomainOf::Part(partition, part) => partition.size(*part, rows),
            DomainOf::Elements(places, _) => places.over.size(rows),
        }
    }
}

/// Which part row `i` belongs to, −1 for none.
type PartAt = Box<dyn Fn(i32, &dyn Rows) -> EngineResult<i32>>;

/// Rows split into parts, each part a domain of its own.
pub(super) struct Partition {
    by: By,
    /// How many of the run's rows each part holds, once someone asked.
    sizes: OnceCell<Vec<u64>>,
}

enum By {
    /// The parts of a domain by the card each of its rows is dealt.
    Card {
        deck: Rc<LaidDeck>,
        over: Domain,
        parts: usize,
        part_of: Rc<[i32]>,
        /// Made at the first row that asks, as a deck dealt whole-run is laid out only then.
        tally: OnceCell<Tally>,
    },
    /// The parts of the run by a question about each row, for a group no single deck decides: a
    /// condition on two columns, a subject that is a formula, a parent that is a number. Its rows
    /// are counted from the first one.
    Question {
        part_at: PartAt,
        count: u64,
        /// The row last asked about and its part: the same row is asked about once for the
        /// branch it takes and once for its number.
        last: Cell<Option<(i32, i32)>>,
        tally: Tally,
    },
}

impl std::fmt::Debug for Partition {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let by = match &self.by {
            By::Card { .. } => "card",
            By::Question { .. } => "question",
        };
        f.debug_struct("Partition").field("by", &by).finish()
    }
}

/// The parts of a domain by the card each of its rows is dealt; `part_of` puts a card into a
/// part, −1 for none.
pub(super) fn dealt_partition(
    deck: Rc<LaidDeck>,
    over: Domain,
    parts: usize,
    part_of: Rc<[i32]>,
) -> Rc<Partition> {
    Rc::new(Partition {
        by: By::Card {
            deck,
            over,
            parts,
            part_of,
            tally: OnceCell::new(),
        },
        sizes: OnceCell::new(),
    })
}

/// The parts of a run of `count` rows by a question about each row. There may be more of them than
/// `parts` says: a row may be the first to name one.
pub(super) fn counted_partition(
    part_at: impl Fn(i32, &dyn Rows) -> EngineResult<i32> + 'static,
    parts: usize,
    count: i32,
) -> Rc<Partition> {
    Rc::new(Partition {
        by: By::Question {
            part_at: Box::new(part_at),
            count: count.max(0) as u64,
            last: Cell::new(None),
            tally: Tally::counting(parts),
        },
        sizes: OnceCell::new(),
    })
}

impl Partition {
    /// The rows of part `part`, dealt whole-run when `whole_run`.
    pub fn domain(self: &Rc<Self>, part: usize, whole_run: bool) -> Domain {
        Domain {
            of: DomainOf::Part(self.clone(), part as i32),
            whole_run,
        }
    }

    /// The part row `i` belongs to, −1 for none.
    pub fn part_at(&self, i: i32, rows: &dyn Rows) -> EngineResult<i32> {
        match &self.by {
            By::Card { over, .. } => match over.pop_index_at(i, rows)? {
                Some(p) => self.part_of_number(p, rows),
                None => Ok(-1),
            },
            By::Question { part_at, last, .. } => {
                if let Some((row, part)) = last.get() {
                    if row == i {
                        return Ok(part);
                    }
                }
                let part = part_at(i, rows)?;
                last.set(Some((i, part)));
                Ok(part)
            }
        }
    }

    /// Row `i`'s number among the rows of `part`, `None` when it is not one of them.
    fn number_at(&self, i: i32, part: i32, rows: &dyn Rows) -> EngineResult<Option<u64>> {
        match &self.by {
            By::Card { deck, over, .. } => {
                let Some(p) = over.pop_index_at(i, rows)? else {
                    return Ok(None);
                };
                if self.part_of_number(p, rows)? != part {
                    return Ok(None);
                }
                let deck = deck.get(rows)?;
                self.card_tally(rows)?.before(p, &|idx| card_at(deck, idx))
            }
            By::Question { tally, .. } => {
                if self.part_at(i, rows)? != part {
                    return Ok(None);
                }
                tally.before(i.max(0) as u64, &|idx| self.part_at(idx as i32, rows))
            }
        }
    }

    fn size(&self, part: i32, rows: &dyn Rows) -> EngineResult<u64> {
        let sizes = match self.sizes.get() {
            Some(sizes) => sizes,
            None => {
                let counted = match &self.by {
                    By::Card { deck, over, .. } => {
                        let size = over.size(rows)?;
                        let deck = deck.get(rows)?;
                        self.card_tally(rows)?
                            .totals(size, &|idx| card_at(deck, idx))?
                    }
                    By::Question { count, tally, .. } => {
                        tally.totals(*count, &|idx| self.part_at(idx as i32, rows))?
                    }
                };
                self.sizes.get_or_init(|| counted)
            }
        };
        Ok(lane(part)
            .and_then(|part| sizes.get(part).copied())
            .unwrap_or(0))
    }

    /// The part of the row numbered `p` in the domain a deck is dealt over.
    fn part_of_number(&self, p: u64, rows: &dyn Rows) -> EngineResult<i32> {
        let By::Card { deck, part_of, .. } = &self.by else {
            return Ok(-1);
        };
        let deck = deck.get(rows)?;
        let card = self.card_tally(rows)?.card(p, &|idx| card_at(deck, idx))?;
        Ok(lane(card)
            .and_then(|card| part_of.get(card).copied())
            .unwrap_or(-1))
    }

    /// The count of a deck's cards by part.
    fn card_tally(&self, rows: &dyn Rows) -> EngineResult<&Tally> {
        match &self.by {
            By::Question { tally, .. } => Ok(tally),
            By::Card {
                deck,
                parts,
                part_of,
                tally,
                ..
            } => {
                if let Some(made) = tally.get() {
                    return Ok(made);
                }
                let made = Tally::of_deck(deck.get(rows)?, *parts, part_of.clone(), None);
                Ok(tally.get_or_init(|| made))
            }
        }
    }
}

fn lane(at: i32) -> Option<usize> {
    usize::try_from(at).ok()
}

fn card_at(deck: &Deck, idx: u64) -> EngineResult<i32> {
    Ok(deck.category_at(idx) as i32)
}

/// The deck a layout over a domain is dealt from.
#[derive(Debug)]
pub(super) enum LaidDeck {
    Windows(Deck),
    /// A column that takes part in a uniq: one window, the size of its domain. It waits for the
    /// first row that reads it — how many rows it holds may be known only once every column above
    /// this one is settled.
    WholeRun {
        domain: Domain,
        weights: Arc<[u64]>,
        seed: String,
        stream_id: String,
        deck: OnceCell<Deck>,
    },
}

impl LaidDeck {
    pub fn over(
        domain: &Domain,
        weights: &Arc<[u64]>,
        seed: &str,
        stream_id: &str,
        joint: &JointDecks,
    ) -> EngineResult<Rc<Self>> {
        if !domain.whole_run {
            let deck = match joint.get(stream_id) {
                Some(deck) => deck.clone(),
                None => deck::deck_with(weights, deck::permute_key(seed, stream_id))?,
            };
            return Ok(Rc::new(Self::Windows(deck)));
        }
        // Weights that cannot be dealt are refused here, not at the first row.
        deck::deck_shape(weights)?;
        Ok(Rc::new(Self::WholeRun {
            domain: domain.clone(),
            weights: weights.clone(),
            seed: seed.to_string(),
            stream_id: stream_id.to_string(),
            deck: OnceCell::new(),
        }))
    }

    fn get(&self, rows: &dyn Rows) -> EngineResult<&Deck> {
        match self {
            Self::Windows(deck) => Ok(deck),
            Self::WholeRun {
                domain,
                weights,
                seed,
                stream_id,
                deck,
            } => {
                if let Some(laid) = deck.get() {
                    return Ok(laid);
                }
                let size = domain.size(rows)? as usize;
                let laid = deck::deck_for_whole_run(size, weights, seed, stream_id)?;
                Ok(deck.get_or_init(|| laid))
            }
        }
    }

    /// The card dealt to the row numbered `p`.
    pub fn card(&self, p: u64, rows: &dyn Rows) -> EngineResult<usize> {
        Ok(self.get(rows)?.category_at(p))
    }
}

/// A column dealt from a list, as its children, a `<switch>` on it and an `if=` about it see it.
#[derive(Clone, Debug)]
pub(super) struct ParentCapable {
    /// The list's values, in order.
    pub values: Arc<Vec<String>>,
    /// Every row of the run prints exactly the value it was dealt — no `missing=`, `anomaly=`,
    /// `mask=` or `case=`, no parent of its own — so a question about the printed cell is a
    /// question about the list.
    pub plain: bool,
    deck: Rc<LaidDeck>,
    over: Domain,
    rows: RefCell<HashMap<String, Domain>>,
}

impl ParentCapable {
    pub fn new(deck: Rc<LaidDeck>, over: Domain, values: Arc<Vec<String>>) -> Self {
        Self {
            values,
            plain: over.is_full(),
            deck,
            over,
            rows: RefCell::new(HashMap::new()),
        }
    }

    /// The same column where a row may print something else than the value it was dealt.
    pub fn reworded(self) -> Self {
        Self {
            plain: false,
            ..self
        }
    }

    /// The column's rows by the value dealt: `part_of` puts a value into a part, −1 for none.
    pub fn split(&self, part_of: impl Fn(&str) -> i32, parts: usize) -> Rc<Partition> {
        let part_of: Rc<[i32]> = self.values.iter().map(|v| part_of(v)).collect();
        dealt_partition(self.deck.clone(), self.over.clone(), parts, part_of)
    }

    /// The rows dealt `value`, however many times the list writes it.
    pub fn rows_of(&self, value: &str) -> Domain {
        if let Some(domain) = self.rows.borrow().get(value) {
            return domain.clone();
        }
        let domain = self
            .split(|v| if v == value { 0 } else { -1 }, 1)
            .domain(0, self.over.whole_run);
        self.rows
            .borrow_mut()
            .insert(value.to_string(), domain.clone());
        domain
    }
}

/// `parent=` as a question about one row: the column asked, and the value it must hold — any
/// value at all for a bare `parent="Name"`.
#[derive(Clone, Debug)]
pub(super) struct ParentQuestion {
    pub column: String,
    pub value: Option<String>,
}

impl ParentQuestion {
    pub fn keeps(&self, i: i32, rows: &dyn Rows) -> EngineResult<bool> {
        let cell = rows.cell(&self.column, i.max(0) as usize)?;
        Ok(match &self.value {
            None => cell.is_some(),
            Some(value) => cell.as_deref() == Some(value.as_str()),
        })
    }

    /// The rows it keeps, of a run of `count`.
    pub fn rows(self, count: i32, whole_run: bool) -> Domain {
        counted_partition(
            move |i, rows| Ok(if self.keeps(i, rows)? { 0 } else { -1 }),
            1,
            count,
        )
        .domain(0, whole_run)
    }
}

/// `parent=` split into the column it names and, after the first dot, the value.
pub(super) fn parent_of(spec: &SequenceSpec) -> Option<(&str, Option<&str>)> {
    let reference = spec.parent.as_deref()?.trimmed();
    if reference.is_empty() {
        return None;
    }
    Some(match reference.split_once('.') {
        Some((name, value)) => (name, Some(value)),
        None => (reference, None),
    })
}

/// The rows a sequence applies to: every one, or the ones its `parent=` names.
///
/// `parent_column` is where the parent's cells are read when no list decides them: the column as
/// it was drawn when that is kept, the column itself otherwise, `None` for a name nothing above
/// declares (see `StreamEngine::parent_column`).
pub(super) fn domain_of(
    spec: &SequenceSpec,
    parents: &BTreeMap<String, ParentCapable>,
    parent_column: impl FnOnce(&str) -> Option<String>,
    count: i32,
    whole_run: bool,
) -> EngineResult<Domain> {
    let Some((name, value)) = parent_of(spec) else {
        return Ok(Domain::full(count, whole_run));
    };
    if let (Some(value), Some(parent)) = (value, parents.get(name)) {
        return Ok(parent.rows_of(value).dealt_whole_run(whole_run));
    }
    let Some(column) = parent_column(name) else {
        return here(
            &format!("parent \"{name}\" (no column of that name is declared above)"),
            &spec.name,
        );
    };
    let question = ParentQuestion {
        column,
        value: value.map(str::to_string),
    };
    Ok(question.rows(count, whole_run))
}
