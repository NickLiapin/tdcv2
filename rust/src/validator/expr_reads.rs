//! What an expression reads: which of its words are columns, and which are just words.
//!
//! TDC lets a bare word stand for its own text — `if="Gender == Male"`,
//! `expr="BMI > 25 ? over : normal"` — so an unknown name is not an error everywhere. WHERE it
//! stands decides. Arithmetic, a function's argument, the left of a comparison, the test of a
//! ternary: a NAME, and one that is no column is a typo. The right of a comparison and the
//! branches of a ternary: a WORD, when no column has that name.
//!
//! The second half is what the checks here watch. `N > 5 ? Pricee : 0` prints the word "Pricee" on
//! half the rows, which is right if it is a label and wrong if it is a typo for `Price`; TDC330
//! says which reading the run takes. And a record — a compound, a pool reference, a pool with a
//! lifetime — is never a word: `LP.zz` where LP has no such field used to be read as the five
//! characters "LP.zz", and `count()` of them is one.

use std::collections::{BTreeMap, BTreeSet};

use super::ROW_BUILTINS;
use crate::errors::{closest_match, closest_match_within, did_you_mean, Diagnostic};
use crate::expr::chain::{arms_of, chain_of, Operator};
use crate::expr::Expr;
use crate::parser::lexer::Pos;

/// One name or word of an expression.
#[derive(Clone, Debug)]
pub struct Read {
    /// As it is written: `Price`, `Lines.total`.
    pub text: String,
    /// The column this word is compared with, when there is exactly that on the other side.
    pub beside: Option<String>,
    /// A bare word right of `==` or `!=`: the text to match, whatever else has that name.
    pub matched: bool,
}

impl Read {
    /// The part before the first dot.
    pub fn root(&self) -> &str {
        self.text.split('.').next().unwrap_or(&self.text)
    }
}

/// The names an expression can see, and what is known about them.
pub struct VisibleNames<'a> {
    /// Every declared name, fields included, in the order declared.
    pub declared: &'a [String],
    /// Of those, the ones that have fields and no value of their own.
    pub records: &'a BTreeSet<String>,
    /// The columns whose values the config writes down.
    pub finite_values: &'a BTreeMap<String, Vec<String>>,
}

impl VisibleNames<'_> {
    fn declares(&self, name: &str) -> bool {
        self.declared.iter().any(|n| n == name)
    }

    /// The fields of `root` when it is a record; `None` for a column, a word and an unknown name.
    fn fields_of(&self, root: &str) -> Option<Vec<String>> {
        // A pool with a lifetime is no sequence: only its fields are declared, never its name.
        if !self.records.contains(root) && self.declares(root) {
            return None;
        }
        let mut fields: Vec<String> = Vec::new();
        for name in self.declared {
            let field = name.strip_prefix(root).and_then(|n| n.strip_prefix('.'));
            // Two members of one name are TDC032's to report; here the name is said once.
            if let Some(field) = field.filter(|f| !fields.iter().any(|known| known == f)) {
                fields.push(field.to_string());
            }
        }
        (!fields.is_empty()).then_some(fields)
    }
}

/// Where a complaint about a read goes, and the attribute as the message names it.
#[derive(Clone, Copy)]
pub struct Site<'a> {
    pub attribute: &'a str,
    pub at: Pos,
}

/// Operators whose right side may be a bare word rather than a name.
pub fn is_comparison(op: &str) -> bool {
    matches!(op, "==" | "!=" | "===" | "!==" | "<" | ">" | "<=" | ">=")
}

/// The name a node spells, or `None` when it spells none (`a.b[0]` is TDC103's business).
pub fn read_of(node: &Expr, beside: Option<&str>) -> Option<Read> {
    match node {
        Expr::Name(text) | Expr::Member(text) => Some(Read {
            text: text.clone(),
            beside: beside.map(str::to_string),
            matched: false,
        }),
        _ => None,
    }
}

