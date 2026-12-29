//! A share inside a group is exact on every hundred of the group's rows.
//!
//! A child of `parent=`, a case of a `<mix>`, a branch of a `<switch>`, an `if=` branch: each is
//! dealt from a deck of its own, exact on every full window of the rows it is dealt over, and
//! those rows are numbered in the order of the file. The claim is about EVERY hundred, so every
//! hundred is looked at: an average, or the first one, would let a shuffled numbering through.

use std::collections::BTreeSet;

use tdcv2::tdc::{Options, Tdc};

const COUNT: usize = 6000;
const SHARE: &str = r#"type="text" value="k,l,m" percent="33,33,34""#;
const NUM: &str = r#"<gen type="number" value="1..3"/>"#;

fn seq(name: &str, body: &str) -> String {
    format!(r#"<sequence name="{name}">{body}</sequence>"#)
}

fn child(name: &str, body: &str, parent: &str) -> String {
    format!(r#"<sequence name="{name}" parent="{parent}">{body}</sequence>"#)
}

fn dealt() -> String {
    format!("<gen {SHARE}/>")
}

fn g() -> String {
    seq(
        "G",
        r#"<gen type="text" value="a,b,c" percent="37,41,22"/>"#,
    )
}

fn n() -> String {
    seq("N", r#"<gen type="number" value="1..4"/>"#)
}

/// What `line` prints on each row, on one named engine.
fn lines(body: &str, line: &str, engine: u8, count: usize) -> Vec<String> {
    let config = format!(
        r#"<tdc><env count="{count}" seed="rows" local="en" engine="{engine}">{body}</env><block><line><data>{line}</data></line></block></tdc>"#
    );
    let run = Tdc::new(Options {
        config_string: Some(config),
        ..Options::default()
    });
    match run {
        Ok(run) => run
            .text()
            .split('\n')
            .take(count)
            .map(str::to_string)
            .collect(),
        Err(e) => panic!("engine {engine} refused {body}: {e}"),
    }
}

fn column(body: &str, engine: u8, count: usize) -> Vec<String> {
    lines(body, "${{C}}", engine, count)
}

/// How many k, l and m each full hundred holds.
fn per_hundred<'a>(values: impl Iterator<Item = &'a str>) -> Vec<String> {
    let values: Vec<&str> = values.collect();
    values
        .chunks_exact(100)
        .map(|hundred| {
            ["k", "l", "m"]
                .map(|v| hundred.iter().filter(|x| **x == v).count().to_string())
                .join("/")
        })
        .collect()
}

fn exact() -> BTreeSet<String> {
    BTreeSet::from(["33/33/34".to_string()])
}

/// Column C holds k, l and m on the rows of one group, and something else — or nothing — beside.
fn groups() -> Vec<(&'static str, String)> {
    let (t, g, n) = (dealt(), g(), n());
    let xy = r#"<gen type="text" value="x,y"/>"#;
    let xyz = r#"<gen type="text" value="x,y,z"/>"#;
    let missing = r#"<gen type="text" value="a,b" missing="0.2" case="upper"/>"#;
    let dash = "<case><data>-</data></case>";
    vec![
        ("a parent= child", g.clone() + &child("C", &t, "G.a")),
        (
            "a child of a child",
            g.clone() + &child("P", xy, "G.a") + &child("C", &t, "P.x"),
        ),
        (
            "a bare parent",
            g.clone() + &child("P", xy, "G.a") + &child("C", &t, "P"),
        ),
        (
            "a parent that is a number",
            n.clone() + &child("C", &t, "N.3"),
        ),
        (
            "a parent with missing cells",
            seq("G", missing) + &child("C", &t, "G.a"),
        ),
        (
            "a value the parent lists twice",
            seq("G", r#"<gen type="text" value="a,a,b"/>"#) + &child("C", &t, "G.a"),
        ),
        (
            "a child of a <distinct> member",
            format!("<distinct>{}{}</distinct>", seq("A", xyz), seq("B", xyz))
                + &child("C", &t, "A.x"),
        ),
        (
            "a <mix> case",
            format!(r#"<mix name="C" percent="60,40"><case>{t}</case>{dash}</mix>"#),
        ),
        (
            "a <mix> inside a <mix>",
            format!(
                r#"<mix name="C" percent="60,40"><case><mix percent="70,30"><case>{t}</case>{dash}</mix></case>{dash}</mix>"#
            ),
        ),
        (
            "a <case> with one key",
            format!(r#"{g}<switch name="C" on="G"><case is="a">{t}</case></switch>"#),
        ),
        (
            "a <case> with two keys",
            format!(r#"{g}<switch name="C" on="G"><case is="a|c">{t}</case></switch>"#),
        ),
        (
            "a <default>",
            format!(
                r#"{g}<switch name="C" on="G"><case is="a"><data>-</data></case><default>{t}</default></switch>"#
            ),
        ),
        (
            "a <switch> on a number",
            format!(r#"{n}<switch name="C" on="N"><case is="2">{t}</case></switch>"#),
        ),
        (
            "a <switch> inside a <case>",
            format!(
                r#"{g}{n}<switch name="C" on="G"><case is="a|b"><switch on="N"><case is="1|2">{t}</case></switch></case></switch>"#
            ),
        ),
        (
            "an if= branch",
            g.clone() + &seq("C", &format!(r#"<gen if="G == 'a'" {SHARE}/>"#)),
        ),
        (
            "an if= branch reading two columns",
            g.clone() + &n + &seq("C", &format!(r#"<gen if="G == 'a' || N > 2" {SHARE}/>"#)),
        ),
        (
            "the branch with no if=",
            g + &seq(
                "C",
                &format!(r#"<gen if="G == 'a'" type="text" value="-"/>{t}"#),
            ),
        ),
    ]
}

#[test]
fn every_hundred_rows_of_a_group_hold_the_share_on_every_engine() {
    for (name, body) in groups() {
        let memory = column(&body, 1, COUNT);
        let drawn = memory
            .iter()
            .map(String::as_str)
            .filter(|v| ["k", "l", "m"].contains(v));
        let hundreds = per_hundred(drawn);
        assert!(hundreds.len() > 4, "{name}: {} hundreds", hundreds.len());
        assert_eq!(BTreeSet::from_iter(hundreds), exact(), "{name}");
        // And the streaming engines print the same file.
        for engine in [2, 3] {
            assert!(
                column(&body, engine, COUNT) == memory,
                "{name}: engine {engine} differs"
            );
        }
    }
}

#[test]
fn the_values_of_a_repeat_of_varying_length_hold_the_share() {
    let body = seq(
        "C",
        &format!(r#"<gen {SHARE} repeat="1..3" separator=","/>"#),
    );
    let memory = column(&body, 1, COUNT);
    let hundreds = per_hundred(memory.iter().flat_map(|row| row.split(',')));
    assert!(hundreds.len() > 100);
    assert_eq!(BTreeSet::from_iter(hundreds), exact());
    assert!(column(&body, 2, COUNT) == memory);
}

#[test]
fn a_counter_in_a_group_counts_its_rows_down_the_file() {
    let counter = r#"<gen type="increment" value="1"/>"#;
    let (g, n) = (g(), n());
    for body in [
        g.clone() + &child("C", counter, "G.a"),
        format!(r#"{g}<switch name="C" on="G"><case is="a|c">{counter}</case></switch>"#),
        g + &n + &seq("C", r#"<gen type="increment" value="1" if="N > 2"/>"#),
        format!(
            r#"<mix name="C" percent="60,40"><case>{counter}</case><case><data></data></case></mix>"#
        ),
    ] {
        for engine in [1, 2] {
            let numbers: Vec<String> = column(&body, engine, 600)
                .into_iter()
                .filter(|v| !v.is_empty())
                .collect();
            let want: Vec<String> = (1..=numbers.len()).map(|i| i.to_string()).collect();
            assert!(!numbers.is_empty());
            assert_eq!(numbers, want, "engine {engine}: {body}");
        }
    }
}

fn hole(when: &str) -> String {
    format!(r#"<gen type="number" value="1..3" missing="0.5" missing_when="{when}"/>"#)
}

/// A curve with a band to draw in: stretched over the run and read at the row.
const BAND: &str = r#"<gen type="pattern" upper="0,20 50,40 100,20" lower="0,5 50,10 100,5" y_range="0..10" decimals="0"/>"#;
/// A trend with noise about it: read at the row too.
const SERIES: &str = r#"<gen type="timeseries" base="2" trend="0.1" noise="1" decimals="0"/>"#;

/// Two members of one `<distinct>` may read each other, and then they read what was DRAWN. A
/// repaired cell is worked out from every member of its row, so a member that asked for a
/// repaired one would wait for itself.
#[test]
fn a_distinct_repairs_the_same_row_the_same_way_on_every_engine() {
    let t = dealt();
    let group = |a: String, b: String| format!("<distinct>{a}{b}</distinct>");
    for (name, body) in [
        (
            "a member under a value of another",
            group(seq("A", NUM), child("C", NUM, "A.2")),
        ),
        (
            "a member under a bare parent",
            group(seq("A", &t), child("C", &t, "A")),
        ),
        (
            "a member whose missing_when= asks about another",
            group(seq("A", NUM), seq("C", &hole("A > 1"))),
        ),
        (
            "a member whose missing_when= asks about a column above",
            n() + &group(seq("A", NUM), seq("C", &hole("N > 2"))),
        ),
        (
            "a child below the group",
            group(seq("A", NUM), seq("B", NUM)) + &child("C", NUM, "A.2"),
        ),
        (
            "a formula below the group",
            group(seq("A", NUM), seq("B", NUM))
                + &child("C", r#"<gen type="formula" expr="_count * 10"/>"#, "B.2"),
        ),
        (
            "an if= sequence below the group",
            group(seq("A", NUM), seq("B", NUM))
                + &child(
                    "C",
                    r#"<gen if="_count > 5" type="text" value="in"/>"#,
                    "B.2",
                ),
        ),
        ("a drawn curve", group(seq("A", BAND), seq("C", BAND))),
        ("a noisy series", group(seq("A", SERIES), seq("C", SERIES))),
    ] {
        let memory = column(&body, 1, 300);
        assert!(BTreeSet::from_iter(&memory).len() > 1, "{name}");
        for engine in [2, 3] {
            assert_eq!(
                column(&body, engine, 300),
                memory,
                "{name}, engine {engine}"
            );
        }
    }
}

#[test]
fn a_distinct_inside_a_sequence_repairs_the_same_way_on_every_engine() {
    let fields = |a: &str, b: &str, rest: &str| {
        let a = a.replacen("<gen", r#"<gen name="a""#, 1);
        let b = b.replacen("<gen", r#"<gen name="b""#, 1);
        seq("C", &format!("<distinct>{a}{b}</distinct>{rest}"))
    };
    for (name, body) in [
        ("plain fields", fields(NUM, NUM, "")),
        (
            "fields beside the parts of a value",
            fields(NUM, NUM, r#"<data>x</data><gen type="text" value="k,l"/>"#),
        ),
        ("a field with holes", n() + &fields(NUM, &hole("N > 2"), "")),
    ] {
        let memory = lines(&body, "${{C.a}}/${{C.b}}", 1, 300);
        for pair in &memory {
            let (a, b) = pair.split_once('/').expect("two fields");
            assert_ne!(a, b, "{name}");
        }
        for engine in [2, 3] {
            assert_eq!(
                lines(&body, "${{C.a}}/${{C.b}}", engine, 300),
                memory,
                "{name}, engine {engine}"
            );
        }
    }
}

/// Members of one `<uniq>` read each other as drawn too: which row a member's own value belongs to
/// cannot wait for the arrangement that value takes part in.
#[test]
fn a_uniq_whose_member_is_a_child_of_another_builds_on_every_engine() {
    let wide = r#"<gen type="number" value="1..9999"/>"#;
    // A blank is a value of the record, so something else has to tell those rows apart.
    let z = seq("Z", wide);
    for (name, body) in [
        (
            "under a value of another",
            g() + &format!(
                "<uniq>{}{}{z}</uniq>",
                child("A", NUM, "G.a"),
                child("C", wide, "A.2")
            ),
        ),
        (
            "under a bare parent",
            g() + &format!(
                "<uniq>{}{}{z}</uniq>",
                child("A", NUM, "G.a"),
                child("C", wide, "A")
            ),
        ),
    ] {
        for engine in [1, 2, 3] {
            let rows = column(&body, engine, 60);
            assert!(
                rows.iter().any(|v| !v.is_empty()),
                "{name}, engine {engine}"
            );
        }
    }
}

/// One limit on redraws for every engine: a source whose second value is one card in two hundred
/// takes more than a hundred tries now and then, and that is a config, not a mistake.
#[test]
fn a_distinct_waits_for_a_rare_value_on_every_engine() {
    let body = format!(
        "<distinct>{}{}</distinct>",
        seq("A", r#"<gen type="text" value="x"/>"#),
        seq("C", r#"<gen type="text" value="x,y" percent="99.5,0.5"/>"#),
    );
    for engine in [1, 2, 3] {
        let rows = column(&body, engine, 20);
        assert!(rows.iter().all(|v| v == "y"), "engine {engine}: {rows:?}");
    }
}

/// A pool built inside the rows, whose member stands under a column of the row that draws `u` and
/// prints `U`.
fn pool_under_a_column(lifetime: &str, parent: &str) -> String {
    let member = child("c", r#"<gen type="text" value="hit"/>"#, parent);
    seq("K", r#"<gen type="text" value="u,v" case="upper"/>"#)
        + &format!(r#"<pool name="Q" count="1" {lifetime}>{member}</pool>"#)
}

#[test]
fn a_pool_member_under_a_column_of_the_row_asks_what_that_column_drew() {
    for lifetime in [r#"per="row""#, r#"renew="K == 'U' || K == 'V'""#] {
        let body = pool_under_a_column(lifetime, "K.u");
        for engine in [1, 2, 3] {
            let rows = lines(&body, "${{K}}${{Q.c}}", engine, 200);
            let kinds: BTreeSet<&str> = rows.iter().map(String::as_str).collect();
            assert_eq!(kinds, BTreeSet::from(["Uhit", "V"]), "{lifetime}, {engine}");
        }
    }
    // Whether or not a column of the row names the same parent.
    let body = pool_under_a_column(r#"per="row""#, "K.u");
    let beside = body.clone() + &child("Z", r#"<gen type="text" value="z"/>"#, "K.u");
    for engine in [1, 2] {
        assert_eq!(
            lines(&beside, "${{K}}${{Q.c}}", engine, 200),
            lines(&body, "${{K}}${{Q.c}}", engine, 200)
        );
    }
}

/// The rows that print one K share one table, whatever each of them drew, so its members are
/// asked about the K they share.
#[test]
fn a_pool_shared_by_the_rows_of_one_value_knows_it_as_printed() {
    for (parent, wanted) in [("K.u", ["U", "V"]), ("K.U", ["Uhit", "V"])] {
        let body = pool_under_a_column(r#"per="K""#, parent);
        for engine in [1, 2, 3] {
            let rows = lines(&body, "${{K}}${{Q.c}}", engine, 200);
            let kinds: BTreeSet<&str> = rows.iter().map(String::as_str).collect();
            assert_eq!(kinds, BTreeSet::from(wanted), "{parent}, engine {engine}");
        }
    }
}
