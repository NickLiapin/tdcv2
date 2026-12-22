//! `repeat=` built in memory the way the streaming engine builds it.
//!
//! A repeating column has two deals, not one. How MANY values a row keeps is dealt from the
//! lengths deck (`#replen`, see [`repeat::deal`]), by the row's number in its group. What those
//! values ARE then depends on the generator: a list is dealt from a values deck over the slot
//! space and read at the row's slots, while anything drawn takes one seekable sub-stream per
//! element, `#e0`, `#e1`, and so on.
//!
//! Both halves are keyed by `(seed, stream_id)` and mirror the reference's `repeat-keyed.ts`. A
//! build with nothing to key by — an inline generator inside a pack body — is handed a key drawn
//! from its PRNG (see [`layout_draws`](super::per_row::layout_draws)) and takes the same road.

use std::sync::Arc;

use super::per_row::{Draws, Stream};
use super::EngineResult;
use crate::distribution::deck;
use crate::generators::repeat;
use crate::prng::{seekable, Sfc32};

/// A repeating column of DRAWN values.
///
/// Element k of a row comes off the row's own `#e{k}` stream, so the row still resolves alone —
/// which is also what lets a worker render a range of rows without seeing the rest.
#[allow(clippy::too_many_arguments)]
pub fn build_draws(
    spec: &repeat::Spec,
    count: usize,
    stream: Option<&Stream>,
    draws: &Draws,
    gen_type: &str,
    mut one_element: impl FnMut(usize, &str, &mut Sfc32, &mut [bool]) -> EngineResult<String>,
    mut flag_text_out: Option<&mut Vec<String>>,
) -> EngineResult<Vec<String>> {
    let deal = repeat::deal(spec, &draws.seed, &draws.id)?;
    let mut out = Vec::with_capacity(count);
    for i in 0..count {
        let row = stream.map_or(i, |s| s.row_at(i));
        let keep = deal.keep_at(i as u64);
        let mut parts = Vec::with_capacity(keep);
        let mut marks = Vec::with_capacity(keep);
        for k in 0..keep {
            let mut flag = [false];
            // A drawn generator has no pool to draw down, so `distinct` is rejection
            // sampling on fresh sub-streams — the same ids the reference uses, so the two
            // agree value for value.
            // The element's stream travels with it, so whatever the element is built from can
            // key off it the way the streaming engine's one-row build does.
            let mut draw_at = |suffix: &str, flag: &mut [bool]| -> EngineResult<String> {
                let element = format!("{}#e{k}{suffix}", draws.id);
                let mut element_prng = seekable::generator(&draws.seed, &element, row as i32);
                one_element(row, &element, &mut element_prng, flag)
            };
            let value = if spec.distinct {
                repeat::redraw_until_fresh(&parts, gen_type, |suffix| draw_at(suffix, &mut flag))?
            } else {
                draw_at("", &mut flag)?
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
///
/// `flag`, when the column names an `anomaly_flag`, labels each element from its raw value and
/// collects one label list per row — parallel to the values and joined by the separator alone,
/// as a drawn repeat's labels are.
#[allow(clippy::too_many_arguments)]
pub fn build_layout(
    spec: &repeat::Spec,
    values: &[String],
    weights: &Arc<[u64]>,
    count: usize,
    stream: Option<&Stream>,
    draws: &Draws,
    mut modify: impl FnMut(usize, String, usize) -> String,
    mut flag: Option<(impl FnMut(usize, &str, usize) -> bool, &mut Vec<String>)>,
) -> EngineResult<Vec<String>> {
    let deal = repeat::deal(spec, &draws.seed, &draws.id)?;
    let values_deck = deck::deck_with(weights, deck::permute_key(&draws.seed, &draws.id))?;
    // The pick below weighs by the deck's own integers, as the reference does.
    let pick_weights: Vec<f64> = weights.iter().map(|&w| w as f64).collect();

    let mut out = Vec::with_capacity(count);
    for i in 0..count {
        let row = stream.map_or(i, |s| s.row_at(i));
        // `distinct` leaves the deck behind: a row that must not repeat itself has to CHOOSE
        // from the pool, and a choice cannot be read off a dealt slot. One uniform per pick off
        // the row's own stream, budgeted at the maximum length, so the row still resolves alone.
        let raws: Vec<String> = if spec.distinct {
            let keep = deal.keep_at(i as u64);
            let picks = seekable::uniforms(
                &draws.seed,
                &format!("{}#dist", draws.id),
                row as i32,
                spec.max as usize,
            );
            let mut at = 0usize;
            repeat::draw_distinct(
                values,
                &pick_weights,
                keep,
                || {
                    let u = picks.get(at).copied().unwrap_or(1.0);
                    at += 1;
                    u
                },
                "the value list",
            )?
        } else {
            let (keep, start) = deal.at(i as u64);
            (start..start + keep as u64)
                .map(|slot| {
                    let v = values_deck.category_at(slot);
                    values.get(v).cloned().unwrap_or_default()
                })
                .collect()
        };
        // Labelled off the RAW values, before a modifier touched them: once `missing=` has
        // blanked an element, a word and a spiked number look alike.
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
