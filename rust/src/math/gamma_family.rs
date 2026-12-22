//! Γ and the functions built around it: `gamma`, `lgamma`, `digamma`, `beta` and
//! `zeta`.
//!
//! All five are differences of large things. Γ ends in an exponential, which
//! turns the absolute error of a logarithm into a relative error of the answer;
//! log Γ and ψ cross zero, where nothing is left of the terms but their rounding;
//! and left of the origin a reflection multiplies something close to zero by
//! something close to infinity. In single doubles that cost ten digits of
//! `beta(871431, 0.0000073)`, all of them in `zeta(1e-16)`, and three in
//! `gamma(-142.1)`. The arithmetic of `double_double` puts the loss below the
//! digits a double can hold, so each of these lands within 2 ulp of the true
//! value.
//!
//! The one exception: between two negative whole numbers `lgamma` and `digamma`
//! cross zero at points that are not doubles. For the few doubles closest to
//! such a point the answer is smaller than 1e-13 and what holds is the absolute
//! error, below 1e-28.
//!
//! Every line mirrors `typescript/src/math/gamma-family.ts` in the same ORDER of
//! operations.

use std::sync::OnceLock;

use super::double_double::{horner as wide_horner, two_sum, Dd, LN_BRISK, LN_FULL, ONE, PI, ZERO};

const LN_SQRT_2PI: Dd = Dd::new(0.9189385332046728, -3.8782941580672414e-17);
const LN_2PI: Dd = Dd::new(1.8378770664093456, -7.756588316134483e-17);

/// Below this an argument only ever contributes its reciprocal or its logarithm.
const NEXT_TO_ZERO: f64 = 1e-20;

/// Above this only the leading term of Stirling's series is left.
const FAR_OUT: f64 = 1e17;

/// Where Stirling's series is good to thirty digits; smaller arguments are
/// lifted here.
const LIFT_TO: f64 = 20.0;

/// Where the direct sum for ζ stops and Euler–Maclaurin takes over.
const ZETA_TERMS: usize = 12;

struct Tables {
    /// B2k/(2k(2k-1)) — Stirling's series for log Γ, over 1/x^2.
    stirling: [Dd; 14],
    /// -B2k/(2k) — its derivative, for ψ.
    psi: [Dd; 14],
    /// ln(1 + q)/q over q.
    ln1p: [Dd; 5],
    /// ln 2 … ln 12, from place 2 on.
    ln_of: [Dd; ZETA_TERMS + 1],
}

fn ratio((top, bottom): (f64, f64)) -> Dd {
    Dd::of(top).over(Dd::of(bottom))
}

fn tables() -> &'static Tables {
    static TABLES: OnceLock<Tables> = OnceLock::new();
    TABLES.get_or_init(|| {
        let mut ln_of = [ZERO; ZETA_TERMS + 1];
        for (n, out) in ln_of.iter_mut().enumerate().skip(2) {
            *out = Dd::of(n as f64).ln(LN_FULL);
        }
        Tables {
            stirling: [
                (1.0, 12.0),
                (-1.0, 360.0),
                (1.0, 1260.0),
                (-1.0, 1680.0),
                (1.0, 1188.0),
                (-691.0, 360360.0),
                (1.0, 156.0),
                (-3617.0, 122400.0),
                (43867.0, 244188.0),
                (-174611.0, 125400.0),
                (77683.0, 5796.0),
                (-236364091.0, 1506960.0),
                (657931.0, 300.0),
                (-3392780147.0, 93960.0),
            ]
            .map(ratio),
            psi: [
                (-1.0, 12.0),
                (1.0, 120.0),
                (-1.0, 252.0),
                (1.0, 240.0),
                (-1.0, 132.0),
                (691.0, 32760.0),
                (-1.0, 12.0),
                (3617.0, 8160.0),
                (-43867.0, 14364.0),
                (174611.0, 6600.0),
                (-77683.0, 276.0),
                (236364091.0, 65520.0),
                (-657931.0, 12.0),
                (3392780147.0, 3480.0),
            ]
            .map(ratio),
            ln1p: [(1.0, 1.0), (-1.0, 2.0), (1.0, 3.0), (-1.0, 4.0), (1.0, 5.0)].map(ratio),
            ln_of,
        }
    })
}

