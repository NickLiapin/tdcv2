//! A list column's elements, beside its joined text.
//!
//! A list cell is stored as text joined with its separator, because that is what a line prints.
//! The list functions of an expression — `sum`, `count`, `at` — want the elements: `sum(Prices)`
//! over the text adds up one string, and `count(Prices)` is 1 whatever the row holds. So a column
//! that can hold a list has [`Cuts`] kept beside it, and those functions read the elements;
//! everything else still reads the text.
//!
//! The rule: a value is a list when the ONE `<gen>` that made the whole of it repeats. A value put
//! together from several parts is a text. In a column where one branch or `<case>` makes a list
//! and another a single value, the single value is a list of one — whatever commas it holds.
//!
//! What is kept is where to cut and never the elements, so a run that asks for none pays for
//! none, and a config without a list pays nothing at all. A per-row pool's fields carry their
//! exact elements from the table itself (see `engine::row_pool`). A `repeat=` column can only cut
//! its own text — an element holding its separator is two elements here, as it always was in a
//! printed list.

use std::collections::HashMap;
use std::sync::Arc;

use crate::format::whitespace::Trimmed;
use crate::generators::repeat;
use crate::model::{Branch, Case, CasePart, Gen, Item, Mix, SequenceSpec, Source, Switch};
use crate::sequence::composed::named_gens;

/// What joins the list a row holds.
pub type Separator = Arc<str>;

/// The separator a generator joins its list with; `None` when it makes one value.
pub fn list_separator(gen: &Gen) -> Option<Separator> {
    // Not a `repeat=` worth reading is the validator's to report.
    let spec = repeat::parse(&gen.attrs).ok().flatten()?;
    Some(Separator::from(spec.separator))
}

/// The elements in a cell: cut at `separator`, or the one value it is without one. An empty cell,
/// or none, is an EMPTY list, not a list holding one blank.
pub fn items_of_cell(cell: Option<&str>, separator: Option<&str>) -> Vec<String> {
    match separator {
        Some(separator) => repeat::split(cell, separator),
        None => cell
            .filter(|text| !text.is_empty())
            .map(str::to_string)
            .into_iter()
            .collect(),
    }
}

/// Where the cells of one column that can hold a list are cut. `None` for a separator is a row
/// that holds a single value.
#[derive(Clone, Debug)]
pub enum Cuts {
    /// One `<gen>` made every row.
    Same(Separator),
    /// The rows were made by different branches or cases, or taken from different members.
    Rows(Vec<Option<Separator>>),
    /// The very elements, the same on every row: one row's list laid over the members of its pool.
    Exact(Vec<String>),
}

impl Cuts {
    /// The elements row `row` holds, given its cell.
    pub fn items(&self, row: usize, cell: Option<&str>) -> Vec<String> {
        match self {
            Cuts::Exact(items) => items.clone(),
            _ => items_of_cell(cell, self.separator_at(row).as_deref()),
        }
    }

    /// What joins the list row `row` holds.
    pub fn separator_at(&self, row: usize) -> Option<Separator> {
        match self {
            Cuts::Same(separator) => Some(separator.clone()),
            Cuts::Rows(rows) => rows.get(row).cloned().flatten(),
            Cuts::Exact(_) => None,
        }
    }

    /// The column of a reference that took member `members[row]` of these on each row; `-1` is a
    /// row that took none.
    #[must_use]
    pub fn taken(&self, members: &[isize]) -> Self {
        if !matches!(self, Cuts::Rows(_)) {
            return self.clone();
        }
        let of_member = |m: &isize| self.separator_at(usize::try_from(*m).ok()?);
        Cuts::Rows(members.iter().map(of_member).collect())
    }

    /// The same column with the rows `redrawn` names drawn again, each with what joins the list
    /// its new draw made.
    #[must_use]
    pub fn redrawn(&self, count: usize, redrawn: Vec<(usize, Option<Separator>)>) -> Self {
        if redrawn.is_empty() {
            return self.clone();
        }
        let mut rows = self.by_row(count);
        for (row, separator) in redrawn {
            rows[row] = separator;
        }
        Cuts::Rows(rows)
    }

