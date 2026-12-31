//! What counts as a space — one definition in all five, ECMAScript's.
//!
//! `trim`, `title` and a mask's `w` all ask it. Rust's own answer is close and differs at two
//! code points: it counts U+0085, the old next-line control, and not U+FEFF, the byte-order mark a
//! spreadsheet leaves at the head of a file.

pub fn is_space(c: char) -> bool {
    c == '\u{feff}' || (c != '\u{85}' && c.is_whitespace())
}

/// `String.prototype.trim`.
pub fn trim(s: &str) -> &str {
    s.trim_matches(is_space)
}

/// [`trim`], written where the standard library's own would be.
pub(crate) trait Trimmed {
    fn trimmed(&self) -> &str;
}

impl Trimmed for str {
    fn trimmed(&self) -> &str {
        trim(self)
    }
}
