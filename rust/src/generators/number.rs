//! `<gen type="number"/>` — digits, ranges and decimals.
//!
//! The paths here are the ones the shared cases exercise: a plain width
//! (`length="6"`), one or more inclusive ranges (`value="1..9"`,
//! `value="[1..9],[20..30]"`), and decimals. Zero-padding is implied by how the
//! bounds were written, never by their magnitude — `00..99` pads and `0..99`
//! does not.
//!
//! `include=` and `exclude=` are interval arithmetic rather than enumeration, so
//! `value="1..1000000000" exclude="7"` stays instant instead of listing a
//! billion numbers to drop one. `percent=` apportions rows between length groups
//! exactly, over the whole column.

use std::cell::RefCell;
use std::collections::BTreeMap;
use std::rc::Rc;

use super::int_range::{IntRange, Span};
use super::rand;
use super::scan;
use crate::distribution::{deck, percent_mask};
use crate::engine::{invalid, EngineError, EngineResult};
use crate::format::whitespace::Trimmed;
use crate::memo::TextMemo;
use crate::numbers;
use crate::prng::Sfc32;

/// An inclusive integer range; `width` is how many DIGITS its bounds were written with when one
/// has a leading zero — `007..012` is 3 — and 0 otherwise.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Range {
    pub min: i64,
    pub max: i64,
    pub width: usize,
}

/// One entry of `length="2,10-12"`: a fixed width, or a range of them.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct LengthChoice {
    pub min: i32,
    pub max: i32,
}

pub fn generate(
    attrs: &BTreeMap<String, String>,
    count: usize,
    prng: &mut Sfc32,
) -> EngineResult<Vec<String>> {
    let attr = |name: &str| attrs.get(name).map(String::as_str);

    let range_spec = attr("value").unwrap_or("").trimmed().to_string();
    let ranges: Vec<Range> = if range_spec.is_empty() {
        Vec::new()
    } else {
        ranges_of(&range_spec)?.as_ref().clone()
    };

    let has_explicit_length = attrs.contains_key("length");
    let length_choices: Vec<LengthChoice> = if has_explicit_length {
        parse_length_choices(attr("length").unwrap_or(""))?
    } else if ranges.is_empty() {
        vec![LengthChoice { min: 1, max: 1 }]
    } else {
        Vec::new()
    };

    let allow_leading_zero = match attr("first_zero") {
        Some(raw) => match raw.trimmed() {
            "true" => true,
            "false" => false,
            other => return invalid(&format!("number generator: invalid first_zero \"{other}\"")),
        },
        None => !ranges.is_empty() || !has_explicit_length,
    };

    let percent = attr("percent");
    if let Some(percent) = percent {
        if length_choices.len() <= 1 {
            // Validated even though it cannot select anything with one choice:
            // a mask that is wrong should still say so, and it is the same
            // complaint the reference makes.
            percent_mask::expand(percent, length_choices.len())
                .map_err(|e| EngineError::Invalid(e.message))?;
        }
    }

    let include = attr("include").unwrap_or("");
    let exclude = attr("exclude").unwrap_or("");
    let has_modifiers = !include.trimmed().is_empty() || !exclude.trimmed().is_empty();

    let mut allowed: Option<Vec<Interval>> = None;
    let mut allowed_width = 0usize;
    if has_modifiers {
        if ranges.is_empty() {
            return invalid(
                "number generator: include/exclude require a numeric range in \"value\", \
                 e.g. value=\"0..9\"",
            );
        }
        allowed = Some(compute_allowed(&ranges, include, exclude)?);
        allowed_width = ranges.iter().map(|r| r.width).find(|w| *w > 0).unwrap_or(0);
    }

    let decimals = parse_decimals(attr("decimals"))?;
    if decimals > 0 && !ranges.is_empty() && allowed.is_none() {
        let grid = decimal_grid(&ranges, decimals);
        return Ok((0..count)
            .map(|_| numbers::with_point(grid.draw(prng), decimals))
            .collect());
    }

    // Every number that is left is as likely as any other: `value="0..9" exclude="3"` is uniform
    // over the nine, so the intervals are drawn from as one set.
    let left = allowed.map(|intervals| {
        IntRange::new(
            intervals
                .iter()
                .map(|iv| Span {
                    min: i128::from(iv.min),
                    max: i128::from(iv.max),
                })
                .collect(),
        )
    });
    let spans: Vec<IntRange> = ranges.iter().map(|r| IntRange::of(r.min, r.max)).collect();
    let draw_number = |width: usize, prng: &mut Sfc32| -> String {
        if let Some(left) = &left {
            return padded(left.draw(prng), width, allowed_width);
        }
        // One range costs no draw of its own. Spending one to "choose" among a single option would
        // shift every column after this one.
        let picked = if spans.len() == 1 {
            0
        } else {
            rand::next_int(prng, 0, spans.len() as i32).max(0) as usize
        };
        padded(spans[picked].draw(prng), width, ranges[picked].width)
    };

    let widths = materialize_widths(count, &length_choices, percent, prng)?;
    let mut result = Vec::with_capacity(count);
    for width in widths {
        if ranges.is_empty() {
            result.push(digit_string(width, allow_leading_zero, prng));
            continue;
        }
        // Bounded at 100 attempts, exactly as the reference bounds it: a range that can only
        // produce leading zeros would otherwise spin forever.
        let mut value = draw_number(width, prng);
        let mut guard = 0;
        while !allow_leading_zero && leads_with_zero(&value) && guard < 100 {
            value = draw_number(width, prng);
            guard += 1;
        }
        result.push(value);
    }

    Ok(result)
}

