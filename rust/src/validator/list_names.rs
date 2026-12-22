//! The names an expression's list functions read as elements, so `at(Prices, 0)` is a question with
//! an answer rather than TDC260.
//!
//! The rule is the engine's own ([`crate::sequence::list_items`]): a value is a list when the one
//! `<gen>` that made the whole of it repeats. A name is here when SOME row of it can hold a list —
//! one branch, one `<case>` — because the other rows are then lists of one.

use std::collections::{BTreeMap, BTreeSet};

use super::{member_pool_ref, pool_member_nodes, RowPoolInfo};
use crate::parser::ast::{constant_field_name, Element, Kind};

/// Per pool, the fields that hold a list on one member: `tags`, `product.tags`.
pub(super) type PoolListFields = BTreeMap<String, BTreeSet<String>>;

pub(super) fn pool_list_fields(env: &Element) -> PoolListFields {
    // Pools stand in declaration order and a member draws from a pool above, so one pass settles
    // what each pool hands to a reference.
    let mut by_pool = PoolListFields::new();
    for child in &env.children {
        if child.kind == Kind::OpenClose && child.name == "pool" {
            let members = pool_member_nodes(child);
            let lists = members.iter().flat_map(|m| names_of_lists(m, &by_pool));
            let lists = lists.collect();
            by_pool.insert(name_of(child).to_string(), lists);
        }
    }
    by_pool
}

/// Every name in the config that is a list, read from the row, from a pool or inside one.
pub(super) fn list_columns(
    env: &Element,
    row_pools: &BTreeMap<String, RowPoolInfo>,
    by_pool: &PoolListFields,
) -> BTreeSet<String> {
    let mut lists = BTreeSet::new();
    for (pool, info) in row_pools {
        lists.extend(info.fields.iter().map(|field| format!("{pool}.{field}")));
    }
    // A member is read by its bare name inside the pool and in a filter, and as `Pool.member`
    // inside an `each` over it.
    for (pool, fields) in by_pool {
        for field in fields {
            lists.insert(field.clone());
            lists.insert(format!("{pool}.{field}"));
        }
    }
    for column in pool_member_nodes(env) {
        lists.extend(names_of_lists(column, by_pool));
    }
    lists
}

/// The names of one column that are lists, the record of a pool it draws included.
fn names_of_lists(column: &Element, by_pool: &PoolListFields) -> Vec<String> {
    let name = name_of(column);
    if name.is_empty() {
        return Vec::new();
    }
    let drawn = (column.name == "sequence")
        .then(|| member_pool_ref(column))
        .flatten();
    let fields = match drawn {
        Some(pool) => by_pool.get(&pool).into_iter().flatten().cloned().collect(),
        None => {
            let ListPaths { own, fields } = list_paths(column);
            if own {
                return std::iter::once(name.to_string())
                    .chain(fields.iter().map(|field| format!("{name}.{field}")))
                    .collect();
            }
            fields
        }
    };
    let named = |field: &String| format!("{name}.{field}");
    fields.iter().map(named).collect()
}

fn name_of(node: &Element) -> &str {
    node.attr_value("name").unwrap_or("").trim()
}

/// Which of a column's own value and named fields can be a list.
#[derive(Default)]
struct ListPaths {
    own: bool,
    fields: Vec<String>,
}

fn list_paths(column: &Element) -> ListPaths {
    let mut paths = ListPaths::default();
    if is_choice(column) {
        paths.own = choice_holds_list(column);
        return paths;
    }
    let (mut parts, mut own_repeats, mut branches) = (0, false, false);
    for part in body_of(column) {
        let repeats = repeats(part);
        let field = if part.kind == Kind::Data {
            ""
        } else {
            name_of(part)
        };
        if !field.is_empty() {
            if repeats {
                paths.fields.push(field.to_string());
            }
            continue;
        }
        parts += 1;
        branches |= part.kind != Kind::Data && part.attr("if").is_some();
        own_repeats |= repeats;
    }
    // One part makes the value alone, and so does the one branch of several a row takes.
    paths.own = own_repeats && (branches || parts == 1);
    paths
}

/// Can some `<case>` of a `<mix>` or `<switch>` fill a row with a list?
fn choice_holds_list(choice: &Element) -> bool {
    let cases = choice
        .children
        .iter()
        .filter(|child| child.kind == Kind::OpenClose);
    cases.into_iter().any(|case| match body_of(case)[..] {
        [part] => repeats(part) || (is_choice(part) && choice_holds_list(part)),
        _ => false,
    })
}

fn is_choice(node: &Element) -> bool {
    node.kind == Kind::OpenClose && (node.name == "mix" || node.name == "switch")
}

fn repeats(part: &Element) -> bool {
    part.kind != Kind::Data && !part.attr_value("repeat").unwrap_or("").trim().is_empty()
}

/// The gens and literals of a body, `<distinct>` looked through.
fn body_of(node: &Element) -> Vec<&Element> {
    let mut parts = Vec::new();
    for child in &node.children {
        match child.kind {
            // A constant field makes no part of the value and is never a list; neither is empty
            // text.
            Kind::Data => {
                if constant_field_name(child).is_none() && !child.text.is_empty() {
                    parts.push(child);
                }
            }
            Kind::OpenClose if child.name == "distinct" => parts.extend(body_of(child)),
            _ => parts.push(child),
        }
    }
    parts
}
