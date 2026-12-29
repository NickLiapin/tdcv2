//! A run of 0 rows, as `<before>`, `<after>` and `<assert that=>` read it.
//!
//! Those are the only readers such a run has, and there is no row for them to read: every column
//! is blank. Without this a streaming column answered for row 1, which the run does not have, and
//! a column held in memory had no cell to give at all.

use std::collections::BTreeMap;

/// The cell a column shows where a fixture or an assertion asks for one. The built-ins say that
/// nothing was counted and that no row is the first.
pub fn cell(name: &str) -> Option<String> {
    match name {
        "_count" | "_total" => Some("0".to_string()),
        "_first" | "_last" => Some("false".to_string()),
        _ => None,
    }
}

/// The columns of the in-memory engine; none of them is a list.
pub fn cells<'a>(names: impl Iterator<Item = &'a String>) -> BTreeMap<String, Vec<Option<String>>> {
    names.map(|name| (name.clone(), vec![cell(name)])).collect()
}
