//! A run is the head of every longer run.
//!
//! Every exact share is dealt from a deck — a fixed window of cards, shuffled per window by a
//! key, never by the run's length — so a row's value cannot depend on `count`. These tests render
//! each construct that lays a share out at a short count and at a longer one, on every engine
//! that is allowed to run it, and hold three things:
//!
//!   - the first rows of the long run ARE the short run, byte for byte;
//!   - every engine that renders the construct renders the same bytes;
//!   - over whole windows, each value appears exactly as often as its share says.
//!
//! The counts are chosen to end inside a window, which is where a layout over the run would
//! show: the old quotas and permutations both read the count. The constructs are the
//! reference's own list (`typescript/test/sequence/deck-prefix.test.ts`).

mod common;

use std::collections::BTreeMap;

use common::{fixtures_dir, parse_iso_millis};
use tdcv2::tdc::{Options, Tdc};

const SHORT: i32 = 150;
const LONG: i32 = 620;

fn data_dir() -> String {
    fixtures_dir()
        .join("cases")
        .join("data")
        .display()
        .to_string()
}

/// The lines a config renders on one named engine, or the refusal as text.
fn render(config: &str, count: i32, engine: u8) -> Result<Vec<String>, String> {
    let data = data_dir();
    let run = Tdc::new(Options {
        config_string: Some(config.to_string()),
        count: Some(count),
        engine: Some(engine),
        now_millis: parse_iso_millis("2026-04-23T12:00:00Z"),
        data_paths: vec![data.clone()],
        base_dir: Some(data),
        ..Options::default()
    })
    .map_err(|e| e.to_string())?;
    Ok(run.text().lines().map(str::to_string).collect())
}

/// A config with one `<line>` printing the named columns, `|`-separated.
fn tdc(locale: &str, body: &str, columns: &[&str]) -> String {
    let line: Vec<String> = columns.iter().map(|c| format!("${{{{{c}}}}}")).collect();
    format!(
        "<tdc><env seed=\"deck\" local=\"{locale}\">{body}</env>\
         <block><line><data>{}</data></line></block></tdc>",
        line.join("|")
    )
}

fn seq(name: &str, inner: &str, extra: &str) -> String {
    format!("<sequence name=\"{name}\"{extra}>{inner}</sequence>")
}

fn gender() -> String {
    seq(
        "G",
        "<gen type=\"text\" value=\"a,b,c\" percent=\"50,30,20\"/>",
        "",
    )
}