thread_local! {
    static RANGES: RefCell<TextMemo<Vec<Range>>> = RefCell::new(TextMemo::default());
}

/// [`parse_ranges`], once per `value=` — the streaming engine reads it again on every row; see
/// [`crate::memo`].
fn ranges_of(source: &str) -> EngineResult<Rc<Vec<Range>>> {
    if let Some(hit) = RANGES.with(|m| m.borrow().get(0, source)) {
        return Ok(hit);
    }
    let ranges = parse_ranges(source)?;
    Ok(RANGES.with(|m| m.borrow_mut().keep(0, source, ranges)))
}

pub fn parse_ranges(source: &str) -> EngineResult<Vec<Range>> {
    let spec = source.trimmed();
    if spec.is_empty() {
        return invalid("number generator: range is empty");
    }

    if spec == "bit" {
        return Ok(vec![Range {
            min: 0,
            max: 1,
            width: 0,
        }]);
    }

    // Split, then parse each piece — never one pattern over the whole string.
    // Splitting on a comma is linear; the bracket scan it replaces had to be
    // written by index for the same reason.
    let mut ranges = Vec::new();
    for piece in spec.split(',') {
        ranges.push(parse_range_item(piece, source)?);
    }
    Ok(ranges)
}

/// One comma-separated piece: `45`, `34..89`, or either wrapped in brackets.
fn parse_range_item(piece: &str, source: &str) -> EngineResult<Range> {
    let mut item = piece.trimmed();
    if item.starts_with('[') {
        let Some(stripped) = item.strip_suffix(']') else {
            return invalid(&format!(
                "number generator: invalid range list \"{source}\""
            ));
        };
        item = stripped[1..].trimmed();
    }
    // A bracket left INSIDE a piece means the list itself is malformed — a
    // missing comma, as in `[1..9] [2..3]`. Saying "invalid range list" there is
    // the useful answer.
    if item.contains('[') || item.contains(']') || item.is_empty() {
        return invalid(&format!(
            "number generator: invalid range list \"{source}\""
        ));
    }
    // A bare number is the range of one point, so the drawing code, the uniq
    // capacity check and include/exclude all keep working on it unchanged.
    if scan::is_single_int(item) {
        return make_range(item, item, item);
    }
    parse_range(item)
}

fn parse_range(range: &str) -> EngineResult<Range> {
    let Some((min_text, max_text)) = scan::split_range(range) else {
        return invalid(&format!(
            "number generator: invalid range \"{range}\" (expected MIN..MAX)"
        ));
    };
    make_range(min_text, max_text, range)
}

