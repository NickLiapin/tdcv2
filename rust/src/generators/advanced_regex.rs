//! `<gen type="advanced_regex" .../>` — the same finite subset, plus exact shares.
//!
//! `(?%{70:RU;20:US;10:DE})`
//!
//! Seventy per cent of the column reads `RU`, exactly — not "seventy per cent on
//! average". Branches are themselves full patterns, so a weighted choice can hold
//! a weighted choice.
//!
//! It lives beside the plain `regex` generator rather than inside it, because an
//! exact share is only meaningful over a whole column. That forces a different
//! way of generating: every row is built **together**, level by level, with rows
//! bucketed by the branch they were assigned. The plain generator builds one
//! value at a time and never has to know how many rows there are.
//!
//! A consequence worth stating: the two dialects consume the generator in
//! different orders, so the same pattern produces different data under `regex`
//! and `advanced_regex`. That is not a defect to be reconciled — it follows from
//! what an exact share requires.

use std::cell::RefCell;
use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::rc::Rc;

use super::rand;
use super::regex::{self, distinct, inverse, printable_ascii, MAX_GROUP_NESTING, SPACES};
use crate::distribution::deck::{self, Deck};
use crate::engine::{invalid, EngineResult};
use crate::format::whitespace::Trimmed;
use crate::memo::TextMemo;
use crate::numbers;
use crate::prng::seekable;
use crate::prng::Sfc32;
use crate::unicode;

#[derive(Clone, Debug)]
pub enum Node {
    Empty,
    Literal(char),
    Chars(Vec<char>),
    Sequence(Vec<Node>),
    Alternation(Vec<Node>),
    Repeat(Box<Node>, i32, i32),
    Capture(usize, Box<Node>, i64),
    Backref(usize),
    Weighted(Vec<Branch>),
    /// `(?if{sex=male:MR;sex=female:MS})` — pick a branch from what an EARLIER
    /// named group produced on this row.
    ///
    /// The one construct here that reads rather than draws. Everything else
    /// decides a row from randomness alone, which is why a pattern could describe
    /// an address or an identifier but never a title that agrees with a sex
    /// chosen two characters earlier.
    Conditional(Vec<CondBranch>),
}

#[derive(Clone, Debug)]
pub struct Branch {
    pub percent: f64,
    pub inner: Node,
}

#[derive(Clone, Debug)]
pub struct CondBranch {
    /// Which capture to read and what it must equal; `None` is the `*` branch,
    /// which always matches.
    ///
    /// Branches are tried in the order written and the first match wins, so a `*`
    /// is an "otherwise" wherever it stands — and a row matching NO branch
    /// produces nothing at all, which is what `*` exists to prevent.
    pub test: Option<(usize, String)>,
    pub inner: Node,
}

/// One row under construction: what it has so far, and what its groups captured.
#[derive(Default)]
struct RowState {
    out: String,
    captures: BTreeMap<usize, String>,
    /// Every weighted branch this row was dealt, in the order it met them — kept only when a
    /// unique column asks, so it can redraw the row along the SAME branches. `None` otherwise.
    dealt: Option<Vec<Dealt>>,
}

/// One weighted decision a row was dealt: the choice, by ADDRESS, and the branch it took.
///
/// An address rather than the node: two weighted choices written the same way would compare equal
/// by value and be confused. The address is only ever compared, never followed, and it stays put
/// because the tree lives behind the `Box` a [`Planned`] column owns.
type Dealt = (*const Node, usize);

pub fn generate(
    attrs: &BTreeMap<String, String>,
    count: usize,
    document_max_length: i32,
    prng: &mut Sfc32,
) -> EngineResult<Vec<String>> {
    let root = compiled_of(attrs, document_max_length)?;
    let mut rows: Vec<RowState> = (0..count).map(|_| RowState::default()).collect();
    let all: Vec<usize> = (0..count).collect();
    generate_into(&root, &mut rows, &all, prng, &mut None);
    Ok(rows.into_iter().map(|r| r.out).collect())
}

/// What a column walked row by row keys its draws by: the seed, the column's stream, and the
/// absolute row of each position.
pub struct RowKeys<'a> {
    pub seed: &'a str,
    pub stream_id: &'a str,
    pub rows: &'a [usize],
}

/// An `advanced_regex` column, walked one row at a time in row order.
///
/// Every draw a row makes comes from its own seekable stream, and every weighted choice
/// `(?%{70:RU;30:US})` keeps a deck of its own, keyed `{stream_id}#arx{k}` with `k` the choice's
/// place in the pattern, and deals its next card to the next row that REACHES it. Which rows reach
/// a choice nested under another, or under a repeat, is decided by the rows before them — never by
/// the rows after — so a longer run deals the same branches to the same rows and its shares are
/// exact in every full window of the rows that reached the choice.
///
/// Without `keys` — a one-row build, or one without a column of its own — the rows are walked as
/// one bucket and each choice is dealt from a deck keyed by a draw.
pub fn generate_column(
    attrs: &BTreeMap<String, String>,
    count: usize,
    document_max_length: i32,
    prng: &mut Sfc32,
    keys: Option<&RowKeys>,
) -> EngineResult<Vec<String>> {
    let root = compiled_of(attrs, document_max_length)?;
    let mut rows: Vec<RowState> = (0..count).map(|_| RowState::default()).collect();
    deal_rows(&root, &mut rows, prng, keys)?;
    Ok(rows.into_iter().map(|r| r.out).collect())
}

/// Fills `rows` the way [`generate_column`] deals them, so a `uniq="true"` column plans from
/// exactly the values the plain column would have written.
fn deal_rows(
    root: &Node,
    rows: &mut [RowState],
    prng: &mut Sfc32,
    keys: Option<&RowKeys>,
) -> EngineResult<()> {
    let Some(keys) = keys else {
        let all: Vec<usize> = (0..rows.len()).collect();
        generate_into(root, rows, &all, prng, &mut None);
        return Ok(());
    };
    let mut decks = ChoiceDecks::of(root, keys.seed, keys.stream_id)?;
    let mut dealer = |node: &Node| decks.deal(node);
    for i in 0..rows.len() {
        let row = keys.rows.get(i).copied().unwrap_or(i);
        let mut draw = seekable::generator(keys.seed, keys.stream_id, row as i32);
        generate_into(root, rows, &[i], &mut draw, &mut Some(&mut dealer));
    }
    Ok(())
}

/// Deals every weighted choice of a pattern from a deck of its own, keyed `{stream}#arx{k}` with
/// `k` the choice's place in the pattern: its next card goes to whoever reaches it next.
#[derive(Debug)]
pub struct ChoiceDecks(HashMap<*const Node, (Deck, u64)>);

