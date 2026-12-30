//! The shares of a `<distinct>`: which of its members are dealt from decks over the same rows, so
//! that the decks can be dealt together, and which cell of a row gives way when two hold one text.
//!
//! A `<distinct>` compares the finished texts of a row. Left to a redraw alone it broke the shares
//! it met: the cell drawn again was a card no deck held. So the decks of a group are dealt together
//! first ([`joint_deal`](crate::distribution::joint_deal)), and what still collides afterwards — a
//! number beside a list, a list under another `parent=` — is settled a row at a time
//! ([`distinct_repair`](crate::sequence::distinct_repair)), the cell that holds no share giving way
//! to the one that does.
//!
//! The port of the reference's `distinct-shares.ts`.

use std::borrow::Cow;
use std::cell::RefCell;
use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::rc::Rc;
use std::sync::Arc;

use super::memory::{self, Env};
use super::per_row::{self, Stream};
use super::switch_branches::{bodies, Branches};
use super::EngineResult;
use crate::distribution::deck::{self, Deck};
use crate::distribution::joint_deal::{crowd_of, deal_together, CardTexts, JointMember};
use crate::format::interpolate::names_in;
use crate::format::transforms::format_cell;
use crate::generators::{advanced_regex, number};
use crate::model::{Case, CasePart, Config, Gen, Item, Mix, SequenceSpec, Switch};
use crate::parser::config_builder::DEFAULT_INJECT;
use crate::sequence::bound_columns::{belongs_to_its_row, ties_of};
use crate::sequence::composed::named_fields;
use crate::sequence::distinct_repair::Firmness;
use crate::sequence::list_items::sole_part;

/// The value list and the weights of a generator, when its values are listed.
pub type Listed<'a> = &'a dyn Fn(&Gen) -> EngineResult<Option<memory::Listed>>;

/// The decks dealt together, by the stream each belongs to.
pub type JointDecks = HashMap<String, Deck>;

/// A deck of one member: over which rows it is dealt, and what its cards print.
#[derive(Clone, Debug)]
pub struct Source {
    pub stream_id: String,
    /// Two sources that say the same here are dealt over the same rows, numbered alike; empty is
    /// all of them.
    pub rows: Vec<String>,
    pub weights: Arc<[u64]>,
    pub texts: Texts,
    /// The list was read from a pack or a file, and its weights came with it.
    read: bool,
    /// The config writes the shares: `percent=`.
    pub asked: bool,
}

/// What the cards of a deck print: the listed values, dressed the way the generator asks.
#[derive(Clone, Debug)]
pub struct Texts {
    values: Vec<String>,
    mask: Option<String>,
    case: Option<String>,
}

impl CardTexts for Texts {
    /// A mask that cannot be applied is reported by the column itself.
    fn text_of(&self, card: usize) -> Option<String> {
        let (mask, case) = (self.mask.as_deref(), self.case.as_deref());
        let text = format_cell(mask, case, self.values[card].clone()).ok()?;
        Some(text).filter(|text| !text.is_empty())
    }
}

/// What dresses the values of a list: its mask and its case.
type Dress = (Option<String>, Option<String>);

thread_local! {
    /// The crowds of the lists read from packs and files, by the weights that came with each —
    /// held, so that their address cannot be reused — and by what dresses its values: a pool built
    /// again on every row must not go through a thousand names there.
    static CROWDS: RefCell<HashMap<(usize, Dress), (Arc<[u64]>, u64)>> = RefCell::default();
}

/// How many crowds are kept before the cache starts over.
const CACHE_LIMIT: usize = 4096;

impl Source {
    fn crowd(&self, deck: &Deck) -> u64 {
        // A short plain list has the weights of every other plain list of its length.
        if !self.read || self.weights.len() <= 100 {
            return crowd_of(&deck.shape, &self.texts);
        }
        let dress = (self.texts.mask.clone(), self.texts.case.clone());
        let key = (self.weights.as_ptr() as usize, dress);
        let known = CROWDS.with(|cache| cache.borrow().get(&key).map(|(_, crowd)| *crowd));
        known.unwrap_or_else(|| {
            let crowd = crowd_of(&deck.shape, &self.texts);
            CROWDS.with(|cache| {
                let mut cache = cache.borrow_mut();
                if cache.len() >= CACHE_LIMIT {
                    cache.clear();
                }
                cache.insert(key, (self.weights.clone(), crowd));
            });
            crowd
        })
    }
}

