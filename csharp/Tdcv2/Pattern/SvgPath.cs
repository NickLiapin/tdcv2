using Tdcv2.Maths;

namespace Tdcv2.Pattern;

/// <summary>
/// SVG geometry: transforms, and the curves of a <c>&lt;path&gt;</c> as points.
/// </summary>
/// <remarks>
/// <para>
/// A file exported by any vector editor is mostly Bezier curves inside transformed groups, not the
/// straight <c>M</c>/<c>L</c> segments a naive reader assumes. <see cref="SvgDocument"/> finds the
/// shapes of such a file; this class turns path data into points and transforms into matrices.
/// </para>
/// <para>
/// Flattening is deterministic — a fixed subdivision count derived from the control polygon —
/// because the same file has to produce the same points in every implementation.
/// </para>
/// <para>
/// Data that breaks the grammar is refused with the place it breaks at. Each implementation used to
/// skip what it did not know in its own way, and one broken file gave three different columns.
/// </para>
/// </remarks>
internal static class SvgPath
{
    /// <summary>A 2×3 affine matrix, in SVG's own order.</summary>
    internal readonly record struct Matrix(double A, double B, double C, double D, double E, double F);

    internal static readonly Matrix Identity = new(1, 0, 0, 1, 0, 0);

    /// <summary>How many numbers each transform takes.</summary>
    private static readonly Dictionary<string, int[]> TransformArgs = new(StringComparer.Ordinal)
    {
        ["matrix"] = new[] { 6 },
        ["translate"] = new[] { 1, 2 },
        ["scale"] = new[] { 1, 2 },
        ["rotate"] = new[] { 1, 3 },
        ["skewX"] = new[] { 1 },
        ["skewY"] = new[] { 1 },
    };

    internal static Matrix Multiply(Matrix m, Matrix n) => new(
        (m.A * n.A) + (m.C * n.B),
        (m.B * n.A) + (m.D * n.B),
        (m.A * n.C) + (m.C * n.D),
        (m.B * n.C) + (m.D * n.D),
        (m.A * n.E) + (m.C * n.F) + m.E,
        (m.B * n.E) + (m.D * n.F) + m.F);

    internal static double[] Apply(Matrix m, double[] p) => new[]
    {
        (m.A * p[0]) + (m.C * p[1]) + m.E,
        (m.B * p[0]) + (m.D * p[1]) + m.F,
    };

    /// <summary>A <c>transform</c> attribute — a chain of primitives — as one matrix.</summary>
    internal static Matrix ParseTransform(string raw)
    {
        Matrix m = Identity;
        if (SvgNumbers.Trimmed(raw) == "none")
        {
            return m;
        }

        var r = new SvgNumbers(raw, "transform");
        r.Space();
        while (!r.Done)
        {
            int from = r.At;
            string name = r.Word();
            r.Space();
            if (!TransformArgs.TryGetValue(name, out int[]? counts) || !r.Take('('))
            {
                throw r.Broken(from);
            }

            var args = new List<double>();
            r.Space();
            while (!r.Take(')'))
            {
                args.Add(r.Number());
                if (r.Comma() && !r.AtNumber)
                {
                    throw r.Broken();
                }
            }

            if (!counts.Contains(args.Count))
            {
                throw r.Broken(from);
            }

            m = Multiply(m, Primitive(name, args));
            r.Comma();
        }

        return m;
    }

    private static Matrix Primitive(string name, IReadOnlyList<double> a)
    {
        switch (name)
        {
            case "matrix":
                return new Matrix(At(a, 0, 1), At(a, 1, 0), At(a, 2, 0), At(a, 3, 1), At(a, 4, 0), At(a, 5, 0));
            case "translate":
                return new Matrix(1, 0, 0, 1, At(a, 0, 0), At(a, 1, 0));
            case "scale":
            {
                double sx = At(a, 0, 1);
                return new Matrix(sx, 0, 0, At(a, 1, sx), 0, 0);
            }

            case "rotate":
            {
                double rad = TdcMath.Radians(At(a, 0, 0));
                var rot = new Matrix(TdcMath.Cos(rad), TdcMath.Sin(rad), -TdcMath.Sin(rad), TdcMath.Cos(rad), 0, 0);
                if (a.Count < 3)
                {
                    return rot;
                }

                double cx = At(a, 1, 0);
                double cy = At(a, 2, 0);
                return Multiply(
                    Multiply(new Matrix(1, 0, 0, 1, cx, cy), rot),
                    new Matrix(1, 0, 0, 1, -cx, -cy));
            }

            case "skewX":
                return new Matrix(1, 0, TdcMath.Tan(TdcMath.Radians(At(a, 0, 0))), 1, 0, 0);
            case "skewY":
                return new Matrix(1, TdcMath.Tan(TdcMath.Radians(At(a, 0, 0))), 0, 1, 0, 0);
            default:
                return Identity;
        }
    }

    private static double At(IReadOnlyList<double> a, int i, double fallback) =>
        i < a.Count ? a[i] : fallback;

