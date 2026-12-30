//! Several decks dealt together, so that no row is dealt one text twice.
//!
//! **Why the decks have to know of each other.** The members of a `<distinct>` are dealt each from
//! a deck of its own, and on some rows two of them are dealt the same text. Drawing one of the two
//! again puts a card on the table that no deck held: over a thousand rows a list of 50/30/20 came
//! out 337/370/293. So nothing is drawn again here. The member TRADES its card with another row of
//! the same block, and every deck still holds exactly the cards it held.
//!
//! **One trade.** Row `o` is dealt `v` twice. Take a row `j` with no `v` on it and let the two rows
//! exchange the member's cards. Row `j` is glad of `v`. Row `o` gets `j`'s card `w`; if another
//! member of `o` already holds a `w`, that member exchanges too, and so on along the members. The
//! walk ends: it never comes back to a member, and `v` cannot come up in it, since `j` has none.
//! Afterwards row `o` repeats one text less and row `j` repeats nothing new. When the member finds
//! no such row, the other one that holds `v` looks for its own.
//!
//! A row without `v` is there to be found exactly when the block holds `v` no more times than it
//! has rows. Hence the whole rule about what a `<distinct>` can keep: **the shares of one text,
//! added up over the members, must not pass 100%.** Below that every share stays exact; above it no
//! arrangement exists, and the rows left over keep their repeat for the caller to deal with.
//!
//! **A member on some of the rows.** Under `parent="G.M"`, or in a `<case>`, a deck is dealt over the
//! rows of its own, numbered on their own. It takes part with those: [`Standing`] says which rows of
//! the run they are, and a card of it changes places only with another row it stands on. A
//! `<switch>` is one member with a deck for every case.
//!
//! The rule holds there for the rows of each kind, the ones the same decks stand on. Where a text is
//! dealt to more of them than there are, no trade among them helps: a member that stands on other
//! rows too has to give that text away there, for one these rows have room for
//! (`Block::make_room`). It is tried within a hundred rows before the whole block is asked, so a
//! short file is even too.
//!
//! **The block.** Cards are exchanged inside a block of rows that is a whole number of windows of
//! every deck, so a share that was exact in every window is exact in every block: a hundred rows
//! for whole-number percents, ten for shares in 10%. The nearest rows are asked first, those of the
//! same ten before any, so the run stays as even as it was dealt. A block reads nothing but the
//! decks, and never the length of the run: a longer run still begins with the shorter one.
//!
//! Windows that only come together after [`BLOCK_LIMIT`] rows — a list of names weighted by a
//! census beside a list of three — are exchanged in blocks of [`LONG_BLOCK`] rows instead, and a
//! card then stays inside the window it was dealt from, which keeps that window whole.
//!
//! **The part of a block.** Most groups never need the whole block. A deck gives out one card of
//! each tenth in every ten rows, so its weights alone say how many rows of ten can hold one text
//! ([`crowd_of`]). Where all the members together cannot crowd ten rows with a text, those ten rows
//! can always be settled among themselves, and they are a block of their own: every ten rows then
//! keep the cards they were dealt, and three rows cost ten rows of work, not a thousand. Failing
//! that, a hundred rows are asked the same.
//!
//! With a member on some of the rows there are no parts, and the block is never shorter than
//! [`LONG_BLOCK`]: how many rows of ten the member stands on is as even as the column that decides
//! it, and a wider block has room for the uneven tens. Only a pool built again on every row is
//! worked out ten or a hundred rows at a time, when it can never have more members than that.
//!
//! The port of the reference's `joint-deal.ts`.

use std::cell::RefCell;
use std::collections::{HashMap, HashSet};
use std::convert::Infallible;
use std::rc::Rc;
use std::sync::Arc;

use super::deck::{Deck, DeckShape};
use super::tally::Tally;

/// The longest block worked out as one.
const BLOCK_LIMIT: u64 = 10_000;

/// The block when the windows never line up within the limit.
const LONG_BLOCK: u64 = 1_000;

/// The parts a block may be cut into.
const PARTS: [u64; 2] = [10, 100];

/// Times a block is gone over for the rows that found no trade before.
const PASSES: usize = 3;

/// Rows asked to give a text away for the rest of their kind, and the exchanges tried for each.
const ASKED: usize = 40;
const ROOM_TRIES: usize = 10;

/// Rows on end that find no trade for a text before the rest of their kind stop looking.
const GIVE_UP: u32 = 10;

/// Blocks kept: the members are read together, and a group's rows run ahead.
const KEPT: usize = 4;

/// A text by its number among the texts the group has met.
type Text = u32;

/// The number of a card whose text was not asked yet.
const UNKNOWN: Text = 0;

/// The number of what repeats nothing: a blank, a value still to be drawn.
const NOTHING: Text = 1;

/// What a member's cards print: `None` for a blank and for a value still to be drawn, which
/// repeat nothing.
pub trait CardTexts: std::fmt::Debug {
    fn text_of(&self, card: usize) -> Option<String>;
}

/// The rows of the run a deck is dealt over, when they are not all of them: those of some values of
/// a list, counted by the deck of it.
#[derive(Debug)]
pub struct Standing {
    deciding: Deck,
    rows: Tally,
}

