//! The tiny expression language behind `if="..."`.
//!
//! Comparison (`== != < > <= >=`), logic (`&& || !`) and arithmetic (`+ - * /`)
//! over sequence values, numbers and quoted strings.
//!
//! The reference parses these with jsep, a JavaScript expression parser, so the
//! precedence table below is **jsep's** rather than one chosen here.
//! Reproducing it matters: an expression like `a == b && c` has to bind the same
//! way in every implementation or the engines disagree about which rows appear —
//! the kind of difference no test of a single value would catch.
//!
//! A bare word that names no sequence is its own value: `Gender == Male` works
//! without quoting "Male", which is how configs have always been written.

pub mod can_be_blank;
pub mod chain;
pub mod evaluate;
pub mod match_key;
pub mod moment;

use crate::engine::{invalid, EngineResult};
use crate::format::whitespace::is_space;
use crate::format::whitespace::Trimmed;

#[derive(Debug)]
pub enum Expr {
    Num(f64),
    /// A literal written as a whole number, kept as one. Forcing it to f64 here
    /// would lose the argument before anything could protect it:
    /// 9007199254740993 becomes 9007199254740992 and no later care puts the
    /// digit back.
    Int(i64),
    Str(String),
    Bool(bool),
    Null,
    Name(String),
    /// A dotted reference: a compound field, a value test, or a literal —
    /// resolved later.
    Member(String),
    Binary(String, Box<Expr>, Box<Expr>),
    Unary(String, Box<Expr>),
    /// `abs(x)` — a call on a bare name, with its arguments already parsed.
    Call(String, Vec<Expr>),
    /// `[US, CA, MX]` — only ever the right side of `in`.
    Array(Vec<Expr>),
    /// `a ? b : c` — picks a VALUE, which is then compared like any other.
    Conditional(Box<Expr>, Box<Expr>, Box<Expr>),
    /// `x[0]` — subscripting, which the evaluator does not implement.
    ///
    /// Parsed rather than rejected so the complaint can name what is
    /// unsupported. A parser stricter than the reference's turns "computed
    /// member access is not supported" into "syntax error", and the second says
    /// nothing about what to write instead.
    Computed(Box<Expr>),
}

/// jsep's binary precedence, verbatim. Higher binds tighter.
///
/// The bitwise and shift operators are here even though the engine implements
/// none of them, and that is the point: the reference parses whatever jsep
/// parses and then refuses the operator BY NAME. A parser that stopped at the
/// supported set answered `x & 1` with a syntax error pointing at the
/// ampersand, which tells the reader nothing about what to write instead.
fn precedence(op: &str) -> Option<u8> {
    Some(match op {
        "||" => 1,
        "&&" => 2,
        "|" => 3,
        "^" => 4,
        "&" => 5,
        "==" | "!=" | "===" | "!==" => 6,
        "<" | ">" | "<=" | ">=" => 7,
        "<<" | ">>" | ">>>" => 8,
        "+" | "-" => 9,
        "*" | "/" | "%" => 10,
        // A word operator rather than a symbol; `peek_operator` keeps it from
        // swallowing a sequence called "index".
        "in" => 7,
        _ => return None,
    })
}

/// Longest first, so `<=` is never read as `<` followed by a stray `=`, and
/// `&&` never as two `&`.
const OPERATORS: [&str; 21] = [
    ">>>", "===", "!==", "==", "!=", "<=", ">=", "&&", "||", "<<", ">>", "<", ">", "+", "-", "*",
    "/", "%", "&", "|", "^",
];

/// A hard ceiling on nesting. The parser recurses per `(`, so a generated `((((…))))` is a stack
/// overflow — which aborts the process — for the price of a text file. Real expressions nest a
/// handful. The scan is linear and quote-aware; the same ceiling lives in every implementation.
const MAX_EXPR_NESTING: usize = 32;

