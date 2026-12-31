package io.github.nickliapin.tdc.pattern;

import io.github.nickliapin.tdc.mathx.TdcMath;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;

/**
 * SVG geometry: transforms, and the curves of a {@code <path>} as points.
 *
 * <p>A file exported by any vector editor is mostly Bezier curves inside transformed groups, not
 * the straight {@code M}/{@code L} segments a naive reader assumes. {@link SvgDocument} finds the
 * shapes of such a file; this class turns path data into points and transforms into matrices.
 *
 * <p>Flattening is deterministic — a fixed subdivision count derived from the control polygon —
 * because the same file has to produce the same points in every implementation.
 *
 * <p>Data that breaks the grammar is refused with the place it breaks at. Each implementation used
 * to skip what it did not know in its own way, and one broken file gave three different columns.
 */
final class SvgPath {

  /** A 2×3 affine matrix, in SVG's own order. */
  record Matrix(double a, double b, double c, double d, double e, double f) {}

  static final Matrix IDENTITY = new Matrix(1, 0, 0, 1, 0, 0);

  /** How many numbers each transform takes. */
  private static final Map<String, List<Integer>> TRANSFORM_ARGS =
      Map.of(
          "matrix", List.of(6),
          "translate", List.of(1, 2),
          "scale", List.of(1, 2),
          "rotate", List.of(1, 3),
          "skewX", List.of(1),
          "skewY", List.of(1));

  private SvgPath() {}

  // ── transforms ───────────────────────────────────────────────────────────────────────────

  static Matrix multiply(Matrix m, Matrix n) {
    return new Matrix(
        m.a() * n.a() + m.c() * n.b(),
        m.b() * n.a() + m.d() * n.b(),
        m.a() * n.c() + m.c() * n.d(),
        m.b() * n.c() + m.d() * n.d(),
        m.a() * n.e() + m.c() * n.f() + m.e(),
        m.b() * n.e() + m.d() * n.f() + m.f());
  }

  static double[] apply(Matrix m, double[] p) {
    return new double[] {m.a() * p[0] + m.c() * p[1] + m.e(), m.b() * p[0] + m.d() * p[1] + m.f()};
  }

  /** A {@code transform} attribute — a chain of primitives — as one matrix. */
  static Matrix parseTransform(String raw) {
    Matrix m = IDENTITY;
    if (SvgNumbers.trimmed(raw).equals("none")) {
      return m;
    }
    SvgNumbers r = new SvgNumbers(raw, "transform");
    r.space();
    while (!r.done()) {
      int from = r.at();
      String name = r.word();
      r.space();
      List<Integer> counts = TRANSFORM_ARGS.get(name);
      if (counts == null || !r.take('(')) {
        throw r.broken(from);
      }
      List<Double> args = new ArrayList<>();
      r.space();
      while (!r.take(')')) {
        args.add(r.number());
        if (r.comma() && !r.atNumber()) {
          throw r.broken();
        }
      }
      if (!counts.contains(args.size())) {
        throw r.broken(from);
      }
      m = multiply(m, primitive(name, args));
      r.comma();
    }
    return m;
  }

  private static Matrix primitive(String name, List<Double> a) {
    return switch (name) {
      case "matrix" -> new Matrix(at(a, 0, 1), at(a, 1, 0), at(a, 2, 0), at(a, 3, 1), at(a, 4, 0), at(a, 5, 0));
      case "translate" -> new Matrix(1, 0, 0, 1, at(a, 0, 0), at(a, 1, 0));
      case "scale" -> {
        double sx = at(a, 0, 1);
        yield new Matrix(sx, 0, 0, at(a, 1, sx), 0, 0);
      }
      case "rotate" -> {
        double rad = TdcMath.radians(at(a, 0, 0));
        Matrix rot = new Matrix(TdcMath.cos(rad), TdcMath.sin(rad), -TdcMath.sin(rad), TdcMath.cos(rad), 0, 0);
        if (a.size() < 3) {
          yield rot;
        }
        double cx = at(a, 1, 0);
        double cy = at(a, 2, 0);
        yield multiply(multiply(new Matrix(1, 0, 0, 1, cx, cy), rot), new Matrix(1, 0, 0, 1, -cx, -cy));
      }
      case "skewX" -> new Matrix(1, 0, TdcMath.tan(TdcMath.radians(at(a, 0, 0))), 1, 0, 0);
      case "skewY" -> new Matrix(1, TdcMath.tan(TdcMath.radians(at(a, 0, 0))), 0, 1, 0, 0);
      default -> IDENTITY;
    };
  }

  private static double at(List<Double> a, int i, double fallback) {
    return i < a.size() ? a.get(i) : fallback;
  }

