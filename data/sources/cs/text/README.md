# cs text corpus — provenance

Filler text for posts, reviews, bios, notes — any field that needs plausible
prose in cs.

## Source

All text is **public domain**, from [Project Gutenberg](https://www.gutenberg.org).
The Gutenberg header and licence footer are stripped; only the public-domain body
is kept. Quotes and dashes are normalised to ASCII.

| Gutenberg id | title                                       | author                                |
| ------------ | ------------------------------------------- | ------------------------------------- |
| 34225        | Zapisky z mrtveho domu                      | Fyodor Dostoyevsky, tr. H. Jaros      |
| 37525        | Dvojnik. Neticka Nezvanova a Malinky Hrdina | Fyodor Dostoyevsky, tr. Jaromir Hruby |
| 68828        | Sto jisker ethickych                        | Alexandr Batek                        |

## Files

- `sentences.txt` — 8283 sentences
- `paragraphs.txt` — 1456 paragraphs

Rebuild with `node data/scripts/build-text-corpus.mjs --locale cs`. The raw books are not committed.
