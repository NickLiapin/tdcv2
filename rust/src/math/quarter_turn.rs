//! Range reduction for the circular functions: how many quarter turns an angle
//! holds, and what is left over.
//!
//! `sin(x)` for a large x is decided entirely by the remainder of x / (pi/2),
//! and the remainder is only as good as the pi it was taken with. Three pieces
//! of pi/2 subtracted in plain doubles were enough up to a few thousand:
//! `sin(1e9)` came back right to seven digits, `sin(1e15)` to one, and past 1e30
//! the answer was not between -1 and 1 at all.
//!
//! So the argument decides how much of pi is needed: up to about 1.6 million,
//! three 33-bit pieces of pi/2 and a tail, each piece times the quadrant count
//! being exact; above that the argument, a whole number times a power of two, is
//! multiplied by 2/pi itself, written out to 1,248 bits in 24-bit digits, whose
//! products and sums fit a double exactly.
//!
//! Every line mirrors `typescript/src/math/quarter-turn.ts` in the same order.

use super::double_double::{two_sum, PIO2 as PIO2_DD};

const PIO2: f64 = 1.5707963267948966;
const PIO4: f64 = 0.7853981633974483;

/// pi/2 = P1 + P2 + P3 + TAIL; the first three carry 33 bits each.
const PIO2_1: f64 = 1.5707963267341256;
const PIO2_2: f64 = 6.077100506303966e-11;
const PIO2_3: f64 = 2.0222662487111665e-21;
const PIO2_TAIL: f64 = 8.4784276603689e-32;

/// Up to 2^20 quarter turns, a 33-bit piece times the count is exact.
const EXACT_PIECES_BELOW: f64 = 1647099.0;

/// 2/pi in base 2^24, the first digit being the one right after the point.
#[rustfmt::skip]
const TWO_OVER_PI: [f64; 52] = [
    10680707.0, 7228996.0, 1387004.0, 2578385.0, 16069853.0, 12639074.0, 9804092.0, 4427841.0,
    16666979.0, 11263675.0, 12935607.0, 2387514.0, 4345298.0, 14681673.0, 3074569.0, 13734428.0,
    16653803.0, 1880361.0, 10960616.0, 8533493.0, 3062596.0, 8710556.0, 7349940.0, 6258241.0,
    3772886.0, 3769171.0, 3798172.0, 8675211.0, 12450088.0, 3874808.0, 9961438.0, 366607.0,
    15675153.0, 9132554.0, 7151469.0, 3571407.0, 2607881.0, 12013382.0, 4155038.0, 6285869.0,
    7677882.0, 13102053.0, 15825725.0, 473591.0, 9065106.0, 15363067.0, 6271263.0, 9264392.0,
    5636912.0, 4652155.0, 7056368.0, 13614112.0,
];

const DIGIT: f64 = 16777216.0; // 2^24
const HALF_DIGIT: f64 = 8388608.0;

/// Digits kept after the point: 168 bits, of which a double can cancel 62.
const FRACTION_DIGITS: usize = 7;

/// The quadrant (0-3) and the remainder in `[-pi/4, pi/4]` of a finite angle.
pub fn reduce_by_quarter_turn(x: f64) -> (i64, f64) {
    let a = x.abs();
    if a <= PIO4 {
        return (0, x);
    }
    let (quadrant, remainder) = if a < EXACT_PIECES_BELOW {
        by_pieces(a)
    } else {
        by_digits(a)
    };
    if x > 0.0 {
        (quadrant, remainder)
    } else {
        ((4 - quadrant) % 4, -remainder)
    }
}

fn by_pieces(a: f64) -> (i64, f64) {
    let k = (a / PIO2 + 0.5).floor();
    let r1 = two_sum(a - k * PIO2_1, -(k * PIO2_2));
    let r2 = two_sum(r1.hi, -(k * PIO2_3));
    ((k as i64) % 4, r2.hi + (r2.lo + (r1.lo - k * PIO2_TAIL)))
}

fn by_digits(a: f64) -> (i64, f64) {
    // a = whole * 2^exponent, with 53 bits in `whole`.
    let mut whole = a;
    let mut exponent = 0i32;
    while whole >= 9007199254740992.0 {
        whole /= 2.0;
        exponent += 1;
    }
    while whole < 4503599627370496.0 {
        whole *= 2.0;
        exponent -= 1;
    }
    // Line the point up with a digit boundary: 2^exponent = 2^shift * 2^(24*places).
    let places = exponent.div_euclid(24);
    let shift = exponent - 24 * places;
    let mut scale = 1.0f64;
    for _ in 0..shift {
        scale *= 2.0;
    }
    let mut digits = [0.0f64; 4];
    let mut rest = whole;
    let mut carry = 0.0f64;
    for digit in &mut digits {
        let high = (rest / DIGIT).floor();
        let product = (rest - high * DIGIT) * scale + carry;
        carry = (product / DIGIT).floor();
        *digit = product - carry * DIGIT;
        rest = high;
    }

    // Column p holds the digits worth 2^(-24p). Column 0 is the whole turns, and
    // everything above it is a multiple of 2^24 quarter turns — of no interest.
    let mut columns = [0.0f64; FRACTION_DIGITS + 1];
    for (p, column) in columns.iter_mut().enumerate() {
        for (l, digit) in digits.iter().enumerate() {
            let at = p as i32 + places + l as i32 - 1;
            if at >= 0 {
                *column += digit * TWO_OVER_PI[at as usize];
            }
        }
    }
    for p in (1..=FRACTION_DIGITS).rev() {
        let over = (columns[p] / DIGIT).floor();
        columns[p] -= over * DIGIT;
        columns[p - 1] += over;
    }

    let mut quadrant = (columns[0] % 4.0) as i64;
    // More than half a turn left over is less than half a turn short of the next.
    let short = columns[1] >= HALF_DIGIT;
    if short {
        quadrant = (quadrant + 1) % 4;
        for column in &mut columns[1..] {
            *column = DIGIT - 1.0 - *column;
        }
    }
    let pair = |p: usize| columns[p] + columns[p + 1] / DIGIT;
    let top = two_sum(pair(1) / DIGIT, pair(3) / DIGIT / DIGIT / DIGIT);
    let low = pair(5) / DIGIT / DIGIT / DIGIT / DIGIT / DIGIT;
    let remainder = two_sum(top.hi, top.lo + low).times(PIO2_DD).hi;
    (quadrant, if short { -remainder } else { remainder })
}
