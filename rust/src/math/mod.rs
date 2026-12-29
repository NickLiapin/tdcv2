//! TdcMath — the transcendental functions, computed by TDC rather than by Rust.
//!
//! IEEE-754 pins down `+`, `-`, `*`, `/` and `sqrt`: each has exactly one legal
//! answer, so every language agrees. It says nothing about `sin`, `cos`, `exp`,
//! `log` or `powf` — every libm picks its own algorithm — and the difference is
//! real. Measured on one machine:
//!
//! ```text
//! tan(1)      Node 3ff8eb245cbee3a6   Python 3ff8eb245cbee3a5
//! cos(1000)   Node 3fe1ff026793f1bb   Python 3fe1ff026793f1bc
//! ```
//!
//! In `timeseries` that never shows, because every number is rounded to a
//! decimal string before it becomes output. An `if=` has no rounding step, so a
//! comparison turns that bit into a different row and a different file.
//!
//! **Nothing here may call a transcendental of the host.** No `f64::sin`, no
//! `f64::exp`, no `powf`. Only `+ - * /`, `f64::sqrt` (correctly rounded by the
//! standard, verified equal across the implementations), and the exact
//! operations `abs` and `trunc`.
//!
//! Every line mirrors `typescript/src/math/tdc-math.ts` in the same ORDER of
//! operations. That order is the contract: float addition is not associative,
//! so regrouping a sum would change the last bit and break the shared case that
//! compares them.

// Clippy offers std::f64::consts for several of these. They are the same
// doubles, and that is exactly why the literals stay: this file has to read
// line-for-line like its four siblings, none of which have a Rust std to point
// at. A constant that says 3.141592653589793 in five files is checkable by eye;
// one that says FRAC_PI_2 in one of them is not.
#![allow(clippy::approx_constant)]

mod double_double;
mod gamma_family;
mod quarter_turn;

use double_double::{scale_by_power_of_two, two_prod, two_sum, Dd};
use quarter_turn::reduce_by_quarter_turn;

// Γ and what is built on it live in a file of their own; the expression language
// finds every function here.
pub use gamma_family::{beta, digamma, gamma, lgamma, zeta};

pub const PI: f64 = 3.141592653589793;
pub const E: f64 = 2.718281828459045;

// ln 2, split so `k * LN2_HI` keeps the low bits a single constant would drop.
// The constant carries 21 zero low bits, so any k this reduction produces
// multiplies without rounding.
const LN2_HI: f64 = 0.693_147_180_369_123_8;
const LN2_LO: f64 = 1.908_214_929_270_587_7e-10;
const LN2: f64 = 0.693_147_180_559_945_3;

const PIO2: f64 = 1.570_796_326_794_896_6;

// pi/4 and 3pi/4 — the quadrant answers `atan2` returns.
const PIO4: f64 = 0.785_398_163_397_448_3;
const PI3O4: f64 = 2.356_194_490_192_345;

/// Taylor coefficients for `(sin(r) - r)/r^3` over `r^2`, ascending.
///
/// The count is set by the WORST point of the reduced interval, |r| = pi/4, not
/// by a typical one.
const SIN_COEFF: [f64; 8] = [
    -1.0 / 6.0,
    1.0 / 120.0,
    -1.0 / 5040.0,
    1.0 / 362_880.0,
    -1.0 / 39_916_800.0,
    1.0 / 6_227_020_800.0,
    -1.0 / 1_307_674_368_000.0,
    1.0 / 355_687_428_096_000.0,
];

/// Taylor coefficients for `(cos(r) - 1)/r^2` over `r^2`, ascending.
///
/// The last two are not optional: stopping at 1/14! is thirteen ulp out at
/// |r| = pi/4, and `sin` and `tan` both inherit that, since a quarter-turn
/// reduction routes half of all arguments through this series.
const COS_COEFF: [f64; 9] = [
    -1.0 / 2.0,
    1.0 / 24.0,
    -1.0 / 720.0,
    1.0 / 40320.0,
    -1.0 / 3_628_800.0,
    1.0 / 479_001_600.0,
    -1.0 / 87_178_291_200.0,
    1.0 / 20_922_789_888_000.0,
    -1.0 / 6_402_373_705_728_000.0,
];

/// Taylor coefficients for `e^r` over r, ascending: 1/n!.
///
/// Horner rather than a forward recurrence, which rounds twice per term and
/// carries the error forward: 4 ulp against 1 for the same number of terms.
const EXP_COEFF: [f64; 16] = [
    1.0,
    1.0,
    1.0 / 2.0,
    1.0 / 6.0,
    1.0 / 24.0,
    1.0 / 120.0,
    1.0 / 720.0,
    1.0 / 5040.0,
    1.0 / 40320.0,
    1.0 / 362_880.0,
    1.0 / 3_628_800.0,
    1.0 / 39_916_800.0,
    1.0 / 479_001_600.0,
    1.0 / 6_227_020_800.0,
    1.0 / 87_178_291_200.0,
    1.0 / 1_307_674_368_000.0,
];

