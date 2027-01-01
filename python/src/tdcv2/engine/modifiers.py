"""What happens to a value after it is drawn: ``anomaly=`` spikes it, ``missing=`` blanks it,
``mask=`` and ``case=`` spell it.

The two shares are exact, as every share of the language is. Which values are spiked and which are
blanked is dealt from decks (``#anom`` and ``#miss`` of the column's stream), read at the number of
the value in its column: the row's number in its group, or the element's among the elements of a
list column. ``missing_when=`` picks the values that may go missing, and those are numbered on their
own, in the order of the file, so the share is a share of them.

One file for every engine. The in-memory one finishes a column it holds (:func:`finish_values`), the
streaming ones a row at a time (``stream_modifiers.py``), and both ask the same decks.

The port of the reference's ``modifiers.ts``.
"""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass
from typing import TYPE_CHECKING, NamedTuple

from ..distribution import deck
from ..expr import as_condition
from ..format.transforms import gen_formatter
from ..generators import imperfections
from ..generators.date_offset import NO_DATE, Instant
from ..generators.repeat import Spec
from ..lib.text import trim
from ..model.config import Fate, Gen
from ..prng import permute
from ..sequence.bound_columns import reads_own_value
from ..sequence.distinct_repair import fresh_element
from . import per_row

if TYPE_CHECKING:  # pragma: no cover - typing only
    from .memory import _Run

#: The seed and the stream a column's decks are keyed by.
ColumnKey = Callable[[], tuple[str, str]]


@dataclass(frozen=True, slots=True)
class Modifiers:
    """The attributes of a generator that act on the value it drew."""

    anomaly: imperfections.Anomaly | None = None
    missing: imperfections.Missing | None = None
    format: Callable[[str], str] | None = None


#: What a generator without any of them does: nothing.
NO_MODIFIERS = Modifiers()


def modifiers_of(gen: Gen) -> Modifiers | None:
    """The modifiers of a generator; ``None`` when it prints what it drew."""
    attrs = gen.attrs
    anomaly = imperfections.parse_anomaly(attrs)
    missing = imperfections.parse_missing(attrs)
    if missing is not None and missing.probability <= 0:
        missing = None
    spelled = gen_formatter(attrs.get("mask"), attrs.get("case"))
    if anomaly is None and missing is None and spelled is None:
        return None
    return Modifiers(anomaly, missing, spelled)


def deals_fates(gen: Gen) -> bool:
    """Does this generator deal a spike or a blank to its values, so that a redraw has one to
    keep?"""
    own = modifiers_of(gen) or NO_MODIFIERS
    return own.missing is not None or (own.anomaly is not None and own.anomaly.probability > 0)


def flag_name_of(gen: Gen) -> str | None:
    """The companion column ``anomaly_flag=`` names, when there is an ``anomaly=`` to label."""
    if imperfections.parse_anomaly(gen.attrs) is None:
        return None
    return trim(gen.attrs.get("anomaly_flag") or "") or None


class FateDecks(NamedTuple):
    """Which values of a column are spiked and which are blanked, by their numbers."""

    spiked: Callable[[int], bool]
    blank: Callable[[int], bool]

    def fate(self, number: int) -> Fate:
        return Fate(self.spiked(number), self.blank(number))


def fate_decks(own: Modifiers, key_of: ColumnKey) -> FateDecks:
    """``key_of`` is asked only when there is a share to deal: a build without a key pays a draw
    for one."""

    def deal(p: float, purpose: str) -> Callable[[int], bool]:
        if p <= 0:
            return _never
        if p >= 1:
            return _always
        seed, stream_id = key_of()
        weights = deck.decimal_weights([p, 1 - p])
        dealt = deck.deck_of(weights, permute.key(seed, f"{stream_id}{purpose}"))
        return lambda number: deck.category_at(dealt, number) == 0

    return FateDecks(
        deal(0 if own.anomaly is None else own.anomaly.probability, "#anom"),
        deal(0 if own.missing is None else own.missing.probability, "#miss"),
    )


def _never(_number: int) -> bool:
    return False


def _always(_number: int) -> bool:
    return True


def after_spike(raw: str, own: Modifiers, spiked: bool) -> str:
    """The value as the spike left it. A spike multiplies a number, and leaves any other text
    alone."""
    if own.anomaly is None or not spiked:
        return raw
    return imperfections.spike(raw, own.anomaly.factor)


def printed(raw: str, own: Modifiers, fate: Fate) -> str:
    """What is printed of a value that was dealt ``fate``."""
    if own.missing is not None and fate.blank:
        text = own.missing.token
    else:
        text = after_spike(raw, own, fate.spiked)
    return text if own.format is None else own.format(text)


def is_outlier(raw: str, own: Modifiers, fate: Fate) -> bool:
    """What ``anomaly_flag=`` says of a value: that the spike changed it, and that it is there to be
    seen. A selected text, or a zero, stays what it was, and a label beside it would teach a
    detector an outlier that is not one."""
    return fate.spiked and not fate.blank and after_spike(raw, own, True) != raw


