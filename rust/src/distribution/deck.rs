//! Decks — how every exact share is laid out over rows.
//!
//! An exact share used to be planned over the whole run: Hamilton quotas over `count` rows, then
//! a keyed permutation of `[0, count)` deciding which row got which slot. Both halves read
//! `count`, so growing the run moved every row. Row 7,510 got a different person while its card
//! number — a formula of the row — stayed put, and a 10,000-row sample was not the head of the
//! 10,000,000-row run.
//!
//! A deck reads nothing about the run. It is a fixed multiset of `W` cards — the window — holding
//! each value exactly `q_v` times, and it is dealt in a fresh keyed order every `W` rows: row
//! `idx` reads window `w = idx / W` at position `o = idx mod W`, and gets the card
//! `permute(o, W, window_key(key, w))`. So a row's value is a function of the weights, the seed,
//! the stream and its own index, and every run is byte for byte the prefix of every longer run.
//!
//! What it costs: a share is exact in every FULL window — at 100, 1,000, 10,000 rows for
//! whole-number percents — and approximate in the last partial one, which is the head of a full
//! window, a sample without replacement from the deck.
//!
//! The arithmetic is the reference's (`typescript/src/distribution/deck.ts`) and is pinned by
//! `fixtures/cross-language/deck-vectors.json`. Weights are non-negative integers. They are
//! reduced by their gcd; when their sum `S` is past 2^30 they are rescaled to 2^30 seats (largest
//! remainders, ties to the lowest index) and reduced again. The window is `lcm(S, 100)` for
//! `S <= 100` and `S` otherwise, so whole-number percents are exact at every hundred rows. Nothing
//! here touches a float except the decimal reading of typed shares.

use std::cell::RefCell;
use std::collections::HashMap;
use std::sync::Arc;

use crate::distribution::percent_mask;
use crate::engine::{EngineError, EngineResult};
use crate::prng::{self, permute};
use crate::stats::hamilton;

/// The most seats a deck may have; a heavier one is rescaled to exactly this many.
const MAX_SEATS: u128 = 1 << 30;

/// A deck's fixed shape: the reduced weights and what one window holds.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct DeckShape {
    /// The weights, reduced by their gcd (and rescaled when they were too heavy).
    pub a: Vec<u64>,
    /// The sum of `a`.
    pub s: u64,
    /// Rows per window.
    pub w: u64,
    /// How many cards of each value one window holds: `a_v · W / S`.
    pub q: Vec<u64>,
    /// Value `v` owns the window's slots `[lo_v, hi_v)`.
    pub lo: Vec<u64>,
    pub hi: Vec<u64>,
}

/// A deck and the key it is dealt with — `permute::key(seed, stream_id)`, read as unsigned.
#[derive(Clone, Debug)]
pub struct Deck {
    pub shape: Arc<DeckShape>,
    pub key: u32,
}

/// The value a row is dealt and the row's index among that value's rows.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Dealt {
    pub v: usize,
    pub r: u64,
}

/// The fixed shape for these weights. Fails when no weight is positive.
pub fn deck_shape(weights: &[u64]) -> EngineResult<DeckShape> {
    let mut big: Vec<u128> = weights.iter().map(|&w| u128::from(w)).collect();
    let mut g = gcd_all(&big);
    if g == 0 {
        return Err(EngineError::Invalid(
            "deck: every weight is zero, so there is nothing to deal".to_string(),
        ));
    }
    for x in &mut big {
        *x /= g;
    }
    let mut sum: u128 = big.iter().sum();
    if sum > MAX_SEATS {
        big = rescale(&big, sum);
        g = gcd_all(&big);
        for x in &mut big {
            *x /= g;
        }
        sum = big.iter().sum();
    }

    let a: Vec<u64> = big.iter().map(|&x| x as u64).collect();
    let s = sum as u64;
    // Whole-number percents reduce to a sum dividing 100, so a window of 100 rows makes them
    // exact at every hundred. A heavier deck is its own window.
    let w = if s <= 100 { s * 100 / gcd(s, 100) } else { s };
    let per = w / s;
    let q: Vec<u64> = a.iter().map(|&x| x * per).collect();
    let mut lo = Vec::with_capacity(q.len());
    let mut hi = Vec::with_capacity(q.len());
    let mut acc = 0u64;
    for &c in &q {
        lo.push(acc);
        acc += c;
        hi.push(acc);
    }
    Ok(DeckShape { a, s, w, q, lo, hi })
}

/// A deck over these weights, dealt with `key`.
pub fn deck_of(weights: &[u64], key: u32) -> EngineResult<Deck> {
    Ok(Deck {
        shape: Arc::new(deck_shape(weights)?),
        key,
    })
}

