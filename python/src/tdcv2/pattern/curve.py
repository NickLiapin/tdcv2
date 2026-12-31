"""A drawn curve stretched over the rows.

The curve's HORIZONTAL axis is the row index: row ``i`` of ``count`` reads the curve at
``t = i/(count−1)``, so a small drawing — a hundred pixels, a handful of points — is interpolated
onto however many rows are asked for, one or a million. The VERTICAL axis is the value; a drawing
has no inherent scale, so ``y_range="min..max"`` declares what its height means and only the SHAPE
carries over.

This is the thing no distribution name gives you: a shape someone has in mind. "Quiet until March,
then a ramp, then a plateau with a dip at the end" is one drawing and no combination of ``normal``
and ``poisson``.
"""

from __future__ import annotations

import math
import re
from dataclasses import dataclass

from ..lib import numbers
from ..lib.text import trim

INTERPOLATIONS = ("linear", "smooth", "step")


@dataclass(frozen=True, slots=True)
class Curve:
    xs: tuple[float, ...]
    """The point x-coordinates, sorted — the horizontal shape."""

    ys: tuple[float, ...]
    """The drawn height at each x."""

    y_min: float
    y_max: float
    """The height extent ``y_range`` normalises against; a corridor shares one across both edges."""

    y_range: tuple[float, float] | None
    decimals: int
    interp: str
    slopes: tuple[float, ...] | None = None
    """Monotone-cubic tangents, precomputed when the reading is ``smooth``."""


@dataclass(frozen=True, slots=True)
class Corridor:
    """Two curves in one value space; the value is drawn at random between them."""

    lower: Curve
    upper: Curve
    decimals: int


def parse_interp(raw: str | None) -> str:
    """``interp="linear|smooth|step"``.

    ``linear`` follows the straight segment — faithful to a polyline, but when one segment is
    stretched over thousands of rows the values climb by an identical step every time, which reads
    as obviously artificial. ``smooth`` runs a monotone cubic through the points instead: it eases
    in and out of every point and, unlike an ordinary spline, never overshoots beyond the drawn
    values — which matters when the drawing IS the specification. ``step`` holds each value until
    the next point.
    """
    if raw is None or not trim(raw):
        return "linear"
    value = trim(raw).lower()
    if value not in INTERPOLATIONS:
        raise ValueError('pattern: "interp" must be "linear", "smooth" or "step"')
    return value


def parse_mode(raw: str | None) -> str:
    """``mode="signal|density"`` — which question the drawing answers."""
    if raw is None or not trim(raw):
        return "signal"
    value = trim(raw).lower()
    if value not in ("signal", "density"):
        raise ValueError(
            'pattern: "mode" must be "signal" (a trajectory) or "density" (a distribution)'
        )
    return value


def parse_points(raw: str) -> list[tuple[float, float]]:
    """A points list into pairs.

    Both ``"x,y x,y"`` and SVG's space-separated ``"x y x y"`` work: every number is extracted and
    the numbers are paired. A points list gets copied out of an editor as often as it gets typed,
    and the two spellings are indistinguishable in intent.

    A ``;`` is NOT a separator: every number is read in order, so ``0,20 100,20; 0,80 100,80``
    would silently become one curve of four points. Somebody writing that meant a band, so it is
    refused and pointed at the spelling that works.
    """
    if ";" in raw:
        raise ValueError(
            'pattern: ";" does not separate two lines in points= — every number is read as one '
            'curve. For a band, draw the two edges separately: upper="0,80 100,80" '
            'lower="0,20 100,20".'
        )
    found = re.findall(r"-?(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?", raw)
    for text in found:
        if math.isinf(float(text)):
            raise ValueError(f'pattern: "{text}" is too large a number for a coordinate')
    if not found or len(found) % 2 != 0:
        raise ValueError(
            f'pattern: points must be an even list of "x,y" coordinates (got {len(found)} numbers)'
        )
    values = [float(n) for n in found]
    return [(values[i], values[i + 1]) for i in range(0, len(values), 2)]


