"""A cell of several parts, drawn again without moving a share.

A ``<case>`` may put a list beside a number: ``a7``. When a ``<distinct>`` or a ``<uniq>`` finds
that text taken, any other number is as good, and any other word is not: the word was dealt, and so
were the case of a nested ``<mix>``, the length of a number and the place of a counter. So the
loosest parts of the cell are drawn again (``distinct_repair.py`` says how loose a part can be), and
the others print what they printed.

For that a column remembers, row by row, what its parts were dealt: a flat list in the order the
config writes them, one ``DealtPart`` for each ``<mix>`` and each ``<gen>`` the row came through.
The streaming engines work it out when asked; the in-memory one notes it down while it builds, and
only for the members of a ``<distinct>`` or a ``<uniq>`` that have such a cell.

The port of the reference's ``dealt-parts.ts``.
"""

from __future__ import annotations

from collections.abc import Callable, Hashable, Iterator, Sequence
from dataclasses import dataclass
from typing import TYPE_CHECKING

from ..model.config import Case, CasePart, Gen, HeldElement, SequenceSpec
from ..sequence.bound_columns import reads_own_value
from ..sequence.cell_notes import DealtPart
from ..sequence.distinct_repair import FIXED, missing_text_of
from ..sequence.list_items import is_sole_part
from . import distinct_shares, held_elements
from .switch_branches import branch_bodies, branch_of

if TYPE_CHECKING:
    from .memory import _Run

#: What each part of a row's cell was dealt; ``None`` on a row that has no cell.
DealtAt = Callable[[int], "Sequence[DealtPart] | None"]


@dataclass(frozen=True, slots=True)
class CellPart:
    """One part of a cell on the way its row took through the cases: a text, or a generator."""

    text: str
    gen: Gen | None = None
    #: What the generator was dealt.
    dealt: DealtPart | None = None
    #: Is the generator the whole of the value?
    sole: bool = False

    def held(self) -> Sequence[HeldElement] | None:
        """What its elements were dealt."""
        asked = None if self.dealt is None else self.dealt.held
        return None if asked is None else asked()

    def firmness(self, firmness_of: Callable[[Gen], int]) -> int:
        """How loose the part is. Beside other parts, one that ``missing=`` left blank stays blank,
        and one that decides by its own value whether it goes missing stays as it was: no text of
        the whole cell would say that the share has moved."""
        if self.gen is None:
            return FIXED
        if not self.sole and (
            missing_text_of([self.gen])(self.text)
            or reads_own_value(self.gen.attrs.get("missing_when"))
        ):
            return FIXED
        return firmness_of(self.gen)


@dataclass(frozen=True, slots=True)
class CellParts:
    """The parts of one cell."""

    #: The ``text`` of a generator is what it printed.
    parts: Sequence[CellPart]
    #: The case each ``<mix>`` on the way dealt the row. Which one it is, is a share.
    cases: Sequence[int | None]

    def loosest(self, firmness_of: Callable[[Gen], int]) -> int:
        """How loose the loosest generator of the cell is; ``FIXED`` when there is none."""
        return max((part.firmness(firmness_of) for part in self.parts), default=FIXED)

    def kept(self, firmness_of: Callable[[Gen], int]) -> Hashable:
        """What the cell keeps when its loosest parts are drawn again: cells alike in it may print
        alike."""
        loose = self.loosest(firmness_of)

        def of_part(part: CellPart) -> Hashable:
            if part.gen is None or part.dealt is None or part.firmness(firmness_of) < loose:
                return part.text
            return part.dealt.pick, held_elements.held_key(part.held())

        return tuple(self.cases), tuple(of_part(part) for part in self.parts)


def tells_parts(spec: SequenceSpec, run: _Run) -> bool:
    """Does a cell of this member have parts to tell apart?"""
    bodies: list[Case] = []
    if spec.mix is not None:
        bodies = list(spec.mix.cases)
    elif spec.switch_spec is not None:
        bodies = [body for _, body in branch_bodies(spec.switch_spec)]
    return any(_body_tells_parts(body, run) for body in bodies)


def _body_tells_parts(body: Case, run: _Run) -> bool:
    drawn = [part for part in body.parts if part.text is None]
    if len(drawn) != 1:
        return len(drawn) > 1
    gen = drawn[0].gen
    if gen is None or distinct_shares.pick_deck_of_gen(gen, "") is not None:
        return True
    return held_elements.deals_to_elements(gen, run)


def parts_of_cell(
    spec: SequenceSpec, dealt: Sequence[DealtPart], subject: Callable[[str], str]
) -> CellParts:
    """The parts of the cell a row was ``dealt``; ``subject`` reads a column of that row."""
    parts: list[CellPart] = []
    cases: list[int | None] = []
    _follow(
        CasePart(mix=spec.mix, switch=spec.switch_spec), True, iter(dealt), subject, parts, cases
    )
    return CellParts(parts, cases)


def _follow(
    part: CasePart,
    sole: bool,
    dealt: Iterator[DealtPart],
    subject: Callable[[str], str],
    parts: list[CellPart],
    cases: list[int | None],
) -> None:
    if part.text is not None:
        parts.append(CellPart(part.text))
        return
    if part.gen is not None:
        made = next(dealt)
        parts.append(CellPart(made.text, part.gen, made, sole))
        return
    if part.mix is not None:
        pick = next(dealt).pick
        cases.append(pick)
        body = None if pick is None else part.mix.cases[pick]
    else:
        k = branch_of(part.switch)(subject(part.switch.on))
        body = None if k < 0 else branch_bodies(part.switch)[k][1]
    if body is None:
        return
    for one in body.parts:
        _follow(one, sole and is_sole_part(body, one), dealt, subject, parts, cases)
