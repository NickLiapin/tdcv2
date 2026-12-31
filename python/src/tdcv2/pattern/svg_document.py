"""The shapes an SVG file draws.

What a browser would not draw is not read: comments, a shape that only stands in ``<defs>``,
``<clipPath>``, ``<marker>`` or ``<symbol>``, and what ``display`` or ``visibility`` hides. A shape
that ``<use>`` draws is read where it is drawn. Colours, opacity and line widths are not looked at,
and neither is a style sheet inside the file.
"""

from __future__ import annotations

import math
import re
from dataclasses import dataclass, field

from .svg_numbers import SPACES, SvgNumbers, trimmed
from .svg_path import (
    IDENTITY,
    Matrix,
    Point,
    apply,
    arc_points,
    flatten_path,
    multiply,
    parse_transform,
)


@dataclass(frozen=True, slots=True)
class SvgCurve:
    """One curve found in the document, already in user space."""

    points: list[Point]
    #: A shape PRIMITIVE — ``<rect>``, ``<circle>``, ``<ellipse>`` — rather than a drawn curve.
    #: In a chart export these are frames, backgrounds and dots on the line.
    primitive: bool
    #: The four corners of a ``<rect>``, however round it draws them.
    corners: list[Point] | None = None


@dataclass(slots=True, eq=False)
class _Element:
    #: The name without its prefix, in lower case.
    name: str
    prefix: str
    attrs: dict[str, str]
    children: list[_Element] = field(default_factory=list)


@dataclass(slots=True)
class _Document:
    root: _Element
    ids: dict[str, _Element]
    #: The prefixes that stand for SVG itself: ``<svg:path>``.
    prefixes: set[str]


#: The width and the height a length in ``%`` is measured against.
_Viewport = tuple[float, float]

_NAMESPACE = "http://www.w3.org/2000/svg"

#: Elements that hold no shapes, so one left without its closing tag swallows nothing.
_LEAVES = frozenset(("path", "polyline", "polygon", "line", "rect", "circle", "ellipse", "use"))

_ENTITY = re.compile(r"&(#[0-9]+|#x[0-9A-Fa-f]+|[a-z]+);")
_NAMED = {"lt": "<", "gt": ">", "amp": "&", "quot": '"', "apos": "'"}

_LOWER = str.maketrans("ABCDEFGHIJKLMNOPQRSTUVWXYZ", "abcdefghijklmnopqrstuvwxyz")


def _lower(text: str) -> str:
    """A–Z only: the same in every implementation, whatever the locale."""
    return text.translate(_LOWER)


def _decode(raw: str) -> str:
    """``&#10;`` and its like, which an editor writes for the line breaks in a long path."""

    def character(hit: re.Match[str]) -> str:
        name = hit.group(1)
        if not name.startswith("#"):
            return _NAMED.get(name, hit.group())
        digits, base = (name[2:], 16) if name[1] == "x" else (name[1:], 10)
        significant = digits.lstrip("0") or "0"
        # Three digits hold everything below 128, and a longer number is not worth reading.
        code = int(significant, base) if len(significant) <= 3 else 128
        return chr(code) if code < 128 else hit.group()

    return _ENTITY.sub(character, raw)


