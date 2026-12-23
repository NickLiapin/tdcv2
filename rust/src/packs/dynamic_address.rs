//! Which packs an address with a column in it — `person.${{Gender}}.firstName` — CAN name.
//!
//! The pack a row takes is known only when the row is. Some questions come before the first row:
//! does any of them take this parameter, and can any of them not be built a row at a time?

use super::{base_locale, DataPacks};
use crate::model::Gen;

/// A `<gen type="template">` whose address a column completes.
pub fn is_dynamic_template(gen: &Gen) -> bool {
    gen.gen_type == "template" && gen.attr_or("value", "").contains("${{")
}

/// The text around each `${{…}}` of an address.
pub fn pieces_of(address: &str) -> Vec<&str> {
    let mut pieces = Vec::new();
    let mut rest = address;
    let mut from = 0;
    while let Some(open) = rest[from..].find("${{").map(|at| at + from) {
        let inner = &rest[open + 3..];
        match inner
            .find('}')
            .filter(|&end| inner[end..].starts_with("}}"))
        {
            Some(end) => {
                pieces.push(&rest[..open]);
                rest = &inner[end + 2..];
                from = 0;
            }
            None => from = open + 3,
        }
    }
    pieces.push(rest);
    pieces
}

/// Whether `text` is the address with something, or nothing, written where each column stands.
pub fn fits(text: &str, pieces: &[&str]) -> bool {
    let [first, middle @ .., last] = pieces else {
        return false;
    };
    let Some(mut rest) = text.strip_prefix(first) else {
        return false;
    };
    for piece in middle {
        match rest.find(piece) {
            Some(hit) => rest = &rest[hit + piece.len()..],
            None => return false,
        }
    }
    rest.ends_with(last)
}

/// Every loaded pack the address can name, as the run looks one up: whole, or behind a locale.
/// In the order of the alphabet, which is the one [`DataPacks::address_list`] keeps.
pub fn packs_named(packs: &DataPacks, pieces: &[&str], locale: &str) -> Vec<String> {
    let prefixes: Vec<String> = [Some(locale), base_locale(locale)]
        .into_iter()
        .flatten()
        .map(|name| format!("{name}."))
        .collect();
    packs
        .address_list()
        .iter()
        .filter(|address| {
            let behind = |prefix: &String| address.strip_prefix(prefix.as_str());
            fits(address, pieces)
                || prefixes
                    .iter()
                    .filter_map(behind)
                    .any(|rest| fits(rest, pieces))
        })
        .cloned()
        .collect()
}
