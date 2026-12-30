//! Counting rows in file order: what a tally answers must not depend on what it was asked
//! before, on how long its window is, or on how far a reader jumps.

use std::cell::Cell;
use std::collections::HashMap;
use std::convert::Infallible;

use tdcv2::distribution::deck::{deck_for_whole_run, deck_of, permute_key, Deck};
use tdcv2::distribution::tally::Tally;
use tdcv2::generators::repeat;

fn deck(weights: &[u64]) -> Deck {
    deck_of(weights, permute_key("tally-seed", "Column")).expect("a dealable deck")
}

/// The rank every row must get: how many earlier rows count in the same lane.
fn counted(deck: &Deck, n: u64, lane_of: &[i32]) -> Vec<Option<u64>> {
    let mut seen: HashMap<i32, u64> = HashMap::new();
    (0..n)
        .map(|i| {
            let lane = lane_of[deck.category_at(i)];
            (lane >= 0).then(|| {
                let next = seen.entry(lane).or_insert(0);
                *next += 1;
                *next - 1
            })
        })
        .collect()
}

/// A tally and the deck that answers it, asked the way the engines ask.
struct Asked<'a> {
    deck: &'a Deck,
    tally: Tally,
}

impl<'a> Asked<'a> {
    fn new(deck: &'a Deck, lanes: usize, lane_of: &[i32], steps: Option<Vec<u64>>) -> Self {
        Self {
            deck,
            tally: Tally::of_deck(deck, lanes, lane_of.to_vec(), steps),
        }
    }

    fn before(&self, idx: u64) -> Option<u64> {
        let card = |i: u64| Ok::<i32, Infallible>(self.deck.category_at(i) as i32);
        self.tally.before(idx, &card).expect("a deck never fails")
    }

    fn row_of(&self, lane: usize, held: u64) -> u64 {
        let card = |i: u64| Ok::<i32, Infallible>(self.deck.category_at(i) as i32);
        let row = self.tally.row_of(lane, held, &card);
        row.expect("a deck never fails")
    }

    fn totals(&self, idx: u64) -> Vec<u64> {
        let card = |i: u64| Ok::<i32, Infallible>(self.deck.category_at(i) as i32);
        self.tally.totals(idx, &card).expect("a deck never fails")
    }
}

#[test]
fn a_values_rows_are_numbered_in_the_order_of_the_rows() {
    let deck = deck(&[37, 41, 22]);
    let want = counted(&deck, 2500, &[0, 1, 2]);
    let asked = Asked::new(&deck, 3, &[0, 1, 2], None);
    let got: Vec<Option<u64>> = (0..2500).map(|i| asked.before(i)).collect();
    assert_eq!(got, want);
}

#[test]
fn it_finds_the_row_of_a_number() {
    let deck = deck(&[37, 41, 22]);
    let want = counted(&deck, 2500, &[0, 1, 2]);
    let asked = Asked::new(&deck, 3, &[0, 1, 2], None);
    for (i, rank) in (0..).zip(want) {
        assert_eq!(asked.row_of(deck.category_at(i), rank.unwrap()), i);
    }
}

#[test]
fn a_row_gets_the_same_number_whichever_rows_were_asked_for_before_it() {
    let deck = deck(&[37, 41, 22]);
    let want = counted(&deck, 2500, &[0, 1, 2]);
    let asked = Asked::new(&deck, 3, &[0, 1, 2], None);
    for k in 0..2500u64 {
        let i = (k * 1601) % 2500;
        assert_eq!(asked.before(i), want[i as usize], "row {i}");
    }
}

#[test]
fn several_values_count_as_one_lane_and_a_card_in_no_lane_is_left_out() {
    let deck = deck(&[37, 41, 22]);
    let lanes = [0, -1, 0];
    let want = counted(&deck, 1000, &lanes);
    let asked = Asked::new(&deck, 1, &lanes, None);
    let got: Vec<Option<u64>> = (0..1000).map(|i| asked.before(i)).collect();
    assert_eq!(got, want);
}

#[test]
fn a_tally_says_how_much_each_lane_holds_before_a_row() {
    let deck = deck(&[37, 41, 22]);
    let asked = Asked::new(&deck, 3, &[0, 1, 2], None);
    for n in [0u64, 1, 99, 100, 101, 250, 2500] {
        let mut want = vec![0u64; 3];
        for i in 0..n {
            want[deck.category_at(i)] += 1;
        }
        assert_eq!(asked.totals(n), want, "before row {n}");
    }
}

#[test]
fn a_card_adds_a_step_of_its_own() {
    let deck = deck(&[37, 41, 22]);
    let steps = [1u64, 2, 3];
    let asked = Asked::new(&deck, 1, &[0, 0, 0], Some(steps.to_vec()));
    let mut sum = 0;
    for i in 0..1000 {
        assert_eq!(asked.before(i), Some(sum), "row {i}");
        sum += steps[deck.category_at(i)];
    }
}

// 20,011 is prime, so the rows of this window never line up with a power of two.
const LONG: [u64; 2] = [7000, 13011];

#[test]
fn a_window_longer_than_one_stretch_is_numbered_reading_forward() {
    let deck = deck(&LONG);
    assert_eq!(deck.window(), 20011);
    let n = 3 * deck.window() + 500;
    let want = counted(&deck, n, &[0, 1]);
    let asked = Asked::new(&deck, 2, &[0, 1], None);
    let off = (0..n)
        .filter(|&i| asked.before(i) != want[i as usize])
        .count();
    assert_eq!(off, 0);
}

