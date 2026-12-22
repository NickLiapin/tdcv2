//! Double-double arithmetic — a number carried as the sum of two doubles,
//! `hi + lo`, with `lo` at most half an ulp of `hi`.
//!
//! Some functions cannot be good to a few ulp when every step is one double
//! wide. `exp` turns the ABSOLUTE error of its argument into a RELATIVE error of
//! its answer, so `exp(y * log x)` with |y * log x| = 300 loses three hundred
//! times what the logarithm lost; and next to a zero or a pole the answer is
//! what is left of two large numbers after they cancel. `pow`, Γ, log Γ, ψ, β
//! and ζ all go through one or both. Carried in two doubles — about 32
//! significant digits — the loss happens far below the digits that are printed.
//!
//! Only `+ - * /`, which IEEE-754 gives exactly one legal answer, in the ORDER
//! of `typescript/src/math/double-double.ts`. No fused multiply-add anywhere:
//! not every language has one, and one that slipped in would change the low half.

use std::sync::OnceLock;

#[derive(Clone, Copy, Debug)]
pub struct Dd {
    pub hi: f64,
    pub lo: f64,
}

/// 2^27 + 1 — Dekker's splitting constant.
const SPLIT: f64 = 134_217_729.0;

/// ln 2, pi and pi/2 to thirty-two digits.
pub const LN2: Dd = Dd::new(0.6931471805599453, 2.3190468138462996e-17);
pub const PI: Dd = Dd::new(3.141592653589793, 1.2246467991473532e-16);
pub const PIO2: Dd = Dd::new(1.5707963267948966, 6.123233995736766e-17);

pub const ZERO: Dd = Dd::new(0.0, 0.0);
pub const ONE: Dd = Dd::new(1.0, 0.0);

/// `a + b` and exactly what the rounding threw away.
pub fn two_sum(a: f64, b: f64) -> Dd {
    let s = a + b;
    let t = s - a;
    Dd::new(s, a - (s - t) + (b - t))
}

/// The same, for |a| >= |b|.
fn quick_two_sum(a: f64, b: f64) -> Dd {
    let s = a + b;
    Dd::new(s, b - (s - a))
}

/// `a * b` and exactly what the rounding threw away. Both sides below 2^996.
pub fn two_prod(a: f64, b: f64) -> Dd {
    let p = a * b;
    let s = SPLIT * a;
    let ah = s - (s - a);
    let al = a - ah;
    let t = SPLIT * b;
    let bh = t - (t - b);
    let bl = b - bh;
    Dd::new(p, ah * bh - p + ah * bl + al * bh + al * bl)
}

impl Dd {
    pub const fn new(hi: f64, lo: f64) -> Self {
        Self { hi, lo }
    }

    pub const fn of(x: f64) -> Self {
        Self { hi: x, lo: 0.0 }
    }

    pub fn plus(self, b: Self) -> Self {
        let s = two_sum(self.hi, b.hi);
        let t = two_sum(self.lo, b.lo);
        let u = quick_two_sum(s.hi, s.lo + t.hi);
        quick_two_sum(u.hi, u.lo + t.lo)
    }

    pub fn times(self, b: Self) -> Self {
        let p = two_prod(self.hi, b.hi);
        quick_two_sum(p.hi, p.lo + (self.hi * b.lo + self.lo * b.hi))
    }

    pub fn over(self, b: Self) -> Self {
        let q1 = self.hi / b.hi;
        let r1 = self.plus(Self::of(-q1).times(b));
        let q2 = r1.hi / b.hi;
        let r2 = r1.plus(Self::of(-q2).times(b));
        let q3 = r2.hi / b.hi;
        let q = quick_two_sum(q1, q2);
        quick_two_sum(q.hi, q.lo + q3)
    }

    pub fn negated(self) -> Self {
        Self::new(-self.hi, -self.lo)
    }

    /// Both halves by a power of two, which is exact.
    pub fn scaled(self, power_of_two: f64) -> Self {
        Self::new(self.hi * power_of_two, self.lo * power_of_two)
    }
}