/// The decks of every `<distinct>` of this build, those of each group dealt together.
///
/// A member of a `<uniq>` keeps a deck of its own: it is dealt over the whole run.
pub(super) fn joint_decks_of(specs: &[&SequenceSpec], env: &Env) -> EngineResult<JointDecks> {
    let config = env.config;
    let mut joint = JointDecks::new();
    if config.env_distinct_groups.is_empty() && specs.iter().all(|s| s.distinct_groups.is_empty()) {
        return Ok(joint);
    }
    let inject = config.inject.as_deref().unwrap_or(DEFAULT_INJECT);
    let listed = |gen: &Gen| memory::listed_values(gen, env);
    for group in &config.env_distinct_groups {
        let mut sources = Vec::new();
        for name in group {
            let member = specs.iter().find(|spec| spec.name == *name);
            if let Some(spec) = member.filter(|_| !in_uniq_group(config, name)) {
                sources.append(&mut sources_of(spec, inject, &listed)?);
            }
        }
        deal(sources, &config.seed, &mut joint)?;
    }
    for spec in specs {
        if in_uniq_group(config, &spec.name) {
            continue;
        }
        for group in &spec.distinct_groups {
            let mut sources = Vec::new();
            for name in group {
                sources.append(&mut sources_of_field(spec, name, &listed)?);
            }
            deal(sources, &config.seed, &mut joint)?;
        }
    }
    Ok(joint)
}

/// Is this sequence a member of a `<uniq>` around sequences?
pub(super) fn in_uniq_group(config: &Config, name: &str) -> bool {
    let mut groups = config.env_uniq_groups.iter();
    groups.any(|group| group.iter().any(|member| member == name))
}

fn deal(sources: Vec<Source>, seed: &str, joint: &mut JointDecks) -> EngineResult<()> {
    let mut by_rows: BTreeMap<Vec<String>, Vec<Source>> = BTreeMap::new();
    for source in sources {
        // Dealt with another group already.
        if !joint.contains_key(&source.stream_id) {
            by_rows.entry(source.rows.clone()).or_default().push(source);
        }
    }
    for held in by_rows.into_values().filter(|held| held.len() > 1) {
        let mut members = Vec::with_capacity(held.len());
        let mut streams = Vec::with_capacity(held.len());
        for source in held {
            let key = deck::permute_key(seed, &source.stream_id);
            let deck = deck::deck_with(&source.weights, key)?;
            members.push(JointMember {
                crowd: source.crowd(&deck),
                deck,
                texts: Rc::new(source.texts),
            });
            streams.push(source.stream_id);
        }
        joint.extend(streams.into_iter().zip(deal_together(members)));
    }
    Ok(())
}

/// The deck of one field of a compound sequence.
pub fn sources_of_field(
    spec: &SequenceSpec,
    field: &str,
    listed: Listed,
) -> EngineResult<Vec<Source>> {
    let gen = match &spec.source {
        crate::model::Source::Fields(fields) => fields.iter().find(|f| f.name == field),
        crate::model::Source::Items(items) => named_fields(items).find(|f| f.name == field),
        _ => None,
    };
    let stream_id = format!("{}.{field}", spec.name);
    gen.map_or(Ok(Vec::new()), |field| {
        of_gen(&field.gen, stream_id, Vec::new(), listed)
    })
}