#[test]
fn a_row_reached_by_a_jump_is_numbered_the_same() {
    let deck = deck(&LONG);
    let want = counted(&deck, 3 * deck.window() + 500, &[0, 1]);
    let asked = Asked::new(&deck, 2, &[0, 1], None);
    for i in [
        45_000u64, 45_001, 3, 19_999, 60_100, 20_011, 20_010, 0, 59_000,
    ] {
        assert_eq!(asked.before(i), want[i as usize], "row {i}");
    }
}

#[test]
fn a_reader_that_looks_ahead_and_comes_back_is_answered() {
    let deck = deck(&LONG);
    let want = counted(&deck, 9000, &[0, 1]);
    let asked = Asked::new(&deck, 2, &[0, 1], None);
    for i in (0..8700u64).step_by(100) {
        assert_eq!(asked.before(i + 300), want[i as usize + 300]);
        assert_eq!(asked.before(i), want[i as usize]);
    }
}

#[test]
fn a_column_with_no_window_is_counted_from_the_first_row() {
    let asked = Cell::new(0u32);
    let card = |i: u64| {
        asked.set(asked.get() + 1);
        Ok::<i32, Infallible>(match i % 3 {
            0 => -1,
            1 => 0,
            _ => 1,
        })
    };
    let tally = Tally::counting(2);
    assert_eq!(tally.before(0, &card), Ok(None));
    assert_eq!(tally.before(10_000, &card), Ok(Some(3333)));
    assert_eq!(tally.before(9_999, &card), Ok(None));
    assert_eq!(tally.before(9_998, &card), Ok(Some(3332)));
    assert_eq!(tally.totals(9_999, &card), Ok(vec![3333, 3333]));
    // A row is worked out once however often its neighbours are asked for.
    assert!(asked.get() < 2 * 10_001, "asked {} times", asked.get());
}

#[test]
fn one_row_is_read_without_counting_anything() {
    let asked = Cell::new(0u32);
    let card = |_: u64| {
        asked.set(asked.get() + 1);
        Ok::<i32, Infallible>(0)
    };
    assert_eq!(Tally::counting(1).card(5_000_000, &card), Ok(0));
    assert_eq!(asked.get(), 1);
}

#[test]
fn a_row_that_cannot_be_answered_fails_as_itself_and_spoils_nothing() {
    let broken = Cell::new(true);
    let card = |i: u64| {
        if i == 40 && broken.get() {
            Err(format!("row {i}"))
        } else {
            Ok(0)
        }
    };
    let tally = Tally::counting(1);
    assert_eq!(tally.before(39, &card), Ok(Some(39)));
    assert_eq!(tally.before(90, &card), Err("row 40".to_string()));
    broken.set(false);
    assert_eq!(tally.before(90, &card), Ok(Some(90)));
}

#[test]
fn the_question_may_read_another_tally_while_it_is_answered() {
    // A branch's rows counted over a group's: the inner answer comes from a count of its own.
    let deck = deck(&[1, 1]);
    let inner = Asked::new(&deck, 2, &[0, 1], None);
    let card = |i: u64| {
        Ok::<i32, Infallible>(match inner.before(i) {
            Some(r) if r % 2 == 0 => 0,
            _ => -1,
        })
    };
    let outer = Tally::counting(1);
    let mut seen = 0;
    for i in 0..9000u64 {
        let want = (inner.before(i).is_some_and(|r| r % 2 == 0)).then_some(seen);
        assert_eq!(outer.before(i, &card), Ok(want), "row {i}");
        seen += u64::from(want.is_some());
    }
}

#[test]
fn a_deck_dealt_once_over_the_whole_run_is_numbered_in_row_order_too() {
    let deck = deck_for_whole_run(777, &[20, 80], "seed", "G").expect("a dealable deck");
    let want = counted(&deck, 777, &[0, 1]);
    let asked = Asked::new(&deck, 2, &[0, 1], None);
    let got: Vec<Option<u64>> = (0..777).map(|i| asked.before(i)).collect();
    assert_eq!(got, want);
    assert_eq!(asked.totals(777), deck.shape.q);
}

#[test]
fn a_deck_dealt_over_no_rows_holds_nothing() {
    let deck = deck_for_whole_run(0, &[20, 80], "seed", "G").expect("a dealable deck");
    assert_eq!(Asked::new(&deck, 2, &[0, 1], None).totals(0), vec![0, 0]);
}

fn deal(min: i32, max: i32) -> repeat::Deal {
    let spec = repeat::Spec {
        min,
        max,
        separator: ",".to_string(),
        lengths: None,
        accumulate: None,
        distinct: false,
    };
    repeat::deal(&spec, "seed", "col").expect("a deal")
}

#[test]
fn a_repeating_row_gets_the_slots_after_the_ones_the_rows_above_it_took() {
    let deal = deal(1, 3);
    let mut taken = 0u64;
    for p in 0..900u64 {
        assert_eq!(deal.at(p), (deal.keep_at(p), taken), "row {p}");
        taken += deal.keep_at(p) as u64;
    }
}

#[test]
fn a_fixed_repeat_takes_the_same_slots_on_every_row() {
    let deal = deal(3, 3);
    for p in [0u64, 1, 99, 100, 12_345] {
        assert_eq!(deal.at(p), (3, 3 * p));
    }
}
