//! `accumulate=` — a running total inside one record's `repeat` list.
//!
//! A cell holding `100,150,150` becomes `100,250,400`. That is the shape most "I need a
//! running total" questions actually have: a receipt's subtotal, the elapsed time of a
//! session, the odometer over the legs of a trip. The accumulation lives inside ONE
//! record, which is why it costs nothing — a record is computed whole anyway, so rows
//! stay independent and streaming, `--jobs` and `get_at` are untouched.
//!
//! The one decision worth defending is the arithmetic. Five implementations have to
//! produce the same bytes, and floating point does not: `0.1 + 0.2` prints differently in
//! JavaScript, Python, Java, C# and Rust. So the sum is done on SCALED INTEGERS. Every
//! element is read as a fixed-point number, the widest fraction in the list sets the
//! scale, and the total is formatted back at that scale by hand.
//!
//! The integers are of any length, as in the reference: see [`Whole`].
//!
//! `min` and `max` are different in a useful way: their result IS one of the inputs, so
//! the winning element's own text is returned unchanged. A value that arrived as `007`
//! stays `007`.

use crate::format::whitespace::Trimmed;
use std::cmp::Ordering;
use std::collections::BTreeMap;

/// What a running accumulation can do. Each keeps a value that only ever moves one way.
pub const OPS: [&str; 3] = ["sum", "min", "max"];

/// Read `accumulate=` where an unknown op simply means "none".
///
/// The engine path uses this one. By the time a value is drawn the validator has already
/// refused a misspelled op (TDC238), so failing here would only turn a reported problem
/// into a crash.
pub fn read(attrs: &BTreeMap<String, String>) -> Option<String> {
    let raw = attrs.get("accumulate").map(|s| s.trimmed()).unwrap_or("");
    OPS.contains(&raw).then(|| raw.to_string())
}

/// The same, but strict — the validator's copy, which turns a bad op into a diagnostic.
pub fn parse(attrs: &BTreeMap<String, String>) -> Result<Option<String>, String> {
    let raw = attrs.get("accumulate").map(|s| s.trimmed()).unwrap_or("");
    if raw.is_empty() {
        return Ok(None);
    }
    if !OPS.contains(&raw) {
        return Err(format!(
            "accumulate=\"{raw}\" is not one of {}",
            OPS.join(", ")
        ));
    }
    Ok(Some(raw.to_string()))
}

/// A number as a generator or a file writes one, cut into its parts: digits, a fraction, `.5` and
/// `5.` too, and the exponent the shortest text of a very large or very small number has,
/// `5.551115123125783e-17`. Three digits of exponent hold every number there is.
struct NumberText<'a> {
    negative: bool,
    whole: &'a str,
    fraction: &'a str,
    exponent: i32,
}

fn number_text(text: &str) -> Option<NumberText<'_>> {
    let digits = |s: &str| s.bytes().all(|b| b.is_ascii_digit());
    let trimmed = text.trimmed();
    let (mantissa, exponent) = match trimmed.split_once(['e', 'E']) {
        None => (trimmed, 0),
        Some((mantissa, power)) => {
            let places = power.strip_prefix(['+', '-']).unwrap_or(power);
            if !digits(places) || !(1..=3).contains(&places.len()) {
                return None;
            }
            (mantissa, power.parse().ok()?)
        }
    };
    let body = mantissa.strip_prefix(['+', '-']).unwrap_or(mantissa);
    let (whole, fraction) = body.split_once('.').unwrap_or((body, ""));
    let some = !(whole.is_empty() && fraction.is_empty());
    (some && digits(whole) && digits(fraction)).then_some(NumberText {
        negative: mantissa.starts_with('-'),
        whole,
        fraction,
        exponent,
    })
}

/// Is this text a number that can be accumulated? `stat` asks the same, so the two agree.
pub fn is_number_text(text: &str) -> bool {
    number_text(text).is_some()
}

/// One element as its digits and how many of them are the fraction.
///
/// Deliberately strict. A generator that produces words has no running total, and quietly
/// treating `abc` as zero would hand back a column that adds up to something and means
/// nothing.
struct Fixed {
    negative: bool,
    digits: String,
    scale: usize,
}