/// The decks of a member that makes one value a row, by the streams the engines deal them on.
pub fn sources_of(spec: &SequenceSpec, inject: &str, listed: Listed) -> EngineResult<Vec<Source>> {
    if spec.uniq {
        return Ok(Vec::new());
    }
    let name = &spec.name;
    let parent = spec.parent.as_deref().unwrap_or("").trim().to_string();
    let rows = if parent.is_empty() {
        Vec::new()
    } else {
        vec![parent.clone()]
    };
    match &spec.source {
        crate::model::Source::Gen(gen) => of_gen(gen, name.clone(), rows, listed),
        crate::model::Source::Mix(mix) => of_mix(mix, format!("{name}#switch"), rows, inject),
        crate::model::Source::Branches(branches, _) if branches.len() == 1 => {
            let branch = &branches[0];
            let over = match &branch.if_expr {
                None => rows,
                Some(condition) => vec![parent, "if".to_string(), condition.trim().to_string()],
            };
            of_gen(&branch.gen, format!("{name}#if0"), over, listed)
        }
        crate::model::Source::Switch(sw) => {
            let mut taken: BTreeSet<&str> = BTreeSet::new();
            let mut out = Vec::new();
            for (k, entry) in sw.entries.iter().enumerate() {
                // The rows an entry takes are those of its keys that no entry above it took.
                let keys = entry.keys.iter().map(String::as_str);
                let own: BTreeSet<&str> = keys.filter(|key| !taken.contains(key)).collect();
                taken.extend(&own);
                if !own.is_empty() {
                    let over = rows_of_branch(&parent, "is", &sw.on, &own);
                    let id = format!("{name}#sw{k}");
                    out.append(&mut of_case(&entry.value, &id, over, inject, listed)?);
                }
            }
            if let Some(case) = &sw.fallback {
                let over = rows_of_branch(&parent, "not", &sw.on, &taken);
                let id = format!("{name}#swdef");
                out.append(&mut of_case(case, &id, over, inject, listed)?);
            }
            Ok(out)
        }
        _ => Ok(Vec::new()),
    }
}

fn rows_of_branch(parent: &str, how: &str, on: &str, keys: &BTreeSet<&str>) -> Vec<String> {
    let mut rows = vec![parent.to_string(), how.to_string(), on.to_string()];
    rows.extend(keys.iter().map(|key| (*key).to_string()));
    rows
}

/// A case whose whole value is one generator or one mix.
fn of_case(
    case: &Case,
    stream_id: &str,
    rows: Vec<String>,
    inject: &str,
    listed: Listed,
) -> EngineResult<Vec<Source>> {
    let Some(p) = sole_part(case) else {
        return Ok(Vec::new());
    };
    let id = format!("{stream_id}#p{p}");
    match &case.parts[p] {
        CasePart::Gen(gen) => of_gen(gen, id, rows, listed),
        CasePart::Mix(mix) => of_mix(mix, id, rows, inject),
        CasePart::Text(_) | CasePart::Switch(_) => Ok(Vec::new()),
    }
}

fn of_gen(
    gen: &Gen,
    stream_id: String,
    rows: Vec<String>,
    listed: Listed,
) -> EngineResult<Vec<Source>> {
    // A list in a cell is dealt by its elements, not by the row.
    if repeats(gen) {
        return Ok(Vec::new());
    }
    let Some((values, weights)) = shared_list(gen, listed)? else {
        return Ok(Vec::new());
    };
    Ok(vec![Source {
        stream_id,
        rows,
        weights,
        texts: Texts {
            values,
            mask: gen.attr("mask").map(str::to_string),
            case: gen.attr("case").map(str::to_string),
        },
        read: gen.gen_type != "text",
        asked: gen.attrs.contains_key("percent"),
    }])
}

fn of_mix(
    mix: &Mix,
    stream_id: String,
    rows: Vec<String>,
    inject: &str,
) -> EngineResult<Vec<Source>> {
    if mix.cases.is_empty() {
        return Ok(Vec::new());
    }
    let texts = mix.cases.iter().map(|case| literal_of(case, inject));
    let texts = Texts {
        values: texts.collect(),
        mask: None,
        case: None,
    };
    Ok(vec![Source {
        stream_id,
        rows,
        weights: deck::percent_weights(mix.percent.as_deref(), mix.cases.len())?,
        texts,
        read: false,
        asked: mix.percent.is_some(),
    }])
}

/// What a case prints on every row; empty when it prints nothing, draws anything or reads the row.
fn literal_of(case: &Case, inject: &str) -> String {
    let mut text = String::new();
    for part in &case.parts {
        match part {
            CasePart::Text(literal) if names_in(literal, inject).is_empty() => {
                text.push_str(literal);
            }
            _ => return String::new(),
        }
    }
    text
}

fn repeats(gen: &Gen) -> bool {
    !gen.attr_or("repeat", "").trim().is_empty()
}

/// The values and weights of a generator dealt from a deck that has shares to keep. A plain list of
/// more than a hundred values has none: it is shuffled, and any of its values is as good as another.
fn shared_list(gen: &Gen, listed: Listed) -> EngineResult<Option<memory::Listed>> {
    let Some((values, weights)) = listed(gen)? else {
        return Ok(None);
    };
    let keeps = deck::deck_with(&weights, 0)?.shape.even.is_some();
    Ok(keeps.then_some((values, weights)))
}

