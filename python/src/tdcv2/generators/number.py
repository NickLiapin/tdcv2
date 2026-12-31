"""``<gen type="number">`` — the workhorse.

Five separate ideas share one generator because they share one question, "what number goes here":
a plain range, a list of ranges, a digit count, decimals, and a set of holes punched out with
``include``/``exclude``. Splitting them into five generators would make the common case — a range
— require choosing between them.

Zero-padding is decided by how the bounds were WRITTEN, not by how large they are: ``0001..9999``
pads to four and ``1..9999`` does not. A postcode and a quantity are both numbers, and only the
config knows which one is meant.
"""

from __future__ import annotations

import functools
import math
import re
from dataclasses import dataclass

from ..distribution import deck, percent_mask
from ..lib import numbers
from ..lib.int64 import is_int64
from ..prng import rand
from ..prng.prng import Sfc32
from .int_range import SpanSet

_RANGE = re.compile(r"^\s*(-?[0-9]+)\s*\.\.\s*(-?[0-9]+)\s*$")
_SINGLE = re.compile(r"^-?[0-9]+$")
_LENGTH_RANGE = re.compile(r"^([0-9]+)\s*-\s*([0-9]+)$")
_DIGITS_ONLY = re.compile(r"^[0-9]+$")


@dataclass(frozen=True, slots=True)
class Range:
    """An inclusive integer range.

    ``width`` is how many DIGITS its bounds were written with when one has a leading zero —
    ``007..012`` is 3 — and 0 otherwise.
    """

    min: int
    max: int
    width: int


@dataclass(frozen=True, slots=True)
class Interval:
    min: int
    max: int


@dataclass(frozen=True, slots=True)
class LengthChoice:
    """One entry of ``length="2,10-12"``: a fixed width, or a range of them."""

    min: int
    max: int


def generate(attrs: dict[str, str], count: int, prng: Sfc32) -> list[str]:
    """``count`` numbers, as the attributes describe them."""
    range_spec = attrs.get("value", "").strip()
    ranges = [] if not range_spec else parse_ranges(range_spec)

    has_explicit_length = attrs.get("length") is not None
    if has_explicit_length:
        length_choices = parse_length_choices(attrs["length"])
    elif not ranges:
        length_choices = [LengthChoice(1, 1)]
    else:
        length_choices = []

    first_zero = attrs.get("first_zero")
    allow_leading_zero = (
        first_zero.strip().lower() == "true"
        if first_zero is not None
        else bool(ranges) or not has_explicit_length
    )

    percent = attrs.get("percent")
    if percent is not None and len(length_choices) <= 1:
        # It cannot select anything with one choice, but a mask that is wrong should still say so.
        percent_mask.expand(percent, len(length_choices))

    include = attrs.get("include")
    exclude = attrs.get("exclude")
    has_modifiers = bool(include and include.strip()) or bool(exclude and exclude.strip())

    allowed: list[Interval] | None = None
    allowed_width = 0
    if has_modifiers:
        if not ranges:
            raise ValueError(
                'number generator: include/exclude require a numeric range in "value", '
                'e.g. value="0..9"'
            )
        allowed = compute_allowed(ranges, include, exclude)
        allowed_width = next((r.width for r in ranges if r.width > 0), 0)

    decimals = _parse_decimals(attrs.get("decimals"))
    if decimals > 0 and ranges and allowed is None:
        # Drawn over the SCALED integers, so every representable value is equally likely, and
        # printed with the point put back: the last decimal is as exact as the first.
        scale = 10**decimals
        grid = SpanSet([(r.min * scale, r.max * scale) for r in ranges])
        return [numbers.with_point(str(grid.draw(prng)), decimals) for _ in range(count)]

    # Every number that is left is as likely as any other: `value="0..9" exclude="3"` is uniform
    # over the nine, so the intervals are drawn from as one set.
    left = None if allowed is None else SpanSet([(iv.min, iv.max) for iv in allowed])
    spans = [] if left else [SpanSet([(r.min, r.max)]) for r in ranges]

    def draw_number(width: int) -> str:
        if left is not None:
            return _padded(left.draw(prng), width, allowed_width)
        picked = 0 if len(spans) == 1 else rand.next_int(prng, 0, len(spans))
        return _padded(spans[picked].draw(prng), width, ranges[picked].width)

    widths = _materialize_widths(count, length_choices, percent, prng)
    out: list[str] = []
    for width in widths:
        if not ranges:
            out.append(_digit_string(width, allow_leading_zero, prng))
            continue
        drawn = draw_number(width)
        # Redraw a leading zero away, but only so many times — a range of zeroes has none else.
        guard = 0
        while not allow_leading_zero and drawn.startswith(("0", "-0")) and guard < 100:
            drawn = draw_number(width)
            guard += 1
        out.append(drawn)
    return out