    /// The same column with its cells moved between rows: row `to` holds what row `from` held.
    #[must_use]
    pub fn moved(&self, count: usize, from: &HashMap<usize, usize>) -> Self {
        // One separator cuts every cell the same wherever it stands.
        if !matches!(self, Cuts::Rows(_)) {
            return self.clone();
        }
        let mut rows = self.by_row(count);
        for (to, from) in from {
            rows[*to] = self.separator_at(*from);
        }
        Cuts::Rows(rows)
    }

    fn by_row(&self, count: usize) -> Vec<Option<Separator>> {
        (0..count).map(|row| self.separator_at(row)).collect()
    }
}

/// The generator that makes the whole of a composed sequence's own value, when there is just one.
pub fn sole_item(items: &[Item]) -> Option<&Gen> {
    let mut own = items
        .iter()
        .filter(|item| matches!(item, Item::Gen(_) | Item::Text(_)));
    match (own.next(), own.next()) {
        (Some(Item::Gen(gen)), None) => Some(gen),
        _ => None,
    }
}

/// The place of the part that is the whole of its case's value, when there is one. A `<data>`
/// with no text adds nothing to it.
pub fn sole_part(case: &Case) -> Option<usize> {
    let mut own = case
        .parts
        .iter()
        .enumerate()
        .filter(|(_, part)| !matches!(part, CasePart::Text(text) if text.is_empty()));
    match (own.next(), own.next()) {
        (Some((at, part)), None) if !matches!(part, CasePart::Text(_)) => Some(at),
        _ => None,
    }
}

/// Can a row this case fills hold a list?
pub fn case_holds_list(case: &Case) -> bool {
    match sole_part(case).map(|at| &case.parts[at]) {
        Some(CasePart::Gen(gen)) => list_separator(gen).is_some(),
        Some(CasePart::Mix(mix)) => mix_holds_list(mix),
        Some(CasePart::Switch(sw)) => switch_holds_list(sw),
        Some(CasePart::Text(_)) | None => false,
    }
}

pub fn mix_holds_list(mix: &Mix) -> bool {
    mix.cases.iter().any(case_holds_list)
}

pub fn switch_holds_list(sw: &Switch) -> bool {
    sw.entries.iter().any(|entry| case_holds_list(&entry.value))
        || sw.fallback.as_ref().is_some_and(case_holds_list)
}

pub fn branches_hold_list(branches: &[Branch]) -> bool {
    branches
        .iter()
        .any(|branch| list_separator(&branch.gen).is_some())
}

/// Can a row of this sequence's own value be a list? Its named fields are asked one by one.
pub fn spec_holds_list(spec: &SequenceSpec) -> bool {
    match &spec.source {
        Source::Gen(gen) => list_separator(gen).is_some(),
        Source::Items(items) => sole_item(items).and_then(list_separator).is_some(),
        Source::Branches(branches, _) => branches_hold_list(branches),
        Source::Mix(mix) => mix_holds_list(mix),
        Source::Switch(sw) => switch_holds_list(sw),
        Source::Fields(_) | Source::Compute(_) | Source::RowPool(_) => false,
    }
}

/// The most elements one generator puts in a row; one that does not repeat makes one.
fn longest_of(gen: &Gen) -> i32 {
    let spec = repeat::parse(&gen.attrs).ok().flatten();
    spec.map_or(1, |spec| spec.max)
}

fn longest_case(case: &Case) -> i32 {
    match sole_part(case).map(|at| &case.parts[at]) {
        Some(CasePart::Gen(gen)) => longest_of(gen),
        Some(CasePart::Mix(mix)) => longest_mix(mix),
        Some(CasePart::Switch(sw)) => longest_switch(sw),
        Some(CasePart::Text(_)) | None => 1,
    }
}

fn longest_mix(mix: &Mix) -> i32 {
    mix.cases.iter().map(longest_case).max().unwrap_or(1)
}

fn longest_switch(sw: &Switch) -> i32 {
    let values = sw.entries.iter().map(|entry| &entry.value);
    let most = values.chain(&sw.fallback).map(longest_case).max();
    most.unwrap_or(1)
}