impl ChoiceDecks {
    pub fn of(root: &Node, seed: &str, stream_id: &str) -> EngineResult<Self> {
        let mut ids: HashMap<*const Node, usize> = HashMap::new();
        let mut percents: HashMap<*const Node, Vec<f64>> = HashMap::new();
        number_weighted(root, &mut ids, &mut percents);
        let mut decks = HashMap::new();
        for (node, id) in &ids {
            let key = deck::permute_key(seed, &format!("{stream_id}#arx{id}"));
            let weights = deck::decimal_weights(&percents[node]);
            decks.insert(*node, (deck::deck_of(&weights, key)?, 0));
        }
        Ok(Self(decks))
    }

    fn deal(&mut self, node: &Node) -> usize {
        match self.0.get_mut(&(node as *const Node)) {
            Some((dealt, reached)) => {
                let branch = dealt.category_at(*reached);
                *reached += 1;
                branch
            }
            None => 0,
        }
    }
}

/// One text written from a pattern, with the branches it was dealt on the way.
#[derive(Debug)]
pub struct Walked {
    root: Rc<Node>,
    pub text: String,
    dealt: Vec<Dealt>,
}

impl Walked {
    /// Another text along the branches this one was dealt: the rest is drawn afresh, so no share
    /// moves. A draw that leads past another choice than this one met is thrown away; when none
    /// stays on the branches, the text itself comes back.
    pub fn again(&self, prng: &mut Sfc32) -> String {
        (0..WALKS_PER_REDRAW)
            .find_map(|_| walk_along(&self.root, &self.dealt, prng))
            .unwrap_or_else(|| self.text.clone())
    }

    /// The branches it was dealt: the same for every text of one column that was dealt the same.
    pub fn path(&self) -> Vec<(usize, usize)> {
        let met = self.dealt.iter();
        met.map(|(node, branch)| (*node as usize, *branch))
            .collect()
    }
}

/// Walks tried for one redraw before it answers with the value it was asked to replace.
const WALKS_PER_REDRAW: usize = 64;

/// Writes one text, taking every weighted choice from `decks`.
pub fn walk(root: &Rc<Node>, decks: &mut ChoiceDecks, prng: &mut Sfc32) -> Walked {
    let mut rows = [RowState {
        dealt: Some(Vec::new()),
        ..RowState::default()
    }];
    let mut dealer = |node: &Node| decks.deal(node);
    generate_into(root, &mut rows, &[0], prng, &mut Some(&mut dealer));
    let [row] = rows;
    Walked {
        root: root.clone(),
        text: row.out,
        dealt: row.dealt.unwrap_or_default(),
    }
}

/// Another text along the branches in `dealt`, or `None` if the walk strayed past another choice
/// than they are of.
fn walk_along(root: &Node, dealt: &[Dealt], prng: &mut Sfc32) -> Option<String> {
    let mut fresh = RowState::default();
    let mut cursor = 0usize;
    if !draw_along(root, &mut fresh, dealt, &mut cursor, prng) {
        return None;
    }
    (cursor == dealt.len()).then_some(fresh.out)
}

/// The pattern of a generator, compiled under its own length limit or the document's.
pub fn compiled_of(
    attrs: &BTreeMap<String, String>,
    document_max_length: i32,
) -> EngineResult<Rc<Node>> {
    let limit = regex::limit_of(attrs, document_max_length)?;
    compiled(attrs.get("value").map(String::as_str).unwrap_or(""), limit)
}

thread_local! {
    static COMPILED: RefCell<TextMemo<Node>> = RefCell::new(TextMemo::default());
}

/// [`compile`], once per pattern and limit — see [`crate::memo`].
fn compiled(pattern: &str, regex_max_length: i32) -> EngineResult<Rc<Node>> {
    if let Some(hit) = COMPILED.with(|m| m.borrow().get(regex_max_length, pattern)) {
        return Ok(hit);
    }
    let root = compile(pattern, regex_max_length)?;
    Ok(COMPILED.with(|m| m.borrow_mut().keep(regex_max_length, pattern, root)))
}

pub fn compile(pattern: &str, regex_max_length: i32) -> EngineResult<Node> {
    let mut parser = Parser::new(pattern);
    let root = parser.parse()?;
    let max = max_length(&root, &parser.capture_max_lengths)?;
    if max > i64::from(regex_max_length) {
        return invalid(&format!(
            "advanced_regex can produce {max} characters, which exceeds \
             regex_max_length={regex_max_length}"
        ));
    }
    Ok(root)
}

/// Can the pattern make an empty text? See [`regex::can_be_empty`](super::regex::can_be_empty).
pub fn can_be_empty(pattern: &str) -> bool {
    compile(pattern, i32::MAX).is_ok_and(|root| node_can_be_empty(&root))
}

fn node_can_be_empty(node: &Node) -> bool {
    match node {
        Node::Empty | Node::Backref(_) => true,
        Node::Literal(_) | Node::Chars(_) => false,
        Node::Sequence(parts) => parts.iter().all(node_can_be_empty),
        Node::Alternation(choices) => choices.iter().any(node_can_be_empty),
        Node::Repeat(inner, min, _) => *min == 0 || node_can_be_empty(inner),
        Node::Capture(_, inner, _) => node_can_be_empty(inner),
        Node::Weighted(branches) => branches
            .iter()
            .any(|branch| branch.percent > 0.0 && node_can_be_empty(&branch.inner)),
        // A row no branch answers for gets nothing, which is what a `*` branch prevents.
        Node::Conditional(branches) => {
            branches.iter().all(|branch| branch.test.is_some())
                || branches
                    .iter()
                    .any(|branch| node_can_be_empty(&branch.inner))
        }
    }
}

/// Does the pattern draw anything beside its weighted choices?
pub fn draws_freely(pattern: &str) -> bool {
    Parser::new(pattern)
        .parse()
        .is_ok_and(|root| node_draws_freely(&root))
}

fn node_draws_freely(node: &Node) -> bool {
    match node {
        Node::Empty | Node::Backref(_) | Node::Literal(_) => false,
        Node::Chars(chars) => chars.iter().any(|c| *c != chars[0]),
        Node::Alternation(choices) => choices.len() > 1 || choices.iter().any(node_draws_freely),
        Node::Repeat(inner, min, max) => max > min || (*max > 0 && node_draws_freely(inner)),
        Node::Sequence(parts) => parts.iter().any(node_draws_freely),
        Node::Capture(_, inner, _) => node_draws_freely(inner),
        Node::Weighted(branches) => branches.iter().any(|b| node_draws_freely(&b.inner)),
        Node::Conditional(branches) => branches.iter().any(|b| node_draws_freely(&b.inner)),
    }
}

