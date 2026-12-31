//! The names an expression's list functions read as elements, so `at(Prices, 0)` is a question with
//! an answer rather than TDC260.
//!
//! The rule is the engine's own ([`crate::sequence::list_items`]): a value is a list when the one
//! `<gen>` that made the whole of it repeats. A name is here when SOME row of it can hold a list —
//! one branch, one `<case>` — because the other rows are then lists of one.

use std::collections::{BTreeMap, BTreeSet};

use super::{member_pool_ref, pool_member_nodes, RowPoolInfo};
use crate::format::whitespace::Trimmed;
use crate::parser::ast::{constant_field_name, Element, Kind};

/// Per pool, the fields that hold a list on one member: `tags`, `product.tags`.
pub(super) type PoolListFields = BTreeMap<String, Vec<String>>;

fn pool_list_fields(env: &Element) -> PoolListFields {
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

/// The names that are lists, by who reads them.
#[derive(Default)]
pub(super) struct ListNames {
    /// What each pool hands to a reference.
    pub by_pool: PoolListFields,
    /// The lists among the columns of the rows, under the names the rows read them by, in the
    /// order they are declared.
    in_rows: Vec<String>,
    /// The columns with a list beside other text, which makes it a part of that text.
    in_text: Vec<String>,
}

impl ListNames {
    pub fn of(env: &Element) -> Self {
        let by_pool = pool_list_fields(env);
        let columns = pool_member_nodes(env);
        let in_rows = columns.iter().flat_map(|c| names_of_lists(c, &by_pool));
        let in_rows = in_rows.collect();
        let in_text = columns.iter().filter(|c| joins_list_with_text(c));
        let in_text = in_text.map(|c| name_of(c).to_string()).collect();
        Self {
            by_pool,
            in_rows,
            in_text,
        }
    }

    /// Every name in the config that is a list, read from the row, from a pool or inside one.
    pub fn anywhere(&self, row_pools: &BTreeMap<String, RowPoolInfo>) -> BTreeSet<String> {
        let mut lists: BTreeSet<String> = self.in_rows.iter().cloned().collect();
        for (pool, info) in row_pools {
            lists.extend(info.fields.iter().map(|field| format!("{pool}.{field}")));
        }
        // A member is read by its bare name inside the pool and in a filter, and as `Pool.member`
        // inside an `each` over it.
        for (pool, fields) in &self.by_pool {
            for field in fields {
                lists.insert(field.clone());
                lists.insert(format!("{pool}.{field}"));
            }
        }
        lists
    }

    /// Can a gen name the list `name` from where it stands: in the rows, or among the members of
    /// `pool` — which see the row's own only when it has one?
    ///
    /// Exact, where [`ListNames::anywhere`] only lets a name through: outside its pool, the bare
    /// name of a member that repeats is another column's.
    pub fn in_reach(&self, name: &str, pool: Option<&str>, sees_row: bool) -> bool {
        let Some(pool) = pool else {
            return has(&self.in_rows, name);
        };
        self.by_pool.get(pool).is_some_and(|m| has(m, name))
            || (sees_row && has(&self.in_rows, name))
    }

    /// The fields of `pool` that hold a list on one member.
    pub fn of_pool(&self, pool: &str) -> BTreeSet<String> {
        let fields = self.by_pool.get(pool).into_iter().flatten();
        fields.cloned().collect()
    }

    /// The first list among the fields of the column `name`.
    pub fn field_of(&self, name: &str) -> Option<&str> {
        let inside = format!("{name}.");
        let mut lists = self.in_rows.iter().map(String::as_str);
        lists.find(|list| list.starts_with(&inside))
    }

    /// Does the column `name` hold a list beside other text?
    pub fn in_text(&self, name: &str) -> bool {
        has(&self.in_text, name)
    }
}

fn has(names: &[String], name: &str) -> bool {
    names.iter().any(|one| one == name)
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

pub(super) fn name_of(node: &Element) -> &str {
    node.attr_value("name").unwrap_or("").trimmed()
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

/// Does a `repeat=` stand beside other parts of the value, in the column's body or in a case?
fn joins_list_with_text(column: &Element) -> bool {
    if is_choice(column) {
        let mut cases = column.children.iter();
        return cases.any(|c| c.kind == Kind::OpenClose && joins_list_with_text(c));
    }
    let mut parts = body_of(column);
    parts.retain(|part| part.kind == Kind::Data || name_of(part).is_empty());
    let nested = |part: &&Element| is_choice(part) && joins_list_with_text(part);
    (parts.len() > 1 && parts.iter().any(|part| repeats(part))) || parts.iter().any(nested)
}

fn is_choice(node: &Element) -> bool {
    node.kind == Kind::OpenClose && (node.name == "mix" || node.name == "switch")
}

fn repeats(part: &Element) -> bool {
    part.kind != Kind::Data && !part.attr_value("repeat").unwrap_or("").trimmed().is_empty()
}

/// The gens and literals of a body, `<distinct>` looked through.
pub(super) fn body_of(node: &Element) -> Vec<&Element> {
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