def _parse(svg: str) -> _Document:
    """A hand-rolled reader, not a full XML parser.

    Names, attributes and nesting are all it needs.
    """
    root = _Element("g", "", {})
    ids: dict[str, _Element] = {}
    prefixes = {"", "svg"}
    stack = [root]
    size = len(svg)

    def past(mark: str, start: int) -> int:
        """The position after ``mark``, or the end of the text."""
        at = svg.find(mark, start)
        return size if at < 0 else at + len(mark)

    i = 0
    while True:
        i = svg.find("<", i)
        if i < 0 or i + 1 >= size:
            break
        if svg.startswith("<!--", i):
            i = past("-->", i + 4)
            continue
        if svg.startswith("<![CDATA[", i):
            i = past("]]>", i + 9)
            continue
        if svg.startswith("<!", i):
            # A DOCTYPE, which may hold declarations of its own between square brackets.
            end = past(">", i)
            inner = svg.find("[", i)
            i = past(">", past("]", inner)) if 0 <= inner < end else end
            continue
        if svg.startswith("<?", i):
            i = past("?>", i + 2)
            continue
        closing = svg[i + 1] == "/"
        start = i + 2 if closing else i + 1
        letter = svg[start : start + 1]
        if not (letter == "_" or "a" <= _lower(letter) <= "z"):
            i += 1
            continue
        at = start
        while at < size and svg[at] not in _ENDS_NAME:
            at += 1
        prefix, colon, local = svg[start:at].partition(":")
        name = _lower(local if colon else prefix)
        if not colon:
            prefix = ""

        if closing:
            k = len(stack) - 1
            while k > 0 and not (stack[k].name == name and stack[k].prefix == prefix):
                k -= 1
            if k > 0:
                del stack[k:]
            i = past(">", at)
            continue

        attrs: dict[str, str] = {}
        self_closing = False
        while at < size and svg[at] != ">":
            char = svg[at]
            if char in SPACES or char in "/=":
                self_closing = char == "/"
                at += 1
                continue
            self_closing = False
            name_start = at
            while at < size and svg[at] not in _ENDS_NAME and svg[at] != "=":
                at += 1
            key = svg[name_start:at]
            while at < size and svg[at] in SPACES:
                at += 1
            if at >= size or svg[at] != "=":
                continue
            at += 1
            while at < size and svg[at] in SPACES:
                at += 1
            if at >= size or svg[at] not in "\"'":
                continue
            value_start = at + 1
            at = past(svg[at], value_start)
            value = _decode(svg[value_start : at - 1])
            if key.startswith("xmlns:") and value == _NAMESPACE:
                prefixes.add(key[6:])
            attrs.setdefault(_lower(key), value)
        if at >= size:
            break
        i = at + 1

        element = _Element(name, prefix, attrs)
        stack[-1].children.append(element)
        if "id" in attrs:
            ids.setdefault(attrs["id"], element)
        if not self_closing and name not in _LEAVES:
            stack.append(element)
    return _Document(root, ids, prefixes)


_ENDS_NAME = SPACES + "/>"


def _property(e: _Element, name: str) -> str | None:
    """``display`` and its like: the declaration in ``style=`` wins over the attribute."""
    value = e.attrs.get(name)
    for declaration in e.attrs.get("style", "").split(";"):
        key, colon, rest = declaration.partition(":")
        if key and colon and _lower(trimmed(key)) == name:
            value = rest.split("!")[0]
    return None if value is None else _lower(trimmed(value))


#: One unit in the units of the drawing, at the 96 to an inch that CSS fixes.
_UNITS = {
    "": 1.0,
    "px": 1.0,
    "in": 96.0,
    "cm": 96 / 2.54,
    "mm": 96 / 25.4,
    "q": 96 / 101.6,
    "pt": 96 / 72,
    "pc": 16.0,
}


def _percent_of(view: _Viewport, side: str) -> float:
    width, height = view
    if side == "width":
        return width
    if side == "height":
        return height
    return math.sqrt((width * width + height * height) / 2)


def _measure(raw: str) -> tuple[float, bool] | None:
    """A number, and whether it is a share in ``%``; nothing when the text is not a length."""
    r = SvgNumbers(raw, "size")
    n = r.try_number()
    if n is None:
        return None
    unit = _lower(raw[r.at :])
    if unit == "%":
        return n, True
    size = _UNITS.get(unit)
    return None if size is None else (n * size, False)


def _length(e: _Element, name: str, side: str, view: _Viewport | None) -> float | None:
    """A length attribute, or nothing when it is absent or ``auto``."""
    raw = trimmed(e.attrs.get(name, ""))
    if raw in ("", "auto"):
        return None
    size = _measure(raw)
    if size is None:
        raise ValueError(
            f'pattern: the SVG has {name}="{raw}" on a <{e.name}>, which is not a size that can '
            "be read. Write a plain number"
        )
    value, percent = size
    if not percent:
        return value
    if view is None:
        raise ValueError(
            f'pattern: the SVG has {name}="{raw}" on a <{e.name}>, and its <svg> has neither '
            "a viewBox nor a width and height to take it from"
        )
    return value / 100 * _percent_of(view, side)


def _or(value: float | None, fallback: float) -> float:
    return fallback if value is None else value


def _view_box(e: _Element) -> tuple[float, float, float, float] | None:
    raw = e.attrs.get("viewbox", "")
    if trimmed(raw) == "":
        return None
    r = SvgNumbers(raw, "viewBox")
    r.space()
    box = [r.number()]
    for _ in range(3):
        r.comma()
        box.append(r.number())
    r.space()
    if not r.done():
        raise r.broken()
    x, y, w, h = box
    return (x, y, w, h) if w > 0 and h > 0 else None


def _canvas_of(e: _Element) -> _Viewport | None:
    """What the outermost ``<svg>`` measures.

    Its own scale is left out: ``y_range`` sets the scale.
    """
    box = _view_box(e)
    if box:
        return box[2], box[3]
    width = _measure(trimmed(e.attrs.get("width", "")))
    height = _measure(trimmed(e.attrs.get("height", "")))
    if width is None or height is None or width[1] or height[1]:
        return None
    return width[0], height[0]


