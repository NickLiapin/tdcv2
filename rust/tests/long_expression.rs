//! An expression has no length limit: its terms stand side by side, one after another, and each
//! walk over them is a loop, the one that lets go of the tree included. A walk that called itself
//! for every term aborted the process.

use tdcv2::tdc::{Options, Tdc};

const TERMS: usize = 50_000;

fn printed(expression: &str) -> String {
    let config = format!(
        r#"<tdc><env count="3" seed="s"><sequence name="X"><gen type="increment" value="1"/></sequence><sequence name="A"><gen type="formula" expr="{expression}"/></sequence></env><block><line><data>${{{{A}}}}</data></line></block></tdc>"#
    );
    match Tdc::new(Options {
        config_string: Some(config),
        ..Options::default()
    }) {
        Ok(run) => run.text(),
        Err(e) => panic!("{e}"),
    }
}

#[test]
fn a_sum_of_fifty_thousand_terms() {
    let sum = format!("X{}", "+1-1".repeat(TERMS / 2));
    assert_eq!(printed(&sum), "1\n2\n3\n");
}

#[test]
fn a_condition_of_fifty_thousand_alternatives() {
    let any = format!("{}X==2", "X==0||".repeat(TERMS));
    assert_eq!(printed(&any), "false\ntrue\nfalse\n");
}

#[test]
fn a_ladder_of_fifty_thousand_answers() {
    let ladder = format!("{}X==2", "is_empty(X)?0:".repeat(TERMS));
    assert_eq!(printed(&ladder), "false\ntrue\nfalse\n");
}