/// How many terms of the series for `ln` and of 1/n! are kept.
const LN_TERMS: usize = 21;
const FACTORIAL_TERMS: usize = 30;
const EXP_TERMS: usize = 19;
const WAVE_TERMS: usize = FACTORIAL_TERMS / 2;

struct Tables {
    /// 1/(2k+1), for the atanh series behind `ln`.
    inverse_odd: [Dd; LN_TERMS],
    /// 1/n! — one table for the exponential, the sine and the cosine.
    inverse_factorial: [Dd; FACTORIAL_TERMS],
    /// 1/(2k+1)! and 1/(2k)! with alternating signs — sin(t)/t and cos(t) over
    /// t^2.
    sin: [Dd; WAVE_TERMS],
    cos: [Dd; WAVE_TERMS],
}

fn tables() -> &'static Tables {
    static TABLES: OnceLock<Tables> = OnceLock::new();
    TABLES.get_or_init(|| {
        let mut inverse_odd = [ONE; LN_TERMS];
        for (k, out) in inverse_odd.iter_mut().enumerate() {
            *out = ONE.over(Dd::of((2 * k + 1) as f64));
        }
        let mut inverse_factorial = [ONE; FACTORIAL_TERMS];
        for n in 1..FACTORIAL_TERMS {
            inverse_factorial[n] = inverse_factorial[n - 1].over(Dd::of(n as f64));
        }
        let alternating = |first: usize| {
            let mut out = [ZERO; WAVE_TERMS];
            for (k, term) in out.iter_mut().enumerate() {
                let c = inverse_factorial[first + 2 * k];
                *term = if k % 2 == 0 { c } else { c.negated() };
            }
            out
        };
        Tables {
            inverse_odd,
            sin: alternating(1),
            cos: alternating(0),
            inverse_factorial,
        }
    })
}

/// A polynomial in `z`, ascending coefficients, the first `wide` of them carried
/// in two doubles and the rest in one.
///
/// The high terms are small, so an ordinary rounding there lands far below the
/// low half of the sum — and an ordinary step is a tenth of the price.
pub fn horner(coeff: &[Dd], z: Dd, wide: usize) -> Dd {
    let mut tail = 0.0f64;
    for c in coeff[wide..].iter().rev() {
        tail = tail * z.hi + c.hi;
    }
    let mut sum = Dd::of(tail);
    for c in coeff[..wide].iter().rev() {
        sum = sum.times(z).plus(*c);
    }
    sum
}

/// Enough wide terms for an answer that is only going to be rounded.
pub const LN_BRISK: usize = 4;

/// Every term wide, for an answer that will still have something subtracted
/// from it.
pub const LN_FULL: usize = LN_TERMS;

/// A value `m * 2^k`: what an exponential is before anybody decides it fits.
pub struct Scaled {
    pub m: Dd,
    pub k: i64,
}

/// The largest exponent of a double, and one no rounding brings back from zero.
const MAX_EXPONENT: i64 = 1023;
const MIN_EXPONENT: i64 = -1080;

impl Dd {
    /// `ln x` for a finite x above zero, by the route `math::log` takes. `m - 1`
    /// is exact, so the answer keeps its digits next to x = 1, where it
    /// approaches zero.
    pub fn ln(self, wide: usize) -> Self {
        let mut m = self.hi;
        let mut l = self.lo;
        let mut e = 0.0f64;
        while m >= 1.4142135623730951 {
            m /= 2.0;
            l /= 2.0;
            e += 1.0;
        }
        while m < 0.7071067811865476 {
            m *= 2.0;
            l *= 2.0;
            e -= 1.0;
        }
        let x = Self::new(m, l);
        let s = x.plus(Self::of(-1.0)).over(x.plus(ONE));
        let series = s.times(horner(&tables().inverse_odd, s.times(s), wide));
        Self::of(e).times(LN2).plus(series.scaled(2.0))
    }