def keeps_leading_zeros(attrs: dict[str, str]) -> bool:
    """Can this column print a zero in front of a value — ``007``, a width the config asked for?

    An integer column would drop that zero, so a typed output keeps such a column as text. The
    answer follows :func:`generate`: which width a value is padded to, and when none is.
    """
    if attrs.get("distribution", "").strip():
        return False
    length = attrs.get("length")
    asked = 0 if length is None else max(c.max for c in parse_length_choices(length))
    first_zero = attrs.get("first_zero")
    value = attrs.get("value", "").strip()
    if not value:
        return asked > 1 and first_zero is not None and first_zero != "false"

    ranges = parse_ranges(value)
    include, exclude = attrs.get("include"), attrs.get("exclude")
    modified = bool((include or "").strip()) or bool((exclude or "").strip())
    if not modified and _parse_decimals(attrs.get("decimals")) > 0:
        return False
    spans = [(r.min, r.max, r.width) for r in ranges]
    if modified:
        shared = next((r.width for r in ranges if r.width > 0), 0)
        spans = [(iv.min, iv.max, shared) for iv in compute_allowed(ranges, include, exclude)]
    return any(_pads_with_zeros(lo, hi, asked, width, first_zero) for lo, hi, width in spans)


def _pads_with_zeros(lo: int, hi: int, asked: int, width: int, first_zero: str | None) -> bool:
    # The two widths of `_padded`: `length` counts the minus, a written range does not.
    digits = asked or width
    if digits < 2:
        return False
    full = _count_from(lo, hi, 10 ** (digits - 1))
    full += _count_from(-hi, -lo, 10 ** (digits - 2 if asked else digits - 1))
    short = hi - lo + 1 - full
    # `first_zero="false"` draws again while the text starts with a zero, a hundred times at most:
    # enough unless most values are short, and never enough when all of them are.
    return short > full if first_zero == "false" else short > 0


def _count_from(lo: int, hi: int, floor: int) -> int:
    """How many of the numbers ``lo..hi`` are ``floor`` or above."""
    return max(0, hi - max(lo, floor) + 1)


def every_value_above(attrs: dict[str, str], floor: int) -> bool:
    """Is every value this column can draw above ``floor``?"""
    value = attrs.get("value", "").strip()
    if not value:
        return False
    allowed = compute_allowed(parse_ranges(value), attrs.get("include"), attrs.get("exclude"))
    return all(interval.min > floor for interval in allowed)


def weighted_length_choices(attrs: dict[str, str]) -> list[LengthChoice] | None:
    """The length groups ``percent=`` apportions between, or ``None`` when there is no split.

    Which group a row lands in is dealt from a deck keyed by the column, so every engine reads it
    at the row's number in its group rather than drawing it — with one row to apportion, the largest
    share would take everything and an 85/15 split would silently become 100/0.
    """
    length = attrs.get("length")
    percent = attrs.get("percent")
    if length is None or percent is None or not percent.strip():
        return None
    try:
        choices = parse_length_choices(length)
    except ValueError:
        return None
    return choices if len(choices) > 1 else None


#: What a value is TURNED INTO after it is drawn: spiked, blanked, re-spelled. A length group's
#: column applies these once, over the column, on the keyed ``#anom``/``#miss`` streams.
_VALUE_MODIFIERS = frozenset(
    {"anomaly", "anomaly_factor", "missing", "missing_as", "missing_when", "mask", "case"}
)


def pin_length(attrs: dict[str, str], group: LengthChoice) -> dict[str, str]:
    """The same attributes pinned to one length group, with ``percent`` dropped.

    The modifiers are dropped too. The column applies them to the digits this build returns, and
    a build that applied them as well blanked and spiked twice: the streaming engines did, off
    two different streams, while the in-memory engine did it once off the row's own.
    """
    return without_modifiers(with_length(attrs, group))


def without_modifiers(attrs: dict[str, str]) -> dict[str, str]:
    """The same attributes with nothing that re-spells or blanks the value once it is drawn."""
    return {k: v for k, v in attrs.items() if k not in _VALUE_MODIFIERS}


def with_length(attrs: dict[str, str], group: LengthChoice) -> dict[str, str]:
    """The same attributes held to one length group, with ``percent`` dropped.

    Everything else stays: an element of a repeating column applies its own modifiers.
    """
    out = {k: v for k, v in attrs.items() if k not in ("percent", "length")}
    out["length"] = str(group.min) if group.min == group.max else f"{group.min}-{group.max}"
    return out


