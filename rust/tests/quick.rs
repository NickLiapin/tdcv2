//! The quick API: one value, one call, no config.
//!
//! The values are pinned to the TypeScript implementation's, not merely to
//! themselves. That is the point of the feature existing here at all — a name in
//! a Rust unit test and a name in a TypeScript fixture should come from the same
//! list, in the same order, under the same seed. The constants below were read
//! out of the published npm package.

use std::collections::BTreeMap;

use tdcv2::json::Value;
use tdcv2::packs::DataPacks;
use tdcv2::quick::{uninstalled_pack, Quick, BATCH_ROWS, RESERVED_ROOT_NAMES};

/// A value of the fixture as the text a config has.
fn as_written(value: &Value) -> String {
    match value {
        Value::Bool(flag) => flag.to_string(),
        Value::Number(number) => number.to_string(),
        Value::String(text) => text.clone(),
        other => panic!("no value to write: {other:?}"),
    }
}

/// Which pack the advice names, given the addresses there are: the cases all five read.
#[test]
fn the_advice_names_the_pack_that_holds_the_language() {
    let fixture = common::read_fixture("quick-vectors.json");
    let rule = fixture.get("missingPacks").expect("missingPacks");
    let known: Vec<String> = rule
        .get("known")
        .and_then(|v| v.as_array())
        .expect("known")
        .iter()
        .map(as_written)
        .collect();
    for case in rule.get("cases").and_then(|v| v.as_array()).expect("cases") {
        let address = case
            .get("address")
            .and_then(|v| v.as_str())
            .expect("address");
        let locale = case.get("locale").and_then(|v| v.as_str()).expect("locale");
        let pack = case.get("pack").and_then(|v| v.as_str());
        let named = uninstalled_pack(address, locale, &known);
        assert_eq!(named.as_deref(), pack, "{address} under {locale}");
    }
}

fn demo() -> Quick {
    Quick::seeded("demo").locale("en")
}

#[test]
fn agrees_with_the_typescript_implementation() {
    let mut tdc = demo();
    assert_eq!(tdc.get("person.lastName").unwrap(), "Harris");
    assert_eq!(tdc.get("person.male.firstName").unwrap(), "Arthur");
    assert_eq!(tdc.get("company.industry").unwrap(), "Logistics");
    assert_eq!(
        tdc.get("common.id.uuid").unwrap(),
        "3ff6ff76-6ea7-4fad-8b99-3075a14cc7e9"
    );
    assert_eq!(
        tdc.get("common.finance.iban").unwrap(),
        "DE62299399441396459682"
    );
    assert_eq!(tdc.get("usa.docs.ssn").unwrap(), "699209702");
}

#[test]
fn a_call_takes_the_next_value_rather_than_rerendering_row_one() {
    // The bug this prevents: a call that means "render one row" returns the same
    // value forever, so a loop of calls produces one name repeated.
    let mut tdc = demo();
    let drawn: Vec<String> = (0..5)
        .map(|_| tdc.get("person.lastName").unwrap())
        .collect();
    assert_eq!(
        drawn,
        vec!["Harris", "Hall", "Matthews", "Mathews", "Snyder"]
    );
}

#[test]
fn many_is_the_same_stream_as_repeated_calls() {
    let mut tdc = demo();
    assert_eq!(
        tdc.many("person.lastName", 5).unwrap(),
        vec!["Harris", "Hall", "Matthews", "Mathews", "Snyder"]
    );
}

#[test]
fn two_addresses_are_two_streams() {
    let mut tdc = demo();
    tdc.get("company.industry").unwrap();
    tdc.get("company.industry").unwrap();
    assert_eq!(tdc.get("person.lastName").unwrap(), "Harris");
}

#[test]
fn the_stream_continues_past_one_batch() {
    // BATCH_ROWS values come from one underlying run; the next batch reopens
    // under a derived seed. That boundary is where two implementations drift, so
    // these four straddle it and are pinned to the TypeScript output.
    let mut tdc = Quick::seeded("batch").locale("en");
    let many = tdc.many("person.lastName", BATCH_ROWS + 88).unwrap();
    assert_eq!(many.len(), BATCH_ROWS + 88);
    assert_eq!(
        &many[510..514],
        ["Middleton", "Jordan", "Villegas", "Brown"]
    );
}

#[test]
fn an_empty_seed_is_no_seed() {
    let draw = |mut quick: Quick| {
        quick
            .gen("number", &[("value", "1..1000000000")])
            .expect("a value")
    };
    assert_ne!(draw(Quick::seeded("")), draw(Quick::new().seed("")));
}

#[test]
fn seed_and_locale_return_a_new_value() {
    // Two tests must be able to hold two seeds at once without either leaking
    // into the other.
    let mut one = Quick::seeded("a").locale("en");
    let mut two = Quick::seeded("b").locale("en");
    let first_of_one = one.get("person.lastName").unwrap();
    assert_ne!(first_of_one, two.get("person.lastName").unwrap());

    // The stream belongs to the VALUE, not to the seed.
    assert_ne!(first_of_one, one.get("person.lastName").unwrap());
    assert_eq!(
        first_of_one,
        Quick::seeded("a")
            .locale("en")
            .get("person.lastName")
            .unwrap()
    );
}

