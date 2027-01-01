//! What a cell was dealt before anything in it was drawn, for a cell that is drawn again.
//!
//! Beside the case or the length its row was dealt, a cell may hold a share for each value in it.
//! Three generators deal one: a weighted choice in an `advanced_regex`, `(?%{70:RU;30:US})-[0-9]`,
//! the length groups of a number in a list ([`repeat_shares`](super::repeat_shares)), and a pack
//! whose body keeps a share ([`pack_redraw`]). When a `<distinct>` or a `<uniq>` finds the text of a
//! cell taken, the digits may be drawn again and the share may not. So the build of the new cell is
//! told what each of its elements was dealt ([`Stream::held`]): the branches, the length group, or
//! the place in the body.
//!
//! `anomaly=` and `missing=` are shares as well, and deal a spike or a blank to each value of any
//! generator ([`modifiers`](super::modifiers)). The element drawn again keeps those too.
//!
//! It is worked out when a cell is drawn again and not before: most columns never need it. A length
//! group follows from the element's number alone; the branches of a pattern do not, since which rows
//! reach a choice under a repeat is decided by the rows above, and the column is walked once more.
//!
//! The port of the reference's `held-elements.ts`.

use std::cell::RefCell;
use std::convert::Infallible;
use std::rc::Rc;

use super::memory::Env;
use super::modifiers::{deals_fates, Fate, FateDecks, Modifiers};
use super::pack_redraw::{self, BodyPlace, BodyRedraw};
use super::per_row::{Draws, Stream};
use super::repeat_shares::{ElementWalks, LengthGroups};
use super::EngineResult;
use crate::generators::advanced_regex::{self, Walked};
use crate::generators::number;
use crate::generators::repeat::{self, Lengths};
use crate::model::Gen;
use crate::prng::seekable;
use crate::sequence::uniq_redraw::KeptPart;

/// What one element of a cell was dealt by a share of its generator.
#[derive(Debug)]
pub enum HeldElement {
    /// The number, held to the length group the element was dealt.
    Number(Gen),
    /// The way of a pattern along the branches the element was dealt.
    Pattern(Walked),
    /// The place of the element in a pack that keeps a share.
    Body(BodyPlace),
}

/// What the elements of one cell were dealt.
#[derive(Clone, Debug, Default)]
pub struct Held {
    /// By a share of their generator; `None` when it deals none before the element is drawn.
    pub elements: Option<Rc<[HeldElement]>>,
    /// By `anomaly=` and `missing=`; `None` without either.
    pub fates: Option<Rc<[Fate]>>,
}

impl Held {
    pub(super) fn of_elements(elements: Rc<[HeldElement]>) -> Self {
        Self {
            elements: Some(elements),
            fates: None,
        }
    }

    pub fn element(&self, k: usize) -> Option<&HeldElement> {
        self.elements.as_ref()?.get(k)
    }

    pub fn fate(&self, k: usize) -> Option<Fate> {
        self.fates.as_ref()?.get(k).copied()
    }

    /// The same for cells alike in what their elements were dealt.
    fn key(&self) -> HeldKeys {
        let keys = |of: &Rc<[HeldElement]>| of.iter().map(HeldElement::key).collect();
        HeldKeys {
            elements: self.elements.as_ref().map(keys),
            fates: self.fates.clone(),
        }
    }
}

impl HeldElement {
    /// The same for elements that were dealt the same.
    fn key(&self) -> HeldKey {
        match self {
            Self::Number(gen) => HeldKey::Length(gen.attr_or("length", "").to_string()),
            Self::Pattern(walked) => HeldKey::Branches(walked.path()),
            Self::Body(place) => HeldKey::Place(place.slot),
        }
    }
}

/// What an element was dealt, to be compared with that of another cell of the column.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub enum HeldKey {
    Length(String),
    Branches(Vec<(usize, usize)>),
    Place(usize),
}

/// What the elements of a cell were dealt, to be compared with those of another.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct HeldKeys {
    elements: Option<Vec<HeldKey>>,
    fates: Option<Rc<[Fate]>>,
}

