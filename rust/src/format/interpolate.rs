//! `${{Name}}` and `${{Name|upper|mask:xxx}}` inside a `<data>`.
//!
//! The marker itself is configurable through `<env inject="...">`: the `%` in it
//! stands for the name, and everything around it is the delimiter. A config
//! generating shell scripts can set `inject="<<%>>"` and stop fighting with
//! dollar signs.
//!
//! A name that matches no sequence is left exactly as it was written, marker and
//! all. Replacing it with an empty string would hide a typo inside data that
//! still looks well-formed; leaving `${{Gendre}}` in the output makes it obvious
//! on the first row.
//!
//! The other four implementations do the scan with a regular expression. Rust
//! has none in its standard library and this crate takes no dependencies, so it
//! is written out — and the two properties of that regex that a hand-written
//! scan gets wrong by default are called out where they are reproduced: the name
//! is matched **non-greedily**, and `.` does **not** match a newline.

/// What a name resolves to on the row being rendered.
pub trait Lookup {
    fn has(&self, name: &str) -> bool;
    fn value(&self, name: &str) -> String;

    /// A column's elements, when it is a list — a `repeat=` column, a per-row pool's field.
    /// Interpolation prints the joined text and never asks; the list functions of an `if=`
    /// read through the same view, and they want the elements.
    fn list(&self, _name: &str) -> Option<Vec<String>> {
        None
    }
}

use crate::engine::EngineResult;
use crate::format::whitespace::Trimmed;

/// One filter in a reference: a bare word, or `word:arg`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Filter {
    pub kind: String,
    pub arg: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Reference {
    pub name: String,
    pub filters: Vec<Filter>,
}

/// The two halves of an `inject` marker, or `None` when it names nothing.
///
/// The reference reads the shape with `(.+)%(.+)`, whose first group is greedy —
/// so for a marker holding several `%`, the **rightmost** usable one is the slot.
/// Both sides must be non-empty, which is what `+` means on each side.
pub fn split_inject(inject: Option<&str>) -> Option<(&str, &str)> {
    let marker = match inject {
        Some(m) if !m.is_empty() => m,
        _ => "${{%}}",
    };
    // The rightmost `%` that leaves BOTH sides non-empty, which is not the same as
    // the rightmost `%`. Taking the last one and giving up when the suffix came out
    // empty is where this diverged: the reference's regex BACKTRACKS, so on the
    // documented `inject="%{%}%"` it settles on the middle `%` and substitutes,
    // while this took the trailing one, found nothing after it, and left every
    // `%{Name}%` in the output verbatim. Measured before the fix — TypeScript,
    // Python, Java and C# printed the value, Rust printed `%{Id}%`: the same
    // config, different data.
    let (idx, mark) = marker
        .char_indices()
        .rev()
        .find(|&(i, c)| c == '%' && i > 0 && i + c.len_utf8() < marker.len())?;
    let (prefix, rest) = marker.split_at(idx);
    Some((prefix, &rest[mark.len_utf8()..]))
}

/// Whether the text holds any `${{…}}` reference at all — the cheap way out, so
/// a case body of plain literal text costs nothing to resolve.
pub fn has_reference(text: &str, inject: Option<&str>) -> bool {
    let Some((prefix, suffix)) = split_inject(inject) else {
        return false;
    };
    match text.find(prefix) {
        Some(rel) => find_close(text, rel + prefix.len(), suffix).is_some(),
        None => false,
    }
}