/// Taylor coefficients for `atan(t)/t` over `t^2`, ascending.
///
/// Twenty-four, because the reduction halves the argument ONCE and no more.
/// Measured: one halving with this many terms lands at 2 ulp, two halvings with
/// sixteen at 3, three with twelve at 4. Series terms are cheaper than
/// reduction steps here, which is the opposite of the usual advice.
const ATAN_COEFF: [f64; 24] = [
    1.0,
    -1.0 / 3.0,
    1.0 / 5.0,
    -1.0 / 7.0,
    1.0 / 9.0,
    -1.0 / 11.0,
    1.0 / 13.0,
    -1.0 / 15.0,
    1.0 / 17.0,
    -1.0 / 19.0,
    1.0 / 21.0,
    -1.0 / 23.0,
    1.0 / 25.0,
    -1.0 / 27.0,
    1.0 / 29.0,
    -1.0 / 31.0,
    1.0 / 33.0,
    -1.0 / 35.0,
    1.0 / 37.0,
    -1.0 / 39.0,
    1.0 / 41.0,
    -1.0 / 43.0,
    1.0 / 45.0,
    -1.0 / 47.0,
];

/// Taylor coefficients for `sinh(x)/x` over `x^2`, ascending: 1/(2n+1)!.
const SINH_COEFF: [f64; 8] = [
    1.0,
    1.0 / 6.0,
    1.0 / 120.0,
    1.0 / 5040.0,
    1.0 / 362_880.0,
    1.0 / 39_916_800.0,
    1.0 / 6_227_020_800.0,
    1.0 / 1_307_674_368_000.0,
];

/// Taylor coefficients for `cosh(x)` over `x^2`, ascending: 1/(2n)!.
const COSH_COEFF: [f64; 8] = [
    1.0,
    1.0 / 2.0,
    1.0 / 24.0,
    1.0 / 720.0,
    1.0 / 40320.0,
    1.0 / 3_628_800.0,
    1.0 / 479_001_600.0,
    1.0 / 87_178_291_200.0,
];

const EXP_OVERFLOW: f64 = 709.782_712_893_384;
const EXP_UNDERFLOW: f64 = -745.133_219_101_941_1;

/// Taylor coefficients for `(e^x - 1)/x` over x, ascending: 1/(n+1)!.
const EXPM1_COEFF: [f64; 16] = [
    1.0,
    1.0 / 2.0,
    1.0 / 6.0,
    1.0 / 24.0,
    1.0 / 120.0,
    1.0 / 720.0,
    1.0 / 5040.0,
    1.0 / 40320.0,
    1.0 / 362_880.0,
    1.0 / 3_628_800.0,
    1.0 / 39_916_800.0,
    1.0 / 479_001_600.0,
    1.0 / 6_227_020_800.0,
    1.0 / 87_178_291_200.0,
    1.0 / 1_307_674_368_000.0,
    1.0 / 20_922_789_888_000.0,
];

/// Horner over z, ascending coefficients — the shape every series here uses.
fn horner(coeff: &[f64], z: f64) -> f64 {
    let mut total = 0.0f64;
    for i in (0..coeff.len()).rev() {
        total = total * z + coeff[i];
    }
    total
}

/// Delegated: IEEE-754 requires square root to be correctly rounded, so there
/// is one legal answer and every implementation must give it.
pub fn sqrt(x: f64) -> f64 {
    if x.is_nan() || x < 0.0 {
        return f64::NAN;
    }
    x.sqrt()
}

/// `exp(x)` — range-reduced to `2^k * e^r` with |r| <= ln2/2, then Taylor.
pub fn exp(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x > EXP_OVERFLOW {
        return f64::INFINITY;
    }
    if x < EXP_UNDERFLOW {
        return 0.0;
    }
    let k = (x / LN2 + if x >= 0.0 { 0.5 } else { -0.5 }).trunc();
    let r = x - k * LN2_HI - k * LN2_LO;
    scale_by_power_of_two(horner(&EXP_COEFF, r), k as i64)
}