/// What a row's cell, or one part of it, was dealt.
#[derive(Clone, Debug, Default)]
pub struct Dealt {
    /// The case of a mix, the length group of a number or the length of a list; `None` when none
    /// was dealt.
    pub pick: Option<usize>,
    /// What each element was dealt; `None` when none was dealt anything.
    pub held: Option<HeldAt>,
}

/// The elements of one cell: known, or found at a place of a column that is walked when asked.
#[derive(Clone, Debug)]
pub enum HeldAt {
    Known(Held),
    /// The last says whether `missing_when=` picked the value of the cell, where the condition asks
    /// about the value: see [`Fate::eligible`]; `None` anywhere else.
    Place(Rc<HeldColumn>, usize, Option<bool>),
}

impl Dealt {
    /// Is there anything to keep?
    pub fn any(&self) -> bool {
        self.pick.is_some() || self.held.is_some()
    }

    pub fn held(&self) -> Option<Held> {
        self.held.as_ref().map(|at| match at {
            HeldAt::Known(held) => held.clone(),
            HeldAt::Place(column, place, eligible) => column.at(*place, *eligible),
        })
    }

    /// The same for cells alike in what they keep.
    pub fn kept(&self) -> KeptPart {
        KeptPart::Dealt(self.pick, self.held().map(|held| held.key()))
    }
}

/// Does this generator deal a share to its elements?
pub(super) fn deals_to(gen: &Gen, env: &Env) -> EngineResult<bool> {
    Ok(deals_fates(gen)? || deals_to_draws(gen, env)?)
}

/// Is a share of it decided before the element is drawn?
fn deals_to_draws(gen: &Gen, env: &Env) -> EngineResult<bool> {
    if gen.gen_type == "template" {
        return pack_redraw::lays_out_body(gen, env);
    }
    if gen.gen_type == "advanced_regex" {
        return Ok(advanced_regex::has_weighted_choice(
            gen.attr_or("value", ""),
        ));
    }
    let shares = number::weighted_length_choices(&gen.attrs).is_some_and(|of| of.len() > 1);
    Ok(gen.gen_type == "number" && shares && repeat::parse(&gen.attrs)?.is_some())
}

/// What the elements of a column built in memory were dealt, by place.
#[derive(Debug)]
pub struct HeldColumn {
    /// Its places are numbered as its decks number them.
    stream: Stream,
    /// How many elements each place keeps; `None` when it is not a list.
    lengths: Option<Box<dyn Lengths>>,
    /// What says how an element is drawn.
    shares: Option<Shares>,
    /// What `anomaly=` and `missing=` deal the elements.
    fates: Option<FateDecks>,
}

#[derive(Debug)]
enum Shares {
    Lengths(LengthGroups),
    Branches(RefCell<Branches>),
    Body(Rc<BodyRedraw>),
}

/// A pattern, walked down the column as far as anyone has asked.
#[derive(Debug)]
struct Branches {
    walks: ElementWalks,
    known: Vec<Rc<[HeldElement]>>,
}

impl Shares {
    /// `None` when there is nothing for a redraw to keep, or nothing for it to draw.
    fn of(gen: &Gen, seed: &str, id: &str, env: &Env) -> EngineResult<Option<Self>> {
        let single = Gen::new(gen.gen_type.clone(), repeat::without(&gen.attrs));
        if gen.gen_type == "template" {
            return Ok(BodyRedraw::of(&single, seed, id, env)?.map(Self::Body));
        }
        if let Some(groups) = LengthGroups::of(&single, seed, id)? {
            return Ok(Some(Self::Lengths(groups)));
        }
        let walks = ElementWalks::of(&single, env.config.regex_max_length, seed, id)?;
        Ok(walks.map(|walks| {
            let known = Vec::new();
            Self::Branches(RefCell::new(Branches { walks, known }))
        }))
    }
}