fn parse_fixed(text: &str) -> Result<Fixed, String> {
    let Some(read) = number_text(text) else {
        return Err(format!(
            "accumulate=: \"{text}\" is not a number, so there is nothing to accumulate. \
             A running total needs numeric elements — accumulate= belongs on a numeric \
             generator."
        ));
    };
    let mut digits = format!("{}{}", read.whole, read.fraction);
    let places = i32::try_from(read.fraction.len()).expect("a fraction cannot be that long");
    let scale = usize::try_from(places - read.exponent).unwrap_or_else(|_| {
        // `1e21` has no fraction to carry: it is the whole number, written out.
        let zeros = usize::try_from(read.exponent - places).unwrap_or(0);
        digits.push_str(&"0".repeat(zeros));
        0
    });
    Ok(Fixed {
        negative: read.negative,
        digits,
        scale,
    })
}

/// A whole number of any length: nine decimal digits to a limb, the lowest first, and no limb of
/// zero at the top.
///
/// A column of any length is summed, and one number near zero widens the whole column's fraction
/// to hundreds of digits, so no fixed width holds every sum. The reference has arbitrary precision,
/// and so has this. Only what a running total asks for is here: read, add, compare, write.
#[derive(Clone, Debug, PartialEq, Eq)]
struct Whole {
    negative: bool,
    limbs: Vec<u32>,
}

const LIMB: u32 = 1_000_000_000;

impl Whole {
    /// `digits` followed by `zeros` more zeros.
    fn read(negative: bool, digits: &str, zeros: usize) -> Self {
        let mut limbs = Vec::with_capacity((digits.len() + zeros) / 9 + 1);
        let (mut limb, mut place) = (0u32, 1u32);
        let low = std::iter::repeat_n(b'0', zeros).chain(digits.bytes().rev());
        for digit in low {
            limb += u32::from(digit - b'0') * place;
            place *= 10;
            if place == LIMB {
                limbs.push(limb);
                (limb, place) = (0, 1);
            }
        }
        limbs.push(limb);
        Self::trimmed(negative, limbs)
    }

    fn trimmed(negative: bool, mut limbs: Vec<u32>) -> Self {
        while limbs.last() == Some(&0) {
            limbs.pop();
        }
        Self {
            negative: negative && !limbs.is_empty(),
            limbs,
        }
    }

    /// Over a small number, cut to a whole one.
    fn over(&self, by: u64) -> Self {
        let mut limbs = vec![0u32; self.limbs.len()];
        let mut rest = 0u128;
        for (i, limb) in self.limbs.iter().enumerate().rev() {
            let part = rest * u128::from(LIMB) + u128::from(*limb);
            limbs[i] = (part / u128::from(by)) as u32;
            rest = part % u128::from(by);
        }
        Self::trimmed(self.negative, limbs)
    }

    fn compare_size(&self, other: &Self) -> Ordering {
        (self.limbs.len().cmp(&other.limbs.len()))
            .then_with(|| self.limbs.iter().rev().cmp(other.limbs.iter().rev()))
    }

    fn plus(&self, other: &Self) -> Self {
        let at = |limbs: &[u32], i: usize| limbs.get(i).copied().unwrap_or(0);
        let (big, small) = if self.compare_size(other).is_lt() {
            (other, self)
        } else {
            (self, other)
        };
        let mut limbs = Vec::with_capacity(big.limbs.len() + 1);
        let mut carry = 0;
        for i in 0..big.limbs.len() {
            let (a, b) = (big.limbs[i], at(&small.limbs, i) + carry);
            let limb = if big.negative == small.negative {
                carry = u32::from(a + b >= LIMB);
                a + b - carry * LIMB
            } else {
                carry = u32::from(a < b);
                a + carry * LIMB - b
            };
            limbs.push(limb);
        }
        if big.negative == small.negative {
            limbs.push(carry);
        }
        Self::trimmed(big.negative, limbs)
    }