/// `log(x)` — `x = m * 2^e` by exact halving, then `2*atanh((m-1)/(m+1))`.
pub fn log(x: f64) -> f64 {
    if x.is_nan() || x < 0.0 {
        return f64::NAN;
    }
    if x == 0.0 {
        return f64::NEG_INFINITY;
    }
    if x == f64::INFINITY {
        return f64::INFINITY;
    }
    let mut m = x;
    let mut e = 0.0f64;
    while m >= 1.414_213_562_373_095_1 {
        m /= 2.0;
        e += 1.0;
    }
    while m < 0.707_106_781_186_547_6 {
        m *= 2.0;
        e -= 1.0;
    }
    let s = (m - 1.0) / (m + 1.0);
    2.0 * s * atanh_series(s * s, 25) + e * LN2_HI + e * LN2_LO
}

/// The series for `atanh(s)/s` over s^2, shared by `log` and `log1p`.
///
/// The two callers reduce to different intervals, so each names how far to go:
/// `log` halves its argument until |s| <= 0.1716 and thirteen terms suffice,
/// while `log1p` cannot halve — it must not form `1 + x` at all — and reaches
/// |s| <= 1/3, where thirteen terms are 63 ulp out and twenty are 2.
fn atanh_series(s2: f64, highest_odd_power: i32) -> f64 {
    let mut total = 0.0f64;
    let mut i = highest_odd_power;
    while i >= 1 {
        total = total * s2 + 1.0 / f64::from(i);
        i -= 2;
    }
    total
}

/// The largest k for which 10^k and 10^-k are both exactly doubles.
///
/// Past 10^22 a power of ten is no longer representable — 10^23 is not a double
/// — so beyond here "exact" has nothing to mean.
const EXACT_POWER_OF_TEN: f64 = 22.0;

/// `log10(x)`.
///
/// A power of ten is the argument someone passes to `log10`, and `log(x)/ln10`
/// gets it wrong: it returned 2.9999999999999996 for 1000. There is no exponent
/// to separate here the way `log2` separates a power of two — a double is
/// binary — so the whole answer is checked instead: if raising ten back to it
/// returns the argument unchanged, it was exact.
pub fn log10(x: f64) -> f64 {
    let r = log(x) / 2.302_585_092_994_046;
    let whole = if r >= 0.0 {
        (r + 0.5).floor()
    } else {
        (r - 0.5).ceil()
    };
    if whole.abs() <= EXACT_POWER_OF_TEN {
        // A NEGATIVE power has to be built from the positive one and inverted.
        // `pow(10, -2)` squares 1/10, and a tenth is not exact in binary, so the
        // square misses 0.01; `1 / pow(10, 2)` is one rounding of an exact 100.
        let p = if whole >= 0.0 {
            repeated_squaring(10.0, whole as i64)
        } else {
            1.0 / repeated_squaring(10.0, -whole as i64)
        };
        if p == x {
            return whole;
        }
    }
    r
}

fn sin_core(r: f64) -> f64 {
    let z = r * r;
    r + r * z * horner(&SIN_COEFF, z)
}

fn cos_core(r: f64) -> f64 {
    let z = r * r;
    1.0 + z * horner(&COS_COEFF, z)
}

pub fn sin(x: f64) -> f64 {
    if x.is_nan() || x.is_infinite() {
        return f64::NAN;
    }
    let (quadrant, remainder) = reduce_by_quarter_turn(x);
    match quadrant {
        0 => sin_core(remainder),
        1 => cos_core(remainder),
        2 => -sin_core(remainder),
        _ => -cos_core(remainder),
    }
}

pub fn cos(x: f64) -> f64 {
    if x.is_nan() || x.is_infinite() {
        return f64::NAN;
    }
    let (quadrant, remainder) = reduce_by_quarter_turn(x);
    match quadrant {
        0 => cos_core(remainder),
        1 => -sin_core(remainder),
        2 => -cos_core(remainder),
        _ => sin_core(remainder),
    }
}

/// One reduction shared by both halves, so numerator and denominator can never
/// come from different quadrants.
pub fn tan(x: f64) -> f64 {
    if x.is_nan() || x.is_infinite() {
        return f64::NAN;
    }
    let (quadrant, remainder) = reduce_by_quarter_turn(x);
    let s = sin_core(remainder);
    let c = cos_core(remainder);
    if quadrant % 2 == 0 {
        s / c
    } else {
        -c / s
    }
}

/// Whole-number power by squaring: exact for as long as the results fit a double.
fn repeated_squaring(base: f64, exponent: i64) -> f64 {
    let mut result = 1.0f64;
    let mut b = base;
    let mut n = exponent;
    while n > 0 {
        if n % 2 == 1 {
            result *= b;
        }
        b *= b;
        n /= 2;
    }
    result
}

/// The whole exponents where multiplying out costs under three ulp.
const MULTIPLIED_OUT: f64 = 3.0;

