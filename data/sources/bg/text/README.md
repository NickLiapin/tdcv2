# bg text corpus — provenance

Filler text for posts, reviews, bios, notes — any field that needs plausible
prose in bg.

## Source

All text is **public domain**, from [Project Gutenberg](https://www.gutenberg.org) and [Wikisource](https://bg.wikisource.org).
The Gutenberg header and licence footer are stripped; only the public-domain body
is kept. Quotes and dashes are normalised to ASCII.

| Gutenberg id or site | title                                                                                         | author           |
| -------------------- | --------------------------------------------------------------------------------------------- | ---------------- |
| 2894                 | Short Stories                                                                                 | Hristo Botev     |
| 4909                 | Olaf van Geldern                                                                              | Pencho Slaveykov |
| bg.wikisource.org    | [Под игото](https://bg.wikisource.org/wiki/%D0%9F%D0%BE%D0%B4_%D0%B8%D0%B3%D0%BE%D1%82%D0%BE) | Ivan Vazov       |

## Files

- `sentences.txt` — 3274 sentences
- `paragraphs.txt` — 355 paragraphs

Rebuild with `node data/scripts/build-text-corpus.mjs --locale bg`. The raw books are not committed.