/// log Γ(1+d)/d and log Γ(2+d)/d over d, for |d| <= 2^-10.
///
/// log Γ is zero at 1 and at 2. Any route that sums terms of size 1 has nothing
/// left there but their rounding; expanded about the zero itself, the answer is
/// d times a number that is nowhere near zero.
const LGAMMA_AT_1: [f64; 6] = [
    -0.5772156649015329,
    0.8224670334241132,
    -0.40068563438653143,
    0.27058080842778454,
    -0.20738555102867398,
    0.1695571769974082,
];
const LGAMMA_AT_2: [f64; 6] = [
    0.42278433509846713,
    0.3224670334241132,
    -0.0673523010531981,
    0.020580808427784546,
    -0.007385551028673986,
    0.0028905103307415234,
];

/// The positive zero of ψ in two pieces, and ψ(zero + d)/d over d.
const PSI_ZERO: f64 = 1.4616321449683622;
const PSI_ZERO_LOW: f64 = 9.549995429965697e-17;
const PSI_AT_ZERO: [f64; 6] = [
    0.9676722454476212,
    -0.4427631689835921,
    0.258499760955651,
    -0.16394270544240652,
    0.10782405069126237,
    -0.07219956125645471,
];

const NEAR_A_ZERO: f64 = 1.0 / 1024.0;

fn horner(coeff: &[f64], z: f64) -> f64 {
    let mut sum = 0.0f64;
    for c in coeff.iter().rev() {
        sum = sum * z + c;
    }
    sum
}

/// Stirling's correction to log Γ(y), for y >= 20.
fn stirling_tail(y: Dd) -> Dd {
    let series = &tables().stirling;
    let f = ONE.over(y);
    f.times(wide_horner(series, f.times(f), series.len()))
}

/// Γ(y) = e^log / over, for y above zero.
struct GammaParts {
    log: Dd,
    over: Dd,
}

/// Γ for y > 0, left as a logarithm and a divisor.
///
/// A small argument is lifted by Γ(y) = Γ(y+1)/y until Stirling's series is
/// good, and the product of what it was divided by stays outside the logarithm:
/// Γ itself then never pays for taking its logarithm and undoing it.
fn gamma_parts(y: Dd) -> GammaParts {
    let mut at = y;
    let mut over = ONE;
    while at.hi < LIFT_TO {
        over = over.times(at);
        at = at.plus(ONE);
    }
    let lead = at.plus(Dd::of(-0.5)).times(at.ln(LN_FULL));
    GammaParts {
        log: lead
            .plus(at.negated())
            .plus(LN_SQRT_2PI)
            .plus(stirling_tail(at)),
        over,
    }
}

/// log Γ(y) for y > 0, away from its zeros.
fn ln_gamma(y: Dd) -> Dd {
    let GammaParts { log, over } = gamma_parts(y);
    if over.hi == 1.0 {
        log
    } else {
        log.plus(over.ln(LN_FULL).negated())
    }
}

/// Is x one of 0, -1, -2, …, where Γ has a pole?
fn is_pole(x: f64) -> bool {
    x <= 0.0 && x == x.trunc()
}

/// `lgamma(x)` — the natural logarithm of |Γ(x)|. Both of its positive zeros
/// come out exactly zero, and what is next to them keeps its digits.
pub fn lgamma(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x.is_infinite() || is_pole(x) {
        return f64::INFINITY;
    }
    if x.abs() < NEXT_TO_ZERO {
        return -Dd::of(x.abs()).ln(LN_BRISK).hi;
    }
    if x == 1.0 {
        return 0.0; // the series would give it a minus sign
    }
    if (x - 1.0).abs() <= NEAR_A_ZERO {
        return (x - 1.0) * horner(&LGAMMA_AT_1, x - 1.0);
    }
    if (x - 2.0).abs() <= NEAR_A_ZERO {
        return (x - 2.0) * horner(&LGAMMA_AT_2, x - 2.0);
    }
    if x > FAR_OUT {
        return x * Dd::of(x).ln(LN_BRISK).plus(Dd::of(-1.0)).hi;
    }
    if x >= 0.5 {
        return ln_gamma(Dd::of(x)).hi;
    }
    let (sin, _) = Dd::of(x).sin_cos_pi();
    let reflected = PI
        .over(if sin.hi < 0.0 { sin.negated() } else { sin })
        .ln(LN_FULL);
    reflected.plus(ln_gamma(two_sum(1.0, -x)).negated()).hi
}

