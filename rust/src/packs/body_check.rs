//! A pack body held to the rules of a config.
//!
//! A body is read by the same engine as the `<env>` of a config, and a mistake in it costs the
//! same: `lenght="4"` was dropped without a word, and `value="9..x"` stopped the run with a message
//! that did not say which file to open. So the body is checked as the config it would be.

use super::{DataPacks, Entry};
use crate::errors::Severity;
use crate::validator::check_body;

/// A body is not a whole config, and these say only that.
const NOT_ABOUT_A_BODY: [&str; 2] = [
    "<data> is not allowed directly inside <env>",
    "unknown child of <env>: \"<valid>\"",
];

/// What a pack draws from is followed by `pack_reach`, which names the chain of packs.
const ABOUT_ANOTHER_PACK: [&str; 3] = ["TDC071", "TDC170", "TDC217"];

/// The first thing a config with this body in it would be refused for.
pub(super) fn fault(packs: &DataPacks, entry: &Entry, locale: &str) -> Option<String> {
    let (body, text) = (entry.body.as_ref()?, entry.generator.as_ref()?);
    let config = if body.single.is_some() {
        let value = format!("<sequence name=\"value\">{text}</sequence>");
        format!("<env count=\"1\">{value}</env>{}", block(""))
    } else {
        let inject = quoted(&body.inject);
        let output = block(&body.output);
        format!("<env count=\"1\" inject={inject}>{text}</env>{output}")
    };
    let parsed = crate::parser::parse(&format!("<tdc>{config}</tdc>"));
    let first = check_body(&parsed.tree, packs, locale)
        .into_iter()
        .filter(|d| {
            d.severity == Severity::Error
                && !ABOUT_ANOTHER_PACK.contains(&d.code.as_str())
                && !NOT_ABOUT_A_BODY.contains(&d.message.as_str())
        })
        .min_by_key(|d| (d.line, d.column))?;
    let near = if first.suggestion.is_empty() {
        String::new()
    } else {
        format!(": {}", first.suggestion)
    };
    Some(format!(
        "generator \"{}\" ({}): {}{near}",
        entry.address, entry.file, first.message
    ))
}

fn block(output: &str) -> String {
    format!("<block><line><data>{output}</data></line></block>")
}

fn quoted(text: &str) -> String {
    let quote = if text.contains('"') { '\'' } else { '"' };
    format!("{quote}{text}{quote}")
}