impl HeldColumn {
    /// `stream` is the column's own, over `count` places. `None` when it deals its elements nothing.
    pub fn of(
        gen: &Gen,
        stream: Stream,
        count: usize,
        env: &Env,
    ) -> EngineResult<Option<Rc<Self>>> {
        // On one row alone the column was dealt by a draw.
        if stream.one_row && count == 1 {
            return Ok(None);
        }
        let deals = deals_fates(gen)?;
        let (seed, id) = (&stream.seed, &stream.id);
        let list = repeat::parse(&gen.attrs)?;
        let lengths: Option<Box<dyn Lengths>> = match (&list, &stream.lengths) {
            (None, _) => None,
            (Some(_), Some(wider)) => Some(Box::new(wider.clone())),
            (Some(list), None) => Some(Box::new(repeat::deal(list, seed, id)?)),
        };
        let shares = match deals_to_draws(gen, env)? {
            true => Shares::of(gen, seed, id, env)?,
            false => None,
        };
        let fates = match Modifiers::of(gen)?.filter(|_| deals) {
            Some(own) => Some(own.decks_of(|| Draws {
                seed: seed.clone(),
                id: id.clone(),
            })?),
            None => None,
        };
        if shares.is_none() && fates.is_none() {
            return Ok(None);
        }
        Ok(Some(Rc::new(Self {
            stream,
            lengths,
            shares,
            fates,
        })))
    }

    fn at(&self, place: usize, eligible: Option<bool>) -> Held {
        let row_at = |place| Ok::<_, Infallible>(self.stream.row_at(place));
        match self.in_turn(place, eligible, row_at) {
            Ok(held) => held,
            Err(never) => match never {},
        }
    }

    /// The same, where `row_at` names the row of a place, asked for one place after another.
    pub(super) fn in_turn<E>(
        &self,
        place: usize,
        eligible: Option<bool>,
        row_at: impl FnMut(usize) -> Result<usize, E>,
    ) -> Result<Held, E> {
        Ok(Held {
            elements: self.elements(place, row_at)?,
            fates: self
                .fates
                .as_ref()
                .map(|decks| self.fates_at(place, eligible, decks)),
        })
    }

    fn fates_at(&self, place: usize, eligible: Option<bool>, decks: &FateDecks) -> Rc<[Fate]> {
        let place = place as u64;
        match &self.lengths {
            None => decks.of_value(place, eligible),
            Some(lengths) => {
                let (keep, start) = lengths.at(place);
                decks.of_list(keep, start)
            }
        }
    }

    fn elements<E>(
        &self,
        place: usize,
        mut row_at: impl FnMut(usize) -> Result<usize, E>,
    ) -> Result<Option<Rc<[HeldElement]>>, E> {
        let Some(shares) = &self.shares else {
            return Ok(None);
        };
        let slots = || self.lengths.as_ref().map(|of| of.at(place as u64));
        Ok(Some(match shares {
            Shares::Lengths(groups) => {
                let (keep, start) = slots().unwrap_or((1, 0));
                groups.held(start, keep)
            }
            Shares::Body(redraw) => {
                let (keep, start) = slots().unwrap_or((1, place as u64));
                redraw.held(start, keep)
            }
            Shares::Branches(branches) => {
                let mut branches = branches.borrow_mut();
                while branches.known.len() <= place {
                    let at = branches.known.len();
                    let next = self.walked(at, row_at(at)? as i32, &mut branches.walks);
                    branches.known.push(next);
                }
                branches.known[place].clone()
            }
        }))
    }

    fn walked(&self, place: usize, row: i32, walks: &mut ElementWalks) -> Rc<[HeldElement]> {
        let (seed, id) = (&self.stream.seed, &self.stream.id);
        let mut element = |stream_id: &str| {
            HeldElement::Pattern(walks.first(&mut seekable::generator(seed, stream_id, row)))
        };
        match &self.lengths {
            None => Rc::new([element(id)]),
            Some(lengths) => (0..lengths.keep_at(place as u64))
                .map(|k| element(&format!("{id}#e{k}")))
                .collect(),
        }
    }
}
