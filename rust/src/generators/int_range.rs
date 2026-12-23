//! Whole numbers drawn from ranges — exact over the whole signed 64-bit domain.
//!
//! Drawing with doubles, `floor(u * (max + 1 - min) + min)`, skips integers above 2^53 and rounds
//! the sum below it: a narrow range high up (`10000000000..10000000099`) could round up onto the
//! number after its last.
//!
//! So the offset is drawn on its own (`rand::offset`) and added to an integer.

use super::rand;
use crate::prng::Sfc32;

/// The numbers from `min` to `max`, both included.
#[derive(Clone, Copy, Debug)]
pub struct Span {
    pub min: i128,
    pub max: i128,
}

impl Span {
    pub fn size(&self) -> i128 {
        self.max - self.min + 1
    }
}

/// Several spans drawn from as ONE set: every number in them is as likely as any other.
#[derive(Clone, Debug)]
pub struct IntRange {
    spans: Vec<Span>,
    total: i128,
}

impl IntRange {
    pub fn new(spans: Vec<Span>) -> Self {
        let total = spans.iter().map(Span::size).sum();
        IntRange { spans, total }
    }

    pub fn of(min: i64, max: i64) -> Self {
        IntRange::new(vec![Span {
            min: i128::from(min),
            max: i128::from(max),
        }])
    }

    /// One number of the set.
    pub fn draw(&self, prng: &mut Sfc32) -> i128 {
        let mut at = rand::offset(prng, self.total);
        for span in &self.spans {
            if at < span.size() {
                return span.min + at;
            }
            at -= span.size();
        }
        0 // an empty set is refused before anything is drawn from it
    }
}