def parse_y_range(raw: str | None) -> tuple[float, float]:
    """``y_range="min..max"`` — the value axis, and REQUIRED.

    A drawing carries no units of its own: a curve exported from one tool runs 0..100, from
    another 0..480, from a third 0..10002345345. ``y_range`` is what those coordinates mean, so
    without it there is nothing to bring the picture into and every answer would be a guess about
    somebody's export settings.
    """
    if raw is None or not trim(raw):
        raise ValueError(
            "pattern: y_range is required — it is the value axis a drawing is brought into, "
            'and a drawing has no scale of its own. Write y_range="0..100".'
        )
    parts = raw.split("..")
    if len(parts) != 2:
        raise ValueError(f'pattern: y_range "{raw}" must be "min..max" with two numbers')
    a, b = numbers.plain_number(parts[0]), numbers.plain_number(parts[1])
    if a != a or b != b or a in (float("inf"), float("-inf")) or b in (float("inf"), float("-inf")):
        raise ValueError(f'pattern: y_range "{raw}" must be "min..max" with two numbers')
    return a, b


def parse_fit(raw: str | None, y_range: tuple[float, float]) -> tuple[float, float]:
    """``fit="A..B"`` — where a drawing read from a FILE lands on the value axis.

    A file carries a shape and nothing else: not units, not an origin, not even which way is up.
    So its own lowest and highest point are the only two things that can be measured, and ``fit=``
    says what they become. Absent, they become the ends of ``y_range`` — the drawing fills the axis.

    Returns the TARGET band, so the caller passes it where ``y_range`` used to go and the mapping
    needs no knowledge of any of this.
    """
    if raw is None or not trim(raw):
        return y_range
    parts = raw.split("..")
    if len(parts) != 2:
        raise ValueError(f'pattern: fit "{raw}" must be "low..high" with two numbers')
    a, b = numbers.plain_number(parts[0]), numbers.plain_number(parts[1])
    if a != a or b != b or a in (float("inf"), float("-inf")) or b in (float("inf"), float("-inf")):
        raise ValueError(f'pattern: fit "{raw}" must be "low..high" with two numbers')
    # A backwards band would have to mean "flip the drawing", which is a second thing wearing one
    # attribute's name. Refusing is reversible; the reading is not, once configs depend on it.
    if a > b:
        raise ValueError(f'pattern: fit "{raw}" counts down — write the lower number first')
    if within_axis(a, y_range) != a or within_axis(b, y_range) != b:
        axis = f"{numbers.to_text(y_range[0])}..{numbers.to_text(y_range[1])}"
        raise ValueError(f'pattern: fit "{raw}" goes outside y_range "{axis}"')
    return a, b


def within_axis(value: float, axis: tuple[float, float]) -> float:
    """``value``, or the end of the value axis it went past."""
    return min(max(value, min(axis)), max(axis))


#: The default height of a drawn canvas — a percentage board, the same one the Studio draws on.
#:
#: It is a CONSTANT rather than a measurement, and that is the whole point: a horizontal line at
#: 50 sits halfway up a canvas of 100 no matter how many points the drawing has, so
#: ``y_range="0..100"`` gives back 50 and ``-5..5`` gives back 0. Measuring the drawing instead
#: would make that same line the highest thing present, hence the top of the range.
VECTOR_CANVAS_TOP = 100.0


def vector_canvas(y_min: float, y_max: float) -> tuple[float, float]:
    """The canvas a drawn list of points is read against.

    It never shrinks below 0..100; it only GROWS, to hold whatever was drawn outside it. So a
    picture that fits the default board is measured against the board, and one exported at
    0..10002345345 is measured against itself — in both cases the whole drawing lands inside
    ``y_range`` and its proportions survive.
    """
    return min(0.0, y_min), max(VECTOR_CANVAS_TOP, y_max)


