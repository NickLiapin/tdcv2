"""An attribute that says something about another one, written without that other one.

``missing_as="N/A"`` is what an empty cell prints, and with no ``missing=`` no cell is empty;
``oldest="30"`` bounds the age of a birthday, and no birthday is drawn beside ``from=`` and
``to=``. Each of these was accepted by ``check`` and read by nobody, so the column came out as if
it had not been written. They are refused with the attribute they wait for.
"""

from __future__ import annotations

from collections.abc import Callable, Mapping
from dataclasses import dataclass

from ..lib.text import trim

Attrs = Mapping[str, str]

#: Where the values of a generator come from, for the types that do not read ``value=``.
_VALUE_COMES_FROM = {
    "file": "The values are the lines of the file src= names.",
    "formula": "The value is what expr= computes.",
    "http": "The values are what the service at src= answers.",
    "pattern": "The shape is drawn by points=, src=, or upper= and lower=.",
    "running": "The total is built from the column of= names.",
    "stat": "The statistic is taken over the column of= names.",
    "timeseries": "The series is built from base=, trend=, period=, amplitude= and noise=.",
}


@dataclass(frozen=True, slots=True)
class _Companion:
    holds: Callable[[Attrs], bool]
    """Whether the attribute it waits for is there."""

    why: str
    hint: str
    type: str | None = None
    """The one type the rule is about; every type when it is left out."""


def _text(attrs: Attrs, name: str) -> str:
    return trim(attrs.get(name) or "")


def _is_drawn_date(attrs: Attrs) -> bool:
    """A date the run draws: not one fixed day or moment, and not a range it walks."""
    if _text(attrs, "order") == "sequential":
        return False
    value = _text(attrs, "value")
    if value in ("", "birth") or ".." in value:
        return True
    return any(name in attrs for name in ("from", "to", "range"))


def _has_wave(raw: str | None) -> bool:
    """Blank reads as absent, and ``0`` on its own says "no wave" outright."""
    return any(trim(entry) not in ("", "0") for entry in (raw or "").split(","))


_BIRTH = _Companion(
    type="date",
    # Beside `of=` TDC264 refuses both ages with the rest of what bounds a draw.
    holds=lambda attrs: _text(attrs, "value") == "birth" or _text(attrs, "of") != "",
    why='has no value="birth" on the same <gen> — no birthday is drawn',
    hint='oldest= and youngest= bound the age in value="birth". The bounds of any other date are '
    "from= and to=.",
)

_COMPANIONS = {
    "missing_as": _Companion(
        holds=lambda attrs: _text(attrs, "missing") != "",
        why="has no missing= on the same <gen> — no cell is left empty",
        hint='missing_as= is what an empty cell prints. Add missing="0.1" to empty one cell in '
        "ten, or remove missing_as=.",
    ),
    "anomaly_factor": _Companion(
        holds=lambda attrs: _text(attrs, "anomaly") != "",
        why="has no anomaly= on the same <gen> — no value becomes an outlier",
        hint='anomaly_factor= is how far an outlier is pushed. Add anomaly="0.05" to push one '
        "value in twenty, or remove anomaly_factor=.",
    ),
    "oldest": _BIRTH,
    "youngest": _BIRTH,
    "precision": _Companion(
        type="date",
        holds=_is_drawn_date,
        why="has nothing to round — this date is not drawn from a range",
        hint="precision= is the step of a date drawn from a range. One fixed date is printed as "
        'it is, and a range walked by order="sequential" moves by step=.',
    ),
    "decimals": _Companion(
        type="file",
        holds=lambda attrs: _text(attrs, "read") == "quantile",
        why='has no read="quantile" on the same <gen> — a line is printed as the file has it',
        hint='decimals= rounds the numbers read="quantile" computes between the lines of the '
        'file. Add read="quantile", or remove decimals=.',
    ),
    "delimiter": _Companion(
        type="file",
        holds=lambda attrs: _text(attrs, "column") != "",
        why="has no column= on the same <gen> — every line is one whole value",
        hint="delimiter= splits a line of a CSV file into columns. Add column= to read one of "
        "them, or remove delimiter=.",
    ),
    "period": _Companion(
        type="timeseries",
        holds=lambda attrs: _text(attrs, "amplitude") != "" or not _has_wave(attrs.get("period")),
        why="has no amplitude= on the same <gen> — the wave has no height",
        hint="Add amplitude= (how far the wave rises above the level), or remove period=.",
    ),
    # Beside `peak_at=` TDC253 already asks for the period.
    "amplitude": _Companion(
        type="timeseries",
        holds=lambda attrs: (
            _text(attrs, "period") != ""
            or _text(attrs, "peak_at") != ""
            or not _has_wave(attrs.get("amplitude"))
        ),
        why="has no period= on the same <gen> — the wave has no length",
        hint="Add period= (the length of one season, in rows), or remove amplitude=.",
    ),
}


def unread(name: str, type_: str | None, attrs: Attrs) -> tuple[str, str] | None:
    """Why nobody reads ``name`` on a ``<gen>`` of this type, or ``None`` when somebody does.

    The message and the hint.
    """
    if name == "value":
        source = _VALUE_COMES_FROM.get(type_ or "")
        if source is None:
            return None
        return f'a type="{type_}" generator does not read value=', source
    rule = _COMPANIONS.get(name)
    if rule is None or (rule.type is not None and rule.type != type_) or rule.holds(attrs):
        return None
    return f'{name}="{attrs.get(name) or ""}" {rule.why}', rule.hint
