namespace Tdcv2.Pattern;

/// <summary>
/// The top and bottom edges of everything drawn — a band, or a line where the two coincide.
/// </summary>
/// <remarks>
/// SVG's y axis points DOWN and is flipped here, because for a graph "higher on the screen" has to
/// mean "a larger value".
/// </remarks>
public sealed record SvgEnvelope(IReadOnlyList<double[]> Top, IReadOnlyList<double[]> Bottom)
{
    private const double Eps = 1e-9;

    /// <summary>How many positions a drawing is measured at, at most.</summary>
    private const int Samples = 600;

    private const string TooFar =
        "pattern: the SVG reaches past the largest number a coordinate can be";

    /// <summary>
    /// Measure the drawing's highest and lowest point at each position.
    /// </summary>
    /// <remarks>
    /// One stroke gives the same point twice — an exact value. Two strokes, or any closed outline
    /// (draw a car and it still has a top and a bottom), give two different points — a band. A
    /// single file may do both: run as one line and split into a corridor further along.
    /// </remarks>
    public static SvgEnvelope Of(string svg)
    {
        List<SvgDocument.Curve> curves = SvgDocument.Curves(svg);
        if (curves.Count == 0)
        {
            throw new ArgumentException(
                "pattern: the SVG draws no <path>/<polyline>/<polygon>/<line>/<rect>/<circle>/<ellipse>"
                + " to read a curve from");
        }

        if (!curves.All(c => c.Points.All(p => double.IsFinite(p[0]) && double.IsFinite(p[1]))))
        {
            throw new ArgumentException(TooFar);
        }

        List<Shape> shapes = Drawing(curves).ConvertAll(s => new Shape(Flip(s.Points)));
        double from = shapes.Min(s => s.Low[0]);
        double to = shapes.Max(s => s.High[0]);
        if (!double.IsFinite(to - from)
            || !double.IsFinite(shapes.Max(s => s.High[1]) - shapes.Min(s => s.Low[1])))
        {
            throw new ArgumentException(TooFar);
        }

        if (!(to > from))
        {
            throw new ArgumentException(
                "pattern: the SVG curve has no horizontal extent to stretch over the cards");
        }

        // Where the two limits differ the curve gets two points at the same x — a step — and the
        // flat stretch stays exact to the final row before the edge.
        var top = new List<double[]>();
        var bottom = new List<double[]>();
        void Add(double x, Span span)
        {
            top.Add(new[] { x, span.High });
            bottom.Add(new[] { x, span.Low });
        }

        foreach (Column column in Columns(shapes, to))
        {
            Span left = column.Left;
            Span right = column.Right;
            if (left.IsDrawn)
            {
                Add(column.X, left);
            }

            if (right.IsDrawn && !(left.IsDrawn && left.IsSame(right)))
            {
                Add(column.X, right);
            }

            if (!left.IsDrawn && !right.IsDrawn && column.At.IsDrawn)
            {
                // Only vertical ink at this x — an isolated edge keeps its full span.
                Add(column.X, column.At);
            }
        }

        if (top.Count < 2)
        {
            throw new ArgumentException(
                "pattern: the SVG has too little geometry to read a curve from");
        }

        return new SvgEnvelope(top, bottom);
    }

    /// <summary>SVG grows downward and a graph grows upward, so the vertical axis flips once.</summary>
    private static List<double[]> Flip(IReadOnlyList<double[]> points) =>
        points.Select(p => new[] { p[0], p[1] == 0 ? 0 : -p[1] }).ToList();

    /// <summary>
    /// The box a curve is, when it is an upright rectangle and nothing else; null otherwise.
    /// </summary>
    private static Shape? BoxOf(SvgDocument.Curve curve)
    {
        var box = new Shape(curve.Corners ?? curve.Points);
        if (!(box.Width > 0 && box.Height > 0))
        {
            return null;
        }

        double near = 1e-9 * Math.Max(box.Width, box.Height);
        int met = 0;
        foreach (double[] p in box.Points)
        {
            bool left = p[0] - box.Low[0] <= near;
            bool low = p[1] - box.Low[1] <= near;
            if ((!left && box.High[0] - p[0] > near) || (!low && box.High[1] - p[1] > near))
            {
                return null;
            }

            met |= 1 << ((left ? 0 : 1) + (low ? 0 : 2));
        }

        return met == 15 ? box : null;
    }

    private static bool Holds(Shape box, Shape inner)
    {
        double near = 1e-9 * Math.Max(box.Width, box.Height);
        return box.Low[0] - inner.Low[0] <= near
            && box.Low[1] - inner.Low[1] <= near
            && inner.High[0] - box.High[0] <= near
            && inner.High[1] - box.High[1] <= near;
    }

    /// <summary>
    /// What is left without the rectangles that have every other shape inside: a frame and a
    /// background. Were one read, nothing else in the file could make a difference.
    /// </summary>
    private static List<Candidate> WithoutFrames(IEnumerable<Candidate> shapes)
    {
        List<Candidate> left = shapes.ToList();
        while (left.Count > 1)
        {
            int frame = left.FindIndex(
                c => c.Box is { } box && left.All(o => ReferenceEquals(o, c) || Holds(box, o.Shape)));
            if (frame < 0)
            {
                break;
            }

            left.RemoveAt(frame);
        }

        return left;
    }

