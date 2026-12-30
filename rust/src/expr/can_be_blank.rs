//! Can an expression leave its cell empty on some row? Asked by a typed output, before the first
//! row, about a `formula` and about a distribution parameter.
//!
//! Two ways lead there. A column the expression reads is empty on the row: the answer is then
//! empty too, whatever the rest says — unless `is_empty()` asked first, as
//! `is_empty(Age) ? 0 : Age` does. Or the answer is itself an empty text:
//! `Age > 65 ? 'senior' : ''`, and `at` and `join`, which answer so past the end of a list.

use super::evaluate::{asks_about_cell, LIST_TAKING, NEEDS_AN_ELEMENT};
use super::{parse, Expr};

pub struct Columns<'a> {
    /// Can the column of this name be empty? A word that is no column cannot.
    pub blank: &'a dyn Fn(&str) -> bool,
    /// Does the column hold a list? The list functions read its elements, not its text.
    pub list: &'a dyn Fn(&str) -> bool,
}

/// Can a column that `source` reads be empty on some row?
pub fn reads_blank(source: &str, columns: &Columns<'_>) -> bool {
    parse(source).is_ok_and(|node| reads(&node, columns))
}

/// The same, or can the answer itself be an empty text?
pub fn can_be_blank(source: &str, columns: &Columns<'_>) -> bool {
    parse(source).is_ok_and(|node| reads(&node, columns) || answers_empty(&node))
}

fn reads(node: &Expr, columns: &Columns<'_>) -> bool {
    match node {
        Expr::Name(name) => (columns.blank)(name),
        // `Gender.Male` asks whether the column Gender holds Male, so it reads Gender.
        Expr::Member(dotted) => {
            (columns.blank)(dotted)
                || dotted
                    .split_once('.')
                    .is_some_and(|(head, _)| (columns.blank)(head))
        }
        // `prev(X, 700)` answers with 700 where the row before had nothing.
        Expr::Call(name, args) if name == "prev" => {
            args.iter().skip(1).any(|arg| reads(arg, columns))
        }
        Expr::Call(name, args) if asks_about_cell(name, args) => false,
        Expr::Call(name, args) => {
            let listed = LIST_TAKING.contains(&name.as_str());
            let list_named = |arg: &'_ Expr| match arg {
                Expr::Name(list) | Expr::Member(list) if listed && (columns.list)(list) => {
                    Some(list.clone())
                }
                _ => None,
            };
            args.iter()
                .any(|arg| list_named(arg).is_none() && reads(arg, columns))
                // `sum` of no elements is 0; `max` of none has no answer, and the cell stays empty.
                || (NEEDS_AN_ELEMENT.contains(&name.as_str())
                    && args
                        .iter()
                        .all(|arg| list_named(arg).is_some_and(|list| (columns.blank)(&list))))
        }
        // The right side of these two is read only when the left has not settled the answer.
        Expr::Binary(op, left, right) if op == "&&" || op == "||" => {
            reads(left, columns) || reads_where(left, op == "&&", right, columns)
        }
        Expr::Binary(_, left, right) => reads(left, columns) || reads(right, columns),
        Expr::Unary(_, operand) | Expr::Computed(operand) => reads(operand, columns),
        Expr::Conditional(test, yes, no) => {
            reads(test, columns)
                || reads_where(test, true, yes, columns)
                || reads_where(test, false, no, columns)
        }
        Expr::Array(items) => items.iter().any(|item| reads(item, columns)),
        Expr::Num(_) | Expr::Int(_) | Expr::Str(_) | Expr::Bool(_) | Expr::Null => false,
    }
}

/// [`reads`], on the rows where `test` came out as `held`: the cells it found to hold something are
/// not empty there, nor are the records they are of.
fn reads_where(test: &Expr, held: bool, node: &Expr, columns: &Columns<'_>) -> bool {
    let mut filled = Vec::new();
    filled_when(test, held, &mut filled);
    let holds = |name: &str| {
        filled.iter().any(|cell| {
            cell.strip_prefix(name)
                .is_some_and(|rest| rest.is_empty() || rest.starts_with('.'))
        })
    };
    let blank = |name: &str| !holds(name) && (columns.blank)(name);
    let columns = Columns {
        blank: &blank,
        list: columns.list,
    };
    reads(node, &columns)
}

/// The cells that hold something on a row where `test` came out as `held`.
fn filled_when<'a>(test: &'a Expr, held: bool, filled: &mut Vec<&'a str>) {
    match test {
        Expr::Unary(op, operand) if op == "!" => filled_when(operand, !held, filled),
        Expr::Binary(op, left, right) if op == (if held { "&&" } else { "||" }) => {
            filled_when(left, held, filled);
            filled_when(right, held, filled);
        }
        Expr::Call(name, args) if !held && asks_about_cell(name, args) => {
            if let Some(Expr::Name(cell) | Expr::Member(cell)) = args.first() {
                filled.push(cell);
            }
        }
        _ => {}
    }
}

/// Is the value this expression hands back an empty text on some row?
fn answers_empty(node: &Expr) -> bool {
    match node {
        Expr::Str(text) => text.is_empty(),
        Expr::Conditional(_, yes, no) => answers_empty(yes) || answers_empty(no),
        Expr::Call(name, args) if name == "prev" => args.iter().skip(1).any(answers_empty),
        Expr::Call(name, _) => name == "at" || name == "join",
        _ => false,
    }
}