  // ── path data ────────────────────────────────────────────────────────────────────────────

  /** The numbers of one command: the first follows it directly, a comma may stand before others. */
  private static final class Arguments {
    private final SvgNumbers r;
    private boolean first = true;

    Arguments(SvgNumbers r) {
      this.r = r;
    }

    private void separator() {
      if (!first) {
        r.comma();
      }
      first = false;
    }

    double number() {
      separator();
      return r.number();
    }

    boolean flag() {
      separator();
      return r.flag();
    }

    double[] point(double bx, double by) {
      double x = bx + number();
      return new double[] {x, by + number()};
    }
  }

  /**
   * A {@code d=} attribute flattened to points, one list for each sub-path: between two of them the
   * pen is up, and nothing is drawn. Every command is read, absolute and relative.
   */
  static List<List<double[]>> flattenPath(String d) {
    SvgNumbers r = new SvgNumbers(d, "path data");
    List<List<double[]>> out = new ArrayList<>();
    List<double[]> pts = new ArrayList<>();
    double[] cur = {0, 0};
    double[] start = {0, 0};
    double[] prevCubic = null;
    double[] prevQuad = null;
    char cmd = 0;

    r.space();
    while (!r.done()) {
      char letter = r.oneOf("MmLlHhVvCcSsQqTtAaZz");
      if (letter != 0) {
        if (cmd == 0 && letter != 'M' && letter != 'm') {
          throw r.broken(r.at() - 1);
        }
        if ((cmd == 'Z' || cmd == 'z') && "MmZz".indexOf(letter) < 0) {
          // After a Z the next sub-path begins where the closed one did.
          out.add(pts);
          pts = new ArrayList<>();
          pts.add(start);
          cur = start;
        }
        cmd = letter;
        r.space();
      } else if (cmd == 0 || cmd == 'Z' || cmd == 'z') {
        throw r.broken();
      } else if (cmd == 'M') {
        // Numbers without a command repeat the last one; after an M that means L, per the spec.
        cmd = 'L';
      } else if (cmd == 'm') {
        cmd = 'l';
      }
      Arguments args = new Arguments(r);
      boolean rel = cmd >= 'a';
      double bx = rel ? cur[0] : 0;
      double by = rel ? cur[1] : 0;
      double[] cubic = null;
      double[] quad = null;

      switch (cmd) {
        case 'M', 'm' -> {
          if (!pts.isEmpty()) {
            out.add(pts);
          }
          cur = args.point(bx, by);
          start = cur;
          pts = new ArrayList<>();
          pts.add(cur);
        }
        case 'L', 'l' -> {
          cur = args.point(bx, by);
          pts.add(cur);
        }
        case 'H', 'h' -> {
          cur = new double[] {bx + args.number(), cur[1]};
          pts.add(cur);
        }
        case 'V', 'v' -> {
          cur = new double[] {cur[0], by + args.number()};
          pts.add(cur);
        }
        case 'C', 'c', 'S', 's' -> {
          double[] c1 = cmd == 'C' || cmd == 'c' ? args.point(bx, by) : reflect(cur, prevCubic);
          cubic = args.point(bx, by);
          double[] p = args.point(bx, by);
          pts.addAll(cubic(cur, c1, cubic, p));
          cur = p;
        }
        case 'Q', 'q', 'T', 't' -> {
          quad = cmd == 'Q' || cmd == 'q' ? args.point(bx, by) : reflect(cur, prevQuad);
          double[] p = args.point(bx, by);
          pts.addAll(quad(cur, quad, p));
          cur = p;
        }
        case 'A', 'a' -> {
          double rx = args.number();
          double ry = args.number();
          double rot = args.number();
          boolean large = args.flag();
          boolean sweep = args.flag();
          double[] p = args.point(bx, by);
          pts.addAll(arc(cur, rx, ry, rot, large, sweep, p));
          cur = p;
        }
        default -> { // Z
          cur = start;
          pts.add(cur);
        }
      }
      prevCubic = cubic;
      prevQuad = quad;
      // A comma here stands between two sets of numbers, so another number follows it.
      if (r.comma() && !r.atNumber()) {
        throw r.broken();
      }
    }
    if (!pts.isEmpty()) {
      out.add(pts);
    }
    return out;
  }

  /** The smooth-continuation control point: the previous one mirrored through the current. */
  private static double[] reflect(double[] cur, double[] prev) {
    return prev == null ? cur : new double[] {2 * cur[0] - prev[0], 2 * cur[1] - prev[1]};
  }

  /** {@code count} rounded up, between {@code least} and 64; {@code least} for not a number. */
  private static int pieces(double count, int least) {
    return count > least ? (int) Math.min(64, Math.ceil(count)) : least;
  }