/// The constructs, each with whether only the in-memory layout can build it — the streaming
/// engine must then refuse it, and engine 3 builds the column in memory itself and is held to
/// the same bytes.
fn constructs() -> Vec<(&'static str, String, bool)> {
    vec![
        (
            "text percent",
            tdc(
                "en",
                &seq(
                    "T",
                    "<gen type=\"text\" value=\"x,y,z\" percent=\"50,30,20\"/>",
                    "",
                ),
                &["T"],
            ),
            false,
        ),
        (
            "text percent with an inferred share",
            tdc(
                "en",
                &seq(
                    "T",
                    "<gen type=\"text\" value=\"x,y,z\" percent=\"12.5,\"/>",
                    "",
                ),
                &["T"],
            ),
            false,
        ),
        (
            "plain text list",
            tdc(
                "en",
                &seq("T", "<gen type=\"text\" value=\"p,q,r,s,t,u,v\"/>", ""),
                &["T"],
            ),
            false,
        ),
        (
            "weighted pack",
            tdc(
                "en",
                &seq("N", "<gen type=\"template\" value=\"person.lastName\"/>", ""),
                &["N"],
            ),
            false,
        ),
        (
            "plain pack list",
            tdc(
                "en",
                &seq("A", "<gen type=\"template\" value=\"medical.allergy\"/>", ""),
                &["A"],
            ),
            false,
        ),
        (
            "plain file list",
            tdc(
                "en",
                &seq("F", "<gen type=\"file\" src=\"five-fruits.txt\"/>", ""),
                &["F"],
            ),
            false,
        ),
        (
            "file weight=",
            tdc(
                "en",
                &seq(
                    "C",
                    "<gen type=\"file\" src=\"weighted-cities.csv\" column=\"city\" weight=\"pop\"/>",
                    "",
                ),
                &["C"],
            ),
            false,
        ),
        (
            "file weight= with row=",
            tdc(
                "en",
                &(seq(
                    "C",
                    "<gen type=\"file\" src=\"weighted-cities.csv\" column=\"city\" weight=\"pop\" row=\"r\"/>",
                    "",
                ) + &seq(
                    "S",
                    "<gen type=\"file\" src=\"weighted-cities.csv\" column=\"state\" row=\"r\"/>",
                    "",
                )),
                &["C", "S"],
            ),
            true,
        ),
        (
            "pack generator body with shares",
            tdc(
                "hu",
                &seq(
                    "N",
                    "<gen type=\"template\" value=\"hu.person.male.fullName\"/>",
                    "",
                ),
                &["N"],
            ),
            false,
        ),
        (
            "number length percent",
            tdc(
                "en",
                &seq(
                    "V",
                    "<gen type=\"number\" length=\"2,10-12\" percent=\"85,15\"/>",
                    "",
                ),
                &["V"],
            ),
            false,
        ),
        (
            "advanced_regex weighted choice",
            tdc(
                "en",
                &(seq(
                    "P",
                    "<gen type=\"advanced_regex\" value=\"(?%{70:RU;20:US;10:DE})-[0-9]{3}\"/>",
                    "",
                ) + &seq(
                    "Q",
                    "<gen type=\"advanced_regex\" value=\"(?%{60:(?%{50:aa;50:ab});40:b}){2}\"/>",
                    "",
                )),
                &["P", "Q"],
            ),
            true,
        ),
        (
            "repeat lengths over listed values",
            tdc(
                "en",
                &seq(
                    "R",
                    "<gen type=\"text\" value=\"x,y,z\" percent=\"50,30,20\" repeat=\"1..3\" \
                     lengths=\"50,30,20\" separator=\";\"/>",
                    "",
                ),
                &["R"],
            ),
            false,
        ),
        (
            "repeat lengths over drawn values",
            tdc(
                "en",
                &seq(
                    "R",
                    "<gen type=\"number\" value=\"1..9\" repeat=\"0..3\" separator=\";\"/>",
                    "",
                ),
                &["R"],
            ),
            false,
        ),
        (
            "fixed repeat over a plain pack",
            tdc(
                "en",
                &seq(
                    "R",
                    "<gen type=\"template\" value=\"medical.allergy\" repeat=\"2\" separator=\";\"/>",
                    "",
                ),
                &["R"],
            ),
            false,
        ),
        (
            "mix percent and nested mix",
            tdc(
                "en",
                "<mix name=\"M\" percent=\"30,70\"><case><data>A</data></case><case><data>B</data>\
                 <mix percent=\"25,75\"><case><data>X</data></case><case>\
                 <gen type=\"text\" value=\"p,q\" percent=\"40,60\"/></case></mix></case></mix>",
                &["M"],
            ),
            false,
        ),
        (
            "switch on a single key",
            tdc(
                "en",
                &(gender()
                    + "<switch name=\"S\" on=\"G\"><case is=\"a\"><gen type=\"text\" value=\"u,v\" \
                       percent=\"40,60\"/></case><case is=\"b\"><mix percent=\"20,80\"><case>\
                       <data>m</data></case><case><data>n</data></case></mix></case></switch>"),
                &["G", "S"],
            ),
            false,
        ),
        (
            "switch multi-key and default without a share",
            tdc(
                "en",
                &(gender()
                    + "<switch name=\"S\" on=\"G\"><case is=\"a|b\"><gen type=\"text\" \
                       value=\"u,v,w\"/></case><default><gen type=\"text\" value=\"k,l\"/>\
                       </default></switch>"),
                &["G", "S"],
            ),
            false,
        ),
        (
            "switch multi-key and default with a share",
            tdc(
                "en",
                &(gender()
                    + "<switch name=\"S\" on=\"G\"><case is=\"a|b\"><gen type=\"text\" \
                       value=\"u,v\" percent=\"30,70\"/></case><default><mix percent=\"10,90\">\
                       <case><data>m</data></case><case><data>n</data></case></mix></default>\
                       </switch>"),
                &["G", "S"],
            ),
            false,
        ),
        (
            "if= branches",
            tdc(
                "en",
                &(gender()
                    + &seq(
                        "I",
                        "<gen type=\"text\" value=\"m,n\" percent=\"20,80\" if=\"G == a\"/>\
                         <gen type=\"text\" value=\"o,p,q\"/>",
                        "",
                    )),
                &["G", "I"],
            ),
            false,
        ),
        (
            "parent= children",
            tdc(
                "en",
                &(gender()
                    + &seq(
                        "C",
                        "<gen type=\"text\" value=\"k,l\" percent=\"25,75\"/>",
                        " parent=\"G.a\"",
                    )
                    + &seq("K", "<gen type=\"increment\" value=\"1\"/>", " parent=\"G.b\"")
                    + &seq("D", "<gen type=\"text\" value=\"d,e\"/>", " parent=\"C.l\"")),
                &["G", "C", "K", "D"],
            ),
            false,
        ),
        (
            "quantile sample=\"exact\"",
            tdc(
                "en",
                &seq(
                    "Q",
                    "<gen type=\"file\" src=\"sample-repeats.txt\" read=\"quantile\" \
                     sample=\"exact\"/>",
                    "",
                ),
                &["Q"],
            ),
            false,
        ),
    ]
}

