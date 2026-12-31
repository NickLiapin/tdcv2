//! Numbers as SVG writes them inside an attribute: in a path, a list of points,
//! a transform, a `viewBox`, a length.
//!
//! Read one character at a time, because the grammar leans on it: `10-5` is two
//! numbers, `.5.5` is two, and the flags of an arc are one character each and
//! need nothing after them, so `01100` is `0`, `1`, `100` there. What does not
//! fit is refused with the place it was met at.

use crate::engine::{invalid, EngineResult};

/// How much of the text an error quotes.
const QUOTED: usize = 20;

pub fn is_space(c: u8) -> bool {
    matches!(c, b' ' | b'\t' | b'\n' | b'\r' | b'\x0c')
}

/// The text without the spaces around it. The spaces are the ones SVG knows:
/// what else a language's own `trim` removes differs from one to the next.
pub fn trimmed(text: &str) -> &str {
    text.trim_matches([' ', '\t', '\n', '\r', '\x0c'])
}

/// A place in the text, and what can be read from it.
///
/// Counted in bytes: everything it stops at is ASCII, so it never stands inside
/// a character.
pub struct SvgNumbers<'a> {
    text: &'a str,
    /// What the text is, for an error.
    what: &'static str,
    /// Where the reading stands.
    pub at: usize,
}

impl<'a> SvgNumbers<'a> {
    pub fn new(text: &'a str, what: &'static str) -> Self {
        SvgNumbers { text, what, at: 0 }
    }

    fn byte(&self, i: usize) -> Option<u8> {
        self.text.as_bytes().get(i).copied()
    }

    pub fn done(&self) -> bool {
        self.at >= self.text.len()
    }

    pub fn space(&mut self) {
        while self.byte(self.at).is_some_and(is_space) {
            self.at += 1;
        }
    }

    /// Spaces with at most one comma among them; whether the comma was there.
    pub fn comma(&mut self) -> bool {
        self.space();
        if !self.take(b',') {
            return false;
        }
        self.space();
        true
    }

    pub fn take(&mut self, c: u8) -> bool {
        let taken = self.byte(self.at) == Some(c);
        if taken {
            self.at += 1;
        }
        taken
    }

    /// The next character when it is one of these.
    pub fn one_of(&mut self, chars: &[u8]) -> Option<u8> {
        let c = self.byte(self.at).filter(|c| chars.contains(c))?;
        self.at += 1;
        Some(c)
    }

    /// Latin letters, as many as follow.
    pub fn word(&mut self) -> &'a str {
        let from = self.at;
        while self.byte(self.at).is_some_and(|c| c.is_ascii_alphabetic()) {
            self.at += 1;
        }
        &self.text[from..self.at]
    }

    pub fn at_number(&self) -> bool {
        self.end().is_some()
    }

    /// The number that begins here; nothing when none does or it is too large
    /// to hold.
    pub fn try_number(&mut self) -> Option<f64> {
        let end = self.end()?;
        let value = self.text[self.at..end]
            .parse::<f64>()
            .ok()
            .filter(|v| v.is_finite())?;
        self.at = end;
        Some(value)
    }

    pub fn number(&mut self) -> EngineResult<f64> {
        match self.try_number() {
            Some(value) => Ok(value),
            None => self.broken(self.at),
        }
    }

    /// A flag of an arc: one character, `0` or `1`.
    pub fn flag(&mut self) -> EngineResult<bool> {
        match self.one_of(b"01") {
            Some(c) => Ok(c == b'1'),
            None => self.broken(self.at),
        }
    }

    /// The error for text that cannot be read from `from` on.
    pub fn broken<T>(&self, from: usize) -> EngineResult<T> {
        let mut quoted = String::new();
        let mut length = 0usize;
        let mut spaced = false;
        for c in self.text[from..].chars() {
            let space = u8::try_from(c).is_ok_and(is_space);
            if space && spaced {
                continue;
            }
            spaced = space;
            length += 1;
            if length > QUOTED {
                quoted.push('…');
                break;
            }
            quoted.push(if space { ' ' } else { c });
        }
        let what = self.what;
        if length == 0 {
            return invalid(&format!("pattern: the {what} of the SVG ends too early"));
        }
        invalid(&format!(
            "pattern: the {what} of the SVG cannot be read from \"{quoted}\" on"
        ))
    }

    /// Where the digits that begin at `i` end.
    fn digits(&self, mut i: usize) -> usize {
        while self.byte(i).is_some_and(|c| c.is_ascii_digit()) {
            i += 1;
        }
        i
    }

    /// The position after a sign at `i`, if one stands there.
    fn sign(&self, i: usize) -> usize {
        i + usize::from(matches!(self.byte(i), Some(b'+' | b'-')))
    }

    /// Where the number that begins here ends, or nothing when none does.
    fn end(&self) -> Option<usize> {
        let whole = self.sign(self.at);
        let mut end = self.digits(whole);
        let mut count = end - whole;
        if self.byte(end) == Some(b'.') {
            let fraction = end + 1;
            end = self.digits(fraction);
            count += end - fraction;
        }
        if count == 0 {
            return None;
        }
        if matches!(self.byte(end), Some(b'e' | b'E')) {
            let power = self.sign(end + 1);
            let after = self.digits(power);
            if after > power {
                end = after;
            }
        }
        Some(end)
    }
}