/// The members of a group that a fellow member reads: by `parent=`, `if=`, `on=`, an expression.
/// The reader took its rows from the values these drew, so they are the last to be drawn again.
pub(super) fn read_by_fellows(members: &[&SequenceSpec], inject: Option<&str>) -> BTreeSet<String> {
    let fellow = |name: &str| members.iter().any(|spec| spec.name == name);
    let mut read = BTreeSet::new();
    for spec in members {
        let ties = ties_of(Some(spec), inject, &fellow, &fellow);
        let names = ties.columns.into_iter().chain(ties.tested);
        read.extend(names.filter(|name| *name != spec.name));
    }
    read
}

/// How firmly the cells of one member stand, row by row.
#[derive(Clone, Debug)]
pub(super) enum Stands {
    Always(Firmness),
    /// By the case its mix dealt the row.
    ByCase(Vec<Firmness>),
    /// By the branch the row's subject takes.
    ByBranch {
        on: String,
        branches: Branches,
        each: Vec<Firmness>,
    },
}

impl Stands {
    /// `read` when a fellow member reads the column.
    pub fn of(spec: &SequenceSpec, read: bool, env: &Env) -> EngineResult<Self> {
        if read {
            return Ok(Self::Always(Firmness::Fixed));
        }
        let firmest = |gens: Vec<&Gen>| -> EngineResult<Self> {
            let mut firmness = Firmness::Fixed;
            for gen in gens {
                firmness = firmness.max(firmness_of_gen(gen, env)?);
            }
            Ok(Self::Always(firmness))
        };
        match &spec.source {
            crate::model::Source::Mix(mix) => {
                let cases = mix.cases.iter().map(|case| of_body(case, env));
                let dealt = cases.map(|case| Ok(case?.max(Firmness::Dealt)));
                Ok(Self::ByCase(dealt.collect::<EngineResult<_>>()?))
            }
            crate::model::Source::Switch(sw) => Ok(Self::ByBranch {
                on: sw.on.clone(),
                branches: Branches::of(sw),
                each: bodies(sw)
                    .map(|(_, body)| of_body(body, env))
                    .collect::<EngineResult<_>>()?,
            }),
            crate::model::Source::Gen(gen) => firmest(vec![gen]),
            crate::model::Source::Branches(branches, _) => {
                firmest(branches.iter().map(|branch| &branch.gen).collect())
            }
            crate::model::Source::Items(items) => {
                let own = items.iter().filter_map(|item| match item {
                    Item::Gen(gen) => Some(gen),
                    _ => None,
                });
                firmest(own.collect())
            }
            _ => Ok(Self::Always(Firmness::Fixed)),
        }
    }

    /// The firmness on one row: `pick` is the case its mix dealt, `subject` reads a column there.
    pub fn at(&self, pick: Option<usize>, subject: impl FnOnce(&str) -> String) -> Firmness {
        match self {
            Self::Always(firmness) => *firmness,
            Self::ByCase(cases) => pick.map_or(Firmness::Dealt, |case| cases[case]),
            Self::ByBranch { on, branches, each } => {
                // A row no branch takes has no value to draw again.
                let branch = usize::try_from(branches.at(&subject(on))).ok();
                branch.map_or(Firmness::Fixed, |k| each[k])
            }
        }
    }
}

/// How firmly a cell made by this generator stands.
pub(super) fn firmness_of_gen(gen: &Gen, env: &Env) -> EngineResult<Firmness> {
    // An http answer is the service's word about its row.
    if belongs_to_its_row(gen) || gen.gen_type == "http" {
        return Ok(Firmness::Fixed);
    }
    let listed = |gen: &Gen| memory::listed_values(gen, env);
    if let Some((values, weights)) = shared_list(gen, &listed)? {
        let mut dealt = values.iter().zip(weights.iter()).filter(|(_, w)| **w > 0);
        let first = dealt.next().map(|(value, _)| value);
        let several = dealt.any(|(value, _)| Some(value) != first);
        return Ok(if several {
            Firmness::Dealt
        } else {
            Firmness::Fixed
        });
    }
    let keeps_share = gen.attr("sample") == Some("exact")
        || (gen.gen_type == "advanced_regex"
            && advanced_regex::has_weighted_choice(gen.attr_or("value", "")))
        || memory::pack_needs_whole_column(gen, env);
    Ok(if keeps_share {
        Firmness::Dealt
    } else {
        Firmness::Drawn
    })
}

