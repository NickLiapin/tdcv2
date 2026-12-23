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
const FUSE: usize = 1000;

/// Redraws of any kind. Only `missing=` close to 1 comes near it: an attempt it blanked says
/// nothing about whether the source has another value, so those are not counted against the fuse.
const ATTEMPTS: usize = 100_000;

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

    fn is(&self, text: &str) -> bool {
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

/// The cell as its row keeps it: `value`, or the first redraw nothing in `seen` holds.
///
/// `redraw` is told the attempt, 1 and up, which names the stream it draws on. `seen` takes what
/// was settled.
pub fn settle(
    seen: &mut Vec<String>,
    value: String,
    missed: &MissingText,
    redraw: impl FnMut(usize) -> EngineResult<String>,
    refuse: impl Fn(usize) -> EngineError,
) -> EngineResult<String> {
    if value.is_empty() || missed.is(&value) {
        return Ok(value);
    }
    let settled = if seen.contains(&value) {
        redraw_fresh(seen, missed, FUSE, redraw, refuse)?.0
    } else {
        value
    };
    if !settled.is_empty() {
        seen.push(settled.clone());
    }
    Ok(settled)
}

/// The first redraw that `missing=` left alone and `taken` does not hold, with its attempt.
fn redraw_fresh(
    taken: &[String],
    missed: &MissingText,
    fuse: usize,
    mut redraw: impl FnMut(usize) -> EngineResult<String>,
    refuse: impl Fn(usize) -> EngineError,
) -> EngineResult<(String, usize)> {
    let mut tried = 0;
    for attempt in 1..=ATTEMPTS {
        let value = redraw(attempt)?;
        if missed.is(&value) {
            continue;
        }
        if !taken.contains(&value) {
            return Ok((value, attempt));
        }
        tried += 1;
        if tried == fuse {
            return Err(refuse(fuse));
        }
    }
    Err(refuse(ATTEMPTS))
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
    let refuse = |attempts: usize| {
        let held = seen.iter().filter(|text| !missed.is(text)).count();
        EngineError::Invalid(format!(
            "repeat with distinct=\"true\" could not find {} different values for <gen \
             type=\"{gen_type}\"> after {attempts} tries — the generator does not produce that many",
            held + 1
        ))
    };
    let (value, attempt) = redraw_fresh(
        seen,
        missed,
        DISTINCT_MAX_TRIES,
        |n| draw(&format!("r{n}")),
        refuse,
    )?;
    Ok((value, format!("r{attempt}")))
}
