//! `repeat=` built in memory the way the streaming engine builds it.
//!
//! A repeating column has two deals, not one. How MANY values a row keeps is dealt from the
//! lengths deck (`#replen`, see [`repeat::deal`]), by the row's number in its group. What those
//! values ARE then depends on the generator: a list is dealt from a values deck over the slot
//! space and read at the row's slots — and so is a pack whose body keeps a share — while anything
//! drawn takes one seekable sub-stream per element, `#e0`, `#e1`, and so on, with whatever share it
//! declares dealt over the slots (see [`repeat_shares`](super::repeat_shares)).
//!
//! Both halves are keyed by `(seed, stream_id)` and mirror the reference's `repeat-keyed.ts`. A
//! build with nothing to key by — an inline generator inside a pack body — is handed a key drawn
//! from its PRNG (see [`layout_draws`](super::per_row::layout_draws)) and takes the same road.
//!
//! Everything here answers with the elements as they were drawn. What happens to them afterwards is
//! in [`modifiers`](super::modifiers).

use std::cell::RefCell;
use std::rc::Rc;
use std::sync::Arc;

use super::held_elements::{Held, HeldElement};
use super::memory::{self, Env, Neighbours, Siblings};
use super::modifiers::RawList;
use super::per_row::{Draws, Stream};
use super::repeat_shares::{ElementWalks, LengthGroups};
use super::EngineResult;
use crate::distribution::deck::{self, Deck};
use crate::generators::advanced_regex::Walked;
use crate::generators::repeat::{self, Lengths};
use crate::model::Gen;
use crate::prng::seekable;

/// The lists of a repeating column, asked for one position after another.
pub(super) enum Lists<'a, 'e> {
    /// `order="sequential"` with a fixed repeat: the values of a row are decided by its number in its
    /// group, so there is nothing to deal and nothing to draw.
    Walked {
        list: Vec<String>,
        cycle: bool,
        size: usize,
    },
    /// A list whose every element is dealt from one deck, over the slots.
    Dealt {
        values: Arc<Vec<String>>,
        deck: Deck,
        deal: Box<dyn Lengths>,
    },
    Chosen(Chosen),
    /// A pack whose BODY keeps a share of its own, built over the slots, one cell per element. Built
    /// an element at a time, the share came down to chance.
    Body {
        cells: Vec<String>,
        deal: Box<dyn Lengths>,
    },
    Drawn(Box<Drawn<'a, 'e>>),
    /// A template whose address a column completes: the lists of each address apart, and where the
    /// list of each position stands among them.
    ByAddress {
        parts: Vec<Lists<'a, 'e>>,
        places: Vec<(usize, usize)>,
    },
}

impl Lists<'_, '_> {
    pub fn at(&self, position: usize) -> EngineResult<RawList<'_>> {
        Ok(match self {
            Self::Walked { list, cycle, size } => {
                RawList::of(memory::sequential_row(list, position, *size, *cycle)?)
            }
            Self::Dealt { values, deck, deal } => {
                RawList::of(dealt(values, deck, deal.at(position as u64)))
            }
            Self::Chosen(chosen) => RawList::of(chosen.at(position)?),
            Self::Body { cells, deal } => {
                let (keep, start) = deal.at(position as u64);
                RawList::of(cells[start as usize..start as usize + keep].to_vec())
            }
            Self::Drawn(drawn) => return drawn.at(position),
            Self::ByAddress { parts, places } => {
                let (part, at) = places[position];
                return parts[part].at(at);
            }
        })
    }
}

/// How many slots the first `count` lists take.
pub(super) fn slots_of(deal: &dyn Lengths, count: usize) -> usize {
    count.checked_sub(1).map_or(0, |last| {
        let (keep, start) = deal.at(last as u64);
        start as usize + keep
    })
}

/// The values a deck dealt the slots of a row.
pub(super) fn dealt(values: &[String], deck: &Deck, (keep, start): (usize, u64)) -> Vec<String> {
    (start..start + keep as u64)
        .map(|slot| {
            let v = deck.category_at(slot);
            values.get(v).cloned().unwrap_or_default()
        })
        .collect()
}

/// The elements of a listed column under `distinct="true"`.
pub(super) struct Chosen {
    pub values: Arc<Vec<String>>,
    pub weights: Arc<[u64]>,
    pub spec: repeat::Spec,
    pub deal: Box<dyn Lengths>,
    pub key: Draws,
    pub rows: RowsOf,
}

impl Chosen {
    fn at(&self, position: usize) -> EngineResult<Vec<String>> {
        let keep = self.deal.keep_at(position as u64);
        let row = self.rows.at(position);
        let (seed, id) = (&self.key.seed, &self.key.id);
        chosen(&self.values, &self.weights, &self.spec, keep, seed, id, row)
    }
}

/// The elements of a row under `distinct="true"`, for every engine.
///
/// `distinct` leaves the deck behind: a row that must not repeat itself has to CHOOSE from the pool,
/// and a choice cannot be read off a dealt slot. One uniform per pick off the row's own `#dist`
/// stream, budgeted at the maximum length, so the row still resolves alone. The pick weighs by the
/// deck's own integers.
pub(super) fn chosen(
    values: &[String],
    weights: &[u64],
    spec: &repeat::Spec,
    keep: usize,
    seed: &str,
    stream_id: &str,
    row: usize,
) -> EngineResult<Vec<String>> {
    let weights: Vec<f64> = weights.iter().map(|&w| w as f64).collect();
    let budget = spec.max.max(0) as usize;
    let draws = seekable::uniforms(seed, &format!("{stream_id}#dist"), row as i32, budget);
    let mut draws = draws.into_iter();
    let next = || draws.next().unwrap_or(1.0);
    repeat::draw_distinct(values, &weights, keep, next, "the value list")
}