#[test]
fn every_construct_renders_the_head_of_a_longer_run_on_every_engine() {
    let mut failures: Vec<String> = Vec::new();
    for (name, config, memory_only) in constructs() {
        let mut rendered: BTreeMap<u8, (Vec<String>, Vec<String>)> = BTreeMap::new();
        let mut refused: Vec<u8> = Vec::new();
        for engine in [1u8, 2, 3] {
            match (
                render(&config, SHORT, engine),
                render(&config, LONG, engine),
            ) {
                (Ok(short), Ok(long)) => {
                    rendered.insert(engine, (short, long));
                }
                _ => refused.push(engine),
            }
        }
        // The in-memory engine builds everything; a streaming one may refuse only what the
        // construct says it must.
        let allowed: Vec<u8> = if memory_only { vec![2] } else { Vec::new() };
        if refused != allowed {
            failures.push(format!(
                "{name}: refused by {refused:?}, expected {allowed:?}"
            ));
            continue;
        }
        let Some((_, first_long)) = rendered.get(&1).cloned() else {
            continue;
        };
        for (engine, (short, long)) in &rendered {
            if short.len() != SHORT as usize {
                failures.push(format!(
                    "{name}: engine {engine} printed {} rows for {SHORT}",
                    short.len()
                ));
            } else if long[..short.len()] != short[..] {
                let at = (0..short.len()).find(|&i| long[i] != short[i]).unwrap_or(0);
                failures.push(format!(
                    "{name}: engine {engine}'s long run leaves the short one at row {at}: \
                     {:?} against {:?}",
                    long[at], short[at]
                ));
            }
            if *long != first_long {
                failures.push(format!("{name}: engine {engine} differs from engine 1"));
            }
        }
    }
    assert!(
        failures.is_empty(),
        "{} problem(s):\n{}",
        failures.len(),
        failures.join("\n")
    );
}

fn tally<'a>(lines: impl Iterator<Item = &'a str>) -> BTreeMap<String, usize> {
    let mut out = BTreeMap::new();
    for line in lines {
        *out.entry(line.to_string()).or_insert(0) += 1;
    }
    out
}

