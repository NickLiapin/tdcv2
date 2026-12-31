"""The per-generator rules, kept apart from the structural ones so neither file grows unreadable.

Most of these work by handing the attribute to the generator's own parser and reporting what it
says. That is deliberate: a validator with its own idea of what a valid range looks like drifts
from the generator that actually reads it, and then a config passes validation and fails at run
time — the worst of both.
"""

from __future__ import annotations

import re

from ..date import locales as date_locales
from ..format import transforms
from ..generators import advanced_regex, number, regex
from ..generators import repeat as repeat_gen
from ..lib import numbers
from ..lib.text import pattern, trim
from ..unicode import alphabets, char_set

# Names the engine owns; a sequence may not claim one.
BUILTINS = frozenset({"_count", "_first", "_last", "_total", "_item", "_item_id"})

# Attributes a named distribution replaces, so carrying both is a contradiction.
DISTRIBUTION_CONFLICTS = ("value", "percent", "length", "first_zero", "include", "exclude")

_WHOLE = re.compile(r"^[0-9]+$")
_RANGE = pattern(r"^[0-9]+\s*-\s*[0-9]+$")


#: The names every row has. ``_item`` and ``_item_id`` are not among them: they exist only where
#: a line or a group walks a list with ``each=``, which publishes them itself. Read anywhere else
#: they resolved to nothing and were printed as written — refused by the reference, and accepted
#: by the four ports.
#:
#: In the order the reference offers them as a near name; a set of them is below.
ROW_BUILTIN_ORDER = ("_count", "_first", "_last", "_total")

ROW_BUILTINS = frozenset(ROW_BUILTIN_ORDER)


def is_builtin(name: str) -> bool:
    return name in BUILTINS


def is_row_builtin(name: str) -> bool:
    return name in ROW_BUILTINS


def regex_problem(pattern: str, max_length: int) -> str | None:
    """What is wrong with the pattern under the finite subset, or nothing."""
    try:
        regex.compile_pattern(pattern, max_length)
    except ValueError as e:
        return str(e)
    return None


def advanced_regex_problem(pattern: str, max_length: int) -> str | None:
    try:
        advanced_regex.compile_pattern(pattern, max_length)
    except ValueError as e:
        return str(e)
    return None


def number_range_problem(value: str) -> str | None:
    try:
        number.parse_ranges(value)
    except ValueError as e:
        return str(e)
    return None


def is_known_alphabet(name: str) -> bool:
    return alphabets.chars(name) is not None


def is_known_date_locale(name: str) -> bool:
    return date_locales.is_known(name)


def is_known_filter(name: str) -> bool:
    return transforms.is_filter_name(name)


def alphabet_names() -> list[str]:
    return alphabets.names()


def is_boolean_text(raw: str) -> bool:
    return raw in ("true", "false")


def is_valid_length(raw: str) -> bool:
    """A positive integer, a ``min-max`` range, or a comma-separated list of those."""
    for part in raw.split(","):
        p = trim(part)
        if not _WHOLE.match(p) and not _RANGE.match(p):
            return False
        bounds = [numbers.whole(n) for n in p.split("-")]
        if bounds[0] <= 0 or bounds[0] > bounds[-1] or bounds[-1] > number.MAX_LENGTH:
            return False
    return True


def repeat_unsupported_reason(type_: str | None) -> str | None:
    """Why ``repeat=`` is refused on this generator type, or nothing when it is allowed."""
    if type_ in ("increment", "decrement", "timeseries", "pattern"):
        return "its value depends on the row index, which a variable-length list makes unknowable"
    return None


def has_repeat(attrs: dict[str, str]) -> bool:
    return repeat_gen.parse(attrs) is not None


def distinct_pool_size(type_: str | None, attrs: dict[str, str]) -> int | None:
    """How many different values this generator can offer, when the config alone says so.

    ``None`` means "not knowable here" — never a guess. A pack file, a regex or a date shape
    is read while generating, so those fall to the run-time refusal instead.
    """
    value = trim(attrs.get("value") or "")
    if not value:
        return None

    if type_ == "text":
        return len({trim(v) for v in value.split(",")})

    # A one-character symbol draws from its inline set, so the set IS the pool. Only the
    # plain shape is counted: a named `alphabet`, `include`/`exclude`, or a length above one
    # all change the answer, and a refusal built on a guess is worse than no refusal.
    if type_ == "symbol":
        plain = (
            not (attrs.get("alphabet") or "")
            and not (attrs.get("include") or "")
            and not (attrs.get("exclude") or "")
            and trim(attrs.get("length") or "") in ("", "1")
        )
        if not plain:
            return None
        try:
            return len(set(char_set.parse(value)))
        except ValueError:
            return None  # A malformed set is the charset error, not this one.

    if type_ == "number":
        dots = value.find("..")
        if dots < 0:
            return None
        if trim(attrs.get("decimals") or ""):
            return None
        try:
            lo = numbers.whole(value[:dots])
            hi = numbers.whole(value[dots + 2 :])
        except ValueError:
            return None  # Only whole-number ranges have a countable pool.
        return hi - lo + 1 if hi >= lo else None

    return None