impl Standing {
    /// `on` says of every card of `deciding` whether the rows it is dealt to are among them.
    pub fn new(deciding: Deck, on: impl Iterator<Item = bool>) -> Self {
        let lanes: Vec<i32> = on.map(|on| if on { 0 } else { -1 }).collect();
        Self {
            rows: Tally::of_deck(&deciding, 1, lanes, None),
            deciding,
        }
    }

    /// The number of a row among them; none for a row that is not one of them.
    pub fn place_of(&self, idx: u64) -> Option<u64> {
        let Ok(place) = self.rows.before(idx, &self.cards());
        place
    }

    /// The row of this number.
    pub fn row_of(&self, place: u64) -> u64 {
        let Ok(row) = self.rows.row_of(0, place, &self.cards());
        row
    }

    fn cards(&self) -> impl Fn(u64) -> Result<i32, Infallible> + '_ {
        |idx| Ok(self.deciding.category_at(idx) as i32)
    }
}

/// A deck of a member, the texts of its cards, and [`crowd_of`] the two.
#[derive(Debug)]
pub struct JointDeck {
    pub deck: Deck,
    pub texts: Rc<dyn CardTexts>,
    pub crowd: u64,
    /// None when it is dealt over every row.
    pub stands: Option<Standing>,
    /// Its cards stay where they were dealt: another column counts them.
    pub still: bool,
}

/// The most rows of ten on which this deck prints one text.
pub fn crowd_of(deck: &DeckShape, texts: &dyn CardTexts) -> u64 {
    let tenth = deck.w / 10;
    let mut rows: HashMap<String, u64> = HashMap::new();
    for (card, &cards) in deck.q.iter().enumerate().filter(|(_, cards)| **cards > 0) {
        if let Some(text) = texts.text_of(card) {
            // So many cards lie side by side, in this many tenths at most, wherever they start.
            *rows.entry(text).or_default() += cards.min(cards.div_ceil(tenth) + 1);
        }
    }
    rows.into_values().max().unwrap_or(0)
}

/// Rows from `first` up to `end`.
#[derive(Clone, Copy, Debug)]
struct Rows {
    first: u64,
    end: u64,
}

/// What a group has worked out so far.
#[derive(Debug, Default)]
struct Worked {
    kept: Vec<Settled>,
    oldest: usize,
    number_of: HashMap<String, Text>,
    /// Per member and deck, the number of each card's text.
    numbers: Vec<Vec<Vec<Text>>>,
}

/// A member of a group: one deck, or several that stand on different rows.
type Member = Vec<JointDeck>;

/// The decks of one group, and the last rows worked out from them.
#[derive(Debug)]
struct Group {
    members: Vec<Member>,
    cut: Cut,
    worked: RefCell<Worked>,
}

impl Group {
    /// Where among the kept blocks the one with row `idx` is, worked out when it is not there.
    fn block_at(&self, worked: &mut Worked, idx: u64) -> usize {
        let held = |block: &Settled| block.rows.first <= idx && idx < block.rows.end;
        if let Some(at) = worked.kept.iter().position(held) {
            return at;
        }
        let settled = Block::settled(self, worked, self.cut.rows_of(idx));
        if worked.kept.len() < KEPT {
            worked.kept.push(settled);
            return worked.kept.len() - 1;
        }
        let at = worked.oldest;
        worked.oldest = (at + 1) % KEPT;
        worked.kept[at] = settled;
        at
    }
}

/// A deck's place in the group it is dealt with.
#[derive(Clone, Debug)]
pub struct Seat {
    group: Rc<Group>,
    member: usize,
    deck: usize,
}

impl Seat {
    /// The card row `idx` is dealt, `idx` counting the rows the deck stands on.
    pub fn card(&self, idx: u64) -> usize {
        let worked = &mut *self.group.worked.borrow_mut();
        let Some(stands) = &self.group.members[self.member][self.deck].stands else {
            let at = self.group.block_at(worked, idx);
            let block = &worked.kept[at];
            return block.cards[self.member][(idx - block.rows.first) as usize];
        };
        let held = |block: &Settled| block.card_at(self.member, self.deck, idx);
        if let Some(card) = worked.kept.iter().find_map(held) {
            return card;
        }
        // Read forward, the next place is in the next block.
        let newest = (worked.oldest + KEPT - 1) % KEPT;
        let next = worked.kept.get(newest).or(worked.kept.last());
        if let Some(end) = next.map(|block| block.rows.end) {
            let at = self.group.block_at(worked, end);
            if let Some(card) = held(&worked.kept[at]) {
                return card;
            }
        }
        let at = self.group.block_at(worked, stands.row_of(idx));
        held(&worked.kept[at]).unwrap_or(0)
    }
}

/// The decks of one group as decks that agree on every row, in the same order. `most_rows` is the
/// most rows anybody can ever read; none when a longer run may follow.
pub fn deal_together(members: Vec<Member>, most_rows: Option<usize>) -> Vec<Vec<Deck>> {
    let cut = Cut::of(&members, most_rows);
    let block = cut.block;
    let blank = |one: &JointDeck| vec![UNKNOWN; one.deck.shape.q.len()];
    let numbers = members
        .iter()
        .map(|decks| decks.iter().map(blank).collect());
    let worked = Worked {
        numbers: numbers.collect(),
        ..Worked::default()
    };
    let group = Rc::new(Group {
        members,
        cut,
        worked: RefCell::new(worked),
    });
    let seated = |m: usize, d: usize| {
        let JointDeck { deck, stands, .. } = &group.members[m][d];
        // A block of several windows is the member's window now; a longer window stays its own.
        let w = deck.window();
        let shape = if stands.is_none() && block % w == 0 && block != w {
            let times = block / w;
            Arc::new(DeckShape {
                w: block,
                q: deck.shape.q.iter().map(|cards| cards * times).collect(),
                ..DeckShape::clone(&deck.shape)
            })
        } else {
            deck.shape.clone()
        };
        let seat = Seat {
            group: group.clone(),
            member: m,
            deck: d,
        };
        Deck {
            shape,
            key: deck.key,
            seat: Some(seat),
        }
    };
    let decks_of = |(m, decks): (usize, &Member)| (0..decks.len()).map(|d| seated(m, d)).collect();
    group.members.iter().enumerate().map(decks_of).collect()
}

