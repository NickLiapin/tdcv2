"""Blanks and outliers, on purpose.

Real data has holes and it has values nobody expected. A dataset that has neither is the wrong
dataset to test against: the code that trips over an empty field or a price a thousand times too
large is exactly the code worth exercising.

Both are shares, and exact ones: ``engine/modifiers.py`` deals them. The order is the contract —
outliers first, then blanks, then formatting. Spiking after blanking would multiply an empty string,
and formatting before either would format a value about to be replaced.
"""

from __future__ import annotations

import math
import re
from dataclasses import dataclass

from ..lib import numbers
from ..lib.text import trim
from .accumulate import multiply_text

#: The value this row would have held, inside ``missing_when`` — what makes MNAR MNAR.
#: Named like the run's other built-ins (``_count``, ``_first``, ``_last``, ``_total``)
#: because it is one: a name the language provides rather than one a config declares.
MISSING_VALUE_NAME = "_value"

_DEFAULT_FACTOR = 10.0


@dataclass(frozen=True, slots=True)
class Missing:
    """``missing="p"``, with an optional ``missing_as="NULL"`` and ``missing_when="…"``.

    ``missing_when`` is the one attribute that names the mechanism:

        MCAR  missing="0.2"                                  every row eligible
        MAR   missing="0.4" missing_when="Age < 30"           another column decides
        MNAR  missing="0.5" missing_when="_value > 150000"    the hidden value decides

    Kept as source text, not a parsed tree: the evaluator takes text, and the streaming
    engine builds this spec per row, so a tree parsed here would be parsed a million times
    instead of cached where the expression layer already caches it.
    """

    probability: float
    token: str
    when: str | None = None


@dataclass(frozen=True, slots=True)
class Anomaly:
    """``anomaly="p"`` with an optional ``anomaly_factor="10"``."""

    probability: float
    factor: float


def without_missing(attrs: dict[str, str]) -> dict[str, str]:
    """The same attributes, which leave no cell blank."""
    own = ("missing", "missing_as", "missing_when")
    return {name: value for name, value in attrs.items() if name not in own}


def parse_missing(attrs: dict[str, str]) -> Missing | None:
    raw = attrs.get("missing")
    if raw is None or not trim(raw):
        return None
    when = trim(attrs.get("missing_when") or "")
    return Missing(_probability(raw, "missing"), attrs.get("missing_as", ""), when or None)


def parse_anomaly(attrs: dict[str, str]) -> Anomaly | None:
    raw = attrs.get("anomaly")
    if raw is None or not trim(raw):
        return None
    p = _probability(raw, "anomaly")

    factor_raw = attrs.get("anomaly_factor")
    if factor_raw is None or not trim(factor_raw):
        factor = _DEFAULT_FACTOR
    else:
        try:
            factor = float(trim(factor_raw))
            if not math.isfinite(factor):
                raise ValueError
        except ValueError:
            raise ValueError(f'anomaly: anomaly_factor "{factor_raw}" must be a number') from None
    return Anomaly(p, factor)


def spike(value: str, factor: float) -> str:
    """One value made an outlier, or returned untouched when the spike leaves it as it was."""
    outlier = spike_of(value, factor)
    return value if outlier is None else outlier


def spike_of(text: str, factor: float) -> str | None:
    """The outlier ``text`` becomes at ``factor``, or ``None`` when the spike leaves it as it was.

    ``None`` for anything that is not a plain decimal, and for a product that prints the same —
    ``0 × 10`` is ``0``, and a factor of 1 moves nothing at all. ``anomaly_flag`` is true exactly
    where this answers, because the flag is the ground truth a detector is graded on, and a row
    whose printed value did not move is not an outlier however it was selected. The flag used to
    record the selection, so ``0`` sat beside ``true`` and ``anomaly_factor="1"`` flagged every
    selected row of a column nothing had touched.
    """
    if spikeable(text) is None:
        return None
    outlier = _keep_shape(text, factor)
    return None if outlier == text else outlier


#: A plain decimal: an optional minus, digits, an optional fraction. ASCII digits only, as the
#: reference's ``\d`` reads them — Python's own ``\d`` would also take ``٣``.
_PLAIN_DECIMAL = re.compile(r"-?[0-9]+(?:\.[0-9]+)?")


def spikeable(text: str) -> float | None:
    """The number an anomaly may spike this text as, or ``None`` when it is not one.

    Only a plain decimal counts, because that is the shape ``_keep_shape`` knows how to keep.
    Each host's own number parser says yes to a different set, and every extra yes was a wrong
    answer: ``float`` reads ``1_000``, ``1e3``, ``+7`` and ``" 5"``, JavaScript's ``Number`` read an
    empty cell as 0 and ``0x10`` as hexadecimal, Java's ``parseDouble`` reads ``1d``. One pattern,
    spelled the same in all five, is the only answer they can share.

    Asked through ``spike_of`` by every road that decides a spike or its flag — the plain pass, a
    ``repeat=`` element, the streaming modifier and flag — and directly by the TDC243 and TDC329
    checks, so none of them can disagree.
    """
    return float(text) if _PLAIN_DECIMAL.fullmatch(text) else None


def _keep_shape(original: str, factor: float) -> str:
    """The spike keeps the SHAPE of the value it replaced.

    Multiplying and re-stringifying threw away everything the column had already been
    rendered with — the zero padding length= asked for, and the decimal places decimals=
    asked for — so the outlier rows were the only ones in the file with a different shape:

        length="5"    00014 00046 00053 ...  and then  117
        decimals="2"  85.66 40.97 11.52 ...  and then  6.445

    A column of fixed-width identifiers stopped being fixed width on exactly the rows a test
    is about to exercise, and a column declared with decimals is typed a float in Parquet — a
    third place is a value the declared type never promised. An outlier is meant to be far
    from the others in VALUE, not in format.

    So: the same number of decimal places, and at least the same digit width where the
    column was zero-padded. The padding only ever adds, so a spike that genuinely outgrew
    the width keeps its extra digits — which is the whole point of one.
    """
    dot = original.find(".")
    places = 0 if dot < 0 else len(original) - dot - 1

    # Multiplied digit by digit, and rounded once, a half away from zero. A double holds fifteen
    # digits, so an account number of twenty-five came back as `1.69…e+25`.
    text = multiply_text(original, numbers.to_text(factor), places)

    # Only a value that was ZERO-PADDED has a width to preserve. `12.89` is five characters
    # wide because the number is, not because the column asked for five.
    bare = original[1:] if original.startswith("-") else original
    whole_part = bare if dot < 0 else bare[: bare.find(".")]
    if not whole_part.startswith("0") or len(whole_part) < 2:
        return text

    negative = text.startswith("-")
    body = text[1:] if negative else text
    cut = body.find(".")
    whole = body if cut < 0 else body[:cut]
    rest = "" if cut < 0 else body[cut:]
    return ("-" if negative else "") + whole.rjust(len(whole_part), "0") + rest


def _probability(raw: str, label: str) -> float:
    try:
        p = numbers.decimal(raw)
    except ValueError:
        raise ValueError(f'{label}: probability "{raw}" must be a number in [0, 1]') from None
    if not math.isfinite(p) or p < 0 or p > 1:
        raise ValueError(f'{label}: probability "{raw}" must be a number in [0, 1]')
    return p
