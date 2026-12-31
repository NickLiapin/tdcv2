//! Which `if=` branches are decided by the values of one list.
//!
//! `<gen if="G == 'Male'">` takes the rows a `<case is="Male">` would, and `if="G != 'a'"` the
//! rows of `is="b|c"`. Such a branch's rows are counted from the subject's deck, one window at a
//! time, which is what lets a reader start in the middle of a run. Every other branch — a
//! condition on two columns, on a number, a function call — has its rows counted from the first
//! one. Both give the same numbers; only the cost differs.

use std::collections::BTreeSet;
use std::sync::Arc;

use crate::expr::chain::chain_of;
use crate::expr::{self, evaluate, Expr};
use crate::model::Branch;

/// The column that decides a branch, and the values of it whose rows the branch takes.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct BranchValues {
    pub on: String,
    pub values: BTreeSet<String>,
}

/// The values branch `k` takes, or `None` when no single list decides it.
///
/// Branch `k` and every branch before it must each test ONE column — the same one for all of
/// them — against literals and bare words only: `G == 'Male'`, `G === Male`, `G.Male`,
/// `G != 'Female'`. No function call, no second column. A branch with no `if=` tests nothing and
/// takes what the ones before it left. The column must be a list whose values `values_of` knows.
/// The branch then takes the values for which no earlier condition holds and its own does; those
/// are found by asking the conditions themselves, so every operator keeps its meaning
/// (`'1' == '01'` is true).
///
/// `is_column` says which names are columns rather than bare words: the columns declared before
/// this one.
pub fn if_branch_values(
    branches: &[Branch],
    k: usize,
    values_of: impl Fn(&str) -> Option<Arc<Vec<String>>>,
    is_column: impl Fn(&str) -> bool,
) -> Option<BranchValues> {
    // A built-in (`_count`, `_first` …) changes from row to row like any column.
    let column_like = |name: &str| name.starts_with('_') || is_column(name);
    let mut on: Option<String> = None;
    for branch in branches.get(..=k)? {
        let Some(condition) = &branch.if_expr else {
            continue;
        };
        let subject = condition_subject(condition, &column_like)?;
        if on.as_ref().is_some_and(|o| *o != subject) {
            return None;
        }
        on = Some(subject);
    }
    let on = on?;

    let mut values = BTreeSet::new();
    let listed = values_of(&on)?;
    for value in listed.iter().collect::<BTreeSet<_>>() {
        let scope = OneColumn { column: &on, value };
        let mut winner = None;
        for (j, branch) in branches.iter().enumerate().take(k + 1) {
            let holds = match &branch.if_expr {
                None => true,
                // A condition that fails on a value (`G % 0 == 1`) fails on the rows too, where
                // the error is reported.
                Some(condition) => evaluate::as_condition(condition, &scope).ok()?,
            };
            if holds {
                winner = Some(j);
                break;
            }
        }
        if winner == Some(k) {
            values.insert(value.clone());
        }
    }
    Some(BranchValues { on, values })
}

/// A scope that knows ONE column, holding one value; every other name is a bare word.
struct OneColumn<'a> {
    column: &'a str,
    value: &'a str,
}

impl evaluate::Scope for OneColumn<'_> {
    fn has(&self, name: &str) -> bool {
        name == self.column
    }

    fn value(&self, name: &str) -> String {
        if name == self.column {
            self.value.to_string()
        } else {
            String::new()
        }
    }
}

/// The one column a condition reads, or `None` when it reads none, several, or calls a function.
fn condition_subject(cond: &str, is_column: &dyn Fn(&str) -> bool) -> Option<String> {
    let node = expr::parse(cond).ok()?;
    let mut columns = BTreeSet::new();
    if !collect_columns(&node, is_column, &mut columns) || columns.len() != 1 {
        return None;
    }
    columns.into_iter().next()
}