def parse_decimals(attrs: dict[str, str]) -> int:
    raw = attrs.get("decimals")
    if raw is None or not trim(raw):
        return 0
    try:
        value = numbers.whole(raw)
    except ValueError:
        value = -1
    if value < 0 or value > 100:
        raise ValueError('pattern: "decimals" must be a whole number from 0 to 100')
    return value


def parse_spread(attrs: dict[str, str]) -> float:
    """``spread="N"`` — the half-width of the random band around the drawing, in value units.

    A single drawn line becomes the CENTRE of a tunnel without drawing both edges by hand. It
    follows whatever scale ``y_range`` sets, so on a 0..1 axis a spread of 0.001 is the natural way
    to ask for a barely-there wobble. Left at zero the line stays exactly predictable. It scatters
    INSIDE the axis: a row the band would carry past ``y_range`` takes the end of the range.
    """
    raw = attrs.get("spread")
    if raw is None or not trim(raw):
        return 0.0
    value = numbers.plain_number(raw)
    if value != value or value in (float("inf"), float("-inf")) or value < 0:
        raise ValueError('pattern: "spread" must be a non-negative number')
    return value


def build(
    points: list[tuple[float, float]],
    y_range: tuple[float, float] | None,
    decimals: int,
    norm_extent: tuple[float, float] | None = None,
    interp: str = "linear",
) -> Curve:
    if len(points) < 2:
        raise ValueError("pattern: need at least two points to define a curve")
    # Two points on ONE x is the same emptiness as a single point, one step later: no width,
    # so "the value where this card's line crosses the drawing" has no single answer.
    if all(p[0] == points[0][0] for p in points):
        raise ValueError(
            f"pattern: every point sits at x={points[0][0]:g}, so the drawing has no "
            "width and a card has nothing to read across. Give the points at least two "
            "different x coordinates."
        )
    ordered = sorted(points, key=lambda p: p[0])
    xs = tuple(p[0] for p in ordered)
    ys = tuple(p[1] for p in ordered)
    extent = norm_extent if norm_extent is not None else vector_canvas(min(ys), max(ys))
    return Curve(
        xs,
        ys,
        extent[0],
        extent[1],
        y_range,
        decimals,
        interp,
        _pchip_slopes(xs, ys) if interp == "smooth" else None,
    )


def build_corridor(
    upper_points: list[tuple[float, float]],
    lower_points: list[tuple[float, float]] | None,
    y_range: tuple[float, float] | None,
    decimals: int,
    interp: str = "linear",
) -> Corridor:
    """A corridor from an upper edge and an optional lower one; omitted means a flat floor at 0.

    Both edges are normalised against their SHARED height extent, so the band between them means
    something. Normalising each against its own would make a narrow band and a wide one look
    identical.
    """
    heights = [p[1] for p in upper_points] + [p[1] for p in (lower_points or [])]
    if lower_points is None:
        heights.append(0.0)
    extent = vector_canvas(min(heights), max(heights))

    upper = build(upper_points, y_range, decimals, extent, interp)
    if lower_points is not None:
        lower = build(lower_points, y_range, decimals, extent, interp)
    else:
        x0 = upper_points[0][0]
        xn = upper_points[-1][0]
        lower = build([(x0, extent[0]), (xn, extent[0])], y_range, decimals, extent, interp)
    return Corridor(lower, upper, decimals)


def value_at(curve: Curve, t: float) -> float:
    """The value of the row at position ``t`` in [0,1].

    A row also used to own a WINDOW — the slice of drawing between it and its neighbours — and
    whenever a drawn vertex fell inside it the row returned that window's average instead of the
    crossing. Which rule a row used depended on where the vertices happened to land, so
    neighbouring rows of one drawing were computed by different laws and nothing in the picture
    said which was which. Ten rows are a request for ten readings, and ten readings are what they
    get; a peak between two of them is the consequence of having asked for ten, not a lost
    measurement.
    """
    x0 = curve.xs[0]
    xn = curve.xs[-1]
    span = xn - x0

    y = _height_at(curve, x0 + min(max(t, 0.0), 1.0) * span)

    if curve.y_range is None:
        return y
    # The CANVAS is the scale, never the ink: the image for a raster, 0..100 grown only to hold
    # what was drawn outside it for a list of points.
    vspan = curve.y_max - curve.y_min
    normalized = 0.5 if vspan == 0 else (y - curve.y_min) / vspan
    a, b = curve.y_range
    scaled = a + normalized * (b - a)
    # A drawn point is inside its canvas by construction, so this only takes off the last bit of
    # a double. What `spread` adds comes later: see `gen.value_at`.
    return within_axis(scaled, curve.y_range)


