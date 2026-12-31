package io.github.nickliapin.tdc.pattern;

import java.util.ArrayList;
import java.util.List;
import java.util.TreeSet;

/**
 * The top and bottom edges of everything drawn — a band, or a line where the two coincide.
 *
 * <p>SVG's y axis points DOWN and is flipped here, because for a graph "higher on the screen" has
 * to mean "a larger value".
 */
public record SvgEnvelope(List<double[]> top, List<double[]> bottom) {

  private static final double EPS = 1e-9;

  /** How many positions a drawing is measured at, at most. */
  private static final int SAMPLES = 600;

  private static final String TOO_FAR =
      "pattern: the SVG reaches past the largest number a coordinate can be";

  /** The points of a shape and the lowest and highest of them on each axis. */
  private record Shape(List<double[]> points, double[] min, double[] max) {

    static Shape of(List<double[]> points) {
      double[] min = {Double.POSITIVE_INFINITY, Double.POSITIVE_INFINITY};
      double[] max = {Double.NEGATIVE_INFINITY, Double.NEGATIVE_INFINITY};
      for (double[] p : points) {
        for (int axis = 0; axis < 2; axis++) {
          min[axis] = Math.min(min[axis], p[axis]);
          max[axis] = Math.max(max[axis], p[axis]);
        }
      }
      return new Shape(points, min, max);
    }

    double width() {
      return max[0] - min[0];
    }

    double height() {
      return max[1] - min[1];
    }
  }

  /** The lowest and the highest point of the drawing at one position. */
  private static final class Span {
    private double lo = Double.POSITIVE_INFINITY;
    private double hi = Double.NEGATIVE_INFINITY;

    void widen(double y) {
      lo = Math.min(lo, y);
      hi = Math.max(hi, y);
    }

    boolean isDrawn() {
      return lo != Double.POSITIVE_INFINITY;
    }

    boolean isSame(Span other) {
      return Math.abs(hi - other.hi) <= EPS && Math.abs(lo - other.lo) <= EPS;
    }
  }

  /**
   * The drawing at one position.
   *
   * @param left approaching {@code x} from the left
   * @param right leaving it to the right
   * @param at everything at {@code x} itself, vertical segments included
   */
  private record Column(double x, Span left, Span right, Span at) {}

  /** A shape with what decides whether it is furniture. */
  private record Candidate(Shape shape, boolean primitive, Shape box) {}

  /**
   * Measure the drawing's highest and lowest point at each position.
   *
   * <p>One stroke gives the same point twice — an exact value. Two strokes, or any closed outline
   * (draw a car and it still has a top and a bottom), give two different points — a band. A single
   * file may do both: run as one line and split into a corridor further along.
   */
  public static SvgEnvelope of(String svg) {
    List<SvgDocument.Curve> curves = SvgDocument.curves(svg);
    if (curves.isEmpty()) {
      throw new IllegalArgumentException(
          "pattern: the SVG draws no <path>/<polyline>/<polygon>/<line>/<rect>/<circle>/<ellipse>"
              + " to read a curve from");
    }
    for (SvgDocument.Curve curve : curves) {
      for (double[] p : curve.points()) {
        if (!Double.isFinite(p[0]) || !Double.isFinite(p[1])) {
          throw new IllegalArgumentException(TOO_FAR);
        }
      }
    }
    List<Shape> shapes = new ArrayList<>();
    for (Shape shape : drawing(curves)) {
      shapes.add(Shape.of(flip(shape.points())));
    }
    double from = min(shapes, 0);
    double to = max(shapes, 0);
    if (!Double.isFinite(to - from) || !Double.isFinite(max(shapes, 1) - min(shapes, 1))) {
      throw new IllegalArgumentException(TOO_FAR);
    }
    if (!(to > from)) {
      throw new IllegalArgumentException(
          "pattern: the SVG curve has no horizontal extent to stretch over the cards");
    }

    // Where the two limits differ the curve gets two points at the same x — a step — and the flat
    // stretch stays exact to the final row before the edge.
    SvgEnvelope out = new SvgEnvelope(new ArrayList<>(), new ArrayList<>());
    for (Column column : columns(shapes, to)) {
      Span left = column.left();
      Span right = column.right();
      if (left.isDrawn()) {
        out.add(column.x(), left);
      }
      if (right.isDrawn() && !(left.isDrawn() && left.isSame(right))) {
        out.add(column.x(), right);
      }
      if (!left.isDrawn() && !right.isDrawn() && column.at().isDrawn()) {
        // Only vertical ink at this x — an isolated edge keeps its full span.
        out.add(column.x(), column.at());
      }
    }
    if (out.top.size() < 2) {
      throw new IllegalArgumentException(
          "pattern: the SVG has too little geometry to read a curve from");
    }
    return out;
  }

