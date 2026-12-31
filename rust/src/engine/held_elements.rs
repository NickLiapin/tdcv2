//! What a cell was dealt before anything in it was drawn, for a cell that is drawn again.
//!
//! Beside the case or the length its row was dealt, a cell may hold a share for each value in it.
//! Two generators deal one: a weighted choice in an `advanced_regex`, `(?%{70:RU;30:US})-[0-9]`,
//! and the length groups of a number in a list ([`repeat_shares`](super::repeat_shares)). When a
//! `<distinct>` or a `<uniq>` finds the text of a cell taken, the digits may be drawn again and the
//! share may not. So the build of the new cell is told what each of its elements was dealt
//! ([`Stream::held`]): the branches, or the length group.
//!
//! It is worked out when a cell is drawn again and not before: most columns never need it. A length
//! group follows from the element's number alone; the branches of a pattern do not, since which rows
//! reach a choice under a repeat is decided by the rows above, and the column is walked once more.
//!
//! The port of the reference's `held-elements.ts`.

use std::cell::RefCell;
use std::rc::Rc;

use super::per_row::Stream;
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
}

/// The elements of one cell.
pub type Held = Rc<[HeldElement]>;

impl HeldElement {
    /// The same for elements that were dealt the same.
    fn key(&self) -> HeldKey {
        match self {
            Self::Number(gen) => HeldKey::Length(gen.attr_or("length", "").to_string()),
            Self::Pattern(walked) => HeldKey::Branches(walked.path()),
        }
    }
}

/// What an element was dealt, to be compared with that of another cell of the column.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub enum HeldKey {
    Length(String),
    Branches(Vec<(usize, usize)>),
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
    Place(Rc<HeldColumn>, usize),
}

impl Dealt {
    /// Is there anything to keep?
    pub fn any(&self) -> bool {
        self.pick.is_some() || self.held.is_some()
    }

    pub fn held(&self) -> Option<Held> {
        self.held.as_ref().map(|at| match at {
            HeldAt::Known(held) => held.clone(),
            HeldAt::Place(column, place) => column.at(*place),
        })
    }

    /// The same for cells alike in what they keep.
    pub fn kept(&self) -> KeptPart {
        let keys = |held: Held| held.iter().map(HeldElement::key).collect();
        KeptPart::Dealt(self.pick, self.held().map(keys))
    }
}

/// Does this generator deal a share to its elements?
pub(super) fn deals_to(gen: &Gen) -> EngineResult<bool> {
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
    shares: Shares,
}

#[derive(Debug)]
enum Shares {
    Lengths(LengthGroups),
    Branches(RefCell<Branches>),
}

/// A pattern, walked down the column as far as anyone has asked.
#[derive(Debug)]
struct Branches {
    walks: ElementWalks,
    known: Vec<Held>,
}

impl HeldColumn {
    /// `stream` is the column's own, over `count` places. `None` when it deals its elements nothing.
    pub fn of(
        gen: &Gen,
        stream: Stream,
        count: usize,
        regex_max_length: i32,
    ) -> EngineResult<Option<Rc<Self>>> {
        // On one row alone the column was dealt by a draw.
        if (stream.one_row && count == 1) || !deals_to(gen)? {
            return Ok(None);
        }
        let (seed, id) = (&stream.seed, &stream.id);
        let list = repeat::parse(&gen.attrs)?;
        let lengths: Option<Box<dyn Lengths>> = match (&list, &stream.lengths) {
            (None, _) => None,
            (Some(_), Some(wider)) => Some(Box::new(wider.clone())),
            (Some(list), None) => Some(Box::new(repeat::deal(list, seed, id)?)),
        };
        let single = Gen::new(gen.gen_type.clone(), repeat::without(&gen.attrs));
        let shares = if let Some(groups) = LengthGroups::of(&single, seed, id)? {
            Shares::Lengths(groups)
        } else if let Some(walks) = ElementWalks::of(&single, regex_max_length, seed, id)? {
            let known = Vec::new();
            Shares::Branches(RefCell::new(Branches { walks, known }))
        } else {
            return Ok(None);
        };
        Ok(Some(Rc::new(Self {
            stream,
            lengths,
            shares,
        })))
    }

    fn at(&self, place: usize) -> Held {
        match &self.shares {
            Shares::Lengths(groups) => {
                let slots = self.lengths.as_ref().map(|of| of.at(place as u64));
                let (keep, start) = slots.unwrap_or((1, 0));
                groups.held(start, keep)
            }
            Shares::Branches(branches) => {
                let mut branches = branches.borrow_mut();
                while branches.known.len() <= place {
                    let next = self.walked(branches.known.len(), &mut branches.walks);
                    branches.known.push(next);
                }
                branches.known[place].clone()
            }
        }
    }

    fn walked(&self, place: usize, walks: &mut ElementWalks) -> Held {
        let (seed, id) = (&self.stream.seed, &self.stream.id);
        let row = self.stream.row_at(place) as i32;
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
