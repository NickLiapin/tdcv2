//! A pool named where a column belongs.
//!
//! `<pool name="Doctors" count="30">` is a table the rows draw from. No row has a `Doctors`, so an
//! expression that names it reads the word: `count(Doctors)` and `count(Doctors.age)` were one on
//! every row, and the condition around them always true or always false. A pool with a lifetime is
//! different — its fields are columns of the row — and answers through [`super::expr_reads::judge`].
//!
//! Only where a word cannot be meant: a dotted name, or the subject of a function that reads a
//! list. `Role == Doctors` may well be about the word.

use super::expr_reads::{Read, Site};
use crate::errors::Diagnostic;
use crate::expr::Expr;

/// The functions whose first argument is a list.
const LIST_READING_FUNCTIONS: [&str; 7] =
    ["at", "count", "join", "mean", "median", "stddev", "sum"];

/// These range over every argument, a list by its elements.
const LIST_OR_VALUES_FUNCTIONS: [&str; 2] = ["max", "min"];

/// The arguments the function `name` reads as lists where they are lists: the first so many.
pub(super) fn list_subjects<'n>(name: &str, args: &'n [Expr]) -> &'n [Expr] {
    let many = if LIST_OR_VALUES_FUNCTIONS.contains(&name) {
        args.len()
    } else {
        usize::from(LIST_READING_FUNCTIONS.contains(&name))
    };
    &args[..many.min(args.len())]
}

/// TDC215 for such a name, in the words a condition has for any name nobody declared.
pub(super) fn judge(read: &Read, listed: bool, tables: &[&str], site: Site) -> Option<Diagnostic> {
    let (text, root) = (&read.text, read.root());
    if !tables.contains(&root) || (text == root && !listed) {
        return None;
    }
    Some(Diagnostic::error(
        "TDC215",
        format!(
            "\"{text}\" is not a declared sequence — the condition reads it as the literal text \
             \"{text}\""
        ),
        &format!(
            "\"{root}\" is a pool, a table the rows draw from. Draw a member in a <sequence> with \
             <gen type=\"pool\" value=\"{root}\"/>, and read a field of that sequence."
        ),
        site.at,
    ))
}