fn make_range(min_text: &str, max_text: &str, source: &str) -> EngineResult<Range> {
    // A bound past the signed 64-bit range is a number, only not one a column can hold.
    let (Ok(min), Ok(max)) = (min_text.parse::<i64>(), max_text.parse::<i64>()) else {
        return invalid(&format!(
            "number generator: invalid numeric range \"{source}\""
        ));
    };
    if min > max {
        return invalid(&format!(
            "number generator: invalid numeric range \"{source}\""
        ));
    }
    Ok(Range {
        min,
        max,
        width: infer_width(min_text, max_text),
    })
}

/// Zero-padding is implied by the way the bounds were written, never by magnitude.
fn infer_width(min_text: &str, max_text: &str) -> usize {
    // The minus is not a digit: `-05..05` is two digits wide on both sides of zero.
    let min_text = min_text.strip_prefix('-').unwrap_or(min_text);
    let max_text = max_text.strip_prefix('-').unwrap_or(max_text);
    let leading_zero = |s: &str| s.len() > 1 && s.starts_with('0');
    if leading_zero(min_text) || leading_zero(max_text) {
        min_text.len().max(max_text.len())
    } else {
        0
    }
}

pub fn parse_length_choices(source: &str) -> EngineResult<Vec<LengthChoice>> {
    let mut choices = Vec::new();
    for raw in source.split(',') {
        let part = raw.trimmed();
        if part.is_empty() {
            continue;
        }
        if let Some((min, max)) = scan::split_length_range(part) {
            match (min.parse::<i32>(), max.parse::<i32>()) {
                (Ok(min), Ok(max)) => {
                    choices.push(LengthChoice { min, max });
                    continue;
                }
                _ => return invalid(&format!("number generator: invalid length \"{part}\"")),
            }
        }
        match part.parse::<i32>() {
            Ok(one) => choices.push(LengthChoice { min: one, max: one }),
            Err(_) => return invalid(&format!("number generator: invalid length \"{part}\"")),
        }
    }

    if choices.is_empty() {
        return invalid(&format!("number generator: invalid length \"{source}\""));
    }
    Ok(choices)
}

fn materialize_widths(
    count: usize,
    choices: &[LengthChoice],
    percent: Option<&str>,
    prng: &mut Sfc32,
) -> EngineResult<Vec<usize>> {
    if choices.is_empty() {
        return Ok(vec![0; count]);
    }

    // With `percent`, the length groups are dealt from a deck keyed by one draw — the shape a
    // column with no name of its own gets; a named column deals them on its own `#lenpct`
    // stream before it ever gets here.
    let selected: Vec<LengthChoice> = match percent {
        None => random_length_choices(count, choices, prng),
        Some(mask) => {
            let weights = deck::mask_weights(mask, choices.len())?;
            let dealt = deck::deck_of(&weights, deck::drawn_key(prng.next()))?;
            (0..count as u64)
                .map(|i| choices[dealt.category_at(i)])
                .collect()
        }
    };

    Ok(selected
        .into_iter()
        .map(|choice| {
            let width = if choice.min == choice.max {
                choice.min
            } else {
                rand::next_int(prng, choice.min, choice.max + 1)
            };
            width.max(0) as usize
        })
        .collect())
}

fn random_length_choices(
    count: usize,
    choices: &[LengthChoice],
    prng: &mut Sfc32,
) -> Vec<LengthChoice> {
    if choices.len() == 1 {
        // No draw at all with a single choice — which is why `length="4"` leaves
        // the stream untouched and a config can add it without shifting every
        // later column.
        return vec![choices[0]; count];
    }
    (0..count)
        .map(|_| choices[rand::next_int(prng, 0, choices.len() as i32).max(0) as usize])
        .collect()
}

// ── include / exclude ────────────────────────────────────────────────────────

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Interval {
    min: i64,
    max: i64,
}