/// The rows of the run behind the positions of a build; `None` when they are the same number.
pub(super) struct RowsOf(pub Option<Vec<usize>>);

impl RowsOf {
    pub fn of(beside: Neighbours<'_>) -> Self {
        Self((!beside.rows.is_empty()).then(|| beside.rows.to_vec()))
    }

    fn at(&self, position: usize) -> usize {
        match &self.0 {
            Some(rows) => rows.get(position).copied().unwrap_or(position),
            None => position,
        }
    }
}

/// A repeating column of DRAWN values.
///
/// Element k of a row comes off the row's own `#e{k}` stream, so the row still resolves alone —
/// which is also what lets a worker render a range of rows without seeing the rest. A cell that is
/// drawn again keeps what its elements were dealt ([`Stream::held`]).
pub(super) struct Drawn<'a, 'e> {
    /// The generator of one element.
    single: Gen,
    groups: Option<LengthGroups>,
    walks: Option<RefCell<ElementWalks>>,
    held: Option<Held>,
    deal: Box<dyn Lengths>,
    rows: RowsOf,
    key: Draws,
    env: &'a Env<'e>,
    siblings: &'a dyn Siblings,
    /// May an element be drawn again?
    distinct: bool,
}

impl<'a, 'e> Drawn<'a, 'e> {
    #[allow(clippy::too_many_arguments)]
    pub fn of(
        single: Gen,
        spec: &repeat::Spec,
        deal: Box<dyn Lengths>,
        held: Option<Held>,
        rows: RowsOf,
        key: Draws,
        env: &'a Env<'e>,
        siblings: &'a dyn Siblings,
    ) -> EngineResult<Self> {
        let regex_max_length = env.config.regex_max_length;
        Ok(Self {
            groups: LengthGroups::of(&single, &key.seed, &key.id)?,
            walks: ElementWalks::of(&single, regex_max_length, &key.seed, &key.id)?
                .map(RefCell::new),
            distinct: spec.distinct,
            single,
            held,
            deal,
            rows,
            key,
            env,
            siblings,
        })
    }

    fn at(&self, position: usize) -> EngineResult<RawList<'_>> {
        let (keep, start) = match &self.groups {
            Some(_) => self.deal.at(position as u64),
            None => (self.deal.keep_at(position as u64), 0),
        };
        let row = self.rows.at(position);
        let mut raws = Vec::with_capacity(keep);
        // The way each element went along the branches it was dealt: asked for once an element, in the
        // order of the file, and kept by whatever is drawn in its place.
        let mut walked = Vec::with_capacity(keep);
        for k in 0..keep {
            let (raw, way) = self.element(row, start, k, "", None)?;
            raws.push(raw);
            walked.push(way);
        }
        Ok(RawList {
            raws,
            again: self.distinct.then(|| {
                let again = move |k: usize, suffix: &str| {
                    let way = walked[k].as_ref();
                    self.element(row, start, k, suffix, way).map(|made| made.0)
                };
                Box::new(again) as _
            }),
        })
    }

    fn element(
        &self,
        row: usize,
        start: u64,
        k: usize,
        suffix: &str,
        way: Option<&Walked>,
    ) -> EngineResult<(String, Option<Walked>)> {
        let Draws { seed, id } = &self.key;
        let stream_id = format!("{id}#e{k}{suffix}");
        let mut prng = seekable::generator(seed, &stream_id, row as i32);
        let held = self.held.as_ref().and_then(|held| held.element(k));
        let kept = match held {
            Some(HeldElement::Pattern(walked)) => Some(walked),
            _ => way,
        };
        if let Some(walked) = kept {
            return Ok((walked.again(&mut prng), None));
        }
        if let Some(walks) = &self.walks {
            let walked = walks.borrow_mut().first(&mut prng);
            return Ok((walked.text.clone(), Some(walked)));
        }
        // One element of ONE row, told which row and which element stream it is, as the streaming
        // engine's one-row build is: a pack body seeds itself from them, and a distribution reads its
        // parameter off the row.
        let gen = match (held, &self.groups) {
            (Some(HeldElement::Number(number)), _) => number,
            (None, Some(groups)) => groups.at(start + k as u64),
            _ => &self.single,
        };
        let mut one = Stream::for_row(seed, &stream_id, row);
        if let Some(HeldElement::Body(place)) = held {
            one.held = Some(Held::of_elements(Rc::new([HeldElement::Body(
                place.clone(),
            )])));
        }
        let scope = Neighbours {
            rows: &[row],
            siblings: self.siblings,
        };
        let (scope, one) = (Some(scope), Some(&one));
        let done = memory::generate_in_column(gen, 1, &mut prng, self.env, None, scope, one)?;
        Ok((done.into_iter().next().unwrap_or_default(), None))
    }
}

/// The deck of a listed column over its slots.
pub(super) fn values_deck(weights: &Arc<[u64]>, key: &Draws) -> EngineResult<Deck> {
    deck::deck_with(weights, deck::permute_key(&key.seed, &key.id))
}