/// A shape cache keyed by the address of the weights array it was computed from.
type ShapeCache = HashMap<usize, (Arc<[u64]>, Arc<DeckShape>)>;
/// Mask weights by the mask and the number of values it was expanded over.
type MaskCache = HashMap<(String, usize), Arc<[u64]>>;

thread_local! {
    /// Shapes by the weights array they were computed from, holding that array so its address
    /// can never be reused by a different one while the entry lives.
    static SHARED: RefCell<ShapeCache> = RefCell::new(HashMap::new());
    static EQUAL: RefCell<HashMap<usize, Arc<[u64]>>> = RefCell::new(HashMap::new());
    static MASKS: RefCell<MaskCache> = RefCell::new(HashMap::new());
}

/// How many entries a shape or mask cache keeps before it starts over.
const CACHE_LIMIT: usize = 4096;

/// The shape of a weights array that lives for the run — a pack's line counts, a plain list's
/// equal weights — worked out once rather than once per row.
///
/// A one-row build deals from the same deck as many times as the run has rows, and a surname
/// list holds 160,000 values: redoing the arithmetic on every row would cost more than the run.
pub fn shared_deck(weights: &Arc<[u64]>, key: u32) -> EngineResult<Deck> {
    let at = weights.as_ptr() as usize;
    if let Some(shape) = SHARED.with(|cache| {
        cache
            .borrow()
            .get(&at)
            .filter(|(held, _)| Arc::ptr_eq(held, weights))
            .map(|(_, shape)| shape.clone())
    }) {
        return Ok(Deck { shape, key });
    }
    let shape = Arc::new(deck_shape(weights)?);
    SHARED.with(|cache| {
        let mut cache = cache.borrow_mut();
        // Bounded, because an array built per row (a mask read inside a one-row build) would
        // otherwise leave one entry per row behind. A run-long array simply comes back.
        if cache.len() >= CACHE_LIMIT {
            cache.clear();
        }
        cache.insert(at, (weights.clone(), shape.clone()));
    });
    Ok(Deck { shape, key })
}

/// One weight per value — a plain list, where every value is as likely as any other. The same
/// array for the same length, so its shape is worked out once per process.
pub fn equal_weights(n: usize) -> Arc<[u64]> {
    EQUAL.with(|cache| {
        cache
            .borrow_mut()
            .entry(n)
            .or_insert_with(|| Arc::from(vec![1u64; n]))
            .clone()
    })
}

/// Exactly `2^30` seats in proportion to `weights`: the whole part of each share first, then one
/// more seat to each of the largest remainders, ties to the lowest index. Integer arithmetic
/// throughout, so every implementation seats the same.
fn rescale(weights: &[u128], sum: u128) -> Vec<u128> {
    let mut seats: Vec<u128> = weights.iter().map(|&w| w * MAX_SEATS / sum).collect();
    let remainders: Vec<u128> = weights.iter().map(|&w| w * MAX_SEATS % sum).collect();
    let mut leftover = MAX_SEATS - seats.iter().sum::<u128>();
    let mut order: Vec<usize> = (0..weights.len()).collect();
    order.sort_by(|&x, &y| remainders[y].cmp(&remainders[x]).then(x.cmp(&y)));
    for i in order {
        if leftover == 0 {
            break;
        }
        seats[i] += 1;
        leftover -= 1;
    }
    seats
}

fn gcd<T>(x: T, y: T) -> T
where
    T: Copy + PartialEq + Default + std::ops::Rem<Output = T>,
{
    let (mut p, mut r) = (x, y);
    while r != T::default() {
        let next = p % r;
        p = r;
        r = next;
    }
    p
}

fn gcd_all(values: &[u128]) -> u128 {
    let mut g = 0u128;
    for &v in values {
        if v != 0 {
            g = gcd(v, g);
        }
    }
    g
}

