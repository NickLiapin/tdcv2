//! Turning TDC source text into a parse tree.
//!
//! The grammar lives in `../grammar`, the same two files every other
//! implementation generates its parser from. Keeping one grammar is what stops
//! the languages slowly accepting different dialects of the same thing — so
//! this parser is written *from* those files, rule by rule, rather than
//! designed afresh.
//!
//! Syntax errors are collected, never printed. A config that half-parsed would
//! produce data that looks plausible and is not what was asked for, so the
//! caller decides what to do with them.

pub mod ast;
pub mod config_builder;
mod empty_tags;
pub mod lexer;
pub mod paired_data;

use ast::{Attr, Document, Element, Kind};
use lexer::{Pos, Tok, Token};

/// One syntax error, with the position a person can act on.
#[derive(Clone, Debug)]
pub struct SyntaxProblem {
    pub line: i32,
    pub column: i32,
    pub message: String,
}

impl std::fmt::Display for SyntaxProblem {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}:{} {}", self.line, self.column, self.message)
    }
}

/// A parse tree plus whatever went wrong producing it.
#[derive(Debug)]
pub struct ParseResult {
    pub tree: Document,
    pub problems: Vec<SyntaxProblem>,
}

impl ParseResult {
    pub fn ok(&self) -> bool {
        self.problems.is_empty()
    }
}

/// Parse a config, collecting syntax errors rather than printing them.
pub fn parse(source: &str) -> ParseResult {
    let rewritten = paired_data::preprocess(source);
    let lexed = lexer::tokenize(&rewritten.source);

    // The lexer's complaints wait for the parser to reach the token that found them, as they
    // do where the parser pulls its lexer: the two kinds come out in one order, the order the
    // reading met them in.
    let pending: std::collections::VecDeque<(usize, SyntaxProblem)> = lexed
        .errors
        .into_iter()
        .zip(lexed.error_tokens)
        .map(|(e, token)| {
            (
                token,
                SyntaxProblem {
                    line: e.pos.line,
                    column: e.pos.column,
                    message: e.message,
                },
            )
        })
        .collect();

    let mut said: Vec<SyntaxProblem> = Vec::new();
    let mut p = Parser {
        tokens: lexed.tokens,
        at: 0,
        depth: 0,
        gave_up: false,
        depth_abort: false,
        recovering: false,
        fetched: std::cell::Cell::new(0),
        pending,
        mismatch: None,
        problems: &mut said,
    };
    let mut tree = p.document();
    let mismatch = p.mismatch.take();
    // Past the nesting ceiling the reading stops, and so does the lexer behind it.
    if !p.depth_exceeded() && mismatch.is_none() {
        p.flush(usize::MAX);
    }
    tree.comments = lexed.comments;
    empty_tags::open_empty_tags(&mut tree.elements);

    // Ahead of the lexer's own, because they were found ahead of it: a config
    // whose paired tags do not line up is misread from that point on, and the
    // first thing said about it should say why.
    let mut problems: Vec<SyntaxProblem> = rewritten.problems;
    match mismatch {
        // Everything said past a misplaced closing tag reads a tree that has already gone
        // wrong; what was said before it is about a part the mismatch had not reached.
        Some(mismatch) => {
            let at = (mismatch.line, mismatch.column);
            problems.extend(said.into_iter().filter(|p| (p.line, p.column) < at));
            problems.push(mismatch);
        }
        None => problems.extend(said),
    }
    ParseResult { tree, problems }
}

/// A hard ceiling on element nesting. The parser recurses once per nested
/// element, so input depth IS stack depth: a runaway document must be refused,
/// not parsed until the stack gives out — which in Rust aborts the process.
/// Real configs nest a handful of levels.
const MAX_ELEMENT_DEPTH: usize = 64;

