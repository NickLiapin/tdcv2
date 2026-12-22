//! Which branch of a `<switch>` a row takes — one answer for every engine.

use std::collections::HashMap;

use crate::model::{Case, Switch};

/// The branches of one `<switch>`, `<default>` being the last, by the value of its subject.
#[derive(Clone, Debug)]
pub struct Branches {
    entry_of: HashMap<String, i32>,
    /// Where a value no entry names goes: `<default>`, or −1 without one.
    otherwise: i32,
    count: usize,
}

impl Branches {
    pub fn of(sw: &Switch) -> Self {
        let mut entry_of = HashMap::new();
        for (k, entry) in sw.entries.iter().enumerate() {
            for key in &entry.keys {
                // The first entry that names a value has it.
                entry_of.entry(key.clone()).or_insert(k as i32);
            }
        }
        let entries = sw.entries.len();
        Self {
            entry_of,
            otherwise: if sw.fallback.is_some() {
                entries as i32
            } else {
                -1
            },
            count: entries + usize::from(sw.fallback.is_some()),
        }
    }

    /// How many branches there are, `<default>` included.
    pub fn count(&self) -> usize {
        self.count
    }

    /// The branch a subject's value falls to, −1 for none.
    pub fn at(&self, value: &str) -> i32 {
        self.entry_of.get(value).copied().unwrap_or(self.otherwise)
    }
}

/// Every branch's body in branch order, with the name its streams carry: `sw0`, `sw1` …, and
/// `swdef` for `<default>`.
pub fn bodies(sw: &Switch) -> impl Iterator<Item = (String, &Case)> {
    sw.entries
        .iter()
        .enumerate()
        .map(|(k, entry)| (format!("sw{k}"), &entry.value))
        .chain(sw.fallback.iter().map(|case| ("swdef".to_string(), case)))
}
