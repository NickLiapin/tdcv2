//! What a generator pack reaches: every pack its body draws from, and every pack behind those.
//!
//! Two questions need that walk. Can the pack run at all — does each address exist, and does none of
//! them lead back to where the walk started? And does its value belong to a whole column — a share
//! is declared, or a weighted list is drawn, however many packs away?
//!
//! Both depend on the run's LOCALE: a body that draws `person.lastName` draws another file under
//! `ru` than under `en`. The question that a guess got wrong before: twelve shipped full-name packs
//! printed "Nagy László" on every row, because a body that says `value="hu.person.lastName"` does not
//! say the list on the other end carries weights.

use crate::format::whitespace;
use std::cell::RefCell;
use std::collections::HashMap;

use super::pack_body::Draw;
use super::{body_check, template_paths, DataPacks, Entry};

/// What the walk looks for behind an address.
#[derive(Clone, Copy, PartialEq, Eq, Hash)]
pub(super) enum Sought {
    /// A share, declared by a body or carried by a weighted list.
    Share,
    /// A weighted choice in an advanced_regex, `(?%{70:RU;30:US})`.
    Choice,
}

impl Sought {
    fn is_in(self, entry: &Entry) -> bool {
        let body = entry.body.as_ref();
        match self {
            Sought::Share => entry.weighted() || body.is_some_and(|body| body.declares_share),
            Sought::Choice => body.is_some_and(|body| body.weighted_choice),
        }
    }
}

type Request = (String, String);

/// What each walk answered, by the address and the locale it started from.
#[derive(Default)]
pub(super) struct Known {
    faults: RefCell<HashMap<Request, Option<String>>>,
    bodies: RefCell<HashMap<Request, Option<String>>>,
    reached: RefCell<HashMap<(Sought, String, String), bool>>,
}

/// Why the pack at a whole address cannot be used. An address with nothing behind it is no fault of a
/// pack.
pub(super) fn fault(packs: &DataPacks, address: &str, locale: &str) -> Option<String> {
    let key = (address.to_string(), locale.to_string());
    if let Some(known) = packs.reach.faults.borrow().get(&key) {
        return known.clone();
    }
    let found = packs
        .find(address)
        .and_then(|entry| fault_of(packs, &entry, locale, &mut Vec::new()));
    packs.reach.faults.borrow_mut().insert(key, found.clone());
    found
}

fn fault_of(
    packs: &DataPacks,
    entry: &Entry,
    locale: &str,
    trail: &mut Vec<String>,
) -> Option<String> {
    if entry.unusable.is_some() {
        return entry.unusable.clone();
    }
    let own = fault_in_body(packs, entry, locale);
    if own.is_some() {
        return own;
    }
    trail.push(entry.address.clone());
    let found = draws_of(entry)
        .iter()
        .find_map(|draw| fault_of_draw(packs, entry, draw, locale, trail));
    trail.pop();
    found
}

fn fault_in_body(packs: &DataPacks, entry: &Entry, locale: &str) -> Option<String> {
    let key = (entry.address.clone(), locale.to_string());
    if let Some(known) = packs.reach.bodies.borrow().get(&key) {
        return known.clone();
    }
    // Answered first: two packs that draw from each other ask about each other.
    packs.reach.bodies.borrow_mut().insert(key.clone(), None);
    let found = body_check::fault(packs, entry, locale);
    packs.reach.bodies.borrow_mut().insert(key, found.clone());
    found
}

fn fault_of_draw(
    packs: &DataPacks,
    entry: &Entry,
    draw: &Draw,
    locale: &str,
    trail: &mut Vec<String>,
) -> Option<String> {
    let inside = locale_of(draw, locale);
    let target = packs.resolve(&draw.address, inside);
    if let Some(back) = trail.iter().position(|open| *open == target) {
        return Some(format!(
            "generator reference cycle: {} → {target}",
            trail[back..].join(" → ")
        ));
    }
    if let Some(next) = packs.find(&target) {
        return fault_of(packs, &next, locale, trail);
    }
    if template_paths::BUILTIN.contains(&draw.address.as_str()) {
        return None;
    }
    Some(if template_paths::is_known(&draw.address, packs) {
        format!(
            "generator \"{}\" references \"{}\", which has no data for locale \"{inside}\"",
            entry.address, draw.address
        )
    } else {
        format!(
            "generator \"{}\" references unknown address \"{}\"",
            entry.address, draw.address
        )
    })
}

/// Whether the pack at a whole address is a GENERATOR that reaches what is sought, its own or that of
/// a pack it draws from.
///
/// A share is a plan for a COLUMN. Asked for one row, the plan covers a column of one and the row
/// goes to the largest share, every time and for every seed. A plain LIST answers no even when it is
/// weighted: whoever draws one lays its quota out already. Which rows reach a weighted choice is
/// known only as the pattern is walked, so no engine but the in-memory one can keep its shares, in a
/// pack as outside one.
pub(super) fn generator_reaches(
    packs: &DataPacks,
    address: &str,
    locale: &str,
    sought: Sought,
) -> bool {
    packs.find(address).is_some_and(|entry| {
        entry.body.is_some() && reaches(packs, &entry, locale, sought, &mut Vec::new())
    })
}

fn reaches(
    packs: &DataPacks,
    entry: &Entry,
    locale: &str,
    sought: Sought,
    visiting: &mut Vec<String>,
) -> bool {
    if sought.is_in(entry) {
        return true;
    }
    let key = (sought, entry.address.clone(), locale.to_string());
    if let Some(known) = packs.reach.reached.borrow().get(&key) {
        return *known;
    }
    // A circle is reported on its own, so here it only has to end.
    if visiting.contains(&entry.address) {
        return false;
    }
    visiting.push(entry.address.clone());
    let answer = draws_of(entry).iter().any(|draw| {
        packs
            .find(&packs.resolve(&draw.address, locale_of(draw, locale)))
            .is_some_and(|next| reaches(packs, &next, locale, sought, visiting))
    });
    visiting.pop();
    packs.reach.reached.borrow_mut().insert(key, answer);
    answer
}

fn draws_of(entry: &Entry) -> &[Draw] {
    entry.body.as_ref().map_or(&[], |body| &body.draws)
}

/// The locale one draw is read in: its own `local=`, or the run's.
fn locale_of<'a>(draw: &'a Draw, locale: &'a str) -> &'a str {
    draw.local
        .as_deref()
        .map(whitespace::trim)
        .filter(|local| !local.is_empty())
        .unwrap_or(locale)
}
