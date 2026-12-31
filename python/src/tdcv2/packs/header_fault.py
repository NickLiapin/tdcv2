"""What is wrong with a pack before its body is read.

The encoding of the file, a line of the header nothing reads, or a key this pack has no use for.

Such a line used to pass without a word, and the pack ran as if it had not been written: a misspelt
``wieght:`` drew a uniform list, and ``weighted: yes`` drew the counts with the values.
"""

from __future__ import annotations

from ..errors.diagnostic import closest_match
from ..lib.text import not_utf8, trim
from .pack_file import HEADER_KEYS, PackFile

#: What a key works on. Without one of these it does nothing.
_WORKS_ON = {
    "column": ("file",),
    "weight": ("file",),
    "header": ("file",),
    "delimiter": ("file", "weighted"),
    "inject": ("generator",),
}

_SHOWN = {"file": '"file:"', "weighted": '"weighted: true"', "generator": '"generator:"'}


def weighted_flag(value: str | None) -> bool | None:
    """``weighted:`` as a flag, read the way ``header:`` is, or ``None`` when it is no flag."""
    written = None if value is None else value.lower()
    if written in (None, "false", "0"):
        return False
    return True if written in ("true", "1") else None


def header_fault(file: str, pack: PackFile) -> str | None:
    """The sentence for the entry, or ``None`` when the file is text and all its header is read."""
    if not pack.utf8:
        return f"data-pack file {not_utf8(file)}"
    said = f'data-pack file "{file}" has '
    if pack.stray_line is not None:
        return said + _stray(pack.stray_line)
    weighted = weighted_flag(pack.header.get("weighted"))
    if weighted is None:
        written = pack.header["weighted"]
        return f'{said}"weighted: {written}" in its header — write true or false'

    def has(key: str) -> bool:
        return bool(weighted) if key == "weighted" else key in pack.header

    def nothing(key: str, why: str) -> str:
        return f'{said}the header key "{key}", which does nothing {why}'

    # A generator reads its body and nothing else; a table is read from its file.
    if has("generator"):
        for key in ("file", "weighted", "column", "weight", "header", "delimiter"):
            if has(key):
                return nothing(key, f"beside {_SHOWN['generator']}")
    if has("file") and weighted:
        return nothing("weighted", f"beside {_SHOWN['file']}")
    for key, on in _WORKS_ON.items():
        if has(key) and not any(map(has, on)):
            return nothing(key, f"without {' or '.join(_SHOWN[name] for name in on)}")
    return None


def _stray(line: str) -> str:
    written, colon, _ = line.partition(":")
    if not colon:
        return f'a header line that is not "key: value": "{line}"'
    key = trim(written)
    near = closest_match(key.lower(), HEADER_KEYS)
    advice = (
        f'did you mean "{near}"?'
        if near
        else f"a pack reads {', '.join(HEADER_KEYS)}; "
        "start a note with # and indent the rest of a long value"
    )
    return f'an unknown header key "{key}" — {advice}'