/// Which rows are worked out together with a row: a part of its block, or all of the block.
#[derive(Debug)]
struct Cut {
    block: u64,
    part: Option<u64>,
    /// The windows that would cut a part in two where they end inside the block.
    uneven: Vec<u64>,
}

impl Cut {
    fn of(members: &[Member], most_rows: Option<usize>) -> Self {
        let everywhere = || members.iter().flatten().filter(|one| one.stands.is_none());
        let windows = || everywhere().map(|one| one.deck.window());
        let stands = || {
            members
                .iter()
                .flatten()
                .filter_map(|one| one.stands.as_ref())
        };
        // Cards dealt to rows nobody reads need not be traded: a pool of three on every row.
        let few = |part: &u64| most_rows.is_some_and(|most| most as u64 <= *part);
        let block = PARTS
            .into_iter()
            .find(few)
            .unwrap_or_else(|| block_of(windows(), stands().map(|one| one.deciding.window())));
        if stands().next().is_some() {
            return Self {
                block,
                part: None,
                uneven: Vec::new(),
            };
        }
        // Is no text on more of `n` rows in a row than there are? They touch one ten of a window
        // more where its tens do not start with the block's.
        let settles = |n: u64| {
            let rows = everywhere().map(|JointDeck { deck, crowd, .. }| {
                let aligned = deck.window() % 10 == 0 || deck.window() == block;
                crowd * (n.div_ceil(10) + u64::from(!aligned))
            });
            rows.sum::<u64>() <= n
        };
        let fits = |n: &u64| 2 * n <= block && settles(*n) && settles(n + block % n);
        let part = PARTS.into_iter().find(fits);
        let cuts = |w: &u64| w % part.unwrap_or(1) != 0 && (block % w != 0 || w % 10 != 0);
        Self {
            block,
            part,
            uneven: windows().filter(cuts).collect(),
        }
    }

    fn rows_of(&self, idx: u64) -> Rows {
        let first = idx - idx % self.block;
        let end = first + self.block;
        let whole = Rows { first, end };
        let Some(part) = self.part else {
            return whole;
        };
        if self.uneven.iter().any(|w| first / w != (end - 1) / w) {
            return whole;
        }
        let last = self.block / part - 1;
        let k = ((idx - first) / part).min(last);
        let from = first + k * part;
        Rows {
            first: from,
            end: if k == last { end } else { from + part },
        }
    }
}

/// The rows after which every window ends at once, or [`LONG_BLOCK`] when that is too far. `deciding`
/// are the windows that say where the members on some of the rows stand.
fn block_of(windows: impl Iterator<Item = u64>, deciding: impl Iterator<Item = u64>) -> u64 {
    let lcm = |rows: u64, w: u64| rows * (w / super::deck::gcd(rows, w));
    let mut rows = 1;
    for w in windows {
        rows = lcm(rows, w);
        if rows > BLOCK_LIMIT {
            return LONG_BLOCK;
        }
    }
    let mut deciding = deciding.peekable();
    if deciding.peek().is_none() {
        return rows;
    }
    for w in deciding {
        rows = Some(lcm(rows, w))
            .filter(|both| *both <= BLOCK_LIMIT)
            .unwrap_or(rows);
    }
    rows * LONG_BLOCK.div_ceil(rows)
}

impl Worked {
    /// The number of the text deck `d` of member `m` prints with `card`.
    fn number(&mut self, m: usize, d: usize, card: usize, texts: &dyn CardTexts) -> Text {
        let known = &mut self.numbers[m][d][card];
        if *known == UNKNOWN {
            *known = texts.text_of(card).map_or(NOTHING, |text| {
                let next = NOTHING + 1 + self.number_of.len() as Text;
                *self.number_of.entry(text).or_insert(next)
            });
        }
        *known
    }
}

/// The rows of a deck in a block, in order, and the place of the first of them.
#[derive(Clone, Debug, Default)]
struct Placed {
    place: u64,
    at: Vec<usize>,
}

/// The rows worked out as one, settled: per member, the card of each row.
#[derive(Debug)]
struct Settled {
    rows: Rows,
    cards: Vec<Vec<usize>>,
    /// Per member and deck, where the deck stands; left empty for a member on every row.
    placed: Vec<Vec<Placed>>,
}

impl Settled {
    /// The card a deck of a member gives this place; none when the place is in another block.
    fn card_at(&self, m: usize, d: usize, place: u64) -> Option<usize> {
        let Placed { place: first, at } = &self.placed[m][d];
        let row = at.get(place.checked_sub(*first)? as usize)?;
        Some(self.cards[m][*row])
    }
}

