"""Every ``${{…}}`` written in a text."""

from __future__ import annotations

from typing import NamedTuple

_OPEN = "${{"


class WrittenReference(NamedTuple):
    """What stands between the braces, and where the whole of it does."""

    body: str
    start: int
    end: int


def references_in(text: str) -> list[WrittenReference]:
    r"""The references of ``text``, left to right.

    The first ``}`` after the opening ends the body, and it is a reference when a second one
    follows. Read by hand: ``\$\{\{([^}]*)\}\}`` gives the same answer, but from every ``${{`` that
    nothing closes it reads on to the end of the text, so a long run of them took the square of its
    length.
    """
    found: list[WrittenReference] = []
    start = text.find(_OPEN)
    while start >= 0:
        close = text.find("}", start + len(_OPEN))
        if close < 0:
            break
        after = close + 1
        if text.startswith("}", after):
            after += 1
            found.append(WrittenReference(text[start + len(_OPEN) : close], start, after))
        start = text.find(_OPEN, after)
    return found
