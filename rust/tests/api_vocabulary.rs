//! The object a finished run hands back answers to the SAME names in all five
//! implementations.
//!
//! There was no guard on this surface and it drifted: Python had no `to_string`,
//! Java no `toArray`, C# neither `GetAt` nor `Iterate`, Rust neither `to_array`
//! nor `get_at`. Each was reasonable in its own language and wrong for a reader
//! crossing between them — which is the only way this library is ever read,
//! because it exists to be used beside the generator.
//!
//! Rust has no reflection, so this test proves the names two ways at once: the
//! calls below will not COMPILE if a name goes missing, and the list is checked
//! against the shared fixture so a rename cannot quietly leave the other four
//! behind.

mod common;

use std::collections::BTreeMap;

use tdcv2::json::Value;
use tdcv2::tdc::{Column, Nested, Options};
use tdcv2::Tdc;

/// Every `rust` spelling this test actually calls, in fixture order.
const CALLED: [&str; 9] = [
    "to_string",
    "to_array",
    "iterate",
    "get_at",
    "to_columns",
    "write_file",
    "seed_info",
    "preflight",
    "count",
];

#[test]
fn the_shared_names_are_the_ones_this_crate_answers_to() {
    let fixture = common::read_fixture("api.json");
    let members = match fixture.get("members") {
        Some(Value::Array(items)) => items,
        _ => panic!("api.json has no members array"),
    };
    // A fixture that says nothing would let the comparison below pass by saying nothing.
    assert!(members.len() > 5, "the vocabulary is not empty");

    let named: Vec<String> = members
        .iter()
        .map(|m| match m.get("rust") {
            Some(Value::String(s)) => s.clone(),
            _ => panic!("a member with no rust spelling"),
        })
        .collect();
    assert_eq!(
        named, CALLED,
        "api.json and this test disagree about the names"
    );
}

#[test]
fn every_name_in_the_list_is_a_real_method() {
    let config = "<tdc><env count=\"3\" seed=\"s\" local=\"en\"><sequence name=\"N\">\
                  <gen type=\"increment\" value=\"1\"/></sequence></env><block><line>\
                  <data>${{N}}</data></line></block></tdc>";
    let tdc = Tdc::from_string(config).expect("the config is valid");

    // Each line is one entry in CALLED. The compiler is the assertion: a renamed
    // method breaks the build here, which is louder than a test that skips.
    assert_eq!(tdc.to_string(), "1\n2\n3\n");
    assert_eq!(tdc.to_array().len(), 3);
    assert_eq!(tdc.iterate().count(), 3);
    assert!(tdc.get_at(1).is_some());
    assert!(tdc.to_columns().iter().any(|(name, _)| name == "N"));
    // Written to a real path rather than merely named: a generic method is not proved to exist
    // by being mentioned, and this also checks that the shared name does the shared thing.
    let target = std::env::temp_dir().join("tdcv2-api-vocabulary.txt");
    tdc.write_file(&target).expect("the temp dir is writable");
    assert_eq!(std::fs::read_to_string(&target).unwrap(), "1\n2\n3\n");
    let _ = std::fs::remove_file(&target);
    assert!(!tdc.seed_info().value.is_empty());
    let _ = tdc.preflight(true);
    assert_eq!(tdc.count(), 3);
}

/// A failing `<assert each=>` stops every reader. Here a `Tdc` IS the finished
/// run — the rows are made, and checked, when it is created — so the refusal
/// arrives at creation and no reader is ever handed a row that failed. The
/// fixture's readers are all covered by that one refusal; the test still names
/// them, so a reader added to the fixture must be thought about here too.
#[test]
fn a_failing_each_assertion_stops_every_reader() {
    let fixture = common::read_fixture("api.json");
    let rule = fixture
        .get("everyReaderKeepsEachAssert")
        .expect("api.json has the each= rule");
    let text = |key: &str| match rule.get(key) {
        Some(Value::String(s)) => s.clone(),
        _ => panic!("the rule has no {key}"),
    };
    let readers = match rule.get("readers") {
        Some(Value::Array(items)) => items,
        _ => panic!("the rule has no readers"),
    };
    const KNOWN: [&str; 5] = [
        "the whole run as text",
        "every record, materialised",
        "every record, one at a time",
        "one record by position",
        "the run as columns rather than rows",
    ];
    for reader in readers {
        let concept = match reader.get("concept") {
            Some(Value::String(s)) => s.clone(),
            _ => panic!("a reader with no concept"),
        };
        assert!(
            KNOWN.contains(&concept.as_str()),
            "no reader mapped for {concept}"
        );
    }
    match Tdc::from_string(text("config")) {
        Ok(_) => panic!("a run whose rows fail their own each= was handed out"),
        Err(e) => {
            let message = e.to_string();
            assert!(
                message.contains(&text("message")),
                "expected {:?}, got {message:?}",
                text("message")
            );
        }
    }
}

