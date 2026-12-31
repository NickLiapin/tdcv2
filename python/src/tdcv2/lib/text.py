"""Whitespace, as the reference implementation counts it.

Every implementation has to split words and trim edges in the same places, or a mask that reorders
a full name lands differently in one language than in another. Python's own definition is close
but not equal — it counts the ASCII separator controls as space and does not count the byte-order
mark — so the set is written out here and used instead of ``str.strip`` and ``\\s``.
"""

from __future__ import annotations

import re
from pathlib import Path

# WhiteSpace and LineTerminator, exactly. U+FEFF is in it (Excel writes one ahead of a CSV
# header); U+001C..U+001F and U+0085 are not, though Python would count them.
SPACE_CLASS = (
    "\\t\\n\\v\\f\\r \\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000\\ufeff"
)
_SPACES = "".join(ch for ch in map(chr, range(0x10000)) if re.match(f"[{SPACE_CLASS}]", ch))

SPACE = re.compile(f"[{SPACE_CLASS}]")
NOT_SPACE_RUN = re.compile(f"[^{SPACE_CLASS}]+")


def is_space(ch: str) -> bool:
    """True for one character JavaScript's ``\\s`` would match."""
    return ch != "" and SPACE.match(ch) is not None


def trim(value: str) -> str:
    """``value.trim()`` as JavaScript performs it."""
    return value.strip(_SPACES)


def pattern(source: str, flags: int = 0) -> re.Pattern[str]:
    """``re.compile`` with ``\\s``, ``\\w``, ``\\d`` and ``\\b`` read as JavaScript reads them."""
    return re.compile(source.replace("\\s", f"[{SPACE_CLASS}]"), flags | re.ASCII)


def split_list(value: str) -> list[str]:
    """A ``value="a, b, c"`` list, trimmed.

    A config writes the space after the comma because that is how a person writes a list, and the
    space is formatting rather than part of the value.
    """
    return [trim(part) for part in value.split(",")]


def read_utf8(path: Path) -> str:
    """The text of a file in the one encoding TDC reads.

    Decoded anyway, a file in another encoding loses every letter outside ASCII, so it is refused
    by name, in the same words in all five implementations.
    """
    return decode_utf8(path.read_bytes(), path)


def decode_utf8(data: bytes, path: Path) -> str:
    """The same for a file that has been read already."""
    try:
        return data.decode("utf-8")
    except UnicodeDecodeError as e:
        raise ValueError(not_utf8(str(path))) from e


def not_utf8(path: str) -> str:
    """The same words in all five implementations."""
    return f'"{path}" is not UTF-8 text — save it as UTF-8 and run again'


def plain_text(raw: str) -> str:
    """A text the way it reads, whichever editor saved it: no byte order mark, ``\\n`` line ends.

    One config and one seed are one output. An editor on Windows ends lines with ``\\r\\n`` and may
    put a byte order mark in front, neither of which anybody typed or can see.
    """
    return raw.removeprefix("\ufeff").replace("\r\n", "\n")
