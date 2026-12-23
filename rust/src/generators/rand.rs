//! Draws shaped the way the reference shapes them.
//!
//! A few functions, and they matter more than they look. Every generator reaches
//! for these rather than doing the arithmetic inline, because *how many times*
//! the stream is advanced and *how* a draw is mapped onto a range are part of
//! the cross-language contract — a port that wrote `as usize` instead of
//! `floor()` somewhere would agree on most values and disagree on the ones
//! sitting exactly on a boundary.

use crate::prng::Sfc32;

/// `[min, max)` over 32-bit integers.
pub fn next_int(prng: &mut Sfc32, min: i32, max: i32) -> i32 {
    (prng.next() * f64::from(max - min) + f64::from(min)).floor() as i32
}

/// How many values one draw can take: it is `k / 2^32`.
const ONE_DRAW: i128 = 1 << 32;

/// How many draws name every offset below `size`: one for each 32 bits it takes to write them.
pub fn draws_needed(size: i128) -> usize {
    let bits = i128::BITS - (size - 1).max(1).leading_zeros();
    bits.div_ceil(32) as usize
}

/// The offset below `size` that several draws name together, each given as its `k`: they are read
/// as one integer, and the first is the high end. It says about where in the range, the rest say
/// exactly.
///
/// `k * size` may need twice the 128 bits there are, so the product is taken one draw at a time
/// from the low end, each keeping what is left above its 32 bits; and the size in two halves, for
/// the 160 bits a single step would need.
pub fn offset_of(size: i128, draws: &[u32]) -> i128 {
    let (high, low) = (size >> 64, size & i128::from(u64::MAX));
    draws.iter().rev().fold(0, |carry, draw| {
        let draw = i128::from(*draw);
        ((draw * high) << 32) + ((draw * low + carry) >> 32)
    })
}

/// An offset in `[0, size)`, every one of them possible however large the size.
///
/// One draw while it can name them all, and one more for every further 32 bits. A single draw over
/// more than 2^32 numbers reached 2^32 of them and no more, evenly spaced: a number from
/// `1..9223372036854775807` was even on every row.
///
/// The caller's generator belongs to one value -- it is keyed by the column and the row -- so the
/// extra draw moves nothing else.
pub fn offset(prng: &mut Sfc32, size: i128) -> i128 {
    if size <= ONE_DRAW {
        return (prng.next() * size as f64).floor() as i128;
    }
    let mut draws = [0u32; 4];
    let taken = &mut draws[..draws_needed(size)];
    for draw in taken.iter_mut() {
        *draw = (prng.next() * ONE_DRAW as f64) as u32;
    }
    offset_of(size, taken)
}

/// One of the values, uniformly.
pub fn pick<T: Clone>(prng: &mut Sfc32, values: &[T]) -> T {
    let at = (prng.next() * values.len() as f64).floor() as usize;
    values[at.min(values.len() - 1)].clone()
}
