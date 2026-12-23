//! `<line/>` is `<line></line>`: a tag that holds other tags and holds none.
//!
//! The grammar has two productions for an element, with a body and without one, and everything after
//! the parser asks for the one with a body — so an empty container written the short way was
//! nobody's. In `<block>` it was refused beside a note that says a `<line>` belongs there; in a
//! fixture, or as a `<mix/>` or a `<pool/>` under `<env>`, it vanished without a word. Rewriting it
//! once, right after the parse, is what keeps every later reader from having to know that there are
//! two spellings.
//!
//! Not rewritten, because they have an answer of their own: `<env/>` and `<block/>` (TDC014),
//! `<sequence/>` (TDC036), and `<gen/>`, which is a leaf. A `<compute>` is not entered — its tags
//! are a language of their own. `self_closed` stays set, so the formatter prints the spelling the
//! author chose.

use super::ast::{Element, Kind};

/// The tags whose self-closing form means the same as an empty body.
const CONTAINERS: [&str; 9] = [
    "line", "group", "case", "default", "mix", "switch", "pool", "uniq", "distinct",
];

/// Give every self-closed container among `elements`, at any depth, an empty body.
pub fn open_empty_tags(elements: &mut [Element]) {
    for element in elements {
        if element.kind == Kind::SelfClosing && CONTAINERS.contains(&element.name.as_str()) {
            element.kind = Kind::OpenClose;
        } else if element.name != "compute" {
            open_empty_tags(&mut element.children);
        }
    }
}