/// Whether a pattern uses a weighted choice — the thing that needs a whole
/// column at once.
///
/// A malformed pattern is not this question's business; the real parse error
/// surfaces when the generator runs.
pub fn has_weighted_choice(pattern: &str) -> bool {
    let mut parser = Parser::new(pattern);
    match parser.parse() {
        Ok(_) => parser.weighted_choice_count > 0,
        Err(_) => false,
    }
}

// ── generating, a level at a time across every row ────────────────────────────

/// Deals the branch of a weighted choice to the next row that reaches it. A column built row by
/// row hands one in, keeping a deck per choice; without one, each bucket of rows is dealt from a
/// deck of its own.
type Dealer<'a> = Option<&'a mut dyn FnMut(&Node) -> usize>;

fn generate_into(
    node: &Node,
    rows: &mut [RowState],
    at: &[usize],
    prng: &mut Sfc32,
    deal: &mut Dealer,
) {
    if at.is_empty() {
        return;
    }
    match node {
        Node::Empty => {}
        Node::Literal(c) => {
            for &i in at {
                rows[i].out.push(*c);
            }
        }
        Node::Chars(values) => {
            for &i in at {
                let c = rand::pick(prng, values);
                rows[i].out.push(c);
            }
        }
        Node::Sequence(parts) => {
            for part in parts {
                generate_into(part, rows, at, prng, deal);
            }
        }
        Node::Alternation(choices) => {
            // Assign every row a branch first, then run each branch once over its
            // own rows.
            let mut buckets: Vec<Vec<usize>> = vec![Vec::new(); choices.len()];
            for &i in at {
                let pick = rand::next_int(prng, 0, choices.len() as i32);
                buckets[(pick.max(0) as usize).min(choices.len() - 1)].push(i);
            }
            for (choice, bucket) in choices.iter().zip(&buckets) {
                generate_into(choice, rows, bucket, prng, deal);
            }
        }
        Node::Repeat(inner, min, max) => {
            let counts: Vec<i32> = at
                .iter()
                .map(|_| rand::next_int(prng, *min, *max + 1))
                .collect();
            // One pass per repetition, over the rows still repeating — so every
            // row's first repetition is drawn before any row's second.
            for step in 0..*max {
                let active: Vec<usize> = at
                    .iter()
                    .zip(&counts)
                    .filter(|(_, &n)| n > step)
                    .map(|(&i, _)| i)
                    .collect();
                generate_into(inner, rows, &active, prng, deal);
            }
        }
        Node::Capture(index, inner, _) => {
            let starts: Vec<usize> = at.iter().map(|&i| rows[i].out.len()).collect();
            generate_into(inner, rows, at, prng, deal);
            for (&i, &start) in at.iter().zip(&starts) {
                let value = rows[i].out[start..].to_string();
                rows[i].captures.insert(*index, value);
            }
        }
        Node::Backref(index) => {
            for &i in at {
                let value = rows[i].captures.get(index).cloned().unwrap_or_default();
                rows[i].out.push_str(&value);
            }
        }
        Node::Weighted(choices) => {
            // The reason this generator exists: shares dealt from a deck, exact in every full
            // window of rows that reach the choice, rather than an independent draw per row.
            // Handed a dealer, the column is being built row by row and the dealer keeps the
            // deck; without one, this bucket is dealt from a deck keyed by a draw, card `i` to
            // the `i`-th row in it.
            let bucket_deck = if deal.is_some() {
                None
            } else {
                let percents: Vec<f64> = choices.iter().map(|b| b.percent).collect();
                deck::deck_of(
                    &deck::decimal_weights(&percents),
                    deck::drawn_key(prng.next()),
                )
                .ok()
            };
            let mut buckets: Vec<Vec<usize>> = vec![Vec::new(); choices.len()];
            for (k, &i) in at.iter().enumerate() {
                let which = match (&bucket_deck, deal.as_deref_mut()) {
                    (Some(dealt), _) => dealt.category_at(k as u64),
                    (None, Some(dealer)) => dealer(node),
                    (None, None) => 0,
                };
                buckets[which].push(i);
                if let Some(dealt) = rows[i].dealt.as_mut() {
                    dealt.push((node as *const Node, which));
                }
            }
            for (branch, bucket) in choices.iter().zip(&buckets) {
                generate_into(&branch.inner, rows, bucket, prng, deal);
            }
        }
        Node::Conditional(branches) => {
            // Each row to the FIRST branch it passes, then the branches in the
            // order written. Rows that pass no branch are left untouched —
            // nothing is appended — which is the only honest answer when the
            // pattern says nothing about the value the row actually holds.
            let mut buckets: Vec<Vec<usize>> = vec![Vec::new(); branches.len()];
            for &i in at {
                for (b, branch) in branches.iter().enumerate() {
                    let hit = match &branch.test {
                        None => true,
                        Some((capture, want)) => {
                            rows[i]
                                .captures
                                .get(capture)
                                .map(String::as_str)
                                .unwrap_or("")
                                == want
                        }
                    };
                    if hit {
                        buckets[b].push(i);
                        break;
                    }
                }
            }
            for (branch, bucket) in branches.iter().zip(&buckets) {
                generate_into(&branch.inner, rows, bucket, prng, deal);
            }
        }
    }
}

// ── uniq="true" over a pattern ───────────────────────────────────────────────

/// The most different strings a pattern can make — counted as [`regex::space_size`] counts, with a
/// weighted choice adding its branches and a conditional adding its branches plus the empty string
/// a row that matches none contributes (unless a `*` branch leaves no such row).
pub fn space_size(pattern: &str, regex_max_length: i32) -> EngineResult<u64> {
    Ok(space(&compile(pattern, regex_max_length)?, None))
}

/// A column dealt exactly as [`generate`] deals it, able to redraw one row without moving a single
/// exact share. See the TypeScript reference, `PlannedAdvancedColumn`, for the why.
pub struct Planned {
    root: Box<Node>,
    rows: Vec<RowState>,
    spine: bool,
    percents: HashMap<*const Node, Vec<f64>>,
    first: HashMap<String, Vec<Dealt>>,
    spaces: RefCell<HashMap<String, u64>>,
    /// The column as dealt — the same values [`generate`] deals.
    pub values: Vec<String>,
    pub total_space: u64,
    /// One key per row; rows with the same key were dealt the same branches.
    pub path_keys: Vec<String>,
}