pub fn apply(text: &str, inject: Option<&str>, lookup: &dyn Lookup) -> EngineResult<String> {
    // An inject with no `%` names nothing, so there is nothing to substitute.
    let Some((prefix, suffix)) = split_inject(inject) else {
        return Ok(text.to_string());
    };

    let mut out = String::with_capacity(text.len());
    let mut copied = 0usize;
    let mut search = 0usize;

    while let Some(rel) = text[search..].find(prefix) {
        let start = search + rel;
        let content_start = start + prefix.len();

        match find_close(text, content_start, suffix) {
            Some(content_end) => {
                out.push_str(&text[copied..start]);
                let reference = parse_reference(&text[content_start..content_end]);
                if lookup.has(&reference.name) {
                    let value = lookup.value(&reference.name);
                    out.push_str(&filtered(value, &reference.filters)?);
                } else {
                    // Left exactly as written, marker and all.
                    out.push_str(&text[start..content_end + suffix.len()]);
                }
                copied = content_end + suffix.len();
                search = copied;
            }
            None => {
                // No closer for this opener. The regex engine would shift the
                // match start along by one character and try again, so this
                // does the same rather than giving up on the rest of the line.
                search = start + next_char_len(text, start);
            }
        }
    }

    out.push_str(&text[copied..]);
    Ok(out)
}

fn filtered(mut value: String, filters: &[Filter]) -> EngineResult<String> {
    for filter in filters {
        value = super::transforms::apply_filter(&filter.kind, filter.arg.as_deref(), &value)?;
    }
    Ok(value)
}

/// Can the text come out with nothing in it, when `blank` says which columns can be empty?
///
/// Anything written outside a reference is there on every row. A filter may turn an empty cell
/// into something (`csv` prints its quotes, a mask its own characters) and a value into nothing: a
/// `slice` past its end, a `replace` that takes a word away.
pub fn can_print_nothing(text: &str, inject: Option<&str>, blank: &dyn Fn(&str) -> bool) -> bool {
    let Some((prefix, suffix)) = split_inject(inject) else {
        return text.is_empty();
    };
    let mut rest = text;
    while !rest.is_empty() {
        if !rest.starts_with(prefix) {
            return false;
        }
        let Some(end) = find_close(rest, prefix.len(), suffix) else {
            return false;
        };
        let Reference { name, filters } = parse_reference(&rest[prefix.len()..end]);
        let leaves_nothing =
            |value: &str| filtered(value.to_string(), &filters).is_ok_and(|out| out.is_empty());
        let takes_away = |f: &Filter| f.kind == "replace" && erases(f.arg.as_deref().unwrap_or(""));
        if !((blank(&name) && leaves_nothing(""))
            || leaves_nothing("x")
            || filters.iter().any(takes_away))
        {
            return false;
        }
        rest = &rest[end + suffix.len()..];
    }
    true
}

/// A `replace:from,to` with nothing after the comma, or no comma at all.
fn erases(arg: &str) -> bool {
    !arg.contains(',') || arg.ends_with(',')
}

/// The name `text` prints when it is one reference and nothing else, or `None`.
///
/// Filters change the spelling of a value, not which column it comes from.
pub fn sole_reference(text: &str, inject: Option<&str>) -> Option<String> {
    let (prefix, suffix) = split_inject(inject)?;
    let start = text.starts_with(prefix).then_some(prefix.len())?;
    let end = find_close(text, start, suffix)?;
    (end + suffix.len() == text.len()).then(|| parse_reference(&text[start..end]).name)
}

/// Where the name ends: the FIRST `suffix` at least one character along, with no
/// newline in between.
///
/// Two details, both from the pattern the reference compiles:
///
/// * `(.+?)` is non-greedy, so `${{A}}${{B}}` is two references and not one name
///   reading `A}}${{B`. A `find` from the end, or a greedy scan, silently merges
///   every pair of references on a line.
/// * `.` does not match a line break, and JavaScript counts four of them. An
///   unclosed `${{` therefore stops at the end of its line instead of swallowing
///   the rest of the file.
fn find_close(text: &str, content_start: usize, suffix: &str) -> Option<usize> {
    let mut at = content_start;
    let mut seen_one = false;
    loop {
        if seen_one && text[at..].starts_with(suffix) {
            return Some(at);
        }
        let c = text[at..].chars().next()?;
        if matches!(c, '\n' | '\r' | '\u{2028}' | '\u{2029}') {
            return None;
        }
        at += c.len_utf8();
        seen_one = true;
    }
}