/// Past these the answer is larger, or smaller, than every double.
const POW_OVERFLOW: f64 = 750.0;
const POW_UNDERFLOW: f64 = -760.0;

/// `pow(x, y)`.
///
/// A square, a cube and a square root are what configs write, and they are done
/// directly: at most five roundings, and no logarithm to pay for.
///
/// Everything else is `exp(y * log x)` with the logarithm and the product
/// carried in two doubles. In one, `exp` turns the ABSOLUTE error of its argument
/// into a RELATIVE error of its answer, so the drift grew with |y * log x| — 457
/// ulp at 400 — and squaring repeatedly was no way out, because each squaring
/// doubles the error it is handed. Carried wide, the answer is the true one
/// rounded once, and so a whole answer comes out whole.
pub fn pow(x: f64, y: f64) -> f64 {
    if y.is_nan() {
        return f64::NAN;
    }
    if y == 0.0 {
        return 1.0;
    }
    if x.is_nan() {
        return f64::NAN;
    }
    let whole_exponent = y.is_finite() && y == y.trunc();
    if whole_exponent && y.abs() <= MULTIPLIED_OUT {
        return repeated_squaring(if y < 0.0 { 1.0 / x } else { x }, y.abs() as i64);
    }
    // A negative base with a fractional exponent has no real answer, and saying
    // so is better than returning whatever the general route would produce.
    if x < 0.0 && !whole_exponent {
        return f64::NAN;
    }
    if x == 0.0 {
        return if y > 0.0 { 0.0 } else { f64::INFINITY };
    }
    if y == 0.5 {
        return x.sqrt();
    }
    if y == -0.5 {
        return 1.0 / x.sqrt();
    }
    let a = x.abs();
    let sign = if x < 0.0 && y % 2.0 != 0.0 { -1.0 } else { 1.0 };
    if a == 1.0 {
        return sign;
    }
    // One double is enough to see that there is nothing to compute, and it is
    // what answers for an infinite x or y.
    let size = y * log(a);
    if size > POW_OVERFLOW {
        return sign * f64::INFINITY;
    }
    if size < POW_UNDERFLOW {
        return 0.0;
    }
    let e = Dd::of(y).times(Dd::of(a).ln(double_double::LN_BRISK)).exp();
    sign * e.m.to_double(e.k)
}

// ── The second wave: inverses and hyperbolics ────────────────────────────────
//
// Same rule as everything above: `+ - * /`, `f64::sqrt`, and the functions this
// module already built. Nothing here calls a transcendental of the host.

/// Half-angle for the arctangent: `atan(t) = 2*atan(h(t))`. Built from sqrt alone.
fn atan_half(t: f64) -> f64 {
    t / (1.0 + (1.0 + t * t).sqrt())
}

/// `atan` on [0, 1], halved once so the series runs on |t| <= 0.4143.
fn atan_core(t: f64) -> f64 {
    let h = atan_half(t);
    2.0 * (h * horner(&ATAN_COEFF, h * h))
}

/// `atan(x)` — the arctangent, in radians, over the whole real line.
pub fn atan(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x == f64::INFINITY {
        return PIO2;
    }
    if x == f64::NEG_INFINITY {
        return -PIO2;
    }
    let sign = if x < 0.0 { -1.0 } else { 1.0 };
    let a = x.abs();
    let r = if a > 1.0 {
        PIO2 - atan_core(1.0 / a)
    } else {
        atan_core(a)
    };
    sign * r
}

/// `atan2(y, x)` — the angle of the point (x, y), in radians, over (-pi, pi].
///
/// The quadrant cannot be recovered from `y/x` alone: the ratio is the same in
/// opposite quadrants, which is the whole reason this exists separately.
pub fn atan2(y: f64, x: f64) -> f64 {
    if y.is_nan() || x.is_nan() {
        return f64::NAN;
    }
    if y.is_infinite() && x.is_infinite() {
        let magnitude = if x > 0.0 { PIO4 } else { PI3O4 };
        return if y > 0.0 { magnitude } else { -magnitude };
    }
    if y.is_infinite() {
        return if y > 0.0 { PIO2 } else { -PIO2 };
    }
    if x.is_infinite() {
        if x > 0.0 {
            return 0.0;
        }
        return if y < 0.0 { -PI } else { PI };
    }
    if x == 0.0 && y == 0.0 {
        return 0.0;
    }
    if x == 0.0 {
        return if y > 0.0 { PIO2 } else { -PIO2 };
    }
    if y == 0.0 {
        return if x > 0.0 { 0.0 } else { PI };
    }
    let r = atan(y / x);
    if x > 0.0 {
        return r;
    }
    if y > 0.0 {
        r + PI
    } else {
        r - PI
    }
}

