//! One pack file as written: the `---` header, if it has one, and the lines under it.
//!
//! The address scan and the loader used to read the header each in its own way, and disagreed about
//! it: one lowercased the keys and skipped comments, the other did not. There is one reader now, and
//! it reads as the reference does: keys in any case, `#` comments and blank lines skipped, blank
//! lines before the first fence allowed, every body line trimmed and the blank ones left out. A
//! header that is never closed takes the whole file, and the body is then empty.

use std::collections::BTreeMap;

const FENCE: &str = "---";

/// Every key a header may hold.
pub(super) const KEYS: [&str; 11] = [
    "address",
    "column",
    "delimiter",
    "description",
    "file",
    "generator",
    "header",
    "inject",
    "locale",
    "weight",
    "weighted",
];

#[derive(Clone, Debug, Default)]
pub(super) struct PackFile {
    pub has_header: bool,
    header: BTreeMap<String, String>,
    /// The first header line nothing reads: its key is not in [`KEYS`], or it has none. An indented
    /// line is the rest of the value above it, and is never one.
    pub stray_line: Option<String>,
    pub values: Vec<String>,
    /// The bytes are in another encoding: the header says where the pack belongs, the rest is lost.
    pub not_utf8: bool,
}

impl PackFile {
    pub fn parse(bytes: Vec<u8>) -> Self {
        match String::from_utf8(bytes) {
            Ok(text) => Self::of(&text),
            Err(e) => Self {
                not_utf8: true,
                ..Self::of(&String::from_utf8_lossy(e.as_bytes()))
            },
        }
    }

    fn of(text: &str) -> Self {
        let lines: Vec<&str> = text.split('\n').collect();
        let first = lines.iter().position(|line| !trim(line).is_empty());
        let Some(open) = first.filter(|&at| trim(lines[at]) == FENCE) else {
            return Self {
                values: body(&lines),
                ..Self::default()
            };
        };
        let mut header = BTreeMap::new();
        let mut stray_line = None;
        for (at, written) in lines.iter().enumerate().skip(open + 1) {
            let line = trim(written);
            if line == FENCE {
                return Self {
                    has_header: true,
                    header,
                    stray_line,
                    values: body(&lines[at + 1..]),
                    ..Self::default()
                };
            }
            if line.is_empty() || line.starts_with('#') {
                continue;
            }
            let (key, value) = line.split_once(':').unwrap_or_default();
            let key = trim(key).to_lowercase();
            if stray_line.is_none() && !KEYS.contains(&key.as_str()) && written.starts_with(line) {
                stray_line = Some(line.to_string());
            }
            if !key.is_empty() {
                header.insert(key, trim(value).to_string());
            }
        }
        Self {
            has_header: true,
            header,
            stray_line,
            ..Self::default()
        }
    }

    pub fn key(&self, name: &str) -> Option<&str> {
        self.header.get(name).map(String::as_str)
    }
}

fn body(lines: &[&str]) -> Vec<String> {
    lines
        .iter()
        .map(|line| trim(line))
        .filter(|line| !line.is_empty())
        .map(str::to_string)
        .collect()
}

/// Without the spaces at either end, as the reference counts spaces: the byte-order mark a Windows
/// editor leaves is one of them, and `str::trim` keeps it.
pub(super) fn trim(text: &str) -> &str {
    text.trim_matches(|c: char| c == '\u{feff}' || (c.is_whitespace() && c != '\u{85}'))
}