/// The character `\c` writes inside a string: a tab, a line break and the rest of the reference's
/// list, and any other character for itself.
fn escaped(c: char) -> char {
    match c {
        'n' => '\n',
        'r' => '\r',
        't' => '\t',
        'b' => '\u{8}',
        'f' => '\u{c}',
        'v' => '\u{b}',
        _ => c,
    }
}

/// How deep the expression goes. A level is a bracket, the middle of `? :`, and every sign after
/// the first in a row of them, `!!!V`. Terms side by side are not nested, however many there are,
/// and neither is a `? :` after another one's colon.
fn nesting_of(source: &str) -> usize {
    // The levels each bracket and each `?` still open has added.
    let mut open: Vec<usize> = Vec::new();
    let mut depth = 0usize;
    let mut deepest = 0usize;
    let mut signs = 0usize;
    let mut in_string: Option<char> = None;
    let mut escaped = false;
    for ch in source.chars() {
        if escaped {
            escaped = false;
            continue;
        }
        if let Some(quote) = in_string {
            if ch == '\\' {
                escaped = true;
            } else if ch == quote {
                in_string = None;
            }
            continue;
        }
        if is_space(ch) {
            continue;
        }
        if matches!(ch, '!' | '-' | '+' | '~') {
            signs += 1;
            deepest = deepest.max(depth + signs - 1);
            continue;
        }
        match ch {
            '\'' | '"' => in_string = Some(ch),
            '(' | '[' | '?' => {
                let levels = signs.max(1);
                open.push(levels);
                depth += levels;
                deepest = deepest.max(depth);
            }
            ')' | ']' | ':' => depth -= open.pop().unwrap_or(0),
            _ => {}
        }
        signs = 0;
    }
    deepest
}

pub fn parse(source: &str) -> EngineResult<Expr> {
    if nesting_of(source) > MAX_EXPR_NESTING {
        return invalid(&format!("nests deeper than {MAX_EXPR_NESTING} levels"));
    }
    // Nothing at all is no single expression either — the same sentence as two side by side,
    // as the reference's parser library reads an empty input: a list of no expressions.
    if source.trimmed().is_empty() {
        return invalid(NOT_ONE_EXPRESSION);
    }
    let mut parser = Parser {
        src: source.chars().collect(),
        pos: 0,
    };
    let result = parser.ternary(0)?;
    parser.skip_space();
    if parser.done() {
        return Ok(result);
    }
    // More text after a complete expression. Read on, `;` and `,` between them skipped, so what
    // cannot be read is named: only when the rest reads too is it "not one expression".
    while !parser.done() {
        if matches!(parser.peek(), Some(';' | ',')) {
            parser.pos += 1;
        } else {
            parser.ternary(0)?;
        }
        parser.skip_space();
    }
    invalid(NOT_ONE_EXPRESSION)
}

/// What the parser says when an expression is complete and the input is not — `A B`, `A , B`,
/// `A ;`, and the `A &gt; 5` an editor writes for `A > 5`.
///
/// Agreed here, beside the only place that writes it, so the validator can turn it into the
/// same sentence the other four implementations give without matching prose.
pub const NOT_ONE_EXPRESSION: &str = "this is not a single expression";

/// Whether `c` can start an operand: a prefix operator, a bracket, a string, a number or a name.
fn can_begin_operand(c: char) -> bool {
    matches!(c, '!' | '-' | '+' | '~' | '(' | '[' | '\'' | '"')
        || c.is_ascii_digit()
        || c == '.'
        || begins_name(c)
}

/// A letter, `_`, `$`, or anything outside ASCII that is no space: every script's letters and the
/// marks written on them, without asking a table of letters that each language keeps its own
/// edition of.
fn begins_name(c: char) -> bool {
    c.is_ascii_alphabetic() || c == '_' || c == '$' || (!c.is_ascii() && !is_space(c))
}

fn in_name(c: char) -> bool {
    begins_name(c) || c.is_ascii_digit()
}

/// Precedence climbing over a hand-written tokenizer.
struct Parser {
    src: Vec<char>,
    pos: usize,
}