/// `(base ∪ include) − exclude`, as disjoint intervals.
///
/// Interval arithmetic rather than enumeration: `value="1..1000000000"
/// exclude="7"` has to stay instant, and listing a billion values to remove one
/// of them would not be.
fn compute_allowed(
    base_ranges: &[Range],
    include: &str,
    exclude: &str,
) -> EngineResult<Vec<Interval>> {
    let mut combined: Vec<Interval> = base_ranges
        .iter()
        .map(|r| Interval {
            min: r.min,
            max: r.max,
        })
        .collect();
    if !include.trimmed().is_empty() {
        combined.extend(parse_interval_list(include, "include")?);
    }

    let mut merged = merge(combined);
    if !exclude.trimmed().is_empty() {
        merged = subtract(&merged, &parse_interval_list(exclude, "exclude")?);
    }

    if merged.is_empty() {
        return invalid("number generator: the range is empty after include/exclude");
    }
    Ok(merged)
}

/// Whether an `include=`/`exclude=` list reads — the validator's question, answered by the
/// parser the draw uses.
pub fn check_interval_list(source: &str, label: &str) -> EngineResult<()> {
    parse_interval_list(source, label).map(|_| ())
}

/// Whether `(value ∪ include) − exclude` leaves anything to draw.
pub fn check_allowed(value: &str, include: &str, exclude: &str) -> EngineResult<()> {
    compute_allowed(&parse_ranges(value)?, include, exclude).map(|_| ())
}

fn parse_interval_list(source: &str, label: &str) -> EngineResult<Vec<Interval>> {
    let spec = source.trimmed();
    if spec.is_empty() {
        return invalid(&format!("number generator: {label} is empty"));
    }

    let mut result = Vec::new();
    for raw in spec.split(',') {
        let part = raw.trimmed();
        if scan::is_single_int(part) {
            if let Ok(n) = part.parse::<i64>() {
                result.push(Interval { min: n, max: n });
                continue;
            }
        }
        if let Some((a_text, b_text)) = scan::split_range(part) {
            let (Ok(a), Ok(b)) = (a_text.parse::<i64>(), b_text.parse::<i64>()) else {
                return invalid(&format!("number generator: invalid {label} \"{source}\""));
            };
            if a > b {
                return invalid(&format!(
                    "number generator: {label} range \"{part}\" is reversed"
                ));
            }
            result.push(Interval { min: a, max: b });
            continue;
        }
        return invalid(&format!("number generator: invalid {label} \"{source}\""));
    }

    Ok(result)
}

/// Touching intervals join, so 1..3 and 4..6 become one; the draw must not
/// double-count.
fn merge(mut intervals: Vec<Interval>) -> Vec<Interval> {
    intervals.sort_by(|a, b| a.min.cmp(&b.min).then(a.max.cmp(&b.max)));
    let mut merged: Vec<Interval> = Vec::new();
    for iv in intervals {
        match merged.last_mut() {
            // Subtracted rather than added: `max + 1` leaves the domain at its very end.
            Some(last) if iv.min <= last.max || iv.min - 1 == last.max => {
                last.max = last.max.max(iv.max);
            }
            _ => merged.push(iv),
        }
    }
    merged
}

fn subtract(ranges: &[Interval], excludes: &[Interval]) -> Vec<Interval> {
    let mut result = ranges.to_vec();
    for ex in excludes {
        let mut next = Vec::new();
        for r in &result {
            if ex.max < r.min || ex.min > r.max {
                next.push(*r);
                continue;
            }
            if ex.min > r.min {
                next.push(Interval {
                    min: r.min,
                    max: ex.min - 1,
                });
            }
            if ex.max < r.max {
                next.push(Interval {
                    min: ex.max + 1,
                    max: r.max,
                });
            }
        }
        result = next;
    }
    result
}

fn parse_decimals(raw: Option<&str>) -> EngineResult<usize> {
    let Some(raw) = raw else { return Ok(0) };
    if raw.trimmed().is_empty() {
        return Ok(0);
    }
    match raw.trimmed().parse::<i32>() {
        Ok(n) if n >= 0 => Ok(n as usize),
        _ => invalid(&format!("number generator: invalid decimals \"{raw}\"")),
    }
}