/// The most elements a row of this sequence's own value holds, whichever branch or case fills it.
fn longest_own(spec: &SequenceSpec) -> i32 {
    match &spec.source {
        Source::Gen(gen) => longest_of(gen),
        Source::Items(items) => sole_item(items).map_or(1, longest_of),
        Source::Branches(branches, _) => {
            let most = branches.iter().map(|branch| longest_of(&branch.gen)).max();
            most.unwrap_or(1)
        }
        Source::Mix(mix) => longest_mix(mix),
        Source::Switch(sw) => longest_switch(sw),
        Source::Fields(_) | Source::Compute(_) | Source::RowPool(_) => 1,
    }
}

/// Every list the rows hold, by the name they read it under, with the most elements a row of it
/// can have: a column's own value, its named fields, and the lists of the member a reference took.
/// In the order they are declared. `pools` has the columns of each pool's members.
pub fn longest_lists(
    specs: &[SequenceSpec],
    pools: &HashMap<&str, &[SequenceSpec]>,
) -> Vec<(String, i32)> {
    let mut lists = Vec::new();
    for spec in specs {
        if let Some(gen) = spec.gen().filter(|gen| gen.gen_type == "pool") {
            let members = pools.get(gen.attr_or("value", "").trimmed());
            for (path, most) in longest_lists(members.copied().unwrap_or_default(), pools) {
                lists.push((format!("{}.{path}", spec.name), most));
            }
            continue;
        }
        if spec_holds_list(spec) {
            lists.push((spec.name.clone(), longest_own(spec)));
        }
        for field in named_gens(spec) {
            if list_separator(&field.gen).is_some() {
                let name = format!("{}.{}", spec.name, field.name);
                lists.push((name, longest_of(&field.gen)));
            }
        }
    }
    lists
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::BTreeMap;

    fn text(value: &str) -> CasePart {
        CasePart::Text(value.to_string())
    }

    fn list(separator: &str) -> Gen {
        let attrs = [("value", "a,b"), ("repeat", "2"), ("separator", separator)];
        let attrs = attrs.map(|(k, v)| (k.to_string(), v.to_string()));
        Gen::new("text", BTreeMap::from(attrs))
    }

    fn case(parts: Vec<CasePart>) -> Case {
        let anomaly = false;
        Case { parts, anomaly }
    }

    #[test]
    fn a_part_is_the_whole_value_only_when_nothing_is_written_beside_it() {
        let empty = case(vec![text(""), CasePart::Gen(list(";")), text("")]);
        assert_eq!(sole_part(&empty), Some(1));
        assert!(case_holds_list(&empty));

        let glued = case(vec![text("n="), CasePart::Gen(list(";"))]);
        assert_eq!(sole_part(&glued), None);
        assert!(!case_holds_list(&glued));

        let two = case(vec![CasePart::Gen(list(";")), CasePart::Gen(list(";"))]);
        assert_eq!(sole_part(&two), None);
        assert_eq!(sole_part(&case(vec![text("alone")])), None);
    }

    #[test]
    fn a_list_is_found_through_a_case_that_holds_only_another_mix() {
        let inner = Mix {
            percent: None,
            flag: None,
            cases: vec![case(vec![text("x")]), case(vec![CasePart::Gen(list("|"))])],
        };
        assert!(case_holds_list(&case(vec![CasePart::Mix(Box::new(inner))])));
    }

    #[test]
    fn a_single_value_is_one_element_whatever_commas_it_holds() {
        let cuts = Cuts::Rows(vec![Some(Separator::from(";")), None]);
        assert_eq!(cuts.items(0, Some("a;b,c")), ["a", "b,c"]);
        assert_eq!(cuts.items(1, Some("a;b,c")), ["a;b,c"]);
        assert!(cuts.items(0, Some("")).is_empty());
        assert!(cuts.items(1, None).is_empty());
    }

    #[test]
    fn a_list_joined_with_nothing_is_cut_into_its_characters() {
        assert_eq!(items_of_cell(Some("a1é"), Some("")), ["a", "1", "é"]);
        assert!(items_of_cell(Some(""), Some("")).is_empty());
    }
}
