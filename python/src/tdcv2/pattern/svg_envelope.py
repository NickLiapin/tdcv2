"""An SVG drawing as the two edges the pattern generator samples.

SVG's y axis points DOWN. It is flipped here, because for a graph "higher on the screen" has to
mean "a larger value".
"""

from __future__ import annotations

import math
from dataclasses import dataclass
from itertools import pairwise

from .svg_document import SvgCurve, collect
from .svg_path import Point

_EPS = 1e-9

#: How many positions a drawing is measured at, at most.
_SAMPLES = 600

_TOO_FAR = "pattern: the SVG reaches past the largest number a coordinate can be"


@dataclass(frozen=True, slots=True)
class _Shape:
    """The points of a shape and the lowest and highest of them on each axis."""

    points: list[Point]
    low: Point
    high: Point


#: The lowest and the highest point of the drawing at one position; ``None`` where it has none.
_Span = tuple[float, float]


@dataclass(frozen=True, slots=True)
class _Column:
    x: float
    #: Approaching ``x`` from the left, and leaving it to the right.
    left: _Span | None
    right: _Span | None
    #: Everything at ``x`` itself, vertical segments included.
    at: _Span | None


def envelope(svg: str) -> tuple[list[Point], list[Point]]:
    """The drawing measured the way the raster reader measures it.

    At each position along the horizontal axis, the HIGHEST and the LOWEST point of every shape in
    the file. One stroke gives the same point twice — an exact value. Two strokes, or any closed
    outline (draw a car and it still has a top and a bottom), give two different points — a band.
    A single file may do both: run as one line and split into a corridor further along.
    """
    curves = collect(svg)
    if not curves:
        raise ValueError(
            "pattern: the SVG draws no <path>/<polyline>/<polygon>/<line>/<rect>/<circle>/"
            "<ellipse> to read a curve from"
        )
    if not all(math.isfinite(x) and math.isfinite(y) for c in curves for x, y in c.points):
        raise ValueError(_TOO_FAR)
    # Flipped once: SVG grows downward, a graph grows upward.
    shapes = [
        _shape([(x, 0.0 if y == 0 else -y) for x, y in shape.points]) for shape in _drawing(curves)
    ]
    start, end = _extent(shapes, 0)
    low, high = _extent(shapes, 1)
    if not math.isfinite(end - start) or not math.isfinite(high - low):
        raise ValueError(_TOO_FAR)
    if not end > start:
        raise ValueError(
            "pattern: the SVG curve has no horizontal extent to stretch over the cards"
        )

    # Where the two limits differ the curve gets two points at the same x — a step — and the flat
    # stretch stays exact to the final row before the edge.
    top: list[Point] = []
    bottom: list[Point] = []
    for column in _columns(shapes, start, end):
        left, right = column.left, column.right
        spans = [left, right]
        if left and right and _same(left, right):
            spans = [left]
        elif not left and not right:
            # Only vertical ink at this x — an isolated edge keeps its full span.
            spans = [column.at]
        for span in spans:
            if span:
                bottom.append((column.x, span[0]))
                top.append((column.x, span[1]))
    if len(top) < 2:
        raise ValueError("pattern: the SVG has too little geometry to read a curve from")
    return top, bottom


def _same(a: _Span, b: _Span) -> bool:
    return abs(a[1] - b[1]) <= _EPS and abs(a[0] - b[0]) <= _EPS


def _shape(points: list[Point]) -> _Shape:
    xs = [x for x, _ in points]
    ys = [y for _, y in points]
    return _Shape(points, (min(xs), min(ys)), (max(xs), max(ys)))


def _extent(shapes: list[_Shape], axis: int) -> tuple[float, float]:
    """From where to where the shapes reach: across with ``axis`` 0, up and down with 1."""
    return min(s.low[axis] for s in shapes), max(s.high[axis] for s in shapes)


def _box(curve: SvgCurve) -> _Shape | None:
    """The box a curve is, when it is an upright rectangle and nothing else."""
    box = _shape(curve.corners or curve.points)
    w = box.high[0] - box.low[0]
    h = box.high[1] - box.low[1]
    if not (w > 0 and h > 0):
        return None
    near = 1e-9 * max(w, h)
    met = set()
    for x, y in box.points:
        left = x - box.low[0] <= near
        low = y - box.low[1] <= near
        if not left and box.high[0] - x > near:
            return None
        if not low and box.high[1] - y > near:
            return None
        met.add((left, low))
    return box if len(met) == 4 else None