impl Parser {
    fn done(&self) -> bool {
        self.pos >= self.src.len()
    }

    fn peek(&self) -> Option<char> {
        self.src.get(self.pos).copied()
    }

    fn skip_space(&mut self) {
        while self.peek().is_some_and(is_space) {
            self.pos += 1;
        }
    }

    fn starts_with(&self, word: &str) -> bool {
        word.chars()
            .enumerate()
            .all(|(i, c)| self.src.get(self.pos + i) == Some(&c))
    }

    /// `a ? b : c`, which binds looser than every binary operator.
    ///
    /// Wrapping the binary loop rather than living inside it is what makes
    /// `x > 1 ? a : b` read as `(x > 1) ? a : b` and not `x > (1 ? a : b)`.
    fn ternary(&mut self, min_precedence: u8) -> EngineResult<Expr> {
        let mut last = self.expression(min_precedence)?;
        // One arm after another: a ladder of `? :` is as long as its writer needs, and a call per
        // arm would end the process on a long one.
        let mut arms = Vec::new();
        self.skip_space();
        while self.peek() == Some('?') {
            self.pos += 1;
            let answer = self.ternary(0)?;
            self.skip_space();
            if self.peek() != Some(':') {
                // Named by what is missing and where, like every other parse failure.
                return invalid(&format!("Expected : at character {}", self.pos));
            }
            self.pos += 1;
            arms.push((last, answer));
            last = self.expression(0)?;
            self.skip_space();
        }
        Ok(arms.into_iter().rev().fold(last, |rest, (test, answer)| {
            Expr::Conditional(Box::new(test), Box::new(answer), Box::new(rest))
        }))
    }

    fn expression(&mut self, min_precedence: u8) -> EngineResult<Expr> {
        let mut left = self.unary_expr()?;
        loop {
            self.skip_space();
            let Some(op) = self.peek_operator() else {
                return Ok(left);
            };
            let p = precedence(op).expect("every operator has one");
            if p < min_precedence {
                return Ok(left);
            }
            self.pos += op.len();
            // Nothing that can begin an operand: named by the operator it is missing after, as
            // the reference names it — `A ==== a` is `===` followed by a stray `=`.
            self.skip_space();
            if self.peek().is_some_and(|c| !can_begin_operand(c)) {
                return invalid(&format!(
                    "Expected expression after {op} at character {}",
                    self.pos
                ));
            }
            // Left-associative: the right operand stops at anything this loop
            // can handle.
            //
            // A missing right operand is named by the OPERATOR it is missing after: a reader
            // with `if="A >= "` needs to know which half is gone, not that something ended.
            let right = match self.expression(p + 1) {
                Ok(right) => right,
                Err(e) if e.message().starts_with("Expected expression at character ") => {
                    let at = e.message().rsplit(' ').next().unwrap_or("0").to_string();
                    return invalid(&format!("Expected expression after {op} at character {at}"));
                }
                Err(e) => return Err(e),
            };
            left = Expr::Binary(op.to_string(), Box::new(left), Box::new(right));
        }
    }

    fn unary_expr(&mut self) -> EngineResult<Expr> {
        self.skip_space();
        if let Some(c) = self.peek() {
            if c == '!' && !self.starts_with("!=") {
                self.pos += 1;
                return Ok(Expr::Unary("!".to_string(), Box::new(self.unary_expr()?)));
            }
            if c == '+' || (c == '-' && !self.is_number_start()) {
                self.pos += 1;
                return Ok(Expr::Unary(c.to_string(), Box::new(self.unary_expr()?)));
            }
            // `~` parses and then fails validation, rather than failing to
            // parse. The reference's expression library accepts it too, and both
            // have to refuse the same configs for the same stated reason —
            // "unsupported operator" says more than "syntax error" does.
            if c == '~' {
                self.pos += 1;
                return Ok(Expr::Unary("~".to_string(), Box::new(self.unary_expr()?)));
            }
        }
        self.primary()
    }

