//! The shares of a `<distinct>`: which of its members are dealt from decks over the same rows, so
//! that the decks can be dealt together, and which cell of a row gives way when two hold one text.
//!
//! A `<distinct>` compares the finished texts of a row. Left to a redraw alone it broke the shares
//! it met: the cell drawn again was a card no deck held. So the decks of a group are dealt together
//! first ([`joint_deal`](crate::distribution::joint_deal)), and what still collides afterwards — a
//! number beside a list, a list on rows only the run can tell — is settled a row at a time
//! ([`distinct_repair`](crate::sequence::distinct_repair)), the cell that holds no share giving way
//! to the one that does.
//!
//! A member that stands on some of the rows — `parent="G.M"`, a `<case>`, `if="G == 'M'"` — is
//! dealt over those. Where `G` is a plain list, its deck tells which rows they are before anything
//! is built, and the members on every row are dealt around the ones that are not.
//!
//! The port of the reference's `distinct-shares.ts`.

use std::borrow::Cow;
use std::cell::RefCell;
use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::rc::Rc;
use std::sync::Arc;

use super::if_branch_key::{if_branch_values, BranchValues};
use super::memory::{self, Env};
use super::per_row::{self, Stream};
use super::switch_branches::{bodies, Branches};
use super::EngineResult;
use crate::distribution::deck::{self, Deck};
use crate::distribution::joint_deal::{crowd_of, deal_together, CardTexts, JointDeck, Standing};
use crate::format::interpolate::names_in;
use crate::format::transforms::format_cell;
use crate::generators::{advanced_regex, number};
use crate::model::{Branch, Case, CasePart, Config, Gen, Item, Mix, SequenceSpec, Switch};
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
    /// Which values of one other column its rows hold; none when it is not a column's to say.
    stands_on: Option<StandsOn>,
}

/// What of one other column decides where a member stands.
#[derive(Clone, Debug)]
enum StandsOn {
    /// `parent="on.value"`.
    Value { on: String, value: String },
    /// The condition of the one `if=` branch it has.
    Condition(Branch),
    /// Branch `k` of the switch over `on`.
    Case {
        on: String,
        branches: Rc<Branches>,
        k: i32,
    },
}

impl StandsOn {
    /// The column, and the values of it on whose rows the member stands; none when no list says.
    fn values(
        &self,
        values_of: impl Fn(&str) -> Option<Arc<Vec<String>>>,
        is_column: impl Fn(&str) -> bool,
    ) -> Option<BranchValues> {
        match self {
            Self::Value { on, value } => values_of(on).map(|_| BranchValues {
                on: on.clone(),
                values: BTreeSet::from([value.clone()]),
            }),
            Self::Condition(branch) => {
                if_branch_values(std::slice::from_ref(branch), 0, values_of, is_column)
            }
            Self::Case { on, branches, k } => {
                let listed = values_of(on)?;
                let values = listed.iter().cloned();
                Some(BranchValues {
                    on: on.clone(),
                    values: values.filter(|value| branches.at(value) == *k).collect(),
                })
            }
        }
    }
}

/// A plain list: every row of the run prints exactly the value it was dealt.
#[derive(Debug)]
pub struct PlainList {
    pub column: String,
    pub values: Arc<Vec<String>>,
    pub weights: Arc<[u64]>,
}

/// What may stand on a plain list: what names it, where its values are, and their shares.
const PLAIN_ATTRS: [&str; 10] = [
    "type",
    "name",
    "value",
    "percent",
    "local",
    "src",
    "column",
    "header",
    "delimiter",
    "weight",
];

/// The plain lists of a build, by the name a `parent=`, an `on=` or a condition gives them.
pub struct PlainLists<'a> {
    specs: &'a [&'a SequenceSpec],
    /// Is this a column whose finished cells are not the ones its deck dealt?
    moved: &'a dyn Fn(&str) -> bool,
    listed: Listed<'a>,
    known: RefCell<HashMap<String, Option<Rc<PlainList>>>>,
}

