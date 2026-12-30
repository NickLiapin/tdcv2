//! TDC345: a `<distinct>` whose members cannot all keep the shares they write.
//!
//! Members that stand on the same rows are dealt together, and every `percent=` stays exact as long
//! as an arrangement exists. Two things take it away, and both are in the config before the run.
//! One text asked for on more than 100% of the rows between the members: on some row two of them
//! have to hold it. And members that share a text while one stands on every row and the other on
//! some of them, by `parent=`, `if=` or a `<switch>`: they are dealt apart, and where they meet one
//! is drawn again. The run still keeps the members different, so this is a warning.
//!
//! Only the lists and cases the config writes are read. A file or a pack is left to the run.

use std::collections::HashMap;

use crate::distribution::deck;
use crate::distribution::joint_deal::CardTexts;
use crate::engine::distinct_shares::{sources_of, sources_of_field, Source};
use crate::engine::memory::{split_text, Listed};
use crate::engine::EngineResult;
use crate::model::{Gen, SequenceSpec};
use crate::parser::ast::{Element, Kind};
use crate::parser::config_builder;

/// One member of a group: the name it is written under, and its decks.
struct Member {
    name: String,
    sources: Vec<Source>,
}

/// One warning, and the `<distinct>` it is about.
pub(super) struct Problem<'e> {
    pub group: &'e Element,
    pub message: String,
    pub hint: &'static str,
}

/// Every `<distinct>` of an `<env>` or a `<pool>`: around sequences, and inside each of them.
pub(super) fn check<'e>(container: &'e Element, inject: &str) -> Vec<Problem<'e>> {
    let mut found = Vec::new();
    // What cannot be read is another check's to report.
    if let Ok(body) = config_builder::pool(container) {
        let specs = Specs {
            sequences: &body.sequences,
            inject,
        };
        specs.inside(container, &mut found);
    }
    found
}

struct Specs<'s> {
    sequences: &'s [SequenceSpec],
    inject: &'s str,
}

impl Specs<'_> {
    fn inside<'e>(&self, wrapper: &'e Element, found: &mut Vec<Problem<'e>>) {
        for el in open_children(wrapper) {
            match el.name.as_str() {
                "pool" => found.append(&mut check(el, self.inject)),
                "distinct" => {
                    let columns = names_in(el, &["sequence", "mix", "switch"]);
                    found.extend(report(el, &self.members(columns)));
                    self.inside(el, found);
                }
                "uniq" => self.inside(el, found),
                "sequence" => {
                    let sequence = el.attr_value("name").unwrap_or_default();
                    for group in open_children(el).filter(|group| group.name == "distinct") {
                        let fields = names_in(group, &["gen"]);
                        found.extend(report(group, &self.fields(sequence, fields)));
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
        Member {
            name,
            sources: sources.unwrap_or_default(),
        }
    }
}

/// The values and the weights of a list the config writes.
fn written(gen: &Gen) -> EngineResult<Option<Listed>> {
    if gen.gen_type != "text" || gen.attr("order") == Some("sequential") {
        return Ok(None);
    }
    let values = split_text(gen.attr_or("value", ""));
    let weights = deck::percent_weights(gen.attr("percent"), values.len())?;
    Ok(Some((values, weights)))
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

/// One warning a group: a text with no room, or else two members dealt apart.
fn report<'e>(group: &'e Element, members: &[Member]) -> Option<Problem<'e>> {
    let (message, hint) = overfull(members).or_else(|| dealt_apart(members))?;
    Some(Problem {
        group,
        message,
        hint,
    })
}

/// The text the members ask for on more rows than there are, the most crowded of them.
fn overfull(members: &[Member]) -> Option<(String, &'static str)> {
    let mut by_rows: Vec<(&[String], Vec<&Source>)> = Vec::new();
    for source in members.iter().flat_map(|member| &member.sources) {
        match by_rows.iter_mut().find(|(rows, _)| *rows == source.rows) {
            Some((_, held)) => held.push(source),
            None => by_rows.push((&source.rows, vec![source])),
        }
    }
    let mut worst: Option<(String, f64)> = None;
    for (_, sources) in by_rows {
        if sources.len() < 2 || !sources.iter().any(|source| source.asked) {
            continue;
        }
        let mut shares = Shares::default();
        for source in sources {
            for (text, share) in text_shares(source).of {
                shares.add(text, share);
            }
        }
        for (text, share) in shares.of {
            // A sum of fractions: a hair over one is one.
            if share > worst.as_ref().map_or(1.0, |(_, most)| *most) + 1e-9 {
                worst = Some((text, share));
            }
        }
    }
    let (text, share) = worst?;
    let percent = (share * 10_000.0 + 0.5).floor() / 100.0;
    Some((
        format!(
            "the members of this <distinct> ask for \"{text}\" on {percent}% of the rows between \
             them, so their shares cannot all be kept"
        ),
        "Only one member of a row can hold a text, so its shares may add up to 100% at most. \
         Lower one of them, or take the text out of one member.",
    ))
}

/// A member on every row and one on some of them that can print the same text.
fn dealt_apart(members: &[Member]) -> Option<(String, &'static str)> {
    for (w, whole) in members.iter().enumerate() {
        for (p, part) in members.iter().enumerate() {
            let Some(text) = common_text(whole, part).filter(|_| p != w) else {
                continue;
            };
            let (whole, part) = (&whole.name, &part.name);
            return Some((
                format!(
                    "\"{whole}\" and \"{part}\" can both print \"{text}\", and \"{part}\" stands \
                     on some of the rows only: where they meet one is drawn again, so a share moves"
                ),
                "Members that stand on the same rows are dealt together and keep their shares. \
                 Give the two the same parent= or if=, or lists with no text in common.",
            ));
        }
    }
    None
}

/// A text of `whole`, dealt over every row, that `part` prints on some, when either wrote shares.
fn common_text(whole: &Member, part: &Member) -> Option<String> {
    for wide in whole.sources.iter().filter(|wide| wide.rows.is_empty()) {
        let texts = text_shares(wide);
        for narrow in part.sources.iter().filter(|part| !part.rows.is_empty()) {
            if !wide.asked && !narrow.asked {
                continue;
            }
            let mut printed = text_shares(narrow).of.into_iter().map(|(text, _)| text);
            if let Some(text) = printed.find(|text| texts.at.contains_key(text)) {
                return Some(text);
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
