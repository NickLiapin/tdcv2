//! The Moment-style formatting subset TDC uses.
//!
//! `YYYY-MM-DD`, `MMMM D, YYYY`, `dddd` for a weekday name. The tokens are
//! Moment's because that is what the reference chose and what every config
//! already written expects; the point here is that they mean the same thing in
//! every implementation, so `MM` is always a two-digit month and `mm` is always
//! minutes.
//!
//! An unknown token is passed through as text by design — that is how a format
//! can hold ordinary words — so `[...]` brackets exist to protect text that
//! WOULD be read as a token. They are the only thing in a format string that can
//! actually be malformed.

use super::locales::{self, DateLocale};
use super::{weekday, PlainDateTime};
use crate::engine::{invalid, EngineResult};

/// Longest first: `MMMM` must be recognised before `MMM` and `MM`.
const TOKENS: [&str; 19] = [
    "YYYY", "MMMM", "dddd", "MMM", "ddd", "SSS", "YY", "MM", "DD", "HH", "mm", "ss", "ZZ", "M",
    "D", "H", "m", "s", "Z",
];

/// The named formats, longest first — the order they have to be tried in. `LLLL` before
/// `LLL` before `LL` before `L`, and `ISO_TIME` before `ISO`, or a longer name is read as
/// a shorter one followed by letters nobody asked for.
const NAMED_FORMATS: [&str; 6] = ["LLLL", "LLL", "LL", "L", "ISO_TIME", "ISO"];

/// The letters a TOKEN is spelled with, plus the two a reader arrives with from elsewhere.
///
/// `A`/`a` is Moment's AM/PM and `h` its 12-hour clock; TDC has neither, and a format
/// carrying them was written by somebody expecting them to work. Letters outside this set
/// — the `o` and `f` of `of`, the `t` and `e` of `date:` — are ordinary words, and a word
/// beside a date is a reasonable thing to write unbracketed.
const TOKEN_LETTERS: [char; 13] = [
    'Y', 'M', 'D', 'd', 'H', 'h', 'm', 's', 'S', 'Z', 'A', 'a', 'L',
];

pub fn locale(name: Option<&str>) -> &'static DateLocale {
    locales::resolve(name)
}

/// Letters that are tokens in Moment, Java or .NET and mean nothing here. Refused only when a run
/// of one of them stands on its own: `yyyy` and `Q` are, `by` and `Week` are words. `e` is left
/// out though Moment has it, because a lone `e` is the "and" of Italian and Portuguese.
const FOREIGN_LETTERS: [char; 10] = ['y', 'Q', 'w', 'W', 'X', 'x', 'k', 'E', 'G', 'g'];

/// The number tokens Moment turns into an ordinal with an `o`: `Do` is its "11th".
const ORDINAL_TOKENS: [&str; 4] = ["D", "DD", "M", "MM"];

/// A token somebody expected to work, and the one to write instead when there is an obvious one.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UnknownToken {
    pub text: String,
    pub instead: Option<String>,
}

fn token_at(chars: &[char], i: usize) -> Option<&'static str> {
    NAMED_FORMATS
        .into_iter()
        .chain(TOKENS)
        .find(|token| starts_with_at(chars, i, token))
}

fn starts_with_at(chars: &[char], i: usize, text: &str) -> bool {
    text.chars()
        .enumerate()
        .all(|(k, c)| chars.get(i + k) == Some(&c))
}

/// Whether the character at `i` is a letter the formatter prints as text.
fn is_word_letter(chars: &[char], i: usize) -> bool {
    chars.get(i).is_some_and(char::is_ascii_alphabetic) && token_at(chars, i).is_none()
}

/// Whether a format string is well formed, without a date to apply it to.
pub fn check_format(format: &str) -> EngineResult<()> {
    match unknown_token(format)? {
        None => Ok(()),
        Some(UnknownToken { text, .. }) => invalid(&format!(
            "date format: \"{text}\" is not a token — write it as [{text}] if it is meant to be literal text"
        )),
    }
}

