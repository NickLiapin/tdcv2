//! Whole numbers drawn from ranges — exact over the whole signed 64-bit domain.
//!
//! Drawing with doubles, `floor(u * (max + 1 - min) + min)`, skips integers above 2^53 and rounds
//! the sum below it: a narrow range high up (`10000000000..10000000099`) could round up onto the
//! number after its last.
//!
//! So the offset is drawn on its own and added to an integer. While the range holds no more than
//! 2^53 numbers the offset is `floor(u * size)`, which every implementation computes in one
//! multiplication. Beyond it the draw is taken as the integer it is — `u` is always `k / 2^32` —
//! and `k * size / 2^32` is done in integers.

use crate::prng::Sfc32;

const TWO_32: f64 = 4_294_967_296.0;
const TWO_53: i128 = 1 << 53;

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

    /// One number of the set, from one draw.
    pub fn draw(&self, prng: &mut Sfc32) -> i128 {
        let mut at = offset(self.total, prng.next());
        for span in &self.spans {
            if at < span.size() {
                return span.min + at;
            }
            at -= span.size();
        }
        0 // an empty set is refused before anything is drawn from it
    }
}

/// An offset in `[0, size)` from one draw.
fn offset(size: i128, u: f64) -> i128 {
    if size <= TWO_53 {
        return (u * size as f64).floor() as i128;
    }
    // `k * size` may need more than 128 bits — a range of 2^64 at ten decimals — so the size is
    // multiplied in two halves. The low one loses nothing: its product is shifted, not the half.
    let k = (u * TWO_32).floor() as i128;
    let (high, low) = (size >> 32, size & 0xFFFF_FFFF);
    k * high + ((k * low) >> 32)
}
