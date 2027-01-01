//! A cell of several parts, drawn again without moving a share.
//!
//! A `<case>` may put a list beside a number: `a7`. When a `<distinct>` or a `<uniq>` finds that
//! text taken, any other number is as good, and any other word is not: the word was dealt, and so
//! were the case of a nested `<mix>`, the length of a number and the place of a counter. So the
//! loosest parts of the cell are drawn again ([`Firmness`] says how loose a part can be), and the
//! others print what they printed.
//!
//! For that a column says, row by row, what its parts were dealt: a flat list in the order the
//! config writes them, one [`DealtPart`] for each `<mix>` and each `<gen>` the row came through.
//! The streaming engines work it out when asked; the in-memory one notes it down while it builds,
//! and only for the members of a `<distinct>` or a `<uniq>` that have such a cell.
//!
//! The port of the reference's `dealt-parts.ts`.

use std::cell::RefCell;
use std::collections::HashMap;

use super::distinct_shares::{firmness_of_gen, pick_deck_of_gen};
use super::held_elements::{deals_to, Dealt};
use super::memory::Env;
use super::switch_branches::{bodies, Branches};
use super::EngineResult;
use crate::model::{Case, CasePart, Gen, Mix, SequenceSpec, Source, Switch};
use crate::sequence::bound_columns::reads_own_value;
use crate::sequence::cell_notes::DealtPart;
use crate::sequence::distinct_repair::{Firmness, MissingText};
use crate::sequence::list_items::sole_part;
use crate::sequence::uniq_redraw::{Kept, KeptPart};

/// One part of a cell on the way its row took through the cases.
#[derive(Clone, Debug)]
pub(super) enum CellPart<'c> {
    Text(&'c str),
    Gen {
        gen: &'c Gen,
        dealt: Dealt,
        /// What it printed.
        text: String,
        /// Is it the whole of the value?
        sole: bool,
        firmness: Firmness,
    },
}

/// The parts of one cell.
#[derive(Clone, Debug, Default)]
pub(super) struct CellParts<'c> {
    pub parts: Vec<CellPart<'c>>,
    /// The case each `<mix>` on the way dealt the row. Which one it is, is a share.
    pub cases: Vec<Option<usize>>,
}

impl CellParts<'_> {
    /// How loose the loosest generator of the cell is; `Fixed` when there is none.
    pub fn loosest(&self) -> Firmness {
        let each = self.parts.iter().map(|part| match part {
            CellPart::Text(_) => Firmness::Fixed,
            CellPart::Gen { firmness, .. } => *firmness,
        });
        each.max().unwrap_or(Firmness::Fixed)
    }

    /// What the cell keeps when its loosest parts are drawn again.
    pub fn kept(&self) -> Kept {
        let loose = self.loosest();
        let parts = self.parts.iter().map(|part| match part {
            CellPart::Text(text) => KeptPart::Text((*text).to_string()),
            CellPart::Gen { text, firmness, .. } if *firmness < loose => {
                KeptPart::Text(text.clone())
            }
            CellPart::Gen { dealt, .. } => dealt.kept(),
        });
        Kept {
            cases: self.cases.clone(),
            parts: parts.collect(),
        }
    }
}

/// Does this part of a cell stay as it was, however loose its generator is? Beside other parts, one
/// that `missing=` left blank stays blank, and one that decides by its own value whether it goes
/// missing stays what it is: no text of the whole cell would say that the share has moved.
fn stays_beside_others(gen: &Gen, text: &str) -> EngineResult<bool> {
    Ok(reads_own_value(gen.attr("missing_when")) || MissingText::of([gen])?.is(text))
}

/// Does a cell of this member have parts to tell apart?
pub(super) fn tells_parts(spec: &SequenceSpec, env: &Env) -> EngineResult<bool> {
    let bodies: Vec<&Case> = match &spec.source {
        Source::Mix(mix) => mix.cases.iter().collect(),
        Source::Switch(sw) => bodies(sw).map(|(_, body)| body).collect(),
        _ => return Ok(false),
    };
    for body in bodies {
        if body_tells_parts(body, env)? {
            return Ok(true);
        }
    }
    Ok(false)
}