fn expect_tally(lines: &[String], want: &[(&str, usize)]) {
    let got = tally(lines.iter().map(String::as_str));
    let want: BTreeMap<String, usize> = want.iter().map(|(v, n)| (v.to_string(), *n)).collect();
    assert_eq!(got, want);
}

#[test]
fn a_whole_number_percent_holds_at_every_hundred_rows() {
    let config = tdc(
        "en",
        &seq(
            "T",
            "<gen type=\"text\" value=\"x,y,z\" percent=\"50,30,20\"/>",
            "",
        ),
        &["T"],
    );
    for k in [1usize, 3, 7] {
        let lines = render(&config, 100 * k as i32, 2).expect("streams");
        expect_tally(&lines, &[("x", 50 * k), ("y", 30 * k), ("z", 20 * k)]);
    }
}

#[test]
fn a_plain_list_of_three_holds_at_every_three_hundred_rows() {
    let config = tdc(
        "en",
        &seq("T", "<gen type=\"text\" value=\"p,q,r\"/>", ""),
        &["T"],
    );
    let lines = render(&config, 600, 1).expect("renders");
    expect_tally(&lines, &[("p", 200), ("q", 200), ("r", 200)]);
}

#[test]
fn a_mix_and_a_child_under_a_parent_hold_their_shares_over_whole_windows() {
    let config = tdc(
        "en",
        &("<mix name=\"M\" percent=\"30,70\"><case><data>A</data></case><case><data>B</data>\
           </case></mix>"
            .to_string()
            + &gender()
            + &seq(
                "C",
                "<gen type=\"text\" value=\"k,l\" percent=\"25,75\"/>",
                " parent=\"G.a\"",
            )),
        &["M", "C"],
    );
    // G is a 50/30/20 deck, so 400 rows hold 200 of `a` — four whole windows of C's deck.
    for engine in [1u8, 2] {
        let lines = render(&config, 400, engine).expect("renders");
        let column = |c: usize| -> Vec<String> {
            lines
                .iter()
                .map(|l| l.split('|').nth(c).unwrap_or("").to_string())
                .filter(|v| !v.is_empty())
                .collect()
        };
        expect_tally(&column(0), &[("A", 120), ("B", 280)]);
        expect_tally(&column(1), &[("k", 50), ("l", 150)]);
    }
}

/// A uniq member is EXCLUDED from the prefix property: it is dealt over its whole population,
/// so a small group stays feasible. What still holds for it is pinned here.
fn uniq_group(count: i32, mode: &str, free: &str) -> Vec<String> {
    let config = format!(
        "<tdc><env count=\"{count}\" seed=\"whole\" local=\"en\" {mode}><uniq>{}\
         <switch name=\"F\" on=\"G\"><case is=\"M\"><gen type=\"text\" value=\"m1,m2\"/></case>\
         <case is=\"F\"><gen type=\"text\" value=\"f1,f2\"/></case></switch>{}</uniq></env>\
         <block><line><data>${{{{G}}}}|${{{{F}}}}|${{{{L}}}}</data></line></block></tdc>",
        seq(
            "G",
            "<gen type=\"text\" value=\"M,F\" percent=\"50,50\"/>",
            ""
        ),
        seq("L", &format!("<gen type=\"text\" value=\"{free}\"/>"), ""),
    );
    let run = Tdc::new(Options {
        config_string: Some(config),
        ..Options::default()
    })
    .unwrap_or_else(|e| panic!("{e}"));
    run.text()
        .lines()
        .filter(|l| !l.is_empty())
        .map(str::to_string)
        .collect()
}

#[test]
fn a_uniq_group_of_two_by_two_by_three_fills_its_twelve_rows_with_every_share_exact() {
    let rows = uniq_group(12, "", "a,b,c");
    let distinct: std::collections::BTreeSet<&String> = rows.iter().collect();
    assert_eq!(distinct.len(), 12);
    assert_eq!(rows.iter().filter(|r| r.starts_with("M|")).count(), 6);
    for v in ["a", "b", "c"] {
        assert_eq!(
            rows.iter()
                .filter(|r| r.ends_with(&format!("|{v}")))
                .count(),
            4
        );
    }
}

