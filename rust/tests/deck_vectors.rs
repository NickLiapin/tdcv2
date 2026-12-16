//! The shared deck vectors, read the way every port reads them: every key, weight source,
//! shape, rescale, deal, whole-run deck and repeat slot recomputed from what the file states and
//! compared with what it pins.
//!
//! A deck is how an exact share is laid out over rows, and a deck that deals one card
//! differently moves a value onto another row in every engine at once — so the arithmetic is
//! pinned here, below the engines, where a disagreement names the function that caused it.

mod common;

use tdcv2::distribution::deck::{
    self, decimal_weights, deck_for_whole_run, deck_of, deck_shape, equal_weights, mask_weights,
    window_key,
};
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
        "permuteKey",
        "weights",
        "rescale",
        "deals",
        "repeats",
        "wholeRun",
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
        for row in v.get("rows").and_then(Value::as_array).expect("rows") {
            let idx = int(row, "idx");
            assert_eq!(dealt.slot_at(idx), int(row, "slot"), "slot at {row:?}");
            assert_eq!(
                dealt.category_at(idx) as u64,
                int(row, "category"),
                "category at {row:?}"
            );
            let ranked = dealt.rank_at(idx);
            assert_eq!(
                ranked.v as u64,
                int(row, "category"),
                "rank's value at {row:?}"
            );
            assert_eq!(ranked.r, int(row, "rank"), "rank at {row:?}");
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
        for row in v.get("rows").and_then(Value::as_array).expect("rows") {
            let idx = int(row, "idx");
            assert_eq!(dealt.slot_at(idx), int(row, "slot"), "slot at {row:?}");
            let ranked = dealt.rank_at(idx);
            assert_eq!(ranked.v as u64, int(row, "category"), "value at {row:?}");
            assert_eq!(ranked.r, int(row, "rank"), "rank at {row:?}");
        }
    }
}

#[test]
fn repeat_slots_follow_from_the_lengths_deck_in_closed_form() {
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
        }
    }
}
