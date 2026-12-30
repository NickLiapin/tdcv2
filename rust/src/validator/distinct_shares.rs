//! TDC345: a `<distinct>` whose members cannot all keep the shares they write.
//!
//! Members are dealt together, and every `percent=` stays exact as long as an arrangement exists. Two
//! things take it away, and both are in the config before the run. A text asked for on more rows
//! than there are, on all of them or on those a `parent=`, an `if=` or a `<case>` picks: on some row
//! two members have to hold it, or one is left with nothing to print. And a member on rows that no
//! plain list tells: it is dealt on its own, and where it meets another one is drawn again. The run
//! still keeps the members different, so this is a warning.
//!
//! Only the lists and cases the config writes are read. A file or a pack is left to the run.

use std::collections::{BTreeSet, HashMap, HashSet};
use std::sync::Arc;

use crate::distribution::deck;
use crate::distribution::joint_deal::CardTexts;
use crate::engine::distinct_shares::{
    sources_of, sources_of_field, Place, PlainLists, Source, Whereabouts,
};
use crate::engine::memory::{split_text, Listed};
use crate::engine::EngineResult;
use crate::model::{Gen, SequenceSpec};
use crate::parser::ast::{Element, Kind};
use crate::parser::config_builder;

/// One member of a group: the name it is written under, and its decks.
struct Member {
    name: String,
    sources: Vec<Held>,
}

/// A deck of a member, where it stands, and the part of its rows on which it prints each text.
struct Held {
    source: Source,
    stands: Whereabouts,
    shares: Shares,
}

impl Held {
    /// Is it dealt over every row?
    fn is_whole(&self) -> bool {
        self.source.rows.is_empty()
    }

    fn place(&self) -> Option<&Place> {
        match &self.stands {
            Whereabouts::At(place) => Some(place),
            Whereabouts::Unread | Whereabouts::Unsaid => None,
        }
    }
}

/// A warning's message and hint.
type Said = (String, String);

/// One warning, and the `<distinct>` it is about.
pub(super) struct Problem<'e> {
    pub group: &'e Element,
    pub message: String,
    pub hint: String,
}

/// Every `<distinct>` of an `<env>` or a `<pool>`: around sequences, and inside each of them.
pub(super) fn check<'e>(container: &'e Element, inject: &str) -> Vec<Problem<'e>> {
    let mut found = Vec::new();
    // What cannot be read is another check's to report.
    if let Ok(body) = config_builder::pool(container) {
        let groups = body.uniq_groups.iter().chain(&body.distinct_groups);
        let grouped: BTreeSet<&String> = groups.flatten().collect();
        let moved = |name: &str| grouped.iter().any(|member| *member == name);
        let sequences: Vec<&SequenceSpec> = body.sequences.iter().collect();
        let specs = Specs {
            sequences: &sequences,
            lists: PlainLists::new(&sequences, &moved, &written),
            inject,
        };
        specs.inside(container, &mut found);
    }
    found
}

struct Specs<'s> {
    sequences: &'s [&'s SequenceSpec],
    lists: PlainLists<'s>,
    inject: &'s str,
}

impl Specs<'_> {
    fn inside<'e>(&self, wrapper: &'e Element, found: &mut Vec<Problem<'e>>) {
        for el in open_children(wrapper) {
            match el.name.as_str() {
                "pool" => found.append(&mut check(el, self.inject)),
                "distinct" => {
                    let columns = names_in(el, &["sequence", "mix", "switch"]);
                    found.extend(self.report(el, &self.members(columns)));
                    self.inside(el, found);
                }
                "uniq" => self.inside(el, found),
                "sequence" => {
                    let sequence = el.attr_value("name").unwrap_or_default();
                    for group in open_children(el).filter(|group| group.name == "distinct") {
                        let fields = names_in(group, &["gen"]);
                        found.extend(self.report(group, &self.fields(sequence, fields)));
                    }
                }
                _ => {}
            }
        }
    }

    fn members(&self, names: Vec<String>) -> Vec<Member> {
        let read = |spec: &SequenceSpec, _: &str| sources_of(spec, self.inject, &written);
        let named = names.into_iter();
        named
            .map(|name| self.member(name.clone(), name, read))
            .collect()
    }

    fn fields(&self, sequence: &str, names: Vec<String>) -> Vec<Member> {
        let read = |spec: &SequenceSpec, field: &str| sources_of_field(spec, field, &written);
        let named = names.into_iter();
        named
            .map(|name| self.member(sequence.to_string(), name, read))
            .collect()
    }

    fn member(
        &self,
        sequence: String,
        name: String,
        read: impl Fn(&SequenceSpec, &str) -> EngineResult<Vec<Source>>,
    ) -> Member {
        // The last of two sequences of one name, as a table of them by name keeps.
        let spec = self
            .sequences
            .iter()
            .rev()
            .find(|spec| spec.name == sequence);
        let sources = spec.and_then(|spec| read(spec, &name).ok());
        let held = |source: Source| {
            let stands = self.lists.place_of(&source);
            let shares = text_shares(&source);
            Held {
                source,
                stands,
                shares,
            }
        };
        Member {
            name,
            sources: sources.unwrap_or_default().into_iter().map(held).collect(),
        }
    }

    /// One warning a group: a text with no room, or else two members dealt apart.
    fn report<'e>(&self, group: &'e Element, members: &[Member]) -> Option<Problem<'e>> {
        let said = overfull(members)
            .or_else(|| crowded_out(members))
            .or_else(|| dealt_apart(members));
        let (message, hint) = said?;
        Some(Problem {
            group,
            message,
            hint,
        })
    }
}

