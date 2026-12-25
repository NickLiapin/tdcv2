//! The shared deck vectors, read the way every port reads them: every key, weight source,
//! shape, rescale, deal, whole-run deck and repeat slot recomputed from what the file states and
//! compared with what it pins.
//!
//! A deck is how an exact share is laid out over rows, and a deck that deals one card
//! differently moves a value onto another row in every engine at once — so the arithmetic is
//! pinned here, below the engines, where a disagreement names the function that caused it.

mod common;

use std::convert::Infallible;

use tdcv2::distribution::deck::{
    self, decimal_weights, deck_for_whole_run, deck_of, deck_shape, equal_weights, mask_weights,
    window_key, Deck,
};
use tdcv2::distribution::even_deal::EvenDeal;
use tdcv2::distribution::tally::Tally;
use tdcv2::generators::repeat;
use tdcv2::json::Value;

fn vectors() -> Value {
    let manifest = common::read_fixture("manifest.json");
    let file = manifest
        .get("vectorFiles")
        .and_then(|v| v.get("deck"))
        .and_then(Value::as_str)
        .expect("manifest.vectorFiles.deck");
    common::read_fixture(file)
}

fn section<'a>(all: &'a Value, name: &str) -> &'a [Value] {
    let items = all
        .get(name)
        .and_then(Value::as_array)
        .unwrap_or_else(|| panic!("deck-vectors.json has no \"{name}\""));
    assert!(!items.is_empty(), "an empty \"{name}\" would pass anything");
    items
}

fn int(v: &Value, key: &str) -> u64 {
    v.get(key)
        .and_then(Value::as_f64)
        .unwrap_or_else(|| panic!("no number \"{key}\" in {v:?}")) as u64
}

fn ints(v: &Value, key: &str) -> Vec<u64> {
    v.get(key)
        .and_then(Value::as_array)
        .unwrap_or_else(|| panic!("no array \"{key}\" in {v:?}"))
        .iter()
        .map(|x| x.as_f64().expect("a number") as u64)
        .collect()
}

fn text<'a>(v: &'a Value, key: &str) -> &'a str {
    v.get(key)
        .and_then(Value::as_str)
        .unwrap_or_else(|| panic!("no string \"{key}\" in {v:?}"))
}

/// A deck's rows numbered value by value: how many earlier rows were dealt the same one.
struct Ranks<'a> {
    deck: &'a Deck,
    tally: Tally,
}

impl<'a> Ranks<'a> {
    fn of(deck: &'a Deck) -> Self {
        let values = deck.shape.q.len();
        let own: Vec<i32> = (0..values as i32).collect();
        Self {
            deck,
            tally: Tally::of_deck(deck, values, own, None),
        }
    }

    fn at(&self, idx: u64) -> u64 {
        let card = |i: u64| Ok::<i32, Infallible>(self.deck.category_at(i) as i32);
        match self.tally.before(idx, &card) {
            Ok(rank) => rank.expect("every card is a lane of its own"),
            Err(never) => match never {},
        }
    }
}

/// The four numbers a shape is pinned by.
fn assert_shape(weights: &[u64], shape: &Value, label: &str) {
    let got = deck_shape(weights).expect("a dealable deck");
    assert_eq!(got.a, ints(shape, "a"), "{label}: a");
    assert_eq!(got.s, int(shape, "S"), "{label}: S");
    assert_eq!(got.w, int(shape, "W"), "{label}: W");
    assert_eq!(got.q, ints(shape, "q"), "{label}: q");
}

#[test]
fn the_fixture_is_schema_one_and_every_section_is_present() {
    let all = vectors();
    assert_eq!(all.get("schemaVersion").and_then(Value::as_i64), Some(1));
    for name in [
        "windowKey",
        "evenSlots",
        "permuteKey",
        "weights",
        "rescale",
        "deals",
        "repeats",
        "wholeRun",
        "tallies",
    ] {
        section(&all, name);
    }
}

#[test]
fn window_keys_match_the_reference() {
    let all = vectors();
    for v in section(&all, "windowKey") {
        assert_eq!(
            u64::from(window_key(int(v, "key") as u32, int(v, "w"))),
            int(v, "expected"),
            "windowKey({v:?})"
        );
    }
}

#[test]
fn a_window_is_dealt_evenly_place_by_place() {
    let all = vectors();
    for v in section(&all, "evenSlots") {
        let (n, key) = (int(v, "n"), int(v, "key") as u32);
        let got: Vec<u64> = ints(v, "places")
            .into_iter()
            .map(|o| EvenDeal::of(n).slot(o, key))
            .collect();
        assert_eq!(got, ints(v, "slots"), "{n} cards under {key}");
    }
}

#[test]
fn permute_keys_are_read_as_unsigned() {
    let all = vectors();
    for v in section(&all, "permuteKey") {
        assert_eq!(
            u64::from(deck::permute_key(text(v, "seed"), text(v, "stream"))),
            int(v, "expected"),
            "permuteKey({v:?})"
        );
    }
}

#[test]
fn every_weight_source_becomes_the_pinned_integers_and_shape() {
    let all = vectors();
    for v in section(&all, "weights") {
        let pinned = ints(v, "weights");
        let weights: Vec<u64> = match text(v, "source") {
            "mask" => {
                mask_weights(text(v, "mask"), int(v, "valueCount") as usize).expect("a valid mask")
            }
            "equal" => equal_weights(int(v, "valueCount") as usize).to_vec(),
            "decimal" => {
                let values: Vec<f64> = v
                    .get("values")
                    .and_then(Value::as_array)
                    .expect("values")
                    .iter()
                    .map(|x| x.as_f64().expect("a number"))
                    .collect();
                decimal_weights(&values)
            }
            "pack" => pinned.clone(),
            other => panic!("unknown weight source {other:?}"),
        };
        assert_eq!(weights, pinned, "weights of {v:?}");
        assert_shape(&weights, v.get("shape").expect("shape"), &format!("{v:?}"));
    }
}