impl<'a> PlainLists<'a> {
    pub fn new(
        specs: &'a [&'a SequenceSpec],
        moved: &'a dyn Fn(&str) -> bool,
        listed: Listed<'a>,
    ) -> Self {
        Self {
            specs,
            moved,
            listed,
            known: RefCell::default(),
        }
    }

    /// The list of this name. One that cannot be read is its own column's to report.
    fn find(&self, column: &str) -> Option<Rc<PlainList>> {
        if let Some(known) = self.known.borrow().get(column) {
            return known.clone();
        }
        let listed = self
            .gen_of(column)
            .and_then(|gen| (self.listed)(gen).ok().flatten());
        let found = listed.map(|(values, weights)| {
            Rc::new(PlainList {
                column: column.to_string(),
                values,
                weights,
            })
        });
        let mut known = self.known.borrow_mut();
        known.insert(column.to_string(), found.clone());
        found
    }

    /// The generator of a column that prints on every row what it was dealt; none for any other.
    fn gen_of(&self, column: &str) -> Option<&'a Gen> {
        let (name, field) = match column.split_once('.') {
            Some((name, field)) => (name, Some(field)),
            None => (column, None),
        };
        let spec = self.specs.iter().find(|spec| spec.name == name)?;
        if spec.parent.is_some() || spec.uniq || (self.moved)(name) {
            return None;
        }
        let gen = match field {
            Some(_) if !spec.distinct_groups.is_empty() => None,
            Some(field) => field_gen(spec, field),
            None => spec.gen(),
        };
        gen.filter(|gen| {
            let mut attrs = gen.attrs.keys();
            attrs.all(|attr| PLAIN_ATTRS.contains(&attr.as_str()))
        })
    }

    /// Is this the name of a column of the build, or of a field in one?
    fn is_column(&self, name: &str) -> bool {
        let name = name.split_once('.').map_or(name, |(name, _)| name);
        self.specs.iter().any(|spec| spec.name == name)
    }

    /// Where a source stands.
    pub fn place_of(&self, source: &Source) -> Whereabouts {
        let Some(stands_on) = &source.stands_on else {
            return Whereabouts::Unsaid;
        };
        let unread = std::cell::Cell::new(false);
        let values_of = |column: &str| {
            let found = self.find(column);
            if found.is_none() {
                let kind = self.gen_of(column).map(|gen| gen.gen_type.as_str());
                unread.set(unread.get() || matches!(kind, Some("template" | "file")));
            }
            found.map(|list| list.values.clone())
        };
        let on = stands_on.values(values_of, |name| self.is_column(name));
        match on.and_then(|on| Some((self.find(&on.on)?, on.values))) {
            Some((list, values)) => Whereabouts::At(Place { list, values }),
            None if unread.get() => Whereabouts::Unread,
            None => Whereabouts::Unsaid,
        }
    }
}

/// Where a member stands: on the rows of these values of a plain list.
#[derive(Clone, Debug)]
pub struct Place {
    pub list: Rc<PlainList>,
    pub values: BTreeSet<String>,
}

impl Place {
    /// The rows of the place, counted by the deck of the list.
    fn standing(&self, seed: &str) -> EngineResult<Standing> {
        let key = deck::permute_key(seed, &self.list.column);
        let deciding = deck::deck_with(&self.list.weights, key)?;
        let values = self.list.values.iter();
        Ok(Standing::new(
            deciding,
            values.map(|value| self.values.contains(value)),
        ))
    }
}

/// What is known of the rows a source stands on.
#[derive(Clone, Debug)]
pub enum Whereabouts {
    At(Place),
    /// A pack or a file that was not opened says so.
    Unread,
    /// No list says: every row, or rows only the run can tell.
    Unsaid,
}

impl Whereabouts {
    pub fn place(self) -> Option<Place> {
        match self {
            Self::At(place) => Some(place),
            Self::Unread | Self::Unsaid => None,
        }
    }
}

/// What the cards of a deck print: the listed values, dressed the way the generator asks.
#[derive(Clone, Debug)]
pub struct Texts {
    values: Arc<Vec<String>>,
    mask: Option<String>,
    case: Option<String>,
}

