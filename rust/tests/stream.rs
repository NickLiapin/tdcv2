//! The streaming engine's own properties, beyond matching the reference.
//!
//! `engines.json` already pins every byte against the reference. What is checked
//! here is what the engine is FOR: a row that depends only on its own index, an
//! exact share that survives being answered one row at a time, and a uniqueness
//! that comes from arithmetic rather than from remembering.

mod common;

use tdcv2::engine;
use tdcv2::model::Config;
use tdcv2::parser::{self, config_builder};

fn config(body: &str, count: i32, seed: &str) -> Config {
    let text = format!(
        "<tdc><env count=\"{count}\" seed=\"{seed}\" local=\"en\">{body}</env>\
         <block><line><data>{}</data></line></block></tdc>",
        "${{V}}"
    );
    let parsed = parser::parse(&text);
    assert!(parsed.ok(), "did not parse: {text}");
    config_builder::build(&parsed.tree, None).expect("builds")
}

fn lines(config: &Config) -> Vec<String> {
    engine::render(config, 0)
        .unwrap_or_else(|e| panic!("{e}"))
        .lines()
        .map(str::to_string)
        .collect()
}

#[test]
fn a_config_with_no_mode_streams_rather_than_going_to_memory() {
    // Which engine a config gets is part of the contract. It is no longer visible in the
    // output — every engine derives a cell from (seed, column, row), so all three agree — and
    // that agreement is asserted here alongside the routing, because a router that quietly
    // sent this to memory would scale differently while looking identical.
    let body = r#"<sequence name="V"><gen type="number" value="10..99"/></sequence>"#;
    let streamed = lines(&config(body, 6, "route"));
    let in_memory = lines(&config(body, 6, "route").with_engine("1"));
    assert_eq!(streamed, in_memory, "the engines must agree from one seed");
    assert_eq!(
        engine::router::resolve(&config(body, 6, "route"), None),
        Ok(2)
    );
}

#[test]
fn a_row_is_a_function_of_its_own_index() {
    // The property the whole engine rests on. Rendering ten rows and rendering
    // four must agree on the four they share — with a per-row draw taken in
    // order, they would not.
    let body = r#"<sequence name="V"><gen type="number" value="1000..9999"/></sequence>"#;
    let ten = lines(&config(body, 10, "seek"));
    let four = lines(&config(body, 4, "seek"));
    assert_eq!(
        &ten[..4],
        &four[..],
        "row 3 changed when the run got longer"
    );
}

#[test]
fn a_row_asked_in_the_middle_of_a_renewed_group_reads_the_table_its_group_began_with() {
    // A `renew=` group's table is the one drawn for the row the group started on. A row asked
    // out of order — the first row a split run's worker reaches, or a seek — has no previous
    // row to carry the group from, so it walks back to that row. Every engine reads forward and
    // this build runs `--jobs` on one thread, so no shared case asks a row like that: here a
    // fresh engine is asked each probe row FIRST and must give what the in-memory run gives.
    // The groups run over rows 1–8, 9–18 and 19–20.
    let events = "restock,sale,sale,sale,sale,sale,sale,sale,restock,sale,sale,sale,sale,sale,\
                  sale,sale,sale,sale,restock,sale";
    let text = format!(
        "<tdc><env count=\"20\" seed=\"shop\" local=\"en\"><sequence name=\"Event\">\
         <gen type=\"text\" value=\"{events}\" order=\"sequential\"/></sequence>\
         <sequence name=\"Batch\"><gen type=\"number\" value=\"1..3\"/></sequence>\
         <pool name=\"Shelf\" renew=\"Event == 'restock'\" count=\"Batch\"><sequence name=\"sku\" \
         uniq=\"true\"><gen type=\"regex\" value=\"SKU-[0-9]{{3}}\"/></sequence></pool>\
         <sequence name=\"Sold\"><gen type=\"pool\" value=\"Shelf\"/></sequence></env>\
         <block><line><data>x</data></line></block></tdc>"
    );
    let parsed = parser::parse(&text);
    assert!(parsed.ok(), "did not parse: {text}");
    let config = config_builder::build(&parsed.tree, None).expect("builds");
    let packs = tdcv2::packs::DataPacks::discover().expect("the repository's packs");
    let whole = engine::memory::run_in(&config, &packs, 0, None).expect("the in-memory run");
    for row in [5usize, 10, 12, 15, 19] {
        let seeking = engine::stream::StreamEngine::build(&config, &packs, 0, None)
            .expect("the streaming engine");
        for column in ["Shelf.sku", "Shelf._length", "Sold.sku", "Shelf._renewed"] {
            let want = engine::RowSource::value(&whole, column, row).map(str::to_string);
            let got = seeking.cell(column, row).expect("a cell");
            assert_eq!(got, want, "{column} on row {}, asked first", row + 1);
        }
    }
}