class RawList(NamedTuple):
    """A list as it was drawn."""

    raws: list[str]
    #: Draws an element again, for ``distinct="true"`` over a generator that has no list to pick
    #: from.
    again: Callable[[int, str], str] | None = None


class FinishedList(NamedTuple):
    """The elements of a list as they are printed, and whether each is an outlier."""

    texts: list[str]
    outliers: list[bool]

    def labels(self, separator: str) -> str:
        """A parallel list of true/false, never a running total — accumulating it would mean
        nothing — so it joins with the separator alone."""
        return separator.join(label(on) for on in self.outliers)


def label(on: bool) -> str:
    return "true" if on else "false"


class _Redrawn(NamedTuple):
    raw: str
    value: str


def finish_list(
    gen: Gen, spec: Spec, own: Modifiers | None, drawn: RawList, decks: FateDecks, start: int
) -> FinishedList:
    """A list whose first element is number ``start`` of its column. Under ``distinct="true"`` it is
    the finished texts that differ; a blank is not a value and may repeat."""
    own = own or NO_MODIFIERS
    raws, again = drawn
    texts: list[str] = []
    outliers: list[bool] = []
    values = 0
    for k, raw in enumerate(raws):
        held = gen.held[k].fate if gen.held is not None and k < len(gen.held) else None
        fate = decks.fate(start + k) if held is None else held
        text = printed(raw, own, fate)
        if spec.distinct and again is not None and not fate.blank and text in texts:

            def redraw(suffix: str, k: int = k, fate: Fate = fate) -> _Redrawn:
                one = again(k, suffix)
                return _Redrawn(one, printed(one, own, fate))

            raw, text = fresh_element(texts, values, gen, redraw)
        if not fate.blank:
            values += 1
        texts.append(text)
        outliers.append(is_outlier(raw, own, fate))
    return FinishedList(texts, outliers)


def finish_values(
    gen: Gen,
    raws: list[str],
    run: _Run,
    own: Modifiers,
    key_of: ColumnKey,
    flags: list[str] | None,
    instants: list[Instant] | None,
) -> list[str]:
    """A column of single values, finished. A value left blank has no date and is no outlier."""
    anomaly, missing, spelled = own.anomaly, own.missing, own.format
    if anomaly is None and missing is None:
        return raws if spelled is None else [spelled(raw) for raw in raws]
    # A cell drawn again keeps what it was dealt.
    held = gen.held[0].fate if gen.held else None
    decks = fate_decks(own, key_of) if held is None else FateDecks(lambda _i: held.spiked, _never)
    when = None if missing is None else missing.when
    noted = _eligible_rows(run) if reads_own_value(when) else None
    out: list[str] = []
    number = 0
    for i, raw in enumerate(raws):
        spiked = decks.spiked(i)
        may = when is None or missing_row_eligible(
            when,
            run.has_column,
            run.value_at,
            per_row.absolute_row(run, i),
            after_spike(raw, own, spiked),
            run.lists,
        )
        if noted is not None:
            noted.append(may)
        blank = may and decks.blank(number)
        number += may
        # A value the condition answers otherwise about would change the share among those it picks.
        if held is not None and held.eligible is not None:
            blank = may != held.eligible
        fate = Fate(spiked, blank)
        if blank and instants and instants[i] is not None:
            instants[i] = NO_DATE
        if flags is not None:
            flags[i] = label(is_outlier(raw, own, fate))
        out.append(printed(raw, own, fate))
    return out


def _eligible_rows(run: _Run) -> list[bool] | None:
    """Where a column notes which of its values ``missing_when="_value > 5"`` picked; see
    ``Fate.eligible``."""
    if run.eligible is None or run.stream_id is None or run.per_row:
        return None
    noted: list[bool] = []
    run.eligible[run.stream_id] = noted
    return noted


def missing_row_eligible(
    when: str | None,
    has: Callable[[str], bool] | None,
    value_at: Callable[[str, int], str | None] | None,
    row: int,
    value: str,
    lists: dict[str, Callable[[int], list[str]]] | None,
) -> bool:
    """Is this row eligible to go missing? ``True`` for every row when there is no condition.

    The scope is deliberately the one ``if=`` gets, plus a single reserved name: ``_value`` is
    what this generator produced for the row, which is what MNAR means. Everything else
    resolves through the caller's column reader — the in-memory engine's finished columns, the
    streaming engine's lazy registry — so a condition reaches another column exactly as far as
    the rest of the language does, and no further.

    Shared with the streaming engine rather than written twice: a condition answered one way in
    one engine and another way in the next is the silent wrong file this project exists to
    prevent.
    """
    if when is None:
        return True
    items = per_row.lists_at(lists, row)
    return as_condition(
        when,
        lambda name: name == imperfections.MISSING_VALUE_NAME or (has is not None and has(name)),
        lambda name: (
            value
            if name == imperfections.MISSING_VALUE_NAME
            else ((value_at(name, row) if value_at is not None else None) or "")
        ),
        None
        if items is None
        else lambda name: None if name == imperfections.MISSING_VALUE_NAME else items(name),
    )