/// `gamma(x)` — the factorial extended to the reals.
///
/// A whole number up to 23 is multiplied out, which is exact and quicker; the
/// general route lands on the same doubles.
pub fn gamma(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x == f64::INFINITY {
        return f64::INFINITY;
    }
    if x == f64::NEG_INFINITY || is_pole(x) {
        return f64::NAN;
    }
    if x.abs() < NEXT_TO_ZERO {
        return 1.0 / x;
    }
    // Past these ends the answer is larger than any double, or smaller than any.
    if x > 172.0 {
        return f64::INFINITY;
    }
    if x < -190.0 {
        return 0.0;
    }
    if x == x.trunc() && x <= 23.0 {
        let mut result = 1.0f64;
        let mut k = 2.0f64;
        while k < x {
            result *= k;
            k += 1.0;
        }
        return result;
    }
    if x >= 0.5 {
        let GammaParts { log, over } = gamma_parts(Dd::of(x));
        let e = log.exp();
        return e.m.over(over).to_double(e.k);
    }
    let GammaParts { log, over } = gamma_parts(two_sum(1.0, -x));
    let e = log.negated().exp();
    let (sin, _) = Dd::of(x).sin_cos_pi();
    PI.times(over).over(sin).times(e.m).to_double(e.k)
}

/// ψ(y) for y > 0, away from its zero.
fn psi(y: Dd) -> Dd {
    let series = &tables().psi;
    let mut at = y;
    let mut lifted = ZERO;
    while at.hi < LIFT_TO {
        lifted = lifted.plus(ONE.over(at));
        at = at.plus(ONE);
    }
    let f = ONE.over(at);
    let f2 = f.times(f);
    let tail = f2.times(wide_horner(series, f2, series.len()));
    let lead = at.ln(LN_FULL).plus(f.scaled(-0.5));
    lead.plus(tail).plus(lifted.negated())
}

/// `digamma(x)` — ψ(x), the derivative of log Γ(x).
///
/// Small arguments are lifted by ψ(x) = ψ(x+1) − 1/x until the series is usable;
/// what is left of ½ comes back through ψ(x) = ψ(1−x) − π·cot(πx).
pub fn digamma(x: f64) -> f64 {
    if x.is_nan() {
        return f64::NAN;
    }
    if x == f64::INFINITY {
        return f64::INFINITY;
    }
    if x == f64::NEG_INFINITY || is_pole(x) {
        return f64::NAN;
    }
    if x.abs() < NEXT_TO_ZERO {
        return -1.0 / x;
    }
    if x > FAR_OUT {
        return Dd::of(x).ln(LN_BRISK).hi;
    }
    let d = x - PSI_ZERO - PSI_ZERO_LOW;
    if d.abs() <= NEAR_A_ZERO {
        return d * horner(&PSI_AT_ZERO, d);
    }
    if x >= 0.5 {
        return psi(Dd::of(x)).hi;
    }
    let (sin, cos) = Dd::of(x).sin_cos_pi();
    psi(two_sum(1.0, -x))
        .plus(PI.times(cos.over(sin)).negated())
        .hi
}

/// ln(1 + q) for q >= 0, keeping the digits of a small q that 1 + q would lose.
fn ln1p(q: Dd) -> Dd {
    if q.hi >= 1e-6 {
        return ONE.plus(q).ln(LN_FULL);
    }
    let series = &tables().ln1p;
    q.times(wide_horner(series, q, series.len()))
}

/// B(p, q) = e^log * times, for p and q above zero.
struct BetaParts {
    log: Dd,
    times: Dd,
}

fn smaller_first(p: Dd, q: Dd) -> (Dd, Dd) {
    if p.hi < q.hi {
        (p, q)
    } else {
        (q, p)
    }
}

