//! Numbers written the way the reference writes them.
//!
//! JavaScript's `toFixed` rounds a tie **away from zero**. Rust's `{:.n}`
//! rounds a tie **to even**. They disagree on exactly the values a money column
//! is full of:
//!
//! | value | `toFixed(1)` | `format!("{:.1}")` |
//! |---|---|---|
//! | `0.25` | `0.3` | `0.2` |
//! | `-0.25` | `-0.3` | `-0.2` |
//! | `0.125` (to 2) | `0.13` | `0.12` |
//!
//! So it is written out. A number of up to fifteen digits is rounded as it is
//! written (`crate::decimals`). A longer one is the double itself, and its exact
//! decimal expansion always terminates: a finite double is `m × 2^e`, and for
//! `e < 0` that is `m × 5^|e|` over `10^|e|`. So the expansion is computed
//! exactly, in decimal, and rounded there.

use crate::format::whitespace;

/// Above it a double no longer holds every whole number, and the shortest digits are not all of
/// them.
const MAX_SAFE: f64 = 9_007_199_254_740_991.0;

/// `value` as JavaScript's `String(value)` would write it.
///
/// The rule is ECMAScript's `Number.prototype.toString`, the same in all five implementations: the
/// fewest digits that read back as the same double, an exponent only from 1e21 up and below 1e-6,
/// and no decimal point on a whole number. Every place a double is printed goes through here — a
/// formula, a statistic, a distribution parameter, a message — and `number-vectors.json` holds the
/// table all five are checked against.
pub fn to_text(value: f64) -> String {
    if value.is_nan() {
        return "NaN".to_string();
    }
    if value.is_infinite() {
        return if value > 0.0 { "Infinity" } else { "-Infinity" }.to_string();
    }
    if value == value.trunc() && value.abs() <= MAX_SAFE {
        // `-0` prints as `0` in JavaScript.
        return (value as i64).to_string();
    }
    // `{:e}` gives the shortest digits; where the point goes is JavaScript's rule, not Rust's.
    let scientific = format!("{:e}", value.abs());
    let (mantissa, exponent) = scientific.split_once('e').unwrap_or((&scientific, "0"));
    let digits: String = mantissa.chars().filter(|c| *c != '.').collect();
    let exponent: i32 = exponent.parse().unwrap_or(0);
    let digits = even_at_a_tie(value.abs(), digits, exponent);
    // The value is 0.DIGITS × 10^point.
    let point = exponent + 1;
    let sign = if value < 0.0 { "-" } else { "" };
    if point > 21 || point <= -6 {
        let fraction = if digits.len() > 1 {
            format!(".{}", &digits[1..])
        } else {
            String::new()
        };
        let sign_of_exponent = if exponent < 0 { '-' } else { '+' };
        return format!(
            "{sign}{}{fraction}e{sign_of_exponent}{}",
            &digits[..1],
            exponent.abs()
        );
    }
    if point <= 0 {
        return format!(
            "{sign}0.{}{digits}",
            "0".repeat(point.unsigned_abs() as usize)
        );
    }
    let point = point as usize;
    if point >= digits.len() {
        return format!("{sign}{digits}{}", "0".repeat(point - digits.len()));
    }
    format!("{sign}{}.{}", &digits[..point], &digits[point..])
}

/// The shortest digits, and of two that are equally near the double the even one, as JavaScript
/// takes them: 1501199875790165.25 is `…165.2`, where Rust's own answer is `…165.3`.
///
/// Rust prints as many decimals as it is asked for exactly, which is what tells a tie.
fn even_at_a_tie(value: f64, digits: String, exponent: i32) -> String {
    let decimals = digits.len() as i32 - 1 - exponent;
    if decimals < 1 || !digits.ends_with(['1', '3', '5', '7', '9']) {
        return digits;
    }
    let decimals = decimals as usize;
    let exact = format!("{value:.*}", decimals + 25);
    let cut = exact.len() - 25;
    let past = &exact[cut..];
    if !past.starts_with('5') || past[1..].bytes().any(|b| b != b'0') {
        return digits;
    }
    // The digits came out odd, so they were rounded up from the even ones, which are cut off here.
    let even: String = exact[..cut].chars().filter(|c| *c != '.').collect();
    let even = even.trim_start_matches('0').to_string();
    if exact[..cut].parse() == Ok(value) && even.len() == digits.len() {
        even
    } else {
        digits
    }
}

/// Whether a text reads as a number: digits with an optional sign, point and exponent. Not what
/// Rust's own parser takes, which reads `inf` and `NaN` as numbers and a config does not.
pub fn is_plain_number(text: &str) -> bool {
    plain_number(text).is_some()
}

/// The number itself, or `None` when the text is anything else.
pub fn plain_number(text: &str) -> Option<f64> {
    let body = whitespace::trim(text);
    if !body
        .bytes()
        .all(|b| b.is_ascii_digit() || b"+-.eE".contains(&b))
    {
        return None;
    }
    body.parse().ok()
}

/// A whole number of units of the last decimal place, with the point put back: `149` at two
/// decimals is `1.49`. Exact, where `149 / 100` printed is only as good as the division.
pub fn with_point(units: i128, decimals: usize) -> String {
    if decimals == 0 {
        return units.to_string();
    }
    let digits = format!("{:0>width$}", units.unsigned_abs(), width = decimals + 1);
    let point = digits.len() - decimals;
    format!(
        "{}{}.{}",
        if units < 0 { "-" } else { "" },
        &digits[..point],
        &digits[point..]
    )
}