  private void add(double x, Span span) {
    top.add(new double[] {x, span.hi});
    bottom.add(new double[] {x, span.lo});
  }

  /** SVG grows downward and a graph grows upward, so the vertical axis flips once. */
  private static List<double[]> flip(List<double[]> points) {
    List<double[]> out = new ArrayList<>(points.size());
    for (double[] p : points) {
      out.add(new double[] {p[0], p[1] == 0 ? 0 : -p[1]});
    }
    return out;
  }

  private static double min(List<Shape> shapes, int axis) {
    double out = Double.POSITIVE_INFINITY;
    for (Shape s : shapes) {
      out = Math.min(out, s.min()[axis]);
    }
    return out;
  }

  private static double max(List<Shape> shapes, int axis) {
    double out = Double.NEGATIVE_INFINITY;
    for (Shape s : shapes) {
      out = Math.max(out, s.max()[axis]);
    }
    return out;
  }

  /** The box a curve is, when it is an upright rectangle and nothing else; null otherwise. */
  private static Shape boxOf(SvgDocument.Curve curve) {
    Shape box = Shape.of(curve.corners() == null ? curve.points() : curve.corners());
    double w = box.width();
    double h = box.height();
    if (!(w > 0 && h > 0)) {
      return null;
    }
    double near = 1e-9 * Math.max(w, h);
    int met = 0;
    for (double[] p : box.points()) {
      boolean left = p[0] - box.min()[0] <= near;
      boolean low = p[1] - box.min()[1] <= near;
      if ((!left && box.max()[0] - p[0] > near) || (!low && box.max()[1] - p[1] > near)) {
        return null;
      }
      met |= 1 << ((left ? 0 : 1) + (low ? 0 : 2));
    }
    return met == 15 ? box : null;
  }

  private static boolean holds(Shape box, Shape inner) {
    double near = 1e-9 * Math.max(box.width(), box.height());
    return box.min()[0] - inner.min()[0] <= near
        && box.min()[1] - inner.min()[1] <= near
        && inner.max()[0] - box.max()[0] <= near
        && inner.max()[1] - box.max()[1] <= near;
  }

  /**
   * What is left without the rectangles that have every other shape inside: a frame and a
   * background. Were one read, nothing else in the file could make a difference.
   */
  private static List<Candidate> withoutFrames(List<Candidate> shapes) {
    List<Candidate> left = new ArrayList<>(shapes);
    int frame = frameOf(left);
    while (frame >= 0) {
      left.remove(frame);
      frame = frameOf(left);
    }
    return left;
  }

  /**
   * The shapes that are the drawing, without its furniture.
   *
   * <p>A single line leaves out the primitives too, which are the dots and the legend around it. In
   * a band every shape that is left counts, because the drawing IS the region.
   */
  private static List<Shape> drawing(List<SvgDocument.Curve> curves) {
    List<Candidate> all = new ArrayList<>();
    for (SvgDocument.Curve c : curves) {
      all.add(new Candidate(Shape.of(c.points()), c.primitive(), boxOf(c)));
    }
    all = withoutFrames(all);
    List<Shape> lines =
        withoutFrames(all.stream().filter(c -> !c.primitive()).toList()).stream()
            .map(Candidate::shape)
            .toList();
    if (!lines.isEmpty() && lines.size() < all.size() && isSingleLine(lines)) {
      return lines;
    }
    return all.stream().map(Candidate::shape).toList();
  }