struct Parser<'a> {
    tokens: Vec<Token>,
    at: usize,
    depth: usize,
    /// Set when nothing past this point can be judged any more — the nesting
    /// ceiling, or input that simply ran out. One refusal is the whole story;
    /// everything after it would be noise.
    gave_up: bool,
    /// Set when the nesting ceiling stopped the reading.
    depth_abort: bool,
    /// After a token the reading could not place, until one it can: what is said in between
    /// is the same mistake seen again.
    recovering: bool,
    /// The furthest token the reading has looked at — how far the lexer has been pulled.
    fetched: std::cell::Cell<usize>,
    /// The lexer's complaints not yet said, each with the token whose lexing found it.
    pending: std::collections::VecDeque<(usize, SyntaxProblem)>,
    /// The first closing tag that names another element than the one it closes.
    mismatch: Option<SyntaxProblem>,
    problems: &'a mut Vec<SyntaxProblem>,
}

impl Parser<'_> {
    /// The token `ahead` places past the current one has been looked at.
    fn see(&self, ahead: usize) {
        let index = (self.at + ahead).min(self.tokens.len() - 1);
        self.fetched.set(self.fetched.get().max(index));
    }

    fn peek(&self) -> &Tok {
        self.see(0);
        &self.tokens[self.at.min(self.tokens.len() - 1)].tok
    }

    /// The token after the current one.
    fn peek_second(&self) -> &Tok {
        self.see(1);
        &self.tokens[(self.at + 1).min(self.tokens.len() - 1)].tok
    }

    fn pos(&self) -> Pos {
        self.see(0);
        self.tokens[self.at.min(self.tokens.len() - 1)].pos
    }

    /// Say the lexer's complaints found while lexing up to token `upto`.
    fn flush(&mut self, upto: usize) {
        while self
            .pending
            .front()
            .is_some_and(|(token, _)| *token <= upto)
        {
            if let Some((_, problem)) = self.pending.pop_front() {
                self.problems.push(problem);
            }
        }
    }

    fn depth_exceeded(&self) -> bool {
        self.depth_abort
    }

    /// How far choosing between `<x …>` and `<x …/>` reads: through the start tag to its `>`
    /// or `/>`, or to the first token that cannot belong to one.
    fn predict_tag(&self) {
        let mut i = self.at + 1;
        let tok = |i: usize| &self.tokens[i.min(self.tokens.len() - 1)].tok;
        if matches!(self.tokens[self.at.min(self.tokens.len() - 1)].tok, Tok::Lt) {
            if !matches!(tok(i), Tok::Name(_)) {
                self.see(i - self.at);
                return;
            }
            i += 1;
        }
        loop {
            match tok(i) {
                Tok::Name(_) => {
                    if !matches!(tok(i + 1), Tok::Eq) {
                        self.see(i + 1 - self.at);
                        return;
                    }
                    if !matches!(tok(i + 2), Tok::Str(_)) {
                        self.see(i + 2 - self.at);
                        return;
                    }
                    i += 3;
                }
                _ => {
                    self.see(i - self.at);
                    return;
                }
            }
        }
    }

    /// Where the token just consumed began.
    ///
    /// An element's `end`. The START of its closing token rather than the end is
    /// enough for the one question that field answers — whether a comment sits
    /// inside the element — because nothing can sit inside a closing token.
    fn last_pos(&self) -> Pos {
        self.tokens[self.at.saturating_sub(1).min(self.tokens.len() - 1)].pos
    }

    fn bump(&mut self) -> Tok {
        self.see(0);
        let tok = self.tokens[self.at.min(self.tokens.len() - 1)].tok.clone();
        if self.at < self.tokens.len() - 1 {
            self.at += 1;
        }
        // Consuming a token is what makes the next one the current one.
        self.see(0);
        tok
    }

    fn error(&mut self, message: impl Into<String>) {
        if self.gave_up || self.recovering {
            return;
        }
        let pos = self.pos();
        self.flush(self.fetched.get());
        self.problems.push(SyntaxProblem {
            line: pos.line,
            column: pos.column,
            message: message.into(),
        });
    }

    /// `document : element* EOF ;`
    ///
    /// What does not start an element is recovered from as the reference's parser recovers:
    /// before the first element, one stray token in front of something that can follow is
    /// stepped over, and anything more abandons the document; after an element, a run of
    /// stray tokens is one complaint, skipped up to the next element.
    fn document(&mut self) -> Document {
        let mut elements = Vec::new();
        let mut first = true;
        loop {
            let starts =
                |tok: &Tok| matches!(tok, Tok::Lt | Tok::DataTagOpen | Tok::MapTagOpen | Tok::Eof);
            if !starts(self.peek()) {
                let stray = self.describe(self.peek());
                if self.recovering {
                    // Still recovering from a mistake inside the element before: nothing more
                    // is said, and nothing more is read.
                    self.skip_to_end();
                    break;
                }
                if first {
                    if starts(self.peek_second()) {
                        self.error(format!("extraneous input {stray} expecting an element"));
                        self.bump();
                    } else {
                        self.error(format!("mismatched input {stray} expecting an element"));
                        self.skip_to_end();
                        break;
                    }
                } else {
                    self.error(format!("extraneous input {stray} expecting an element"));
                    while !starts(self.peek()) {
                        self.bump();
                    }
                }
            }
            if matches!(self.peek(), Tok::Eof) {
                break;
            }
            match self.element() {
                Some(el) => elements.push(el),
                None => break,
            }
            first = false;
        }
        Document {
            elements,
            comments: Vec::new(),
        }
    }

    /// Step over everything that is left.
    fn skip_to_end(&mut self) {
        while !matches!(self.peek(), Tok::Eof) {
            self.bump();
        }
    }

    /// `</gen>` to `gen`. The lexer only ever builds an `EndTag` from a well
    /// formed `</name>`, so the trimming cannot fail — but it stays total
    /// rather than indexing, because a panic here would be a parser crash on
    /// input a user typed.
    fn closing_name(text: &str) -> &str {
        text.strip_prefix("</")
            .and_then(|rest| rest.strip_suffix('>'))
            .unwrap_or(text)
    }

    fn describe(&self, tok: &Tok) -> String {
        match tok {
            Tok::Eof => "'<EOF>'".to_string(),
            Tok::EndTag(text) => format!("'{text}'"),
            Tok::Name(text) => format!("'{text}'"),
            Tok::Str(text) => format!("'{text}'"),
            Tok::Lt => "'<'".to_string(),
            Tok::Gt => "'>'".to_string(),
            Tok::Eq => "'='".to_string(),
            Tok::SlashGt => "'/>'".to_string(),
            Tok::DataTagOpen => "'<data'".to_string(),
            Tok::MapTagOpen => "'<map'".to_string(),
            Tok::DataClose => "'</data>'".to_string(),
            Tok::MapClose => "'</map>'".to_string(),
            Tok::DataText(c) | Tok::MapText(c) => format!("'{c}'"),
        }
    }

    /// `element : dataElement | mapElement | openCloseElement | selfClosingElement ;`
    fn element(&mut self) -> Option<Element> {
        if !matches!(self.peek(), Tok::DataTagOpen | Tok::MapTagOpen | Tok::Lt) {
            return None;
        }
        if self.depth >= MAX_ELEMENT_DEPTH {
            // Refuse the 65th level while the stack is still shallow, then jump
            // to EOF so the one refusal is the whole story — not the first of
            // fifty thousand complaints about the tokens behind it.
            self.predict_tag();
            self.error(format!(
                "elements nested deeper than {MAX_ELEMENT_DEPTH} levels — refusing a runaway document"
            ));
            self.gave_up = true;
            self.depth_abort = true;
            self.at = self.tokens.len().saturating_sub(1);
            return None;
        }
        self.depth += 1;
        // A token placed: whatever was being recovered from is behind the reading.
        self.recovering = false;
        self.predict_tag();
        let element = match self.peek() {
            Tok::DataTagOpen => Some(self.raw_element(Kind::Data, "data")),
            Tok::MapTagOpen => Some(self.raw_element(Kind::Map, "map")),
            Tok::Lt => Some(self.tag_element()),
            _ => unreachable!("guarded by the match above"),
        };
        self.depth -= 1;
        element
    }

    /// `attr : attrName=NAME EQ attrValue=STRING ;`, repeated.
    ///
    /// `tag` takes each attribute once. Two of one name read as the last of them, and nothing said
    /// that the first was thrown away.
    fn attrs(&mut self, tag: &str) -> Vec<Attr> {
        let mut attrs: Vec<Attr> = Vec::new();
        while let Tok::Name(_) = self.peek() {
            let name_pos = self.pos();
            let Tok::Name(name) = self.bump() else {
                unreachable!("guarded by the match above")
            };
            if !matches!(self.peek(), Tok::Eq) {
                self.error(format!("attribute \"{name}\" is missing its '='"));
                continue;
            }
            self.bump();
            let value_pos = self.pos();
            let Tok::Str(raw) = self.peek().clone() else {
                self.error(format!("attribute \"{name}\" is missing its quoted value"));
                continue;
            };
            self.bump();
            if let Some(first) = attrs.iter().find(|a| a.name == name) {
                let message = format!(
                    "<{tag}> has \"{name}\" already, on line {}",
                    first.name_pos.line
                );
                self.flush(self.fetched.get());
                self.problems.push(SyntaxProblem {
                    line: name_pos.line,
                    column: name_pos.column,
                    message,
                });
            }
            attrs.push(Attr {
                name,
                raw,
                value_pos,
                name_pos,
            });
        }
        attrs
    }

    /// `openCloseElement : LT NAME attr* GT content END_TAG ;`
    /// `selfClosingElement : LT NAME attr* SLASH_GT ;`
    ///
    /// One function, because the two share everything up to the character that
    /// tells them apart.
    fn tag_element(&mut self) -> Element {
        let pos = self.pos();
        self.bump(); // '<'
        let name = match self.peek().clone() {
            Tok::Name(name) => {
                self.bump();
                name
            }
            other => {
                let what = self.describe(&other);
                self.error(format!("expected a tag name, found {what}"));
                String::new()
            }
        };
        let attrs = self.attrs(&name);

        if matches!(self.peek(), Tok::SlashGt) {
            self.bump();
            return Element {
                kind: Kind::SelfClosing,
                name,
                attrs,
                children: Vec::new(),
                text: String::new(),
                self_closed: true,
                pos,
                end: self.last_pos(),
            };
        }

        if matches!(self.peek(), Tok::Gt) {
            self.bump();
        } else {
            let what = self.describe(self.peek());
            self.error(format!("expected '>' or '/>' in <{name}>, found {what}"));
            // The input ran out inside the tag. That it is also never closed is the same mistake
            // said again, and the other four implementations say it once.
            self.gave_up |= matches!(self.peek(), Tok::Eof);
        }

        // `content : element* ;` — up to the closing tag.
        let mut children = Vec::new();
        loop {
            match self.peek() {
                Tok::Eof => {
                    // Every element still open is unclosed once the input runs
                    // out, so naming them all says nothing the first one did
                    // not. The other four report one complaint here; a stack of
                    // them would be four implementations disagreeing about a
                    // file none of them can read.
                    self.error(format!("<{name}> is never closed"));
                    self.gave_up = true;
                    break;
                }
                Tok::EndTag(text) => {
                    // The grammar's END_TAG takes ANY name, so `<sequence>…</gen>`
                    // parsed and nothing downstream ever compared the two: the
                    // element is built under its OPENING name and the closing tag
                    // is thrown away. `gave_up` because one misplaced closing tag
                    // shifts every closing tag below it, and all of those describe
                    // the same typo.
                    let text = text.clone();
                    self.recovering = false;
                    let closes = Self::closing_name(&text);
                    if closes != name && !self.gave_up {
                        let opened = pos.line;
                        let at = self.pos();
                        self.flush(self.fetched.get());
                        self.mismatch = Some(SyntaxProblem {
                            line: at.line,
                            column: at.column,
                            message: format!(
                                "</{closes}> closes <{name}>, which was opened on line {opened}"
                            ),
                        });
                        self.gave_up = true;
                    }
                    self.bump();
                    break;
                }
                _ => match self.element() {
                    Some(child) => children.push(child),
                    None if self.gave_up => break,
                    None => {
                        // Nothing here starts an element, so the content ends and its closing
                        // tag is due. One stray token in front of that tag is stepped over; any
                        // more and the element ends here, unclosed, and the reading skips to
                        // what can start an element or close one — the closing tag it meets
                        // then belongs to the element around this one.
                        let stray = self.describe(self.peek());
                        if matches!(self.peek_second(), Tok::EndTag(_)) {
                            self.error(format!("extraneous input {stray} inside <{name}>"));
                            self.bump();
                            continue;
                        }
                        self.error(format!("mismatched input {stray} inside <{name}>"));
                        self.recovering = true;
                        while !matches!(
                            self.peek(),
                            Tok::Lt
                                | Tok::DataTagOpen
                                | Tok::MapTagOpen
                                | Tok::EndTag(_)
                                | Tok::Eof
                        ) {
                            self.bump();
                        }
                        break;
                    }
                },
            }
        }

        Element {
            kind: Kind::OpenClose,
            name,
            attrs,
            children,
            text: String::new(),
            self_closed: false,
            pos,
            end: self.last_pos(),
        }
    }

    /// `dataElement` and `mapElement` — identical but for which raw-text tokens
    /// their bodies are made of.
    fn raw_element(&mut self, kind: Kind, name: &str) -> Element {
        let pos = self.pos();
        self.bump(); // '<data' or '<map'
        let attrs = self.attrs(name);

        if matches!(self.peek(), Tok::SlashGt) {
            self.bump();
            return Element {
                kind,
                name: name.to_string(),
                attrs,
                children: Vec::new(),
                text: String::new(),
                self_closed: true,
                pos,
                end: self.last_pos(),
            };
        }

        if matches!(self.peek(), Tok::Gt) {
            self.bump();
        } else {
            let what = self.describe(self.peek());
            self.error(format!("expected '>' or '/>' in <{name}>, found {what}"));
            // The input ran out inside the tag. That it is also never closed is the same mistake
            // said again, and the other four implementations say it once.
            self.gave_up |= matches!(self.peek(), Tok::Eof);
        }

        // The body is one token per character; put it back together.
        let mut text = String::new();
        loop {
            match self.peek() {
                Tok::DataText(c) | Tok::MapText(c) => {
                    let c = *c;
                    self.bump();
                    text.push(c);
                }
                Tok::DataClose | Tok::MapClose => {
                    self.bump();
                    break;
                }
                Tok::Eof => {
                    self.error(format!("<{name}> is never closed"));
                    self.gave_up = true;
                    break;
                }
                _ => {
                    // Unreachable while the lexer is in a raw-text mode, which
                    // it is until the closer. Reported rather than panicked on:
                    // a malformed file is a diagnostic, never a crash.
                    let what = self.describe(self.peek());
                    self.error(format!("unexpected {what} inside <{name}>"));
                    self.bump();
                }
            }
        }

        Element {
            kind,
            name: name.to_string(),
            attrs,
            children: Vec::new(),
            // Only a `<data>` body can hold the sentinel, and a `<map>` body that
            // happens to spell it out is text the user typed, not a rewrite.
            text: if kind == Kind::Data {
                paired_data::restore(&text)
            } else {
                text
            },
            self_closed: false,
            pos,
            end: self.last_pos(),
        }
    }
}