    // ── path data ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A <c>d=</c> attribute flattened to points, one list for each sub-path: between two of them
    /// the pen is up, and nothing is drawn. Every command is read, absolute and relative.
    /// </summary>
    internal static List<List<double[]>> FlattenPath(string d)
    {
        var r = new SvgNumbers(d, "path data");
        var output = new List<List<double[]>>();
        var pts = new List<double[]>();
        double[] cur = { 0, 0 };
        double[] start = { 0, 0 };
        double[]? prevCubic = null;
        double[]? prevQuad = null;
        char cmd = '\0';

        r.Space();
        while (!r.Done)
        {
            if (r.OneOf("MmLlHhVvCcSsQqTtAaZz") is { } letter)
            {
                if (cmd == '\0' && letter is not ('M' or 'm'))
                {
                    throw r.Broken(r.At - 1);
                }

                if (cmd is 'Z' or 'z' && letter is not ('M' or 'm' or 'Z' or 'z'))
                {
                    // After a Z the next sub-path begins where the closed one did.
                    output.Add(pts);
                    pts = new List<double[]> { start };
                    cur = start;
                }

                cmd = letter;
                r.Space();
            }
            else if (cmd is '\0' or 'Z' or 'z')
            {
                throw r.Broken();
            }
            else if (cmd == 'M')
            {
                // Numbers without a command repeat the last one; after an M that means L.
                cmd = 'L';
            }
            else if (cmd == 'm')
            {
                cmd = 'l';
            }

            var args = new Arguments(r);
            bool rel = cmd >= 'a';
            double bx = rel ? cur[0] : 0;
            double by = rel ? cur[1] : 0;
            double[]? cubic = null;
            double[]? quad = null;

            switch (cmd)
            {
                case 'M' or 'm':
                    if (pts.Count > 0)
                    {
                        output.Add(pts);
                    }

                    cur = args.Point(bx, by);
                    start = cur;
                    pts = new List<double[]> { cur };
                    break;

                case 'L' or 'l':
                    cur = args.Point(bx, by);
                    pts.Add(cur);
                    break;

                case 'H' or 'h':
                    cur = new[] { bx + args.Number(), cur[1] };
                    pts.Add(cur);
                    break;

                case 'V' or 'v':
                    cur = new[] { cur[0], by + args.Number() };
                    pts.Add(cur);
                    break;

                case 'C' or 'c' or 'S' or 's':
                {
                    double[] c1 = cmd is 'C' or 'c' ? args.Point(bx, by) : Reflect(cur, prevCubic);
                    cubic = args.Point(bx, by);
                    double[] p = args.Point(bx, by);
                    pts.AddRange(Cubic(cur, c1, cubic, p));
                    cur = p;
                    break;
                }

                case 'Q' or 'q' or 'T' or 't':
                {
                    quad = cmd is 'Q' or 'q' ? args.Point(bx, by) : Reflect(cur, prevQuad);
                    double[] p = args.Point(bx, by);
                    pts.AddRange(Quad(cur, quad, p));
                    cur = p;
                    break;
                }

                case 'A' or 'a':
                {
                    double rx = args.Number();
                    double ry = args.Number();
                    double rot = args.Number();
                    bool large = args.Flag();
                    bool sweep = args.Flag();
                    double[] p = args.Point(bx, by);
                    pts.AddRange(Arc(cur, rx, ry, rot, large, sweep, p));
                    cur = p;
                    break;
                }

                default: // Z
                    cur = start;
                    pts.Add(cur);
                    break;
            }

            prevCubic = cubic;
            prevQuad = quad;

            // A comma here stands between two sets of numbers, so another number follows it.
            if (r.Comma() && !r.AtNumber)
            {
                throw r.Broken();
            }
        }

        if (pts.Count > 0)
        {
            output.Add(pts);
        }

        return output;
    }

    /// <summary>
    /// The numbers of one command: the first follows it directly, a comma may stand before others.
    /// </summary>
    private sealed class Arguments
    {
        private readonly SvgNumbers _r;
        private bool _first = true;

        public Arguments(SvgNumbers r) => _r = r;

        public double Number()
        {
            Separator();
            return _r.Number();
        }

        public bool Flag()
        {
            Separator();
            return _r.Flag();
        }

        public double[] Point(double bx, double by)
        {
            double x = bx + Number();
            return new[] { x, by + Number() };
        }

        private void Separator()
        {
            if (!_first)
            {
                _r.Comma();
            }

            _first = false;
        }
    }

    /// <summary>
    /// <paramref name="count"/> rounded up, between <paramref name="least"/> and 64;
    /// <paramref name="least"/> for what is not a number.
    /// </summary>
    private static int Pieces(double count, int least) =>
        count > least ? (int)Math.Min(64, Math.Ceiling(count)) : least;

    /// <summary>
    /// The control point mirrored through the current point, or the current point itself when the
    /// previous command was not of the same family.
    /// </summary>
    private static double[] Reflect(double[] cur, double[]? prev) => prev is null
        ? new[] { cur[0], cur[1] }
        : new[] { (2 * cur[0]) - prev[0], (2 * cur[1]) - prev[1] };

