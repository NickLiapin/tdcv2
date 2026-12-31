//! What is wrong with a pack before its body is read: the encoding of the file, a line of the header
//! nothing reads, or a key this pack has no use for.
//!
//! Such a line used to pass without a word, and the pack ran as if it had not been written: a
//! misspelt `wieght:` drew a uniform list, and `weighted: yes` drew the counts with the values.

use super::pack_file::{PackFile, KEYS};
use crate::errors::closest_match;
use crate::format::plain_text::not_utf8;
use crate::format::whitespace::trim;

/// What a key works on. Without one of these it does nothing.
const WORKS_ON: [(&str, &[&str]); 5] = [
    ("column", &["file"]),
    ("weight", &["file"]),
    ("header", &["file"]),
    ("delimiter", &["file", "weighted"]),
    ("inject", &["generator"]),
];

const IDLE_IN_A_GENERATOR: [&str; 6] = [
    "file",
    "weighted",
    "column",
    "weight",
    "header",
    "delimiter",
];

/// `weighted:` as a flag, read the way `header:` is, or `None` when it is no flag at all.
pub(super) fn weighted_flag(value: Option<&str>) -> Option<bool> {
    match value.map(str::to_lowercase).as_deref() {
        Some("true" | "1") => Some(true),
        None | Some("false" | "0") => Some(false),
        Some(_) => None,
    }
}

/// The sentence for the entry, or `None` when the file is text and its whole header is read.
pub(super) fn header_fault(file: &str, read: &PackFile) -> Option<String> {
    if read.not_utf8 {
        return Some(format!("data-pack file {}", not_utf8(file)));
    }
    let said = format!("data-pack file \"{file}\" has ");
    if let Some(line) = &read.stray_line {
        return Some(said + &stray(line));
    }
    let Some(weighted) = weighted_flag(read.key("weighted")) else {
        let written = read.key("weighted").unwrap_or("");
        return Some(format!(
            "{said}\"weighted: {written}\" in its header — write true or false"
        ));
    };
    let has = |key: &str| {
        if key == "weighted" {
            weighted
        } else {
            read.key(key).is_some()
        }
    };
    let nothing = |key: &str, why: String| {
        Some(format!(
            "{said}the header key \"{key}\", which does nothing {why}"
        ))
    };
    // A generator reads its body and nothing else; a table is read from its file.
    if has("generator") {
        if let Some(idle) = IDLE_IN_A_GENERATOR.into_iter().find(|key| has(key)) {
            return nothing(idle, format!("beside {}", shown("generator")));
        }
    }
    if has("file") && weighted {
        return nothing("weighted", format!("beside {}", shown("file")));
    }
    let (key, on) = WORKS_ON
        .into_iter()
        .find(|(key, on)| has(key) && !on.iter().any(|name| has(name)))?;
    let wanted: Vec<String> = on.iter().map(|name| shown(name)).collect();
    nothing(key, format!("without {}", wanted.join(" or ")))
}

fn shown(key: &str) -> String {
    match key {
        "weighted" => "\"weighted: true\"".to_string(),
        other => format!("\"{other}:\""),
    }
}

fn stray(line: &str) -> String {
    let Some((key, _)) = line.split_once(':') else {
        return format!("a header line that is not \"key: value\": \"{line}\"");
    };
    let key = trim(key);
    let near = closest_match(&key.to_lowercase(), &KEYS.map(str::to_string));
    if near.is_empty() {
        format!(
            "an unknown header key \"{key}\" — a pack reads {}; start a note with # and indent the \
             rest of a long value",
            KEYS.join(", ")
        )
    } else {
        format!("an unknown header key \"{key}\" — did you mean \"{near}\"?")
    }
}