def _fitted(
    e: _Element,
    m: Matrix,
    view: _Viewport | None,
    width: float | None,
    height: float | None,
) -> tuple[Matrix, _Viewport | None]:
    """An ``<svg>`` inside another, or a ``<symbol>`` that is drawn.

    Its viewBox is fitted into its place.
    """
    if view is not None:
        width = _or(width, view[0])
        height = _or(height, view[1])
    box = _view_box(e)
    if box is None:
        return m, None if width is None or height is None else (width, height)
    x, y, box_w, box_h = box
    outer_w = _or(width, box_w)
    outer_h = _or(height, box_h)
    how = _lower(e.attrs.get("preserveaspectratio", ""))
    sx = outer_w / box_w
    sy = outer_h / box_h
    if "none" not in how:
        sx = max(sx, sy) if "slice" in how else min(sx, sy)
        sy = sx

    def place(low: str, high: str) -> float:
        return 0.0 if low in how else 1.0 if high in how else 0.5

    tx = (outer_w - sx * box_w) * place("xmin", "xmax") - sx * x
    ty = (outer_h - sy * box_h) * place("ymin", "ymax") - sy * y
    return multiply(m, (sx, 0, 0, sy, tx, ty)), (box_w, box_h)


def _rect(e: _Element, view: _Viewport | None) -> SvgCurve | None:
    """A ``<rect>`` as the closed outline it draws.

    ``rx``/``ry`` round the corners the way the SVG spec says (a missing one copies the other; both
    clamp to half a side), and each rounded corner is the same elliptical arc the path reader
    follows, so a Figma rounded card reads as drawn rather than as a sharp box.
    """
    if view is None and all(trimmed(e.attrs.get(k, "")) == "100%" for k in ("width", "height")):
        # The whole canvas, whatever its size: a background, and nothing to measure.
        return None
    x = _or(_length(e, "x", "width", view), 0.0)
    y = _or(_length(e, "y", "height", view), 0.0)
    w = _or(_length(e, "width", "width", view), 0.0)
    h = _or(_length(e, "height", "height", view), 0.0)
    if w <= 0 or h <= 0:
        return None
    given_rx = _length(e, "rx", "width", view)
    given_ry = _length(e, "ry", "height", view)
    rx = _or(given_rx, _or(given_ry, 0.0))
    ry = _or(given_ry, rx)
    rx = min(max(rx, 0.0), w / 2)
    ry = min(max(ry, 0.0), h / 2)
    corners = [(x, y), (x + w, y), (x + w, y + h), (x, y + h), (x, y)]
    if rx == 0 or ry == 0:
        return SvgCurve(corners, True, corners)
    points: list[Point] = [(x + rx, y)]

    def arc_to(to: Point) -> None:
        points.extend(arc_points(points[-1], rx, ry, 0.0, False, True, to))

    points.append((x + w - rx, y))
    arc_to((x + w, y + ry))
    points.append((x + w, y + h - ry))
    arc_to((x + w - rx, y + h))
    points.append((x + rx, y + h))
    arc_to((x, y + h - ry))
    points.append((x, y + ry))
    arc_to((x + rx, y))
    return SvgCurve(points, True, corners)


def _ellipse(e: _Element, view: _Viewport | None) -> SvgCurve | None:
    """A ``<circle>``/``<ellipse>`` as a closed curve: two half-turns of the path reader's arc."""
    cx = _or(_length(e, "cx", "width", view), 0.0)
    cy = _or(_length(e, "cy", "height", view), 0.0)
    if e.name == "circle":
        rx = ry = _length(e, "r", "both", view)
    else:
        rx = _length(e, "rx", "width", view)
        ry = _length(e, "ry", "height", view)
        rx = ry if rx is None else rx
        ry = rx if ry is None else ry
    if rx is None or ry is None or rx <= 0 or ry <= 0:
        return None
    west: Point = (cx - rx, cy)
    east: Point = (cx + rx, cy)
    points: list[Point] = [west]
    points.extend(arc_points(west, rx, ry, 0.0, False, True, east))
    points.extend(arc_points(east, rx, ry, 0.0, False, True, west))
    return SvgCurve(points, True)


def _read_points(raw: str) -> list[Point]:
    """``points="x,y x,y"`` of a polyline or a polygon, as pairs."""
    r = SvgNumbers(raw, "list of points")
    out: list[Point] = []
    r.space()
    while not r.done():
        x = r.number()
        r.comma()
        out.append((x, r.number()))
        if r.comma() and r.done():
            raise r.broken()
    return out