/// `asin` on [0, 0.5], where `1 - a*a` keeps every bit it started with.
fn asin_small(a: f64) -> f64 {
    atan(a / (1.0 - a * a).sqrt())
}

/// `asin(x)` — the arcsine, in radians, over [-1, 1].
///
/// Past a half the direct route would compute `1 - a*a` with a and 1 nearly
/// equal, and lose most of its digits before `sqrt` ever saw them. The
/// half-angle identity moves the subtraction to `1 - a`, exact in that range.
pub fn asin(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    let sign = if x < 0.0 { -1.0 } else { 1.0 };
    let a = x.abs();
    if a > 1.0 {
        return f64::NAN;
    }
    if a == 1.0 {
        return sign * PIO2;
    }
    if a <= 0.5 {
        return sign * asin_small(a);
    }
    sign * (PIO2 - 2.0 * asin_small(((1.0 - a) / 2.0).sqrt()))
}

/// `acos(x)` — the arccosine, in radians, over [-1, 1].
///
/// Not `pi/2 - asin(x)` everywhere: near x = 1 the answer approaches zero, and
/// that subtraction would compute it as the difference of two numbers that are
/// nearly pi/2, throwing away every digit that matters.
pub fn acos(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x > 1.0 || x < -1.0 {
        return f64::NAN;
    }
    if x == 1.0 {
        return 0.0;
    }
    if x == -1.0 {
        return PI;
    }
    if x >= 0.5 {
        return 2.0 * asin_small(((1.0 - x) / 2.0).sqrt());
    }
    if x <= -0.5 {
        return PI - 2.0 * asin_small(((1.0 + x) / 2.0).sqrt());
    }
    PIO2 - asin_small(x.abs()) * if x < 0.0 { -1.0 } else { 1.0 }
}

/// `e^a / 2` for an a whose exponential overflows; a/2 is exact.
fn half_exp_large(a: f64) -> f64 {
    let half = exp(a / 2.0);
    half / 2.0 * half
}

/// `sinh(x)` — below a half the exponential route would cancel the answer away.
pub fn sinh(x: f64) -> f64 {
    if x.is_nan() || x.is_infinite() {
        return x;
    }
    let a = x.abs();
    if a < 0.5 {
        return x * horner(&SINH_COEFF, x * x);
    }
    let sign = if x < 0.0 { -1.0 } else { 1.0 };
    // Past this point e^x overflows but sinh(x) still fits, so it is built from
    // two halves. Folding the half into the exponent instead, as a - ln 2, rounded
    // the argument and cost 494 ulp.
    if a > 709.0 {
        return sign * half_exp_large(a);
    }
    let t = exp(a);
    sign * (t - 1.0 / t) / 2.0
}

/// `cosh(x)` — a sum rather than a difference, so nothing cancels.
pub fn cosh(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x.is_infinite() {
        return f64::INFINITY;
    }
    let a = x.abs();
    if a < 0.5 {
        return horner(&COSH_COEFF, x * x);
    }
    if a > 709.0 {
        return half_exp_large(a);
    }
    let t = exp(a);
    (t + 1.0 / t) / 2.0
}

/// `tanh(x)` — past 20 the true value is within 1e-17 of 1, closer than the
/// next double, so the answer is 1 and computing e^40 to find that is waste.
pub fn tanh(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    let sign = if x < 0.0 { -1.0 } else { 1.0 };
    if x.is_infinite() {
        return sign;
    }
    let a = x.abs();
    if a > 20.0 {
        return sign;
    }
    if a < 0.5 {
        let z = x * x;
        return x * horner(&SINH_COEFF, z) / horner(&COSH_COEFF, z);
    }
    let u = exp(2.0 * a);
    sign * (u - 1.0) / (u + 1.0)
}

/// `cbrt(x)` — the cube root, defined for negatives too.
///
/// `pow(x, 1/3)` is not the same function: one third is not a double, and a
/// negative base with a fractional exponent has no real answer at all. So this
/// is its own function, reduced by powers of eight — exact, being powers of two
/// — and then refined by Newton's method.
pub fn cbrt(x: f64) -> f64 {
    if x.is_nan() || x.is_infinite() || x == 0.0 {
        return x;
    }
    let sign = if x < 0.0 { -1.0 } else { 1.0 };
    let mut a = x.abs();
    let mut e = 0i64;
    while a >= 8.0 {
        a /= 8.0;
        e += 1;
    }
    while a < 1.0 {
        a *= 8.0;
        e -= 1;
    }
    // A straight line through the ends of [1, 8): within 11% everywhere, which
    // six Newton passes take past the last bit.
    let mut y = 1.0 + (a - 1.0) / 7.0;
    for _ in 0..6 {
        y = (2.0 * y + a / (y * y)) / 3.0;
    }
    sign * scale_by_power_of_two(y, e)
}