def parse_ranges(source: str) -> list[Range]:
    """What ``value=`` on a ``<gen type="number">`` may say.

    ``bit`` · ``45`` · ``10,20,35`` · ``34..89`` · ``[10..20],[30..40]`` ·
    ``0,10..20,99`` — brackets optional throughout.

    The single value and the comma list are the additions. ``number`` used to be
    a generator of RANGES: a bare number was refused, so "always 50" and "one of
    these numbers" had to be written as ``<gen type="text">`` — a list of strings
    that happen to look numeric. That is how arithmetic ended up on the text
    generator, and why ``anomaly=`` on ``hello,50,error,20`` silently delivers
    half the rate it was asked for. Every form here either parsed before or was
    rejected outright, so nothing that runs today changes by a byte.
    """
    spec = source.strip()
    if not spec:
        raise ValueError("number generator: range is empty")
    if spec == "bit":
        return [Range(0, 1, 0)]

    # Split, then parse each piece with an anchored pattern — never one regex
    # over the whole string. ``^\[\s*([^\]]+?)\s*\]`` once said what the bracket
    # form means, but ``\s*`` and ``[^\]]+?`` can both match a space, so an
    # unclosed bracket made the engine try every way to divide the run between
    # them: ``value="["`` followed by four thousand spaces took a minute. A
    # generator that hangs on its own config is not a slow path, it is a stopped
    # program. Splitting on a comma is linear.
    return list(_parse_ranges_once(spec, source))


# Memoised for the same reason as a regex pattern: the streaming engine reads ``value=`` again on
# every row, and the answer depends on the text alone. A tuple, so no caller can change the copy
# the next row gets.
@functools.lru_cache(maxsize=256)
def _parse_ranges_once(spec: str, source: str) -> tuple[Range, ...]:
    return tuple(_parse_range_item(piece, source) for piece in spec.split(","))


def _parse_range_item(piece: str, source: str) -> Range:
    """One comma-separated piece: ``45``, ``34..89``, or either in brackets."""
    item = piece.strip()
    if item.startswith("["):
        if not item.endswith("]"):
            raise ValueError(f'number generator: invalid range list "{source}"')
        item = item[1:-1].strip()
    # A bracket left INSIDE a piece means the list itself is malformed — a
    # missing comma, as in ``[1..9] [2..3]``. Saying "invalid range list" there
    # is the useful answer.
    if "[" in item or "]" in item:
        raise ValueError(f'number generator: invalid range list "{source}"')
    if not item:
        raise ValueError(f'number generator: invalid range list "{source}"')
    # A bare number is the range of one point, so the drawing code, the uniq
    # capacity check and include/exclude all keep working on it unchanged.
    if _SINGLE.match(item):
        return _make_range(item, item, item)
    return _parse_range(item)


def _parse_range(text: str) -> Range:
    m = _RANGE.match(text)
    if not m:
        raise ValueError(f'number generator: invalid range "{text}" (expected MIN..MAX)')
    return _make_range(m.group(1), m.group(2), text)


def _make_range(min_text: str, max_text: str, source: str) -> Range:
    minimum, maximum = int(min_text), int(max_text)
    if not is_int64(minimum) or not is_int64(maximum) or minimum > maximum:
        raise ValueError(f'number generator: invalid numeric range "{source}"')
    return Range(minimum, maximum, _infer_width(min_text, max_text))


def _infer_width(min_text: str, max_text: str) -> int:
    """Zero-padding is implied by the way the bounds were written, never by their magnitude."""
    # The minus is not a digit: `-05..05` is two digits wide on both sides of zero.
    written = [bound.removeprefix("-") for bound in (min_text, max_text)]
    has_leading_zeros = any(len(digits) > 1 and digits.startswith("0") for digits in written)
    return max(len(digits) for digits in written) if has_leading_zeros else 0


def parse_length_choices(source: str) -> list[LengthChoice]:
    spec = source.strip()
    if not spec:
        raise ValueError("number generator: length is empty")
    out: list[LengthChoice] = []
    for raw in spec.split(","):
        part = raw.strip()
        if _DIGITS_ONLY.match(part):
            n = int(part)
            out.append(_to_length_choice(n, n, source))
            continue
        m = _LENGTH_RANGE.match(part)
        if m:
            out.append(_to_length_choice(int(m.group(1)), int(m.group(2)), source))
            continue
        raise ValueError(f'number generator: invalid length "{source}"')
    return out


#: The longest text any of the five implementations can hold.
MAX_LENGTH = 2147483647


def _to_length_choice(minimum: int, maximum: int, source: str) -> LengthChoice:
    if minimum <= 0 or maximum > MAX_LENGTH or minimum > maximum:
        raise ValueError(f'number generator: invalid length "{source}"')
    return LengthChoice(minimum, maximum)