#[test]
fn a_list_asked_for_in_the_middle_of_the_file_is_cut_as_the_whole_run_cuts_it() {
    // Which gen joined a cell is worked out for the row alone: from the branch it took, from the
    // draw a `<distinct>` made again, from the member its reference took. A fresh engine is asked
    // each row FIRST, as a split run's worker or a seek asks it.
    let lists = r#"type="text" value="a,b,c" repeat="1..2""#;
    let choice = |name: &str| {
        format!(
            "<mix name=\"{name}\" percent=\"50,50\"><case><gen {lists} separator=\";\"/></case>\
             <case><gen {lists} separator=\"|\"/></case></mix>"
        )
    };
    let text = format!(
        "<tdc><env count=\"60\" seed=\"cut\" local=\"en\">\
         <sequence name=\"G\"><gen type=\"text\" value=\"x,y,z\"/></sequence>\
         <pool name=\"P\" count=\"3\"><sequence name=\"tags\"><gen {lists}/></sequence></pool>\
         <sequence name=\"R\" parent=\"G.x\"><gen type=\"pool\" value=\"P\"/></sequence>\
         <sequence name=\"B\"><gen if=\"G == 'x'\" {lists} separator=\"/\"/>\
         <gen type=\"text\" value=\"one\"/></sequence>\
         <distinct>{}{}</distinct></env><block><line><data>x</data></line></block></tdc>",
        choice("D1"),
        choice("D2")
    );
    let parsed = parser::parse(&text);
    assert!(parsed.ok(), "did not parse: {text}");
    let config = config_builder::build(&parsed.tree, None).expect("builds");
    let packs = tdcv2::packs::DataPacks::discover().expect("the repository's packs");
    let whole = engine::memory::run_in(&config, &packs, 0, None).expect("the in-memory run");
    for row in [3usize, 17, 31, 59] {
        let seeking = engine::stream::StreamEngine::build(&config, &packs, 0, None)
            .expect("the streaming engine");
        for column in ["R.tags", "B", "D1", "D2"] {
            let want = engine::RowSource::items(&whole, column, row);
            assert!(want.is_some(), "{column} holds lists");
            let got = seeking.members(column, row).expect("the elements");
            assert_eq!(got, want, "{column} on row {}, asked first", row + 1);
        }
        assert_eq!(seeking.members("G", row), Ok(None), "G holds none");
    }
}

#[test]
fn an_exact_share_survives_being_answered_one_row_at_a_time() {
    // 1000 rows at 70/20/10, and the counts are exact — not "about". This is the
    // reason percent= goes through a permuted quota rather than a per-row draw,
    // which would give roughly the right proportions and never the right ones.
    let values = lines(&config(
        r#"<sequence name="V"><gen type="text" value="RU,US,DE" percent="70,20,10"/></sequence>"#,
        1000,
        "quota",
    ));
    let count = |wanted: &str| values.iter().filter(|v| *v == wanted).count();
    assert_eq!(count("RU"), 700);
    assert_eq!(count("US"), 200);
    assert_eq!(count("DE"), 100);
}

#[test]
fn a_child_sequence_covers_exactly_the_rows_its_parent_gave_it() {
    // A child's own draws are numbered within the parent's subset, so the values
    // it produces cannot depend on how many rows the parent happened to give it.
    let text = "<tdc><env count=\"200\" seed=\"kids\" local=\"en\">\
        <sequence name=\"G\"><gen type=\"text\" value=\"Male,Female\" percent=\"75,25\"/></sequence>\
        <sequence name=\"T\" parent=\"G.Female\"><gen type=\"text\" value=\"Ms\"/></sequence>\
        </env><block><line><data>${{G}}|${{T}}</data></line></block></tdc>";
    let parsed = parser::parse(text);
    assert!(parsed.ok());
    let config = config_builder::build(&parsed.tree, None).expect("builds");
    let out = engine::render(&config, 0).expect("renders");

    let mut titled = 0;
    for line in out.lines() {
        let (gender, title) = line.split_once('|').expect("both columns");
        if gender == "Female" {
            assert_eq!(title, "Ms", "{line}");
            titled += 1;
        } else {
            assert_eq!(title, "", "{line}");
        }
    }
    assert_eq!(titled, 50, "25% of 200");
}