#[test]
fn every_column_reaches_every_reader() {
    let fixture = common::read_fixture("api.json");
    let rule = fixture
        .get("everyColumnReachesEveryReader")
        .expect("api.json has the columns rule");
    let array = |key: &str| match rule.get(key) {
        Some(Value::Array(items)) => items.clone(),
        _ => panic!("the rule has no {key}"),
    };
    let columns = columns_in(rule);
    let rows: Vec<BTreeMap<String, String>> = array("rows").iter().map(record_of).collect();

    for config in array("configs") {
        let Value::String(config) = config else {
            panic!("a config that is not text");
        };
        let tdc = Tdc::from_string(config).expect("the config is valid");
        let read: BTreeMap<String, Column> = tdc.to_columns().into_iter().collect();
        assert_eq!(read, columns);
        let records: Vec<_> = tdc.to_array().iter().map(|row| row.to_map()).collect();
        assert_eq!(records, rows);
        let walked: Vec<_> = tdc.iterate().map(|row| row.to_map()).collect();
        assert_eq!(walked, rows);
        for (index, row) in rows.iter().enumerate() {
            assert_eq!(&tdc.get_at(index).expect("a row of the run").to_map(), row);
        }
    }
}

fn columns_in(rule: &Value) -> BTreeMap<String, Column> {
    let Some(Value::Object(columns)) = rule.get("columns") else {
        panic!("the rule has no columns");
    };
    columns
        .iter()
        .map(|(name, cells)| (name.clone(), column_of(cells)))
        .collect()
}

#[test]
fn a_column_is_numbers_by_one_rule_in_every_language() {
    let fixture = common::read_fixture("api.json");
    let rule = fixture
        .get("whatAColumnCountsAsANumber")
        .expect("api.json has the rule for numbers");
    let Some(Value::String(config)) = rule.get("config") else {
        panic!("the rule has no config");
    };
    let tdc = Tdc::from_string(config).expect("the config is valid");
    let read: BTreeMap<String, Column> = tdc.to_columns().into_iter().collect();
    assert_eq!(read, columns_in(rule));
}

#[test]
fn a_nested_row_loses_nothing() {
    rows_read_as_objects("aNestedRowLosesNothing");
}

#[test]
fn a_cell_without_a_value_is_left_out() {
    rows_read_as_objects("aCellWithoutAValueIsLeftOut");
}

fn rows_read_as_objects(name: &str) {
    let fixture = common::read_fixture("api.json");
    let rule = fixture.get(name).expect("api.json has the rule");
    let (Some(Value::Array(configs)), Some(Value::Array(rows))) =
        (rule.get("configs"), rule.get("rows"))
    else {
        panic!("the rule has no configs or no rows");
    };
    let rows: Vec<BTreeMap<String, Nested>> = rows.iter().map(nested_of).collect();
    for config in configs {
        let Value::String(config) = config else {
            panic!("a config that is not text");
        };
        let tdc = Tdc::from_string(config).expect("the config is valid");
        let read: Vec<_> = tdc.to_array().iter().map(|row| row.nested()).collect();
        assert_eq!(read, rows);
    }
}

fn nested_of(row: &Value) -> BTreeMap<String, Nested> {
    let Value::Object(cells) = row else {
        panic!("a record that is not an object");
    };
    let nested = |cell: &Value| match cell {
        Value::String(text) => Nested::Value(text.clone()),
        parts => Nested::Group(record_of(parts)),
    };
    cells
        .iter()
        .map(|(name, cell)| (name.clone(), nested(cell)))
        .collect()
}

/// A column of the fixture: numbers when it is written as numbers, text otherwise.
fn column_of(cells: &Value) -> Column {
    let Value::Array(cells) = cells else {
        panic!("a column that is not a list");
    };
    let numbers: Option<Vec<f64>> = cells
        .iter()
        .map(|cell| match cell {
            Value::Number(number) => Some(*number),
            _ => None,
        })
        .collect();
    numbers.map(Column::Numbers).unwrap_or_else(|| {
        Column::Text(
            cells
                .iter()
                .map(|cell| match cell {
                    Value::String(text) => Some(text.clone()),
                    _ => None,
                })
                .collect(),
        )
    })
}

fn record_of(row: &Value) -> BTreeMap<String, String> {
    let Value::Object(cells) = row else {
        panic!("a record that is not an object");
    };
    cells
        .iter()
        .map(|(name, cell)| match cell {
            Value::String(text) => (name.clone(), text.clone()),
            _ => panic!("{name} is not text"),
        })
        .collect()
}

