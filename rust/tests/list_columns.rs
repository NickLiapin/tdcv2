//! Lists and compound `uniq=` where the shared cases do not reach.
//!
//! What a list prints and what the list functions answer over it is in `cases/list-columns.json`.
//! Here are the parts beside it, with the bytes the reference prints for them: which sequences
//! `each=` walks and how it numbers their elements, a list joined with nothing, and what a
//! compound that has to be drawn again keeps.

mod common;

use tdcv2::tdc::{Options, Tdc};

fn render(env: &str, block: &str, count: u32, seed: &str, engine: u8) -> String {
    let config = format!(
        "<tdc><env count=\"{count}\" seed=\"{seed}\" local=\"en\">{env}</env>\
         <block>{block}</block></tdc>"
    );
    Tdc::new(Options {
        config_string: Some(config.clone()),
        engine: Some(engine),
        ..Options::default()
    })
    .unwrap_or_else(|e| panic!("engine {engine}: {e}: {config}"))
    .text()
}

/// A branch that repeats makes the sequence a list, cut by that branch's own separator. Its lane of
/// `_item_id` keys fits the longest branch, so the keys of two lists never meet.
#[test]
fn a_list_made_by_one_branch_is_walked_element_by_element() {
    let env = concat!(
        r#"<sequence name="Tier"><gen type="text" value="gold,plain" order="sequential"/></sequence>"#,
        r#"<sequence name="Tag"><gen type="text" value="a,b,c" repeat="1..2"/></sequence>"#,
        r#"<sequence name="Order"><gen if="Tier == gold" type="number" value="10..99" repeat="3" separator=";"/>"#,
        r#"<gen type="number" value="1..9"/></sequence>"#
    );
    let block = concat!(
        r#"<line each="Tag"><data>tag ${{_count}} ${{Tag}} ${{_item_id}}</data></line>"#,
        r#"<line each="Order"><data>order ${{_count}} ${{Order}} ${{_item_id}} ${{Order._last}}</data></line>"#
    );
    let want = [
        "tag 1 b 1",
        "tag 1 c 2",
        "order 1 92 3 false",
        "order 1 68 4 false",
        "order 1 45 5 true",
        "tag 2 b 6",
        "tag 2 a 7",
        "order 2 5 8 true",
        "tag 3 c 11",
        "order 3 83 13 false",
        "order 3 16 14 false",
        "order 3 49 15 true",
        "tag 4 b 16",
        "order 4 1 18 true",
    ];
    for engine in [1, 2] {
        let text = render(env, block, 4, "branches", engine);
        assert_eq!(text.lines().collect::<Vec<_>>(), want, "engine {engine}");
    }
}

/// With `separator=""` no seam is left, so the elements are the characters.
#[test]
fn a_list_joined_with_nothing_is_its_characters() {
    let env = concat!(
        r#"<sequence name="Code"><gen type="text" value="a,b,c" repeat="2..3" separator=""/></sequence>"#,
        r#"<sequence name="N"><gen type="formula" expr="count(Code)"/></sequence>"#
    );
    let block = r#"<line each="Code"><data>${{_count}} ${{Code}} ${{N}} ${{_item}}</data></line>"#;
    let want = [
        "1 a 3 1", "1 b 3 2", "1 b 3 3", "2 c 2 1", "2 b 2 2", "3 a 3 1", "3 c 3 2", "3 c 3 3",
    ];
    for engine in [1, 2] {
        let text = render(env, block, 3, "joined", engine);
        assert_eq!(text.lines().collect::<Vec<_>>(), want, "engine {engine}");
    }
}

/// A compound `uniq=` whose first draw cannot be arranged draws again, and its lists are dealt
/// over the whole run on that draw too: four of each value here, never five of one and three of
/// another. Dealt in windows, a redraw can be as uneven as the draw it replaces, and this run was
/// refused.
#[test]
fn a_uniq_that_draws_again_keeps_its_lists_even_over_the_run() {
    let env = concat!(
        r#"<sequence name="U" uniq="true"><gen name="f" type="text" value="1,2,3,4,5"/>"#,
        r#"<gen name="g" type="number" value="1..5"/></sequence>"#
    );
    let text = render(
        env,
        "<line><data>${{U.f}}${{U.g}}</data></line>",
        20,
        "c",
        1,
    );
    assert_eq!(
        text.lines().collect::<Vec<_>>().join(" "),
        "45 25 43 55 23 35 21 15 41 14 33 24 53 13 32 51 44 12 54 31"
    );
}

/// A field drawn again still reads the column its distribution names.
#[test]
fn a_uniq_that_draws_again_reads_the_column_a_parameter_names() {
    let env = concat!(
        r#"<sequence name="M"><gen type="text" value="2,3"/></sequence>"#,
        r#"<sequence name="C" uniq="true">"#,
        r#"<gen name="a" type="number" distribution="normal" mean="M" sd="1" decimals="0"/>"#,
        r#"<gen name="b" type="number" value="1..2"/></sequence>"#
    );
    let block = "<line><data>${{M}} ${{C.a}} ${{C.b}}</data></line>";
    let text = render(env, block, 7, "s2", 1);
    assert_eq!(
        text.lines().collect::<Vec<_>>(),
        ["3 4 1", "3 4 2", "2 0 1", "2 2 2", "2 1 2", "2 5 1", "3 3 1"]
    );
}