/// Deal a column exactly as [`generate`] would, remembering each row's weighted branches.
pub fn plan(
    attrs: &BTreeMap<String, String>,
    count: usize,
    document_max_length: i32,
    prng: &mut Sfc32,
    keys: Option<&RowKeys>,
) -> EngineResult<Planned> {
    let limit = regex::limit_of(attrs, document_max_length)?;
    // Boxed BEFORE dealing: a row remembers each weighted choice by its address, and the address
    // of a node behind a Box does not change when the Box moves.
    let root = Box::new(compile(
        attrs.get("value").map(String::as_str).unwrap_or(""),
        limit,
    )?);
    let mut rows: Vec<RowState> = (0..count)
        .map(|_| RowState {
            dealt: Some(Vec::new()),
            ..RowState::default()
        })
        .collect();
    deal_rows(&root, &mut rows, prng, keys)?;

    let mut ids: HashMap<*const Node, usize> = HashMap::new();
    let mut percents: HashMap<*const Node, Vec<f64>> = HashMap::new();
    number_weighted(&root, &mut ids, &mut percents);
    let spine = on_spine(&root, false);
    let path_keys: Vec<String> = rows
        .iter()
        .map(|row| {
            if !spine {
                return String::new();
            }
            row.dealt
                .iter()
                .flatten()
                .map(|(node, branch)| format!("{}.{branch}", ids[node]))
                .collect::<Vec<_>>()
                .join("/")
        })
        .collect();
    let mut first: HashMap<String, Vec<Dealt>> = HashMap::new();
    for (key, row) in path_keys.iter().zip(&rows) {
        first
            .entry(key.clone())
            .or_insert_with(|| row.dealt.clone().unwrap_or_default());
    }
    let values = rows.iter().map(|row| row.out.clone()).collect();
    let total_space = space(&root, None);
    Ok(Planned {
        root,
        rows,
        spine,
        percents,
        first,
        spaces: RefCell::new(HashMap::new()),
        values,
        total_space,
        path_keys,
    })
}

impl Planned {
    /// The strings a path can make, or `None` when the shares cannot be counted apart.
    pub fn path_space(&self, key: &str) -> Option<u64> {
        if !self.spine {
            return None;
        }
        if let Some(&known) = self.spaces.borrow().get(key) {
            return Some(known);
        }
        let along: HashMap<*const Node, usize> = self
            .first
            .get(key)
            .map(|dealt| dealt.iter().copied().collect())
            .unwrap_or_default();
        let counted = space(&self.root, Some(&along));
        self.spaces.borrow_mut().insert(key.to_string(), counted);
        Some(counted)
    }

    /// `70% (branch 1 of 2)`, joined by ` → `, for a refusal.
    pub fn describe_path(&self, key: &str) -> String {
        // Empty where the shares are not counted apart: every row is then in one group, and naming
        // the branches its first row happened to take would describe a share nobody is held to.
        if !self.spine {
            return String::new();
        }
        self.first
            .get(key)
            .map(|dealt| {
                dealt
                    .iter()
                    .map(|(node, branch)| {
                        let shares = &self.percents[node];
                        format!(
                            "{}% (branch {} of {})",
                            numbers::to_text(shares[*branch]),
                            branch + 1,
                            shares.len()
                        )
                    })
                    .collect::<Vec<_>>()
                    .join(" → ")
            })
            .unwrap_or_default()
    }

    /// One more value for `row` along its dealt branches, or `None` if the walk strayed.
    pub fn redraw(&self, row: usize, prng: &mut Sfc32) -> Option<String> {
        let dealt = self.rows[row].dealt.as_deref().unwrap_or(&[]);
        walk_along(&self.root, dealt, prng)
    }
}

/// One row walked as [`generate_into`] walks a bucket of one — except that a weighted choice takes
/// the branch the row was dealt. `false` as soon as it meets a weighted choice the row did not
/// meet at this point the first time.
fn draw_along(
    node: &Node,
    row: &mut RowState,
    dealt: &[Dealt],
    cursor: &mut usize,
    prng: &mut Sfc32,
) -> bool {
    match node {
        Node::Empty => true,
        Node::Literal(c) => {
            row.out.push(*c);
            true
        }
        Node::Chars(values) => {
            let c = rand::pick(prng, values);
            row.out.push(c);
            true
        }
        Node::Sequence(parts) => {
            for part in parts {
                if !draw_along(part, row, dealt, cursor, prng) {
                    return false;
                }
            }
            true
        }
        Node::Alternation(choices) => {
            let pick = rand::next_int(prng, 0, choices.len() as i32);
            let which = (pick.max(0) as usize).min(choices.len() - 1);
            draw_along(&choices[which], row, dealt, cursor, prng)
        }
        Node::Repeat(inner, min, max) => {
            let times = rand::next_int(prng, *min, *max + 1);
            for _ in 0..times {
                if !draw_along(inner, row, dealt, cursor, prng) {
                    return false;
                }
            }
            true
        }
        Node::Capture(index, inner, _) => {
            let start = row.out.len();
            if !draw_along(inner, row, dealt, cursor, prng) {
                return false;
            }
            let captured = row.out[start..].to_string();
            row.captures.insert(*index, captured);
            true
        }
        Node::Backref(index) => {
            let value = row.captures.get(index).cloned().unwrap_or_default();
            row.out.push_str(&value);
            true
        }
        Node::Weighted(choices) => {
            let Some(&(taken, branch)) = dealt.get(*cursor) else {
                return false;
            };
            if !std::ptr::eq(taken, node) {
                return false;
            }
            *cursor += 1;
            draw_along(&choices[branch].inner, row, dealt, cursor, prng)
        }
        Node::Conditional(branches) => {
            for branch in branches {
                let hit = match &branch.test {
                    None => true,
                    Some((capture, want)) => {
                        row.captures.get(capture).map(String::as_str).unwrap_or("") == want
                    }
                };
                if hit {
                    return draw_along(&branch.inner, row, dealt, cursor, prng);
                }
            }
            true
        }
    }
}

fn number_weighted(
    node: &Node,
    ids: &mut HashMap<*const Node, usize>,
    percents: &mut HashMap<*const Node, Vec<f64>>,
) {
    match node {
        Node::Sequence(parts) | Node::Alternation(parts) => {
            for part in parts {
                number_weighted(part, ids, percents);
            }
        }
        Node::Repeat(inner, _, _) | Node::Capture(_, inner, _) => {
            number_weighted(inner, ids, percents);
        }
        Node::Weighted(choices) => {
            let at = ids.len();
            ids.insert(node as *const Node, at);
            percents.insert(
                node as *const Node,
                choices.iter().map(|b| b.percent).collect(),
            );
            for branch in choices {
                number_weighted(&branch.inner, ids, percents);
            }
        }
        Node::Conditional(branches) => {
            for branch in branches {
                number_weighted(&branch.inner, ids, percents);
            }
        }
        _ => {}
    }
}

