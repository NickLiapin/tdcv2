//! Which engine a config gets — the decision that is part of the contract.
//!
//! Worth its own file because getting it wrong is invisible. The three engines
//! draw in different orders, so a config sent to the wrong one renders every row
//! plausibly and every row differently from the reference. There is no crash to
//! notice and no column that looks odd.

mod common;

use tdcv2::engine::stream::StreamEngine;
use tdcv2::engine::{exact_uniq, memory, router, EngineError, RowSource};
use tdcv2::model::Config;
use tdcv2::packs::DataPacks;
use tdcv2::parser::{self, config_builder};

fn engine_for(env_attrs: &str, body: &str) -> u8 {
    let config = format!(
        "<tdc><env count=\"3\" seed=\"s\" {env_attrs}>{body}</env>\
         <block><line><data>x</data></line></block></tdc>"
    );
    let parsed = parser::parse(&config);
    assert!(parsed.ok(), "did not parse: {config}");
    let built = config_builder::build(&parsed.tree, None).expect("builds");
    // The repository's own packs, because one of the rules is about what a pack
    // file declares and there is nowhere else to read that from.
    let packs = tdcv2::packs::DataPacks::discover().ok();
    router::resolve(&built, packs.as_ref()).unwrap_or_else(|e| panic!("{e}: {config}"))
}

const PLAIN: &str = r#"<sequence name="V"><gen type="text" value="a,b"/></sequence>"#;