/// The first thing in a format that was written as a token and is not one.
///
/// The same walk the formatter does, so what is found here is exactly what would have been printed
/// as literal text there. A near-miss token used to pass validation and then print itself:
/// `hh:mm A` gave `hh:00 A`, `YYY` gave `24Y`, `DD.MM.yyyy` gave `28.11.yyyy`, and the run said
/// nothing.
pub fn unknown_token(format: &str) -> EngineResult<Option<UnknownToken>> {
    let chars: Vec<char> = format.chars().collect();
    // Whether the character before `i` was a letter printed as text, so that `i` continues a word
    // rather than starting one.
    let mut in_word = false;
    let mut i = 0;
    while i < chars.len() {
        if chars[i] == '[' {
            match chars[i + 1..].iter().position(|c| *c == ']') {
                Some(end) => i += end + 2,
                None => return invalid(&format!("date format: unterminated literal \"{format}\"")),
            }
            in_word = false;
            continue;
        }
        if let Some(token) = token_at(&chars, i) {
            if token == "L" {
                if let Some(clock) = local_clock(&chars, i) {
                    return Ok(Some(clock));
                }
            }
            if let Some(text) = longer_run(&chars, i, token) {
                return Ok(Some(UnknownToken {
                    text,
                    instead: None,
                }));
            }
            i += token.chars().count();
            in_word = false;
            if ORDINAL_TOKENS.contains(&token)
                && chars.get(i) == Some(&'o')
                && !is_word_letter(&chars, i + 1)
            {
                return Ok(Some(UnknownToken {
                    text: format!("{token}o"),
                    instead: Some(token.to_string()),
                }));
            }
            continue;
        }
        if TOKEN_LETTERS.contains(&chars[i]) {
            // The whole run, so the message names what the writer typed rather than one letter.
            let mut end = i;
            while end < chars.len() && TOKEN_LETTERS.contains(&chars[end]) {
                end += 1;
            }
            return Ok(Some(UnknownToken {
                text: chars[i..end].iter().collect(),
                instead: None,
            }));
        }
        if !in_word && FOREIGN_LETTERS.contains(&chars[i]) {
            let mut end = i;
            while end < chars.len() && chars[end] == chars[i] {
                end += 1;
            }
            if !is_word_letter(&chars, end) {
                let year = if end - i == 2 { "YY" } else { "YYYY" };
                return Ok(Some(UnknownToken {
                    text: chars[i..end].iter().collect(),
                    instead: (chars[i] == 'y').then(|| year.to_string()),
                }));
            }
        }
        in_word = is_word_letter(&chars, i);
        i += 1;
    }
    Ok(None)
}

/// `LT` and `LTS`, which are the hour in Moment. Here they were the date and a letter,
/// `10/18/2024T`. A `T` with an hour after it stays the letter: `LTHH:mm`.
fn local_clock(chars: &[char], at: usize) -> Option<UnknownToken> {
    let (text, instead) = if starts_with_at(chars, at, "LTS") {
        ("LTS", "HH:mm:ss")
    } else if starts_with_at(chars, at, "LT") && !matches!(chars.get(at + 2), Some('H' | 'h')) {
        ("LT", "HH:mm")
    } else {
        return None;
    };
    Some(UnknownToken {
        text: text.to_string(),
        instead: Some(instead.to_string()),
    })
}

/// The whole run when `token` is only the start of a longer one of the same letter.
///
/// `DDD` is the day of the year in Moment and Java. Here it was read as `DD` and `D` and printed the
/// day twice, `055`; `MMMMM` gave `March3` and `HHH` gave `077`.
fn longer_run(chars: &[char], at: usize, token: &str) -> Option<String> {
    let letter = chars[at];
    if !token.chars().all(|c| c == letter) {
        return None;
    }
    let run: String = chars[at..].iter().take_while(|c| **c == letter).collect();
    (run.len() > token.len()).then_some(run)
}