/// Every weighted choice passed exactly once by each row reaching its parent.
fn on_spine(node: &Node, under_draw: bool) -> bool {
    match node {
        Node::Weighted(choices) => !under_draw && choices.iter().all(|b| on_spine(&b.inner, false)),
        Node::Sequence(parts) => parts.iter().all(|p| on_spine(p, under_draw)),
        Node::Capture(_, inner, _) => on_spine(inner, under_draw),
        Node::Alternation(choices) => choices.iter().all(|c| on_spine(c, true)),
        Node::Repeat(inner, _, _) => on_spine(inner, true),
        Node::Conditional(branches) => branches.iter().all(|b| on_spine(&b.inner, true)),
        _ => true,
    }
}

fn times(a: u64, b: u64) -> u64 {
    a.saturating_mul(b).min(regex::SPACE_CAP)
}

fn plus(a: u64, b: u64) -> u64 {
    a.saturating_add(b).min(regex::SPACE_CAP)
}

/// Strings `node` can make — along `along`'s branches where it names a weighted choice.
fn space(node: &Node, along: Option<&HashMap<*const Node, usize>>) -> u64 {
    match node {
        Node::Empty | Node::Literal(_) | Node::Backref(_) => 1,
        Node::Chars(values) => values.iter().collect::<BTreeSet<_>>().len() as u64,
        Node::Sequence(parts) => parts.iter().fold(1, |n, p| times(n, space(p, along))),
        Node::Alternation(choices) => choices.iter().fold(0, |n, c| plus(n, space(c, along))),
        Node::Capture(_, inner, _) => space(inner, along),
        Node::Repeat(inner, min, max) => {
            let each = space(inner, along);
            let mut term = 1u64;
            for _ in 0..*min {
                term = times(term, each);
            }
            let mut total = 0u64;
            for _ in *min..=*max {
                total = plus(total, term);
                term = times(term, each);
            }
            total
        }
        Node::Weighted(choices) => {
            if let Some(&forced) = along.and_then(|a| a.get(&(node as *const Node))) {
                return space(&choices[forced].inner, along);
            }
            choices
                .iter()
                .fold(0, |n, b| plus(n, space(&b.inner, along)))
        }
        Node::Conditional(branches) => {
            let total = branches
                .iter()
                .fold(0, |n, b| plus(n, space(&b.inner, along)));
            // A row that matches no branch appends nothing: one more outcome, unless `*` catches it.
            if branches.iter().any(|b| b.test.is_none()) {
                total
            } else {
                plus(total, 1)
            }
        }
    }
}

fn max_length(node: &Node, capture_max_lengths: &BTreeMap<usize, i64>) -> EngineResult<i64> {
    Ok(match node {
        Node::Empty => 0,
        Node::Literal(_) | Node::Chars(_) => 1,
        Node::Sequence(parts) => {
            let mut total = 0i64;
            for part in parts {
                total = guard(total + max_length(part, capture_max_lengths)?)?;
            }
            total
        }
        Node::Alternation(choices) => {
            let mut best = 0i64;
            for choice in choices {
                best = best.max(max_length(choice, capture_max_lengths)?);
            }
            best
        }
        Node::Repeat(inner, _, max) => {
            guard(max_length(inner, capture_max_lengths)?.saturating_mul(i64::from(*max)))?
        }
        Node::Capture(_, _, len) => *len,
        Node::Backref(index) => capture_max_lengths.get(index).copied().unwrap_or(0),
        Node::Weighted(choices) => {
            let mut best = 0i64;
            for branch in choices {
                best = best.max(max_length(&branch.inner, capture_max_lengths)?);
            }
            best
        }
        // The longest branch: a row takes exactly one of them, so the widest the
        // conditional can be is the widest branch — never their sum.
        Node::Conditional(branches) => {
            let mut best = 0i64;
            for branch in branches {
                best = best.max(max_length(&branch.inner, capture_max_lengths)?);
            }
            best
        }
    })
}

fn guard(value: i64) -> EngineResult<i64> {
    if value < 0 || value > i64::from(i32::MAX) {
        return invalid("advanced_regex: maximum length is too large");
    }
    Ok(value)
}

// ── parsing ──────────────────────────────────────────────────────────────────

/// Inside a weighted branch these end it, on top of the usual `)` and `|`.
const BRANCH_STOP: &[char] = &[';', '}'];

const NO_STOP: &[char] = &[];

struct Parser {
    pattern: Vec<char>,
    pos: usize,
    open_groups: usize,
    capture_count: usize,
    closed_capture_count: usize,
    weighted_choice_count: usize,
    capture_max_lengths: BTreeMap<usize, i64>,
    /// `(?<name>…)` → its capture index, filled as each named group CLOSES.
    ///
    /// Closing rather than opening, so `(?<a>(?if{a=x:y}))` cannot read the group
    /// it is inside: at that point the group has produced nothing, and the
    /// condition would compare against the empty string on every row.
    group_names: BTreeMap<String, usize>,
    /// Every name written down, closed or not. The map above only learns a name
    /// when its group closes, so checking THAT for a repeat misses the nested
    /// spelling — `(?<a>(?<a>x))` — where the inner group closes first and the
    /// outer then overwrites it. Which of the two `(?if{a=…})` reads would be
    /// decided by parse order, so both spellings are refused here instead.
    declared_names: BTreeSet<String>,
}

struct ClassAtom {
    values: Vec<char>,
    single: Option<char>,
}

impl Parser {
    fn new(pattern: &str) -> Self {
        Self {
            pattern: pattern.chars().collect(),
            pos: 0,
            open_groups: 0,
            capture_count: 0,
            closed_capture_count: 0,
            group_names: BTreeMap::new(),
            declared_names: BTreeSet::new(),
            weighted_choice_count: 0,
            capture_max_lengths: BTreeMap::new(),
        }
    }

    fn parse(&mut self) -> EngineResult<Node> {
        let node = self.alternation(NO_STOP)?;
        if !self.at_end() {
            return self.error(&format!("unexpected \"{}\"", self.peek().unwrap_or(' ')));
        }
        Ok(node)
    }