#[test]
fn the_locale_decides_what_a_bare_address_means() {
    let english = Quick::seeded("l")
        .locale("en")
        .get("person.lastName")
        .unwrap();
    assert!(english.is_ascii(), "{english}");
}

#[test]
fn an_engine_generator_is_reached_by_name() {
    assert_eq!(
        Quick::seeded("demo")
            .gen("number", &[("value", "18..80")])
            .unwrap(),
        "66"
    );
    assert_eq!(
        Quick::seeded("x")
            .gen_many("number", &[("value", "1..1000")], 4)
            .unwrap(),
        vec!["332", "591", "349", "665"]
    );
}

#[test]
fn a_misspelled_address_names_the_nearest_one() {
    let error = Quick::seeded("e")
        .locale("en")
        .get("usa.docs.sn")
        .unwrap_err();
    assert!(
        error.0.contains("Did you mean \"usa.docs.ssn\""),
        "{}",
        error.0
    );
}

#[test]
fn a_missing_pack_says_so_instead_of_proposing_another_language() {
    // The binary carries a starter set; the rest are downloaded. Answering
    // `x-pseudo.person.lastName` with "did you mean en.person.lastName?" offers
    // English to someone who asked for a language nobody has installed.
    let error = Quick::seeded("m")
        .locale("en")
        .get("x-pseudo.person.lastName")
        .unwrap_err();
    assert!(
        error.0.contains("\"x-pseudo\" pack is not installed"),
        "{}",
        error.0
    );
    assert!(error.0.contains("tdcv2 pack add x-pseudo"), "{}", error.0);
    assert!(!error.0.contains("Did you mean"), "{}", error.0);
}

#[test]
fn a_count_of_zero_is_refused() {
    assert!(demo().many("person.lastName", 0).is_err());
}

#[test]
fn no_bundled_address_collides_with_a_reserved_name() {
    // The API answers to these words, so a pack category called one of them
    // would be unreachable. This says so when the pack is added rather than when
    // a user cannot reach it.
    let packs = DataPacks::for_project(None, &[]).expect("packs");
    let addresses = packs.address_list();
    let roots: Vec<&str> = addresses
        .iter()
        .map(|a| a.split('.').next().unwrap_or(""))
        .collect();
    for reserved in RESERVED_ROOT_NAMES {
        if reserved == "lang" || reserved == "country" {
            continue;
        }
        assert!(!roots.contains(&reserved), "{reserved}");
    }
}

// ---------------------------------------------------------------------------
// The one file all five implementations answer to.
//
// The constants above say what the values are; this says that the OTHER FOUR
// agree, because every implementation reads this same file. It is generated
// from the reference, so a change to the batch size, the derived seed or the
// synthesised config shows up here in whichever implementation made it —
// rather than in a user's diff six months later.
// ---------------------------------------------------------------------------

mod common;