/// What a search was for: a row to trade with, one to clear the way, room among the rows of a kind.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
enum What {
    Row,
    Clear,
    Room,
}

/// A search: what for, in the whole block or in the hundred, by which member, from a row of which
/// kind, and the text.
type Search = (What, bool, usize, usize, Text);

/// The rows worked out as one: the cards every member was dealt there, and their exchange.
struct Block<'g> {
    members: &'g [Member],
    cards: Vec<Vec<usize>>,
    texts: Vec<Vec<Text>>,
    /// The deck each row of a member was dealt from; none where the member does not stand.
    from: Vec<Vec<Option<usize>>>,
    /// The window a member's card may not leave; 0 when the block is made of whole windows.
    bounds: Vec<u64>,
    first: u64,
    rows: usize,
    /// The kind of each row: which members stand on it, and with which of their decks.
    kind_of: Vec<usize>,
    /// How many rows there are of each kind, and how often they hold each text.
    kinds: Vec<Kind>,
    /// The texts of each member in the block.
    printed: Vec<HashSet<Text>>,
    /// Searches that came to nothing since the last one that did not.
    failed: HashMap<Search, u32>,
}

#[derive(Debug, Default)]
struct Kind {
    rows: usize,
    held: HashMap<Text, usize>,
}

impl Kind {
    /// Do all the rows of this kind hold the text?
    fn is_full(&self, text: Text) -> bool {
        self.held.get(&text).copied().unwrap_or(0) >= self.rows
    }

    fn take(&mut self, text: Text) {
        if text != NOTHING {
            *self.held.entry(text).or_default() += 1;
        }
    }

    fn give(&mut self, text: Text) {
        if let Some(rows) = self.held.get_mut(&text) {
            *rows -= 1;
        }
    }
}

impl<'g> Block<'g> {
    fn settled(group: &'g Group, worked: &mut Worked, rows: Rows) -> Settled {
        let members = &group.members;
        let count = (rows.end - rows.first) as usize;
        let bound = |decks: &Member| {
            let w = decks[0].deck.window();
            let whole = decks[0].stands.is_some() || group.cut.block % w == 0;
            if whole {
                0
            } else {
                w
            }
        };
        let mut block = Self {
            members,
            cards: Vec::with_capacity(members.len()),
            texts: Vec::with_capacity(members.len()),
            from: Vec::with_capacity(members.len()),
            bounds: members.iter().map(bound).collect(),
            first: rows.first,
            rows: count,
            kind_of: Vec::new(),
            kinds: Vec::new(),
            printed: Vec::new(),
            failed: HashMap::new(),
        };
        let mut placed = Vec::with_capacity(members.len());
        for m in 0..members.len() {
            placed.push(block.deal(m, worked));
        }
        let repeating: Vec<usize> = (0..count).filter(|o| block.repeats(*o)).collect();
        if !repeating.is_empty() {
            block.count_kinds();
            block.settle(repeating);
        }
        Settled {
            rows,
            cards: block.cards,
            placed,
        }
    }

    /// The rows of the block as member `m` was dealt them.
    fn deal(&mut self, m: usize, worked: &mut Worked) -> Vec<Placed> {
        let decks = &self.members[m];
        let mut placed = vec![Placed::default(); decks.len()];
        let mut cards = Vec::with_capacity(self.rows);
        let mut texts = Vec::with_capacity(self.rows);
        let mut from = Vec::with_capacity(self.rows);
        for o in 0..self.rows {
            let idx = self.first + o as u64;
            let standing = decks.iter().enumerate().find_map(|(d, one)| {
                let place = one.stands.as_ref().map_or(Some(idx), |s| s.place_of(idx));
                place.map(|place| (d, one, place))
            });
            let Some((d, one, place)) = standing else {
                cards.push(0);
                texts.push(NOTHING);
                from.push(None);
                continue;
            };
            if one.stands.is_some() {
                let held = &mut placed[d];
                if held.at.is_empty() {
                    held.place = place;
                }
                held.at.push(o);
            }
            let card = one.deck.category_at(place);
            cards.push(card);
            texts.push(worked.number(m, d, card, &*one.texts));
            from.push(Some(d));
        }
        self.cards.push(cards);
        self.texts.push(texts);
        self.from.push(from);
        placed
    }

    fn count_kinds(&mut self) {
        let mut ids: HashMap<Vec<Option<usize>>, usize> = HashMap::new();
        for o in 0..self.rows {
            let on = self.from.iter().map(|from| from[o]).collect();
            let next = ids.len();
            let kind = *ids.entry(on).or_insert(next);
            if kind == next {
                self.kinds.push(Kind::default());
            }
            self.kind_of.push(kind);
            self.kinds[kind].rows += 1;
            for texts in &self.texts {
                self.kinds[kind].take(texts[o]);
            }
        }
        for texts in &self.texts {
            let printed = texts.iter().copied().filter(|text| *text != NOTHING);
            self.printed.push(printed.collect());
        }
    }

    /// Do two members hold one text on this row?
    fn repeats(&self, o: usize) -> bool {
        (1..self.texts.len()).any(|m| {
            let text = self.texts[m][o];
            text != NOTHING && self.holder_of(text, o, m).is_some()
        })
    }