    /// <summary>
    /// Enough segments to look smooth without turning a short curve into a thousand points.
    /// </summary>
    private static int SegmentsFor(params double[][] pts)
    {
        double len = 0;
        for (int i = 1; i < pts.Length; i++)
        {
            // TdcMath.Hypot, as the reference measures it: sqrt(dx² + dy²) rounds differently.
            len += TdcMath.Hypot(pts[i][0] - pts[i - 1][0], pts[i][1] - pts[i - 1][1]);
        }

        return Pieces(len / 3, 4);
    }

    private static List<double[]> Cubic(double[] p0, double[] p1, double[] p2, double[] p3)
    {
        int n = SegmentsFor(p0, p1, p2, p3);
        var output = new List<double[]>(n);
        for (int i = 1; i <= n; i++)
        {
            double t = (double)i / n;
            double s = 1 - t;
            output.Add(new[]
            {
                (s * s * s * p0[0]) + (3 * s * s * t * p1[0]) + (3 * s * t * t * p2[0])
                    + (t * t * t * p3[0]),
                (s * s * s * p0[1]) + (3 * s * s * t * p1[1]) + (3 * s * t * t * p2[1])
                    + (t * t * t * p3[1]),
            });
        }

        return output;
    }

    /// <summary>A quadratic is a cubic with lifted control points.</summary>
    private static List<double[]> Quad(double[] p0, double[] p1, double[] p2)
    {
        double[] c1 = { p0[0] + (2.0 / 3 * (p1[0] - p0[0])), p0[1] + (2.0 / 3 * (p1[1] - p0[1])) };
        double[] c2 = { p2[0] + (2.0 / 3 * (p1[0] - p2[0])), p2[1] + (2.0 / 3 * (p1[1] - p2[1])) };
        return Cubic(p0, c1, c2, p2);
    }

    /// <summary>An endpoint-parametrized elliptical arc into points, per SVG F.6.5.</summary>
    internal static List<double[]> Arc(
        double[] p0, double rx0, double ry0, double rotDeg, bool largeArc, bool sweep, double[] p1)
    {
        double rx = Math.Abs(rx0);
        double ry = Math.Abs(ry0);
        if (rx * rx == 0 || ry * ry == 0)
        {
            // Degenerate: the spec says treat it as a straight line.
            return new List<double[]> { p1 };
        }

        double phi = TdcMath.Radians(rotDeg);
        double cosP = TdcMath.Cos(phi);
        double sinP = TdcMath.Sin(phi);
        double dx = (p0[0] - p1[0]) / 2;
        double dy = (p0[1] - p1[1]) / 2;
        double x1 = (cosP * dx) + (sinP * dy);
        double y1 = (-sinP * dx) + (cosP * dy);
        double lam = (x1 * x1 / (rx * rx)) + (y1 * y1 / (ry * ry));
        if (lam > 1)
        {
            double k = Math.Sqrt(lam);
            rx *= k;
            ry *= k;
        }

        double denom = (rx * rx * y1 * y1) + (ry * ry * x1 * x1);

        // Written as comparisons, not as Max and Min: a drawing too large to compute has to stay
        // "not a number" to its last point in every implementation, and be refused there.
        double numer = (rx * rx * ry * ry) - denom;
        if (numer < 0)
        {
            numer = 0;
        }

        double coef = (largeArc == sweep ? -1 : 1) * Math.Sqrt(denom == 0 ? 0 : numer / denom);
        double cx1 = coef * rx * y1 / ry;
        double cy1 = -coef * ry * x1 / rx;
        double cx = (cosP * cx1) - (sinP * cy1) + ((p0[0] + p1[0]) / 2);
        double cy = (sinP * cx1) + (cosP * cy1) + ((p0[1] + p1[1]) / 2);

        double theta = Angle(1, 0, (x1 - cx1) / rx, (y1 - cy1) / ry);
        double delta = Angle(
            (x1 - cx1) / rx, (y1 - cy1) / ry, (-x1 - cx1) / rx, (-y1 - cy1) / ry);
        if (!sweep && delta > 0)
        {
            delta -= 2 * Math.PI;
        }

        if (sweep && delta < 0)
        {
            delta += 2 * Math.PI;
        }

        int n = Pieces(Math.Abs(delta) / Math.PI * 24, 6);
        var output = new List<double[]>(n);
        for (int i = 1; i <= n; i++)
        {
            double t = theta + (delta * i / n);
            double ex = rx * TdcMath.Cos(t);
            double ey = ry * TdcMath.Sin(t);
            output.Add(new[]
            {
                (cosP * ex) - (sinP * ey) + cx,
                (sinP * ex) + (cosP * ey) + cy,
            });
        }

        return output;
    }

    private static double Angle(double ux, double uy, double vx, double vy)
    {
        double dot = (ux * vx) + (uy * vy);
        double len = TdcMath.Hypot(ux, uy) * TdcMath.Hypot(vx, vy);
        double cos = len == 0 ? 1 : dot / len;
        double a = TdcMath.Acos(cos < -1 ? -1 : cos > 1 ? 1 : cos);
        return (ux * vy) - (uy * vx) < 0 ? -a : a;
    }
}