/// A deck dealt ONCE over a whole population of `n` rows — the layout of a column that takes
/// part in a `uniq`.
///
/// `uniq` is the one place a run is allowed to look at itself whole: a compound `uniq="true"`
/// and a `<uniq>` group rearrange rows by finding the tuples that repeat across the entire run.
/// Their columns keep the guarantee they had before decks, which is what makes a small group
/// feasible at all — every share exact over the run, so a 2×2×3 group fills its twelve rows on
/// every seed. Dealt in windows of 100, the twelve rows would be the head of each deck, a sample,
/// and a sample of a tight pool often cannot be arranged.
///
/// It is still a deck, with one window the size of the population: `W = n`, the counts are
/// Hamilton quotas of `n` (ties broken by the `{seed}|{stream_id}|pct` stream they have always
/// used), and row `o` holds the card `permute(o, n, window_key(key, 0))`. Such a column reads
/// `n`, so it is NOT the prefix of a longer run: that is the exception uniq has always been.
pub fn deck_for_whole_run(
    n: usize,
    weights: &[u64],
    seed: &str,
    stream_id: &str,
) -> EngineResult<Deck> {
    let shape = deck_shape(weights)?;
    let percents: Vec<f64> = shape
        .a
        .iter()
        .map(|&x| (x as f64 * 100.0) / shape.s as f64)
        .collect();
    let mut tie_break = prng::create(&format!("{seed}|{stream_id}|pct"));
    let q: Vec<u64> = hamilton::counts_per_value(n as i32, &percents, &mut tie_break)
        .into_iter()
        .map(|c| c.max(0) as u64)
        .collect();
    let mut lo = Vec::with_capacity(q.len());
    let mut hi = Vec::with_capacity(q.len());
    let mut acc = 0u64;
    for &c in &q {
        lo.push(acc);
        acc += c;
        hi.push(acc);
    }
    Ok(Deck {
        shape: Arc::new(DeckShape {
            a: shape.a,
            s: shape.s,
            w: n as u64,
            q,
            lo,
            hi,
        }),
        key: permute_key(seed, stream_id),
    })
}

/// `permute::key` read as the unsigned 32-bit number the reference keeps it as.
pub fn permute_key(seed: &str, stream_id: &str) -> u32 {
    permute::key(seed, stream_id) as u32
}

/// The key a deck dealt without a column of its own is keyed by: one draw, read as the 32-bit
/// integer it is (an sfc32 draw is an integer over 2^32, so this is exact).
pub fn drawn_key(draw: f64) -> u32 {
    (draw * 4294967296.0).floor() as u32
}

/// The key window `w` is dealt with: a 32-bit avalanche of the deck's key and the window number,
/// so consecutive windows are shuffled independently. `w + 1` is taken modulo 2^32, as the
/// reference's `Math.imul` takes it.
pub fn window_key(key: u32, w: u64) -> u32 {
    let mut h = key ^ (w as u32).wrapping_add(1).wrapping_mul(0x9e37_79b1);
    h = (h ^ (h >> 16)).wrapping_mul(0x85eb_ca6b);
    h = (h ^ (h >> 13)).wrapping_mul(0xc2b2_ae35);
    h ^ (h >> 16)
}

impl Deck {
    /// Rows per window.
    pub fn window(&self) -> u64 {
        self.shape.w
    }

    /// How many cards of value `v` one window holds.
    pub fn quota(&self, v: usize) -> u64 {
        self.shape.q.get(v).copied().unwrap_or(0)
    }

    /// The slot of its window that row `idx` is dealt: `permute(idx mod W, W, window_key(key, w))`.
    pub fn slot_at(&self, idx: u64) -> u64 {
        let size = self.shape.w;
        if size == 0 {
            return 0;
        }
        let w = idx / size;
        let o = idx - w * size;
        permute::apply(o as i32, size as i32, window_key(self.key, w) as i32) as u64
    }

    /// The value whose slots `[lo_v, hi_v)` hold `slot` — never a value with no cards.
    fn value_of_slot(&self, slot: u64) -> usize {
        let hi = &self.shape.hi;
        let (mut lo, mut top) = (0usize, hi.len().saturating_sub(1));
        while lo < top {
            let mid = (lo + top) / 2;
            if slot < hi[mid] {
                top = mid;
            } else {
                lo = mid + 1;
            }
        }
        lo
    }

    /// The value row `idx` is dealt.
    pub fn category_at(&self, idx: u64) -> usize {
        self.value_of_slot(self.slot_at(idx))
    }

    /// The value row `idx` is dealt, and the row's index among that value's rows:
    /// `r = w · q_v + (slot − lo_v)`.
    ///
    /// This is how a sub-population is numbered — a `parent=` child, a `<mix>` case, a
    /// `<switch>` branch. For each value it is a bijection onto 0, 1, 2 …, and it never reads the
    /// run's length, so a child's rows keep their numbers however long the run grows. Over full
    /// windows the numbers are contiguous; in the last partial window some are not dealt yet.
    pub fn rank_at(&self, idx: u64) -> Dealt {
        let size = self.shape.w;
        let w = if size == 0 { 0 } else { idx / size };
        let slot = self.slot_at(idx);
        let v = self.value_of_slot(slot);
        let lo = self.shape.lo.get(v).copied().unwrap_or(0);
        Dealt {
            v,
            r: w * self.quota(v) + (slot - lo),
        }
    }
}