impl Texts {
    fn plain(values: Vec<String>) -> Self {
        Self {
            values: Arc::new(values),
            mask: None,
            case: None,
        }
    }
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

/// The weights of a deck, and its crowd.
type Crowd = (Arc<[u64]>, u64);

thread_local! {
    /// The crowds of the lists read from packs and files, by the weights that came with each —
    /// held, so that their address cannot be reused — and by what dresses its values: a pool built
    /// again on every row must not go through a thousand names there.
    static CROWDS: RefCell<HashMap<(usize, Dress), Crowd>> = RefCell::default();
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

/// A source of member `m` of a group, and its place.
struct Cell {
    m: usize,
    source: Source,
    place: Option<Place>,
}

impl Cell {
    /// Do two sources of different members meet on a row though they stand on different ones?
    fn meets_apart(&self, other: &Self) -> bool {
        if self.m == other.m || self.source.rows == other.source.rows {
            return false;
        }
        match (&self.place, &other.place) {
            (Some(one), Some(two)) if one.list.column == two.list.column => {
                !one.values.is_disjoint(&two.values)
            }
            _ => true,
        }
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
    let grouped: BTreeSet<&str> = config
        .env_distinct_groups
        .iter()
        .chain(&config.env_uniq_groups)
        .flatten()
        .map(String::as_str)
        .collect();
    let moved = |name: &str| grouped.contains(name);
    let lists = PlainLists::new(specs, &moved, &listed);
    for group in &config.env_distinct_groups {
        let spec_of = |name: &String| specs.iter().find(|spec| spec.name == *name).copied();
        let fellows: Vec<&SequenceSpec> = group.iter().filter_map(spec_of).collect();
        let read = read_by_fellows(&fellows, config.inject.as_deref());
        let mut members = Vec::with_capacity(group.len());
        for name in group {
            let member = spec_of(name).filter(|_| !in_uniq_group(config, name));
            members.push(match member {
                Some(spec) => sources_of(spec, inject, &listed)?,
                None => Vec::new(),
            });
        }
        let read = |m: usize| read.contains(&group[m]);
        deal(members, &read, &lists, env, &mut joint)?;
    }
    for spec in specs {
        if in_uniq_group(config, &spec.name) {
            continue;
        }
        for group in &spec.distinct_groups {
            let mut members = Vec::with_capacity(group.len());
            for name in group {
                members.push(sources_of_field(spec, name, &listed)?);
            }
            deal(members, &|_| false, &lists, env, &mut joint)?;
        }
    }
    Ok(joint)
}

/// Is this sequence a member of a `<uniq>` around sequences?
pub(super) fn in_uniq_group(config: &Config, name: &str) -> bool {
    let mut groups = config.env_uniq_groups.iter();
    groups.any(|group| group.iter().any(|member| member == name))
}

/// Deal the members of one group together. `read` names those another one of the group reads: it
/// counts their rows by their decks.
fn deal(
    members: Vec<Vec<Source>>,
    read: &dyn Fn(usize) -> bool,
    lists: &PlainLists,
    env: &Env,
    joint: &mut JointDecks,
) -> EngineResult<()> {
    let numbered = members.into_iter().enumerate();
    let cells: Vec<Cell> = numbered
        .flat_map(|(m, sources)| sources.into_iter().map(move |source| (m, source)))
        .map(|(m, source)| Cell {
            m,
            place: lists.place_of(&source).place(),
            source,
        })
        .collect();
    let known = || {
        let mut cells = cells.iter();
        std::iter::from_fn(move || {
            cells.find(|cell| cell.source.rows.is_empty() || cell.place.is_some())
        })
    };
    let across = known().any(|one| known().any(|other| one.meets_apart(other)));
    /// The decks over the same rows, by member.
    type Sides = BTreeMap<usize, Vec<Cell>>;
    let mut by_rows: BTreeMap<Vec<String>, Sides> = BTreeMap::new();
    for cell in cells {
        // Members on different rows are dealt over the rows of the run, the rest over their own.
        let over = if across && cell.place.is_some() {
            Vec::new()
        } else {
            cell.source.rows.clone()
        };
        let sides = by_rows.entry(over).or_default();
        sides.entry(cell.m).or_default().push(cell);
    }
    let seed = &env.config.seed;
    for (over, sides) in by_rows.into_iter().filter(|(_, sides)| sides.len() > 1) {
        let mut decks = Vec::with_capacity(sides.len());
        let mut streams = Vec::with_capacity(sides.len());
        for (m, side) in sides {
            let mut own = Vec::with_capacity(side.len());
            for Cell { source, place, .. } in side {
                let dealt = joint.get(&source.stream_id).cloned();
                // Dealt with another group already, or counted by its deck's windows.
                let still = dealt.is_some() || (place.is_some() && read(m));
                let deck = match dealt {
                    Some(deck) => deck,
                    None => {
                        let key = deck::permute_key(seed, &source.stream_id);
                        deck::deck_with(&source.weights, key)?
                    }
                };
                let stands = place.filter(|_| over.is_empty());
                own.push(JointDeck {
                    crowd: source.crowd(&deck),
                    deck,
                    stands: stands.map(|place| place.standing(seed)).transpose()?,
                    texts: Rc::new(source.texts),
                    still,
                });
                streams.push(source.stream_id);
            }
            decks.push(own);
        }
        let dealt = deal_together(decks, env.most_rows).into_iter().flatten();
        for (stream_id, deck) in streams.into_iter().zip(dealt) {
            joint.entry(stream_id).or_insert(deck);
        }
    }
    Ok(())
}

/// The generator of a named field of a compound sequence.
fn field_gen<'s>(spec: &'s SequenceSpec, field: &str) -> Option<&'s Gen> {
    let found = match &spec.source {
        crate::model::Source::Fields(fields) => fields.iter().find(|f| f.name == field),
        crate::model::Source::Items(items) => named_fields(items).find(|f| f.name == field),
        _ => None,
    };
    found.map(|field| &field.gen)
}

/// The deck of one field of a compound sequence.
pub fn sources_of_field(
    spec: &SequenceSpec,
    field: &str,
    listed: Listed,
) -> EngineResult<Vec<Source>> {
    let stream_id = format!("{}.{field}", spec.name);
    field_gen(spec, field).map_or(Ok(Vec::new()), |gen| {
        of_gen(gen, stream_id, Vec::new(), listed)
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
    let under_parent = |sources: Vec<Source>| match parent.split_once('.') {
        Some((on, value)) => standing(
            sources,
            &StandsOn::Value {
                on: on.to_string(),
                value: value.to_string(),
            },
        ),
        None => sources,
    };
    // Under a `parent=` as well, two columns say where it stands.
    let where_told = |sources: Vec<Source>, stands_on: StandsOn| {
        if parent.is_empty() {
            standing(sources, &stands_on)
        } else {
            sources
        }
    };
    match &spec.source {
        crate::model::Source::Gen(gen) => of_gen(gen, name.clone(), rows, listed).map(under_parent),
        crate::model::Source::Mix(mix) => {
            of_mix(mix, format!("{name}#switch"), rows, inject).map(under_parent)
        }
        crate::model::Source::Branches(branches, _) if branches.len() == 1 => {
            let branch = &branches[0];
            let id = format!("{name}#if0");
            let Some(condition) = &branch.if_expr else {
                return of_gen(&branch.gen, id, rows, listed).map(under_parent);
            };
            let condition = condition.trim().to_string();
            let over = vec![parent.clone(), "if".to_string(), condition];
            let sources = of_gen(&branch.gen, id, over, listed)?;
            Ok(where_told(sources, StandsOn::Condition(branch.clone())))
        }
        crate::model::Source::Switch(sw) => {
            let branches = Rc::new(Branches::of(sw));
            let in_branch = |k: usize| StandsOn::Case {
                on: sw.on.clone(),
                branches: branches.clone(),
                k: k as i32,
            };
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
                    let sources = of_case(&entry.value, &id, over, inject, listed)?;
                    out.append(&mut where_told(sources, in_branch(k)));
                }
            }
            if let Some(case) = &sw.fallback {
                let over = rows_of_branch(&parent, "not", &sw.on, &taken);
                let id = format!("{name}#swdef");
                let sources = of_case(case, &id, over, inject, listed)?;
                out.append(&mut where_told(sources, in_branch(sw.entries.len())));
            }
            Ok(out)
        }
        _ => Ok(Vec::new()),
    }
}

fn standing(mut sources: Vec<Source>, stands_on: &StandsOn) -> Vec<Source> {
    for source in &mut sources {
        source.stands_on = Some(stands_on.clone());
    }
    sources
}

fn rows_of_branch(parent: &str, how: &str, on: &str, keys: &BTreeSet<&str>) -> Vec<String> {
    let mut rows = vec![parent.to_string(), how.to_string(), on.to_string()];
    rows.extend(keys.iter().map(|key| (*key).to_string()));
    rows
}

/// A case whose whole value is one generator, one mix, or plain text.
fn of_case(
    case: &Case,
    stream_id: &str,
    rows: Vec<String>,
    inject: &str,
    listed: Listed,
) -> EngineResult<Vec<Source>> {
    if let Some(p) = sole_part(case) {
        let id = format!("{stream_id}#p{p}");
        match &case.parts[p] {
            CasePart::Gen(gen) => return of_gen(gen, id, rows, listed),
            CasePart::Mix(mix) => return of_mix(mix, id, rows, inject),
            CasePart::Text(_) | CasePart::Switch(_) => {}
        }
    }
    let text = literal_of(case, inject);
    if text.is_empty() {
        return Ok(Vec::new());
    }
    Ok(vec![Source {
        stream_id: stream_id.to_string(),
        rows,
        weights: deck::equal_weights(1),
        texts: Texts::plain(vec![text]),
        read: false,
        asked: false,
        stands_on: None,
    }])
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
        stands_on: None,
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
    let texts = Texts::plain(texts.collect());
    Ok(vec![Source {
        stream_id,
        rows,
        weights: deck::percent_weights(mix.percent.as_deref(), mix.cases.len())?,
        texts,
        read: false,
        asked: mix.percent.is_some(),
        stands_on: None,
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

/// What is known of the cells of one member, by the case or the branch that made them.
#[derive(Clone, Debug)]
pub(super) enum ByRow<T> {
    Always(T),
    /// By the case its mix dealt the row.
    ByCase(Vec<T>),
    /// By the branch the row's subject takes.
    ByBranch {
        on: String,
        branches: Branches,
        each: Vec<T>,
    },
}

impl<T: Copy> ByRow<T> {
    /// `of_gens` is asked of the generators of a column without cases, and told whether there is
    /// something else beside them in a cell.
    fn of(
        spec: &SequenceSpec,
        of_gens: impl Fn(&[&Gen], bool) -> EngineResult<T>,
        of_body: impl Fn(&Case) -> EngineResult<T>,
    ) -> EngineResult<Self> {
        Ok(match &spec.source {
            crate::model::Source::Mix(mix) => {
                Self::ByCase(mix.cases.iter().map(of_body).collect::<EngineResult<_>>()?)
            }
            crate::model::Source::Switch(sw) => Self::ByBranch {
                on: sw.on.clone(),
                branches: Branches::of(sw),
                each: bodies(sw)
                    .map(|(_, body)| of_body(body))
                    .collect::<EngineResult<_>>()?,
            },
            crate::model::Source::Gen(gen) => Self::Always(of_gens(&[gen], false)?),
            crate::model::Source::Branches(branches, _) => {
                let gens: Vec<&Gen> = branches.iter().map(|branch| &branch.gen).collect();
                Self::Always(of_gens(&gens, false)?)
            }
            crate::model::Source::Items(items) => {
                let own = items.iter().filter_map(|item| match item {
                    Item::Gen(gen) => Some(gen),
                    _ => None,
                });
                Self::Always(of_gens(&own.collect::<Vec<_>>(), true)?)
            }
            _ => Self::Always(of_gens(&[], false)?),
        })
    }

    /// What is known on one row: `pick` is the case its mix dealt, `subject` reads a column there.
    fn at(&self, pick: Option<usize>, subject: impl FnOnce(&str) -> String) -> Option<T> {
        match self {
            Self::Always(known) => Some(*known),
            Self::ByCase(cases) => pick.map(|case| cases[case]),
            Self::ByBranch { on, branches, each } => {
                let branch = usize::try_from(branches.at(&subject(on))).ok();
                branch.map(|k| each[k])
            }
        }
    }
}

/// How firmly the cells of one member stand, row by row.
#[derive(Clone, Debug)]
pub(super) struct Stands(ByRow<Firmness>);

impl Stands {
    /// `read` when a fellow member reads the column.
    pub fn of(spec: &SequenceSpec, read: bool, env: &Env) -> EngineResult<Self> {
        if read {
            return Ok(Self::always(Firmness::Fixed));
        }
        let mix = matches!(spec.source, crate::model::Source::Mix(_));
        let of_gens = |gens: &[&Gen], _| {
            gens.iter().try_fold(Firmness::Fixed, |firmness, gen| {
                Ok(firmness.max(firmness_of_gen(gen, env)?))
            })
        };
        let of_case = |case: &Case| {
            let least = if mix {
                Firmness::Dealt
            } else {
                Firmness::Fixed
            };
            Ok(of_body(case, env)?.max(least))
        };
        Ok(Self(ByRow::of(spec, of_gens, of_case)?))
    }

    pub fn always(firmness: Firmness) -> Self {
        Self(ByRow::Always(firmness))
    }

    pub fn at(&self, pick: Option<usize>, subject: impl FnOnce(&str) -> String) -> Firmness {
        // A row no branch takes has no value to draw again.
        let none = match self.0 {
            ByRow::ByCase(_) => Firmness::Dealt,
            _ => Firmness::Fixed,
        };
        self.0.at(pick, subject).unwrap_or(none)
    }
}

/// May the cells of one member be drawn again without moving a share? Row by row, for a `<uniq>`,
/// which can trade the values of the others.
///
/// Stricter than [`Firmness::Drawn`]. A `<distinct>` has to change the cell of a row whatever is in
/// it, and a list of more than a hundred plain values prints each of them equally often all the
/// same.
#[derive(Clone, Debug)]
pub(super) struct FreeToRedraw(ByRow<bool>);

impl FreeToRedraw {
    /// `read` when a fellow member reads the column.
    pub fn of(spec: &SequenceSpec, read: bool, env: &Env) -> EngineResult<Self> {
        if read {
            return Ok(Self::never());
        }
        let of_gens = |gens: &[&Gen], glued| {
            let parts = gens.iter().map(|gen| match glued {
                true => free_inside(gen, env),
                false => free_gen(gen, env),
            });
            Ok(all_free(parts)? == Some(true))
        };
        let of_case = |case: &Case| Ok(free_body(case, env)? == Some(true));
        Ok(Self(ByRow::of(spec, of_gens, of_case)?))
    }

    pub fn never() -> Self {
        Self(ByRow::Always(false))
    }

    pub fn at(&self, pick: Option<usize>, subject: impl FnOnce(&str) -> String) -> bool {
        self.0.at(pick, subject).unwrap_or(false)
    }
}

/// [`FreeToRedraw`] of one generator; `None` when it prints one text whatever is drawn.
pub(super) fn free_gen(gen: &Gen, env: &Env) -> EngineResult<Option<bool>> {
    if belongs_to_its_row(gen) {
        return Ok(Some(false));
    }
    if let Some((values, weights)) = memory::listed_values(gen, env)? {
        return Ok(several_texts(&values, &weights).then_some(false));
    }
    Ok(Some(firmness_of_gen(gen, env)? == Firmness::Drawn))
}

/// Beside something else in a cell a number is not held to the length its row was dealt.
fn free_inside(gen: &Gen, env: &Env) -> EngineResult<Option<bool>> {
    match lengths_of(gen) {
        Some(_) => Ok(Some(false)),
        None => free_gen(gen, env),
    }
}

fn free_body(case: &Case, env: &Env) -> EngineResult<Option<bool>> {
    all_free(case.parts.iter().map(|part| match part {
        CasePart::Text(_) => Ok(None),
        CasePart::Gen(gen) => free_inside(gen, env),
        // Which case it takes is a share.
        CasePart::Mix(_) => Ok(Some(false)),
        CasePart::Switch(sw) => all_free(bodies(sw).map(|(_, body)| free_body(body, env))),
    }))
}

fn all_free(parts: impl Iterator<Item = EngineResult<Option<bool>>>) -> EngineResult<Option<bool>> {
    let mut all = None;
    for part in parts {
        match part? {
            Some(false) => return Ok(Some(false)),
            Some(true) => all = Some(true),
            None => {}
        }
    }
    Ok(all)
}

/// How firmly a cell made by this generator stands.
pub(super) fn firmness_of_gen(gen: &Gen, env: &Env) -> EngineResult<Firmness> {
    // An http answer is the service's word about its row.
    if belongs_to_its_row(gen) || gen.gen_type == "http" {
        return Ok(Firmness::Fixed);
    }
    let listed = |gen: &Gen| memory::listed_values(gen, env);
    if let Some((values, weights)) = shared_list(gen, &listed)? {
        return Ok(if several_texts(&values, &weights) {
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

/// Can a deck of these cards print more than one text?
fn several_texts(values: &[String], weights: &[u64]) -> bool {
    let mut dealt = values.iter().zip(weights).filter(|(_, w)| **w > 0);
    let first = dealt.next().map(|(value, _)| value);
    dealt.any(|(value, _)| Some(value) != first)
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
