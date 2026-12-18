//! Which `if=` branches are a single value's rows — the subset a `<switch>` case keyed on one
//! value, or `parent="G.Male"`, names.
//!
//! Such a branch can be numbered a row at a time, by the row's rank in the subject's deck, so a
//! share inside it is exact on every engine and still streams. Every other branch's rows are an
//! intersection or a union the streaming engines cannot number; a share there is counted in row
//! order by the in-memory engine, and the router sends the config to it.
//!
//! The in-memory engine, the streaming engine and the router all ask this one function, so they
//! cannot disagree about which branch is which.

use std::collections::BTreeSet;

use crate::expr::{self, evaluate, Expr};
use crate::generators::advanced_regex;
use crate::model::{Branch, Gen};

/// The column a branch tests and the one value of it whose rows the branch takes.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct BranchKey {
    pub on: String,
    pub key: String,
}

/// The value branch `k` is keyed on, or `None` when its rows are not one value's rows.
///
/// Branch `k` and every branch before it must each test ONE column — the same one for all of
/// them — against literals and bare words only: `G == 'Male'`, `G === Male`, `G.Male`,
/// `G != 'Female'`. No function call, no second column. That column must be a list whose values
/// `values_of` knows. The branch then takes the values for which no earlier condition holds and
/// its own does; those are found by asking the conditions themselves, so every operator keeps its
/// meaning (`'1' == '01'` is true). Exactly one value, listed once, makes the branch rankable.
///
/// `is_column` says which names are columns rather than bare words. Callers pass the columns
/// declared before this one, as the in-memory engine sees them when it evaluates the conditions.
pub fn if_branch_key(
    branches: &[Branch],
    k: usize,
    values_of: impl Fn(&str) -> Option<Vec<String>>,
    is_column: impl Fn(&str) -> bool,
) -> Option<BranchKey> {
    // A built-in (`_count`, `_first` …) changes from row to row like any column.
    let column_like = |name: &str| name.starts_with('_') || is_column(name);
    let mut on: Option<String> = None;
    for j in 0..=k {
        let subject = condition_subject(branches.get(j)?.if_expr.as_deref(), &column_like)?;
        if on.as_ref().is_some_and(|o| *o != subject) {
            return None;
        }
        on = Some(subject);
    }
    let column = on?;
    // A compound's field (`P.g`) is not a parent the streaming engine can rank by,
    // while the in-memory engine keeps a layout for it: ranking it here would make
    // the two engines deal the branch differently. It stays a whole-run branch.
    if column.contains('.') {
        return None;
    }
    let values = values_of(&column)?;

    let mut taken: BTreeSet<&str> = BTreeSet::new();
    for value in &values {
        let scope = OneColumn {
            column: &column,
            value,
        };
        let mut winner = None;
        for (j, branch) in branches.iter().enumerate().take(k + 1) {
            // A condition that cannot be evaluated names no rows anyone can number.
            let holds =
                evaluate::as_condition(branch.if_expr.as_deref().unwrap_or(""), &scope).ok()?;
            if holds {
                winner = Some(j);
                break;
            }
        }
        if winner == Some(k) {
            taken.insert(value);
        }
    }
    if taken.len() != 1 {
        return None;
    }
    let key = taken.into_iter().next()?.to_string();
    // A value listed twice is two sub-populations, each ranked from zero.
    if values.iter().filter(|v| **v == key).count() != 1 {
        return None;
    }
    Some(BranchKey { on: column, key })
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
fn condition_subject(cond: Option<&str>, is_column: &dyn Fn(&str) -> bool) -> Option<String> {
    let node = expr::parse(cond?).ok()?;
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
        Expr::Binary(_, left, right) => {
            collect_columns(left, is_column, out) && collect_columns(right, is_column, out)
        }
        Expr::Unary(_, operand) => collect_columns(operand, is_column, out),
        Expr::Call(..) | Expr::Array(_) | Expr::Conditional(..) | Expr::Computed(_) => false,
    }
}

/// Does this branch's generator declare a share — a quota whose denominator has to be the
/// branch's own rows? `percent=`, or a weighted choice in an advanced_regex.
pub fn gen_carries_share(gen: &Gen) -> bool {
    gen_carries_percent(gen) || gen_has_weighted_choice(gen)
}

/// `percent=` on the generator — the share the streaming engines refuse over a subset they
/// cannot number.
pub fn gen_carries_percent(gen: &Gen) -> bool {
    !gen.attr_or("percent", "").trim().is_empty()
}

/// A weighted choice `(?%{…})` in an advanced_regex.
pub fn gen_has_weighted_choice(gen: &Gen) -> bool {
    gen.gen_type == "advanced_regex"
        && advanced_regex::has_weighted_choice(gen.attr_or("value", ""))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn branches(conds: &[Option<&str>]) -> Vec<Branch> {
        conds
            .iter()
            .map(|c| Branch {
                if_expr: c.map(str::to_string),
                gen: Gen::default(),
            })
            .collect()
    }

    fn key_of(conds: &[Option<&str>], k: usize, columns: &[&str]) -> Option<(String, String)> {
        let values = |name: &str| match name {
            "G" => Some(vec!["M".to_string(), "F".to_string()]),
            "X" => Some(vec!["a".into(), "b".into(), "c".into()]),
            "T" => Some(vec!["a".into(), "a".into(), "b".into()]),
            _ => None,
        };
        if_branch_key(&branches(conds), k, values, |n| columns.contains(&n))
            .map(|key| (key.on, key.key))
    }

    fn pair(on: &str, key: &str) -> Option<(String, String)> {
        Some((on.to_string(), key.to_string()))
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
            assert_eq!(key_of(&[Some(cond)], 0, &["G"]), pair("G", "M"), "{cond}");
        }
    }

    #[test]
    fn a_later_branch_takes_what_the_earlier_ones_left() {
        let conds = [Some("X == 'a'"), Some("X != 'c'")];
        assert_eq!(key_of(&conds, 1, &["X"]), pair("X", "b"));
    }

    #[test]
    fn anything_but_one_value_of_one_column_is_unrankable() {
        // Two values, a second column, a call, a list, the fallback, an earlier branch on
        // another column, a value listed twice, a column with no known values.
        assert_eq!(key_of(&[Some("X == 'a' || X == 'b'")], 0, &["X"]), None);
        assert_eq!(
            key_of(&[Some("G == 'M' && X == 'a'")], 0, &["G", "X"]),
            None
        );
        assert_eq!(key_of(&[Some("abs(G) == 1")], 0, &["G"]), None);
        assert_eq!(key_of(&[Some("G in [M]")], 0, &["G"]), None);
        assert_eq!(key_of(&[Some("G == 'M'"), None], 1, &["G"]), None);
        assert_eq!(
            key_of(&[Some("X == 'a'"), Some("G == 'M'")], 1, &["G", "X"]),
            None
        );
        assert_eq!(key_of(&[Some("T == 'a'")], 0, &["T"]), None);
        assert_eq!(key_of(&[Some("A == 'a'")], 0, &["A"]), None);
        // A name that is no column is a bare word, so this reads no column at all.
        assert_eq!(key_of(&[Some("G == 'M'")], 0, &[]), None);
    }
}
