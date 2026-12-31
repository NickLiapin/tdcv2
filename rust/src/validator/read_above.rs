//! What a column reads while it is being built has to be declared above it.
//!
//! A `filter=`, a pack address with a `${{Field}}` in it and a `<data>` inside a `<case>` are all
//! answered while their own column is built. The in-memory engine builds the columns in the order
//! they are declared, so a name declared below does not exist yet: a filter found no member, an
//! address found no pack, and a case printed the braces. The streaming engines build a column when
//! it is asked for, so the same config worked there — and two filters that read each other asked
//! for each other until the stack ran out.
//!
//! `if=` answers this with TDC308 and `running`, `stat`, `formula` and `of=` with TDC240. The three
//! places here take TDC240's words, on every engine, before a row is drawn.

use std::collections::HashSet;

use super::{is_row_builtin, pool_reads};
use crate::expr::chain::each_node;
use crate::expr::{self, Expr};
use crate::format::interpolate::names_in;
use crate::parser::config_builder::DEFAULT_INJECT;
use crate::sequence::bound_columns::without_repeats;

/// The names readable at one place, taken while the walk stands there.
#[derive(Clone)]
pub(super) struct Scope {
    /// Declared above this place, so already built.
    pub above: Vec<String>,
    /// The pool this place is in, and every name readable there; `None` at the top level, where
    /// they are the run's.
    pub pool: Option<(String, Vec<String>)>,
    /// Whether the members of that pool read the columns of the row declared above it.
    pub reads_row: bool,
}

/// `Doctor.dept` is readable as itself, and `Gender.Male` through its column.
fn root_of(name: &str) -> &str {
    name.split('.').next().unwrap_or(name)
}

fn reads(names: &[String], name: &str) -> bool {
    names.iter().any(|n| n == name || n == root_of(name))
}

/// The run's columns without what the pool itself publishes: `Lines.qty` is no column to a member.
pub(super) fn columns_beside(pool: &str, declared: &[String]) -> Vec<String> {
    let own = |name: &str| {
        name.strip_prefix(pool)
            .is_some_and(|rest| rest.starts_with('.'))
    };
    declared.iter().filter(|name| !own(name)).cloned().collect()
}

/// Every name to look a reading up in: one that is here and not above is declared below.
pub(super) fn names_around(scope: &Scope, declared: &[String]) -> Vec<String> {
    let Some((pool, names)) = &scope.pool else {
        return declared.to_vec();
    };
    let mut around = names.clone();
    if scope.reads_row {
        around.extend(columns_beside(pool, declared));
    }
    around
}

/// Of a name declared below: whether it is a column of the run, below the whole pool.
pub(super) fn is_below_pool(name: &str, scope: &Scope) -> bool {
    let own = scope.pool.as_ref().filter(|_| scope.reads_row);
    own.is_some_and(|(_, names)| !reads(names, name))
}

/// What to do about a column declared below the pool whose member reads it.
pub(super) fn move_above_pool(name: &str) -> String {
    format!(
        "Move \"{name}\" above the <pool>: its members read the row's columns declared above it."
    )
}

/// Declared somewhere, but not above: the name as it should be reported, or `None`. `declared` is
/// every name of the run.
pub(super) fn declared_below(name: &str, scope: &Scope, declared: &[String]) -> Option<String> {
    let root = root_of(name);
    if is_row_builtin(root) || reads(&scope.above, name) {
        return None;
    }
    let everything = names_around(scope, declared);
    if !reads(&everything, name) {
        return None;
    }
    let whole = everything.iter().any(|n| n == root);
    Some(if whole { root } else { name }.to_string())
}

/// The columns a pack address reads, in the order it names them, without repeats.
pub(super) fn address_columns(address: &str) -> Vec<String> {
    let names = names_in(address, DEFAULT_INJECT);
    without_repeats(names.into_iter().filter(|name| !name.is_empty()))
}

/// One name a `filter=` reads from the row.
pub(super) struct FilterRead {
    pub name: String,
    /// Where a function wants a list: `count(Doctor)`.
    pub listed: bool,
}

/// The names `filter=` reads from the row rather than from the candidate member.
///
/// Which of them are columns is not known yet: a bare word no sequence has is text, and
/// `filter="clinic == North"` says "northern only". So every name is put aside and only one that
/// turns out to be declared BELOW, or to be a record read as if it were a value, is reported.
pub(super) fn filter_reads(
    expression: &str,
    pool: &str,
    pool_fields: &[String],
) -> Vec<FilterRead> {
    // One that does not parse is already reported as TDC100.
    let Ok(parsed) = expr::parse(expression) else {
        return Vec::new();
    };
    let mut reads: Vec<FilterRead> = Vec::new();
    // Where a function wants a list, by identity: the same name may stand elsewhere as a value.
    let mut subjects: HashSet<*const Expr> = HashSet::new();
    for node in each_node(&parsed) {
        match node {
            // The name of a function being called is not a column.
            Expr::Call(function, args) => {
                let lists = pool_reads::list_subjects(function, args);
                subjects.extend(lists.iter().map(std::ptr::from_ref));
            }
            Expr::Name(name) | Expr::Member(name) => {
                let listed = subjects.contains(&std::ptr::from_ref(node));
                match reads.iter_mut().find(|read| read.name == *name) {
                    Some(seen) => seen.listed |= listed,
                    None => reads.push(FilterRead {
                        name: name.clone(),
                        listed,
                    }),
                }
            }
            _ => {}
        }
    }
    reads.retain(|read| {
        let root = root_of(&read.name);
        root != pool
            && !pool_fields
                .iter()
                .any(|field| field == root || *field == read.name)
    });
    reads
}