#[test]
fn a_uniq_group_deals_the_same_columns_in_memory_and_streaming() {
    // The ARRANGEMENT may differ — the in-memory engine settles the group over the whole
    // table, the streaming one repairs only the rows that collide — but what each column was
    // dealt may not.
    let free = "a,b,c,d,e,f,g,h,i,j";
    let memory = uniq_group(20, "mode=\"memory\"", free);
    let streamed = uniq_group(20, "mode=\"stream\"", free);
    let column = |rows: &[String], c: usize| -> Vec<String> {
        let mut out: Vec<String> = rows
            .iter()
            .map(|r| r.split('|').nth(c).unwrap_or("").to_string())
            .collect();
        out.sort();
        out
    };
    for c in [0, 2] {
        assert_eq!(column(&streamed, c), column(&memory, c), "column {c}");
    }
    // The switched member per subject: it may only move inside its own block.
    let switched = |rows: &[String]| -> Vec<String> {
        let mut out: Vec<String> = rows
            .iter()
            .map(|r| r.split('|').take(2).collect::<Vec<&str>>().join("|"))
            .collect();
        out.sort();
        out
    };
    assert_eq!(switched(&streamed), switched(&memory));
    let distinct: std::collections::BTreeSet<&String> = streamed.iter().collect();
    assert_eq!(distinct.len(), 20);
}

#[test]
fn a_uniq_group_is_not_the_head_of_a_longer_run() {
    // Twelve rows over two shares are 6/6; the first twelve of twenty are whatever the 10/10
    // layout put there. Asserting the difference keeps this test honest about what is
    // excluded, rather than passing by accident if the two ever agree.
    let free = "a,b,c,d,e,f,g,h,i,j";
    assert_ne!(uniq_group(20, "", free)[..12], uniq_group(12, "", free)[..]);
}