/// The minutes token of a format that has no other clock in it, or `None`.
///
/// `mm` is minutes, while `%m` and a hand-written `yyyy-mm-dd` mean the month, so the lowercase
/// month is an easy habit to bring in. A format with minutes and neither an hour nor a second
/// beside them almost always means the month, and a date drawn without a time then prints month
/// `00` on every row while the run says nothing. A clock part anywhere in the format, a named one
/// included, means the minutes were meant. Walked the way `check_format` walks, so a bracketed
/// literal is never read as a token.
pub fn minutes_without_clock(format: &str) -> Option<&'static str> {
    // Hours and seconds: the company that makes a minutes token mean minutes.
    const CLOCK_TOKENS: [&str; 5] = ["HH", "H", "ss", "s", "SSS"];
    // The named formats that print no time of day.
    const DATE_ONLY_NAMED: [&str; 3] = ["L", "LL", "ISO"];
    let chars: Vec<char> = format.chars().collect();
    let mut minutes: Option<&'static str> = None;
    let mut i = 0;
    while i < chars.len() {
        if chars[i] == '[' {
            match chars[i + 1..].iter().position(|c| *c == ']') {
                Some(end) => i += end + 2,
                None => return None,
            }
            continue;
        }
        let rest: String = chars[i..].iter().collect();
        if let Some(name) = NAMED_FORMATS.iter().find(|n| rest.starts_with(**n)) {
            if !DATE_ONLY_NAMED.contains(name) {
                return None;
            }
            i += name.chars().count();
            continue;
        }
        if let Some(token) = TOKENS.iter().find(|tk| rest.starts_with(**tk)) {
            if CLOCK_TOKENS.contains(token) {
                return None;
            }
            if minutes.is_none() && (*token == "mm" || *token == "m") {
                minutes = Some(token);
            }
            i += token.chars().count();
            continue;
        }
        i += 1;
    }
    minutes
}

/// How much of a date `format` prints: 1 for the year alone, 2 for the year and the month, 3 for a
/// whole day, then the hour, the minute, the second, and 7 for milliseconds. 0 when what it prints
/// does not name one moment, because a part is left out above one that is there: `DD.MM` could be
/// a day of any year. A two-digit year names no year, and a weekday no date.
///
/// Every locale's `L` and `LL` print a whole day and its `LLL` and `LLLL` the hour and the minute
/// too, so the answer is the same in any language.
pub fn printed_parts(format: &str) -> usize {
    let chars: Vec<char> = format.chars().collect();
    let mut printed = [false; 8];
    let mut i = 0;
    while i < chars.len() {
        if chars[i] == '[' {
            match chars[i + 1..].iter().position(|c| *c == ']') {
                Some(end) => i += end + 2,
                None => return 0,
            }
            continue;
        }
        let rest: String = chars[i..].iter().collect();
        if let Some(name) = NAMED_FORMATS.iter().find(|n| rest.starts_with(**n)) {
            let up_to = match *name {
                "L" | "LL" | "ISO" => 3,
                "ISO_TIME" => 6,
                _ => 5,
            };
            printed[1..=up_to].fill(true);
            i += name.chars().count();
            continue;
        }
        let Some(token) = TOKENS.iter().find(|tk| rest.starts_with(**tk)) else {
            i += 1;
            continue;
        };
        match *token {
            "YYYY" => printed[1] = true,
            "MMMM" | "MMM" | "MM" | "M" => printed[2] = true,
            "DD" | "D" => printed[3] = true,
            "HH" | "H" => printed[4] = true,
            "mm" | "m" => printed[5] = true,
            "ss" | "s" => printed[6] = true,
            "SSS" => printed[7] = true,
            _ => {}
        }
        i += token.chars().count();
    }
    let finest = printed.iter().rposition(|p| *p).unwrap_or(0);
    if printed[1..=finest].iter().all(|p| *p) {
        finest
    } else {
        0
    }
}

