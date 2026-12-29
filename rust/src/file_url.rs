//! The file a `file:` URL names.
//!
//! `src="file:///…"` in a config and `--registry file:///…` both take one, and whatever wrote the
//! URL escaped what a URL cannot hold: a space is `%20`, a Cyrillic letter is two escapes.

/// The local path behind a `file:` URL, or `None` for any other scheme.
pub fn path_of(url: &str) -> Option<String> {
    let rest = url
        .strip_prefix("file://")
        .map(|rest| rest.strip_prefix("localhost").unwrap_or(rest))
        .or_else(|| url.strip_prefix("file:"))?;
    let path = unescape(rest.strip_prefix('/').unwrap_or(rest));
    // `file:///C:/data` is `C:/data`: the slash before a drive belongs to the URL.
    if cfg!(windows) && path.as_bytes().get(1) == Some(&b':') {
        return Some(path);
    }
    Some(format!("/{path}"))
}

/// The text with its `%XX` escapes undone. An escape is a BYTE of UTF-8, not a character.
fn unescape(text: &str) -> String {
    let bytes = text.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        let escape = (bytes[i] == b'%')
            .then(|| text.get(i + 1..i + 3))
            .flatten()
            .and_then(|hex| u8::from_str_radix(hex, 16).ok());
        out.push(escape.unwrap_or(bytes[i]));
        i += if escape.is_some() { 3 } else { 1 };
    }
    String::from_utf8_lossy(&out).into_owned()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn escapes_are_bytes_of_utf_8() {
        assert_eq!(
            path_of("file:///tmp/my%20data/%D0%96%D1%83%D0%BA.txt").as_deref(),
            Some("/tmp/my data/Жук.txt")
        );
        assert_eq!(path_of("file:///tmp/Жук%").as_deref(), Some("/tmp/Жук%"));
    }

    #[test]
    fn every_spelling_of_this_machine_is_the_same_file() {
        for url in ["file:///tmp/a", "file://localhost/tmp/a", "file:/tmp/a"] {
            assert_eq!(path_of(url).as_deref(), Some("/tmp/a"), "{url}");
        }
        assert_eq!(path_of("https://example.test/a"), None);
    }

    #[cfg(windows)]
    #[test]
    fn a_drive_does_not_keep_the_slash_of_the_url() {
        assert_eq!(
            path_of("file:///C:/data/a.txt").as_deref(),
            Some("C:/data/a.txt")
        );
    }
}