/// The bare word an equality matches a value of the row with, or `None` when there is none.
/// A number written out is never equal to a word.
pub fn matched_word(op: &str, left: &Expr, right: &Expr) -> Option<Read> {
    let reads = matches!(left, Expr::Name(_) | Expr::Member(_) | Expr::Call(..));
    match right {
        Expr::Name(word) if reads && matches!(op, "==" | "!=" | "===" | "!==") => Some(Read {
            text: word.clone(),
            beside: compared_column(left).map(str::to_string),
            matched: true,
        }),
        _ => None,
    }
}

/// The plain column name on the other side of a comparison.
pub fn compared_column(node: &Expr) -> Option<&str> {
    match node {
        Expr::Name(name) => Some(name),
        _ => None,
    }
}

/// Every name and word of an expression whose VALUE is wanted — `expr=` and a distribution's
/// parameters. A condition sorts its own: there `starts_with(Name, Pan)` has a word in it.
#[derive(Default)]
pub struct Reads {
    pub names: Vec<Read>,
    pub words: Vec<Read>,
}

pub fn reads_of(root: &Expr) -> Reads {
    let mut reads = Reads::default();
    reads.walk(root, false, None);
    reads
}

impl Reads {
    fn walk(&mut self, node: &Expr, word: bool, beside: Option<&str>) {
        match node {
            Expr::Name(_) | Expr::Member(_) => {
                if let Some(read) = read_of(node, beside) {
                    add(
                        if word {
                            &mut self.words
                        } else {
                            &mut self.names
                        },
                        read,
                    );
                }
            }
            Expr::Binary(..) => {
                let chain = chain_of(node);
                self.walk(chain.first, false, None);
                let last = chain.operators.len() - 1;
                for (index, Operator { op, left, right }) in chain.operators.into_iter().enumerate()
                {
                    if let Some(matched) = matched_word(op, left, right) {
                        add(&mut self.words, matched);
                        continue;
                    }
                    let compare = is_comparison(op);
                    let beside = compare.then(|| compared_column(left)).flatten();
                    // What stands on the left of an operator is a value, even where a word is
                    // wanted.
                    self.walk(right, compare || (word && index == last), beside);
                }
            }
            Expr::Unary(_, operand) => self.walk(operand, word, None),
            Expr::Conditional(..) => {
                let (arms, otherwise) = arms_of(node);
                for (test, answer) in arms {
                    self.walk(test, false, None);
                    self.walk(answer, true, None);
                }
                self.walk(otherwise, true, None);
            }
            Expr::Call(_, args) => {
                for arg in args {
                    self.walk(arg, false, None);
                }
            }
            // The elements of a [list] are values by definition: nothing in one is a typo.
            _ => {}
        }
    }
}

/// Each spelling once, where it first stood and beside what it last did.
fn add(reads: &mut Vec<Read>, read: Read) {
    match reads.iter_mut().find(|r| r.text == read.text) {
        Some(seen) => *seen = read,
        None => reads.push(read),
    }
}

/// What is known about one read.
pub enum Verdict {
    /// A declared column, or a record's own field: nothing else is asked about it.
    Settled,
    /// TDC215: a record read as if it were a value, or by a field it does not have.
    Refused(Diagnostic),
    /// Not a record's business.
    Open,
}