fn body_tells_parts(body: &Case, env: &Env) -> EngineResult<bool> {
    let mut drawn = body
        .parts
        .iter()
        .filter(|part| !matches!(part, CasePart::Text(_)));
    match (drawn.next(), drawn.next()) {
        (None, _) => Ok(false),
        (Some(CasePart::Gen(gen)), None) => {
            Ok(pick_deck_of_gen(gen, "")?.is_some() || deals_to(gen, env)?)
        }
        _ => Ok(true),
    }
}

/// How firmly each generator of one member stands, asked once of each. The generators are known by
/// their address: the spec they stand in outlives this.
#[derive(Clone, Debug, Default)]
pub(super) struct KnownFirmness(RefCell<HashMap<usize, Firmness>>);

impl KnownFirmness {
    fn of(&self, gen: &Gen, env: &Env) -> EngineResult<Firmness> {
        let key = std::ptr::from_ref(gen) as usize;
        if let Some(known) = self.0.borrow().get(&key) {
            return Ok(*known);
        }
        let firmness = firmness_of_gen(gen, env)?;
        self.0.borrow_mut().insert(key, firmness);
        Ok(firmness)
    }
}

/// The parts of the cell a row was `dealt`; `subject` reads a column of that row.
pub(super) fn parts_of_cell<'c>(
    spec: &'c SequenceSpec,
    dealt: Vec<DealtPart>,
    subject: &dyn Fn(&str) -> String,
    known: &KnownFirmness,
    env: &Env,
) -> EngineResult<CellParts<'c>> {
    let mut walk = Walk {
        dealt: dealt.into_iter(),
        subject,
        known,
        env,
        cell: CellParts::default(),
    };
    match &spec.source {
        Source::Mix(mix) => walk.mix(mix, true)?,
        Source::Switch(sw) => walk.switch(sw, true)?,
        _ => {}
    }
    Ok(walk.cell)
}

struct Walk<'a, 'c, 'e> {
    dealt: std::vec::IntoIter<DealtPart>,
    subject: &'a dyn Fn(&str) -> String,
    known: &'a KnownFirmness,
    env: &'a Env<'e>,
    cell: CellParts<'c>,
}

impl<'c> Walk<'_, 'c, '_> {
    fn mix(&mut self, mix: &'c Mix, sole: bool) -> EngineResult<()> {
        let pick = self.dealt.next().and_then(|made| made.dealt.pick);
        self.cell.cases.push(pick);
        match pick.and_then(|case| mix.cases.get(case)) {
            Some(body) => self.body(body, sole),
            None => Ok(()),
        }
    }

    fn switch(&mut self, sw: &'c Switch, sole: bool) -> EngineResult<()> {
        let branch = usize::try_from(Branches::of(sw).at(&(self.subject)(&sw.on))).ok();
        match branch.and_then(|k| bodies(sw).nth(k)) {
            Some((_, body)) => self.body(body, sole),
            None => Ok(()),
        }
    }

    fn body(&mut self, body: &'c Case, sole: bool) -> EngineResult<()> {
        let whole = sole_part(body).filter(|_| sole);
        for (p, part) in body.parts.iter().enumerate() {
            let sole = whole == Some(p);
            match part {
                CasePart::Text(text) => self.cell.parts.push(CellPart::Text(text)),
                CasePart::Gen(gen) => {
                    let made = self.dealt.next().unwrap_or_default();
                    let firmness = match !sole && stays_beside_others(gen, &made.text)? {
                        true => Firmness::Fixed,
                        false => self.known.of(gen, self.env)?,
                    };
                    self.cell.parts.push(CellPart::Gen {
                        gen,
                        dealt: made.dealt,
                        text: made.text,
                        sole,
                        firmness,
                    });
                }
                CasePart::Mix(mix) => self.mix(mix, sole)?,
                CasePart::Switch(sw) => self.switch(sw, sole)?,
            }
        }
        Ok(())
    }
}