    /// Trade until no row repeats a text, or nothing more can be traded.
    fn settle(&mut self, mut rows: Vec<usize>) {
        // The trades of the others may have made room for a row that found none.
        for _ in 0..PASSES {
            self.failed.clear();
            rows.retain(|o| !self.settle_row(*o));
            if rows.is_empty() {
                return;
            }
        }
    }

    /// Trade until row `o` repeats nothing; false when a repeat is left.
    fn settle_row(&mut self, o: usize) -> bool {
        let mut settled = true;
        let mut m = 1;
        while m < self.texts.len() {
            let text = self.texts[m][o];
            let held = (text != NOTHING).then(|| self.holder_of(text, o, m));
            let Some(other) = held.flatten() else {
                m += 1;
                continue;
            };
            // What the hundred rows around can settle stays there.
            settled = self.settle_pair(o, m, other, text, false)
                || self.settle_pair(o, m, other, text, true);
            // Each trade takes one repeat off the row, so starting over comes to an end.
            m = if settled { 1 } else { m + 1 };
        }
        settled
    }

    /// Take the text off one of the two members, asking the rows of the hundred, or, `far`, of the
    /// block.
    fn settle_pair(&mut self, o: usize, m: usize, other: usize, text: Text, far: bool) -> bool {
        if self.trade(o, m, text, far, None) || self.trade(o, other, text, far, None) {
            return true;
        }
        let kind = self.kind_of[o];
        let room = (What::Room, far, 0, kind, text);
        if self.given_up(&room) {
            return false;
        }
        let made = self.make_room(o, text, far);
        if !self.note(room, made) {
            return false;
        }
        // It may have been this row that gave it away.
        if self.texts[m][o] != text || self.texts[other][o] != text {
            return true;
        }
        self.failed.remove(&(What::Row, far, m, kind, text));
        self.failed.remove(&(What::Row, far, other, kind, text));
        self.trade(o, m, text, far, None) || self.trade(o, other, text, far, None)
    }

    /// The first member below `up_to` that holds `text` on row `o`.
    fn holder_of(&self, text: Text, o: usize, up_to: usize) -> Option<usize> {
        self.texts[..up_to].iter().position(|held| held[o] == text)
    }

    /// Give member `m` of row `o` another card for its `text`; false when no row can take it.
    /// Member `keep` holds on to its own card.
    fn trade(&mut self, o: usize, m: usize, text: Text, far: bool, keep: Option<usize>) -> bool {
        let what = keep.map_or(What::Row, |_| What::Clear);
        let key = (what, far, m, self.kind_of[o], text);
        if self.given_up(&key) {
            return false;
        }
        let found = rows_near(o, self.rows, far).any(|j| self.exchange(o, m, text, j, keep));
        self.note(key, found)
    }

    /// Did the last rows of this kind look in vain?
    fn given_up(&self, search: &Search) -> bool {
        self.failed.get(search).is_some_and(|n| *n >= GIVE_UP)
    }

    fn note(&mut self, search: Search, found: bool) -> bool {
        let failed = self.failed.entry(search).or_default();
        *failed = if found { 0 } else { *failed + 1 };
        found
    }

    /// Take `text` off one of the rows of this kind, all of which hold it: a member that stands on
    /// others too gives it away there, for a text these rows have room for.
    fn make_room(&mut self, o: usize, text: Text, far: bool) -> bool {
        let kind = self.kind_of[o];
        let giving: Vec<bool> = (0..self.members.len())
            .map(|m| self.can_give_away(kind, m, text))
            .collect();
        if !giving.contains(&true) {
            return false;
        }
        // First where nothing is in the way of the card coming in.
        for clearing in [false, true] {
            let mut tries = ASKED;
            for at in std::iter::once(o).chain(rows_near(o, self.rows, far)) {
                if self.kind_of[at] != kind {
                    continue;
                }
                let holder = self.holder_of(text, at, self.members.len());
                let Some(m) = holder.filter(|m| giving[*m]) else {
                    continue;
                };
                if self.give_away(at, m, text, clearing, far) {
                    return true;
                }
                tries -= 1;
                if tries == 0 {
                    break;
                }
            }
        }
        false
    }

    /// Does the member stand on other rows, which lack the text, and has it one these rows lack?
    fn can_give_away(&self, kind: usize, m: usize, text: Text) -> bool {
        let lack = |(k, other): (usize, &Kind)| k != kind && !other.is_full(text);
        self.members[m][0].stands.is_none()
            && self.kinds.iter().enumerate().any(lack)
            && self.printed[m]
                .iter()
                .any(|one| *one != text && !self.kinds[kind].is_full(*one))
    }

    /// Exchange the text for one from a row of another kind; `clearing` for one this row holds too.
    fn give_away(&mut self, o: usize, m: usize, text: Text, clearing: bool, far: bool) -> bool {
        let kind = self.kind_of[o];
        let all = self.members.len();
        let mut tries = ROOM_TRIES;
        for j in rows_near(o, self.rows, far) {
            let incoming = self.texts[m][j];
            let (here, there) = (&self.kinds[kind], &self.kinds[self.kind_of[j]]);
            if self.kind_of[j] == kind || incoming == text || !self.may_trade(m, o, j) {
                continue;
            }
            if (incoming != NOTHING && here.is_full(incoming)) || there.is_full(text) {
                continue;
            }
            let in_the_way = (incoming != NOTHING).then(|| self.holder_of(incoming, o, all));
            let in_the_way = in_the_way.flatten();
            if in_the_way.is_some() != clearing {
                continue;
            }
            let holder = self.holder_of(text, j, all);
            let given = holder.is_none_or(|holder| self.trade(j, holder, text, far, None))
                && in_the_way.is_none_or(|n| self.trade(o, n, incoming, far, Some(m)))
                && self.exchange(o, m, text, j, None);
            if given {
                return true;
            }
            tries -= 1;
            if tries == 0 {
                break;
            }
        }
        false
    }

