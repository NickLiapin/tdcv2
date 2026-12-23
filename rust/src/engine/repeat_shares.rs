//! The shares a repeating column deals over its ELEMENTS.
//!
//! A declared share is exact on every hundred of whatever is numbered. Without `repeat=` that is the
//! rows of the column; with it, the elements, counted down the file: a row's first element stands
//! at the number of elements the rows above it keep (see [`Deal`](crate::generators::repeat::Deal)).
//! A `text` list and a weighted pack have always been dealt so. Three shares are not lists and used
//! to be decided for one element at a time, off the element's own draws, so 70/30 over 2,000
//! elements came out 1429/571:
//!
//! * the length groups of a number, `length="2,3" percent="70,30"`;
//! * a weighted choice in an advanced_regex, `(?%{70:RU;30:US})`;
//! * a share kept inside a pack's own body (`repeat_keyed::build_body`).
//!
//! What an element DRAWS — the digits, the characters of a class — still comes off its own `#e{k}`
//! stream; only the share moves to the slot. Under `distinct="true"` a pack's body stays with the
//! element: a cell that may not repeat a value has to choose, as it does over a list.

use std::rc::Rc;

use super::EngineResult;
use crate::distribution::deck::{self, Deck};
use crate::generators::advanced_regex::{self, ChoiceDecks, Node, Walked};
use crate::generators::number;
use crate::model::Gen;
use crate::prng::Sfc32;

/// The number that draws the element at a slot, held to the length group the slot was dealt.
///
/// The deck is the one a column without `repeat=` reads at its rows.
#[derive(Clone, Debug)]
pub struct LengthGroups {
    held: Vec<Gen>,
    dealt: Deck,
}

impl LengthGroups {
    /// `None` when the lengths are no share.
    pub fn of(gen: &Gen, seed: &str, stream_id: &str) -> EngineResult<Option<Self>> {
        let Some(lengths) =
            number::weighted_length_choices(&gen.attrs).filter(|_| gen.gen_type == "number")
        else {
            return Ok(None);
        };
        let weights = deck::percent_weights(gen.attr("percent"), lengths.len())?;
        let key = deck::permute_key(seed, &format!("{stream_id}#lenpct"));
        let hold = |group| Gen::new(gen.gen_type.clone(), number::with_length(&gen.attrs, group));
        Ok(Some(Self {
            held: lengths.into_iter().map(hold).collect(),
            dealt: deck::deck_with(&weights, key)?,
        }))
    }

    pub fn at(&self, slot: u64) -> &Gen {
        &self.held[self.dealt.category_at(slot)]
    }
}

/// The elements of a repeating pattern that holds a weighted choice, written in the order of the
/// file so that the decks deal in it.
pub struct ElementWalks {
    root: Rc<Node>,
    decks: ChoiceDecks,
}

impl ElementWalks {
    /// `None` for any other generator.
    pub fn of(
        gen: &Gen,
        regex_max_length: i32,
        seed: &str,
        stream_id: &str,
    ) -> EngineResult<Option<Self>> {
        if gen.gen_type != "advanced_regex"
            || !advanced_regex::has_weighted_choice(gen.attr_or("value", ""))
        {
            return Ok(None);
        }
        let root = advanced_regex::compiled_of(&gen.attrs, regex_max_length)?;
        let decks = ChoiceDecks::of(&root, seed, stream_id)?;
        Ok(Some(Self { root, decks }))
    }

    /// One element from the draws of `prng`. `first` holds what the element wrote the first time,
    /// empty before that.
    ///
    /// Asked a second time — `distinct="true"` turned the value down — the element keeps the
    /// branches it was dealt and draws the rest afresh, as a `uniq="true"` column does, so no share
    /// moves. A draw that leads past another choice than the element met is thrown away; when none
    /// stays on the branches, the first value comes back and is turned down again.
    pub fn write(&mut self, first: &mut Option<Walked>, prng: &mut Sfc32) -> String {
        match first {
            None => {
                let walked = advanced_regex::walk(&self.root, &mut self.decks, prng);
                first.insert(walked).text.clone()
            }
            Some(first) => (0..WALKS_PER_REDRAW)
                .find_map(|_| advanced_regex::walk_again(&self.root, first, prng))
                .unwrap_or_else(|| first.text.clone()),
        }
    }
}

/// Walks tried for one redraw before it answers with the value it was asked to replace.
const WALKS_PER_REDRAW: usize = 64;