// ── The third wave: the shapes that exist to avoid cancellation ──────────────
//
// `expm1` and `log1p` are not conveniences. Near zero, `exp(x) - 1` and
// `log(1 + x)` each throw away most of their answer to a subtraction or to a
// rounding that happens before the function is even called — and these two are
// what the inverse hyperbolics are built from, which is why they come first.

/// `expm1(x)` — e^x - 1, computed so that small x keeps its digits.
///
/// `exp(0.0000001) - 1` in plain arithmetic is a subtraction of two numbers
/// that agree to seven places, and most of the answer dies in it. The series
/// has no subtraction to lose anything to.
pub fn expm1(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x.abs() < 0.5 {
        return x * horner(&EXPM1_COEFF, x);
    }
    exp(x) - 1.0
}

/// `log1p(x)` — log(1 + x), computed so that small x keeps its digits.
///
/// The loss here happens before the logarithm is reached: `1 + 1e-20` IS 1 as a
/// double, so `log(1 + x)` returns zero for every x under 1e-16. Reducing
/// instead to `2*atanh(x/(2+x))` never forms `1 + x` at all.
pub fn log1p(x: f64) -> f64 {
    if x.is_nan() || x < -1.0 {
        return f64::NAN;
    }
    if x == -1.0 {
        return f64::NEG_INFINITY;
    }
    if x == f64::INFINITY {
        return f64::INFINITY;
    }
    // Past a half, `1 + x` has nothing left to lose and the direct route is
    // both shorter and better conditioned.
    if x.abs() >= 0.5 {
        return log(1.0 + x);
    }
    let s = x / (2.0 + x);
    2.0 * s * atanh_series(s * s, 39)
}

/// `log2(x)`.
///
/// Not `log(x) / ln2`: that would make `log2(8)` come out 2.9999999999999996,
/// and a power of two is precisely the argument someone passes to `log2`. The
/// exponent is separated first.
pub fn log2(x: f64) -> f64 {
    if x.is_nan() || x < 0.0 {
        return f64::NAN;
    }
    if x == 0.0 {
        return f64::NEG_INFINITY;
    }
    if x == f64::INFINITY {
        return f64::INFINITY;
    }
    let mut m = x;
    let mut e = 0.0f64;
    while m >= 1.414_213_562_373_095_1 {
        m /= 2.0;
        e += 1.0;
    }
    while m < 0.707_106_781_186_547_6 {
        m *= 2.0;
        e -= 1.0;
    }
    if m == 1.0 {
        return e;
    }
    e + log(m) / LN2
}

/// `hypot(x, y)` — the length of the vector, without an intermediate that
/// overflows.
///
/// `sqrt(x*x + y*y)` is the definition and the wrong implementation: for
/// x = 1e200 the square overflows to infinity and the answer comes back
/// infinite, though it is perfectly representable. Factoring the larger side
/// out first keeps every intermediate near 1.
pub fn hypot(x: f64, y: f64) -> f64 {
    // An infinite side wins even against a NaN on the other, which is what
    // IEEE-754 recommends: the length is infinite whatever the other side is.
    if x.is_infinite() || y.is_infinite() {
        return f64::INFINITY;
    }
    if x.is_nan() || y.is_nan() {
        return f64::NAN;
    }
    let mut a = x.abs();
    let mut b = y.abs();
    if a < b {
        std::mem::swap(&mut a, &mut b);
    }
    if a == 0.0 {
        return 0.0;
    }
    let ratio = b / a;
    a * (1.0 + ratio * ratio).sqrt()
}

/// `sign(x)` — -1, 0 or 1. Exact: there is nothing here to round.
pub fn sign(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x > 0.0 {
        return 1.0;
    }
    if x < 0.0 {
        return -1.0;
    }
    0.0
}

/// `asinh(x)` — the inverse hyperbolic sine, over the whole real line.
///
/// `log(x + sqrt(x*x + 1))` is the textbook form and cancels for small x.
/// Rewriting the argument as `x + x*x/(1 + sqrt(1 + x*x))` leaves `log1p` a
/// number near x rather than a number near 1, and nothing cancels.
pub fn asinh(x: f64) -> f64 {
    if x.is_nan() || x.is_infinite() {
        return x;
    }
    let sign_of = if x < 0.0 { -1.0 } else { 1.0 };
    let a = x.abs();
    // Past this, a*a would overflow while asinh(a) is still a small number; up
    // there sqrt(1 + a*a) is a to every bit, so the answer is log(2a).
    if a > 1e150 {
        return sign_of * (log(a) + LN2);
    }
    sign_of * log1p(a + (a * a) / (1.0 + (1.0 + a * a).sqrt()))
}

