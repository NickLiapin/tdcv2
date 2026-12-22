"""One pack file as written: the ``---`` header, if it has one, and the lines under it.

The address scan and the loader used to read the header each in its own way, and disagreed about it:
one lowercased the keys and skipped comments, the other did not. There is one reader now, and it
reads as the reference does: keys in any case, ``#`` comments and blank lines skipped, blank lines
before the first fence allowed, every body line trimmed and the blank ones left out. A header that
is never closed takes the whole file, and the body is then empty.
"""

from __future__ import annotations

from collections.abc import Iterable
from dataclasses import dataclass, field

from ..lib.text import trim

_FENCE = "---"


@dataclass(frozen=True, slots=True)
class PackFile:
    """The header, its keys in lower case, and the trimmed lines that are not blank."""

    values: list[str]
    has_header: bool = False
    header: dict[str, str] = field(default_factory=dict)


def parse(lines: list[str]) -> PackFile:
    start = next((i for i, line in enumerate(lines) if trim(line)), len(lines))
    if start == len(lines) or trim(lines[start]) != _FENCE:
        return PackFile(_body(lines))
    header: dict[str, str] = {}
    for i in range(start + 1, len(lines)):
        line = trim(lines[i])
        if line == _FENCE:
            return PackFile(_body(lines[i + 1 :]), True, header)
        key, colon, value = line.partition(":")
        if colon and trim(key) and not line.startswith("#"):
            header[trim(key).lower()] = trim(value)
    return PackFile([], True, header)


def _body(lines: Iterable[str]) -> list[str]:
    return [text for text in map(trim, lines) if text]
