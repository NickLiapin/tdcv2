//! The parameters of a pack address with a column in it: `person.${{Gender}}.firstName`.
//!
//! Which pack a row takes is known only when the row is, so nobody asked whether an attribute
//! means anything there: `decimals="2"` did nothing and said nothing, while on
//! `person.male.firstName` it is refused. The packs such an address CAN name are known now. An
//! attribute that none of them takes is refused in the same words. One that some take and others
//! do not is left alone: the rows that name the first kind get what the config asks for.

use std::collections::BTreeMap;

use super::tables::BUILTIN_TEMPLATE_PARAMS;
use crate::packs::dynamic_address::{fits, packs_named, pieces_of};
use crate::packs::DataPacks;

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