/// `acosh(x)` — the inverse hyperbolic cosine, defined for x >= 1.
///
/// Written around `t = x - 1`, which is exact for the x near 1 where the answer
/// approaches zero and the textbook form loses it.
pub fn acosh(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x < 1.0 {
        return f64::NAN;
    }
    if x == 1.0 {
        return 0.0;
    }
    if x == f64::INFINITY {
        return f64::INFINITY;
    }
    if x > 1e150 {
        return log(x) + LN2;
    }
    let t = x - 1.0;
    log1p(t + (2.0 * t + t * t).sqrt())
}

/// `atanh(x)` — the inverse hyperbolic tangent, over (-1, 1).
///
/// `0.5*log((1+x)/(1-x))` forms a ratio near 1 for small x and loses it. The
/// same ratio written as `1 + 2x/(1-x)` hands `log1p` the small part directly.
pub fn atanh(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x > 1.0 || x < -1.0 {
        return f64::NAN;
    }
    if x == 1.0 {
        return f64::INFINITY;
    }
    if x == -1.0 {
        return f64::NEG_INFINITY;
    }
    // The identity is only well-conditioned on the positive side. Fed
    // x = -0.999999 directly it hands `log1p` an argument of -0.9999995, which
    // is the very cancellation `log1p` exists to avoid — and the answer came
    // back 37618 ulp wrong. Folding to |x| first keeps that argument positive.
    let sign_of = if x < 0.0 { -1.0 } else { 1.0 };
    let a = x.abs();
    sign_of * 0.5 * log1p((2.0 * a) / (1.0 - a))
}

// ── The fourth wave: statistics ──────────────────────────────────────────────
//
// `erf`, `erfc` and the bell `gauss`. Γ and what is built on it live in
// `gamma_family`.

const TWO_OVER_SQRT_PI: f64 = 1.128_379_167_095_512_6;
const TWO_OVER_SQRT_PI_WIDE: Dd = Dd::new(1.1283791670955126, 1.533545961316588e-17);
const ONE_OVER_SQRT_PI: f64 = 0.564_189_583_547_756_3;

/// 2^27 + 1 — Dekker's splitting constant.
const SPLIT: f64 = 134_217_729.0;

/// ±n!(2n+1): `erf(x)*sqrt(pi)/2` is x times the sum of `x^2n` over these.
const ERF_DENOMINATOR: [f64; 18] = [
    1.0,
    -3.0,
    10.0,
    -42.0,
    216.0,
    -1320.0,
    9360.0,
    -75600.0,
    685_440.0,
    -6_894_720.0,
    76_204_800.0,
    -918_086_400.0,
    11_975_040_000.0,
    -168_129_561_600.0,
    2_528_170_444_800.0,
    -40_537_905_408_000.0,
    690_452_066_304_000.0,
    -12_449_059_983_360_000.0,
];

/// The first six coefficients are carried to thirty-two digits, for `1 - erf`.
const ERF_WIDE: usize = 6;

struct ErfCoefficients {
    plain: [f64; ERF_DENOMINATOR.len()],
    wide: [Dd; ERF_DENOMINATOR.len()],
}

fn erf_coefficients() -> &'static ErfCoefficients {
    static TABLE: std::sync::OnceLock<ErfCoefficients> = std::sync::OnceLock::new();
    TABLE.get_or_init(|| {
        let plain = ERF_DENOMINATOR.map(|d| 1.0 / d);
        let mut wide = plain.map(Dd::of);
        for (c, d) in wide.iter_mut().zip(ERF_DENOMINATOR).take(ERF_WIDE) {
            *c = double_double::ONE.over(Dd::of(d));
        }
        ErfCoefficients { plain, wide }
    })
}

/// How deep the continued fraction for `erfc` runs.
const ERFC_DEPTH: i32 = 160;

/// `e^(-(x + dx)^2)`, computed so the rounding of the square never reaches the
/// exponent. `dx` is what x lost when it was rounded, or zero.
///
/// This is the whole accuracy story for `erfc` and `gauss`. Squaring x rounds by
/// about x^2 · 2^-53; `exp` then turns that ABSOLUTE error in its argument into a
/// RELATIVE error in its answer, so at x = 23 the result drifts by about
/// 6e-14 — four hundred ulp. The high part keeps 26 significant bits, so its
/// square needs 52 and is exact.
fn exp_neg_square(x: f64, dx: f64) -> f64 {
    // A number near the end of the range cannot be split: the product overflows. Its square is
    // past everything `exp` can answer, so it needs no splitting either.
    if x.is_nan() || x.abs() >= BELL_ENDS {
        return exp(-(x * x));
    }
    let s = SPLIT * x;
    let hi = s - (s - x);
    let lo = x - hi;
    exp(-hi * hi) * (1.0 + expm1(-(2.0 * hi * lo + lo * lo + 2.0 * x * dx)))
}