#[test]
fn uniqueness_comes_from_arithmetic_rather_than_from_remembering() {
    // The fields are the digits of one mixed-radix number and the permutation is
    // a bijection, so two rows would have to share an index to collide. Nothing
    // is remembered, which is what lets the millionth row cost what the first
    // one did.
    let text = "<tdc><env count=\"12\" seed=\"radix\" local=\"en\">\
        <sequence name=\"P\" uniq=\"true\">\
          <gen name=\"a\" type=\"text\" value=\"1,2,3,4\"/>\
          <gen name=\"b\" type=\"text\" value=\"x,y,z\"/>\
        </sequence></env>\
        <block><line><data>${{P.a}}${{P.b}}</data></line></block></tdc>";
    let parsed = parser::parse(text);
    assert!(parsed.ok(), "{:?}", parsed.problems);
    let config = config_builder::build(&parsed.tree, None).expect("builds");
    let out = engine::render(&config, 0).expect("renders");

    let mut seen: Vec<&str> = out.lines().collect();
    assert_eq!(seen.len(), 12);
    seen.sort_unstable();
    seen.dedup();
    assert_eq!(seen.len(), 12, "every one of the 4×3 combinations, once");
}

#[test]
fn a_uniq_asking_for_more_rows_than_combinations_says_so() {
    // Twelve combinations, thirteen rows. Refusing beats emitting a duplicate
    // under a uniq= that promised there would not be one. The router sends every uniq to the
    // exact engine, so this is that engine's refusal.
    let text = "<tdc><env count=\"13\" seed=\"radix\" local=\"en\">\
        <sequence name=\"P\" uniq=\"true\">\
          <gen name=\"a\" type=\"text\" value=\"1,2,3,4\"/>\
          <gen name=\"b\" type=\"text\" value=\"x,y,z\"/>\
        </sequence></env>\
        <block><line><data>${{P.a}}${{P.b}}</data></line></block></tdc>";
    let parsed = parser::parse(text);
    let config = config_builder::build(&parsed.tree, None).expect("builds");
    let message = engine::render(&config, 0)
        .expect_err("13 rows cannot be unique over 12 combinations")
        .message()
        .to_string();
    assert!(message.contains("at most 12 distinct rows"), "{message}");
}

#[test]
fn a_pack_whose_quota_spans_the_column_is_planned_here_rather_than_refused() {
    // `hu.person.male.fullName` draws two weighted lists, each an exact quota over
    // the run. This used to be a refusal, and for a real reason: asked for one row
    // at a time, a quota over a column of one goes wholly to the largest share, and
    // eight Hungarian names came out `Nagy László` eight times.
    //
    // It is not a refusal any more, because the cause is gone: the body's own
    // sequences are built here at the COLUMN's count, so the share is apportioned
    // over the column and each row mapped into it. What the refusal protected
    // against is checked directly — the names, and that this engine agrees with
    // the one that never had the problem.
    let weighted = pack_config("hu", "hu.person.male.fullName").with_engine("2");
    let streamed = engine::render(&weighted, 0).expect("a whole-column pack is planned here");
    let names: std::collections::BTreeSet<String> = streamed.lines().map(str::to_string).collect();
    assert!(names.len() > 1, "hu streamed one repeated name: {names:?}");

    let in_memory = engine::render(
        &pack_config("hu", "hu.person.male.fullName").with_engine("1"),
        0,
    )
    .expect("the in-memory engine builds it");
    assert_eq!(
        streamed, in_memory,
        "the two engines disagree on a weighted pack"
    );

    // The counter-case, and the reason this is not simply refused for every pack
    // generator: German name lists carry no weights, so the identical pack shape
    // streams — and must keep doing so, or it loses the streaming engines for a
    // quota it does not have.
    let plain = pack_config("de", "de.person.male.fullName").with_engine("2");
    let rows: std::collections::BTreeSet<String> = engine::render(&plain, 0)
        .expect("an unweighted pack streams")
        .lines()
        .map(str::to_string)
        .collect();
    assert!(rows.len() > 1, "de streamed one repeated name: {rows:?}");
}