fn of_body(case: &Case, env: &Env) -> EngineResult<Firmness> {
    let mut firmness = Firmness::Fixed;
    for part in &case.parts {
        firmness = firmness.max(match part {
            CasePart::Text(_) => Firmness::Fixed,
            CasePart::Gen(gen) => firmness_of_gen(gen, env)?,
            CasePart::Mix(mix) => {
                let mut dealt = Firmness::Dealt;
                for inner in &mix.cases {
                    dealt = dealt.max(of_body(inner, env)?);
                }
                dealt
            }
            CasePart::Switch(sw) => of_switch(sw, env)?,
        });
    }
    Ok(firmness)
}

fn of_switch(sw: &Switch, env: &Env) -> EngineResult<Firmness> {
    let mut firmness = Firmness::Fixed;
    for (_, body) in bodies(sw) {
        firmness = firmness.max(of_body(body, env)?);
    }
    Ok(firmness)
}

/// The deck a member's cell was picked by before anything in it was drawn.
pub(super) struct PickDeck {
    stream_id: String,
    weights: Arc<[u64]>,
}

/// The deck that dealt this member its case, or its length group; `None` for any other shape.
pub(super) fn pick_deck_of(spec: &SequenceSpec) -> EngineResult<Option<PickDeck>> {
    match &spec.source {
        crate::model::Source::Mix(mix) if !mix.cases.is_empty() => Ok(Some(PickDeck {
            stream_id: format!("{}#switch", spec.name),
            weights: deck::percent_weights(mix.percent.as_deref(), mix.cases.len())?,
        })),
        crate::model::Source::Gen(gen) => pick_deck_of_gen(gen, &spec.name),
        crate::model::Source::Branches(branches, _) => match branches.first() {
            Some(branch) => pick_deck_of_gen(&branch.gen, &format!("{}#if0", spec.name)),
            None => Ok(None),
        },
        _ => Ok(None),
    }
}

/// The deck that dealt a number its length group.
pub(super) fn pick_deck_of_gen(gen: &Gen, stream_id: &str) -> EngineResult<Option<PickDeck>> {
    let Some(lengths) = lengths_of(gen) else {
        return Ok(None);
    };
    Ok(Some(PickDeck {
        stream_id: format!("{stream_id}#lenpct"),
        weights: deck::percent_weights(gen.attr("percent"), lengths.len())?,
    }))
}

/// The picks of a column built in memory, by position.
pub(super) struct Picks(Option<Deck>);

impl Picks {
    /// `stream` is any of the column's: how its layouts are dealt is asked of it.
    pub fn of(
        pick: Option<PickDeck>,
        count: usize,
        stream: &Stream,
        joint: &JointDecks,
    ) -> EngineResult<Self> {
        // On one row alone the column was dealt by a draw.
        let Some(pick) = pick.filter(|_| !(stream.one_row && count == 1)) else {
            return Ok(Self(None));
        };
        let draws = per_row::Draws {
            seed: stream.seed.clone(),
            id: pick.stream_id,
        };
        per_row::layout_deck(Some(stream), count, &pick.weights, &draws, joint)
            .map(|deck| Self(Some(deck)))
    }

    pub fn at(&self, position: usize) -> Option<usize> {
        let deck = self.0.as_ref()?;
        Some(deck.category_at(position as u64))
    }
}

/// The generator held to the length group its row was dealt.
pub(super) fn keeping_pick(gen: &Gen, pick: Option<usize>) -> Cow<'_, Gen> {
    let group = pick.and_then(|pick| lengths_of(gen)?.get(pick).copied());
    match group {
        None => Cow::Borrowed(gen),
        Some(group) => Cow::Owned(Gen::new(
            gen.gen_type.clone(),
            number::with_length(&gen.attrs, group),
        )),
    }
}

fn lengths_of(gen: &Gen) -> Option<Vec<number::LengthChoice>> {
    if repeats(gen) || gen.gen_type != "number" {
        return None;
    }
    number::weighted_length_choices(&gen.attrs)
}