    fn times(&self, other: &Self) -> Self {
        let mut limbs = vec![0u32; self.limbs.len() + other.limbs.len()];
        for (i, a) in self.limbs.iter().enumerate() {
            let mut carry = 0u64;
            for (j, b) in other.limbs.iter().enumerate() {
                let sum = u64::from(limbs[i + j]) + u64::from(*a) * u64::from(*b) + carry;
                limbs[i + j] = (sum % u64::from(LIMB)) as u32;
                carry = sum / u64::from(LIMB);
            }
            limbs[i + other.limbs.len()] = carry as u32;
        }
        Self::trimmed(self.negative != other.negative, limbs)
    }

    /// The number this is at `scale`, written with `places` decimals: a half goes away from zero.
    fn text_at(&self, scale: usize, places: usize) -> String {
        if scale <= places {
            let digits = self.text(0);
            let digits = digits.strip_prefix('-').unwrap_or(&digits);
            return Self::read(self.negative, digits, places - scale).text(places);
        }
        let digits = self.text(0);
        let digits = digits.strip_prefix('-').unwrap_or(&digits);
        let dropped = scale - places;
        let digits = format!("{digits:0>width$}", width = dropped + 1);
        let (kept, cut) = digits.split_at(digits.len() - dropped);
        let kept = Self::read(self.negative, kept, 0);
        if cut.as_bytes()[0] < b'5' {
            return kept.text(places);
        }
        kept.plus(&Self::read(self.negative, "1", 0)).text(places)
    }

    fn compare(&self, other: &Self) -> Ordering {
        match (self.negative, other.negative) {
            (true, false) => Ordering::Less,
            (false, true) => Ordering::Greater,
            (false, false) => self.compare_size(other),
            (true, true) => other.compare_size(self),
        }
    }

    /// Back to text at `scale` decimal places, with no float in the path.
    fn text(&self, scale: usize) -> String {
        let mut digits = String::with_capacity(self.limbs.len() * 9);
        for (i, limb) in self.limbs.iter().rev().enumerate() {
            if i == 0 {
                digits.push_str(&limb.to_string());
            } else {
                digits.push_str(&format!("{limb:09}"));
            }
        }
        let digits = format!("{digits:0>width$}", width = scale + 1);
        let sign = if self.negative { "-" } else { "" };
        let (whole, fraction) = digits.split_at(digits.len() - scale);
        if fraction.is_empty() {
            format!("{sign}{whole}")
        } else {
            format!("{sign}{whole}.{fraction}")
        }
    }
}

/// A number's text rounded to `places` decimals, exactly.
///
/// Rounding the parsed double rounds the double nearest to the text instead: `1.005` lost its half
/// and came out `1.00`, and 9007199254740993 came out as its even neighbour.
pub fn round_text(text: &str, places: usize) -> Result<String, String> {
    let n = parse_fixed(text)?;
    Ok(Whole::read(n.negative, &n.digits, 0).text_at(n.scale, places))
}

/// Numbers' texts as whole numbers of one unit, the smallest any of them has. One digit past
/// `places` at least, for [`mean_of`].
fn at_one_scale(texts: &[&String], places: usize) -> Result<(Vec<Whole>, usize), String> {
    let numbers = texts
        .iter()
        .map(|text| parse_fixed(text))
        .collect::<Result<Vec<Fixed>, String>>()?;
    let widest = numbers.iter().map(|n| n.scale).max().unwrap_or(0);
    let scale = widest.max(places + 1);
    let values = numbers
        .iter()
        .map(|n| Whole::read(n.negative, &n.digits, scale - n.scale))
        .collect();
    Ok((values, scale))
}

/// The digits past the first one dropped are only cut off: that one alone says whether the number
/// goes up.
fn mean_of(values: &[Whole], scale: usize, places: usize) -> String {
    let total = values
        .iter()
        .fold(Whole::read(false, "0", 0), |sum, v| sum.plus(v));
    total.over(values.len() as u64).text_at(scale, places)
}

/// The mean of numbers' texts, rounded once, to `places` decimals.
pub fn mean_text(texts: &[&String], places: usize) -> Result<String, String> {
    let (values, scale) = at_one_scale(texts, places)?;
    Ok(mean_of(&values, scale, places))
}