/// `value` with every part after the first `parts` at its start: what a cell printing them says.
pub fn keep_parts(value: PlainDateTime, parts: usize) -> PlainDateTime {
    let kept = |at: usize, part: i32, start: i32| if at <= parts { part } else { start };
    PlainDateTime {
        year: kept(1, value.year, 1),
        month: kept(2, value.month, 1),
        day: kept(3, value.day, 1),
        hour: kept(4, value.hour, 0),
        minute: kept(5, value.minute, 0),
        second: kept(6, value.second, 0),
        millisecond: kept(7, value.millisecond, 0),
    }
}

/// Where `letter` first stands outside `[literal text]`.
fn index_outside(format: &str, letter: char) -> Option<usize> {
    let mut literal = false;
    for (i, ch) in format.char_indices() {
        match ch {
            '[' => literal = true,
            ']' => literal = false,
            _ if !literal && ch == letter => return Some(i),
            _ => {}
        }
    }
    None
}

/// Does a locale's long date print the month and then the day, as Lithuanian does?
fn month_leads(long_date: &str) -> bool {
    match (index_outside(long_date, 'M'), index_outside(long_date, 'D')) {
        (Some(month), Some(day)) => month < day,
        _ => false,
    }
}

pub fn format(value: PlainDateTime, pattern: Option<&str>, locale_name: Option<&str>) -> String {
    let locale = locales::resolve(locale_name);
    let expanded = expand(pattern.unwrap_or("L"), locale);
    let chars: Vec<char> = expanded.chars().collect();

    let mut result = String::new();
    // Whether the month stands beside a day: one already rendered, or, in a locale
    // whose own long date puts the month first, one anywhere in the format. `MMMM`
    // reads it to pick between the month's two forms. See `render`.
    let mut beside_day = month_leads(locale.formats[1]) && index_outside(&expanded, 'D').is_some();
    let mut i = 0;
    while i < chars.len() {
        if chars[i] == '[' {
            // An unterminated bracket cannot reach here — `check_format` runs
            // first — so the rest of the string is taken literally rather than
            // failing at the point where nothing can be reported.
            match chars[i + 1..].iter().position(|c| *c == ']') {
                Some(end) => {
                    result.extend(&chars[i + 1..i + 1 + end]);
                    i += end + 2;
                }
                None => {
                    result.extend(&chars[i + 1..]);
                    i = chars.len();
                }
            }
            continue;
        }

        match TOKENS.iter().find(|t| starts_at(&chars, i, t)) {
            Some(token) => {
                result.push_str(&render(token, value, locale, beside_day));
                if *token == "D" || *token == "DD" {
                    beside_day = true;
                }
                i += token.chars().count();
            }
            None => {
                result.push(chars[i]);
                i += 1;
            }
        }
    }
    result
}

fn starts_at(chars: &[char], at: usize, token: &str) -> bool {
    token
        .chars()
        .enumerate()
        .all(|(i, c)| chars.get(at + i) == Some(&c))
}

/// What one named format stands for.
fn named(name: &str, locale: &DateLocale) -> String {
    match name {
        "ISO" => "YYYY-MM-DD".to_string(),
        "ISO_TIME" => "YYYY-MM-DDTHH:mm:ss".to_string(),
        "L" => locale.formats[0].to_string(),
        "LL" => locale.formats[1].to_string(),
        "LLL" => locale.formats[2].to_string(),
        _ => locale.formats[3].to_string(),
    }
}