/// The values and the weights of a list the config writes.
fn written(gen: &Gen) -> EngineResult<Option<Listed>> {
    if gen.gen_type != "text" || gen.attr("order") == Some("sequential") {
        return Ok(None);
    }
    let values = split_text(gen.attr_or("value", ""));
    let weights = deck::percent_weights(gen.attr("percent"), values.len())?;
    Ok(Some((Arc::new(values), weights)))
}

fn open_children(element: &Element) -> impl Iterator<Item = &Element> {
    let children = element.children.iter();
    children.filter(|child| child.kind == Kind::OpenClose)
}

/// The names of the elements of these tags written in this group.
fn names_in(group: &Element, tags: &[&str]) -> Vec<String> {
    let children = group.children.iter().filter(|child| {
        matches!(child.kind, Kind::OpenClose | Kind::SelfClosing)
            && tags.contains(&child.name.as_str())
    });
    children
        .filter_map(|child| child.attr_value("name"))
        .filter(|name| !name.is_empty())
        .map(str::to_string)
        .collect()
}

/// The text the members ask for on more rows than there are, the most crowded of them.
fn overfull(members: &[Member]) -> Option<Said> {
    /// The decks over the same rows, and the part of those rows each stands on.
    type Together<'m> = Vec<(&'m Held, f64)>;
    let mut by_rows: Vec<(&[String], Together)> = Vec::new();
    let mut hold = |rows, held, part| match by_rows.iter_mut().find(|(over, _)| *over == rows) {
        Some((_, together)) => together.push((held, part)),
        None => by_rows.push((rows, vec![(held, part)])),
    };
    for held in members.iter().flat_map(|member| &member.sources) {
        hold(&held.source.rows, held, 1.0);
        // Beside the members on every row it takes the part of the run it stands on.
        if let Some(place) = held.place().filter(|_| !held.is_whole()) {
            hold(&[], held, part_of_run(place));
        }
    }
    let mut worst: Option<(String, f64)> = None;
    for (_, together) in by_rows {
        if together.len() < 2 || !together.iter().any(|(held, _)| held.source.asked) {
            continue;
        }
        let mut shares = Shares::default();
        for (held, part) in together {
            for (text, share) in &held.shares.of {
                shares.add(text.clone(), share * part);
            }
        }
        for (text, share) in shares.of {
            // A sum of fractions: a hair over one is one.
            if share > worst.as_ref().map_or(1.0, |(_, most)| *most) + 1e-9 {
                worst = Some((text, share));
            }
        }
    }
    worst.map(|(text, share)| no_room_for(&text, share, ""))
}

/// Said of a text the members ask for on more than all of the rows; `place` names those rows.
fn no_room_for(text: &str, share: f64, place: &str) -> Said {
    let percent = percent_of(share);
    (
        format!(
            "{place}the members of this <distinct> ask for \"{text}\" on {percent}% of the rows \
             between them, so their shares cannot all be kept"
        ),
        "Only one member of a row can hold a text, so its shares may add up to 100% at most. \
         Lower one of them, or take the text out of one member."
            .to_string(),
    )
}

