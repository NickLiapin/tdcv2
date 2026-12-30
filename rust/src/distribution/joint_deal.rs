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
//! Afterwards row `o` repeats one text less and row `j` repeats nothing new.
//!
//! A row without `v` is there to be found exactly when the block holds `v` no more times than it
//! has rows. Hence the whole rule about what a `<distinct>` can keep: **the shares of one text,
//! added up over the members, must not pass 100%.** Below that every share stays exact; above it no
//! arrangement exists, and the rows left over keep their repeat for the caller to deal with.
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
//! The port of the reference's `joint-deal.ts`.

use std::cell::RefCell;
use std::collections::HashMap;
use std::rc::Rc;
use std::sync::Arc;

use super::deck::{Deck, DeckShape};

/// The longest block worked out as one.
const BLOCK_LIMIT: u64 = 10_000;

/// The block when the windows never line up within the limit.
const LONG_BLOCK: u64 = 1_000;

/// The parts a block may be cut into.
const PARTS: [u64; 2] = [10, 100];

/// Blocks kept: the members are read together, and a group's rows run ahead.
const KEPT: usize = 4;

/// A text by its number among the texts the group has met.
type Text = u32;

/// The number of a card whose text was not asked yet.
const UNKNOWN: Text = 0;

/// The number of what repeats nothing: a blank, a value still to be drawn.
const NOTHING: Text = 1;

/// The cards of the rows worked out as one: per member, per row.
type Cards = Vec<Vec<usize>>;

/// What a member's cards print: `None` for a blank and for a value still to be drawn, which
/// repeat nothing.
pub trait CardTexts: std::fmt::Debug {
    fn text_of(&self, card: usize) -> Option<String>;
}

/// One member of a group: its deck, the texts of its cards, and [`crowd_of`] the two.
#[derive(Clone, Debug)]
pub struct JointMember {
    pub deck: Deck,
    pub texts: Rc<dyn CardTexts>,
    pub crowd: u64,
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
    kept: Vec<(Rows, Cards)>,
    oldest: usize,
    number_of: HashMap<String, Text>,
    /// Per member, the number of each card's text.
    numbers: Vec<Vec<Text>>,
}

/// The decks of one group, and the last rows worked out from them.
#[derive(Debug)]
struct Group {
    members: Vec<JointMember>,
    cut: Cut,
    worked: RefCell<Worked>,
}

/// A deck's place in the group it is dealt with.
#[derive(Clone, Debug)]
pub struct Seat {
    group: Rc<Group>,
    member: usize,
}

impl Seat {
    /// The card row `idx` is dealt.
    pub fn card(&self, idx: u64) -> usize {
        let worked = &mut *self.group.worked.borrow_mut();
        let held = |(rows, _): &(Rows, Cards)| rows.first <= idx && idx < rows.end;
        let at = worked.kept.iter().position(held).unwrap_or_else(|| {
            let rows = self.group.cut.rows_of(idx);
            let cards = Block::settled(&self.group, worked, rows);
            if worked.kept.len() < KEPT {
                worked.kept.push((rows, cards));
                return worked.kept.len() - 1;
            }
            let at = worked.oldest;
            worked.oldest = (at + 1) % KEPT;
            worked.kept[at] = (rows, cards);
            at
        });
        let (rows, cards) = &worked.kept[at];
        cards[self.member][(idx - rows.first) as usize]
    }
}