    fn alternation(&mut self, stop: &[char]) -> EngineResult<Node> {
        let mut choices = vec![self.sequence(stop)?];
        while self.peek() == Some('|') {
            self.pos += 1;
            choices.push(self.sequence(stop)?);
        }
        Ok(if choices.len() == 1 {
            choices.pop().expect("just checked")
        } else {
            Node::Alternation(choices)
        })
    }

    fn sequence(&mut self, stop: &[char]) -> EngineResult<Node> {
        let mut parts = Vec::new();
        while let Some(ch) = self.peek() {
            if ch == ')' || ch == '|' || stop.contains(&ch) {
                break;
            }
            parts.push(self.repeated_atom()?);
        }
        Ok(match parts.len() {
            0 => Node::Empty,
            1 => parts.pop().expect("just checked"),
            _ => Node::Sequence(parts),
        })
    }

    fn repeated_atom(&mut self) -> EngineResult<Node> {
        let atom = self.atom()?;
        match self.peek() {
            None => Ok(atom),
            Some('?') => {
                self.pos += 1;
                self.finish_repeat(atom, 0, 1)
            }
            Some('*') => self.error("unbounded \"*\" quantifier is not allowed; use \"{0,n}\""),
            Some('+') => self.error("unbounded \"+\" quantifier is not allowed; use \"{1,n}\""),
            Some('{') => self.bounded_repeat(atom),
            Some(_) => Ok(atom),
        }
    }

    fn finish_repeat(&mut self, node: Node, min: i32, max: i32) -> EngineResult<Node> {
        if max < min {
            return self.error(&format!("invalid quantifier bounds {{{min},{max}}}"));
        }
        match self.peek() {
            Some('?') => return self.error("lazy quantifiers are not supported"),
            Some('*' | '+' | '{') => return self.error("stacked quantifiers are not supported"),
            _ => {}
        }
        Ok(Node::Repeat(Box::new(node), min, max))
    }

    fn bounded_repeat(&mut self, node: Node) -> EngineResult<Node> {
        self.expect('{')?;
        let min_text = self.digit_run();
        if min_text.is_empty() {
            return self.error("quantifier must start with a number");
        }
        let min = self.safe_int(&min_text)?;
        if self.peek() == Some('}') {
            self.pos += 1;
            return self.finish_repeat(node, min, min);
        }
        self.expect(',')?;
        let max_text = self.digit_run();
        if max_text.is_empty() {
            return self.error("unbounded \"{n,}\" quantifier is not allowed; use \"{n,m}\"");
        }
        let max = self.safe_int(&max_text)?;
        self.expect('}')?;
        self.finish_repeat(node, min, max)
    }

    fn atom(&mut self) -> EngineResult<Node> {
        match self.peek() {
            None => Ok(Node::Empty),
            Some('(') => {
                if self.open_groups == MAX_GROUP_NESTING {
                    return self.error(&format!(
                        "groups nest deeper than {MAX_GROUP_NESTING} levels"
                    ));
                }
                self.open_groups += 1;
                let group = self.group()?;
                self.open_groups -= 1;
                Ok(group)
            }
            Some('[') => self.char_class(),
            Some('\\') => self.escape(),
            Some('.') => {
                self.pos += 1;
                Ok(chars_node(printable_ascii()))
            }
            Some('^' | '$') => {
                self.pos += 1;
                Ok(Node::Empty)
            }
            Some(ch @ ('*' | '+' | '?' | '{')) => {
                self.error(&format!("quantifier \"{ch}\" has no target"))
            }
            Some(ch) => {
                self.pos += 1;
                Ok(Node::Literal(ch))
            }
        }
    }

    fn group(&mut self) -> EngineResult<Node> {
        self.expect('(')?;
        if self.peek() == Some('?') && self.starts_here("?%{") {
            self.pos += 3;
            let weighted = self.weighted_choice()?;
            self.expect(')')?;
            return Ok(weighted);
        }

        if self.peek() == Some('?') && self.starts_here("?if{") {
            self.pos += 4;
            let conditional = self.conditional()?;
            self.expect(')')?;
            return Ok(conditional);
        }

        let mut capturing = true;
        let mut name: Option<String> = None;
        if self.peek() == Some('?') {
            if self.peek_at(1) == Some(':') {
                self.pos += 2;
                capturing = false;
            } else if self.starts_here("?<")
                // `(?<=…)` and `(?<!…)` are LOOKBEHIND, not a group called "=" or "!".
                && !matches!(self.peek_at(2), Some('=') | Some('!'))
            {
                self.pos += 2;
                name = Some(self.group_name()?);
            } else {
                return self.error(
                    "this group is not supported — advanced_regex has (?:…), (?<name>…), \
                     (?%{…}) and (?if{…}). Lookaround and numbered conditionals decide what a \
                     pattern MATCHES, and nothing here is matching anything",
                );
            }
        }

        let index = if capturing {
            self.capture_count += 1;
            self.capture_count
        } else {
            0
        };

        let node = self.alternation(NO_STOP)?;
        self.expect(')')?;
        if !capturing {
            return Ok(node);
        }

        self.closed_capture_count = self.closed_capture_count.max(index);
        let group_max = max_length(&node, &self.capture_max_lengths)?;
        self.capture_max_lengths.insert(index, group_max);
        if let Some(name) = name {
            self.group_names.insert(name, index);
        }
        Ok(Node::Capture(index, Box::new(node), group_max))
    }

    /// The `name` of `(?<name>…)`, up to the closing `>`.
    fn group_name(&mut self) -> EngineResult<String> {
        let start = self.pos;
        while !self.at_end() && self.peek() != Some('>') {
            self.pos += 1;
        }
        let name: String = self.pattern[start..self.pos].iter().collect();
        self.expect('>')?;
        if name.is_empty() {
            return self.error("a named group needs a name: (?<sex>…)");
        }
        let mut chars = name.chars();
        let head_ok = chars
            .next()
            .is_some_and(|c| c.is_ascii_alphabetic() || c == '_');
        if !head_ok || !chars.all(|c| c.is_ascii_alphanumeric() || c == '_') {
            return self.error(&format!(
                "group name \"{name}\" must start with a letter or \"_\" and hold only \
                 letters, digits and \"_\""
            ));
        }
        // Two groups under one name would make `(?if{name=…})` a coin toss between
        // them, decided by whichever the parser happened to record last.
        if self.declared_names.contains(&name) {
            return self.error(&format!("group name \"{name}\" is already used"));
        }
        self.declared_names.insert(name.clone());
        Ok(name)
    }