pub fn judge(read: &Read, names: &VisibleNames, site: Site) -> Verdict {
    if names.declares(&read.text) && !names.records.contains(&read.text) {
        return Verdict::Settled;
    }
    let root = read.root();
    let Some(fields) = names.fields_of(root) else {
        return Verdict::Open;
    };
    let attribute = site.attribute;
    if read.text == root {
        // `Gender == Male` beside a record called Male asks about the word, and reads it. Only a
        // column known never to hold it leaves the record as what was meant.
        let held = read
            .beside
            .as_ref()
            .and_then(|c| names.finite_values.get(c));
        if read.matched && held.is_none_or(|values| values.contains(&read.text)) {
            return Verdict::Settled;
        }
        let whole: Vec<String> = fields.iter().map(|f| format!("{root}.{f}")).collect();
        return Verdict::Refused(Diagnostic::error(
            "TDC215",
            format!("\"{root}\" in {attribute}= has no value of its own — it is a group of fields"),
            &format!("Read one of them: {}.", whole.join(", ")),
            site.at,
        ));
    }
    let near = closest_match(&read.text[root.len() + 1..], &fields);
    Verdict::Refused(
        Diagnostic::error(
            "TDC215",
            format!(
                "\"{}\" in {attribute}= is not a field of \"{root}\"",
                read.text
            ),
            &format!("Fields of \"{root}\": {}.", fields.join(", ")),
            site.at,
        )
        .suggesting(did_you_mean(&if near.is_empty() {
            near
        } else {
            format!("{root}.{near}")
        })),
    )
}

/// A word that stands where text may be meant: a record's name or a field it lacks is refused
/// there too, and a word one slip away from a column is worth a warning.
pub fn judge_word(read: &Read, names: &VisibleNames, site: Site) -> Option<Diagnostic> {
    match judge(read, names, site) {
        Verdict::Settled => None,
        Verdict::Refused(complaint) => Some(complaint),
        Verdict::Open => near_column_warning(read, names, site),
    }
}

/// TDC330: a word read as text that looks like a column misspelled. A warning — it may be a label.
pub fn near_column_warning(read: &Read, names: &VisibleNames, site: Site) -> Option<Diagnostic> {
    // Where the other side's values are written down they answer the question: the word is one of
    // them, or TDC216 says it never comes up.
    if read
        .beside
        .as_ref()
        .is_some_and(|column| names.finite_values.contains_key(column))
    {
        return None;
    }
    let word = &read.text;
    let near = near_column(word, names)?;
    Some(
        Diagnostic::warning(
            "TDC330",
            format!(
                "\"{word}\" in {}= names no column, so it is read as the text \"{word}\"",
                site.attribute
            ),
            &format!(
                "For the column, write {near}. If the word itself is meant, quote it — '{word}' — \
                 and this warning goes away."
            ),
            site.at,
        )
        .suggesting(did_you_mean(&near)),
    )
}

/// The column a word is one slip away from.
///
/// Closer than the usual "did you mean", which is asked about a name already known to be wrong and
/// may guess freely. Here the word is probably right: three edits turn `Male` into `Age`, and one
/// turns `Mc` into nothing like `N`. So one slip for a short word — a letter too many, too few or
/// wrong, or two neighbours swapped — two for a longer one, and in a word of one or two letters
/// only the case.
fn near_column(word: &str, names: &VisibleNames) -> Option<String> {
    let known = || {
        names
            .declared
            .iter()
            .map(String::as_str)
            .chain(ROW_BUILTINS)
    };
    if known().any(|n| n == word) {
        return None;
    }
    let dotted = word.contains('.');
    let columns: Vec<String> = known()
        .filter(|n| n.contains('.') == dotted && !names.records.contains(*n))
        .map(str::to_string)
        .collect();
    let letters = word.encode_utf16().count();
    if letters < 3 {
        let lower = word.to_lowercase();
        return columns.into_iter().find(|n| n.to_lowercase() == lower);
    }
    if let Some(swapped) = columns.iter().find(|n| neighbours_swapped(word, n)) {
        return Some(swapped.clone());
    }
    let near = closest_match_within(word, &columns, if letters < 5 { 1 } else { 2 });
    (!near.is_empty()).then_some(near)
}

fn neighbours_swapped(a: &str, b: &str) -> bool {
    let a: Vec<char> = a.chars().collect();
    let b: Vec<char> = b.chars().collect();
    let i = a.iter().zip(&b).take_while(|(x, y)| x == y).count();
    i + 1 < a.len()
        && i + 1 < b.len()
        && a[i] == b[i + 1]
        && a[i + 1] == b[i]
        && a[i + 2..] == b[i + 2..]
}
