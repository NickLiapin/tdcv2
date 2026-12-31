//! Can a `<compute>` tree come out as an empty text on some row? Asked by a typed output, which
//! has to know before the first row whether the column holds blanks.

use std::collections::BTreeMap;

use super::{int_attr, is_element};
use crate::format::whitespace::Trimmed;
use crate::format::{mask, transforms};
use crate::parser::ast::Element;

/// Answered from the tree alone: `blank` says which columns can be empty.
pub fn can_be_blank(compute: &Element, blank: &dyn Fn(&str) -> bool) -> bool {
    slot(&compute.children, blank, &BTreeMap::new())
}

/// What a tag holds: `<let>` bindings, then the expression that is its value, or its branches.
fn slot<'t>(
    children: &'t [Element],
    blank: &dyn Fn(&str) -> bool,
    outer: &BTreeMap<&'t str, bool>,
) -> bool {
    let mut vars = outer.clone();
    let mut result = false;
    for child in children.iter().filter(|child| is_element(child)) {
        if child.name == "let" {
            let bound = slot(&child.children, blank, &vars);
            vars.insert(child.attr_value("name").unwrap_or(""), bound);
        } else {
            result |= tag(child, blank, &vars);
        }
    }
    result
}

fn tag<'t>(el: &'t Element, blank: &dyn Fn(&str) -> bool, vars: &BTreeMap<&'t str, bool>) -> bool {
    let attr = |name: &str| el.attr_value(name).unwrap_or("");
    let inside = || slot(&el.children, blank, vars);
    let masked = |text: &str| mask::apply(attr("pattern"), text).is_ok_and(|out| out.is_empty());
    match el.name.as_str() {
        // Never an empty text: a number, and the two that only choose — a <test> between
        // branches, an <index> into a list.
        "int" | "current_index" | "length" | "add" | "multiply" | "subtract" | "mod" | "divide"
        | "to_number" | "test" | "index" => false,
        "str" => attr("v").is_empty(),
        "field" => blank(attr("name")),
        "use" => vars.get(attr("name")).copied().unwrap_or(false),
        "concat" => el
            .children
            .iter()
            .filter(|child| is_element(child))
            .all(|child| tag(child, blank, vars)),
        "pad" => int_attr(el, "width", 0).unwrap_or(0) < 1 && inside(),
        "mask" => (inside() && masked("")) || masked("x"),
        "slice" => {
            let to = el
                .attr_value("to")
                .and_then(|raw| raw.trimmed().parse().ok());
            let from = int_attr(el, "from", 0).unwrap_or(0);
            inside() || transforms::slice("x", from, to).is_empty()
        }
        "replace" => inside() || attr("to").is_empty(),
        // Everything else hands on what is inside it: a case, a list, a branch of a <choose>.
        _ => inside(),
    }
}