fn digit_string(width: usize, allow_leading_zero: bool, prng: &mut Sfc32) -> String {
    let mut result = String::with_capacity(width);
    for i in 0..width {
        let min = if i == 0 && !allow_leading_zero { 1 } else { 0 };
        result.push_str(&rand::next_int(prng, min, 10).to_string());
    }
    result
}

/// The decimal grid of the ranges, to draw from uniformly.
///
/// Scaling by a power of ten and drawing one integer costs the same single draw
/// an integer range costs. Drawing the whole part and the fraction separately
/// would cost two and would over-represent the endpoints. The integer is printed
/// with the point put back, so the last decimal is as exact as the first however
/// large the range.
fn decimal_grid(ranges: &[Range], decimals: usize) -> IntRange {
    let scale = 10i128.pow(decimals as u32);
    IntRange::new(
        ranges
            .iter()
            .map(|r| Span {
                min: i128::from(r.min) * scale,
                max: i128::from(r.max) * scale,
            })
            .collect(),
    )
}

/// The first DIGIT is a zero — the sign is not one.
fn leads_with_zero(text: &str) -> bool {
    text.strip_prefix('-').unwrap_or(text).starts_with('0')
}

/// A drawn number at its width, the zeros between the sign and the digits: `-045`, never `0-45`.
///
/// `length` is a display width, so it counts characters: at `length="4"` both `0045` and `-045`
/// are four wide and the column lines up. The width a range was WRITTEN with counts digits, so
/// `-05..05` prints `-03` and `03`, the way its own bounds are spelled.
fn padded(number: i128, length: usize, digits: usize) -> String {
    let sign = if number < 0 { "-" } else { "" };
    let width = if length > 0 {
        length - sign.len()
    } else {
        digits
    };
    let text = number.unsigned_abs().to_string();
    // Not a format width: that is a u16, and a wide `length=` would panic.
    let zeros = "0".repeat(width.saturating_sub(text.len()));
    format!("{sign}{zeros}{text}")
}

/// Can this column print a zero in front of a value — `007`, a width the config asked for?
///
/// An integer column would drop that zero, so a typed output keeps such a column as text. The
/// answer follows [`generate`]: which width a value is padded to, and when none is.
pub fn keeps_leading_zeros(attrs: &BTreeMap<String, String>) -> bool {
    leading_zeros(attrs).unwrap_or(false)
}

fn leading_zeros(attrs: &BTreeMap<String, String>) -> EngineResult<bool> {
    let attr = |name: &str| attrs.get(name).map_or("", |raw| raw.trimmed());
    if !attr("distribution").is_empty() {
        return Ok(false);
    }
    let asked = match attrs.get("length") {
        Some(length) => {
            let longest = parse_length_choices(length)?.iter().map(|c| c.max).max();
            longest.unwrap_or(0).max(0) as usize
        }
        None => 0,
    };
    let first_zero = attrs.get("first_zero").map(String::as_str);
    if attr("value").is_empty() {
        return Ok(asked > 1 && first_zero.is_some_and(|zero| zero != "false"));
    }

    let ranges = parse_ranges(attr("value"))?;
    let (include, exclude) = (attr("include"), attr("exclude"));
    let modified = !include.is_empty() || !exclude.is_empty();
    if !modified && parse_decimals(attrs.get("decimals").map(String::as_str))? > 0 {
        return Ok(false);
    }
    let pads = |min: i64, max: i64, width: usize| {
        pads_with_zeros(min, max, asked, width, first_zero == Some("false"))
    };
    if modified {
        let shared = ranges.iter().map(|r| r.width).find(|w| *w > 0).unwrap_or(0);
        let allowed = compute_allowed(&ranges, include, exclude)?;
        return Ok(allowed.iter().any(|iv| pads(iv.min, iv.max, shared)));
    }
    Ok(ranges.iter().any(|r| pads(r.min, r.max, r.width)))
}