def _parse_decimals(raw: str | None) -> int:
    if raw is None or not raw.strip():
        return 0
    try:
        value = numbers.whole(raw)
    except ValueError:
        raise ValueError(f'number decimals must be an integer 0..10, got "{raw}"') from None
    if value < 0 or value > 10:
        raise ValueError(f'number decimals must be an integer 0..10, got "{raw}"')
    return value


def _parse_interval_list(source: str, label: str) -> list[Interval]:
    spec = source.strip()
    if not spec:
        raise ValueError(f"number generator: {label} is empty")
    out: list[Interval] = []
    for raw in spec.split(","):
        part = raw.strip()
        m = _RANGE.match(part)
        written = m.groups() if m else (part, part) if _SINGLE.match(part) else None
        a, b = (int(written[0]), int(written[1])) if written else (None, None)
        if a is not None and b is not None and is_int64(a) and is_int64(b):
            if a > b:
                raise ValueError(f'number generator: {label} range "{part}" is reversed')
            out.append(Interval(a, b))
            continue
        raise ValueError(f'number generator: invalid {label} "{source}"')
    return out


def compute_allowed(base: list[Range], include: str | None, exclude: str | None) -> list[Interval]:
    """The range with holes punched out and extras added, as a set of disjoint intervals."""
    combined = [Interval(r.min, r.max) for r in base]
    if include and include.strip():
        combined.extend(_parse_interval_list(include, "include"))
    combined = _merge(combined)
    if exclude and exclude.strip():
        combined = _subtract(combined, _parse_interval_list(exclude, "exclude"))
    if not combined:
        raise ValueError("number generator: the range is empty after include/exclude")
    return combined


def _merge(intervals: list[Interval]) -> list[Interval]:
    merged: list[Interval] = []
    for iv in sorted(intervals, key=lambda x: (x.min, x.max)):
        # Adjacent counts as overlapping: 1..3 and 4..6 are one run of integers.
        if merged and iv.min <= merged[-1].max + 1:
            last = merged.pop()
            merged.append(Interval(last.min, max(last.max, iv.max)))
        else:
            merged.append(iv)
    return merged


def _subtract(ranges: list[Interval], excludes: list[Interval]) -> list[Interval]:
    result = list(ranges)
    for ex in excludes:
        following: list[Interval] = []
        for r in result:
            if ex.max < r.min or ex.min > r.max:
                following.append(r)
                continue
            if ex.min > r.min:
                following.append(Interval(r.min, ex.min - 1))
            if ex.max < r.max:
                following.append(Interval(ex.max + 1, r.max))
        result = following
    return result


def _materialize_widths(
    count: int, choices: list[LengthChoice], percent: str | None, prng: Sfc32
) -> list[int]:
    widths = [0] * count
    if not choices:
        return widths

    if percent is None:
        selected = _random_length_choices(count, choices, prng)
    else:
        # With `percent`, the length groups are dealt from a deck keyed by one draw — the shape
        # a column with no name of its own gets. A named column deals them on its own `#lenpct`
        # stream before it ever gets here.
        dealt = deck.deck_of(
            deck.mask_weights(percent, len(choices)), math.floor(prng.next() * 2**32)
        )
        selected = [choices[deck.category_at(dealt, i)] for i in range(count)]

    for i in range(count):
        c = selected[i]
        widths[i] = c.min if c.min == c.max else rand.next_int(prng, c.min, c.max + 1)
    return widths


def _random_length_choices(
    count: int, choices: list[LengthChoice], prng: Sfc32
) -> list[LengthChoice]:
    if len(choices) == 1:
        return [choices[0]] * count
    return [choices[rand.next_int(prng, 0, len(choices))] for _ in range(count)]


def _digit_string(width: int, allow_leading_zero: bool, prng: Sfc32) -> str:
    out = []
    for i in range(width):
        minimum = 1 if i == 0 and not allow_leading_zero else 0
        out.append(str(rand.next_int(prng, minimum, 10)))
    return "".join(out)


def _padded(value: int, length: int, digits: int) -> str:
    """A drawn number at its width, the zeros between the sign and the digits: ``-045``.

    ``length`` is a display width, so it counts characters: at ``length="4"`` both ``0045`` and
    ``-045`` are four wide and the column lines up. The width a range was WRITTEN with counts
    digits, so ``-05..05`` prints ``-03`` and ``03``, the way its own bounds are spelled.
    """
    sign = "-" if value < 0 else ""
    width = length - len(sign) if length > 0 else digits
    return sign + str(abs(value)).rjust(width, "0")
