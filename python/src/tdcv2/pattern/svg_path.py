"""SVG geometry: transforms, and the curves of a ``<path>`` as points.

A file exported by any vector editor is mostly Bezier curves inside transformed groups, not the
straight ``M``/``L`` segments a naive reader assumes. ``svg_document`` finds the shapes of such a
file; this module turns path data into points and transforms into matrices.

Flattening is deterministic — a fixed subdivision count derived from the control polygon — because
the same file has to produce the same points in every implementation.

Data that breaks the grammar is refused with the place it breaks at. Each implementation used to
skip what it did not know in its own way, and one broken file gave three different columns.
"""

from __future__ import annotations

import math

from ..lib import numbers
from ..math import tdc_math
from .svg_numbers import SvgNumbers, trimmed

Point = tuple[float, float]
Matrix = tuple[float, float, float, float, float, float]

IDENTITY: Matrix = (1, 0, 0, 1, 0, 0)

#: How many numbers each transform takes.
_TRANSFORM_ARGS = {
    "matrix": (6,),
    "translate": (1, 2),
    "scale": (1, 2),
    "rotate": (1, 3),
    "skewX": (1,),
    "skewY": (1,),
}


def flatten_path(d: str) -> list[list[Point]]:
    """A path ``d`` flattened into points, one list for each sub-path.

    Between two of them the pen is up, and nothing is drawn. Every command is read, absolute and
    relative.
    """
    r = SvgNumbers(d, "path data")
    out: list[list[Point]] = []
    points: list[Point] = []
    cur: Point = (0.0, 0.0)
    start: Point = (0.0, 0.0)
    prev_cubic: Point | None = None
    prev_quad: Point | None = None
    command = ""
    # The first number of a command follows it directly; a comma may stand before the others.
    first = True

    def separator() -> None:
        nonlocal first
        if not first:
            r.comma()
        first = False

    def number() -> float:
        separator()
        return r.number()

    def flag() -> bool:
        separator()
        return r.flag()

    r.space()
    while not r.done():
        letter = r.one_of("MmLlHhVvCcSsQqTtAaZz")
        if letter is not None:
            if command == "" and letter not in "Mm":
                raise r.broken(r.at - 1)
            if command in ("Z", "z") and letter not in "MmZz":
                # After a Z the next sub-path begins where the closed one did.
                out.append(points)
                points = [start]
                cur = start
            command = letter
            r.space()
        elif command in ("", "Z", "z"):
            raise r.broken()
        elif command == "M":
            # Numbers without a command repeat the last one; M becomes L, per the spec.
            command = "L"
        elif command == "m":
            command = "l"
        first = True

        relative = command == command.lower()
        bx = cur[0] if relative else 0.0
        by = cur[1] if relative else 0.0
        head = command.upper()
        cubic: Point | None = None
        quad: Point | None = None

        if head == "M":
            if points:
                out.append(points)
            cur = start = (bx + number(), by + number())
            points = [cur]
        elif head == "L":
            cur = (bx + number(), by + number())
            points.append(cur)
        elif head == "H":
            cur = (bx + number(), cur[1])
            points.append(cur)
        elif head == "V":
            cur = (cur[0], by + number())
            points.append(cur)
        elif head in ("C", "S"):
            c1 = _reflect(cur, prev_cubic)
            if head == "C":
                c1 = (bx + number(), by + number())
            cubic = (bx + number(), by + number())
            end = (bx + number(), by + number())
            points.extend(_cubic(cur, c1, cubic, end))
            cur = end
        elif head in ("Q", "T"):
            quad = _reflect(cur, prev_quad)
            if head == "Q":
                quad = (bx + number(), by + number())
            end = (bx + number(), by + number())
            points.extend(_quadratic(cur, quad, end))
            cur = end
        elif head == "A":
            rx = number()
            ry = number()
            rotation = number()
            large = flag()
            sweep = flag()
            end = (bx + number(), by + number())
            points.extend(arc_points(cur, rx, ry, rotation, large, sweep, end))
            cur = end
        else:  # Z
            cur = start
            points.append(cur)
        prev_cubic = cubic
        prev_quad = quad
        # A comma here stands between two sets of numbers, so another number follows it.
        if r.comma() and not r.at_number():
            raise r.broken()
    if points:
        out.append(points)
    return out


