//! Arithmetic on the numbers as they are written: 0.1 + 0.2 is 0.3.
//!
//! A double holds 0.1 as the nearest sum of powers of two, and an operation on two such
//! stand-ins answers about them: 0.1 + 0.2 came out 0.30000000000000004, 747 * 0.075 rounded
//! to cents came out a cent short, and 100 * 1.1 was greater than 110. Every number in a
//! config and in a column is written in tens, though, and a double still knows which one it
//! stands for while that has no more than fifteen digits. So each operator works on the
//! written numbers, as whole numbers of some 1/10ⁿ, and answers with the double nearest to
//! the exact result.
//!
//! A number with more digits than that (1/3, sqrt(2)) stands for itself, and the operation on
//! it is the double's own.

/// `units` / 10^`scale`, the sign on the units; fewer than sixteen digits.
#[derive(Clone, Copy)]
pub(crate) struct Written {
    units: i64,
    scale: usize,
}

impl Written {
    fn at(self, scale: usize) -> i128 {
        i128::from(self.units) * 10i128.pow((scale - self.scale) as u32)
    }

    /// In units of 1/10^`places`, a half away from zero.
    pub(crate) fn at_places(self, places: usize) -> i128 {
        if self.scale <= places {
            return self.at(places);
        }
        let unit = 10i128.pow((self.scale - places) as u32);
        let size = i128::from(self.units.unsigned_abs());
        let kept = (size + unit / 2) / unit;
        if self.units < 0 {
            -kept
        } else {
            kept
        }
    }
}

/// The widest run of digits a double always gives back, as the first number past it.
const PAST_FIFTEEN_DIGITS: f64 = 1e15;

/// The last whole number before doubles start skipping.
const MOST_EXACT: i128 = (1 << 53) - 1;

/// The powers of ten a double holds exactly: a whole number over one of them is rounded once.
const TENS: [f64; 23] = [
    1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16,
    1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
];
pub(crate) const WIDEST_SCALE: usize = TENS.len() - 1;

/// The units of `size` at `scale`, when it takes no more places than that.
fn units_at(size: f64, scale: usize) -> Option<f64> {
    let units = (size * TENS[scale] + 0.5).floor();
    (units / TENS[scale] == size).then_some(units)
}

/// The written number `x` stands for, or `None` when it takes more than fifteen digits.
pub(crate) fn written(x: f64) -> Option<Written> {
    let size = x.abs();
    if size.is_nan() || size >= PAST_FIFTEEN_DIGITS {
        return None;
    }
    // At the widest scale that fifteen digits reach, every number of no more digits shows
    // itself: most of those that are drawn or computed have more, and are told by this one look.
    let mut widest = if size < 1.0 { WIDEST_SCALE } else { 14 };
    while size * TENS[widest] >= PAST_FIFTEEN_DIGITS {
        widest -= 1;
    }
    units_at(size, widest)?;
    (0..=widest).find_map(|scale| {
        let units = units_at(size, scale)? as i64;
        Some(Written {
            units: if x < 0.0 { -units } else { units },
            scale,
        })
    })
}

/// The double nearest to `units` / 10^`scale`.
fn over(units: i128, scale: usize) -> f64 {
    if units.abs() <= MOST_EXACT && scale <= WIDEST_SCALE {
        return units as f64 / TENS[scale];
    }
    parsed(&format!("{units}e-{scale}"))
}

fn parsed(text: &str) -> f64 {
    text.parse().unwrap_or(f64::NAN)
}

fn both(a: f64, b: f64) -> Option<(Written, Written)> {
    Some((written(a)?, written(b)?))
}

pub fn plus(a: f64, b: f64) -> f64 {
    let Some((x, y)) = both(a, b) else {
        return a + b;
    };
    let scale = x.scale.max(y.scale);
    over(x.at(scale) + y.at(scale), scale)
}

pub fn minus(a: f64, b: f64) -> f64 {
    plus(a, -b)
}