/// Replace every named format with the tokens it stands for, once.
///
/// These are TOKENS, not whole formats: the reference table documents them beside `YYYY`
/// and `MM`, and a reader who writes `LL [at] HH:mm` is owed the date the table promises.
/// They used to be matched against the WHOLE format string, so `LL` alone worked and
/// `LL HH:mm` printed the literal text `LL 00:00` — the config was accepted, the run
/// succeeded, and the file was wrong.
///
/// Bracketed text is skipped, so `[LL]` stays the letters. The result is not expanded
/// again: a locale's own `LL` is written in plain tokens, and a second pass could only
/// find a name a locale had put there, which would be a loop rather than a feature.
fn expand(pattern: &str, locale: &DateLocale) -> String {
    let chars: Vec<char> = pattern.chars().collect();
    let mut out = String::new();
    let mut i = 0;
    while i < chars.len() {
        if chars[i] == '[' {
            match chars[i + 1..].iter().position(|c| *c == ']') {
                Some(end) => {
                    out.extend(&chars[i..=i + end + 1]);
                    i += end + 2;
                }
                None => {
                    // Left for the caller to report, so the message is the one it always was.
                    out.extend(&chars[i..]);
                    break;
                }
            }
            continue;
        }
        let rest: String = chars[i..].iter().collect();
        match NAMED_FORMATS.iter().find(|name| rest.starts_with(**name)) {
            Some(name) => {
                out.push_str(&named(name, locale));
                i += name.chars().count();
            }
            None => {
                out.push(chars[i]);
                i += 1;
            }
        }
    }
    out
}

/// `beside_day` — whether the month stands in a date rather than on its own.
///
/// Half the world writes the month differently depending on whether a day number
/// stands beside it. Russian says `январь` alone and `15 января 2026` in a date;
/// Polish, Ukrainian, Greek, Czech and Finnish all shift too. English and
/// Hungarian do not, and put the month first anyway.
///
/// `MMMM` renders the in-date form when a day token came BEFORE it, and the
/// standalone form otherwise — the rule the reference applies, read off the
/// format string alone so all five implementations agree:
///
///   D. MMMM YYYY      -> in-date     Czech, Finnish, Russian
///   MMMM D, YYYY      -> standalone  English
///   YYYY. MMMM D.     -> standalone  Hungarian, which wants the nominative
///   dddd, D MMMM YYYY -> in-date     `dddd` is a weekday, not a day number
///
/// A locale whose own long date puts the month BEFORE the day (Lithuanian
/// `2024 m. sausio 5 d.`) takes the in-date form whenever the format holds a day.
fn render(token: &str, v: PlainDateTime, locale: &DateLocale, beside_day: bool) -> String {
    let month = (v.month - 1).clamp(0, 11) as usize;
    match token {
        "YYYY" => pad(v.year, 4),
        "YY" => pad(v.year % 100, 2),
        "MMMM" => match locale.months_in_date {
            Some(in_date) if beside_day => in_date[month].to_string(),
            _ => locale.months[month].to_string(),
        },
        // The same rule one size down: Russian writes `март` alone and `15 мар.` in a date.
        "MMM" => match locale.months_short_in_date {
            Some(in_date) if beside_day => in_date[month].to_string(),
            _ => locale.months_short[month].to_string(),
        },
        "MM" => pad(v.month, 2),
        "M" => v.month.to_string(),
        "DD" => pad(v.day, 2),
        "D" => v.day.to_string(),
        "dddd" => locale.weekdays[weekday(v)].to_string(),
        "ddd" => locale.weekdays_short[weekday(v)].to_string(),
        "HH" => pad(v.hour, 2),
        "H" => v.hour.to_string(),
        "mm" => pad(v.minute, 2),
        "m" => v.minute.to_string(),
        "ss" => pad(v.second, 2),
        "s" => v.second.to_string(),
        "SSS" => pad(v.millisecond, 3),
        // Every value is UTC, so the offset is not read from anywhere.
        "Z" => "+00:00".to_string(),
        "ZZ" => "+0000".to_string(),
        other => other.to_string(),
    }
}

/// Left-padded with zeros to `width`, and never truncated — a five-digit year
/// stays five digits.
fn pad(value: i32, width: usize) -> String {
    let text = value.to_string();
    "0".repeat(width.saturating_sub(text.chars().count())) + &text
}