#[test]
fn an_exception_names_the_first_error() {
    let fixture = common::read_fixture("api.json");
    let rule = fixture
        .get("anExceptionNamesTheFirstError")
        .expect("api.json has the first-error rule");
    let text = |key: &str| match rule.get(key) {
        Some(Value::String(s)) => s.clone(),
        _ => panic!("the rule has no {key}"),
    };
    match Tdc::from_string(text("config")) {
        Ok(_) => panic!("a config with an error was handed out"),
        Err(e) => {
            let message = e.to_string();
            assert!(message.contains(&text("message")), "{message}");
            assert!(!message.contains(&text("notInTheMessage")), "{message}");
        }
    }
}

fn text_of(value: &Value, key: &str) -> String {
    match value.get(key) {
        Some(Value::String(text)) => text.clone(),
        _ => panic!("the rule has no text {key}"),
    }
}

fn list_of<'a>(value: &'a Value, key: &str) -> &'a [Value] {
    match value.get(key) {
        Some(Value::Array(items)) => items,
        _ => panic!("the rule has no list {key}"),
    }
}

#[test]
fn columns_come_in_the_order_of_declaration() {
    let fixture = common::read_fixture("api.json");
    let rule = fixture
        .get("columnsComeInTheOrderOfDeclaration")
        .expect("api.json has the order rule");
    for run in list_of(rule, "runs") {
        let expected: Vec<&str> = list_of(run, "columns")
            .iter()
            .map(|name| match name {
                Value::String(text) => text.as_str(),
                _ => panic!("a column name that is not text"),
            })
            .collect();
        for engine in list_of(run, "engines") {
            let Value::Number(engine) = engine else {
                panic!("an engine that is not a number");
            };
            #[allow(clippy::cast_possible_truncation, clippy::cast_sign_loss)]
            let tdc = Tdc::new(Options {
                config_string: Some(text_of(run, "config")),
                engine: Some(*engine as u8),
                ..Options::default()
            })
            .expect("the config runs");
            let columns = tdc.to_columns();
            let names: Vec<&str> = columns.iter().map(|(name, _)| name.as_str()).collect();
            assert_eq!(names, expected, "engine {engine}");
        }
    }
}

#[test]
fn the_project_is_the_one_of_base_dir() {
    let fixture = common::read_fixture("api.json");
    let rule = fixture
        .get("theProjectIsTheOneOfBaseDir")
        .expect("api.json has the base-dir rule");
    let root = std::env::temp_dir().join(format!("tdcv2-base-dir-{}", std::process::id()));
    let put = |name: &str, text: &str| {
        let path = root.join(name);
        std::fs::create_dir_all(path.parent().expect("a folder")).expect("the folder is made");
        std::fs::write(path, text).expect("the file is written");
    };
    let Some(Value::Object(files)) = rule.get("files") else {
        panic!("the rule has no files");
    };
    for (name, text) in files {
        if let Value::String(text) = text {
            put(name, text);
        }
    }
    let config = text_of(rule, "config");
    let config_file = text_of(rule, "configFile");
    put(&config_file, &config);
    let path = |name: &str| Some(root.join(name).to_string_lossy().into_owned());
    let given_as_text = Options {
        config_string: Some(config),
        base_dir: path(&text_of(rule, "baseDir")),
        ..Options::default()
    };
    let read_from_a_file = Options {
        config_string: None,
        config_file: path(&config_file),
        ..given_as_text.clone()
    };
    let read: Vec<_> = [given_as_text, read_from_a_file]
        .into_iter()
        .map(|options| Tdc::new(options).map(|tdc| tdc.to_string()))
        .collect();
    let _ = std::fs::remove_dir_all(&root);
    for text in read {
        assert_eq!(text.expect("the config runs"), text_of(rule, "expected"));
    }
}

#[test]
fn a_bad_option_is_refused_by_name() {
    let fixture = common::read_fixture("api.json");
    let rule = fixture
        .get("aBadOptionIsRefusedByName")
        .expect("api.json has the bad-option rule");
    for case in list_of(rule, "refused") {
        let mut options = Options {
            config_string: Some(text_of(rule, "config")),
            ..Options::default()
        };
        match (text_of(case, "option").as_str(), case.get("value")) {
            // A count past what the type holds cannot be asked for.
            ("count", Some(Value::Number(n))) if *n > f64::from(i32::MAX) => continue,
            #[allow(clippy::cast_possible_truncation)]
            ("count", Some(Value::Number(n))) => options.count = Some(*n as i32),
            #[allow(clippy::cast_possible_truncation, clippy::cast_sign_loss)]
            ("engine", Some(Value::Number(n))) => options.engine = Some(*n as u8),
            ("mode", Some(Value::String(mode))) => options.mode = Some(mode.clone()),
            other => panic!("an option this test does not know: {other:?}"),
        }
        match Tdc::new(options) {
            Ok(_) => panic!("accepted, though it is {}", text_of(case, "message")),
            Err(error) => assert_eq!(error.to_string(), text_of(case, "message")),
        }
    }
}
