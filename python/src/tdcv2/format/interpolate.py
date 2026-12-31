"""``${{Name}}`` and ``${{Name|upper|mask:xxx}}`` inside a ``<data>``.

The marker itself is configurable through ``<env inject="...">``: the ``%`` in it stands for the
name and everything around it is the delimiter. A config generating shell scripts can set
``inject="<<%>>"`` and stop fighting with dollar signs.

A name that matches no sequence is left exactly as it was written, marker and all. Replacing it
with an empty string would hide a typo inside data that still looks well-formed; leaving
``${{Gendre}}`` in the output makes it obvious on the first row.
"""

from __future__ import annotations

import re
from collections.abc import Callable
from dataclasses import dataclass

from ..lib.text import trim
from .transforms import apply_filter

DEFAULT_INJECT = "${{%}}"

# The greedy first group picks the RIGHTMOST usable `%`, which is what lets an exotic wrapper
# such as inject="%{%}%" hold a literal percent sign of its own.
_INJECT_SHAPE = re.compile(r"(.+)%(.+)")

_PATTERN_CACHE: dict[str, re.Pattern[str] | None] = {}
_TEMPLATE_CACHE: dict[str, list[str | _Reference]] = {}


@dataclass(frozen=True, slots=True)
class _Filter:
    kind: str
    arg: str | None


@dataclass(frozen=True, slots=True)
class _Reference:
    name: str
    filters: list[_Filter]
    original: str
    """The marker as written, so an unknown name can be put back untouched."""


def apply(template: str, inject: str, lookup: Callable[[str], str | None]) -> str:
    """``template`` with every known reference replaced by its value on this row.

    ``lookup`` answers ``None`` for a name it does not know — a typo, which stays visible — and a
    string for one it does, including the empty string for a row a parent filtered out.
    """
    segments = compile_template(template, inject)
    if len(segments) == 1 and isinstance(segments[0], str):
        return segments[0]

    out: list[str] = []
    for segment in segments:
        if isinstance(segment, str):
            out.append(segment)
            continue
        value = lookup(segment.name)
        if value is None:
            out.append(segment.original)
            continue
        out.append(_filtered(value, segment.filters))
    return "".join(out)


def _filtered(value: str, filters: list[_Filter]) -> str:
    for f in filters:
        value = apply_filter(f.kind, f.arg, value)
    return value


def can_print_nothing(template: str, inject: str, blank: Callable[[str], bool]) -> bool:
    """Can the template come out with nothing in it, when ``blank`` says which columns can be empty?

    Any text outside a reference is there on every row. A filter may turn an empty cell into
    something (``csv`` prints its quotes, a mask its own characters) and a value into nothing: a
    ``slice`` past its end, a ``replace`` that takes a word away.
    """

    def nothing(segment: str | _Reference) -> bool:
        if isinstance(segment, str):
            return segment == ""
        filters = segment.filters
        return (
            (blank(segment.name) and _filtered("", filters) == "")
            or _filtered("x", filters) == ""
            or any(f.kind == "replace" and _erases(f.arg or "") for f in filters)
        )

    return all(nothing(segment) for segment in compile_template(template, inject))


def _erases(arg: str) -> bool:
    """A ``replace:from,to`` with nothing after the comma, or no comma at all."""
    return "," not in arg or arg.endswith(",")


def compile_template(template: str, inject: str) -> list[str | _Reference]:
    """The template split into literals and references, once.

    The render loop asks for the same ``<data>`` text on every row, so compiling once turns a
    per-row regex substitution — a measured hot spot — into a plain join.
    """
    key = f"{inject}\x00{template}"
    cached = _TEMPLATE_CACHE.get(key)
    if cached is not None:
        return cached

    pattern = _pattern(inject)
    segments: list[str | _Reference] = []
    if pattern is None:
        # An inject with no `%` names nothing, so there is nothing to substitute.
        segments.append(template)
    else:
        last = 0
        for m in pattern.finditer(template):
            if m.start() > last:
                segments.append(template[last : m.start()])
            name, filters = parse_reference(m.group(1))
            segments.append(_Reference(name, filters, m.group()))
            last = m.end()
        if last < len(template):
            segments.append(template[last:])
        if not segments:
            segments.append("")
    _TEMPLATE_CACHE[key] = segments
    return segments