fn pads_with_zeros(min: i64, max: i64, asked: usize, width: usize, redrawn: bool) -> bool {
    // The two widths of `padded`: `length` counts the minus, a written range does not.
    let digits = if asked > 0 { asked } else { width };
    if digits < 2 {
        return false;
    }
    let (min, max) = (i128::from(min), i128::from(max));
    let below_zero = if asked > 0 { digits - 1 } else { digits };
    let full = filling(min, max, digits) + filling(-max, -min, below_zero);
    let short = max - min + 1 - full;
    // `first_zero="false"` draws again while the text starts with a zero, a hundred times at most:
    // enough unless most values are short, and never enough when all of them are.
    if redrawn {
        short > full
    } else {
        short > 0
    }
}

/// How many of the numbers `min..max` have `digits` digits or more.
fn filling(min: i128, max: i128, digits: usize) -> i128 {
    // Past every i64 when the width is wider than one.
    let smallest = 10i128.checked_pow(digits as u32 - 1).unwrap_or(i128::MAX);
    if max < smallest {
        0
    } else {
        max - min.max(smallest) + 1
    }
}

/// Is every value this column can draw above `floor`?
pub fn every_value_above(attrs: &BTreeMap<String, String>, floor: i64) -> bool {
    let attr = |name: &str| attrs.get(name).map_or("", |raw| raw.trimmed());
    if attr("value").is_empty() {
        return false;
    }
    parse_ranges(attr("value"))
        .and_then(|ranges| compute_allowed(&ranges, attr("include"), attr("exclude")))
        .is_ok_and(|allowed| allowed.iter().all(|interval| interval.min > floor))
}

/// The length groups of a `length=` that also carries a `percent=`, or `None`.
///
/// Which group a row lands in is an exact quota over the column, so the
/// streaming engine has to plan it rather than draw it — an apportionment over a
/// single cell always awards it to the largest share, turning 85/15 into 100/0.
/// A `length=` this cannot read is not this question's business; the ordinary
/// path reports it.
pub fn weighted_length_choices(attrs: &BTreeMap<String, String>) -> Option<Vec<LengthChoice>> {
    let length = attrs.get("length")?;
    if attrs
        .get("percent")
        .map(String::as_str)
        .unwrap_or("")
        .trimmed()
        .is_empty()
    {
        return None;
    }
    let choices = parse_length_choices(length).ok()?;
    (choices.len() > 1).then_some(choices)
}

/// What a value is TURNED INTO after it is drawn: spiked, blanked, re-spelled.
const VALUE_MODIFIERS: [&str; 7] = [
    "anomaly",
    "anomaly_factor",
    "missing",
    "missing_as",
    "missing_when",
    "mask",
    "case",
];

/// The same attributes with one length group pinned, for a row already assigned
/// to it.
///
/// The modifiers are dropped too. The column applies them once to the digits this
/// build returns, and a build that applied them as well blanked and spiked twice — the
/// streaming engines did, off two different streams — so `mask="xx-xx*"` printed
/// `32--42` and `missing="0.3"` blanked about half the rows.
pub fn pin_length(
    attrs: &BTreeMap<String, String>,
    group: LengthChoice,
) -> BTreeMap<String, String> {
    without_modifiers(&with_length(attrs, group))
}

/// The same attributes, which leave no cell blank.
pub fn without_missing(attrs: &BTreeMap<String, String>) -> BTreeMap<String, String> {
    let mut out = attrs.clone();
    for name in ["missing", "missing_as", "missing_when"] {
        out.remove(name);
    }
    out
}

/// The same attributes with nothing that re-spells or blanks the value once it is drawn.
pub fn without_modifiers(attrs: &BTreeMap<String, String>) -> BTreeMap<String, String> {
    attrs
        .iter()
        .filter(|(k, _)| !VALUE_MODIFIERS.contains(&k.as_str()))
        .map(|(k, v)| (k.clone(), v.clone()))
        .collect()
}

/// The same attributes held to one length group, with `percent` dropped.
///
/// Everything else stays: an element of a repeating column applies its own modifiers.
pub fn with_length(
    attrs: &BTreeMap<String, String>,
    group: LengthChoice,
) -> BTreeMap<String, String> {
    let mut result = attrs.clone();
    result.remove("percent");
    result.insert(
        "length".to_string(),
        if group.min == group.max {
            group.min.to_string()
        } else {
            format!("{}-{}", group.min, group.max)
        },
    );
    result
}