    /// Exchange the cards of member `m`, and of those that have to go along, with row `j`.
    fn exchange(&mut self, o: usize, m: usize, text: Text, j: usize, keep: Option<usize>) -> bool {
        if self.holder_of(text, j, self.texts.len()).is_some() {
            return false;
        }
        let Some(members) = self.along(o, m, j) else {
            return false;
        };
        if keep.is_some_and(|keep| members.contains(&keep)) {
            return false;
        }
        let (here, there) = (self.kind_of[o], self.kind_of[j]);
        for n in members {
            if here != there {
                let (leaving, coming) = (self.texts[n][o], self.texts[n][j]);
                self.kinds[here].give(leaving);
                self.kinds[there].take(leaving);
                self.kinds[there].give(coming);
                self.kinds[here].take(coming);
            }
            self.cards[n].swap(o, j);
            self.texts[n].swap(o, j);
        }
        true
    }

    /// The members that have to exchange with row `j` for `m` to; none when one of them may not.
    fn along(&self, o: usize, m: usize, j: usize) -> Option<Vec<usize>> {
        let mut members = vec![m];
        let mut at = m;
        loop {
            if !self.may_trade(at, o, j) {
                return None;
            }
            let incoming = self.texts[at][j];
            let next = (0..self.texts.len())
                .find(|n| self.texts[*n][o] == incoming && !members.contains(n))
                .filter(|_| incoming != NOTHING);
            let Some(next) = next else {
                return Some(members);
            };
            members.push(next);
            at = next;
        }
    }

    /// May a member's cards on these two rows change places?
    fn may_trade(&self, m: usize, o: usize, j: usize) -> bool {
        let Some(d) = self.from[m][o] else {
            return false;
        };
        if self.from[m][j] != Some(d) || self.members[m][d].still {
            return false;
        }
        let window = self.bounds[m];
        let window_of = |row: usize| (self.first + row as u64) / window;
        window == 0 || window_of(o) == window_of(j)
    }
}

