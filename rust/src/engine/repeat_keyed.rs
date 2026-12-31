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

use std::sync::Arc;

use super::held_elements::HeldElement;
use super::pack_redraw::BodyPlace;
use super::per_row::{Draws, Stream};
use super::repeat_shares::{ElementWalks, LengthGroups};
use super::EngineResult;
use crate::distribution::deck;
use crate::generators::repeat::{self, Lengths};
use crate::model::Gen;
use crate::prng::{seekable, Sfc32};
use crate::sequence::distinct_repair::{redraw_until_fresh_at, MissingText};

/// One element of one row, about to be built.
pub struct Element<'a> {
    pub row: usize,
    /// The stream it draws from, which whatever it is built from can key off, the way the streaming
    /// engine's one-row build does.
    pub stream_id: &'a str,
    pub gen: &'a Gen,
    /// The element already written from the same draws: a pattern whose branches are dealt over the
    /// elements.
    pub written: Option<String>,
    /// Where the element stands in a pack that keeps a share, when its cell is drawn again.
    pub place: Option<&'a BodyPlace>,
}

/// A repeating column of DRAWN values.
///
/// Element k of a row comes off the row's own `#e{k}` stream, so the row still resolves alone —
/// which is also what lets a worker render a range of rows without seeing the rest. `one_element`
/// builds and finishes one value. A cell that is drawn again keeps what its elements were dealt
/// ([`Stream::held`]).
#[allow(clippy::too_many_arguments)]
pub fn build_draws(
    spec: &repeat::Spec,
    deal: &dyn Lengths,
    count: usize,
    stream: Option<&Stream>,
    draws: &Draws,
    gen: &Gen,
    regex_max_length: i32,
    mut one_element: impl FnMut(Element, &mut Sfc32, &mut [bool]) -> EngineResult<String>,
    mut flag_text_out: Option<&mut Vec<String>>,
) -> EngineResult<Vec<String>> {
    let single = Gen::new(gen.gen_type.clone(), repeat::without(&gen.attrs));
    let held = stream.and_then(|s| s.held.as_deref());
    let groups = LengthGroups::of(&single, &draws.seed, &draws.id)?;
    let mut walks = ElementWalks::of(&single, regex_max_length, &draws.seed, &draws.id)?;
    let missed = MissingText::of([gen])?;
    let mut out = Vec::with_capacity(count);
    for i in 0..count {
        let row = stream.map_or(i, |s| s.row_at(i));
        let (keep, start) = match &groups {
            Some(_) => deal.at(i as u64),
            None => (deal.keep_at(i as u64), 0),
        };
        let mut parts = Vec::with_capacity(keep);
        let mut marks = Vec::with_capacity(keep);
        for k in 0..keep {
            let mut flag = [false];
            let dealt = held.map(|elements| &elements[k]);
            let drawn = match (dealt, &groups) {
                (Some(HeldElement::Number(number)), _) => number,
                (None, Some(groups)) => groups.at(start + k as u64),
                _ => &single,
            };
            let mut first = None;
            let mut draw_at = |suffix: &str| -> EngineResult<String> {
                let stream_id = format!("{}#e{k}{suffix}", draws.id);
                let mut prng = seekable::generator(&draws.seed, &stream_id, row as i32);
                let written = match dealt {
                    Some(HeldElement::Pattern(walked)) => Some(walked.again(&mut prng)),
                    Some(HeldElement::Number(_) | HeldElement::Body(_)) => None,
                    None => walks.as_mut().map(|w| w.write(&mut first, &mut prng)),
                };
                let element = Element {
                    row,
                    stream_id: &stream_id,
                    gen: drawn,
                    written,
                    place: match dealt {
                        Some(HeldElement::Body(place)) => Some(place),
                        _ => None,
                    },
                };
                flag = [false];
                one_element(element, &mut prng, &mut flag)
            };
            // A drawn generator has no pool to draw down, so `distinct` is rejection
            // sampling on fresh sub-streams — the same ids the reference uses, so the two
            // agree value for value.
            let value = if spec.distinct {
                redraw_until_fresh_at(&parts, &gen.gen_type, &missed, draw_at)?.0
            } else {
                draw_at("")?
            };
            parts.push(value);
            marks.push(if flag[0] { "true" } else { "false" }.to_string());
        }
        out.push(repeat::join(&parts, spec)?);
        // A parallel list of true/false, never a running total — accumulating it would mean
        // nothing — so it joins with the separator alone.
        if let Some(flags) = flag_text_out.as_deref_mut() {
            flags.push(marks.join(&spec.separator));
        }
    }
    Ok(out)
}

