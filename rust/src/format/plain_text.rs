//! A text the way it reads, whichever editor saved it: no byte order mark, lines ending in `\n`.
//!
//! One config and one seed are one output. An editor on Windows ends lines with `\r\n` and may put
//! a byte order mark in front, neither of which anybody typed or can see. The `\r` went into the
//! output wherever a `<data>` or a quoted CSV field spanned lines, and the mark made a config that
//! looks perfect fail at its first character.

/// The text of a file in the one encoding TDC reads.
///
/// Decoded anyway, a file in another encoding loses every letter outside ASCII, so it is refused by
/// name, in the same words in all five implementations.
pub fn read_utf8(path: &str) -> Result<String, Unread> {
    let bytes = std::fs::read(path).map_err(Unread::Io)?;
    String::from_utf8(bytes).map(plain_text).map_err(|_| {
        Unread::NotUtf8(format!(
            "\"{path}\" is not UTF-8 text — save it as UTF-8 and run again"
        ))
    })
}

/// Why a file could not be read as text.
pub enum Unread {
    Io(std::io::Error),
    NotUtf8(String),
}

pub fn plain_text(raw: String) -> String {
    let text = match raw.strip_prefix('\u{feff}') {
        Some(rest) => rest.to_string(),
        None => raw,
    };
    if text.contains("\r\n") {
        text.replace("\r\n", "\n")
    } else {
        text
    }
}
