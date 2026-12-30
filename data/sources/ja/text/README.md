# ja text corpus — provenance

Filler text for posts, reviews, bios, notes — any field that needs plausible
prose in ja.

## Source

All text is **public domain**, from [Wikisource](https://ja.wikisource.org).
Only the text of the book is kept: no headings, notes or readings over the words.
Quotes and dashes are normalised to ASCII.

| Gutenberg id or site | title                                                                           | author         |
| -------------------- | ------------------------------------------------------------------------------- | -------------- |
| ja.wikisource.org    | [三四郎](https://ja.wikisource.org/wiki/%E4%B8%89%E5%9B%9B%E9%83%8E)            | Natsume Soseki |
| ja.wikisource.org    | [田舎教師](https://ja.wikisource.org/wiki/%E7%94%B0%E8%88%8E%E6%95%99%E5%B8%AB) | Tayama Katai   |
| ja.wikisource.org    | [こころ](https://ja.wikisource.org/wiki/%E3%81%93%E3%81%93%E3%82%8D)            | Natsume Soseki |

## Files

- `sentences.txt` — 10827 sentences
- `paragraphs.txt` — 2038 paragraphs

Rebuild with `node data/scripts/build-text-corpus.mjs --locale ja`. The raw books are not committed.