#[test]
fn matches_the_shared_quick_vectors() {
    let fixture = common::read_fixture("quick-vectors.json");

    assert_eq!(
        fixture.get("batchRows").and_then(|v| v.as_f64()),
        Some(BATCH_ROWS as f64),
        "the declared batch size is part of the contract"
    );

    for case in fixture
        .get("addresses")
        .and_then(|v| v.as_array())
        .expect("addresses")
    {
        let seed = case.get("seed").and_then(|v| v.as_str()).expect("seed");
        let locale = case.get("locale").and_then(|v| v.as_str()).expect("locale");
        let address = case
            .get("address")
            .and_then(|v| v.as_str())
            .expect("address");
        let count = case.get("count").and_then(|v| v.as_f64()).expect("count") as usize;
        let expected: Vec<String> = case
            .get("expected")
            .and_then(|v| v.as_array())
            .expect("expected")
            .iter()
            .map(|v| v.as_str().unwrap_or_default().to_string())
            .collect();

        let drawn = Quick::seeded(seed)
            .locale(locale)
            .many(address, count)
            .unwrap_or_else(|e| panic!("{address}: {e}"));
        assert_eq!(drawn, expected, "{address} under seed {seed}");
    }

    // The same draws spelled from the root of the API. Rust takes the path as
    // one string, so this is what holds it to the address the member-by-member
    // implementations arrive at.
    for case in fixture
        .get("paths")
        .and_then(|v| v.as_array())
        .expect("paths")
    {
        let seed = case.get("seed").and_then(|v| v.as_str()).expect("seed");
        let locale = case.get("locale").and_then(|v| v.as_str()).expect("locale");
        let path = case.get("path").and_then(|v| v.as_str()).expect("path");
        let count = case.get("count").and_then(|v| v.as_f64()).expect("count") as usize;
        let expected: Vec<String> = case
            .get("expected")
            .and_then(|v| v.as_array())
            .expect("expected")
            .iter()
            .map(|v| v.as_str().unwrap_or_default().to_string())
            .collect();
        let drawn = Quick::seeded(seed)
            .locale(locale)
            .many(path, count)
            .unwrap_or_else(|e| panic!("{path}: {e}"));
        assert_eq!(drawn, expected, "{path} under seed {seed}");
    }

    for case in fixture
        .get("pathDiagnostics")
        .and_then(|v| v.as_array())
        .expect("pathDiagnostics")
    {
        let name = case.get("name").and_then(|v| v.as_str()).expect("name");
        let seed = case.get("seed").and_then(|v| v.as_str()).expect("seed");
        let locale = case.get("locale").and_then(|v| v.as_str()).expect("locale");
        let path = case.get("path").and_then(|v| v.as_str()).expect("path");
        let expected = case
            .get("message")
            .and_then(|v| v.as_str())
            .expect("message");
        let message = Quick::seeded(seed)
            .locale(locale)
            .get(path)
            .expect_err(name)
            .0;
        assert_eq!(message, expected, "{name}");
    }

    for case in fixture
        .get("generators")
        .and_then(|v| v.as_array())
        .expect("generators")
    {
        let seed = case.get("seed").and_then(|v| v.as_str()).expect("seed");
        let gen_type = case.get("type").and_then(|v| v.as_str()).expect("type");
        let count = case.get("count").and_then(|v| v.as_f64()).expect("count") as usize;
        let attrs = case.get("attrs").expect("attrs").as_string_map();
        let borrowed: Vec<(&str, &str)> = attrs
            .iter()
            .map(|(k, v)| (k.as_str(), v.as_str()))
            .collect();
        let expected: Vec<String> = case
            .get("expected")
            .and_then(|v| v.as_array())
            .expect("expected")
            .iter()
            .map(|v| v.as_str().unwrap_or_default().to_string())
            .collect();

        let drawn = Quick::seeded(seed)
            .gen_many(gen_type, &borrowed, count)
            .unwrap_or_else(|e| panic!("{gen_type}: {e}"));
        assert_eq!(drawn, expected, "gen {gen_type} under seed {seed}");
    }

    // Written as numbers and booleans by those whose types allow it. Rust asks for text, and the
    // same text has to draw the same.
    for case in fixture
        .get("written")
        .and_then(|v| v.as_array())
        .expect("written")
    {
        let mut attrs: BTreeMap<String, String> = match case.get("attrs") {
            Some(Value::Object(attrs)) => attrs
                .iter()
                .map(|(name, value)| (name.clone(), as_written(value)))
                .collect(),
            _ => BTreeMap::new(),
        };
        if let Some(value) = case.get("value") {
            attrs.insert("value".to_string(), as_written(value));
        }
        let borrowed: Vec<(&str, &str)> = attrs
            .iter()
            .map(|(k, v)| (k.as_str(), v.as_str()))
            .collect();
        let gen_type = case.get("type").and_then(|v| v.as_str()).expect("type");
        let count = case.get("count").and_then(|v| v.as_f64()).expect("count") as usize;
        let expected: Vec<&str> = case
            .get("expected")
            .and_then(|v| v.as_array())
            .expect("expected")
            .iter()
            .filter_map(|v| v.as_str())
            .collect();
        let drawn = Quick::seeded(as_written(case.get("seed").expect("seed")))
            .gen_many(gen_type, &borrowed, count)
            .unwrap_or_else(|e| panic!("{gen_type}: {e}"));
        assert_eq!(drawn, expected, "{borrowed:?}");
    }

    for case in fixture
        .get("diagnostics")
        .and_then(|v| v.as_array())
        .expect("diagnostics")
    {
        let name = case.get("name").and_then(|v| v.as_str()).expect("name");
        let seed = case.get("seed").and_then(|v| v.as_str()).expect("seed");
        let locale = case.get("locale").and_then(|v| v.as_str()).expect("locale");
        let address = case
            .get("address")
            .and_then(|v| v.as_str())
            .expect("address");
        let verbatim = case
            .get("verbatim")
            .and_then(|v| v.as_bool())
            .expect("verbatim");

        let mut attrs = case
            .get("attrs")
            .map(|a| a.as_string_map())
            .unwrap_or_default();
        attrs.insert("value".to_string(), address.to_string());
        let borrowed: Vec<(&str, &str)> = attrs
            .iter()
            .map(|(k, v)| (k.as_str(), v.as_str()))
            .collect();
        let message = Quick::seeded(seed)
            .locale(locale)
            .gen_many("template", &borrowed, 1)
            .expect_err(name)
            .0;

        if verbatim {
            let expected = case
                .get("message")
                .and_then(|v| v.as_str())
                .expect("message");
            assert_eq!(message, expected, "{name}");
            continue;
        }
        // Where the wording is free the fragments are the contract, because one
        // implementation words this one differently on purpose.
        for fragment in case
            .get("contains")
            .and_then(|v| v.as_array())
            .unwrap_or_default()
        {
            let fragment = fragment.as_str().unwrap_or_default();
            assert!(message.contains(fragment), "{name}: {message}");
        }
        for fragment in case
            .get("absent")
            .and_then(|v| v.as_array())
            .unwrap_or_default()
        {
            let fragment = fragment.as_str().unwrap_or_default();
            assert!(!message.contains(fragment), "{name}: {message}");
        }
    }
}