def parse_transform(raw: str) -> Matrix:
    """An SVG ``transform`` attribute — a chain of primitives — as one matrix."""
    m = IDENTITY
    if trimmed(raw) == "none":
        return m
    r = SvgNumbers(raw, "transform")
    r.space()
    while not r.done():
        start = r.at
        name = r.word()
        r.space()
        counts = _TRANSFORM_ARGS.get(name)
        if counts is None or not r.take("("):
            raise r.broken(start)
        args: list[float] = []
        r.space()
        while not r.take(")"):
            args.append(r.number())
            if r.comma() and not r.at_number():
                raise r.broken()
        if len(args) not in counts:
            raise r.broken(start)
        m = multiply(m, _primitive(name, args))
        r.comma()
    return m


def multiply(m: Matrix, n: Matrix) -> Matrix:
    return (
        m[0] * n[0] + m[2] * n[1],
        m[1] * n[0] + m[3] * n[1],
        m[0] * n[2] + m[2] * n[3],
        m[1] * n[2] + m[3] * n[3],
        m[0] * n[4] + m[2] * n[5] + m[4],
        m[1] * n[4] + m[3] * n[5] + m[5],
    )


def apply(m: Matrix, p: Point) -> Point:
    return (m[0] * p[0] + m[2] * p[1] + m[4], m[1] * p[0] + m[3] * p[1] + m[5])


def _primitive(name: str, a: list[float]) -> Matrix:
    def at(index: int, fallback: float) -> float:
        return a[index] if index < len(a) else fallback

    if name == "matrix":
        return (at(0, 1), at(1, 0), at(2, 0), at(3, 1), at(4, 0), at(5, 0))
    if name == "translate":
        return (1, 0, 0, 1, at(0, 0), at(1, 0))
    if name == "scale":
        sx = at(0, 1)
        return (sx, 0, 0, at(1, sx), 0, 0)
    if name == "rotate":
        radians = tdc_math.radians(at(0, 0))
        c, s = tdc_math.cos(radians), tdc_math.sin(radians)
        rotation: Matrix = (c, s, -s, c, 0, 0)
        if len(a) < 3:
            return rotation
        cx, cy = at(1, 0), at(2, 0)
        return multiply(multiply((1, 0, 0, 1, cx, cy), rotation), (1, 0, 0, 1, -cx, -cy))
    if name == "skewX":
        return (1, 0, tdc_math.tan(tdc_math.radians(at(0, 0))), 1, 0, 0)
    if name == "skewY":
        return (1, tdc_math.tan(tdc_math.radians(at(0, 0))), 0, 1, 0, 0)
    return IDENTITY


def _pieces(count: float, least: int) -> int:
    """``count`` rounded up, between ``least`` and 64; ``least`` for what is not a number."""
    if count > 64:
        return 64
    return math.ceil(count) if count > least else least


def _segments_for(*points: Point) -> int:
    """How finely a curve segment is split — deterministic, so every implementation agrees."""
    length = numbers.add_up(
        tdc_math.hypot(points[i][0] - points[i - 1][0], points[i][1] - points[i - 1][1])
        for i in range(1, len(points))
    )
    return _pieces(length / 3, 4)


def _cubic(p0: Point, p1: Point, p2: Point, p3: Point) -> list[Point]:
    n = _segments_for(p0, p1, p2, p3)
    out = []
    for i in range(1, n + 1):
        t = i / n
        s = 1 - t
        # Multiplied from left to right, as the other implementations do. Another order moves the
        # last digit, and on an upright curve that decides which points share a position.
        w0, w1, w2, w3 = s * s * s, 3 * s * s * t, 3 * s * t * t, t * t * t
        out.append(
            (
                w0 * p0[0] + w1 * p1[0] + w2 * p2[0] + w3 * p3[0],
                w0 * p0[1] + w1 * p1[1] + w2 * p2[1] + w3 * p3[1],
            )
        )
    return out