    /// `e^x`, good to about 2^-70, for |x| below 10^9.
    pub fn exp(self) -> Scaled {
        let k = (self.hi / LN2.hi + if self.hi >= 0.0 { 0.5 } else { -0.5 }).trunc();
        let r = self.plus(Self::of(-k).times(LN2));
        Scaled {
            m: horner(&tables().inverse_factorial[..EXP_TERMS], r, 6),
            k: k as i64,
        }
    }

    /// `self * 2^k` as the nearest double, rounding once even where it is
    /// subnormal.
    pub fn to_double(self, k: i64) -> f64 {
        let mut v = self.hi;
        if v == 0.0 {
            return 0.0;
        }
        if !v.is_finite() {
            return v;
        }
        let mut e = k;
        while v.abs() >= 2.0 {
            v /= 2.0;
            e += 1;
        }
        while v.abs() < 1.0 {
            v *= 2.0;
            e -= 1;
        }
        if e > MAX_EXPONENT {
            return if v > 0.0 {
                f64::INFINITY
            } else {
                f64::NEG_INFINITY
            };
        }
        if e < MIN_EXPONENT {
            return 0.0;
        }
        scale_by_power_of_two(v, e)
    }

    /// `(sin(pi x), cos(pi x))`, taken from the distance to the nearest whole
    /// number.
    ///
    /// The reflections of Γ, ψ and ζ need these next to the integers, where the
    /// sine approaches zero. The whole part comes off exactly BEFORE pi is
    /// brought in, so the answer keeps all its digits however close the zero is.
    pub fn sin_cos_pi(self) -> (Self, Self) {
        let n = (self.hi + 0.5).floor();
        let r = two_sum(self.hi - n, self.lo);
        let (sin, cos) = if r.hi.abs() <= 0.25 {
            quarter_wave(r)
        } else {
            // Past an eighth of a turn the two trade places:
            // sin(pi r) = cos(pi(1/2 - r)).
            let right = r.hi > 0.0;
            let (other_sin, other_cos) =
                quarter_wave(Self::of(0.5).plus(if right { r.negated() } else { r }));
            (
                if right {
                    other_cos
                } else {
                    other_cos.negated()
                },
                other_sin,
            )
        };
        if n % 2.0 == 0.0 {
            (sin, cos)
        } else {
            (sin.negated(), cos.negated())
        }
    }
}

/// `sin(pi r)` and `cos(pi r)` for |r| <= 1/4.
fn quarter_wave(r: Dd) -> (Dd, Dd) {
    let t = PI.times(r);
    let z = t.times(t);
    let terms = tables();
    (
        t.times(horner(&terms.sin, z, WAVE_TERMS)),
        horner(&terms.cos, z, WAVE_TERMS),
    )
}

/// The most halvings that keep a value near 1 inside the normal range.
const DEEPEST_NORMAL_HALVING: i64 = 1021;

/// Halve `value` exactly `count` times. Exact while the result stays normal.
fn halve_times(value: f64, count: i64) -> f64 {
    let mut out = value;
    let mut i = 0;
    while i < count {
        out /= 2.0;
        i += 1;
    }
    out
}

/// `value * 2^n` for `value` near 1.
///
/// Stepping one power at a time is exact — while the numbers stay normal. Below
/// 2^-1022 they are not: a subnormal has fewer bits than it started with, and
/// every further halving rounds again. Halving all the way down that way threw
/// away most of the answer — `exp(-730)` came back 9.22631e-318 against a true
/// 9.226315e-318, and `exp(-745)` came back 0 against 5e-324.
///
/// So a deep scaling is split: down to the edge of the normal range in exact
/// steps, then ONE multiplication by a small power of two — itself exact, being
/// no smaller than 2^-59 — which rounds once and only once.
pub fn scale_by_power_of_two(value: f64, n: i64) -> f64 {
    if n >= -DEEPEST_NORMAL_HALVING {
        let mut out = value;
        let mut k = n;
        while k > 0 {
            out *= 2.0;
            k -= 1;
        }
        return halve_times(out, -k);
    }
    let at_the_edge = halve_times(value, DEEPEST_NORMAL_HALVING);
    let remainder = halve_times(1.0, -(n + DEEPEST_NORMAL_HALVING));
    at_the_edge * remainder
}