/// The same on the rows some members stand on: a text asked for on more of them than there are, or
/// a member on every row whose texts the others hold so often there that it runs out of them.
fn crowded_out(members: &[Member]) -> Option<Said> {
    let narrow = members.iter().flat_map(|member| &member.sources);
    let placed: Vec<(&Held, &Place, f64)> = narrow
        .filter(|held| !held.is_whole())
        .filter_map(|held| {
            let place = held.place()?;
            Some((held, place, part_of_run(place)))
        })
        .collect();
    for (_, place, part) in placed.iter().filter(|(_, _, part)| *part != 0.0) {
        // The least part of these rows on which the others hold each text.
        let mut held = Shares::default();
        for (other, _, wider) in placed.iter().filter(|(_, wide, _)| is_within(place, wide)) {
            for (text, share) in &other.shares.of {
                held.add(text.clone(), (1.0 - (1.0 - share) * wider / part).max(0.0));
            }
        }
        let rows = format!("where \"{}\" is {}, ", place.list.column, named(place));
        if let Some((text, share)) = held.of.iter().find(|(_, share)| *share > 1.0 + 1e-9) {
            return Some(no_room_for(text, *share, &rows));
        }
        for Member { name, sources } in members {
            let Some(whole) = sources.first().filter(|whole| whole.is_whole()) else {
                continue;
            };
            let mut room = 0.0;
            for (text, share) in &whole.shares.of {
                room += (1.0 - held.share_of(text)).max(0.0).min(share / part);
            }
            if room > 1.0 - 1e-9 {
                continue;
            }
            let percent = percent_of(room);
            return Some((
                format!(
                    "{rows}the other members of this <distinct> leave \"{name}\" enough texts \
                     for {percent}% of the rows only, so a share moves"
                ),
                format!(
                    "Every row needs a text for each member that no other member holds there. \
                     Give \"{name}\" more texts, or lower the shares of the others on those rows."
                ),
            ));
        }
    }
    None
}

/// The values of a place, in the order the list writes them.
fn named(place: &Place) -> String {
    let mut seen = HashSet::new();
    let values = place.list.values.iter();
    let values = values.filter(|value| place.values.contains(*value) && seen.insert(*value));
    let quoted: Vec<String> = values.map(|value| format!("\"{value}\"")).collect();
    quoted.join(" or ")
}

/// Is every row of one place a row of the other?
fn is_within(one: &Place, other: &Place) -> bool {
    one.list.column == other.list.column && one.values.is_subset(&other.values)
}

fn percent_of(share: f64) -> f64 {
    (share * 10_000.0 + 0.5).floor() / 100.0
}

/// The part of the run's rows a place takes.
fn part_of_run(place: &Place) -> f64 {
    let Ok(shape) = deck::deck_shape(&place.list.weights) else {
        return 0.0;
    };
    let cards = place.list.values.iter().zip(&shape.a);
    let taken = cards.filter(|(value, _)| place.values.contains(*value));
    taken.map(|(_, weight)| *weight).sum::<u64>() as f64 / shape.s as f64
}

/// Two members that can print the same text, one of them on rows that no list tells.
fn dealt_apart(members: &[Member]) -> Option<Said> {
    for (w, whole) in members.iter().enumerate() {
        for (p, part) in members.iter().enumerate() {
            let Some(text) = common_text(whole, part).filter(|_| p != w) else {
                continue;
            };
            let (whole, part) = (&whole.name, &part.name);
            return Some((
                format!(
                    "\"{whole}\" and \"{part}\" can both print \"{text}\", and \"{part}\" stands \
                     on rows that only the run can tell: where they meet one is drawn again, so a \
                     share moves"
                ),
                "Members are dealt together when they stand on the same rows, or when a plain \
                 list of values says which rows those are. Give the two the same parent= or if=, \
                 or lists with no text in common."
                    .to_string(),
            ));
        }
    }
    None
}

/// A text both members print, `part` on some of the rows, when either wrote shares.
fn common_text(whole: &Member, part: &Member) -> Option<String> {
    for wide in &whole.sources {
        for narrow in part.sources.iter().filter(|narrow| !narrow.is_whole()) {
            if !wide.source.asked && !narrow.source.asked {
                continue;
            }
            let told = !matches!(narrow.stands, Whereabouts::Unsaid);
            if told || wide.source.rows == narrow.source.rows {
                continue;
            }
            let mut printed = narrow.shares.of.iter().map(|(text, _)| text);
            if let Some(text) = printed.find(|text| wide.shares.at.contains_key(*text)) {
                return Some(text.clone());
            }
        }
    }
    None
}

/// The part of the rows each text is printed on, in the order the texts came.
#[derive(Default)]
struct Shares {
    of: Vec<(String, f64)>,
    at: HashMap<String, usize>,
}

impl Shares {
    fn share_of(&self, text: &str) -> f64 {
        self.at.get(text).map_or(0.0, |&k| self.of[k].1)
    }

    fn add(&mut self, text: String, share: f64) {
        match self.at.get(&text) {
            Some(&k) => self.of[k].1 += share,
            None => {
                self.at.insert(text.clone(), self.of.len());
                self.of.push((text, share));
            }
        }
    }
}

/// The part of its rows on which a deck prints each text.
fn text_shares(source: &Source) -> Shares {
    let mut shares = Shares::default();
    if let Ok(shape) = deck::deck_shape(&source.weights) {
        for (card, &weight) in shape
            .a
            .iter()
            .enumerate()
            .filter(|(_, weight)| **weight > 0)
        {
            if let Some(text) = source.texts.text_of(card) {
                shares.add(text, weight as f64 / shape.s as f64);
            }
        }
    }
    shares
}
