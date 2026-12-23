//! The parameters of a pack address with a column in it: `person.${{Gender}}.firstName`.
//!
//! Which pack a row takes is known only when the row is, so nobody asked whether an attribute
//! means anything there: `decimals="2"` did nothing and said nothing, while on
//! `person.male.firstName` it is refused. The packs such an address CAN name are known now. An
//! attribute that none of them takes is refused in the same words. One that some take and others
//! do not is left alone: the rows that name the first kind get what the config asks for.

use std::collections::BTreeMap;

use super::tables::BUILTIN_TEMPLATE_PARAMS;
use crate::packs::{base_locale, DataPacks};

/// The text around each `${{…}}` of an address.
fn pieces_of(address: &str) -> Vec<&str> {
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
fn fits(text: &str, pieces: &[&str]) -> bool {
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
fn packs_named(packs: &DataPacks, pieces: &[&str], locale: &str) -> Vec<String> {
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

/// What the packs an address can name take between them.
pub(super) struct Taken {
    pub declared: Vec<String>,
    /// The widths every pack that takes the parameter agrees on. Anything else is no fact here.
    pub widths: BTreeMap<String, usize>,
}

/// `None` when there is no pack to ask, or one nobody can read: that says nothing about its
/// parameters, and the run names the address itself.
pub(super) fn taken(packs: &DataPacks, address: &str, locale: &str) -> Option<Taken> {
    let pieces = pieces_of(address);
    let named = packs_named(packs, &pieces, locale);
    if named.is_empty() {
        return None;
    }
    let mut declared: Vec<String> = BUILTIN_TEMPLATE_PARAMS
        .iter()
        .filter(|(name, _)| fits(name, &pieces))
        .flat_map(|(_, params)| params.iter().map(|p| (*p).to_string()))
        .collect();
    let mut seen: BTreeMap<String, Option<usize>> = BTreeMap::new();
    for pack in &named {
        let widths = packs.parameter_widths(pack, locale);
        for name in packs.parameter_names(pack, locale)? {
            let width = widths.get(&name).copied();
            seen.entry(name.clone())
                .and_modify(|known| *known = known.filter(|_| *known == width))
                .or_insert(width);
            declared.push(name);
        }
    }
    let widths = seen
        .into_iter()
        .filter_map(|(name, width)| Some((name, width?)))
        .collect();
    Some(Taken {
        declared: crate::sequence::bound_columns::without_repeats(declared),
        widths,
    })
}