#[test]
fn decks_heavier_than_two_to_the_thirty_seats_rescale_to_the_pinned_shape() {
    let all = vectors();
    for v in section(&all, "rescale") {
        let shape = v.get("shape").expect("shape");
        assert_shape(&ints(v, "weights"), shape, &format!("{v:?}"));
        assert!(int(shape, "S") <= 1 << 30);
    }
}

#[test]
fn every_deal_lands_on_the_pinned_slot_category_and_rank() {
    let all = vectors();
    for v in section(&all, "deals") {
        let key = deck::permute_key(text(v, "seed"), text(v, "stream"));
        assert_eq!(u64::from(key), int(v, "key"), "key of {v:?}");
        let dealt = deck_of(&ints(v, "weights"), key).expect("a dealable deck");
        assert_eq!(dealt.window(), int(v, "W"), "W of {v:?}");
        let ranks = Ranks::of(&dealt);
        for row in v.get("rows").and_then(Value::as_array).expect("rows") {
            let idx = int(row, "idx");
            assert_eq!(dealt.slot_at(idx), int(row, "slot"), "slot at {row:?}");
            assert_eq!(
                dealt.category_at(idx) as u64,
                int(row, "category"),
                "category at {row:?}"
            );
            // A window of 2^30 rows is not walked by a test; the fixture leaves its rank out.
            if row.get("rank").is_some() {
                assert_eq!(ranks.at(idx), int(row, "rank"), "rank at {row:?}");
            }
        }
    }
}

#[test]
fn a_uniq_member_is_dealt_from_one_window_the_size_of_its_population() {
    let all = vectors();
    for v in section(&all, "wholeRun") {
        let n = int(v, "n");
        let dealt = deck_for_whole_run(
            n as usize,
            &ints(v, "weights"),
            text(v, "seed"),
            text(v, "stream"),
        )
        .expect("a dealable deck");
        assert_eq!(u64::from(dealt.key), int(v, "key"), "key of {v:?}");
        assert_eq!(dealt.window(), n, "W of {v:?}");
        assert_eq!(dealt.shape.q, ints(v, "q"), "q of {v:?}");
        assert_eq!(dealt.shape.q.iter().sum::<u64>(), n);
        let ranks = Ranks::of(&dealt);
        for row in v.get("rows").and_then(Value::as_array).expect("rows") {
            let idx = int(row, "idx");
            assert_eq!(dealt.slot_at(idx), int(row, "slot"), "slot at {row:?}");
            assert_eq!(
                dealt.category_at(idx) as u64,
                int(row, "category"),
                "value at {row:?}"
            );
            assert_eq!(ranks.at(idx), int(row, "rank"), "rank at {row:?}");
        }
    }
}

#[test]
fn a_repeating_row_starts_after_the_values_the_rows_above_it_keep() {
    let all = vectors();
    for v in section(&all, "repeats") {
        let shape = v.get("repeat").expect("repeat");
        let spec = repeat::Spec {
            min: int(shape, "min") as i32,
            max: int(shape, "max") as i32,
            separator: ",".to_string(),
            lengths: shape
                .get("lengths")
                .and_then(Value::as_array)
                .map(|xs| xs.iter().map(|x| x.as_f64().expect("a number")).collect()),
            accumulate: None,
            distinct: false,
        };
        let deal = repeat::deal(&spec, text(v, "seed"), text(v, "stream")).expect("a deal");
        for row in v.get("rows").and_then(Value::as_array).expect("rows") {
            let (keep, start) = deal.at(int(row, "p"));
            assert_eq!(keep as u64, int(row, "keep"), "keep at {row:?}");
            assert_eq!(start, int(row, "start"), "start at {row:?}");
            assert_eq!(deal.keep_at(int(row, "p")), keep, "keep alone at {row:?}");
        }
    }
}

#[test]
fn a_tally_counts_the_rows_of_a_deck_by_lane() {
    let all = vectors();
    for v in section(&all, "tallies") {
        let dealt = deck_of(
            &ints(v, "weights"),
            deck::permute_key(text(v, "seed"), text(v, "stream")),
        )
        .expect("a dealable deck");
        let lane_of: Vec<i32> = v
            .get("lanes")
            .and_then(Value::as_array)
            .expect("lanes")
            .iter()
            .map(|x| x.as_f64().expect("a number") as i32)
            .collect();
        let lanes = lane_of.iter().max().map_or(0, |&most| most + 1) as usize;
        let tally = Tally::of_deck(&dealt, lanes, lane_of, None);
        let card = |i: u64| Ok::<i32, Infallible>(dealt.category_at(i) as i32);
        for row in v.get("rows").and_then(Value::as_array).expect("rows") {
            let idx = int(row, "idx");
            let want = row
                .get("before")
                .and_then(Value::as_f64)
                .map(|before| before as u64);
            assert_eq!(tally.before(idx, &card), Ok(want), "before {row:?}");
            assert_eq!(
                tally.totals(idx, &card),
                Ok(ints(row, "totals")),
                "totals {row:?}"
            );
        }
    }
}