def _holds(box: _Shape, inner: _Shape) -> bool:
    near = 1e-9 * max(box.high[0] - box.low[0], box.high[1] - box.low[1])
    return (
        box.low[0] - inner.low[0] <= near
        and box.low[1] - inner.low[1] <= near
        and inner.high[0] - box.high[0] <= near
        and inner.high[1] - box.high[1] <= near
    )


@dataclass(frozen=True, slots=True)
class _Candidate:
    """A shape with what decides whether it is furniture."""

    shape: _Shape
    primitive: bool
    #: The box it is, when it is one.
    box: _Shape | None


def _without_frames(shapes: list[_Candidate]) -> list[_Candidate]:
    """What is left without the rectangles that have every other shape inside.

    A frame and a background: were one read, nothing else in the file could make a difference.
    """
    left = list(shapes)

    def is_frame(index: int) -> bool:
        box = left[index].box
        return box is not None and all(
            k == index or _holds(box, other.shape) for k, other in enumerate(left)
        )

    while len(left) > 1:
        frame = next((i for i in range(len(left)) if is_frame(i)), None)
        if frame is None:
            break
        del left[frame]
    return left


def _drawing(curves: list[SvgCurve]) -> list[_Shape]:
    """The shapes that are the drawing, without its furniture.

    A single line leaves out the primitives too, which are the dots and the legend around it. In a
    band every shape that is left counts, because the drawing IS the region.
    """
    every = _without_frames([_Candidate(_shape(c.points), c.primitive, _box(c)) for c in curves])
    lines = [c.shape for c in _without_frames([c for c in every if not c.primitive])]
    if 0 < len(lines) < len(every) and _is_single_line(lines):
        return lines
    return [c.shape for c in every]


def _is_single_line(shapes: list[_Shape]) -> bool:
    """One value at every position, and more than one position."""
    start, end = _extent(shapes, 0)
    if not end > start:
        return False
    return all(
        span is None or span[1] - span[0] <= _EPS
        for column in _columns(shapes, start, end)
        for span in (column.left, column.right)
    )


def _columns(shapes: list[_Shape], start: float, end: float) -> list[_Column]:
    """The drawing at each position along the horizontal axis.

    Measured AT THE DRAWN VERTICES, not on a uniform grid. A grid would replace the drawing with a
    dense straight-line resampling, and there would be nothing left for interp="smooth" to round
    off. Between two consecutive vertices every shape is a straight segment anyway, so the vertices
    carry the whole shape.

    Two measurements per position, not one: the envelope approaching x from the LEFT and leaving it
    to the RIGHT. Measured as a single value, a vertical edge poured its whole height into its one
    x, and the interpolation to the PREVIOUS vertex turned a sharp cliff into a wedge spanning
    however long the flat stretch before it was. A vertical segment belongs to NEITHER limit: its
    span is exactly the jump between them.
    """
    axis = sorted({x for shape in shapes for x, _ in shape.points})
    if len(axis) > _SAMPLES:
        # Absurdly dense input — a huge flattened path. An even subset keeps the shape.
        step = len(axis) / _SAMPLES
        axis = sorted({end, *(axis[math.floor(i * step)] for i in range(_SAMPLES))})

    columns = []
    for x in axis:
        left: list[float] = []
        right: list[float] = []
        at: list[float] = []
        for shape in shapes:
            for (ax, ay), (bx, by) in pairwise(shape.points):
                low, high = min(ax, bx), max(ax, bx)
                if x < low or x > high:
                    continue
                dx = bx - ax
                if dx == 0:
                    # A vertical segment covers a whole span of values at this x.
                    at += (ay, by)
                    continue
                y = ay + (x - ax) / dx * (by - ay)
                if low < x:
                    left.append(y)
                if x < high:
                    right.append(y)
                at.append(y)
        columns.append(_Column(x, _span(left), _span(right), _span(at)))
    return columns


def _span(values: list[float]) -> _Span | None:
    return (min(values), max(values)) if values else None
