//! The one loop behind every `<distinct>`: settle a cell against what its row already holds.
//!
//! Four places repair a row — the fields of a compound and the members of an env-level group, each
//! on the in-memory and on the streaming engines — and a list under `distinct="true"` repairs its
//! elements the same way. They read different streams and refuse in different words; the rule is
//! here, once.
//!
//! The rule about blanks is the part worth stating. **A blank is not a value**, so two of them on a
//! row do not collide, wherever they came from: `parent=`, a `<switch>` with no match, `missing=`.
//! And `missing=` keeps its share only if a redraw cannot move it: the cell that collided held a
//! value, so a redraw that `missing=` blanked is no answer and the next attempt is asked. Counted as
//! a collision instead, two members blank on 60% of rows came out blank on 60% and 28%, and a pair
//! blank on the same condition stopped the run.

use std::collections::BTreeSet;

use super::list_items::{sole_item, sole_part};
use super::settled_cells::Drawn;
use crate::engine::{EngineError, EngineResult};
use crate::format::transforms;
use crate::generators::imperfections;
use crate::generators::repeat::DISTINCT_MAX_TRIES;
use crate::model::{Case, CasePart, Gen, Mix, SequenceSpec, Source, Switch};

/// Redraws that gave a value, all of them taken, before a `<distinct>` cell is given up.
///
/// A fuse, not a tuning knob. Without one, three fields over a pool of two values would loop for as
/// long as the run lasts and look like a hang rather than the impossible request it is. One number
/// for every engine: a config one of them can finish is never refused by another.
pub(super) const FUSE: usize = 1000;

/// Redraws a drawn cell is given before the others are asked to make room for it.
const FIRST_TRIES: usize = 100;

/// Redraws for each text seen that bring no other one, before a cell that can keep less gives up.
/// Two words and no third are plain after a hundred; a thousand on every such row would take
/// minutes.
const PATIENCE: usize = 50;

/// How firmly a cell stands on its row when another member holds its text: the last kind is drawn
/// again first.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub enum Firmness {
    /// It answers to its row, a fellow member answers to it, or there is nothing in it to draw
    /// again.
    Fixed,
    /// It was dealt, and a redraw would move a share.
    Dealt,
    /// It is one of many plain values, each as frequent as the next, and a redraw moves two counts
    /// by one.
    Even,
    /// It holds no share, and any other draw is as good: the one kind of cell a `<uniq>` draws
    /// again.
    Drawn,
}

/// What a cell drawn again keeps of what its row was dealt.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub enum Keep {
    Nothing,
    /// The case its mix dealt the row, or the length, of a number or of a list.
    Pick,
    /// Every part of it but the loosest ([`dealt_parts`](crate::engine::dealt_parts)).
    Dealt,
}

impl Keep {
    /// One step less; `None` when there is nothing left to give up.
    fn less(self) -> Option<Self> {
        match self {
            Self::Nothing => None,
            Self::Pick => Some(Self::Nothing),
            Self::Dealt => Some(Self::Pick),
        }
    }
}

/// Redraws of any kind. Only `missing=` close to 1 comes near it: an attempt it blanked says
/// nothing about whether the source has another value, so those are not counted against the fuse.
pub(super) const ATTEMPTS: usize = 100_000;

/// What `missing=` leaves in a cell that some generators fill on their own.
#[derive(Clone, Debug, Default)]
pub struct MissingText(BTreeSet<String>);

impl MissingText {
    /// Their tokens, after `mask=` and `case=` had their turn at them.
    pub fn of<'g>(gens: impl IntoIterator<Item = &'g Gen>) -> EngineResult<Self> {
        let mut texts = BTreeSet::new();
        for gen in gens {
            if let Some(missing) = imperfections::parse_missing(&gen.attrs)? {
                if missing.probability > 0.0 {
                    let (mask, case) = (gen.attr("mask"), gen.attr("case"));
                    texts.insert(transforms::format_cell(mask, case, missing.token)?);
                }
            }
        }
        Ok(Self(texts))
    }

    /// Is this text what `missing=` leaves in the cell?
    pub fn is(&self, text: &str) -> bool {
        self.0.contains(text)
    }
}

