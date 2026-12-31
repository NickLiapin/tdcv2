"""Numbers as SVG writes them inside an attribute.

In a path, a list of points, a transform, a ``viewBox``, a length. Read one character at a time,
because the grammar leans on it: ``10-5`` is two numbers, ``.5.5`` is two, and the flags of an arc
are one character each and need nothing after them, so ``01100`` is ``0``, ``1``, ``100`` there.
What does not fit is refused with the place it was met at.
"""

from __future__ import annotations

import math
import re

SPACES = " \t\n\r\f"

_NUMBER = re.compile(r"[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?")
_WORD = re.compile(r"[A-Za-z]*")
_RUN_OF_SPACES = re.compile(r"[ \t\n\r\f]+")

#: How much of the text an error quotes.
_QUOTED = 20


def trimmed(text: str) -> str:
    """The text without the spaces around it.

    The spaces are the ones SVG knows: what else a language's own ``strip`` removes differs from
    one to the next.
    """
    return text.strip(SPACES)


class SvgNumbers:
    """A place in the text, and what can be read from it."""

    __slots__ = ("_text", "_what", "at")

    def __init__(self, text: str, what: str) -> None:
        self._text = text
        #: What the text is, for an error.
        self._what = what
        #: Where the reading stands.
        self.at = 0

    def done(self) -> bool:
        return self.at >= len(self._text)

    def space(self) -> None:
        while not self.done() and self._text[self.at] in SPACES:
            self.at += 1

    def comma(self) -> bool:
        """Spaces with at most one comma among them; whether the comma was there."""
        self.space()
        if not self.take(","):
            return False
        self.space()
        return True

    def take(self, char: str) -> bool:
        if self.done() or self._text[self.at] != char:
            return False
        self.at += 1
        return True

    def one_of(self, chars: str) -> str | None:
        if self.done() or self._text[self.at] not in chars:
            return None
        self.at += 1
        return self._text[self.at - 1]

    def word(self) -> str:
        """Latin letters, as many as follow."""
        hit = _WORD.match(self._text, self.at)
        word = hit.group() if hit else ""
        self.at += len(word)
        return word

    def at_number(self) -> bool:
        return _NUMBER.match(self._text, self.at) is not None

    def try_number(self) -> float | None:
        """The number that begins here; nothing when none does or it is too large to hold."""
        hit = _NUMBER.match(self._text, self.at)
        value = float(hit.group()) if hit else math.nan
        if hit is None or not math.isfinite(value):
            return None
        self.at = hit.end()
        return value

    def number(self) -> float:
        value = self.try_number()
        if value is None:
            raise self.broken()
        return value

    def flag(self) -> bool:
        """A flag of an arc: one character, ``0`` or ``1``."""
        char = self.one_of("01")
        if char is None:
            raise self.broken()
        return char == "1"

    def broken(self, start: int | None = None) -> ValueError:
        """The error for text that cannot be read from ``start`` on."""
        rest = _RUN_OF_SPACES.sub(" ", self._text[self.at if start is None else start :])
        if not rest:
            return ValueError(f"pattern: the {self._what} of the SVG ends too early")
        quoted = rest[:_QUOTED] + ("…" if len(rest) > _QUOTED else "")
        return ValueError(f'pattern: the {self._what} of the SVG cannot be read from "{quoted}" on')