/// The ten exact powers of ten a decimal scale may take.
const POWERS: [f64; 10] = [1.0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9];

/// `Math.round` as the reference has it: the nearest integer, a half rounded up.
fn js_round(y: f64) -> f64 {
    let f = y.floor();
    if y - f >= 0.5 {
        f + 1.0
    } else {
        f
    }
}

/// The smallest `d` in 0…9 for which every number, scaled by `10^d`, is a whole number to within
/// a relative 1e-9 — 9 when none is. Float operations only, and `10^d` is an exact double, so
/// every implementation lands on the same `d`.
fn decimal_scale(values: &[f64]) -> usize {
    for (d, &scale) in POWERS.iter().enumerate() {
        let whole = values.iter().all(|&x| {
            let y = x * scale;
            (y - js_round(y)).abs() <= 1e-9 * y.max(1.0)
        });
        if whole {
            return d;
        }
    }
    9
}

/// Numbers as integer weights, by one common decimal scale: `0.5, 1.25` → `50, 125`. For a weight
/// column read from a file, an advanced_regex weighted choice and declared repeat lengths.
pub fn decimal_weights(values: &[f64]) -> Vec<u64> {
    let scale = POWERS[decimal_scale(values)];
    values
        .iter()
        .map(|&x| js_round(x * scale).max(0.0) as u64)
        .collect()
}

/// A percent mask as integer weights, one per value.
///
/// The typed parts are read by [`decimal_weights`]' rule. The parts left empty share what the
/// typed ones leave of 100: each gets that remainder `R` while every typed part is multiplied by
/// the number of empty ones, `E` — so the shares come out exactly as the mask states them,
/// `R / E` per empty part, with no division. When the typed parts already make 100, `R` is 0 and
/// an empty part is a value that never appears, which is what a share of zero has always meant.
///
/// The mask is validated first, by the very function that reads it as shares, so a bad mask
/// fails with the same message wherever it is written.
pub fn mask_weights(mask: &str, value_count: usize) -> EngineResult<Vec<u64>> {
    percent_mask::expand(mask, value_count).map_err(|e| EngineError::Invalid(e.message))?;
    let parts = percent_mask::normalize_parts(mask, value_count)
        .map_err(|e| EngineError::Invalid(e.message))?;
    let typed: Vec<f64> = parts
        .iter()
        .filter(|p| !p.is_empty())
        .map(|p| p.parse::<f64>().unwrap_or(0.0))
        .collect();
    let scale = POWERS[decimal_scale(&typed)];
    let ints: Vec<Option<u64>> = parts
        .iter()
        .map(|p| {
            (!p.is_empty())
                .then(|| js_round(p.parse::<f64>().unwrap_or(0.0) * scale).max(0.0) as u64)
        })
        .collect();
    let empties = ints.iter().filter(|x| x.is_none()).count() as u64;
    if empties == 0 {
        return Ok(ints.into_iter().map(|x| x.unwrap_or(0)).collect());
    }
    let typed_sum: u64 = ints.iter().flatten().sum();
    let remainder = ((100.0 * scale) as u64).saturating_sub(typed_sum);
    Ok(ints
        .into_iter()
        .map(|x| x.map_or(remainder, |x| x * empties))
        .collect())
}

/// `percent=` as deck weights when it is written, equal weights when it is not.
pub fn percent_weights(percent: Option<&str>, value_count: usize) -> EngineResult<Arc<[u64]>> {
    match percent {
        Some(mask) if !mask.trim().is_empty() => {
            // One array per mask, so a column read a row at a time computes its shape once.
            let id = (mask.to_string(), value_count);
            if let Some(found) = MASKS.with(|cache| cache.borrow().get(&id).cloned()) {
                return Ok(found);
            }
            let weights: Arc<[u64]> = Arc::from(mask_weights(mask, value_count)?);
            MASKS.with(|cache| {
                let mut cache = cache.borrow_mut();
                if cache.len() >= CACHE_LIMIT {
                    cache.clear();
                }
                cache.insert(id, weights.clone());
            });
            Ok(weights)
        }
        _ => Ok(equal_weights(value_count)),
    }
}

/// The deck a set of weights is dealt from under `key`, cached when the weights are a run-long
/// array (see [`shared_deck`]).
pub fn deck_with(weights: &Arc<[u64]>, key: u32) -> EngineResult<Deck> {
    shared_deck(weights, key)
}
