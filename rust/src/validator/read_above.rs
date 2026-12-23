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

use super::{is_row_builtin, pool_reads};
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
}

/// `Doctor.dept` is readable as itself, and `Gender.Male` through its column.
fn root_of(name: &str) -> &str {
    name.split('.').next().unwrap_or(name)
}

fn reads(names: &[String], name: &str) -> bool {
    names.iter().any(|n| n == name || n == root_of(name))
}

/// Declared somewhere, but not above: the name as it should be reported, or `None`. `declared` is
/// every name of the run.
pub(super) fn declared_below(name: &str, scope: &Scope, declared: &[String]) -> Option<String> {
    let root = root_of(name);
    if is_row_builtin(root) || reads(&scope.above, name) {
        return None;
    }
    let everything = scope.pool.as_ref().map_or(declared, |(_, names)| names);
    if !reads(everything, name) {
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
    let mut reads = Vec::new();
    collect(&parsed, false, &mut reads);
    reads.retain(|read| {
        let root = root_of(&read.name);
        root != pool
            && !pool_fields
                .iter()
                .any(|field| field == root || *field == read.name)
    });
    reads
}

fn collect(node: &Expr, listed: bool, reads: &mut Vec<FilterRead>) {
    match node {
        Expr::Name(name) | Expr::Member(name) => {
            match reads.iter_mut().find(|read| read.name == *name) {
                Some(seen) => seen.listed |= listed,
                None => reads.push(FilterRead {
                    name: name.clone(),
                    listed,
                }),
            }
        }
        Expr::Unary(_, inner) | Expr::Computed(inner) => collect(inner, false, reads),
        Expr::Binary(_, left, right) => {
            collect(left, false, reads);
            collect(right, false, reads);
        }
        Expr::Conditional(test, yes, no) => {
            for part in [test, yes, no] {
                collect(part, false, reads);
            }
        }
        // The name of a function being called is not a column.
        Expr::Call(name, args) => {
            let subject = pool_reads::list_subject(name, args);
            for arg in args {
                let listed = subject.is_some_and(|subject| std::ptr::eq(subject, arg));
                collect(arg, listed, reads);
            }
        }
        Expr::Array(items) => {
            for item in items {
                collect(item, false, reads);
            }
        }
        Expr::Num(_) | Expr::Int(_) | Expr::Str(_) | Expr::Bool(_) | Expr::Null => {}
    }
}
