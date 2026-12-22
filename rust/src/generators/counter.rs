//! `<gen type="increment"/>` and `<gen type="decrement"/>`.
//!
//! Position, not chance: row `i` holds `value ± i * step` whatever the seed is, and no draw is
//! taken. That is what makes a counter safe to add to an existing config — every column declared
//! after it keeps the values it had. Every engine and the inline form read a counter through here.
//!
//! A counter counts in WHOLE steps of its last decimal place. `value="9.99" step="0.50"` is 999
//! and 50, row 17 is 999 − 17 × 50 = 149, and the point goes back in when it is printed. Adding
//! doubles gave `1.4900000000000002` there, and dropped the zeros of `1.50 2.00 2.50`. The count of
//! decimals is the one the config was written with, the longer of the two attributes, so a price
//! column stays a price column.

use std::cell::RefCell;
use std::collections::BTreeMap;

use crate::engine::{invalid, EngineResult};
use crate::format::whitespace;
use crate::memo::TextMemo;
use crate::numbers;

/// The widest a signed 64-bit integer gets, and so the most decimals a counter can carry.
const MOST_DIGITS: i64 = 19;

/// What is wrong with one of a counter's attributes. `too_long`: the text is a number, only one
/// with more digits than a counter holds.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Fault {
    pub attribute: &'static str,
    pub message: String,
    pub too_long: bool,
}

/// A counter as its attributes describe it, in units of its last decimal place.
#[derive(Clone, Copy, Debug)]
pub struct Counter {
    start: i64,
    step: i64,
    ascending: bool,
    /// How many digits stand after the point of every value.
    pub decimals: usize,
}

thread_local! {
    // The streaming engine asks for one row at a time, and the attributes are the same on each.
    static COUNTERS: RefCell<TextMemo<Counter>> = RefCell::new(TextMemo::default());
}

/// The counter these attributes describe. An error where the validator refuses.
pub fn of(attrs: &BTreeMap<String, String>, ascending: bool) -> EngineResult<Counter> {
    let value = attrs.get("value").map_or("0", String::as_str);
    let step = attrs.get("step").map_or("1", String::as_str);
    let key = format!("{value}\0{step}");
    let slot = i32::from(ascending);
    if let Some(hit) = COUNTERS.with(|m| m.borrow().get(slot, &key)) {
        return Ok(*hit);
    }
    let counter = read(ascending, value, step).or_else(|faults| {
        invalid(&format!(
            "{}: {}",
            if ascending { "increment" } else { "decrement" },
            faults[0].message
        ))
    })?;
    Ok(*COUNTERS.with(|m| m.borrow_mut().keep(slot, &key, counter)))
}

/// Everything wrong with `value=` and `step=` — the validator's TDC090.
pub fn faults(value: Option<&str>, step: Option<&str>) -> Vec<Fault> {
    read(true, value.unwrap_or("0"), step.unwrap_or("1"))
        .err()
        .unwrap_or_default()
}

/// One row's value, for the engines that build a counter a row at a time.
pub fn value_at(
    attrs: &BTreeMap<String, String>,
    index: i64,
    ascending: bool,
) -> EngineResult<String> {
    of(attrs, ascending)?.text_at(index)
}

impl Counter {
    /// Row `index`, counted from zero, as it is printed.
    pub fn text_at(&self, index: i64) -> EngineResult<String> {
        // The way there may leave 64 bits and the value still be inside them.
        let travelled = i128::from(index) * i128::from(self.step);
        let units = if self.ascending {
            i128::from(self.start) + travelled
        } else {
            i128::from(self.start) - travelled
        };
        let text = numbers::with_point(units, self.decimals);
        if i64::try_from(units).is_err() {
            return invalid(&format!(
                "a counter cannot reach {text}: it is outside the signed 64-bit range"
            ));
        }
        Ok(text)
    }
}