fn pack_config(locale: &str, address: &str) -> Config {
    let text = format!(
        "<tdc><env count=\"8\" seed=\"probe\" local=\"{locale}\">\
         <sequence name=\"V\"><gen type=\"template\" value=\"{address}\"/></sequence></env>\
         <block><line><data>${{{{V}}}}</data></line></block></tdc>"
    );
    let parsed = parser::parse(&text);
    assert!(parsed.ok(), "did not parse: {text}");
    config_builder::build(&parsed.tree, None).expect("builds")
}

/// Writing a run to a file must not go through a copy of the whole output.
///
/// The `-o` path used to ask the facade for the text and hand the bytes to the
/// filesystem, which meant the "streaming" engine held the entire run: measured
/// at two million rows it wanted a gigabyte to produce a hundred and fifty
/// megabytes, while C# held fifty megabytes flat. It now renders into the file a
/// row at a time.
///
/// The property that matters is memory, and a test cannot read its own resident
/// set honestly — so what is pinned here is the thing that would actually break
/// if someone rewrote the streaming writer: its bytes, against the ordinary path
/// that was always right.
mod streaming_write {
    fn source_for(count: i32) -> String {
        format!(
            "<tdc><env count=\"{count}\" seed=\"sw\" local=\"en\" engine=\"2\">\
             <sequence name=\"N\"><gen type=\"number\" value=\"1..999\"/></sequence>\
             <sequence name=\"T\"><gen type=\"text\" value=\"a,b,c\" percent=\"50,30,20\"/></sequence>\
             </env><block><line><data>{}</data></line></block></tdc>",
            "${{_count}},${{N}},${{T}}"
        )
    }

    fn plan_for(count: i32) -> tdcv2::Plan {
        tdcv2::Tdc::plan(tdcv2::Options {
            config_string: Some(source_for(count)),
            ..Default::default()
        })
        .expect("a valid config")
    }

    #[test]
    fn the_file_holds_exactly_what_the_ordinary_path_produces() {
        // Enough rows that a buffered writer flushes more than once, so a bug in
        // the flushing shows up as a truncated tail rather than passing by luck.
        let plan = plan_for(20_000);
        let expected = tdcv2::Tdc::from_string(&source_for(20_000))
            .expect("the run")
            .text();

        let target = std::env::temp_dir().join("tdcv2-streaming-write.csv");
        assert!(
            plan.write_streaming(&target).expect("the write"),
            "the streaming engine with a plain target must take the streaming path"
        );
        let written = std::fs::read_to_string(&target).expect("the file");
        let _ = std::fs::remove_file(&target);

        assert_eq!(written, expected, "the streamed file differs from the text");
    }

    fn plan_on(engine: u8, count: i32) -> tdcv2::Plan {
        tdcv2::Tdc::plan(tdcv2::Options {
            config_string: Some(source_for(count)),
            engine: Some(engine),
            ..Default::default()
        })
        .expect("a valid config")
    }

    /// stdout used to be the one destination that still built the whole run
    /// first: a million rows piped to gzip cost a gigabyte. It now takes the
    /// same row-at-a-time path as a file, on both streaming engines.
    #[test]
    fn stdout_holds_exactly_what_the_ordinary_path_produces() {
        let expected = tdcv2::Tdc::from_string(&source_for(20_000))
            .expect("the run")
            .text();
        for engine in [2, 3] {
            let mut out: Vec<u8> = Vec::new();
            let streamed = plan_on(engine, 20_000)
                .write_streaming_to(&mut out)
                .expect("the writer")
                .expect("the run");
            assert!(streamed, "engine {engine} must take the streaming path");
            assert_eq!(
                String::from_utf8(out).expect("UTF-8"),
                expected,
                "engine {engine}: the streamed stdout differs from the text"
            );
        }
    }