/// β for two positive arguments.
///
/// Γ(p)/Γ(p+q) is written as one difference rather than taken from two
/// logarithms: for p = 871431 and q = 0.0000073 those agree to eleven digits,
/// and what the answer needs is precisely what they do not agree on.
fn beta_parts(p: Dd, q: Dd) -> BetaParts {
    let (small, mut large) = smaller_first(p, q);
    // Both lifted together: Γ(a)/Γ(a+b) = Γ(a+1)/Γ(a+b+1) · (a+b)/a.
    let mut times = ONE;
    while large.hi < LIFT_TO {
        times = times.times(large.plus(small).over(large));
        large = large.plus(ONE);
    }
    let b = gamma_parts(small);
    let whole = large.plus(small);
    // log Γ(a) − log Γ(a+b) = b − (a−½)·ln(1+b/a) − b·ln(a+b) + the two corrections.
    let spread = large.plus(Dd::of(-0.5)).times(ln1p(small.over(large)));
    let slope = small.times(whole.ln(LN_FULL));
    let corrections = stirling_tail(large).plus(stirling_tail(whole).negated());
    let between = small
        .plus(spread.negated())
        .plus(corrections.plus(slope.negated()));
    BetaParts {
        log: b.log.plus(between),
        times: times.over(b.over),
    }
}

/// Past this the smaller argument alone puts β below the smallest double.
const BETA_VANISHES: f64 = 1e6;

/// Past this Γ(a)/Γ(a+b) is a^−b to every digit.
const BETA_FAR: f64 = 1e30;

const BETA_NEXT_TO_ZERO: f64 = 1e-36;

fn beta_positive(p: Dd, q: Dd, front: Dd, invert: bool) -> f64 {
    let (small, large) = smaller_first(p, q);
    if small.hi > BETA_VANISHES {
        if !invert || front.hi == 0.0 {
            return 0.0;
        }
        return if front.hi > 0.0 {
            f64::INFINITY
        } else {
            f64::NEG_INFINITY
        };
    }
    let BetaParts { log, times } = if large.hi > BETA_FAR {
        let b = gamma_parts(small);
        let slope = small.times(large.ln(LN_FULL));
        BetaParts {
            log: b.log.plus(slope.negated()),
            times: ONE.over(b.over),
        }
    } else {
        beta_parts(p, q)
    };
    let e = if invert { log.negated() } else { log }.exp();
    let outside = if invert {
        front.over(times)
    } else {
        front.times(times)
    };
    outside.times(e.m).to_double(e.k)
}

/// `beta(a, b)` — the Euler beta function, Γ(a)Γ(b)/Γ(a+b).
///
/// A negative argument is reflected to positive ones, where the three gammas can
/// be taken as one expression; which reflection depends on the signs.
pub fn beta(a: f64, b: f64) -> f64 {
    if a.is_nan() || b.is_nan() || is_pole(a) || is_pole(b) {
        return f64::NAN;
    }
    if a.is_infinite() || b.is_infinite() {
        return if a > 0.0 && b > 0.0 { 0.0 } else { f64::NAN };
    }
    let (small, large) = if a.abs() < b.abs() { (a, b) } else { (b, a) };
    if small.abs() < BETA_NEXT_TO_ZERO {
        return 1.0 / small - digamma(large);
    }
    if small > 0.0 && large > 0.0 {
        return beta_positive(Dd::of(a), Dd::of(b), ONE, false);
    }

    let sum = two_sum(a, b);
    let rest = ONE.plus(sum.negated());
    let (sin_sum, _) = sum.sin_cos_pi();
    if a < 0.0 && b < 0.0 {
        // π·sin π(a+b) / (sin πa · sin πb) · 1/((1−a−b)·B(1−a, 1−b))
        let (sin_a, _) = Dd::of(a).sin_cos_pi();
        let (sin_b, _) = Dd::of(b).sin_cos_pi();
        let front = PI.times(sin_sum).over(sin_a).over(sin_b.times(rest));
        return beta_positive(two_sum(1.0, -a), two_sum(1.0, -b), front, true);
    }
    let (below, above) = if a < 0.0 { (a, b) } else { (b, a) };
    let (sin_below, _) = Dd::of(below).sin_cos_pi();
    if rest.hi > 0.0 {
        // B(b, 1−a−b) · sin π(a+b) / sin πa
        return beta_positive(Dd::of(above), rest, sin_sum.over(sin_below), false);
    }
    // π / (b · sin πa) · 1/B(1−a, a+b)
    let front = PI.over(sin_below.times(Dd::of(above)));
    beta_positive(two_sum(1.0, -below), sum, front, true)
}

