//! The shared diagnostic cases: the same configs and the same complaints.
//!
//! What is compared is the SEVERITY, the stable CODE, and WHERE the diagnostic
//! points; the first test holds those.
//!
//! The position is compared because it is what an editor underlines and what a
//! CLI prints a caret under. An implementation that reports the right code at the
//! wrong place has not told anyone what is wrong with their config — only which
//! file to go looking in.
//!
//! The words are held too, by the second test here: `diagnostic-text.json`
//! lists what every case's diagnostics SAY — message, hint, did-you-mean — in
//! report order, and a wording change is made in the reference and then the
//! same sentence in each port.
//!
//! A case either matches the reference exactly or it fails, as it does in the
//! other four. Saying LESS than the reference used to be tolerated here as
//! "progress not yet made", and the cost was precise: TDC229 was absent for as
//! long as the tolerance was, and nothing failed to say so.

mod common;

use tdcv2::json::Value;
use tdcv2::parser;
use tdcv2::validator;

struct Case {
    name: String,
    demonstrates: String,
    config: String,
    expected: Vec<String>,
    /// A folder beside the fixtures holding files the config reads. TDC062 is
    /// about a CSV column that is not in the header, which cannot be said
    /// without a header for it to be absent from.
    data_path: Option<String>,
}

fn all_cases() -> Vec<Case> {
    let dir = common::fixtures_dir().join("diagnostics");
    let mut files: Vec<std::path::PathBuf> = std::fs::read_dir(&dir)
        .unwrap_or_else(|e| panic!("cannot list {}: {e}", dir.display()))
        .filter_map(|e| {
            let path = e.ok()?.path();
            (path.extension()?.to_str()? == "json").then_some(path)
        })
        .collect();
    files.sort();

    let mut cases = Vec::new();
    for path in files {
        let group = path.file_stem().unwrap().to_string_lossy().to_string();
        let fixture = common::read_fixture(&format!(
            "diagnostics/{}",
            path.file_name().unwrap().to_string_lossy()
        ));
        for node in fixture
            .get("cases")
            .and_then(Value::as_array)
            .unwrap_or_default()
        {
            let Some(config) = node.get("config").and_then(Value::as_str) else {
                continue;
            };
            cases.push(Case {
                name: format!(
                    "{group}/{}",
                    node.get("name").and_then(Value::as_str).unwrap_or("?")
                ),
                demonstrates: node
                    .get("demonstrates")
                    .and_then(Value::as_str)
                    .unwrap_or("?")
                    .to_string(),
                config: config.to_string(),
                expected: node
                    .get("expected")
                    .and_then(Value::as_array)
                    .unwrap_or_default()
                    .iter()
                    .filter_map(|v| v.as_str().map(str::to_string))
                    .collect(),
                data_path: node
                    .get("dataPath")
                    .and_then(Value::as_str)
                    .map(str::to_string),
            });
        }
    }
    cases
}

/// The validator's diagnostics for a case, or `None` when its config does not parse.
fn diagnose(case: &Case) -> Option<Vec<tdcv2::errors::Diagnostic>> {
    let parsed = parser::parse(&case.config);
    if !parsed.ok() {
        return None;
    }
    let packs = tdcv2::packs::DataPacks::discover().ok();
    let base_dir = data_dir(case);
    Some(validator::validate_in(
        &parsed.tree,
        packs,
        base_dir.as_deref(),
    ))
}

/// The case's data folder, absolute, when it names one.
fn data_dir(case: &Case) -> Option<String> {
    case.data_path.as_ref().map(|p| {
        common::fixtures_dir()
            .join("diagnostics")
            .join(p)
            .to_string_lossy()
            .to_string()
    })
}

fn report(case: &Case) -> Vec<String> {
    let parsed = parser::parse(&case.config);
    if !parsed.ok() {
        // A parse error stops the run: there is no tree to validate, and the
        // parser's own complaint is the only honest thing to report. The PARSE
        // signature matches the Python and Java harnesses.
        return parsed
            .problems
            .iter()
            .map(|p| format!("error PARSE {}:{}", p.line, p.column))
            .collect();
    }
    // With the packs, as the reference runs it: a template address is checked
    // against the registry, and without one the check cannot be made at all.
    let packs = tdcv2::packs::DataPacks::discover().ok();
    let base_dir = data_dir(case);
    validator::validate_in(&parsed.tree, packs, base_dir.as_deref())
        .iter()
        .map(tdcv2::errors::Diagnostic::signature)
        .collect()
}