    /// Engine 3 held the whole run on the way to a file, too: it declined the
    /// streaming path outright, as if exact uniq needed the output in memory.
    /// It needs the uniq columns' repairs, which it keeps either way.
    #[test]
    fn engine_three_streams_to_a_file() {
        let expected = tdcv2::Tdc::from_string(&source_for(5_000))
            .expect("the run")
            .text();
        let target = std::env::temp_dir().join("tdcv2-streaming-write-e3.csv");
        assert!(plan_on(3, 5_000)
            .write_streaming(&target)
            .expect("the write"));
        let written = std::fs::read_to_string(&target).expect("the file");
        let _ = std::fs::remove_file(&target);
        assert_eq!(written, expected, "engine 3's streamed file differs");
    }

    /// stdout cannot take a row back, so what reaches it is whole records only.
    /// Row 3 writes its line and then fails in its `<after_block>`; without a
    /// buffer per row, that line went out ahead of the error, half a record.
    #[test]
    fn a_failing_row_leaves_only_the_whole_rows_before_it() {
        let source = "<tdc><env count=\"5\" seed=\"dates\" local=\"en\">\
             <sequence name=\"D\"><gen type=\"date\" from=\"9999-12-27\" step=\"1d\" \
             order=\"sequential\" format=\"YYYY-MM-DD\"/></sequence>\
             <sequence name=\"Due\"><gen type=\"date\" of=\"D\" plus=\"3d\" \
             format=\"YYYY-MM-DD\"/></sequence>\
             <after_block><line><data>due ${{Due}}</data></line></after_block></env>\
             <block><line><data>${{D}}</data></line></block></tdc>";
        for engine in [2, 3] {
            let plan = tdcv2::Tdc::plan(tdcv2::Options {
                config_string: Some(source.to_string()),
                engine: Some(engine),
                ..Default::default()
            })
            .expect("a valid config");
            let mut out: Vec<u8> = Vec::new();
            let failed = plan
                .write_streaming_to(&mut out)
                .expect("the writer")
                .expect_err("row 3 leaves the calendar");
            assert!(failed.to_string().contains("on row 3"), "{failed}");
            assert_eq!(
                String::from_utf8(out).expect("UTF-8"),
                "9999-12-27\ndue 9999-12-30\n9999-12-28\ndue 9999-12-31\n",
                "engine {engine}"
            );
        }
    }

    #[test]
    fn parquet_declines_the_streaming_path() {
        // Parquet writes a footer describing the whole table, so it cannot be
        // finished without having seen all of it. Declining is how the caller
        // knows to take the ordinary route.
        let target = std::env::temp_dir().join("tdcv2-streaming-write.parquet");
        assert!(!plan_for(10).write_streaming(&target).expect("the check"));
        assert!(!target.exists(), "declining must not leave a file behind");
    }
}

/// A share inside an `if=` branch is a quota over THE ROWS THAT BRANCH TAKES (#74).
///
/// Every branch used to be dealt over the whole run, and the condition only picked which rows
/// kept their value, so the share came out near the asked one, never on it. One seed proves
/// nothing — the old behaviour landed on the right count by luck now and then — so each test
/// sweeps seeds and asks for the same count every time.
mod a_share_inside_an_if_branch {
    use tdcv2::engine;
    use tdcv2::parser::{self, config_builder};

    fn rows_of(text: &str, engine: &str) -> Vec<String> {
        let parsed = parser::parse(text);
        assert!(parsed.ok(), "did not parse: {text}");
        let config = config_builder::build(&parsed.tree, None)
            .expect("builds")
            .with_engine(engine);
        engine::render(&config, 0)
            .unwrap_or_else(|e| panic!("{e}"))
            .lines()
            .map(str::to_string)
            .collect()
    }

    /// 200 rows, a hundred of them Male, `body` declared after G.
    fn config(seed: usize, body: &str) -> String {
        format!(
            "<tdc><env count=\"200\" seed=\"s{seed}\" local=\"en\">\
             <sequence name=\"G\"><gen type=\"text\" value=\"Male,Female\" percent=\"50,50\"/></sequence>\
             {body}</env><block><line><data>${{{{G}}}},${{{{D}}}}</data></line></block></tdc>"
        )
    }

    fn count(rows: &[String], value: &str) -> usize {
        rows.iter().filter(|r| *r == value).count()
    }