/// The decks of one group as decks that agree on every row.
pub fn deal_together(members: Vec<JointMember>) -> Vec<Deck> {
    let cut = Cut::of(&members);
    let block = cut.block;
    let blank = |member: &JointMember| vec![UNKNOWN; member.deck.shape.q.len()];
    let worked = Worked {
        numbers: members.iter().map(blank).collect(),
        ..Worked::default()
    };
    let group = Rc::new(Group {
        members,
        cut,
        worked: RefCell::new(worked),
    });
    let seated = group.members.iter().enumerate().map(|(member, held)| {
        let deck = &held.deck;
        // A block of several windows is the member's window now; a longer window stays its own.
        let w = deck.window();
        let shape = if block % w == 0 && block != w {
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
            member,
        };
        Deck {
            shape,
            key: deck.key,
            seat: Some(seat),
        }
    });
    seated.collect()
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
    fn of(members: &[JointMember]) -> Self {
        let block = block_of(members.iter().map(|member| member.deck.window()));
        // Is no text on more of `n` rows in a row than there are? They touch one ten of a window
        // more where its tens do not start with the block's.
        let settles = |n: u64| {
            let rows = members.iter().map(|JointMember { deck, crowd, .. }| {
                let aligned = deck.window() % 10 == 0 || deck.window() == block;
                crowd * (n.div_ceil(10) + u64::from(!aligned))
            });
            rows.sum::<u64>() <= n
        };
        let fits = |n: &u64| 2 * n <= block && settles(*n) && settles(n + block % n);
        let part = PARTS.into_iter().find(fits);
        let cuts = |w: &u64| w % part.unwrap_or(1) != 0 && (block % w != 0 || w % 10 != 0);
        let windows = members.iter().map(|member| member.deck.window());
        Self {
            block,
            part,
            uneven: windows.filter(cuts).collect(),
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

/// The rows after which every window ends at once, or [`LONG_BLOCK`] when that is too far.
fn block_of(windows: impl Iterator<Item = u64>) -> u64 {
    let mut rows = 1;
    for w in windows {
        rows *= w / super::deck::gcd(rows, w);
        if rows > BLOCK_LIMIT {
            return LONG_BLOCK;
        }
    }
    rows
}

impl Worked {
    /// The number of the text member `m` prints with `card`.
    fn number(&mut self, m: usize, card: usize, texts: &dyn CardTexts) -> Text {
        let known = &mut self.numbers[m][card];
        if *known == UNKNOWN {
            *known = texts.text_of(card).map_or(NOTHING, |text| {
                let next = NOTHING + 1 + self.number_of.len() as Text;
                *self.number_of.entry(text).or_insert(next)
            });
        }
        *known
    }
}

/// The rows worked out as one: the cards every member was dealt there, and their exchange.
struct Block {
    cards: Cards,
    texts: Vec<Vec<Text>>,
    /// The window a member's card may not leave; 0 when the block is made of whole windows.
    bounds: Vec<u64>,
    first: u64,
    rows: usize,
}

impl Block {
    fn settled(group: &Group, worked: &mut Worked, Rows { first, end }: Rows) -> Cards {
        let members = &group.members;
        let dealt = |deck: &Deck| (first..end).map(|i| deck.category_at(i)).collect();
        let cards: Cards = members.iter().map(|member| dealt(&member.deck)).collect();
        let mut texts = Vec::with_capacity(members.len());
        for (m, cards) in cards.iter().enumerate() {
            let number = |&card: &usize| worked.number(m, card, &*members[m].texts);
            texts.push(cards.iter().map(number).collect());
        }
        let bound = |w: u64| if group.cut.block % w == 0 { 0 } else { w };
        let windows = members.iter().map(|member| member.deck.window());
        let mut block = Self {
            cards,
            texts,
            bounds: windows.map(bound).collect(),
            first,
            rows: (end - first) as usize,
        };
        for o in 0..block.rows {
            block.settle(o);
        }
        block.cards
    }

    /// Trade until row `o` repeats nothing, or nothing more can be traded.
    fn settle(&mut self, o: usize) {
        let mut m = 1;
        while m < self.texts.len() {
            let text = self.texts[m][o];
            // Each trade takes one repeat off the row, so starting over comes to an end.
            if text != NOTHING && self.held(text, o, m) && self.trade(o, m, text) {
                m = 1;
            } else {
                m += 1;
            }
        }
    }

    /// Does a member below `up_to` hold `text` on row `o`?
    fn held(&self, text: Text, o: usize, up_to: usize) -> bool {
        self.texts[..up_to].iter().any(|texts| texts[o] == text)
    }

    /// Give member `m` of row `o` another card for its `text`; false when no row can take it.
    fn trade(&mut self, o: usize, m: usize, text: Text) -> bool {
        let ten = o - o % 10;
        for d in 1..10 {
            if self.exchange(o, m, text, ten + (o - ten + d) % 10) {
                return true;
            }
        }
        for d in 1..self.rows {
            if o + d >= ten + 10 && self.exchange(o, m, text, o + d) {
                return true;
            }
            if let Some(before) = o.checked_sub(d).filter(|&j| j < ten) {
                if self.exchange(o, m, text, before) {
                    return true;
                }
            }
        }
        false
    }

    fn exchange(&mut self, o: usize, m: usize, text: Text, j: usize) -> bool {
        if j >= self.rows || self.held(text, j, self.texts.len()) {
            return false;
        }
        let Some(members) = self.along(o, m, j) else {
            return false;
        };
        for n in members {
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
            let window = self.bounds[at];
            let window_of = |row: usize| (self.first + row as u64) / window;
            if window != 0 && window_of(o) != window_of(j) {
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
            JointMember {
                crowd: crowd_of(&deck.shape, list),
                texts: Rc::new(list.clone()),
                deck,
            }
        };
        deal_together(lists.iter().enumerate().map(member).collect())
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
}