def _quadratic(p0: Point, p1: Point, p2: Point) -> list[Point]:
    # A quadratic is a cubic with lifted control points.
    c1 = (p0[0] + 2 / 3 * (p1[0] - p0[0]), p0[1] + 2 / 3 * (p1[1] - p0[1]))
    c2 = (p2[0] + 2 / 3 * (p1[0] - p2[0]), p2[1] + 2 / 3 * (p1[1] - p2[1]))
    return _cubic(p0, c1, c2, p2)


def _reflect(current: Point, previous: Point | None) -> Point:
    """The smooth-continuation control point: the previous one mirrored through the current."""
    if previous is None:
        return current
    return (2 * current[0] - previous[0], 2 * current[1] - previous[1])


def arc_points(
    p0: Point,
    rx0: float,
    ry0: float,
    rotation_deg: float,
    large_arc: bool,
    sweep: bool,
    p1: Point,
) -> list[Point]:
    """An endpoint-parametrized elliptical arc into points, per SVG F.6.5."""
    rx, ry = abs(rx0), abs(ry0)
    if rx * rx == 0 or ry * ry == 0:
        return [p1]  # degenerate, so a straight line

    phi = tdc_math.radians(rotation_deg)
    cos_p, sin_p = tdc_math.cos(phi), tdc_math.sin(phi)
    dx = (p0[0] - p1[0]) / 2
    dy = (p0[1] - p1[1]) / 2
    x1 = cos_p * dx + sin_p * dy
    y1 = -sin_p * dx + cos_p * dy

    lam = x1 * x1 / (rx * rx) + y1 * y1 / (ry * ry)
    if lam > 1:
        k = math.sqrt(lam)
        rx *= k
        ry *= k

    denominator = rx * rx * y1 * y1 + ry * ry * x1 * x1
    # Written as comparisons, not as `max` and `min`: a drawing too large to compute has to stay
    # "not a number" to its last point in every implementation, and be refused there.
    numerator = rx * rx * ry * ry - denominator
    if numerator < 0:
        numerator = 0.0
    coefficient = (-1 if large_arc == sweep else 1) * math.sqrt(
        0.0 if denominator == 0 else numerator / denominator
    )
    cx1 = coefficient * rx * y1 / ry
    cy1 = -coefficient * ry * x1 / rx
    cx = cos_p * cx1 - sin_p * cy1 + (p0[0] + p1[0]) / 2
    cy = sin_p * cx1 + cos_p * cy1 + (p0[1] + p1[1]) / 2

    def angle(ux: float, uy: float, vx: float, vy: float) -> float:
        dot = ux * vx + uy * vy
        length = tdc_math.hypot(ux, uy) * tdc_math.hypot(vx, vy)
        cosine = 1.0 if length == 0 else dot / length
        a = tdc_math.acos(-1.0 if cosine < -1 else 1.0 if cosine > 1 else cosine)
        return -a if ux * vy - uy * vx < 0 else a

    theta = angle(1, 0, (x1 - cx1) / rx, (y1 - cy1) / ry)
    delta = angle((x1 - cx1) / rx, (y1 - cy1) / ry, (-x1 - cx1) / rx, (-y1 - cy1) / ry)
    if not sweep and delta > 0:
        delta -= 2 * math.pi
    if sweep and delta < 0:
        delta += 2 * math.pi

    n = _pieces(abs(delta) / math.pi * 24, 6)
    out = []
    for i in range(1, n + 1):
        t = theta + delta * i / n
        ex = rx * tdc_math.cos(t)
        ey = ry * tdc_math.sin(t)
        out.append((cos_p * ex - sin_p * ey + cx, sin_p * ex + cos_p * ey + cy))
    return out
