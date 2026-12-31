//! A wide table: what a run spends on a column must not grow with the columns beside it.

use std::time::{Duration, Instant};

use tdcv2::tdc::{Options, Tdc};

/// 1500 columns took minutes: each finished one was looked for in every expression of the config,
/// again for every column. The limit is a hundred times what a debug build needs.
#[test]
fn the_time_of_a_run_grows_with_its_columns() {
    let mut columns = String::new();
    for i in 0..1500 {
        columns.push_str(&format!(
            r#"<sequence name="C{i}"><gen type="number" value="1..9"/></sequence>"#
        ));
    }
    for mode in ["memory", "disk"] {
        let source = format!(
            r#"<tdc><env count="3" seed="s" mode="{mode}">{columns}<sequence name="Sum"><gen type="running" of="C0" accumulate="sum"/></sequence></env><block><line><data>${{{{Sum}}}} ${{{{C0}}}}</data></line></block></tdc>"#
        );
        let started = Instant::now();
        let run = Tdc::new(Options {
            config_string: Some(source),
            ..Options::default()
        });
        assert_eq!(run.expect("the config is valid").text().lines().count(), 3);
        assert!(started.elapsed() < Duration::from_secs(30), "{mode}");
    }
}