pub fn times(a: f64, b: f64) -> f64 {
    let Some((x, y)) = both(a, b) else {
        return a * b;
    };
    over(i128::from(x.units) * i128::from(y.units), x.scale + y.scale)
}

/// Digits enough for the quotient of two fifteen-digit numbers to fall on its side of any half.
const QUOTIENT_DIGITS: usize = 72;

pub fn divided_by(a: f64, b: f64) -> f64 {
    let Some((x, y)) = both(a, b).filter(|(_, y)| y.units != 0) else {
        return a / b;
    };
    let scale = x.scale.max(y.scale);
    let (top, bottom) = (x.at(scale), y.at(scale));
    if top == 0 {
        return 0.0;
    }
    if top.abs() <= MOST_EXACT && bottom.abs() <= MOST_EXACT {
        return top as f64 / bottom as f64;
    }
    let by = y.units.unsigned_abs();
    let mut digits = (x.units.unsigned_abs() / by).to_string();
    let mut rest = x.units.unsigned_abs() % by;
    for _ in 0..QUOTIENT_DIGITS {
        rest *= 10;
        digits.push((b'0' + (rest / by) as u8) as char);
        rest %= by;
    }
    // What is left over is told by one digit more: it only has to be there.
    digits.push(if rest == 0 { '0' } else { '1' });
    let power = y.scale as i64 - x.scale as i64 - QUOTIENT_DIGITS as i64 - 1;
    let size = parsed(&format!("{digits}e{power}"));
    if (x.units < 0) == (y.units < 0) {
        size
    } else {
        -size
    }
}

/// The Euclidean remainder, in `[0, |b|)`. `b` is not zero.
pub fn remainder(a: f64, b: f64) -> f64 {
    let Some((x, y)) = both(a, b) else {
        let size = b.abs();
        let r = a % size;
        return if r < 0.0 { r + size } else { r };
    };
    let scale = x.scale.max(y.scale);
    over(x.at(scale).rem_euclid(y.at(scale)), scale)
}

/// `base` multiplied out, or `None` once that takes more digits than a double gives back.
fn multiplied_out(base: f64, factors: f64) -> Option<f64> {
    let x = written(base).filter(|x| x.units != 0)?;
    let scale = x.scale as f64 * factors;
    if scale > WIDEST_SCALE as f64 {
        return None;
    }
    // One and minus one never grow, and only their sign is a question.
    let mut count = if x.units.abs() == 1 {
        2.0 - factors % 2.0
    } else {
        factors
    };
    let mut units: i128 = 1;
    while count > 0.0 {
        units *= i128::from(x.units);
        if units.abs() >= PAST_FIFTEEN_DIGITS as i128 {
            return None;
        }
        count -= 1.0;
    }
    Some(over(units, scale as usize))
}

/// A power with a whole exponent is a product, and as exact as one: 1.05² is 1.1025.
pub fn power(base: f64, exponent: f64) -> f64 {
    let whole = exponent.is_finite() && exponent == exponent.floor() && exponent != 0.0;
    match whole
        .then(|| multiplied_out(base, exponent.abs()))
        .flatten()
    {
        None => crate::math::pow(base, exponent),
        Some(product) if exponent < 0.0 => divided_by(1.0, product),
        Some(product) => product,
    }
}

pub fn total(values: &[f64]) -> f64 {
    values.iter().fold(0.0, |sum, &value| plus(sum, value))
}

pub fn average(values: &[f64]) -> f64 {
    divided_by(total(values), values.len() as f64)
}

/// The POPULATION standard deviation: divided by n.
pub fn standard_deviation(values: &[f64]) -> f64 {
    let middle = average(values);
    let squares: Vec<f64> = values
        .iter()
        .map(|&v| {
            let off = minus(v, middle);
            times(off, off)
        })
        .collect();
    crate::math::sqrt(average(&squares))
}
