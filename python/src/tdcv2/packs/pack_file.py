"""One pack file as written: the ``---`` header, if it has one, and the lines under it.

The address scan and the loader used to read the header each in its own way, and disagreed about it:
one lowercased the keys and skipped comments, the other did not. There is one reader now, and it
reads as the reference does: keys in any case, ``#`` comments and blank lines skipped, blank lines
before the first fence allowed, every body line trimmed and the blank ones left out. A header that
is never closed takes the whole file, and the body is then empty.
"""

from __future__ import annotations

from collections.abc import Iterable
from dataclasses import dataclass, field, replace

from ..lib.text import trim

_FENCE = "---"

#: Every key a header may hold.
HEADER_KEYS = (
    "address",
    "column",
    "delimiter",
    "description",
    "file",
    "generator",
    "header",
    "inject",
    "locale",
    "weight",
    "weighted",
)


@dataclass(frozen=True, slots=True)
class PackFile:
    """The header, its keys in lower case, and the trimmed lines that are not blank.

    ``stray_line`` is the first header line nothing reads: its key is not in ``HEADER_KEYS``, or it
    has none. An indented line is the rest of the value above it, and is never one.

    ``utf8`` is false when the bytes are in another encoding: the header says where the pack
    belongs, and the rest is lost.
    """

    values: list[str]
    has_header: bool = False
    header: dict[str, str] = field(default_factory=dict)
    stray_line: str | None = None
    utf8: bool = True


def parse(data: bytes) -> PackFile:
    try:
        return _parse(data.decode("utf-8").split("\n"))
    except UnicodeDecodeError:
        return replace(_parse(data.decode("utf-8", "replace").split("\n")), utf8=False)


def _parse(lines: list[str]) -> PackFile:
    start = next((i for i, line in enumerate(lines) if trim(line)), len(lines))
    if start == len(lines) or trim(lines[start]) != _FENCE:
        return PackFile(_body(lines))
    header: dict[str, str] = {}
    stray: str | None = None
    for i in range(start + 1, len(lines)):
        line = trim(lines[i])
        if line == _FENCE:
            return PackFile(_body(lines[i + 1 :]), True, header, stray)
        if not line or line.startswith("#"):
            continue
        written, colon, value = line.partition(":")
        key = trim(written).lower() if colon else ""
        if stray is None and key not in HEADER_KEYS and trim(lines[i][0]):
            stray = line
        if key:
            header[key] = trim(value)
    return PackFile([], True, header, stray)


def _body(lines: Iterable[str]) -> list[str]:
    return [text for text in map(trim, lines) if text]
