//! Can an expression leave its cell empty on some row? Asked by a typed output, before the first
//! row, about a `formula` and about a distribution parameter.
//!
//! Two ways lead there. A column the expression reads is empty on the row: the answer is then
//! empty too, whatever the rest says — unless `is_empty()` asked first, as
//! `is_empty(Age) ? 0 : Age` does. Or the answer is itself an empty text:
//! `Age > 65 ? 'senior' : ''`, and `at` and `join`, which answer so past the end of a list.

use super::chain::{arms_of, chain_of};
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
        Expr::Binary(..) => {
            let chain = chain_of(node);
            // The cells that hold something where the chain so far came out true, and where false.
            let mut held = filled_when(chain.first, true);
            let mut failed = filled_when(chain.first, false);
            reads(chain.first, columns)
                || chain.operators.into_iter().any(|next| {
                    // The right side of these two is read only when the left has not settled the
                    // answer.
                    let blank = match next.op {
                        "&&" => reads_where(&held, next.right, columns),
                        "||" => reads_where(&failed, next.right, columns),
                        _ => reads(next.right, columns),
                    };
                    held = match next.op {
                        "&&" => joined(&held, filled_when(next.right, true)),
                        _ => Vec::new(),
                    };
                    failed = match next.op {
                        "||" => joined(&failed, filled_when(next.right, false)),
                        _ => Vec::new(),
                    };
                    blank
                })
        }
        Expr::Unary(_, operand) => reads(operand, columns),
        Expr::Conditional(..) => {
            let (arms, otherwise) = arms_of(node);
            let mut seen = Vec::new();
            for (test, answer) in arms {
                let here = joined(&seen, filled_when(test, true));
                if reads_where(&seen, test, columns) || reads_where(&here, answer, columns) {
                    return true;
                }
                seen = joined(&seen, filled_when(test, false));
            }
            reads_where(&seen, otherwise, columns)
        }
        Expr::Array(items) => items.iter().any(|item| reads(item, columns)),
        _ => false,
    }
}

/// [`reads`], on the rows where these cells hold something, and the records they are of.
fn reads_where(filled: &[&str], node: &Expr, columns: &Columns<'_>) -> bool {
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
fn filled_when(test: &Expr, held: bool) -> Vec<&str> {
    match test {
        Expr::Unary(op, operand) if op == "!" => filled_when(operand, !held),
        Expr::Binary(..) => {
            let chain = chain_of(test);
            let mut cells = filled_when(chain.first, held);
            for next in chain.operators {
                // Any other operator says nothing of the cells below it.
                cells = if next.op == (if held { "&&" } else { "||" }) {
                    joined(&cells, filled_when(next.right, held))
                } else {
                    Vec::new()
                };
            }
            cells
        }
        Expr::Call(name, args) if !held && asks_about_cell(name, args) => match args.first() {
            Some(Expr::Name(cell) | Expr::Member(cell)) => vec![cell],
            _ => Vec::new(),
        },
        _ => Vec::new(),
    }
}

/// Each cell once: a long expression asks about the same few columns again and again.
fn joined<'e>(known: &[&'e str], more: Vec<&'e str>) -> Vec<&'e str> {
    let mut cells = known.to_vec();
    for cell in more {
        if !cells.contains(&cell) {
            cells.push(cell);
        }
    }
    cells
}

/// Is the value this expression hands back an empty text on some row?
fn answers_empty(node: &Expr) -> bool {
    match node {
        Expr::Str(text) => text.is_empty(),
        Expr::Conditional(..) => {
            let (arms, otherwise) = arms_of(node);
            arms.into_iter().any(|(_, answer)| answers_empty(answer)) || answers_empty(otherwise)
        }
        Expr::Call(name, args) if name == "prev" => args.iter().skip(1).any(answers_empty),
        Expr::Call(name, _) => name == "at" || name == "join",
        _ => false,
    }
}