def _curves_of(e: _Element, view: _Viewport | None) -> list[SvgCurve]:
    """The curves of one shape, in its own units."""
    if e.name == "path":
        d = e.attrs.get("d", "")
        if trimmed(d) == "none":
            return []
        return [SvgCurve(points, False) for points in flatten_path(d)]
    if e.name == "polyline":
        return [SvgCurve(_read_points(e.attrs.get("points", "")), False)]
    if e.name == "polygon":
        points = _read_points(e.attrs.get("points", ""))
        return [SvgCurve([*points, *points[:1]], False)]
    if e.name == "line":
        x1 = _or(_length(e, "x1", "width", view), 0.0)
        y1 = _or(_length(e, "y1", "height", view), 0.0)
        x2 = _or(_length(e, "x2", "width", view), 0.0)
        y2 = _or(_length(e, "y2", "height", view), 0.0)
        return [SvgCurve([(x1, y1), (x2, y2)], False)]
    curve = _rect(e, view) if e.name == "rect" else _ellipse(e, view)
    return [] if curve is None else [curve]


class _Drawing:
    """The walk over the document, and the curves met on the way."""

    __slots__ = ("_doc", "_using", "found")

    def __init__(self, doc: _Document) -> None:
        self._doc = doc
        self.found: list[SvgCurve] = []
        #: The targets of the ``<use>`` being drawn: one that draws itself is not followed.
        self._using: list[_Element] = []

    def draw(self, e: _Element, outer: Matrix, view: _Viewport | None, shown: bool) -> None:
        if e.prefix not in self._doc.prefixes or _property(e, "display") == "none":
            return
        visibility = _property(e, "visibility")
        seen = visibility == "visible" or (shown and visibility not in ("hidden", "collapse"))
        m = multiply(outer, parse_transform(e.attrs.get("transform", "")))
        if e.name in ("g", "a"):
            for child in e.children:
                self.draw(child, m, view, seen)
        elif e.name == "svg":
            self._draw_svg(e, m, view, seen, None)
        elif e.name == "switch":
            # One of its children is drawn: the first that asks for no extension.
            for child in e.children:
                if "requiredextensions" not in child.attrs:
                    self.draw(child, m, view, seen)
                    break
        elif e.name == "use":
            self._draw_use(e, m, view, seen)
        elif seen and e.name in _LEAVES:
            for curve in _curves_of(e, view):
                if len(curve.points) >= 2:
                    corners = curve.corners and [apply(m, p) for p in curve.corners]
                    points = [apply(m, p) for p in curve.points]
                    self.found.append(SvgCurve(points, curve.primitive, corners))

    def _draw_use(self, e: _Element, m: Matrix, view: _Viewport | None, seen: bool) -> None:
        href = trimmed(e.attrs.get("href", e.attrs.get("xlink:href", "")))
        target = self._doc.ids.get(href[1:]) if href.startswith("#") else None
        if target is None or any(target is one for one in self._using):
            return
        x = _or(_length(e, "x", "width", view), 0.0)
        y = _or(_length(e, "y", "height", view), 0.0)
        at = multiply(m, (1, 0, 0, 1, x, y))
        self._using.append(target)
        if target.name in ("symbol", "svg"):
            if target.prefix in self._doc.prefixes and _property(target, "display") != "none":
                own = parse_transform(target.attrs.get("transform", ""))
                self._draw_svg(target, multiply(at, own), view, seen, e)
        else:
            self.draw(target, at, view, seen)
        self._using.pop()

    def _draw_svg(
        self,
        e: _Element,
        m: Matrix,
        view: _Viewport | None,
        shown: bool,
        use: _Element | None,
    ) -> None:
        """What an ``<svg>`` or a drawn ``<symbol>`` holds; ``use`` is the element drawing it."""
        own: _Viewport | None
        if use is None and any(e is one for one in self._doc.root.children):
            own = _canvas_of(e)
        else:

            def size(name: str) -> float | None:
                given = None if use is None else _length(use, name, name, view)
                return _length(e, name, name, view) if given is None else given

            if e.name == "svg":
                x = _or(_length(e, "x", "width", view), 0.0)
                y = _or(_length(e, "y", "height", view), 0.0)
                m = multiply(m, (1, 0, 0, 1, x, y))
            m, own = _fitted(e, m, view, size("width"), size("height"))
        for child in e.children:
            self.draw(child, m, own, shown)


def collect(svg: str) -> list[SvgCurve]:
    """Every curve the file draws, in the order it draws them."""
    doc = _parse(svg)
    drawing = _Drawing(doc)
    for e in doc.root.children:
        drawing.draw(e, IDENTITY, None, True)
    return drawing.found