    /// <summary>
    /// The shapes that are the drawing, without its furniture.
    /// </summary>
    /// <remarks>
    /// A single line leaves out the primitives too, which are the dots and the legend around it. In
    /// a band every shape that is left counts, because the drawing IS the region.
    /// </remarks>
    private static List<Shape> Drawing(List<SvgDocument.Curve> curves)
    {
        List<Candidate> all = WithoutFrames(
            curves.Select(c => new Candidate(new Shape(c.Points), c.Primitive, BoxOf(c))));
        List<Shape> lines = WithoutFrames(all.Where(c => !c.Primitive)).ConvertAll(c => c.Shape);
        return lines.Count > 0 && lines.Count < all.Count && IsSingleLine(lines)
            ? lines
            : all.ConvertAll(c => c.Shape);
    }

    /// <summary>One value at every position, and more than one position.</summary>
    private static bool IsSingleLine(List<Shape> shapes)
    {
        double to = shapes.Max(s => s.High[0]);
        return to > shapes.Min(s => s.Low[0])
            && Columns(shapes, to).All(
                c => c.Left.High - c.Left.Low <= Eps && c.Right.High - c.Right.Low <= Eps);
    }

    /// <summary>
    /// The drawing at each position along the horizontal axis.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Measured <b>at the drawn vertices</b> rather than on a uniform grid. A grid would replace the
    /// drawing with a dense straight-line resampling and leave <c>interp="smooth"</c> nothing to
    /// round off; between two consecutive vertices every shape is a straight segment anyway, so the
    /// vertices carry the whole shape.
    /// </para>
    /// <para>
    /// Two measurements per position, not one: the envelope approaching x from the LEFT and leaving
    /// it to the RIGHT. Measured as a single value, a vertical edge poured its whole height into its
    /// one x, and the interpolation to the PREVIOUS vertex turned a sharp cliff into a wedge as long
    /// as the flat stretch before it. A vertical segment belongs to NEITHER limit: its span is
    /// exactly the jump between them.
    /// </para>
    /// </remarks>
    private static List<Column> Columns(List<Shape> shapes, double to)
    {
        // Adding zero turns −0 into 0, so that the two count as one position.
        var axis = new SortedSet<double>(shapes.SelectMany(s => s.Points).Select(p => p[0] + 0.0))
            .ToList();
        if (axis.Count > Samples)
        {
            // An absurdly dense input — a huge flattened path — keeps an even subset instead.
            double step = (double)axis.Count / Samples;
            var thinned = new SortedSet<double> { to + 0.0 };
            for (int i = 0; i < Samples; i++)
            {
                thinned.Add(axis[(int)Math.Floor(i * step)]);
            }

            axis = thinned.ToList();
        }

        var columns = new List<Column>(axis.Count);
        foreach (double x in axis)
        {
            var column = new Column(x);
            foreach (Shape s in shapes)
            {
                for (int k = 1; k < s.Points.Count; k++)
                {
                    column.Cross(s.Points[k - 1], s.Points[k]);
                }
            }

            columns.Add(column);
        }

        return columns;
    }

    /// <summary>The points of a shape and the lowest and highest of them on each axis.</summary>
    private sealed class Shape
    {
        public Shape(IReadOnlyList<double[]> points)
        {
            Points = points;
            foreach (double[] p in points)
            {
                for (int axis = 0; axis < 2; axis++)
                {
                    Low[axis] = Math.Min(Low[axis], p[axis]);
                    High[axis] = Math.Max(High[axis], p[axis]);
                }
            }
        }

        public IReadOnlyList<double[]> Points { get; }

        public double[] Low { get; } = { double.PositiveInfinity, double.PositiveInfinity };

        public double[] High { get; } = { double.NegativeInfinity, double.NegativeInfinity };

        public double Width => High[0] - Low[0];

        public double Height => High[1] - Low[1];
    }

    /// <summary>A shape with what decides whether it is furniture.</summary>
    private sealed record Candidate(Shape Shape, bool Primitive, Shape? Box);

    /// <summary>The lowest and the highest point of the drawing at one position.</summary>
    private sealed class Span
    {
        public double Low { get; private set; } = double.PositiveInfinity;

        public double High { get; private set; } = double.NegativeInfinity;

        public bool IsDrawn => !double.IsPositiveInfinity(Low);

        public void Widen(double y)
        {
            Low = Math.Min(Low, y);
            High = Math.Max(High, y);
        }

        public bool IsSame(Span other) =>
            Math.Abs(High - other.High) <= Eps && Math.Abs(Low - other.Low) <= Eps;
    }

    /// <summary>The drawing at one position.</summary>
    private sealed class Column
    {
        public Column(double x) => X = x;

        public double X { get; }

        /// <summary>Approaching <see cref="X"/> from the left.</summary>
        public Span Left { get; } = new();

        /// <summary>Leaving it to the right.</summary>
        public Span Right { get; } = new();

        /// <summary>Everything at <see cref="X"/> itself, vertical segments included.</summary>
        public Span At { get; } = new();

        /// <summary>What one segment adds to the drawing here.</summary>
        public void Cross(double[] a, double[] b)
        {
            double low = Math.Min(a[0], b[0]);
            double high = Math.Max(a[0], b[0]);
            if (X < low || X > high)
            {
                return;
            }

            double dx = b[0] - a[0];
            if (dx == 0)
            {
                // A vertical segment covers a whole span of values at this x.
                At.Widen(a[1]);
                At.Widen(b[1]);
                return;
            }

            double y = a[1] + ((X - a[0]) / dx * (b[1] - a[1]));
            if (low < X)
            {
                Left.Widen(y);
            }

            if (X < high)
            {
                Right.Widen(y);
            }

            At.Widen(y);
        }
    }
}