    /// A leading `-` belongs to the number when a digit follows it directly.
    fn is_number_start(&self) -> bool {
        self.src.get(self.pos + 1).is_some_and(char::is_ascii_digit)
    }

    fn primary(&mut self) -> EngineResult<Expr> {
        self.skip_space();
        let Some(c) = self.peek() else {
            // Named by WHERE the expression ran out. The caller — the binary loop — knows which
            // operator the value was missing after and turns this into "Expected expression
            // after >= at character 4"; on its own it is still an answer, and the reference
            // words it the same way.
            return invalid(&format!("Expected expression at character {}", self.pos));
        };

        if c == '(' {
            self.pos += 1;
            let inner = match self.ternary(0) {
                Ok(inner) => inner,
                Err(e) if e.message().starts_with("Expected expression at character ") => {
                    return invalid(&format!("Unclosed ( at character {}", self.src.len()));
                }
                Err(e) => return Err(e),
            };
            self.skip_space();
            if self.peek().is_none() {
                return invalid(&format!("Unclosed ( at character {}", self.src.len()));
            }
            if self.peek() != Some(')') {
                return invalid(&format!("Expected ) at character {}", self.pos));
            }
            self.pos += 1;
            return Ok(inner);
        }

        if c == '[' {
            self.pos += 1;
            let items = self.listed(']')?;
            return Ok(Expr::Array(items));
        }

        if c == '\'' || c == '"' {
            return self.string_literal(c);
        }

        if c.is_ascii_digit() || c == '.' || (c == '-' && self.is_number_start()) {
            return self.number_literal();
        }

        if begins_name(c) {
            let mut value = self.word()?;
            self.skip_space();
            // A call, but only on a bare name: `abs(x)` and never `obj.method(x)`.
            // The reference restricts it the same way, and the validator says so
            // with a position.
            if let Expr::Name(name) = &value {
                if self.peek() == Some('(') {
                    let name = name.clone();
                    self.pos += 1;
                    let args = self.listed(')')?;
                    self.skip_space();
                    return Ok(Expr::Call(name, args));
                }
            }
            // A subscript parses and then fails validation, so the complaint can
            // say which construct is unsupported rather than only where the
            // parser stopped.
            while self.peek() == Some('[') {
                self.pos += 1;
                self.expression(0)?;
                self.skip_space();
                if self.peek() != Some(']') {
                    return invalid(&format!("Unclosed [ at character {}", self.pos));
                }
                self.pos += 1;
                self.skip_space();
                value = Expr::Computed(Box::new(value));
            }
            return Ok(value);
        }

        // A character nothing can begin with, named as the reference's parser names it.
        invalid(&format!("Unexpected \"{c}\" at character {}", self.pos))
    }

    fn string_literal(&mut self, quote: char) -> EngineResult<Expr> {
        self.pos += 1;
        let mut result = String::new();
        while let Some(c) = self.peek() {
            if c == quote {
                self.pos += 1;
                return Ok(Expr::Str(result));
            }
            let mut ch = c;
            if ch == '\\' && self.pos + 1 < self.src.len() {
                self.pos += 1;
                ch = escaped(self.src[self.pos]);
            }
            result.push(ch);
            self.pos += 1;
        }
        invalid(&format!(
            "Unclosed quote after \"{result}\" at character {}",
            self.pos
        ))
    }

    /// The values up to `close`, a comma between every two.
    fn listed(&mut self, close: char) -> EngineResult<Vec<Expr>> {
        let mut values = Vec::new();
        self.skip_space();
        if self.peek() == Some(close) {
            self.pos += 1;
            return Ok(values);
        }
        loop {
            self.skip_space();
            if self.done() {
                return invalid(&format!("Expected {close} at character {}", self.pos));
            }
            values.push(self.ternary(0)?);
            self.skip_space();
            match self.peek() {
                None => return invalid(&format!("Expected {close} at character {}", self.pos)),
                Some(',') => self.pos += 1,
                Some(c) if c == close => {
                    self.pos += 1;
                    return Ok(values);
                }
                Some(_) => return invalid(&format!("Expected comma at character {}", self.pos)),
            }
        }
    }