/// `value` rounded to `decimals` places, a half away from zero.
///
/// What is rounded is the number the value is printed as. The double behind 56.025 is a
/// little less than that, and a tax printed in full as 56.025 became 56.02. A number of
/// more than fifteen digits has no such shorter writing, and there the double itself is
/// rounded.
pub fn to_fixed(value: f64, decimals: usize) -> String {
    if value.is_nan() || value.is_infinite() || value.abs() >= 1e21 {
        return to_text(value);
    }
    if let Some(written) = crate::decimals::written(value) {
        let kept = decimals.min(crate::decimals::WIDEST_SCALE);
        return with_point(written.at_places(kept), kept) + &"0".repeat(decimals - kept);
    }

    let negative = value < 0.0;
    let (mut digits, point) = exact_decimal(value.abs());
    round_half_up(&mut digits, point, decimals);

    // `point` is how many of `digits` sit before the decimal point. Rounding may
    // have carried into a new leading digit, which `round_half_up` reports by
    // pushing one on the front — so it is read back rather than remembered.
    let point = digits.len() - decimals;
    let whole: String = digits[..point].iter().map(|d| (b'0' + d) as char).collect();
    let whole = whole.trim_start_matches('0');
    let whole = if whole.is_empty() { "0" } else { whole };

    let mut out = String::new();
    // A value that rounds to zero prints as zero. JavaScript's `toFixed` keeps the
    // input's sign there (`"-0.00"`), which compared unequal to `0.00` and read as a
    // bug in a report; the Java port printed `0.00` all along. One rule in all five.
    let all_zero = digits.iter().all(|d| *d == 0);
    if negative && !all_zero {
        out.push('-');
    }
    out.push_str(whole);
    if decimals > 0 {
        out.push('.');
        for d in &digits[point..] {
            out.push((b'0' + d) as char);
        }
    }
    out
}

/// The exact decimal digits of a non-negative finite double, and how many of
/// them sit before the point.
///
/// Exact, not approximate. A double is `m × 2^e`; for `e < 0` that is
/// `m × 5^|e| / 10^|e|`, so multiplying the mantissa by five `|e|` times gives
/// the complete expansion with `|e|` fractional digits. Nothing is rounded here,
/// which is the whole point — the rounding decision is made afterwards, on
/// digits that are the number rather than a printed approximation of it.
fn exact_decimal(value: f64) -> (Vec<u8>, usize) {
    debug_assert!(value >= 0.0 && value.is_finite());

    let bits = value.to_bits();
    let raw_exponent = ((bits >> 52) & 0x7FF) as i32;
    let raw_mantissa = bits & 0x000F_FFFF_FFFF_FFFF;
    let (mantissa, exponent) = if raw_exponent == 0 {
        // Subnormal: no implicit leading one, and a fixed exponent.
        (raw_mantissa, -1074i32)
    } else {
        (raw_mantissa | 0x0010_0000_0000_0000, raw_exponent - 1075)
    };

    // Big-endian decimal digits of the mantissa.
    let mut digits: Vec<u8> = if mantissa == 0 {
        vec![0]
    } else {
        mantissa.to_string().bytes().map(|b| b - b'0').collect()
    };

    if exponent >= 0 {
        for _ in 0..exponent {
            multiply_small(&mut digits, 2);
        }
        let len = digits.len();
        return (digits, len);
    }

    let fractional = (-exponent) as usize;
    for _ in 0..fractional {
        multiply_small(&mut digits, 5);
    }
    // Left-pad so there are at least `fractional` digits after the point.
    while digits.len() <= fractional {
        digits.insert(0, 0);
    }
    let point = digits.len() - fractional;
    (digits, point)
}

/// Multiply a big-endian decimal digit vector by a single digit.
fn multiply_small(digits: &mut Vec<u8>, factor: u8) {
    let mut carry = 0u32;
    for d in digits.iter_mut().rev() {
        let v = u32::from(*d) * u32::from(factor) + carry;
        *d = (v % 10) as u8;
        carry = v / 10;
    }
    while carry > 0 {
        digits.insert(0, (carry % 10) as u8);
        carry /= 10;
    }
}

/// Cut the expansion to `decimals` fractional digits, ties away from zero.
///
/// The sign was taken off before this, so "away from zero" is simply "up".
fn round_half_up(digits: &mut Vec<u8>, point: usize, decimals: usize) {
    let keep = point + decimals;
    if digits.len() <= keep {
        // Shorter than asked for: pad rather than round.
        digits.resize(keep, 0);
        return;
    }

    let first_dropped = digits[keep];
    let rest_nonzero = digits[keep + 1..].iter().any(|d| *d != 0);
    digits.truncate(keep);

    // Half-up: a five rounds up whether or not anything follows it. `rest` is
    // read anyway, because it is what distinguishes a genuine tie from a value
    // that merely prints like one — and that distinction is the reason these
    // digits are exact rather than formatted.
    let _tie = first_dropped == 5 && !rest_nonzero;
    if first_dropped < 5 {
        return;
    }

    let mut at = digits.len();
    loop {
        if at == 0 {
            digits.insert(0, 1);
            return;
        }
        at -= 1;
        if digits[at] == 9 {
            digits[at] = 0;
        } else {
            digits[at] += 1;
            return;
        }
    }
}