def corridor_value_at(corridor: Corridor, t: float, u: float) -> float:
    a = value_at(corridor.lower, t)
    b = value_at(corridor.upper, t)
    lo, hi = min(a, b), max(a, b)
    return lo + u * (hi - lo)


def format_value(value: float, decimals: int) -> str:
    return numbers.to_fixed(value, decimals)


def height_on_segment(curve: Curve, k: int, x: float) -> float:
    """The drawn height between the points k and k + 1 — what a density integrates."""
    return _height_on_segment(curve, k, x)


def segment_at(xs: tuple[float, ...], x: float) -> int:
    return _segment_at(xs, x)


def _pchip_slopes(xs: tuple[float, ...], ys: tuple[float, ...]) -> tuple[float, ...]:
    """Fritsch–Carlson tangents.

    The slope at a point is a weighted harmonic mean of its neighbouring secants, forced to zero
    wherever the data turns. That is exactly what keeps the smoothed curve inside the drawn
    values: an ordinary spline would overshoot, and a drawing that says "never above 100" would
    quietly produce 104.
    """
    n = len(xs)
    h = [xs[i + 1] - xs[i] for i in range(n - 1)]
    d = [0.0 if h[i] == 0 else (ys[i + 1] - ys[i]) / h[i] for i in range(n - 1)]

    m = [0.0] * n
    m[0] = d[0]
    m[n - 1] = d[n - 2]
    for i in range(1, n - 1):
        if d[i - 1] * d[i] <= 0:
            m[i] = 0.0
            continue
        w1 = 2 * h[i] + h[i - 1]
        w2 = h[i] + 2 * h[i - 1]
        m[i] = (w1 + w2) / (w1 / d[i - 1] + w2 / d[i])
    return tuple(m)


def _segment_at(xs: tuple[float, ...], x: float) -> int:
    """The index of the segment ``[xs[k], xs[k+1]]`` that holds ``x``."""
    lo, hi = 0, len(xs) - 1
    while lo < hi:
        mid = (lo + hi + 1) >> 1
        if xs[mid] <= x:
            lo = mid
        else:
            hi = mid - 1
    return min(lo, len(xs) - 2)


def _height_at(curve: Curve, x: float) -> float:
    return _height_on_segment(curve, _segment_at(curve.xs, x), x)


def _height_on_segment(curve: Curve, k: int, x: float) -> float:
    xa, xb = curve.xs[k], curve.xs[k + 1]
    ya, yb = curve.ys[k], curve.ys[k + 1]
    dx = xb - xa
    if dx <= 0:
        return ya
    s = (x - xa) / dx
    # A step holds each point's value in the band to its RIGHT, and the last point has no band —
    # the drawing ends there. So it used to be drawn and yet unreachable, with the right edge
    # reporting the plateau before it while linear and smooth reported the point.
    if curve.interp == "step":
        return yb if x >= xb else ya
    if curve.interp == "smooth" and curve.slopes is not None:
        # Cubic Hermite on the segment, with the monotone tangents.
        ma, mb = curve.slopes[k], curve.slopes[k + 1]
        s2 = s * s
        s3 = s2 * s
        return (
            (2 * s3 - 3 * s2 + 1) * ya
            + (s3 - 2 * s2 + s) * dx * ma
            + (-2 * s3 + 3 * s2) * yb
            + (s3 - s2) * dx * mb
        )
    return ya + s * (yb - ya)