#[test]
fn no_shared_case_is_diagnosed_differently_from_the_reference() {
    let cases = all_cases();
    assert!(
        cases.len() >= 100,
        "only {} cases — the corpus moved",
        cases.len()
    );

    let mut matched = 0usize;
    let mut wrong: Vec<String> = Vec::new();

    for case in &cases {
        // The fixture's own guard, re-checked here: a case named after TDC062
        // whose config actually produces TDC050 would otherwise be recorded as
        // correct and then held over every implementation forever.
        assert!(
            // "?" or nothing: a case that demonstrates the ABSENCE of a code —
            // there its empty expectation is the assertion.
            case.demonstrates == "?"
                || case.demonstrates.is_empty()
                || case
                    .expected
                    .iter()
                    .any(|e| e.split(' ').nth(1) == Some(case.demonstrates.as_str())),
            "{} claims to demonstrate {} but expects {:?}",
            case.name,
            case.demonstrates,
            case.expected
        );

        let actual = report(case);
        if actual == case.expected {
            matched += 1;
        } else {
            // Anything at all that is not the reference's answer: a code
            // invented, a code withheld, or the right code in the wrong place.
            wrong.push(format!(
                "{}\n     want: {:?}\n      got: {:?}",
                case.name, case.expected, actual
            ));
        }
    }

    println!(
        "diagnostics: {matched}/{} match the reference, {} wrong",
        cases.len(),
        wrong.len()
    );
    for w in &wrong {
        println!("  wrong: {w}");
    }

    assert!(
        wrong.is_empty(),
        "{} case(s) diagnosed differently from the reference",
        wrong.len()
    );
}

/// One diagnostic's words, as `diagnostic-text.json` writes them: a field the
/// diagnostic does not have is absent, never empty.
#[derive(PartialEq, Eq)]
struct Words {
    code: String,
    message: String,
    hint: Option<String>,
    suggestion: Option<String>,
}

impl std::fmt::Debug for Words {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{{{} {:?}", self.code, self.message)?;
        if let Some(hint) = &self.hint {
            write!(f, " hint={hint:?}")?;
        }
        if let Some(suggestion) = &self.suggestion {
            write!(f, " suggestion={suggestion:?}")?;
        }
        write!(f, "}}")
    }
}

fn present(text: &str) -> Option<String> {
    (!text.is_empty()).then(|| text.to_string())
}

/// A path in the words, written on Windows as the other systems write it.
fn slashes(text: &str) -> String {
    if cfg!(windows) {
        text.replace('\\', "/")
    } else {
        text.to_string()
    }
}

#[test]
fn every_shared_case_says_what_the_reference_says() {
    let cases = all_cases();
    let fixture = common::read_fixture("diagnostic-text.json");
    let texts = fixture
        .get("cases")
        .expect("diagnostic-text.json has no \"cases\"");
    let cwd = std::env::current_dir()
        .expect("no working directory")
        .to_string_lossy()
        .to_string();

    let mut matched = 0usize;
    let mut wrong: Vec<String> = Vec::new();

    for case in &cases {
        // The key is `file/case`, the file with its extension.
        let (file, name) = case.name.split_once('/').expect("case name has a group");
        let key = format!("{file}.json/{name}");
        let Some(listed) = texts.get(&key).and_then(Value::as_array) else {
            wrong.push(format!("{key}\n     not in diagnostic-text.json"));
            continue;
        };
        // The placeholders are filled with this run's own folders.
        let data = data_dir(case);
        let fill = |text: &str| -> String {
            let text = match &data {
                Some(d) => text.replace("{data}", d),
                None => text.to_string(),
            };
            slashes(&text.replace("{cwd}", &cwd))
        };
        let expected: Vec<Words> = listed
            .iter()
            .map(|d| Words {
                code: d
                    .get("code")
                    .and_then(Value::as_str)
                    .unwrap_or("?")
                    .to_string(),
                message: fill(d.get("message").and_then(Value::as_str).unwrap_or("")),
                hint: d.get("hint").and_then(Value::as_str).map(&fill),
                suggestion: d.get("suggestion").and_then(Value::as_str).map(&fill),
            })
            .collect();
        // A config that does not parse has no words listed: the parser's own
        // wording is the runtime's, and only its position is shared.
        let actual: Vec<Words> = diagnose(case)
            .unwrap_or_default()
            .iter()
            .map(|d| Words {
                code: d.code.clone(),
                message: slashes(&d.message),
                hint: present(&d.hint).map(|text| slashes(&text)),
                suggestion: present(&d.suggestion),
            })
            .collect();
        if actual == expected {
            matched += 1;
        } else {
            wrong.push(format!(
                "{key}\n     want: {expected:?}\n      got: {actual:?}"
            ));
        }
    }

    println!(
        "diagnostic text: {matched}/{} match the reference, {} wrong",
        cases.len(),
        wrong.len()
    );
    for w in &wrong {
        println!("  wrong: {w}");
    }

    assert!(
        wrong.is_empty(),
        "{} case(s) worded differently from the reference",
        wrong.len()
    );
}