/// Past this `e^(-t*t)` is below the smallest double.
const BELL_ENDS: f64 = 28.0;

/// `gauss(x, c, w)` = `e^(-((x - c)/w)^2)` — the bell centred on c.
///
/// The exponential multiplies the relative error of (x - c)/w by twice its
/// square, so what the subtraction and the division rounded away is carried
/// along rather than dropped: seven widths out it would cost a hundred ulp.
pub fn gauss(x: f64, c: f64, w: f64) -> f64 {
    let d = two_sum(x, -c);
    let t = d.hi / w;
    if t.is_nan() || t.abs() >= BELL_ENDS {
        return exp(-(t * t));
    }
    let p = two_prod(t, w);
    let dt = (d.hi - p.hi - p.lo + d.lo) / w;
    // A width too large to split has a quotient too small to matter.
    exp_neg_square(t, if dt.abs() < 1.0 { dt } else { 0.0 })
}

/// `erf` on [0, 1] — no exponential involved, so nothing amplifies.
fn erf_small(x: f64) -> f64 {
    TWO_OVER_SQRT_PI * x * horner(&erf_coefficients().plain, x * x)
}

/// `1 - erf(x)` on [0, 1].
///
/// At x = 1 erf is 0.84 and what is left is 0.16, so the subtraction multiplies
/// the error of `erf` by ten. Carried in two doubles it has none to multiply.
fn erfc_small(x: f64) -> f64 {
    let series = double_double::horner(&erf_coefficients().wide, two_prod(x, x), ERF_WIDE);
    let erf = TWO_OVER_SQRT_PI_WIDE.times(Dd::of(x)).times(series);
    double_double::ONE.plus(erf.negated()).hi
}

/// `erfc` for x > 1, by continued fraction.
///
/// A FIXED number of levels rather than a convergence test is one less thing for
/// five implementations to agree about. It starts from the value the fraction
/// settles towards, f = k/2 / (x + f) solved for f, instead of from zero: at the
/// slowest point, just above x = 1, two hundred levels from zero still left five
/// ulp.
fn erfc_large(x: f64) -> f64 {
    let mut f = ((x * x + 2.0 * f64::from(ERFC_DEPTH)).sqrt() - x) / 2.0;
    let mut k = ERFC_DEPTH;
    while k >= 1 {
        f = f64::from(k) / 2.0 / (x + f);
        k -= 1;
    }
    ONE_OVER_SQRT_PI * exp_neg_square(x, 0.0) / (x + f)
}

/// `erf(x)` — the error function.
///
/// Below 1 the series is used directly; above it, `1 - erfc(x)`, because there
/// erfc is the small quantity and the subtraction costs nothing.
pub fn erf(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    let sign_of = if x < 0.0 { -1.0 } else { 1.0 };
    let a = x.abs();
    if a.is_infinite() {
        return sign_of;
    }
    if a <= 1.0 {
        return sign_of * erf_small(a);
    }
    sign_of * (1.0 - erfc_large(a))
}

/// `erfc(x)` — the complement, 1 − erf(x), and not computed that way past 1.
///
/// At x = 5 the true value is 1.5e-12, and `1 - erf(x)` keeps only six of its
/// twelve digits; by x = 6 erf has rounded to 1 and the answer is gone entirely.
pub fn erfc(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x == f64::INFINITY {
        return 0.0;
    }
    if x == f64::NEG_INFINITY {
        return 2.0;
    }
    if x < 0.0 {
        return 2.0 - erfc(-x);
    }
    if x <= 1.0 {
        return erfc_small(x);
    }
    erfc_large(x)
}

// ── The fifth wave: two conversions ──────────────────────────────────────────

const DEGREES_PER_RADIAN: f64 = 57.295_779_513_082_32;
const RADIANS_PER_DEGREE: f64 = 0.017_453_292_519_943_295;

/// `degrees(x)` — one multiplication, so all five agree trivially.
///
/// It exists because every circular function here takes radians and says so; a
/// config holding an angle in degrees needs somewhere to put the conversion.
pub fn degrees(x: f64) -> f64 {
    x * DEGREES_PER_RADIAN
}

/// `radians(x)` — the other direction, same single rounding.
pub fn radians(x: f64) -> f64 {
    x * RADIANS_PER_DEGREE
}
