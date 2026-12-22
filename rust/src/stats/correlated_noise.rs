//! Noise that remembers — a first-order autoregression any row of which can be
//! computed on its own.
//!
//! `noise_correlation="ρ"` promises that a row and the row h later correlate at
//! exactly ρ^h, for every h and every ρ in (−1, 1), and that each row has the
//! spread `noise=` names. The textbook way is a recurrence,
//! `e(t) = ρ·e(t−1) + √(1−ρ²)·z(t)`, and a seekable engine cannot run one: row
//! 900,000 would have to replay 900,000 rows. Cutting its memory off after 64 rows
//! is not a way out — at ρ = 0.999 the weight of the 64th row back is still 0.94,
//! and rows 32 apart came out correlated at 0.50 instead of 0.97.
//!
//! The process is Markov: given the values at two rows, everything between them is
//! independent of everything outside. So it is built from the ends inwards. The
//! rows are cut into blocks of B, a power of two so large that ρ^B is below the
//! last bit of a double; rows a whole block apart are independent as far as any
//! double can tell, so each block boundary simply takes its own draw. Inside a
//! block, the row halfway between two known ones is
//!
//! ```text
//! e(mid) = a·(e(left) + e(right)) + s·z(mid)
//! a = r/(1 + r²),   s = √((1 − r²)/(1 + r²)),   r = ρ^(half the distance)
//! ```
//!
//! which is the exact distribution of the middle given the ends. Halving again and
//! again reaches any row in log₂B steps — 16 for ρ = 0.999. Every row spends its
//! own one draw, keyed by its own number, so a value depends on the seed, the
//! column, the row and ρ, and on nothing else.
//!
//! Every line mirrors `typescript/src/generators/correlated-noise.ts` in the same
//! order.

use std::cell::RefCell;

/// ρ^B below this is nothing: half the last bit of 1.
const NO_CORRELATION: f64 = 1.1102230246251565e-16;

/// The deepest halving, a block of 2^40 rows.
///
/// Reached only by a ρ within 3e-11 of ±1, which is still correlated with itself a
/// trillion rows later. Such a run is one block long, so the far end is drawn GIVEN
/// the near one, and the promise holds there as well.
const DEEPEST: usize = 40;

/// What halving a stretch of `2 * half` rows takes.
#[derive(Clone, Copy, Debug)]
struct Halving {
    half: i64,
    pull: f64,
    spread: f64,
}

/// The correlated noise of one column.
#[derive(Clone, Debug)]
pub struct CorrelatedNoise {
    steps: Vec<Halving>,
    block: i64,
    ends_pull: f64,
    ends_spread: f64,
    walk: RefCell<Walk>,
}

/// The last path down a block. Walking forward then costs one draw a row however
/// strong the correlation; a jump costs log₂B of them and cannot give a different
/// number.
#[derive(Clone, Debug)]
struct Walk {
    start: i64,
    first: f64,
    last: f64,
    path: Vec<(i64, f64)>,
}

impl CorrelatedNoise {
    pub fn new(rho: f64) -> Self {
        // r = ρ^h and 1 − r² for h = 1, 2, 4, …, by squaring. The second is carried
        // on its own: next to ρ = 1 the subtraction would have no digits left to
        // give.
        let mut steps = Vec::new();
        let mut r = rho;
        let mut gap = 1.0 - rho.abs();
        let mut block = 1i64;
        while r.abs() > NO_CORRELATION && steps.len() < DEEPEST {
            let squared = r * r;
            let gap_squared = gap * (2.0 - gap);
            steps.push(Halving {
                half: block,
                pull: r / (1.0 + squared),
                spread: (gap_squared / (1.0 + squared)).sqrt(),
            });
            r = squared;
            gap = gap_squared;
            block *= 2;
        }
        steps.reverse();
        let walk = RefCell::new(Walk {
            start: -1,
            first: 0.0,
            last: 0.0,
            path: vec![(-1, 0.0); steps.len()],
        });
        Self {
            steps,
            block,
            // The ends of a block are independent, unless ρ is too close to 1 for one.
            ends_pull: if r.abs() > NO_CORRELATION { r } else { 0.0 },
            ends_spread: (gap * (2.0 - gap)).sqrt(),
            walk,
        }
    }

    /// The noise of one row; `draw(row)` is that row's own standard normal.
    pub fn at(&self, row: i64, draw: impl Fn(i64) -> f64) -> f64 {
        if self.steps.is_empty() {
            return draw(row);
        }
        let mut walk = self.walk.borrow_mut();
        let at = row - row % self.block;
        if at != walk.start {
            walk.first = if walk.start >= 0 && at == walk.start + self.block {
                walk.last
            } else {
                draw(at)
            };
            let far = draw(at + self.block);
            walk.last = if self.ends_pull == 0.0 {
                far
            } else {
                self.ends_pull * walk.first + self.ends_spread * far
            };
            walk.start = at;
        }
        if row == at {
            return walk.first;
        }
        let mut left = walk.first;
        let mut right = walk.last;
        let mut left_row = at;
        for (step, known) in self.steps.iter().zip(walk.path.iter_mut()) {
            let middle = left_row + step.half;
            if known.0 != middle {
                *known = (
                    middle,
                    step.pull * (left + right) + step.spread * draw(middle),
                );
            }
            let value = known.1;
            if row == middle {
                return value;
            }
            if row < middle {
                right = value;
            } else {
                left = value;
                left_row = middle;
            }
        }
        left
    }
}