/// The generators that can fill a whole cell of this member of a group, whatever its shape.
pub fn cell_gens(spec: &SequenceSpec) -> Vec<&Gen> {
    match &spec.source {
        Source::Gen(gen) => vec![gen],
        Source::Items(items) => sole_item(items).into_iter().collect(),
        Source::Branches(branches, _) => branches.iter().map(|branch| &branch.gen).collect(),
        Source::Mix(mix) => of_mix(mix),
        Source::Switch(sw) => of_switch(sw),
        Source::Fields(_) | Source::Compute(_) | Source::RowPool(_) => Vec::new(),
    }
}

fn of_mix(mix: &Mix) -> Vec<&Gen> {
    mix.cases.iter().flat_map(of_case).collect()
}

fn of_switch(sw: &Switch) -> Vec<&Gen> {
    let bodies = sw.entries.iter().map(|entry| &entry.value);
    bodies.chain(&sw.fallback).flat_map(of_case).collect()
}

fn of_case(case: &Case) -> Vec<&Gen> {
    match sole_part(case).map(|at| &case.parts[at]) {
        Some(CasePart::Gen(gen)) => vec![gen],
        Some(CasePart::Mix(mix)) => of_mix(mix),
        Some(CasePart::Switch(sw)) => of_switch(sw),
        Some(CasePart::Text(_)) | None => Vec::new(),
    }
}

/// One member's cell on one row of a `<distinct>`.
pub struct RowCell<'a> {
    pub value: &'a str,
    pub firmness: Firmness,
    pub missed: &'a MissingText,
    /// The most a redraw of it can keep and still print another text.
    pub keeps: Keep,
}

/// Do two of these texts repeat? A blank repeats nothing.
pub fn repeats_on_row(values: &[Option<&str>]) -> bool {
    values
        .iter()
        .enumerate()
        .any(|(m, value)| value.is_some_and(|text| !text.is_empty()) && values[..m].contains(value))
}

/// Settle a row: what each cell was drawn as again, `None` for one that keeps its value.
///
/// The firmest cell is settled first and the others make way, in the order they are declared. A
/// cell that finds nothing else to be — one value in its source, a case of plain text — is then
/// settled before all the others that can move, and they make way for it. Only when that has been
/// tried too may a redraw keep less of what the row was dealt, a step at a time, and only when it
/// keeps nothing is the row refused.
///
/// `redraw` draws a cell again, on the stream the attempt names, and keeps as much as it is told.
pub fn settle_row(
    cells: &[RowCell],
    mut redraw: impl FnMut(usize, usize, Keep) -> EngineResult<Drawn>,
    refuse: impl Fn(usize, usize) -> EngineError,
) -> EngineResult<Vec<Option<Drawn>>> {
    let mut order: Vec<usize> = (0..cells.len()).collect();
    order.sort_by_key(|&m| cells[m].firmness);
    let fixed: Vec<usize> = order
        .iter()
        .copied()
        .filter(|&m| cells[m].firmness == Firmness::Fixed)
        .collect();
    let stand = |cell: &RowCell| Stand {
        first: false,
        keeps: cell.keeps,
    };
    let mut stands: Vec<Stand> = cells.iter().map(stand).collect();
    loop {
        let (m, tries) = match settle_in_order(cells, &order, &stands, &mut redraw)? {
            Pass::Settled(drawn) => return Ok(drawn),
            Pass::Stuck(m, tries) => (m, tries),
        };
        if !stands[m].first {
            stands[m].first = true;
            let mut next = match cells[m].firmness {
                Firmness::Fixed => Vec::new(),
                _ => fixed.clone(),
            };
            next.push(m);
            order.retain(|other| !next.contains(other));
            next.append(&mut order);
            order = next;
        } else if let Some(less) = stands[m].keeps.less() {
            stands[m].keeps = less;
        } else {
            return Err(refuse(m, tries));
        }
    }
}

/// What a cell that got stuck was granted.
#[derive(Clone, Copy, Debug)]
struct Stand {
    /// It is settled before the others that can move.
    first: bool,
    /// What its redraw still keeps.
    keeps: Keep,
}

/// How one pass over a row ended.
enum Pass {
    Settled(Vec<Option<Drawn>>),
    /// The cell that found nothing, in so many redraws.
    Stuck(usize, usize),
}