/// B2k/(2k)! for k = 1…8 — the Euler–Maclaurin corrections.
const ZETA_BERNOULLI: [f64; 8] = [
    1.0 / 12.0,
    -1.0 / 720.0,
    1.0 / 30240.0,
    -1.0 / 1209600.0,
    1.0 / 47900160.0,
    -691.0 / 1307674368000.0,
    1.0 / 74724249600.0,
    -3617.0 / 10670622842880000.0,
];

/// Past this ζ(s) − 1 is below half an ulp of 1.
const ZETA_IS_ONE: f64 = 60.0;

/// n^−s in two doubles, for s up to 60.
fn inverse_power(n: usize, s: Dd) -> Dd {
    let e = s.times(tables().ln_of[n]).negated().exp();
    let mut scale = 1.0f64;
    for _ in e.k..0 {
        scale /= 2.0;
    }
    e.m.scaled(scale)
}

/// ζ(s) for s > 0, by Euler–Maclaurin: eleven terms of the sum, and corrections
/// that make them behave like all of them.
///
/// Below 1 the sum diverges and the corrections do not care: the eleven terms
/// and the integral that replaces the rest nearly cancel, which two doubles can
/// afford.
fn zeta_positive(s: Dd) -> Dd {
    if s.hi > ZETA_IS_ONE {
        return ONE;
    }
    let mut total = ONE;
    for n in 2..ZETA_TERMS {
        total = total.plus(inverse_power(n, s));
    }
    let last = inverse_power(ZETA_TERMS, s);
    total = total.plus(last.scaled(0.5));
    let terms = ZETA_TERMS as f64;
    let integral = Dd::of(terms).times(last).over(s.plus(Dd::of(-1.0)));
    // The corrections are small enough for one double: each is a rising factorial
    // over a growing power.
    let mut corrections = 0.0f64;
    let mut rising = s.hi;
    let mut power = last.hi / terms;
    let mut twice = 0.0f64;
    for c in ZETA_BERNOULLI {
        twice += 2.0;
        corrections += c * rising * power;
        rising *= (s.hi + twice - 1.0) * (s.hi + twice);
        power /= terms * terms;
    }
    total.plus(integral).plus(Dd::of(corrections))
}

/// Below this ζ is out of range of a double between its zeros.
const ZETA_OVERFLOWS: f64 = -300.0;

/// `zeta(s)` — the Riemann zeta function, for real s.
///
/// Left of zero the functional equation reflects the argument across s = ½,
/// which is why this needs Γ and a sine. ζ(1) is the pole; the even whole numbers
/// below zero are zeros and come out exactly zero.
pub fn zeta(s: f64) -> f64 {
    if s.is_nan() || s == f64::NEG_INFINITY {
        return f64::NAN;
    }
    if s == 1.0 {
        return f64::INFINITY;
    }
    if s.abs() < NEXT_TO_ZERO {
        return -0.5;
    }
    if s > 0.0 {
        return zeta_positive(Dd::of(s)).hi;
    }
    // ζ(s) = 2·(2π)^(s−1)·sin(πs/2)·Γ(1−s)·ζ(1−s)
    let (sin, _) = Dd::of(s / 2.0).sin_cos_pi();
    if sin.hi == 0.0 {
        return 0.0;
    }
    if s < ZETA_OVERFLOWS {
        return if sin.hi > 0.0 {
            f64::INFINITY
        } else {
            f64::NEG_INFINITY
        };
    }
    let mirrored = two_sum(1.0, -s);
    let GammaParts { log, over } = gamma_parts(mirrored);
    let e = log.plus(mirrored.times(LN_2PI).negated()).exp();
    sin.scaled(2.0)
        .times(zeta_positive(mirrored))
        .over(over)
        .times(e.m)
        .to_double(e.k)
}