    #[test]
    fn keyed_on_one_value_it_is_exact_and_both_engines_agree() {
        for cond in ["G == 'Male'", "G.Male", "G == Male", "G != 'Female'"] {
            let body = format!(
                "<sequence name=\"D\"><gen type=\"text\" value=\"SPECIAL,ordinary\" \
                 percent=\"20,80\" if=\"{cond}\"/><gen type=\"text\" value=\"other\" \
                 if=\"G == 'Female'\"/></sequence>"
            );
            for seed in 0..8 {
                let memory = rows_of(&config(seed, &body), "1");
                assert_eq!(
                    memory,
                    rows_of(&config(seed, &body), "2"),
                    "{cond}, seed {seed}"
                );
                assert_eq!(count(&memory, "Male,SPECIAL"), 20, "{cond}, seed {seed}");
            }
        }
    }

    #[test]
    fn a_later_branch_is_dealt_over_its_own_value() {
        let body = "<sequence name=\"D\"><gen type=\"text\" value=\"m\" if=\"G == 'Male'\"/>\
                    <gen type=\"text\" value=\"RARE,usual\" percent=\"10,90\" \
                    if=\"G === 'Female'\"/></sequence>";
        for seed in 0..8 {
            let memory = rows_of(&config(seed, body), "1");
            assert_eq!(memory, rows_of(&config(seed, body), "2"), "seed {seed}");
            assert_eq!(count(&memory, "Female,RARE"), 10, "seed {seed}");
        }
    }

    #[test]
    fn the_branch_with_no_condition_is_dealt_over_the_rows_left_to_it() {
        let body = "<sequence name=\"D\"><gen type=\"text\" value=\"m\" if=\"G == 'Male'\"/>\
                    <gen type=\"text\" value=\"RARE,usual\" percent=\"10,90\"/></sequence>";
        for seed in 0..8 {
            let memory = rows_of(&config(seed, body), "1");
            assert_eq!(memory, rows_of(&config(seed, body), "2"), "seed {seed}");
            assert_eq!(count(&memory, "Female,RARE"), 10, "seed {seed}");
        }
    }

    #[test]
    fn a_weighted_choice_is_a_quota_over_the_branch() {
        let body = "<sequence name=\"D\"><gen type=\"advanced_regex\" \
                    value=\"(?%{70:RU;20:US;10:DE})\" if=\"G == 'Male'\"/></sequence>";
        for seed in 0..8 {
            let memory = rows_of(&config(seed, body), "1");
            assert_eq!(count(&memory, "Male,RU"), 70, "seed {seed}");
            assert_eq!(count(&memory, "Male,US"), 20, "seed {seed}");
            assert_eq!(count(&memory, "Male,DE"), 10, "seed {seed}");
        }
    }
}

/// A branch keyed on a compound's field (`P.g`).
///
/// 200 rows: P.g is M on exactly 100, and the branch deals a,b,c,d over those hundred, 25 each.
mod a_branch_keyed_on_a_compounds_field {
    use tdcv2::engine;
    use tdcv2::parser::{self, config_builder};

    const P: &str = "<sequence name=\"P\"><gen name=\"g\" type=\"text\" value=\"M,F\"/>\
                     <gen name=\"h\" type=\"number\" value=\"1..9\"/></sequence>";

    fn rows_of(text: &str, engine: &str) -> Vec<String> {
        let parsed = parser::parse(text);
        assert!(parsed.ok(), "did not parse: {text}");
        let config = config_builder::build(&parsed.tree, None)
            .expect("builds")
            .with_engine(engine);
        engine::render(&config, 0)
            .unwrap_or_else(|e| panic!("{e}"))
            .lines()
            .map(str::to_string)
            .collect()
    }

    /// 200 rows, `body` declared after P, each row `${{<field>}} ${{D}}`.
    fn config(seed: usize, body: &str, field: &str) -> String {
        format!(
            "<tdc><env count=\"200\" seed=\"s{seed}\" local=\"en\">{P}{body}</env>\
             <block><line><data>${{{{{field}}}}} ${{{{D}}}}</data></line></block></tdc>"
        )
    }

    fn count(rows: &[String], value: &str) -> usize {
        rows.iter().filter(|r| *r == value).count()
    }