/// The other rows in the order they are asked: those of the same ten, of the same hundred, then,
/// `far`, the rest, the nearest first.
fn rows_near(o: usize, rows: usize, far: bool) -> impl Iterator<Item = usize> {
    let ten = o - o % 10;
    let same_ten = (1..10).map(move |d| ten + (o - ten + d) % 10);
    let around = move |reach: usize| {
        let both = (1..reach).flat_map(move |d| [Some(o + d), o.checked_sub(d)]);
        both.flatten()
            .filter(move |j| *j < rows && (*j < ten || *j >= ten + 10))
    };
    let near = around(100).filter(move |j| j / 100 == o / 100);
    let rest = around(if far { rows } else { 0 }).filter(move |j| j / 100 != o / 100);
    let same_ten = same_ten.filter(move |j| *j < rows);
    same_ten.chain(near).chain(rest)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::distribution::deck::{self, equal_weights, percent_weights};
    use std::cell::Cell;
    use std::collections::BTreeMap;

    #[derive(Clone, Debug)]
    struct Listed {
        values: Vec<String>,
        weights: Arc<[u64]>,
        asked: Rc<Cell<usize>>,
    }

    impl CardTexts for Listed {
        fn text_of(&self, card: usize) -> Option<String> {
            self.asked.set(self.asked.get() + 1);
            Some(self.values[card].clone())
        }
    }

    fn listed(values: &str, percent: Option<&str>) -> Listed {
        let values: Vec<String> = values.split(',').map(str::to_string).collect();
        let weights = match percent {
            None => equal_weights(values.len()),
            Some(_) => percent_weights(percent, values.len()).unwrap(),
        };
        Listed {
            values,
            weights,
            asked: Rc::default(),
        }
    }

    /// A list like one of names: every weight is light, and their sum is `total`.
    fn names(n: u64, total: u64) -> Listed {
        let rest = total - n * (n + 1) / 2;
        let weight = |i: u64| n - i + rest / n + u64::from(i < rest % n);
        Listed {
            values: (0..n).map(|i| format!("n{i}")).collect(),
            weights: (0..n).map(weight).collect(),
            asked: Rc::default(),
        }
    }

    fn alone(list: &Listed, m: usize) -> Deck {
        let key = deck::permute_key("joint", &format!("M{m}"));
        deck::deck_with(&list.weights, key).unwrap()
    }

    fn decks_of(lists: &[Listed]) -> Vec<Deck> {
        let member = |(m, list): (usize, &Listed)| {
            let deck = alone(list, m);
            vec![joint_deck(deck, list, None)]
        };
        let decks = deal_together(lists.iter().enumerate().map(member).collect(), None);
        decks.into_iter().flatten().collect()
    }

    fn joint_deck(deck: Deck, list: &Listed, stands: Option<Standing>) -> JointDeck {
        JointDeck {
            crowd: crowd_of(&deck.shape, list),
            texts: Rc::new(list.clone()),
            deck,
            stands,
            still: false,
        }
    }

    fn tally<'a>(texts: impl Iterator<Item = &'a str>) -> BTreeMap<&'a str, usize> {
        let mut counts = BTreeMap::new();
        for text in texts {
            *counts.entry(text).or_default() += 1;
        }
        counts
    }

    /// The text of every member on every row.
    fn deal(lists: &[Listed], count: u64) -> Vec<Vec<&str>> {
        let decks = decks_of(lists);
        let text = |m: usize, row| lists[m].values[decks[m].category_at(row)].as_str();
        let row = |row| (0..lists.len()).map(|m| text(m, row)).collect();
        (0..count).map(row).collect()
    }

    fn repeats(rows: &[Vec<&str>]) -> usize {
        let repeated = |row: &&Vec<&str>| tally(row.iter().copied()).len() < row.len();
        rows.iter().filter(repeated).count()
    }

    const HALF: Option<&str> = Some("50,30,20");

    #[test]
    fn both_shares_are_kept_and_nothing_repeats_from_the_first_ten_rows_on() {
        let lists = [listed("a,b,c", HALF), listed("a,b,c", HALF)];
        let rows = deal(&lists, 1000);
        assert_eq!(repeats(&rows), 0);
        for m in 0..2 {
            let all = tally(rows.iter().map(|row| row[m]));
            assert_eq!(all, BTreeMap::from([("a", 500), ("b", 300), ("c", 200)]));
            let ten = tally(rows[..10].iter().map(|row| row[m]));
            assert_eq!(ten, BTreeMap::from([("a", 5), ("b", 3), ("c", 2)]));
        }
    }

    #[test]
    fn the_rows_that_have_no_arrangement_are_left_and_no_more_of_them() {
        let lists = [listed("a,b", Some("60,40")), listed("a,b,c", HALF)];
        let rows = deal(&lists, 1000);
        assert_eq!(repeats(&rows), 100);
        let second = tally(rows.iter().map(|row| row[1]));
        assert_eq!(second, BTreeMap::from([("a", 500), ("b", 300), ("c", 200)]));
    }

    #[test]
    fn a_row_of_names_costs_ten_rows_and_not_the_whole_block() {
        for lists in [
            [names(200, 30_000), names(200, 30_000)],
            [names(200, 30_011), names(200, 30_011)],
            [names(200, 30_011), listed("a,b,c", HALF)],
        ] {
            let decks = decks_of(&lists);
            lists.iter().for_each(|list| list.asked.set(0));
            for row in 0..10 {
                for deck in &decks {
                    deck.category_at(row);
                }
            }
            // Each text is asked once, however many of the ten rows hold it.
            let asked: usize = lists.iter().map(|list| list.asked.get()).sum();
            assert!(asked <= 20, "{asked}");
        }
    }

    #[test]
    fn parts_of_any_size_repeat_nothing_and_keep_every_window() {
        let thirds = || listed("a,b,c", Some("33,33,34"));
        for lists in [
            vec![thirds(), thirds()],
            vec![names(200, 30_011), names(200, 30_011)],
            vec![names(120, 7_919), names(120, 7_919), names(120, 7_919)],
            vec![names(200, 30_011), names(120, 7_919), thirds()],
        ] {
            let rows = deal(&lists, 13_000);
            assert_eq!(repeats(&rows), 0);
            for (m, list) in lists.iter().enumerate() {
                let deck = alone(list, m);
                let w = deck.window();
                for start in (0..13_000 / w).map(|k| k * w) {
                    let window = start..start + w;
                    let together = tally(window.clone().map(|row| rows[row as usize][m]));
                    let own = window.map(|row| list.values[deck.category_at(row)].as_str());
                    assert_eq!(together, tally(own));
                }
            }
        }
    }
    // Decks on some of the rows: those where K is M, or F.

    fn deck_named(list: &Listed, name: &str) -> Deck {
        deck::deck_with(&list.weights, deck::permute_key("joint", name)).unwrap()
    }

    fn deciding() -> (Listed, Deck) {
        let list = listed("M,F", Some("40,60"));
        let deck = deck_named(&list, "K");
        (list, deck)
    }

    fn on(value: &str) -> Standing {
        let (list, deck) = deciding();
        Standing::new(deck, list.values.iter().map(|one| one == value))
    }

    /// A member: a list on every row, or the lists it has where K is one value and another.
    type Side = Vec<(Option<&'static str>, Listed)>;

    fn everywhere(list: Listed) -> Side {
        vec![(None, list)]
    }

    fn seated(sides: &[Side]) -> Vec<Vec<Deck>> {
        let member = |(m, side): (usize, &Side)| {
            let decks = side.iter().enumerate().map(|(d, (value, list))| {
                joint_deck(deck_named(list, &format!("{m}#{d}")), list, value.map(on))
            });
            decks.collect()
        };
        deal_together(sides.iter().enumerate().map(member).collect(), None)
    }

    /// The text of every member on every row; blank where it has none.
    fn rows_of(sides: &[Side], count: u64) -> Vec<Vec<&str>> {
        let decks = seated(sides);
        let stands = |value: &Option<&str>| value.map(on);
        let places: Vec<Vec<Option<Standing>>> = sides
            .iter()
            .map(|side| side.iter().map(|(value, _)| stands(value)).collect())
            .collect();
        let text = |m: usize, row: u64| {
            let mut own = sides[m].iter().enumerate();
            let found = own.find_map(|(d, (_, list))| {
                let place = places[m][d]
                    .as_ref()
                    .map_or(Some(row), |s| s.place_of(row))?;
                Some(list.values[decks[m][d].category_at(place)].as_str())
            });
            found.unwrap_or("")
        };
        let row = |row| (0..sides.len()).map(|m| text(m, row)).collect();
        (0..count).map(row).collect()
    }

    fn clashes(rows: &[Vec<&str>]) -> usize {
        let held = |row: &Vec<&'_ str>| row.iter().filter(|text| !text.is_empty()).count();
        let differ = |row: &Vec<&'_ str>| {
            let texts = row.iter().copied().filter(|text| !text.is_empty());
            tally(texts).len()
        };
        rows.iter().filter(|row| differ(row) < held(row)).count()
    }

    #[test]
    fn decks_on_some_of_the_rows_keep_their_shares_and_so_does_the_one_on_every_row() {
        let side = vec![
            (Some("M"), listed("a,b,c", HALF)),
            (Some("F"), listed("c,d", Some("50,50"))),
        ];
        let sides = [everywhere(listed("a,b,c", HALF)), side];
        let rows = rows_of(&sides, 1000);
        assert_eq!(clashes(&rows), 0);
        let whole = tally(rows.iter().map(|row| row[0]));
        assert_eq!(whole, BTreeMap::from([("a", 500), ("b", 300), ("c", 200)]));
        let (list, deck) = deciding();
        let at = |value: &str| {
            let there = |row: &usize| list.values[deck.category_at(*row as u64)] == value;
            tally((0..1000).filter(there).map(|row| rows[row][1]))
        };
        assert_eq!(at("M"), BTreeMap::from([("a", 200), ("b", 120), ("c", 80)]));
        assert_eq!(at("F"), BTreeMap::from([("c", 300), ("d", 300)]));
    }

    #[test]
    fn a_text_that_fills_their_rows_is_taken_off_the_deck_on_every_row() {
        // c stands on 60 + 40 percent of the M rows, so the first deck prints none there.
        let sides = [
            everywhere(listed("c,a,b", Some("40,40,20"))),
            vec![(Some("M"), listed("c,b", Some("60,40")))],
            vec![
                (Some("M"), listed("a,b,c,d", Some("10,10,40,40"))),
                (Some("F"), listed("d,b,a,c", Some("40,30,20,10"))),
            ],
        ];
        let rows = rows_of(&sides, 1000);
        assert_eq!(clashes(&rows), 0);
        let of = |m: usize| tally(rows.iter().map(|row| row[m]));
        assert_eq!(of(0), BTreeMap::from([("a", 400), ("b", 200), ("c", 400)]));
        assert_eq!(of(1), BTreeMap::from([("", 600), ("b", 160), ("c", 240)]));
        let third = [("a", 160), ("b", 220), ("c", 220), ("d", 400)];
        assert_eq!(of(2), BTreeMap::from(third));
    }

    #[test]
    fn decks_on_some_of_the_rows_are_read_the_same_whichever_place_is_asked_for_first() {
        let side = vec![
            (Some("M"), listed("a,b,c", HALF)),
            (Some("F"), listed("c,d", Some("50,50"))),
        ];
        let sides = [everywhere(listed("a,b,c", HALF)), side];
        let (decks, again) = (seated(&sides), seated(&sides));
        for (deck, other) in decks.iter().flatten().zip(again.iter().flatten()) {
            let in_order: Vec<usize> = (0..2500).map(|place| deck.category_at(place)).collect();
            for place in (0..2500).step_by(13).map(|k| k * 1601 % 2500) {
                assert_eq!(other.category_at(place), in_order[place as usize]);
            }
        }
    }

    #[test]
    fn decks_another_column_counts_keep_the_cards_they_were_dealt() {
        let half = listed("a,b,c", HALF);
        let own = deck_named(&half, "B");
        let mut side = joint_deck(own.clone(), &half, Some(on("M")));
        side.still = true;
        let whole = joint_deck(deck_named(&half, "A"), &half, None);
        let decks = deal_together(vec![vec![whole], vec![side]], None);
        for place in 0..800 {
            assert_eq!(decks[1][0].category_at(place), own.category_at(place));
        }
    }

    #[test]
    fn the_looking_stops_where_no_arrangement_exists() {
        // Every M row holds a and b already, and the first deck has nothing else to print.
        let even = || listed("a,b", Some("50,50"));
        let sides = [
            everywhere(even()),
            vec![(Some("M"), even())],
            vec![(Some("M"), listed("b,a", Some("50,50")))],
        ];
        let rows = rows_of(&sides, 1000);
        let whole = tally(rows.iter().map(|row| row[0]));
        assert_eq!(whole, BTreeMap::from([("a", 500), ("b", 500)]));
        assert_eq!(clashes(&rows), 400);
    }

    #[test]
    fn a_deck_with_few_rows_to_read_is_worked_out_ten_or_a_hundred_at_a_time() {
        for (most, rows) in [(3, 10), (12, 100), (101, 1000)] {
            let half = listed("a,b,c", HALF);
            let side = |name, stands| vec![joint_deck(deck_named(&half, name), &half, stands)];
            let members = vec![side("A", None), side("B", Some(on("M")))];
            assert_eq!(Cut::of(&members, Some(most)).block, rows);
        }
    }
}