/// The names a text refers to, in the order it reads, for a check that they exist.
pub fn names_in(text: &str, inject: &str) -> Vec<String> {
    let mut names = Vec::new();
    let Some((prefix, suffix)) = split_inject(Some(inject)) else {
        return names;
    };
    let mut search = 0usize;
    while let Some(rel) = text[search..].find(prefix) {
        let start = search + rel;
        let content_start = start + prefix.len();
        search = match find_close(text, content_start, suffix) {
            Some(content_end) => {
                names.push(parse_reference(&text[content_start..content_end]).name);
                content_end + suffix.len()
            }
            None => start + next_char_len(text, start),
        };
    }
    names
}

/// What is wrong with an `inject` pattern, in words, or `None` when it can be used.
///
/// The renderer splits it on `(.+)%(.+)`, so it needs one `%` with text on BOTH sides. A pattern that
/// cannot be split stops interpolation altogether, and every reference reaches the output as it is
/// written. Asked of `<env inject=>` and of a pack header's `inject:` alike.
pub fn inject_fault(pattern: &str) -> Option<String> {
    let holes = pattern
        .char_indices()
        .filter(|&(at, c)| c == '%' && at > 0 && at + 1 < pattern.len())
        .count();
    match holes {
        1 => None,
        0 if pattern.contains('%') => Some(format!(
            "inject pattern \"{pattern}\" has nothing on both sides of its \"%\" — interpolation \
             will never match"
        )),
        0 => Some(format!(
            "inject pattern \"{pattern}\" has no \"%\" placeholder — interpolation will never match"
        )),
        _ => Some(format!(
            "inject pattern \"{pattern}\" marks {holes} holes — one marker has room for one"
        )),
    }
}

fn next_char_len(text: &str, at: usize) -> usize {
    text[at..].chars().next().map_or(1, char::len_utf8)
}

/// The filters of a reference as they are written, for the renderer and the
/// validator alike.
///
/// A space is part of an argument — `replace:_, ` puts one in — except the one
/// that only lays the reference out: one before the next `|`, and one before the
/// closing braces when the reference opens with a space too, as
/// `${{ Name | upper }}` does.
pub fn filter_texts(raw: &str) -> Vec<&str> {
    let pieces: Vec<&str> = raw.split('|').skip(1).collect();
    let last = pieces.len().saturating_sub(1);
    let padded = raw.starts_with(' ');
    pieces
        .iter()
        .enumerate()
        .map(|(i, piece)| match piece.strip_suffix(' ') {
            Some(text) if i < last || padded => text,
            _ => piece,
        })
        .collect()
}

/// Filters whose argument is text, where a space is a character like any other.
const TEXT_ARGUMENT: [&str; 3] = ["mask", "replace", "group"];

/// `NAME ( "|" filter )*`, where a filter is a bare word or `word:arg`.
///
/// The argument runs to the next `|`, which is why a mask pattern may contain
/// anything but a pipe.
pub fn parse_reference(raw: &str) -> Reference {
    let name = raw.split('|').next().unwrap_or("").trimmed().to_string();
    let mut filters = Vec::new();
    for piece in filter_texts(raw) {
        match piece.find(':') {
            None => {
                let bare = piece.trimmed();
                if !bare.is_empty() {
                    filters.push(Filter {
                        kind: bare.to_string(),
                        arg: None,
                    });
                }
            }
            Some(colon) => {
                let kind = piece[..colon].trimmed();
                if !kind.is_empty() {
                    let arg = &piece[colon + 1..];
                    let arg = if TEXT_ARGUMENT.contains(&kind) {
                        arg
                    } else {
                        arg.trimmed()
                    };
                    filters.push(Filter {
                        kind: kind.to_string(),
                        arg: Some(arg.to_string()),
                    });
                }
            }
        }
    }
    Reference { name, filters }
}
