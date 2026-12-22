//! Which rows each branch of a `<switch>` or an `if=` sequence takes, for the streaming engines.
//!
//! A branch's rows are counted from the subject's deck when one plain list decides them, and from
//! the first row of the run when anything else does. The numbers are the same either way — see
//! [`super::stream_domain`] — so this file only picks the cheaper road.

use std::collections::BTreeMap;
use std::rc::Rc;

use super::if_branch_key::if_branch_values;
use super::stream_domain::{counted_partition, Domain, ParentCapable, ParentQuestion, Partition};
use super::switch_branches::Branches;
use crate::model::{Branch, Switch};

/// The rows of a top-level `<switch>`, by branch.
pub(super) fn switch_partition(
    sw: &Switch,
    parents: &BTreeMap<String, ParentCapable>,
    count: i32,
) -> Rc<Partition> {
    let branches = Branches::of(sw);
    let parts = branches.count();
    if let Some(subject) = parents.get(&sw.on).filter(|subject| subject.plain) {
        return subject.split(|value| branches.at(value), parts);
    }
    let on = sw.on.clone();
    counted_partition(
        move |i, rows| {
            let value = rows.cell(&on, i.max(0) as usize)?;
            Ok(branches.at(value.as_deref().unwrap_or_default()))
        },
        parts,
        count,
    )
}

/// The rows of a `<switch>` written inside a `<case>`: the case's own, split by its subject.
pub(super) fn nested_switch_partition(sw: &Switch, over: &Domain, count: i32) -> Rc<Partition> {
    let branches = Branches::of(sw);
    let parts = branches.count();
    let on = sw.on.clone();
    let over = over.clone();
    counted_partition(
        move |i, rows| {
            if !over.has(i, rows)? {
                return Ok(-1);
            }
            let value = rows.cell(&on, i.max(0) as usize)?;
            Ok(branches.at(value.as_deref().unwrap_or_default()))
        },
        parts,
        count,
    )
}

/// The branch each row of an `if=` sequence takes, −1 for none: outside the rows `keep` names no
/// branch fires.
pub(super) fn conditional_partition(
    branches: &[Branch],
    keep: Option<ParentQuestion>,
    count: i32,
) -> Rc<Partition> {
    let conditions: Vec<Option<String>> = branches.iter().map(|b| b.if_expr.clone()).collect();
    counted_partition(
        move |i, rows| {
            if let Some(keep) = &keep {
                if !keep.keeps(i, rows)? {
                    return Ok(-1);
                }
            }
            for (k, condition) in conditions.iter().enumerate() {
                let holds = match condition {
                    None => true,
                    Some(expr) => rows.holds(expr, i.max(0) as usize)?,
                };
                if holds {
                    return Ok(k as i32);
                }
            }
            Ok(-1)
        },
        branches.len(),
        count,
    )
}

/// The rows branch `k` of an `if=` sequence draws over.
///
/// `winners` is the sequence's [`conditional_partition`]; `is_column` says which names are
/// columns declared above it. A sequence under `parent=` has its rows counted: the parent's own
/// condition stands beside every branch's.
pub(super) fn branch_domain(
    branches: &[Branch],
    k: usize,
    has_parent: bool,
    winners: &Rc<Partition>,
    parents: &BTreeMap<String, ParentCapable>,
    is_column: impl Fn(&str) -> bool,
    whole_run: bool,
) -> Domain {
    let plain = |name: &str| parents.get(name).filter(|subject| subject.plain);
    let taken = if has_parent {
        None
    } else {
        if_branch_values(
            branches,
            k,
            |name| plain(name).map(|subject| subject.values.to_vec()),
            is_column,
        )
    };
    match taken.and_then(|taken| Some((parents.get(&taken.on)?, taken.values))) {
        Some((subject, values)) => subject
            .split(|value| if values.contains(value) { 0 } else { -1 }, 1)
            .domain(0, whole_run),
        None => winners.domain(k, whole_run),
    }
}