  /** The first shape that holds every other one, or −1. */
  private static int frameOf(List<Candidate> shapes) {
    for (int i = 0; i < shapes.size() && shapes.size() > 1; i++) {
      Shape box = shapes.get(i).box();
      boolean holdsAll = box != null;
      for (int k = 0; holdsAll && k < shapes.size(); k++) {
        holdsAll = k == i || holds(box, shapes.get(k).shape());
      }
      if (holdsAll) {
        return i;
      }
    }
    return -1;
  }

  /** One value at every position, and more than one position. */
  private static boolean isSingleLine(List<Shape> shapes) {
    double to = max(shapes, 0);
    if (!(to > min(shapes, 0))) {
      return false;
    }
    for (Column column : columns(shapes, to)) {
      if (column.left().hi - column.left().lo > EPS || column.right().hi - column.right().lo > EPS) {
        return false;
      }
    }
    return true;
  }

  /**
   * The drawing at each position along the horizontal axis.
   *
   * <p>Measured <b>at the drawn vertices</b> rather than on a uniform grid. A grid would replace
   * the drawing with a dense straight-line resampling and leave {@code interp="smooth"} nothing to
   * round off; between two consecutive vertices every shape is a straight segment anyway, so the
   * vertices carry the whole shape.
   *
   * <p>Two measurements per position, not one: the envelope approaching x from the LEFT and leaving
   * it to the RIGHT. Measured as a single value, a vertical edge poured its whole height into its
   * one x, and the interpolation to the PREVIOUS vertex turned a sharp cliff into a wedge as long
   * as the flat stretch before it. A vertical segment belongs to NEITHER limit: its span is exactly
   * the jump between them.
   */
  private static List<Column> columns(List<Shape> shapes, double to) {
    TreeSet<Double> seen = new TreeSet<>();
    for (Shape s : shapes) {
      for (double[] p : s.points()) {
        // Adding zero turns −0 into 0: the set would keep the two apart.
        seen.add(p[0] + 0.0);
      }
    }
    List<Double> axis = new ArrayList<>(seen);
    if (axis.size() > SAMPLES) {
      // An absurdly dense input — a huge flattened path — keeps an even subset instead.
      double step = (double) axis.size() / SAMPLES;
      TreeSet<Double> thinned = new TreeSet<>();
      for (int i = 0; i < SAMPLES; i++) {
        thinned.add(axis.get((int) Math.floor(i * step)));
      }
      thinned.add(to + 0.0);
      axis = new ArrayList<>(thinned);
    }

    List<Column> out = new ArrayList<>(axis.size());
    for (double x : axis) {
      Column column = new Column(x, new Span(), new Span(), new Span());
      for (Shape s : shapes) {
        List<double[]> points = s.points();
        for (int k = 1; k < points.size(); k++) {
          cross(column, points.get(k - 1), points.get(k));
        }
      }
      out.add(column);
    }
    return out;
  }

  /** What one segment adds to the drawing at the column's position. */
  private static void cross(Column column, double[] a, double[] b) {
    double x = column.x();
    double low = Math.min(a[0], b[0]);
    double high = Math.max(a[0], b[0]);
    if (x < low || x > high) {
      return;
    }
    double dx = b[0] - a[0];
    if (dx == 0) {
      // A vertical segment covers a whole span of values at this x.
      column.at().widen(a[1]);
      column.at().widen(b[1]);
      return;
    }
    double y = a[1] + (x - a[0]) / dx * (b[1] - a[1]);
    if (low < x) {
      column.left().widen(y);
    }
    if (x < high) {
      column.right().widen(y);
    }
    column.at().widen(y);
  }
}