/// Add every column `node` reads to `out`. False for anything but literals, names, dotted names
/// and operators — a function call, a list, a ternary, a subscript.
///
/// A dotted name is a column of its own when one is declared by that name (a compound's field);
/// otherwise it is `Base.Value`, which reads `Base`.
fn collect_columns(
    node: &Expr,
    is_column: &dyn Fn(&str) -> bool,
    out: &mut BTreeSet<String>,
) -> bool {
    match node {
        Expr::Num(_) | Expr::Int(_) | Expr::Str(_) | Expr::Bool(_) | Expr::Null => true,
        Expr::Name(name) => {
            if is_column(name) {
                out.insert(name.clone());
            }
            true
        }
        Expr::Member(dotted) => {
            let base = dotted.find('.').map_or("", |dot| &dotted[..dot]);
            if is_column(dotted) {
                out.insert(dotted.clone());
            } else if is_column(base) {
                out.insert(base.to_string());
            }
            true
        }
        Expr::Binary(..) => {
            let chain = chain_of(node);
            collect_columns(chain.first, is_column, out)
                && chain
                    .operators
                    .iter()
                    .all(|next| collect_columns(next.right, is_column, out))
        }
        Expr::Unary(_, operand) => collect_columns(operand, is_column, out),
        Expr::Call(..) | Expr::Array(_) | Expr::Conditional(..) | Expr::Computed(_) => false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::Gen;

    fn branches(conds: &[Option<&str>]) -> Vec<Branch> {
        conds
            .iter()
            .map(|c| Branch {
                if_expr: c.map(str::to_string),
                gen: Gen::default(),
            })
            .collect()
    }

    /// The branch's subject and values, written `G: M|F`.
    fn taken(conds: &[Option<&str>], k: usize, columns: &[&str]) -> Option<String> {
        let listed = |list: &str| Arc::new(list.split(',').map(str::to_string).collect());
        let values = |name: &str| match name {
            "G" => Some(listed("M,F")),
            "X" => Some(listed("a,b,c")),
            "T" => Some(listed("a,a,b")),
            _ => None,
        };
        if_branch_values(&branches(conds), k, values, |n| columns.contains(&n)).map(|taken| {
            let values: Vec<String> = taken.values.into_iter().collect();
            format!("{}: {}", taken.on, values.join("|"))
        })
    }

    fn some(text: &str) -> Option<String> {
        Some(text.to_string())
    }

    #[test]
    fn one_value_of_one_column_in_every_spelling() {
        for cond in [
            "G == 'M'",
            "G.M",
            "G == M",
            "G === 'M'",
            "'M' === G",
            "G != 'F'",
        ] {
            assert_eq!(taken(&[Some(cond)], 0, &["G"]), some("G: M"), "{cond}");
        }
    }

    #[test]
    fn a_later_branch_takes_what_the_earlier_ones_left() {
        let conds = [Some("X == 'a'"), Some("X != 'c'"), None];
        assert_eq!(taken(&conds, 1, &["X"]), some("X: b"));
        assert_eq!(taken(&conds, 2, &["X"]), some("X: c"));
    }

    #[test]
    fn a_branch_may_take_several_values_none_or_one_listed_twice() {
        assert_eq!(
            taken(&[Some("X == 'a' || X == 'b'")], 0, &["X"]),
            some("X: a|b")
        );
        assert_eq!(taken(&[Some("X != 'a'")], 0, &["X"]), some("X: b|c"));
        assert_eq!(taken(&[Some("X == 'z'")], 0, &["X"]), some("X: "));
        assert_eq!(taken(&[Some("T == 'a'")], 0, &["T"]), some("T: a"));
    }

    #[test]
    fn anything_but_one_known_list_leaves_the_rows_to_be_counted() {
        // A second column, a call, a list, an earlier branch on another column, a column with no
        // known values, a condition that fails on a value, no condition at all.
        assert_eq!(taken(&[Some("G == 'M' && X == 'a'")], 0, &["G", "X"]), None);
        assert_eq!(taken(&[Some("abs(G) == 1")], 0, &["G"]), None);
        assert_eq!(taken(&[Some("G in [M]")], 0, &["G"]), None);
        assert_eq!(
            taken(&[Some("X == 'a'"), Some("G == 'M'")], 1, &["G", "X"]),
            None
        );
        assert_eq!(taken(&[Some("A == 'a'")], 0, &["A"]), None);
        assert_eq!(taken(&[Some("G % 0 == 1")], 0, &["G"]), None);
        assert_eq!(taken(&[None], 0, &["G"]), None);
        // A name that is no column is a bare word, so this reads no column at all.
        assert_eq!(taken(&[Some("G == 'M'")], 0, &[]), None);
    }
}
