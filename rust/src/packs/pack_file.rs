//! One pack file as written: the `---` header, if it has one, and the lines under it.
//!
//! The address scan and the loader used to read the header each in its own way, and disagreed about
//! it: one lowercased the keys and skipped comments, the other did not. There is one reader now, and
//! it reads as the reference does: keys in any case, `#` comments and blank lines skipped, blank
//! lines before the first fence allowed, every body line trimmed and the blank ones left out. A
//! header that is never closed takes the whole file, and the body is then empty.

use std::collections::BTreeMap;

const FENCE: &str = "---";

#[derive(Clone, Debug, Default)]
pub(super) struct PackFile {
    pub has_header: bool,
    header: BTreeMap<String, String>,
    pub values: Vec<String>,
}

impl PackFile {
    pub fn parse(lines: &[String]) -> Self {
        let first = lines.iter().position(|line| !trim(line).is_empty());
        let Some(open) = first.filter(|&at| trim(&lines[at]) == FENCE) else {
            return Self {
                values: body(lines),
                ..Self::default()
            };
        };
        let mut header = BTreeMap::new();
        for (at, line) in lines.iter().enumerate().skip(open + 1) {
            let line = trim(line);
            if line == FENCE {
                return Self {
                    has_header: true,
                    header,
                    values: body(&lines[at + 1..]),
                };
            }
            if line.starts_with('#') {
                continue;
            }
            if let Some((key, value)) = line.split_once(':') {
                let key = trim(key).to_lowercase();
                if !key.is_empty() {
                    header.insert(key, trim(value).to_string());
                }
            }
        }
        Self {
            has_header: true,
            header,
            values: Vec::new(),
        }
    }

    pub fn key(&self, name: &str) -> Option<&str> {
        self.header.get(name).map(String::as_str)
    }
}

fn body(lines: &[String]) -> Vec<String> {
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