fn settle_in_order(
    cells: &[RowCell],
    order: &[usize],
    stands: &[Stand],
    redraw: &mut impl FnMut(usize, usize, Keep) -> EngineResult<Drawn>,
) -> EngineResult<Pass> {
    let mut drawn: Vec<Option<Drawn>> = vec![None; cells.len()];
    let mut seen: Vec<String> = Vec::new();
    for &m in order {
        let cell = &cells[m];
        if cell.value.is_empty() || cell.missed.is(cell.value) {
            continue;
        }
        let mut value = cell.value.to_string();
        if seen.contains(&value) {
            let keep = stands[m].keeps;
            // A share can sit on a value one draw in a hundred gives, and a drawn cell has no such.
            let fuse = if cell.firmness == Firmness::Dealt || stands[m].first {
                FUSE
            } else {
                FIRST_TRIES
            };
            let again = |attempt: usize| redraw(m, attempt, keep);
            let patience = (keep > Keep::Nothing).then_some(PATIENCE);
            match redraw_fresh(&seen, cell.missed, fuse, patience, again)? {
                (Some(again), _) => {
                    value.clone_from(&again.value);
                    drawn[m] = Some(again);
                }
                (None, tries) => return Ok(Pass::Stuck(m, tries)),
            }
        }
        if !value.is_empty() {
            seen.push(value);
        }
    }
    Ok(Pass::Settled(drawn))
}

/// The first redraw that `missing=` left alone and `taken` does not hold, with its attempt; none,
/// and how many were tried, when `fuse` redraws that gave a value were all taken — or fewer, when
/// `patience` of them for each text they gave brought no other.
fn redraw_fresh(
    taken: &[String],
    missed: &MissingText,
    fuse: usize,
    patience: Option<usize>,
    mut redraw: impl FnMut(usize) -> EngineResult<Drawn>,
) -> EngineResult<(Option<Drawn>, usize)> {
    let mut tried = 0;
    let mut since = 0;
    let mut seen: BTreeSet<String> = BTreeSet::new();
    for attempt in 1..=ATTEMPTS {
        let drawn = redraw(attempt)?;
        if missed.is(&drawn.value) {
            continue;
        }
        if !taken.contains(&drawn.value) {
            return Ok((Some(drawn), attempt));
        }
        tried += 1;
        if tried == fuse {
            return Ok((None, fuse));
        }
        let Some(patience) = patience else {
            continue;
        };
        since = match seen.insert(drawn.value) {
            true => 0,
            false => since + 1,
        };
        if since == patience * seen.len() {
            return Ok((None, attempt));
        }
    }
    Ok((None, ATTEMPTS))
}

/// Ask `draw` for an element that is not already in `seen`, and say WHICH sub-stream won.
///
/// A drawn generator has no pool to draw down, so `distinct` is rejection sampling. `draw` receives
/// the sub-stream suffix: empty for the first attempt (so a config WITHOUT `distinct` reads the
/// very same stream), then `r1`, `r2` and so on. An element `missing=` blanked is not a value: it
/// repeats freely, and is no answer to a collision.
///
/// Exhausting the tries is an error rather than a duplicate or a short list. `regex="[01]"` under
/// `repeat="5"` cannot be satisfied by anything, and saying so is the entire point of the attribute.
///
/// The anomaly flag needs the sub-stream. A flag is resolved by re-running the element's draw and
/// asking whether it spiked — and under `distinct` the value that survived may have come from `r3`
/// rather than the first attempt. Resolving the flag on the first attempt would describe a value
/// that was thrown away: the list would say `false` beside a number that plainly spiked, which is
/// worse than no flag at all.
pub fn redraw_until_fresh_at(
    seen: &[String],
    gen_type: &str,
    missed: &MissingText,
    mut draw: impl FnMut(&str) -> EngineResult<String>,
) -> EngineResult<(String, String)> {
    let first = draw("")?;
    if missed.is(&first) || !seen.contains(&first) {
        return Ok((first, String::new()));
    }
    let again = |n: usize| -> EngineResult<Drawn> {
        Ok(Drawn {
            value: draw(&format!("r{n}"))?,
            ..Drawn::default()
        })
    };
    let (drawn, attempt) = redraw_fresh(seen, missed, DISTINCT_MAX_TRIES, None, again)?;
    let Some(drawn) = drawn else {
        let held = seen.iter().filter(|text| !missed.is(text)).count();
        return Err(EngineError::Invalid(format!(
            "repeat with distinct=\"true\" could not find {} different values for <gen \
             type=\"{gen_type}\"> after {attempt} tries — the generator does not produce that many",
            held + 1
        )));
    };
    Ok((drawn.value, format!("r{attempt}")))
}
