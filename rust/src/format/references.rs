//! Every `${{…}}` written in a text.

const OPEN: &str = "${{";

/// What stands between the braces, and where the whole of it does.
#[derive(Debug, PartialEq, Eq)]
pub(crate) struct WrittenReference<'a> {
    pub body: &'a str,
    pub start: usize,
    pub end: usize,
}

/// The references of `text`, left to right.
///
/// The first `}` after the opening ends the body, and it is a reference when a second one follows.
/// An opening that nothing closes ends the search: reading on to the end of the text from every one
/// of them would take the square of its length.
pub(crate) fn references_in(text: &str) -> Vec<WrittenReference<'_>> {
    let mut found = Vec::new();
    let mut from = 0;
    while let Some(start) = text[from..].find(OPEN).map(|at| at + from) {
        let inner = start + OPEN.len();
        let Some(close) = text[inner..].find('}').map(|at| at + inner) else {
            break;
        };
        from = close + 1;
        if text[from..].starts_with('}') {
            from += 1;
            found.push(WrittenReference {
                body: &text[inner..close],
                start,
                end: from,
            });
        }
    }
    found
}

#[cfg(test)]
mod tests {
    use super::*;

    fn bodies(text: &str) -> Vec<&str> {
        references_in(text).iter().map(|r| r.body).collect()
    }

    #[test]
    fn the_first_closing_brace_ends_a_reference() {
        assert_eq!(bodies("a${{X}}b${{ Y | upper }}"), ["X", " Y | upper "]);
        assert_eq!(bodies("${{a}b}}${{c}}"), ["c"]);
        assert_eq!(bodies("${{a${{b}}"), ["a${{b"]);
        assert_eq!(bodies("${{}}"), [""]);
        assert_eq!(bodies("${{a} ${{b"), Vec::<&str>::new());
        assert_eq!(bodies("$${{é}}}"), ["é"]);
    }

    #[test]
    fn a_reference_knows_where_it_stands() {
        let [only] = &references_in("ab${{X}}c")[..] else {
            panic!("one reference")
        };
        assert_eq!((only.start, only.end), (2, 8));
    }

    /// Reading on from every opening, 600 000 characters took minutes.
    #[test]
    fn a_long_run_of_openings_is_read_once() {
        let started = std::time::Instant::now();
        assert!(references_in(&"${{".repeat(200_000)).is_empty());
        assert!(references_in(&"${{a}".repeat(200_000)).is_empty());
        assert!(started.elapsed().as_secs() < 5);
    }
}
