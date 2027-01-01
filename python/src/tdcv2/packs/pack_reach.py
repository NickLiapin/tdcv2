"""What a generator pack reaches: every pack its body draws from, and every pack behind those.

Two questions need that walk. Can the pack run at all — does each address exist, and does none of
them lead back to where the walk started? And does its value belong to a whole column — a share is
declared, or a weighted list is drawn, however many packs away?

Both depend on the run's LOCALE: a body that draws ``person.lastName`` draws another file under
``ru`` than under ``en``. The question that a guess got wrong before: twelve shipped full-name packs
printed "Nagy László" on every row, because a body that says ``value="hu.person.lastName"`` does not
say the list on the other end carries weights.
"""

from __future__ import annotations

from collections.abc import Callable
from typing import TYPE_CHECKING

from ..lib.text import trim
from . import template_paths
from .body_check import body_fault
from .pack_body import Draw
from .pack_entry import Entry

if TYPE_CHECKING:  # pragma: no cover - typing only
    from .data_packs import DataPacks


class PackReach:
    __slots__ = ("_bodies", "_faults", "_packs", "_reached")

    def __init__(self, packs: DataPacks) -> None:
        self._packs = packs
        self._faults: dict[tuple[str, str], str | None] = {}
        self._bodies: dict[tuple[str, str], str | None] = {}
        self._reached: dict[tuple[str, str, str], bool] = {}

    def fault(self, address: str, locale: str) -> str | None:
        """Why the pack at a whole address cannot be used, or ``None``. An address with nothing
        behind it is no fault of a pack."""
        key = (address, locale)
        if key not in self._faults:
            entry = self._packs.find(address)
            self._faults[key] = None if entry is None else self._fault_of(entry, locale, [])
        return self._faults[key]

    def _fault_of(self, entry: Entry, locale: str, path: list[str]) -> str | None:
        if entry.unusable is not None:
            return entry.unusable
        own = self._fault_in_body(entry, locale)
        if own is not None:
            return own
        trail = [*path, entry.address]
        for draw in _draws_of(entry):
            inside = _locale_of(draw, locale)
            target = self._packs.resolve(draw.address, inside)
            if target in trail:
                circle = [*trail[trail.index(target) :], target]
                return f"generator reference cycle: {' → '.join(circle)}"
            following = self._packs.find(target)
            if following is not None:
                fault = self._fault_of(following, locale, trail)
                if fault is not None:
                    return fault
            elif draw.address not in template_paths.BUILTIN:
                if template_paths.is_known(draw.address, self._packs.addresses()):
                    return (
                        f'generator "{entry.address}" references "{draw.address}", which has no '
                        f'data for locale "{inside}"'
                    )
                return f'generator "{entry.address}" references unknown address "{draw.address}"'
        return None

    def _fault_in_body(self, entry: Entry, locale: str) -> str | None:
        key = (entry.address, locale)
        if key not in self._bodies:
            # Answered first: two packs that draw from each other ask about each other.
            self._bodies[key] = None
            self._bodies[key] = body_fault(self._packs, entry, locale)
        return self._bodies[key]

    def needs_whole_column(self, address: str, locale: str) -> bool:
        """Whether the pack at a whole address is a generator that keeps a share, its own or that of
        a weighted list it draws.

        A share is a plan for a COLUMN. Asked for one row, the plan covers a column of one and the
        row goes to the largest share, every time and for every seed. A plain LIST answers no even
        when it is weighted: whoever draws one lays its quota out already.
        """
        return self._from_generator(address, locale, "share", _keeps_a_share)

    def has_weighted_choice(self, address: str, locale: str) -> bool:
        """Whether the pack at a whole address reaches a weighted choice in an advanced_regex,
        ``(?%{70:RU;30:US})``. Which rows reach the choice is known only as the pattern is walked,
        so no engine but the in-memory one can keep its shares, in a pack as outside one."""
        return self._from_generator(address, locale, "choice", _has_a_choice)

    def _from_generator(
        self, address: str, locale: str, name: str, sought: Callable[[Entry], bool]
    ) -> bool:
        entry = self._packs.find(address)
        if entry is None or entry.body is None:
            return False
        return self._reaches(entry, locale, name, sought, set())

    def _reaches(
        self,
        entry: Entry,
        locale: str,
        name: str,
        sought: Callable[[Entry], bool],
        visiting: set[str],
    ) -> bool:
        key = (name, entry.address, locale)
        known = self._reached.get(key)
        if known is not None:
            return known
        if sought(entry):
            self._reached[key] = True
            return True
        # A circle is reported on its own, so here it only has to end.
        if entry.address in visiting:
            return False
        visiting.add(entry.address)
        answer = False
        for draw in _draws_of(entry):
            following = self._packs.find(
                self._packs.resolve(draw.address, _locale_of(draw, locale))
            )
            if following is not None and self._reaches(following, locale, name, sought, visiting):
                answer = True
                break
        visiting.discard(entry.address)
        self._reached[key] = answer
        return answer


def _keeps_a_share(entry: Entry) -> bool:
    return entry.weighted or (entry.body is not None and entry.body.declares_share)


def _has_a_choice(entry: Entry) -> bool:
    return entry.body is not None and entry.body.weighted_choice


def _draws_of(entry: Entry) -> tuple[Draw, ...]:
    return () if entry.body is None else entry.body.draws


def _locale_of(draw: Draw, locale: str) -> str:
    """The locale one draw is read in: its own ``local=``, or the run's."""
    return trim(draw.local or "") or locale