/// A repeating column of LISTED values.
///
/// The values deck is dealt over the slot space, and a row reads the slots its length deal gave
/// it.
#[allow(clippy::too_many_arguments)]
pub fn build_layout(
    spec: &repeat::Spec,
    deal: &dyn Lengths,
    values: &[String],
    weights: &Arc<[u64]>,
    count: usize,
    stream: Option<&Stream>,
    draws: &Draws,
    modify: impl FnMut(usize, String, usize) -> String,
    flag: Option<(impl FnMut(usize, &str, usize) -> bool, &mut Vec<String>)>,
) -> EngineResult<Vec<String>> {
    let values_deck = deck::deck_with(weights, deck::permute_key(&draws.seed, &draws.id))?;
    // The pick below weighs by the deck's own integers, as the reference does.
    let pick_weights: Vec<f64> = weights.iter().map(|&w| w as f64).collect();

    let raws_at = |i: usize, row: usize| -> EngineResult<Vec<String>> {
        let (keep, start) = deal.at(i as u64);
        if !spec.distinct {
            return Ok((start..start + keep as u64)
                .map(|slot| {
                    let v = values_deck.category_at(slot);
                    values.get(v).cloned().unwrap_or_default()
                })
                .collect());
        }
        // `distinct` leaves the deck behind: a row that must not repeat itself has to CHOOSE
        // from the pool, and a choice cannot be read off a dealt slot. One uniform per pick off
        // the row's own stream, budgeted at the maximum length, so the row still resolves alone.
        let picks = seekable::uniforms(
            &draws.seed,
            &format!("{}#dist", draws.id),
            row as i32,
            spec.max as usize,
        );
        let mut at = 0usize;
        let next = || {
            let u = picks.get(at).copied().unwrap_or(1.0);
            at += 1;
            u
        };
        repeat::draw_distinct(values, &pick_weights, keep, next, "the value list")
    };
    laid_out(spec, count, stream, raws_at, modify, flag)
}

/// A repeating column over a pack whose BODY keeps a share of its own.
///
/// `over_slots` builds the body over the slots, one cell per element, and a row reads the slots its
/// length deal gave it. Built an element at a time, the share came down to chance.
#[allow(clippy::too_many_arguments)]
pub fn build_body(
    spec: &repeat::Spec,
    deal: &dyn Lengths,
    count: usize,
    stream: Option<&Stream>,
    over_slots: impl FnOnce(usize) -> EngineResult<Vec<String>>,
    modify: impl FnMut(usize, String, usize) -> String,
    flag: Option<(impl FnMut(usize, &str, usize) -> bool, &mut Vec<String>)>,
) -> EngineResult<Vec<String>> {
    let slots = count.checked_sub(1).map_or(0, |last| {
        let (keep, start) = deal.at(last as u64);
        start as usize + keep
    });
    let cells = if slots == 0 {
        Vec::new()
    } else {
        over_slots(slots)?
    };
    let raws_at = |i: usize, _row: usize| -> EngineResult<Vec<String>> {
        let (keep, start) = deal.at(i as u64);
        Ok(cells[start as usize..start as usize + keep].to_vec())
    };
    laid_out(spec, count, stream, raws_at, modify, flag)
}

/// A repeating column whose elements were LAID OUT rather than drawn: `raws_at` answers with the
/// elements of the row at a position, and every modifier takes them one by one.
///
/// `flag`, when the column names an `anomaly_flag`, labels each element from its raw value — once
/// `missing=` has blanked an element, a word and a spiked number look alike — and collects one label
/// list per row, parallel to the values and joined by the separator alone, as a drawn repeat's
/// labels are.
pub fn laid_out(
    spec: &repeat::Spec,
    count: usize,
    stream: Option<&Stream>,
    mut raws_at: impl FnMut(usize, usize) -> EngineResult<Vec<String>>,
    mut modify: impl FnMut(usize, String, usize) -> String,
    mut flag: Option<(impl FnMut(usize, &str, usize) -> bool, &mut Vec<String>)>,
) -> EngineResult<Vec<String>> {
    let mut out = Vec::with_capacity(count);
    for i in 0..count {
        let row = stream.map_or(i, |s| s.row_at(i));
        let raws = raws_at(i, row)?;
        if let Some((label, labels)) = flag.as_mut() {
            let marks: Vec<String> = raws
                .iter()
                .enumerate()
                .map(|(k, raw)| label(row, raw, k).to_string())
                .collect();
            labels.push(marks.join(&spec.separator));
        }
        let parts: Vec<String> = raws
            .into_iter()
            .enumerate()
            .map(|(k, raw)| modify(row, raw, k))
            .collect();
        out.push(repeat::join(&parts, spec)?);
    }
    Ok(out)
}

/// The `anomaly=`/`missing=` draw for one element of a repeating LISTED column.
///
/// One draw per element, pulled a whole row at a time — the budget is the row's maximum
/// length, so which uniform element k gets does not depend on how long its row turned out.
pub fn element_uniforms<'a>(
    draws: &'a Draws,
    purpose: &str,
    budget: usize,
) -> impl FnMut(usize, usize) -> f64 + 'a {
    let id = format!("{}{purpose}", draws.id);
    let mut cached: Option<(usize, Vec<f64>)> = None;
    move |row: usize, k: usize| -> f64 {
        if cached.as_ref().map(|(r, _)| *r) != Some(row) {
            cached = Some((
                row,
                seekable::uniforms(&draws.seed, &id, row as i32, budget),
            ));
        }
        cached
            .as_ref()
            .and_then(|(_, drawn)| drawn.get(k).copied())
            .unwrap_or(1.0)
    }
}