/// Their median: the middle one, or half the sum of the two in the middle.
pub fn median_text(texts: &[&String], places: usize) -> Result<String, String> {
    let (mut values, scale) = at_one_scale(texts, places)?;
    values.sort_by(Whole::compare);
    let middle = &values[(values.len() - 1) / 2..=values.len() / 2];
    Ok(mean_of(middle, scale, places))
}

/// The product of two numbers' texts, rounded once, to `places` decimals.
pub fn multiply_text(text: &str, by: &str, places: usize) -> Result<String, String> {
    let (a, b) = (parse_fixed(text)?, parse_fixed(by)?);
    let product =
        Whole::read(a.negative, &a.digits, 0).times(&Whole::read(b.negative, &b.digits, 0));
    Ok(product.text_at(a.scale + b.scale, places))
}

/// Turn a list into its running accumulation.
///
/// An EMPTY element stays empty and leaves the accumulator alone. That is what `missing=`
/// produces, and "no reading that day" should not reset a meter or count as a zero-value
/// transaction.
pub fn apply(parts: &[String], op: &str) -> Result<Vec<String>, String> {
    // One pass to learn the widest fraction, so every element is compared and summed at
    // the same scale. Done first because the scale of the total must not depend on which
    // elements happened to come earlier.
    let mut scale = 0;
    let mut numbers: Vec<Option<Fixed>> = Vec::with_capacity(parts.len());
    for part in parts {
        if part.trimmed().is_empty() {
            numbers.push(None);
            continue;
        }
        let number = parse_fixed(part)?;
        scale = scale.max(number.scale);
        numbers.push(Some(number));
    }

    let mut out: Vec<String> = Vec::with_capacity(parts.len());
    let mut acc: Option<Whole> = None;
    let mut acc_text = String::new();
    for (part, number) in parts.iter().zip(numbers.iter()) {
        let Some(number) = number else {
            out.push(part.clone());
            continue;
        };
        let scaled = Whole::read(number.negative, &number.digits, scale - number.scale);
        let total = match acc.take() {
            Some(current) if op == "sum" => current.plus(&scaled),
            Some(current) if scaled.compare(&current).is_lt() != (op == "min") => current,
            _ => {
                acc_text.clone_from(part);
                scaled
            }
        };
        // min/max return an element that already exists, so its own spelling is kept;
        // sum produces a new number and is formatted at the shared scale.
        out.push(if op == "sum" {
            total.text(scale)
        } else {
            acc_text.clone()
        });
        acc = Some(total);
    }
    Ok(out)
}

/// The same fold, but down a COLUMN instead of across a list.
///
/// `<gen type="running">` is this: row i's value is the accumulation of every row up to
/// it. Reusing [`apply`] rather than writing a second fold is deliberate — the
/// arithmetic, the scale rule and the treatment of an empty cell then cannot drift apart
/// between the two features.
///
/// `base` is prepended and its result dropped, which is exactly "start from an opening
/// balance": it joins the scale pool, so an opening `1000.00` widens the whole column to
/// two decimals the way a reader would expect.
///
/// `reset_at` splits the column into segments, each accumulated on its own — one running
/// balance per account rather than one for the file.
pub fn apply_column(
    values: &[Option<String>],
    op: &str,
    base: Option<&str>,
    reset_at: Option<&[Option<String>]>,
) -> Result<Vec<Option<String>>, String> {
    let mut out: Vec<Option<String>> = vec![None; values.len()];
    let mut start = 0usize;
    while start < values.len() {
        let end = match reset_at {
            None => values.len(),
            Some(keys) => {
                let mut end = start + 1;
                while end < values.len() && keys[end] == keys[start] {
                    end += 1;
                }
                end
            }
        };
        let segment: Vec<String> = values[start..end]
            .iter()
            .map(|v| v.clone().unwrap_or_default())
            .collect();
        let parts: Vec<String> = match base {
            None => segment,
            Some(b) => std::iter::once(b.to_string()).chain(segment).collect(),
        };
        let running = apply(&parts, op)?;
        let offset = usize::from(base.is_some());
        for i in start..end {
            // A row outside a parent filter has no value, and gains none: the accumulator
            // passed over it without counting it.
            out[i] = values[i]
                .as_ref()
                .map(|_| running[i - start + offset].clone());
        }
        start = end;
    }
    Ok(out)
}