    fn digits(&mut self) {
        while self.peek().is_some_and(|c| c.is_ascii_digit()) {
            self.pos += 1;
        }
    }

    /// The text from `start` to the character that could not be read, with it.
    fn up_to_here(&self, start: usize) -> String {
        self.src[start..self.src.len().min(self.pos + 1)]
            .iter()
            .collect()
    }

    /// A number: digits, one point, an exponent. What stands against it has to be no name.
    fn number_literal(&mut self) -> EngineResult<Expr> {
        let start = self.pos;
        if self.peek() == Some('-') {
            self.pos += 1;
        }
        let digits_from = self.pos;
        self.digits();
        if self.peek() == Some('.') {
            self.pos += 1;
            self.digits();
        }
        if self.src[digits_from..self.pos] == ['.'] {
            return invalid(&format!("Unexpected period at character {}", self.pos));
        }
        if matches!(self.peek(), Some('e' | 'E')) {
            self.pos += 1;
            if matches!(self.peek(), Some('+' | '-')) {
                self.pos += 1;
            }
            let exponent_from = self.pos;
            self.digits();
            if self.pos == exponent_from {
                return invalid(&format!(
                    "Expected exponent ({}) at character {}",
                    self.up_to_here(digits_from),
                    self.pos
                ));
            }
        }
        if self.peek().is_some_and(begins_name) {
            return invalid(&format!(
                "Variable names cannot start with a number ({}) at character {}",
                self.up_to_here(digits_from),
                self.pos
            ));
        }
        if self.peek() == Some('.') {
            return invalid(&format!("Unexpected period at character {}", self.pos));
        }
        let text: String = self.src[start..self.pos].iter().collect();
        match text.parse::<f64>() {
            Ok(n) => {
                // Digits and an optional sign, nothing else: a point or an
                // exponent means the author wrote a fraction and meant one.
                let body = text.strip_prefix(['+', '-']).unwrap_or(&text);
                if !body.is_empty() && body.bytes().all(|b| b.is_ascii_digit()) {
                    if let Ok(whole) = text.parse::<i64>() {
                        return Ok(Expr::Int(whole));
                    }
                }
                Ok(Expr::Num(n))
            }
            Err(_) => invalid(&format!("if expression: \"{text}\" is not a number")),
        }
    }

    fn word(&mut self) -> EngineResult<Expr> {
        let mut parts = vec![self.identifier()?];
        while self.peek() == Some('.') {
            self.pos += 1;
            parts.push(self.identifier()?);
        }

        if parts.len() == 1 {
            return Ok(match parts[0].as_str() {
                "true" => Expr::Bool(true),
                "false" => Expr::Bool(false),
                "null" => Expr::Null,
                _ => Expr::Name(parts.remove(0)),
            });
        }
        Ok(Expr::Member(parts.join(".")))
    }

    fn identifier(&mut self) -> EngineResult<String> {
        let start = self.pos;
        if !self.peek().is_some_and(begins_name) {
            return invalid(&format!(
                "Unexpected {} at character {}",
                self.up_to_here(start),
                self.pos
            ));
        }
        while self.peek().is_some_and(in_name) {
            self.pos += 1;
        }
        Ok(self.src[start..self.pos].iter().collect())
    }

    fn peek_operator(&self) -> Option<&'static str> {
        // `in` is a WORD, so it counts only when what surrounds it cannot
        // continue an identifier — otherwise a sequence called "index" would be
        // read as the operator followed by "dex".
        if self.starts_with("in") {
            let is_word = |c: Option<&char>| c.is_some_and(|ch| in_name(*ch));
            let after_ok = !is_word(self.src.get(self.pos + 2));
            let before_ok = self.pos == 0 || !is_word(self.src.get(self.pos - 1));
            if after_ok && before_ok {
                return Some("in");
            }
        }
        OPERATORS.into_iter().find(|op| self.starts_with(op))
    }
}