    #[test]
    fn an_if_branch_and_a_single_key_case_are_exact_and_the_same_on_both_engines() {
        for body in [
            "<sequence name=\"D\"><gen type=\"text\" value=\"a,b,c,d\" if=\"P.g == 'M'\"/></sequence>",
            "<switch name=\"D\" on=\"P.g\"><case is=\"M\"><gen type=\"text\" value=\"a,b,c,d\"/>\
             </case></switch>",
        ] {
            for seed in 0..5 {
                let text = config(seed, body, "P.g");
                let memory = rows_of(&text, "1");
                assert_eq!(memory, rows_of(&text, "2"), "{body}, seed {seed}");
                for v in ["a", "b", "c", "d"] {
                    assert_eq!(
                        count(&memory, &format!("M {v}")),
                        25,
                        "{body}, seed {seed}"
                    );
                }
            }
        }
    }

    #[test]
    fn a_branch_follows_the_field_distinct_rearranged_not_the_one_it_was_dealt() {
        // After <distinct> the field's deck no longer says which row holds which value.
        let body = "<sequence name=\"Q\"><distinct><gen name=\"g\" type=\"text\" value=\"X,Y\"/>\
                    <gen name=\"h\" type=\"text\" value=\"X,Y\"/></distinct></sequence>\
                    <switch name=\"D\" on=\"Q.g\"><case is=\"X\">\
                    <gen type=\"text\" value=\"a,b,c,d\"/></case></switch>";
        for seed in 0..5 {
            let text = config(seed, body, "Q.g");
            assert_eq!(rows_of(&text, "1"), rows_of(&text, "2"), "seed {seed}");
        }
    }
}

/// A cell that cannot be made is a refusal for whoever reads it. Read as a blank one it lets an
/// assertion hold over data that does not exist, and a pool filter pick members by it.
#[test]
fn a_reader_of_a_cell_that_cannot_be_made_is_told_why() {
    let render = |body: &str, printed: &str| {
        let text = format!(
            "<tdc><env count=\"6\" seed=\"s1\" local=\"en\">\
             <sequence name=\"S\"><gen type=\"text\" value=\"x,y\"/></sequence>\
             <pool name=\"P\" count=\"2\"><sequence name=\"k\"><gen type=\"text\" value=\"x\"/></sequence>\
             <sequence name=\"n\"><gen type=\"number\" value=\"1..5\"/></sequence>\
             <sequence name=\"t\"><gen type=\"text\" value=\"1,2\" repeat=\"2\"/></sequence></pool>\
             <sequence name=\"R\"><gen type=\"pool\" value=\"P\" filter=\"k == S\"/></sequence>\
             {body}</env><block><line><data>{printed}</data></line></block></tdc>"
        );
        let parsed = parser::parse(&text);
        assert!(parsed.ok(), "did not parse: {text}");
        let config = config_builder::build(&parsed.tree, None).expect("builds");
        engine::render(&config.with_engine("2"), 0)
    };
    // `R` has no member to take on a row whose S is "y", and nothing prints it.
    let cases = [
        (r#"<assert each="R.n != 9" says="m"/>"#, "${{S}}"),
        (r#"<assert each="count(R.t) != 9" says="m"/>"#, "${{S}}"),
        (r#"<assert that="count(R.t) != 9" says="m"/>"#, "${{S}}"),
        (
            r#"<sequence name="Q"><gen type="pool" value="P" filter="R.k != n"/></sequence>"#,
            "${{Q.n}}",
        ),
        (
            r#"<sequence name="Q"><gen type="pool" value="P" filter="count(R.t) != n"/></sequence>"#,
            "${{Q.n}}",
        ),
        (
            r#"<sequence name="C"><compute><result><concat><str v="a"/><field name="R.k"/></concat></result></compute></sequence>"#,
            "${{C}}",
        ),
        (
            r#"<sequence name="F"><gen type="text" value="h,i" missing="0.8" missing_when="R.n > 0"/></sequence><assert that="F != 'q'" says="m"/>"#,
            "${{S}}",
        ),
        (
            r#"<sequence name="F"><gen type="number" distribution="normal" mean="R.n" sd="1"/></sequence><assert each="F != 'q'" says="m"/>"#,
            "${{S}}",
        ),
    ];
    for (body, printed) in cases {
        let refused = render(body, printed).expect_err(body);
        assert!(
            refused.message().contains("no member satisfies filter="),
            "{body}: {}",
            refused.message()
        );
    }
}