/// The digits of a written decimal and the power of ten they stand on: 9.99 is 999 × 10^-2.
/// Digits past what 64 bits hold are only counted, never multiplied out.
struct Written<'a> {
    negative: bool,
    whole: &'a str,
    fraction: &'a str,
    exponent: i64,
}

fn read(ascending: bool, value: &str, step: &str) -> Result<Counter, Vec<Fault>> {
    let (from, by) = (parse(value), parse(step));
    let mut faults = Vec::new();
    for (attribute, raw, read) in [("value", value, &from), ("step", step, &by)] {
        if read.is_none() {
            faults.push(Fault {
                attribute,
                message: format!("invalid {attribute} \"{raw}\" \u{2014} expected a number"),
                too_long: false,
            });
        }
    }
    let (Some(from), Some(by)) = (from, by) else {
        return Err(faults);
    };

    let places = 0.max(from.places()).max(by.places());
    let scaled = |number: &Written| {
        (places <= MOST_DIGITS)
            .then(|| number.scaled(places))
            .flatten()
    };
    let (units, each) = (scaled(&from), scaled(&by));
    for (attribute, raw, held) in [("value", value, units), ("step", step, each)] {
        if held.is_none() {
            faults.push(Fault {
                attribute,
                message: format!("{attribute} \"{raw}\" has more digits than a counter can hold"),
                too_long: true,
            });
        }
    }
    match (units, each) {
        (Some(start), Some(step)) => Ok(Counter {
            start,
            step,
            ascending,
            decimals: places as usize,
        }),
        _ => Err(faults),
    }
}

/// Digits with an optional point and exponent — a number as a config writes one:
/// `[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?`, ASCII digits only.
fn parse(raw: &str) -> Option<Written<'_>> {
    let text = whitespace::trim(raw);
    let (negative, body) = signed(text);
    let (mantissa, exponent) = match body.find(['e', 'E']) {
        Some(at) => (&body[..at], Some(&body[at + 1..])),
        None => (body, None),
    };
    let (whole, fraction) = mantissa.split_once('.').unwrap_or((mantissa, ""));
    let digits = |s: &str| s.bytes().all(|b| b.is_ascii_digit());
    if !digits(whole) || !digits(fraction) || (whole.is_empty() && fraction.is_empty()) {
        return None;
    }
    let exponent = match exponent {
        None => 0,
        Some(written) => {
            let (below, size) = signed(written);
            if size.is_empty() || !digits(size) {
                return None;
            }
            // Past nineteen digits it is refused either way; which way it went is all that counts.
            let size = size
                .parse::<i64>()
                .unwrap_or(i64::MAX / 4)
                .min(i64::MAX / 4);
            if below {
                -size
            } else {
                size
            }
        }
    };
    Some(Written {
        negative,
        whole,
        fraction,
        exponent,
    })
}

fn signed(text: &str) -> (bool, &str) {
    match text.strip_prefix('-') {
        Some(rest) => (true, rest),
        None => (false, text.strip_prefix('+').unwrap_or(text)),
    }
}

impl Written<'_> {
    /// How many decimals the number was written with.
    fn places(&self) -> i64 {
        self.fraction.len() as i64 - self.exponent
    }

    /// The number in units of 10^-places, or `None` when that leaves the 64-bit domain.
    fn scaled(&self, places: i64) -> Option<i64> {
        let digits = format!("{}{}", self.whole, self.fraction);
        let digits = digits.trim_start_matches('0');
        if digits.is_empty() {
            return Some(0);
        }
        // Asked before the multiplication: 1e999999999 would build a billion digits to refuse them.
        let power = places - self.places();
        if power > MOST_DIGITS || digits.len() as i64 > MOST_DIGITS {
            return None;
        }
        let units = digits
            .parse::<i128>()
            .ok()?
            .checked_mul(10i128.pow(power as u32))?;
        i64::try_from(if self.negative { -units } else { units }).ok()
    }
}