def names_in(text: str, inject: str) -> list[str]:
    """The names a text refers to, in the order it reads, for a check that they exist."""
    return [
        segment.name
        for segment in compile_template(text, inject)
        if isinstance(segment, _Reference)
    ]


def inject_fault(pattern: str) -> str | None:
    """What is wrong with an ``inject`` pattern, in words, or ``None`` when it can be used.

    The renderer splits it on ``(.+)%(.+)``, so it needs one ``%`` with text on BOTH sides. A
    pattern that cannot be split stops interpolation altogether, and every reference reaches the
    output as it is written. Asked of ``<env inject=>`` and of a pack header's ``inject:`` alike.
    """
    holes = pattern[1:-1].count("%")
    if holes == 1:
        return None
    named = f'inject pattern "{pattern}"'
    if holes > 1:
        return f"{named} marks {holes} holes — one marker has room for one"
    if "%" in pattern:
        return f'{named} has nothing on both sides of its "%" — interpolation will never match'
    return f'{named} has no "%" placeholder — interpolation will never match'


def sole_reference(template: str, inject: str) -> str | None:
    """The name ``template`` prints when it is one reference and nothing else, or ``None``.

    Filters change the spelling of a value, not which column it comes from."""
    segments = compile_template(template, inject)
    only = segments[0] if len(segments) == 1 else None
    return only.name if isinstance(only, _Reference) else None


def filter_texts(raw: str) -> list[str]:
    """The filters of a reference as they are written, for the renderer and the validator alike.

    A space is part of an argument — ``replace:_, `` puts one in — except the one that only lays
    the reference out: one before the next ``|``, and one before the closing braces when the
    reference opens with a space too, as ``${{ Name | upper }}`` does.
    """
    pieces = raw.split("|")[1:]
    last = len(pieces) - 1
    padded = raw.startswith(" ")
    return [
        piece[:-1] if (i < last or padded) and piece.endswith(" ") else piece
        for i, piece in enumerate(pieces)
    ]


# Filters whose argument is text, where a space is a character like any other.
_TEXT_ARGUMENT = frozenset({"mask", "replace", "group"})


def parse_reference(raw: str) -> tuple[str, list[_Filter]]:
    """``NAME ( "|" filter )*``, where a filter is a bare word or ``word:arg``.

    The argument runs to the next ``|``, which is why a mask pattern may contain anything except a
    pipe.
    """
    name = trim(raw.split("|", 1)[0])
    filters: list[_Filter] = []
    for piece in filter_texts(raw):
        colon = piece.find(":")
        if colon < 0:
            kind = trim(piece)
            if kind:
                filters.append(_Filter(kind, None))
        else:
            kind = trim(piece[:colon])
            arg = piece[colon + 1 :]
            if kind:
                filters.append(_Filter(kind, arg if kind in _TEXT_ARGUMENT else trim(arg)))
    return name, filters


def _pattern(inject: str) -> re.Pattern[str] | None:
    """``None`` when the inject has no ``%`` slot at all."""
    key = inject if inject else DEFAULT_INJECT
    if key in _PATTERN_CACHE:
        return _PATTERN_CACHE[key]

    shape = _INJECT_SHAPE.fullmatch(key)
    compiled = (
        None
        if shape is None
        # JavaScript's `.`: it counts four characters as line breaks, and Python one.
        else re.compile(
            f"{re.escape(shape.group(1))}([^\\n\\r\\u2028\\u2029]+?){re.escape(shape.group(2))}"
        )
    )
    _PATTERN_CACHE[key] = compiled
    return compiled
