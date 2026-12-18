//! Which engine a config gets — the decision that is part of the contract.
//!
//! Worth its own file because getting it wrong is invisible. The three engines
//! draw in different orders, so a config sent to the wrong one renders every row
//! plausibly and every row differently from the reference. There is no crash to
//! notice and no column that looks odd.

use tdcv2::engine::router;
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

    // A child of a text parent streams; a child of anything else cannot, since
    // the set of parent values is not known in advance.
    let text_parent = concat!(
        r#"<sequence name="G"><gen type="text" value="M,W"/></sequence>"#,
        r#"<sequence name="N" parent="G.M"><gen type="text" value="a,b"/></sequence>"#
    );
    assert_eq!(engine_for("", text_parent), 2);

    let number_parent = concat!(
        r#"<sequence name="G"><gen type="number" value="1..9"/></sequence>"#,
        r#"<sequence name="N" parent="G.5"><gen type="text" value="a,b"/></sequence>"#
    );
    assert_eq!(engine_for("", number_parent), 3);

    // A parent with no value asks for the rows where the parent produced anything, which
    // needs its whole column: engine 1, decided here as the reference decides it, rather
    // than found out when the streaming build refuses.
    let bare_parent = concat!(
        r#"<sequence name="G"><gen type="number" value="1..9"/></sequence>"#,
        r#"<sequence name="N" parent="G"><gen type="text" value="a,b"/></sequence>"#
    );
    assert_eq!(engine_for("", bare_parent), 1);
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

/// A share inside an `if=` branch is a quota over the rows the branch takes (#74). A branch
/// keyed on ONE value of a plain list is the subset `parent="G.M"` names and streams, as a
/// single-key `<case>` does; any other branch with a share needs its rows counted in row
/// order, which only the in-memory engine can do.
mod a_share_inside_an_if_branch {
    use super::engine_for;

    const G: &str =
        r#"<sequence name="G"><gen type="text" value="M,F" percent="50,50"/></sequence>"#;
    const SHARE: &str = r#"type="text" value="x,y" percent="20,80""#;
    const DRAWN: &str = r#"<gen type="number" value="1..1000"/>"#;

    #[test]
    fn keyed_on_one_value_of_a_plain_list_streams() {
        let body = format!(r#"{G}<sequence name="D"><gen {SHARE} if="G == 'M'"/></sequence>"#);
        assert_eq!(engine_for("", &body), 2);
    }

    #[test]
    fn the_spellings_the_docs_use_stream() {
        for cond in ["G.M", "G == M", "G != 'F'", "'M' === G"] {
            let body = format!(r#"{G}<sequence name="D"><gen {SHARE} if="{cond}"/></sequence>"#);
            assert_eq!(engine_for("", &body), 2, "{cond}");
        }
    }

    #[test]
    fn a_second_column_or_a_function_in_the_condition_goes_to_memory() {
        for cond in ["G == 'M' && H == 'M'", "abs(G) == 1", "G == H"] {
            let body = format!(
                r#"{G}<sequence name="H"><gen type="text" value="M,F"/></sequence><sequence name="D"><gen {SHARE} if="{cond}"/></sequence>"#
            );
            assert_eq!(engine_for("", &body), 1, "{cond}");
        }
    }

    #[test]
    fn a_later_branch_keyed_on_one_value_of_the_same_list_streams() {
        let body = format!(
            r#"{G}<sequence name="D"><gen type="text" value="m" if="G == 'M'"/><gen {SHARE} if="G === 'F'"/></sequence>"#
        );
        assert_eq!(engine_for("", &body), 2);
    }

    #[test]
    fn any_other_condition_goes_to_memory() {
        let both =
            format!(r#"{G}<sequence name="D"><gen {SHARE} if="G == 'M' || G == 'F'"/></sequence>"#);
        assert_eq!(engine_for("", &both), 1);
        let drawn = format!(
            r#"<sequence name="A">{DRAWN}</sequence><sequence name="D"><gen {SHARE} if="A > 5"/></sequence>"#
        );
        assert_eq!(engine_for("", &drawn), 1);
    }

    /// `X % 0` fails when asked about a value; the rows report it, the router must not.
    #[test]
    fn a_condition_that_fails_on_a_value_goes_to_memory_not_a_crash() {
        let body = format!(
            r#"<sequence name="X"><gen type="text" value="1,2"/></sequence><sequence name="D"><gen {SHARE} if="X % 0 == 1"/></sequence>"#
        );
        assert_eq!(engine_for("", &body), 1);
    }

    #[test]
    fn the_fallback_branch_goes_to_memory() {
        let body = format!(
            r#"{G}<sequence name="D"><gen type="text" value="m" if="G == 'M'"/><gen {SHARE}/></sequence>"#
        );
        assert_eq!(engine_for("", &body), 1);
    }

    #[test]
    fn a_branch_with_no_share_streams_whatever_its_condition() {
        let body = format!(
            r#"<sequence name="A">{DRAWN}</sequence><sequence name="D"><gen type="text" value="x,y" if="A > 5"/></sequence>"#
        );
        assert_eq!(engine_for("", &body), 2);
    }
}