#[test]
fn mode_says_what_may_be_held_and_the_router_picks_from_that() {
    assert_eq!(engine_for(r#"mode="memory""#, PLAIN), 1);
    assert_eq!(engine_for(r#"mode="disk""#, PLAIN), 2);
    // No mode at all is disk: a config says how big its run is, not how to hold
    // it. This is the default that a port forgets, and forgetting it sends every
    // ordinary config to the wrong engine.
    assert_eq!(engine_for("", PLAIN), 2);
}

#[test]
fn an_engine_named_outright_skips_every_other_rule() {
    // Including the rules that would otherwise force memory — which is what
    // makes engine= useful for a benchmark and a poor default for anything else.
    let weighted =
        r#"<sequence name="V"><gen type="file" src="a.csv" weight="w" row="r"/></sequence>"#;
    assert_eq!(engine_for(r#"engine="2""#, weighted), 2);
    assert_eq!(engine_for("", weighted), 1, "without engine=, memory wins");
}

#[test]
fn stream_is_still_accepted_as_the_old_name_for_engine_two() {
    assert_eq!(engine_for(r#"mode="stream""#, PLAIN), 2);
}

#[test]
fn two_things_pull_a_disk_config_back_into_memory() {
    // Each is a question whose answer depends on the whole column. Answered a
    // row at a time they do not fail — they quietly produce data that is wrong
    // in a way nobody notices.
    assert_eq!(
        engine_for(
            "",
            r#"<sequence name="V" uniq="true"><gen type="number" value="1..100"/></sequence>"#
        ),
        1,
        "a draw without replacement spans the whole column"
    );
    // A template whose address reads another column is NOT one of them any more: each row
    // resolves its own address and draws keyed by the row, so it streams.
    assert_eq!(
        engine_for(
            "",
            r#"<sequence name="V"><gen type="template" value="vehicle.model.${{Brand}}"/></sequence>"#
        ),
        2,
        "an address resolved per row streams"
    );
    assert_eq!(
        engine_for(
            "",
            r#"<sequence name="V"><gen type="file" src="a.csv" weight="w" row="r"/></sequence>"#
        ),
        1,
        "a weighted draw of a linked row needs the global total"
    );
}

#[test]
fn a_web_service_column_streams() {
    // Until 0.4 a network call pulled the run into memory, which held the whole
    // column. It is read batch by batch now, a row at a time on the streaming path.
    assert_eq!(
        engine_for(
            "",
            r#"<sequence name="V"><gen type="http" src="http://127.0.0.1:1/"/></sequence>"#
        ),
        2
    );
}

#[test]
fn a_pack_that_declares_its_own_shares_streams_like_any_other() {
    // The share is written inside the pack file — `china.geo.streetName` splits
    // its street types 60/20/15/5 — and this used to pull the whole config into
    // memory, because resolved a row at a time the quota was computed over one
    // row and every row took the largest share.
    //
    // The streaming builder plans such a body over the COLUMN now, so the config
    // stays where its shape puts it. Keeping the old rule after the refusal went
    // was worse than nothing: it still landed the run on the engine that holds
    // the whole table, and on a 5,000,000-row column that engine wanted 2 GB
    // where the streaming path finished inside 512 MB.
    let percent_pack =
        r#"<sequence name="V"><gen type="template" value="china.geo.streetName"/></sequence>"#;
    assert_eq!(engine_for(r#"local="zh-cn""#, percent_pack), 2);

    // A pack that declares no share never had the question, and still streams.
    let plain_pack =
        r#"<sequence name="V"><gen type="template" value="china.geo.streetNamed"/></sequence>"#;
    assert_eq!(engine_for(r#"local="zh-cn""#, plain_pack), 2);
}

#[test]
fn the_exact_engine_is_for_what_streaming_cannot_answer_per_row() {
    // A weighted branch is a quota over the rows that reach it, and no engine deals that a row
    // at a time — engine 3's lazy build refused it too, so the router sends it to engine 1.
    let weighted =
        r#"<sequence name="V"><gen type="advanced_regex" value="(?%{70:RU;30:US})"/></sequence>"#;
    assert_eq!(engine_for("", weighted), 1, "a weighted branch is a quota");

    // An ordinary advanced_regex has no quota in it and streams.
    let plain_pattern =
        r#"<sequence name="V"><gen type="advanced_regex" value="[0-9]{3}"/></sequence>"#;
    assert_eq!(engine_for("", plain_pattern), 2);
}

/// Whatever the parent is, a child's rows are the ones a question about the row picks, and the
/// streaming engine counts them in file order.
#[test]
fn a_child_streams_whatever_its_parent_is() {
    let child = r#"<gen type="text" value="x,y" percent="20,80"/>"#;
    for parent in ["P.US", "P", "P."] {
        let body = format!(
            r#"<sequence name="P"><gen type="text" value="US,CA"/></sequence><sequence name="C" parent="{parent}">{child}</sequence>"#
        );
        assert_eq!(engine_for("", &body), 2, "{parent}");
    }
    for parent in ["N.3", "N"] {
        let body = format!(
            r#"<sequence name="N"><gen type="number" value="1..9"/></sequence><sequence name="C" parent="{parent}">{child}</sequence>"#
        );
        assert_eq!(engine_for("", &body), 2, "{parent}");
    }
}

#[test]
fn a_mode_or_engine_nobody_ships_is_refused_rather_than_guessed() {
    for bad in [r#"mode="ram""#, r#"engine="4""#, r#"engine="fast""#] {
        let config = format!(
            "<tdc><env count=\"1\" seed=\"s\" {bad}>{PLAIN}</env>\
             <block><line><data>x</data></line></block></tdc>"
        );
        let parsed = parser::parse(&config);
        let built = config_builder::build(&parsed.tree, None).expect("builds");
        assert!(
            router::resolve(&built, None).is_err(),
            "{bad} should be refused"
        );
    }
}

/// A branch is dealt over the rows it takes, counted in file order, whatever picks them.
mod a_share_inside_a_branch {
    use super::engine_for;

    const COLUMNS: &str = concat!(
        r#"<sequence name="G"><gen type="text" value="M,F,X" percent="50,30,20"/></sequence>"#,
        r#"<sequence name="H"><gen type="text" value="M,F"/></sequence>"#,
        r#"<sequence name="N"><gen type="number" value="1..1000"/></sequence>"#
    );
    const SHARE: &str = r#"type="text" value="x,y" percent="20,80""#;

    #[test]
    fn an_if_branch_streams_whatever_its_condition() {
        for cond in [
            "G == 'M'",
            "G.M",
            "G == M",
            "'M' === G",
            "G != 'F'",
            "G == 'M' || G == 'F'",
            "G == 'M' && H == 'M'",
            "G == H",
            "abs(N) == 1",
            "N > 5",
        ] {
            let body =
                format!(r#"{COLUMNS}<sequence name="D"><gen {SHARE} if="{cond}"/></sequence>"#);
            assert_eq!(engine_for("", &body), 2, "{cond}");
        }
    }

    #[test]
    fn a_later_branch_and_the_one_with_no_if_stream() {
        for later in [r#" if="G === 'F'""#, ""] {
            let body = format!(
                r#"{COLUMNS}<sequence name="D"><gen type="text" value="m" if="G == 'M'"/><gen {SHARE}{later}/></sequence>"#
            );
            assert_eq!(engine_for("", &body), 2, "{later}");
        }
    }

    #[test]
    fn a_case_with_several_keys_a_default_and_a_nested_switch_stream() {
        for body in [
            format!(r#"<switch name="D" on="G"><case is="M|F"><gen {SHARE}/></case></switch>"#),
            format!(
                r#"<switch name="D" on="G"><case is="M"><data>m</data></case><default><gen {SHARE}/></default></switch>"#
            ),
            format!(r#"<switch name="D" on="N"><case is="3"><gen {SHARE}/></case></switch>"#),
            format!(
                r#"<switch name="D" on="G"><case is="M"><switch on="H"><case is="M"><gen {SHARE}/></case></switch></case></switch>"#
            ),
        ] {
            assert_eq!(engine_for("", &format!("{COLUMNS}{body}")), 2, "{body}");
        }
    }

    /// `X % 0` fails when asked about a value; the rows report it, the router must not.
    #[test]
    fn a_condition_that_fails_on_a_value_does_not_stop_the_router() {
        let body = format!(
            r#"<sequence name="X"><gen type="text" value="1,2"/></sequence><sequence name="D"><gen {SHARE} if="X % 0 == 1"/></sequence>"#
        );
        assert_eq!(engine_for("", &body), 2);
    }
}

/// Why no number of threads could split a run of `body`.
fn refusal(body: &str) -> Option<&'static str> {
    let config = format!(
        r#"<tdc><env count="3" seed="s" local="en">{body}</env><block><line><data>x</data></line></block></tdc>"#
    );
    tdcv2::Tdc::plan(tdcv2::Options {
        config_string: Some(config),
        ..Default::default()
    })
    .unwrap_or_else(|e| panic!("{e}: {body}"))
    .split_refusal()
}

/// `uniq="true"` keeps a run on one thread only where a row cannot answer for itself. A counter
/// has a number of its own on every row, bare or with a literal beside it, and a service's
/// answers can be compared only by a thread that sees them all.
#[test]
fn a_uniq_keeps_one_thread_unless_it_is_a_counter() {
    let uniq = |parts: &str| format!(r#"<sequence name="U" uniq="true">{parts}</sequence>"#);
    let counter = r#"<gen type="increment" value="7" step="3"/>"#;
    assert_eq!(refusal(&uniq(counter)), None);
    assert_eq!(refusal(&uniq(&format!("<data>N-</data>{counter}"))), None);

    let fields =
        uniq(r#"<gen name="a" type="text" value="1,2,3"/><gen name="b" type="text" value="x,y"/>"#);
    let http = uniq(r#"<gen type="http" src="http://127.0.0.1:1/x"/>"#);
    for (body, why) in [
        (fields, "inside one compound column"),
        (http, "every answer"),
    ] {
        let reason = refusal(&body);
        assert!(
            reason.is_some_and(|reason| reason.contains(why)),
            "{body}: {reason:?}"
        );
    }
}

/// A worker that starts in the middle of the file counts a group's rows above its own. A list's
/// deck answers that; anything else is worked out row by row, and beside a web service that
/// means asking the service again for each of them.
#[test]
fn a_group_counted_from_the_first_row_beside_a_web_service_keeps_one_thread() {
    let http = r#"<sequence name="H"><gen type="http" src="http://127.0.0.1:1/x"/></sequence>"#;
    let list = r#"<sequence name="G"><gen type="text" value="M,F"/></sequence>"#;
    let draw = r#"<gen type="text" value="x,y"/>"#;

    let on_a_list = format!(r#"{http}{list}<sequence name="C" parent="G.M">{draw}</sequence>"#);
    assert_eq!(refusal(&on_a_list), None);
    let no_service = format!(
        r#"{list}<sequence name="C"><gen if="G == 'M'" type="text" value="x"/></sequence>"#
    );
    assert_eq!(refusal(&no_service), None);

    for body in [
        format!(r#"<sequence name="C" parent="H.a">{draw}</sequence>"#),
        format!(r#"<switch name="C" on="H"><case is="a">{draw}</case></switch>"#),
        format!(
            r#"<sequence name="C"><gen if="H == 'a'" type="text" value="x"/>{draw}</sequence>"#
        ),
        format!(
            r#"{list}<switch name="C" on="G"><case is="M"><switch on="H"><case is="a">{draw}</case></switch></case></switch>"#
        ),
    ] {
        let reason = refusal(&format!("{http}{body}"));
        assert!(
            reason.is_some_and(|reason| reason.contains("asks a web service")),
            "{body}: {reason:?}"
        );
    }
}

fn built(env_attrs: &str, body: &str, printed: &str) -> Config {
    let config = format!(
        "<tdc><env count=\"6\" seed=\"s\" local=\"en\" {env_attrs}>{body}</env>\
         <block><line><data>{printed}</data></line></block></tdc>"
    );
    let parsed = parser::parse(&config);
    assert!(parsed.ok(), "did not parse: {config}");
    config_builder::build(&parsed.tree, None).expect("builds")
}

/// The engine named and the reason, for a body of its own.
fn choice(body: &str) -> (u8, String) {
    let packs = DataPacks::discover().ok();
    let choice = router::explain(&built("", body, "x"), packs.as_ref()).expect("an engine");
    (choice.engine, choice.why)
}

/// A streaming engine that meets a shape it cannot build hands the run to the in-memory one, so
/// nobody sees that the router was wrong: `check` prints an engine that never ran, and the memory
/// grows with the row count. Here the engine named is asked directly, with no way out.
#[test]
fn no_shared_case_is_handed_to_another_engine_than_the_one_named() {
    let mut refused = Vec::new();
    for case in &common::all_cases() {
        let mut config = common::config_of(case).unwrap_or_else(|e| panic!("{}: {e}", case.name));
        // `mode="memory"` names an engine for the case's own answer; without it the router is
        // asked.
        if config.mode.as_deref() == Some("memory") {
            config.mode = None;
        }
        let packs = common::packs_of(case).expect("the repository's packs");
        let engine = router::resolve(&config, Some(&packs)).expect("an engine");
        if engine == 1 {
            continue;
        }
        let now = common::now_of(case).expect("the case's instant");
        let dir = common::base_dir_of(case);
        let run = StreamEngine::build_with(&config, &packs, now, dir.as_deref(), engine == 3, None)
            .and_then(|engine| engine.write_result(&mut String::new()));
        // A uniq too tight for the disk repair is not a refusal of the shape: only the values can
        // tell, so no router could have known.
        match run {
            Err(e) if !exact_uniq::is_repair_needed(&e) => {
                if let EngineError::Unsupported(what) = e {
                    refused.push(format!("{}, engine {engine}: {what}", case.name));
                }
            }
            _ => {}
        }
    }
    assert!(refused.is_empty(), "{}", refused.join("\n"));
}

/// What no streaming engine can build stays in memory wherever in a sequence it is written, and
/// the run it is sent to is the one that prints it.
#[test]
fn a_generator_the_streaming_engines_cannot_build_is_found_wherever_it_is_written() {
    let dir = std::env::temp_dir().join(format!("tdc-route-{}", std::process::id()));
    std::fs::create_dir_all(&dir).expect("a folder");
    let pack = common::fixtures_dir().join("cases/data/share-and-valid.txt");
    std::fs::copy(pack, dir.join("g.txt")).expect("the pack");
    std::fs::write(dir.join("c.csv"), "city,w\nRome,5\nOslo,3\nLima,2\n").expect("the file");
    let root = dir.display().to_string();
    let packs = DataPacks::for_project(None, std::slice::from_ref(&root)).expect("packs");

    let generators = [
        r#"<gen @ type="file" src="c.csv" column="city" weight="w" row="r"/>"#,
        r#"<gen @ type="advanced_regex" value="(?%{70:RU;30:US})"/>"#,
        r#"<gen @ type="template" value="common.demo.share_and_valid"/>"#,
    ];
    let places = [
        ("A", "", r#"<sequence name="A">@</sequence>"#),
        ("A", "", r#"<sequence name="A"><data>x</data>@</sequence>"#),
        (
            "A.f",
            r#"name="f""#,
            r#"<sequence name="A">@<gen name="h" type="text" value="1,2"/></sequence>"#,
        ),
        (
            "A.f",
            r#"name="f""#,
            r#"<sequence name="A">@<data>x</data></sequence>"#,
        ),
        (
            "A",
            r#"if="K == a""#,
            r#"<sequence name="A">@<gen type="text" value="z"/></sequence>"#,
        ),
        (
            "A",
            "",
            r#"<mix name="A" percent="50,50"><case>@</case><case><data>z</data></case></mix>"#,
        ),
        (
            "A",
            "",
            r#"<switch name="A" on="K"><case is="a">@</case><default><data>z</data></default></switch>"#,
        ),
        (
            "A",
            "",
            r#"<mix name="A"><case><switch on="K"><case is="a"><mix><case>@</case></mix></case></switch></case></mix>"#,
        ),
    ];
    for gen in generators {
        for (printed, attrs, place) in places {
            let body = format!(
                r#"<sequence name="K"><gen type="text" value="a,b"/></sequence>{}"#,
                place.replace('@', &gen.replace('@', attrs))
            );
            let config = built("", &body, &format!("${{{{{printed}}}}}"));
            assert_eq!(router::resolve(&config, Some(&packs)), Ok(1), "{body}");
            let run = memory::run_in(&config, &packs, 0, Some(&root));
            let text = run.unwrap_or_else(|e| panic!("{e}: {body}")).text();
            assert_eq!(text.lines().count(), 6, "{body}");
        }
    }
    std::fs::remove_dir_all(&dir).ok();
}

/// The reason is what `check` prints, and it names what in the config decided.
#[test]
fn a_uniq_only_memory_can_hold_says_which_part_of_it_is_the_reason() {
    let fields =
        r#"<gen name="a" type="text" value="1,2,3"/><gen name="b" type="text" value="4,5,6"/>"#;
    let on = |attrs: &str, body: &str| {
        let parent = r#"<sequence name="K"><gen type="text" value="x,y"/></sequence>"#;
        choice(&format!(
            r#"{parent}<sequence name="A" uniq="true"{attrs}>{body}</sequence>"#
        ))
    };
    let said = |engine: u8, why: &str| (engine, format!("uniq=\"true\" on \"A\"{why}"));

    assert_eq!(
        on("", r#"<gen type="regex" value="[a-z]{4}"/>"#),
        said(1, "")
    );
    assert_eq!(on("", fields), said(3, ""));
    assert_eq!(
        on("", &format!(r#"{fields}<data name="c">k</data>"#)),
        said(3, "")
    );
    assert_eq!(on("", &format!("{fields}<data>k</data>")), said(3, ""));
    assert_eq!(
        on(r#" parent="K.x""#, fields),
        said(1, ", which has a parent=")
    );
    assert_eq!(
        on(
            "",
            &format!(r#"{fields}<gen name="n" type="number" value="1..9"/>"#)
        ),
        said(1, ", whose field \"n\" is not a text list")
    );
    // A counter never repeats, so there is nothing to hold.
    for counter in [
        r#"<gen type="increment"/>"#,
        r#"<data>u</data><gen type="decrement"/>"#,
    ] {
        assert_eq!(on("", counter).0, 2, "{counter}");
    }

    let reference =
        |name: &str| format!(r#"<sequence name="{name}"><gen type="pool" value="P"/></sequence>"#);
    let group = |tag: &str| {
        choice(&format!(
            r#"<pool name="P" count="3"><sequence name="n"><gen type="increment"/></sequence></pool><{tag}>{}{}</{tag}>"#,
            reference("A"),
            reference("B")
        ))
    };
    let why = "a <uniq> group over \"A\", which takes members of a pool";
    assert_eq!(group("uniq"), (1, why.to_string()));
    assert_eq!(group("distinct").0, 2);
}