/// The `_total` and `_last` a share-apportioning pack body prints, under every kind of subset.
///
/// The body is built over every population index its column reaches. Under a subset that
/// span is neither the run nor the subset; the built-ins speak for the run, on every engine.
#[test]
fn a_body_prints_the_runs_total_and_last_under_every_subset() {
    let root = std::env::temp_dir().join(format!("tdc-gen-builtins-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    let demo = root.join("common").join("demo");
    std::fs::create_dir_all(&demo).expect("temp pack folder");
    std::fs::write(
        demo.join("tick.tdc"),
        "---\naddress: common.demo.tick\ngenerator: tdc\n---\n\
         <sequence name=\"s\"><gen type=\"text\" value=\"x,y\" percent=\"50,50\"/></sequence>\n\
         <data>${{s}}${{_count}}/${{_total}}:${{_last}}</data>",
    )
    .expect("write pack");

    let g = "<sequence name=\"G\"><gen type=\"text\" value=\"a,b\" percent=\"50,50\"/></sequence>";
    let tick = "<gen type=\"template\" value=\"common.demo.tick\"/>";
    let shapes: Vec<(&str, String)> = vec![
        (
            "a parent= child",
            format!("{g}<sequence name=\"T\" parent=\"G.a\">{tick}</sequence>"),
        ),
        (
            "a switch case",
            format!(
                "{g}<switch name=\"T\" on=\"G\"><case is=\"a\">{tick}</case><default>\
                 <gen type=\"text\" value=\"-\"/></default></switch>"
            ),
        ),
        (
            "a mix case",
            format!(
                "{g}<mix name=\"T\" percent=\"30,70\"><case>{tick}</case><case>\
                 <gen type=\"text\" value=\"-\"/></case></mix>"
            ),
        ),
        (
            "an if= branch",
            format!(
                "{g}<sequence name=\"T\"><gen if=\"G == 'a'\" type=\"template\" \
                 value=\"common.demo.tick\"/><gen type=\"text\" value=\"-\"/></sequence>"
            ),
        ),
        (
            "the whole run",
            format!("{g}<sequence name=\"T\">{tick}</sequence>"),
        ),
    ];
    let render = |body: &str, mode: &str| -> Vec<String> {
        let config = format!(
            "<tdc><env count=\"20\" seed=\"d5\" local=\"en\" inject=\"${{{{%}}}}\" {mode}>{body}\
             </env><block><line><data>${{{{T}}}}</data></line></block></tdc>"
        );
        let run = Tdc::new(Options {
            config_string: Some(config),
            data_paths: vec![root.display().to_string()],
            ..Options::default()
        })
        .unwrap_or_else(|e| panic!("{e}"));
        run.text()
            .lines()
            .filter(|l| !l.is_empty())
            .map(str::to_string)
            .collect()
    };

    let mut failures: Vec<String> = Vec::new();
    for (name, body) in &shapes {
        let memory = render(body, "mode=\"memory\"");
        let streamed = render(body, "mode=\"stream\"");
        let exact = render(body, "engine=\"3\"");
        if streamed != memory {
            failures.push(format!(
                "{name}: stream {streamed:?} against memory {memory:?}"
            ));
        }
        if exact != memory {
            failures.push(format!(
                "{name}: engine 3 {exact:?} against memory {memory:?}"
            ));
        }
        let ticks: Vec<&String> = memory.iter().filter(|v| *v != "-").collect();
        if ticks.is_empty() {
            failures.push(format!("{name}: no row reached the body"));
        }
        for v in ticks {
            let ok = v
                .strip_prefix(['x', 'y'])
                .and_then(|rest| rest.split_once('/'))
                .is_some_and(|(n, tail)| {
                    !n.is_empty()
                        && n.chars().all(|c| c.is_ascii_digit())
                        && (tail == "20:true" || tail == "20:false")
                });
            if !ok {
                failures.push(format!("{name}: {v:?} does not speak for the run of 20"));
            }
        }
    }
    let _ = std::fs::remove_dir_all(&root);
    assert!(failures.is_empty(), "{}", failures.join("\n"));
}

/// The shared prefix cases pin the same property for every port: the 8-row case of each
/// construct is the head of its 30-row case.
#[test]
fn the_shared_prefix_cases_pair_a_short_and_a_long_run() {
    let fixture = common::read_fixture("cases/deck-prefix.json");
    let cases = fixture
        .get("cases")
        .and_then(tdcv2::json::Value::as_array)
        .expect("deck-prefix.json has cases");
    let mut by_name: BTreeMap<String, Vec<String>> = BTreeMap::new();
    for case in cases {
        let name = case
            .get("name")
            .and_then(tdcv2::json::Value::as_str)
            .unwrap_or_default()
            .to_string();
        let expected: Vec<String> = match case.get("expected") {
            Some(tdcv2::json::Value::Array(lines)) => lines
                .iter()
                .map(|l| l.as_str().unwrap_or_default().to_string())
                .collect(),
            Some(other) => other
                .as_str()
                .unwrap_or_default()
                .lines()
                .map(str::to_string)
                .collect(),
            None => Vec::new(),
        };
        by_name.insert(name, expected);
    }
    let pairs: Vec<String> = by_name
        .keys()
        .filter_map(|n| n.strip_suffix("-at-8").map(str::to_string))
        .collect();
    assert!(pairs.len() >= 10, "only {} pairs", pairs.len());
    for name in pairs {
        let short = &by_name[&format!("{name}-at-8")];
        let long = by_name
            .get(&format!("{name}-at-30"))
            .unwrap_or_else(|| panic!("{name} has no 30-row case"));
        assert_eq!(short.len(), 8, "{name}");
        assert_eq!(long.len(), 30, "{name}");
        assert_eq!(long[..8], short[..], "{name}");
    }
}