    /// `?if{sex=male:MR;sex=female:MS}` — the `(?if{` is already consumed.
    ///
    /// Each branch is a full pattern, so weighted choices and further conditionals
    /// nest inside them exactly as they do inside a weighted branch.
    fn conditional(&mut self) -> EngineResult<Node> {
        let mut branches: Vec<CondBranch> = Vec::new();
        while !self.at_end() {
            self.skip_spaces();
            if self.peek() == Some('}') {
                return self.error("conditional must contain at least one branch");
            }
            let test = self.conditional_test()?;
            let inner = self.alternation(BRANCH_STOP)?;
            branches.push(CondBranch { test, inner });

            match self.peek() {
                Some(';') => {
                    self.pos += 1;
                }
                Some('}') => {
                    self.pos += 1;
                    return Ok(Node::Conditional(branches));
                }
                _ => return self.error("expected \";\" or \"}\" in conditional"),
            }
        }
        self.error("unterminated conditional")
    }

    /// `name=value` before a branch's `:`, or `*` for the branch that always matches.
    fn conditional_test(&mut self) -> EngineResult<Option<(usize, String)>> {
        let start = self.pos;
        while !self.at_end() && !matches!(self.peek(), Some(':') | Some('}')) {
            self.pos += 1;
        }
        let raw: String = self.pattern[start..self.pos].iter().collect();
        self.expect(':')?;
        if raw == "*" {
            return Ok(None);
        }
        let Some(split) = raw.find('=') else {
            return self.error(&format!(
                "conditional branch \"{raw}\" must read a group: name=value, or \"*\" for \
                 every other row"
            ));
        };
        let name = raw[..split].trimmed().to_string();
        let Some(&capture) = self.group_names.get(&name) else {
            // Declared LATER is the same as not declared at all here: the pattern
            // is generated left to right, so a group further along has produced
            // nothing to compare against and the branch could never be taken.
            return self.error(&format!(
                "conditional reads \"{name}\", which no (?<{name}>…) group before it declares"
            ));
        };
        Ok(Some((capture, raw[split + 1..].to_string())))
    }

    fn weighted_choice(&mut self) -> EngineResult<Node> {
        let mut choices: Vec<Branch> = Vec::new();
        while !self.at_end() {
            self.skip_spaces();
            if self.peek() == Some('}') {
                return self.error("weighted choice must contain at least one branch");
            }

            let percent = self.weight()?;
            self.skip_spaces();
            self.expect(':')?;
            let inner = self.alternation(BRANCH_STOP)?;
            choices.push(Branch { percent, inner });

            match self.peek() {
                Some(';') => {
                    self.pos += 1;
                    continue;
                }
                Some('}') => {
                    self.pos += 1;
                    let sum: f64 = choices.iter().map(|b| b.percent).sum();
                    if (sum - 100.0).abs() > 0.0001 {
                        return self.error(&format!(
                            "weighted choice percentages sum to {}, expected 100",
                            numbers::to_text(sum)
                        ));
                    }
                    self.weighted_choice_count += 1;
                    return Ok(Node::Weighted(choices));
                }
                _ => return self.error("expected \";\" or \"}\" in weighted choice"),
            }
        }
        self.error("unterminated weighted choice")
    }

    fn weight(&mut self) -> EngineResult<f64> {
        let start = self.pos;
        while let Some(ch) = self.peek() {
            if !ch.is_ascii_digit() && ch != '.' {
                break;
            }
            self.pos += 1;
        }
        let raw: String = self.pattern[start..self.pos].iter().collect();
        match raw.parse::<f64>() {
            Ok(v) if v.is_finite() && v >= 0.0 => Ok(v),
            _ => self.error(&format!("invalid weighted choice percent \"{raw}\"")),
        }
    }

    fn char_class(&mut self) -> EngineResult<Node> {
        self.expect('[')?;
        let negated = self.peek() == Some('^');
        if negated {
            self.pos += 1;
        }

        let mut collected: Vec<char> = Vec::new();
        let mut saw_atom = false;
        while let Some(ch) = self.peek() {
            if ch == ']' {
                break;
            }
            saw_atom = true;
            let start = self.read_class_atom()?;
            if self.peek() == Some('-') && self.peek_at(1).is_some() && self.peek_at(1) != Some(']')
            {
                self.pos += 1;
                let end = self.read_class_atom()?;
                let (Some(lo), Some(hi)) = (start.single, end.single) else {
                    return self
                        .error("character class ranges must use single-character endpoints");
                };
                if lo > hi {
                    return self.error(&format!("invalid character range \"{lo}-{hi}\""));
                }
                collected.extend(unicode::between(lo, hi));
            } else {
                collected.extend(start.values);
            }
        }

        self.expect(']')?;
        if !saw_atom {
            return self.error("empty character classes are not supported");
        }

        let final_chars = if negated {
            let excluded = distinct(&collected);
            printable_ascii()
                .iter()
                .copied()
                .filter(|c| !excluded.contains(c))
                .collect()
        } else {
            distinct(&collected)
        };

        if final_chars.is_empty() {
            return self.error("character class has no available characters");
        }
        Ok(chars_node(&final_chars))
    }

    fn read_class_atom(&mut self) -> EngineResult<ClassAtom> {
        let Some(ch) = self.peek() else {
            return self.error("unterminated character class");
        };
        if ch == '\\' {
            return self.class_escape();
        }
        self.pos += 1;
        Ok(ClassAtom {
            values: vec![ch],
            single: Some(ch),
        })
    }

    fn class_escape(&mut self) -> EngineResult<ClassAtom> {
        self.expect('\\')?;
        let ch = self.escaped_char()?;
        let set = |values: Vec<char>| {
            Ok(ClassAtom {
                values,
                single: None,
            })
        };
        match ch {
            'd' => set(regex::digits().to_vec()),
            'D' => set(inverse(regex::digits())),
            'w' => set(regex::word().to_vec()),
            'W' => set(inverse(regex::word())),
            's' => set(SPACES.to_vec()),
            'S' => set(inverse(&SPACES)),
            'a' if self.peek() == Some('{') => set(self.named_alphabet()?),
            'n' | 'r' => self.error("multiline escapes are not supported"),
            't' => Ok(ClassAtom {
                values: vec!['\t'],
                single: Some('\t'),
            }),
            'p' | 'P' => self.error("Unicode property classes are not supported"),
            'x' | 'u' => {
                let char = self.hex_escape(ch)?;
                Ok(ClassAtom {
                    values: vec![char],
                    single: Some(char),
                })
            }
            _ => match super::regex_escape::escaped_literal(ch) {
                Ok(char) => Ok(ClassAtom {
                    values: vec![char],
                    single: Some(char),
                }),
                Err(message) => self.error(&message),
            },
        }
    }