  /** Enough segments to look smooth without turning a short curve into a thousand points. */
  private static int segmentsFor(double[]... pts) {
    double len = 0;
    for (int i = 1; i < pts.length; i++) {
      len += TdcMath.hypot(pts[i][0] - pts[i - 1][0], pts[i][1] - pts[i - 1][1]);
    }
    return pieces(len / 3, 4);
  }

  private static List<double[]> cubic(double[] p0, double[] p1, double[] p2, double[] p3) {
    int n = segmentsFor(p0, p1, p2, p3);
    List<double[]> out = new ArrayList<>(n);
    for (int i = 1; i <= n; i++) {
      double t = (double) i / n;
      double s = 1 - t;
      out.add(
          new double[] {
            s * s * s * p0[0] + 3 * s * s * t * p1[0] + 3 * s * t * t * p2[0] + t * t * t * p3[0],
            s * s * s * p0[1] + 3 * s * s * t * p1[1] + 3 * s * t * t * p2[1] + t * t * t * p3[1]
          });
    }
    return out;
  }

  /** A quadratic is a cubic with lifted control points. */
  private static List<double[]> quad(double[] p0, double[] p1, double[] p2) {
    double[] c1 = {p0[0] + 2.0 / 3 * (p1[0] - p0[0]), p0[1] + 2.0 / 3 * (p1[1] - p0[1])};
    double[] c2 = {p2[0] + 2.0 / 3 * (p1[0] - p2[0]), p2[1] + 2.0 / 3 * (p1[1] - p2[1])};
    return cubic(p0, c1, c2, p2);
  }

  /** An endpoint-parametrized elliptical arc into points, per SVG F.6.5. */
  static List<double[]> arc(
      double[] p0, double rx0, double ry0, double rotDeg, boolean largeArc, boolean sweep, double[] p1) {
    double rx = Math.abs(rx0);
    double ry = Math.abs(ry0);
    if (rx * rx == 0 || ry * ry == 0) {
      // Degenerate: the spec says treat it as a straight line.
      return List.of(p1);
    }
    double phi = TdcMath.radians(rotDeg);
    double cosP = TdcMath.cos(phi);
    double sinP = TdcMath.sin(phi);
    double dx = (p0[0] - p1[0]) / 2;
    double dy = (p0[1] - p1[1]) / 2;
    double x1 = cosP * dx + sinP * dy;
    double y1 = -sinP * dx + cosP * dy;
    double lam = x1 * x1 / (rx * rx) + y1 * y1 / (ry * ry);
    if (lam > 1) {
      double k = Math.sqrt(lam);
      rx *= k;
      ry *= k;
    }
    double denom = rx * rx * y1 * y1 + ry * ry * x1 * x1;
    // Written as comparisons, not as max and min: a drawing too large to compute has to stay
    // "not a number" to its last point in every implementation, and be refused there.
    double numer = rx * rx * ry * ry - denom;
    if (numer < 0) {
      numer = 0;
    }
    double coef = (largeArc == sweep ? -1 : 1) * Math.sqrt(denom == 0 ? 0 : numer / denom);
    double cx1 = coef * rx * y1 / ry;
    double cy1 = -coef * ry * x1 / rx;
    double cx = cosP * cx1 - sinP * cy1 + (p0[0] + p1[0]) / 2;
    double cy = sinP * cx1 + cosP * cy1 + (p0[1] + p1[1]) / 2;

    double theta = angle(1, 0, (x1 - cx1) / rx, (y1 - cy1) / ry);
    double delta = angle((x1 - cx1) / rx, (y1 - cy1) / ry, (-x1 - cx1) / rx, (-y1 - cy1) / ry);
    if (!sweep && delta > 0) {
      delta -= 2 * Math.PI;
    }
    if (sweep && delta < 0) {
      delta += 2 * Math.PI;
    }

    int n = pieces(Math.abs(delta) / Math.PI * 24, 6);
    List<double[]> out = new ArrayList<>(n);
    for (int i = 1; i <= n; i++) {
      double t = theta + delta * i / n;
      double ex = rx * TdcMath.cos(t);
      double ey = ry * TdcMath.sin(t);
      out.add(new double[] {cosP * ex - sinP * ey + cx, sinP * ex + cosP * ey + cy});
    }
    return out;
  }

  private static double angle(double ux, double uy, double vx, double vy) {
    double dot = ux * vx + uy * vy;
    double len = TdcMath.hypot(ux, uy) * TdcMath.hypot(vx, vy);
    double cos = len == 0 ? 1 : dot / len;
    double a = TdcMath.acos(cos < -1 ? -1 : cos > 1 ? 1 : cos);
    return ux * vy - uy * vx < 0 ? -a : a;
  }
}
