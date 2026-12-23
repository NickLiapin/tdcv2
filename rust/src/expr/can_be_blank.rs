//! Can an expression leave its cell empty on some row? Asked by a typed output, before the first
//! row, about a `formula` and about a distribution parameter.
//!
//! Two ways lead there. A column the expression reads is empty on the row: the answer is then
//! empty too, whatever the rest says. Or the answer is itself an empty text:
//! `Age > 65 ? 'senior' : ''`, and `at` and `join`, which answer so past the end of a list.

use super::evaluate::{LIST_TAKING, NEEDS_AN_ELEMENT};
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
        Expr::Call(name, args) => {
            let listed = LIST_TAKING.contains(&name.as_str());
            let needs_element = NEEDS_AN_ELEMENT.contains(&name.as_str());
            args.iter().enumerate().any(|(i, arg)| match arg {
                // `sum` of no elements is 0; `max` of none has no answer, and the cell stays empty.
                Expr::Name(list) | Expr::Member(list) if listed && (columns.list)(list) => {
                    i == 0 && needs_element && (columns.blank)(list)
                }
                _ => reads(arg, columns),
            })
        }
        Expr::Binary(_, left, right) => reads(left, columns) || reads(right, columns),
        Expr::Unary(_, operand) | Expr::Computed(operand) => reads(operand, columns),
        Expr::Conditional(test, yes, no) => {
            reads(test, columns) || reads(yes, columns) || reads(no, columns)
        }
        Expr::Array(items) => items.iter().any(|item| reads(item, columns)),
        Expr::Num(_) | Expr::Int(_) | Expr::Str(_) | Expr::Bool(_) | Expr::Null => false,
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