    fn escape(&mut self) -> EngineResult<Node> {
        self.expect('\\')?;
        let ch = self.escaped_char()?;
        if ch.is_ascii_digit() {
            let index_text = format!("{ch}{}", self.digit_run());
            let index = self.safe_int(&index_text)?;
            if index <= 0 || index as usize > self.closed_capture_count {
                return self.error(&format!(
                    "backreference \"\\{index_text}\" points to a group that is not generated yet"
                ));
            }
            return Ok(Node::Backref(index as usize));
        }

        match ch {
            'k' => self.named_backref(),
            'd' => Ok(chars_node(regex::digits())),
            'D' => Ok(chars_node(&inverse(regex::digits()))),
            'w' => Ok(chars_node(regex::word())),
            'W' => Ok(chars_node(&inverse(regex::word()))),
            's' => Ok(chars_node(&SPACES)),
            'S' => Ok(chars_node(&inverse(&SPACES))),
            'a' if self.peek() == Some('{') => Ok(chars_node(&self.named_alphabet()?)),
            'n' | 'r' => self.error("multiline escapes are not supported"),
            't' => Ok(Node::Literal('\t')),
            'p' | 'P' => self.error("Unicode property classes are not supported"),
            'x' | 'u' => Ok(Node::Literal(self.hex_escape(ch)?)),
            _ => match super::regex_escape::escaped_literal(ch) {
                Ok(char) => Ok(Node::Literal(char)),
                Err(message) => self.error(&message),
            },
        }
    }

    /// `\k<area>` — the `\k` is already consumed.
    ///
    /// Missing until now, and missing SILENTLY: `\k` fell to the `_ => Literal(ch)` arm, so
    /// `(?<a>[A-Z]{2})-\k<a>` produced `RI-k<a>` while `type="regex"` produced `RI-RI` from the
    /// same pattern and seed. A value that looks plausible, passes every format check and
    /// reaches the file is the worst way for a generator to be wrong, and this was the only
    /// construct here that failed that way — a numbered `\1` already worked, and every other
    /// unsupported construct is refused by name.
    ///
    /// The `_` arm is not at fault and is left alone: "an unknown escape is the character
    /// itself" is a deliberate rule shared with `regex` (`\q` is `q` in both). `\k` simply
    /// inherited it instead of reaching a branch of its own.
    ///
    /// `group_names` is keyed on the group CLOSING, so it already carries the rule this needs:
    /// a name further along the pattern has produced nothing to repeat.
    fn named_backref(&mut self) -> EngineResult<Node> {
        if self.peek() != Some('<') {
            return self.error("a named backreference is written \"\\k<area>\"");
        }
        self.pos += 1;
        let start = self.pos;
        while !self.at_end() && self.peek() != Some('>') {
            self.pos += 1;
        }
        let name: String = self.pattern[start..self.pos].iter().collect();
        self.expect('>')?;
        match self.group_names.get(&name) {
            Some(index) => Ok(Node::Backref(*index)),
            None => self.error(&format!(
                "named backreference \"\\k<{name}>\" points to a group that is not generated yet"
            )),
        }
    }

    fn named_alphabet(&mut self) -> EngineResult<Vec<char>> {
        self.expect('{')?;
        let mut name = String::new();
        while let Some(ch) = self.peek() {
            if ch == '}' {
                break;
            }
            name.push(ch);
            self.pos += 1;
        }
        self.expect('}')?;

        if name.is_empty() {
            return self.error("alphabet escape \"\\a{...}\" requires a non-empty name");
        }
        // `^[A-Za-z0-9._-]+$`
        if !name
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'.' || b == b'_' || b == b'-')
        {
            return self.error(&format!("invalid alphabet name \"{name}\""));
        }
        match unicode::chars(&name) {
            Some(resolved) => Ok(resolved.to_vec()),
            None => self.error(&format!("unknown alphabet \"{name}\"")),
        }
    }

    /// `\xHH` or `\uHHHH`, the `x` or `u` already read.
    fn hex_escape(&mut self, kind: char) -> EngineResult<char> {
        let mut hex = String::new();
        for _ in 0..super::regex_escape::hex_digits(kind) {
            match self.peek() {
                Some(c) if c.is_ascii_hexdigit() => {
                    self.pos += 1;
                    hex.push(c);
                }
                _ => break,
            }
        }
        match super::regex_escape::decode_hex(kind, &hex) {
            Ok(char) => Ok(char),
            Err(message) => self.error(&message),
        }
    }

    fn escaped_char(&mut self) -> EngineResult<char> {
        let Some(ch) = self.peek() else {
            return self.error("dangling escape at end of pattern");
        };
        self.pos += 1;
        Ok(ch)
    }

    fn digit_run(&mut self) -> String {
        let mut text = String::new();
        while let Some(ch) = self.peek() {
            if !ch.is_ascii_digit() {
                break;
            }
            text.push(ch);
            self.pos += 1;
        }
        text
    }

    fn skip_spaces(&mut self) {
        while matches!(self.peek(), Some(' ') | Some('\t')) {
            self.pos += 1;
        }
    }

    fn expect(&mut self, expected: char) -> EngineResult<()> {
        match self.peek() {
            Some(actual) if actual == expected => {
                self.pos += 1;
                Ok(())
            }
            Some(actual) => self.error(&format!("expected \"{expected}\" but found \"{actual}\"")),
            None => self.error(&format!(
                "expected \"{expected}\" but found \"end of pattern\""
            )),
        }
    }

    fn starts_here(&self, text: &str) -> bool {
        text.chars()
            .enumerate()
            .all(|(i, c)| self.pattern.get(self.pos + i) == Some(&c))
    }

    fn at_end(&self) -> bool {
        self.pos >= self.pattern.len()
    }

    fn peek(&self) -> Option<char> {
        self.pattern.get(self.pos).copied()
    }

    fn peek_at(&self, ahead: usize) -> Option<char> {
        self.pattern.get(self.pos + ahead).copied()
    }

    fn safe_int(&self, text: &str) -> EngineResult<i32> {
        match text.parse::<i32>() {
            Ok(v) if v >= 0 => Ok(v),
            _ => self.error(&format!("invalid quantifier number \"{text}\"")),
        }
    }

    fn error<T>(&self, message: &str) -> EngineResult<T> {
        invalid(&format!("advanced_regex: {message} at offset {}", self.pos))
    }
}

fn chars_node(values: &[char]) -> Node {
    Node::Chars(distinct(values))
}
