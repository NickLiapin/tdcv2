using System.Globalization;
using System.Text.RegularExpressions;
using Tdcv2.Prng;

namespace Tdcv2.Pattern;

/// <summary>
/// <c>&lt;gen type="pattern" .../&gt;</c> — data shaped like a drawing.
/// </summary>
/// <remarks>
/// <para>Three ways to read one:</para>
/// <list type="bullet">
///   <item>
///     <c>points="0,0 5,9 10,2"</c> — a single line, read as a trajectory. Deterministic: no draw
///     is taken at all, so the column is the same under every seed.
///   </item>
///   <item>
///     <c>upper=</c> with an optional <c>lower=</c> — a band. Each row is a random value between
///     the two lines, one draw apiece.
///   </item>
///   <item><c>mode="density"</c> — the same drawing read as a distribution instead.</item>
/// </list>
/// <para>
/// <c>spread="N"</c> widens a single line into a tunnel of ±N without drawing its edges by hand,
/// which is the usual way to turn a clean trend into something that looks measured. It scatters
/// INSIDE the axis: a row the band would carry past <c>y_range</c> takes the end of the range.
/// </para>
/// <para>
/// Like the counters, a signal's value comes from the absolute row index rather than from the row
/// before it.
/// </para>
/// <para>
/// A drawing loaded from a file — <c>src=</c> pointing at a PNG or an SVG — is read the same way
/// either format: highest and lowest ink at each position, so one stroke is an exact curve and two
/// strokes are a band.
/// </para>
/// </remarks>
public sealed class PatternGen
{
    private static readonly Regex Number =
        new(@"-?(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?", RegexOptions.Compiled);

    private enum Kind
    {
        Signal,
        Corridor,
        DensityKind,
    }

    private readonly Kind _kind;
    private readonly Curve? _curve;
    private readonly Curve? _lower;
    private readonly Curve? _upper;
    private readonly Density? _density;
    private readonly double _spread;
    private readonly int _decimals;

    /// <summary>
    /// <c>y_range</c>, which holds the value whatever is added to it — not <c>fit=</c>, which says
    /// where the drawing lands and leaves <c>spread</c> the rest. Null for a density, which reads it
    /// off its own curve.
    /// </summary>
    private readonly double[]? _axis;

    private PatternGen(
        Kind kind, Curve? curve, Curve? lower, Curve? upper, Density? density, double spread,
        int decimals, double[]? axis)
    {
        _axis = axis;
        _kind = kind;
        _curve = curve;
        _lower = lower;
        _upper = upper;
        _density = density;
        _spread = spread;
        _decimals = decimals;
    }

    /// <param name="rowAt">
    /// The row of the run each position stands on, when the build is for some of its rows; null when
    /// the positions are the run.
    /// </param>
    /// <param name="runRows">The run's rows, read when <paramref name="rowAt"/> is given.</param>
    public static IReadOnlyList<string> Generate(
        IReadOnlyDictionary<string, string> attrs, int count, Sfc32 prng, string? baseDir = null,
        IReadOnlyList<string>? roots = null, Func<int, int>? rowAt = null, int runRows = 0)
    {
        PatternGen gen = Of(attrs, baseDir, roots);
        bool draws = gen.Draws;
        var result = new List<string>(count);
        // The drawing is stretched over the run: row i reads it at i/(count-1), and one row covers
        // 1/(count-1) of its width.
        int span = rowAt is null ? count : runRows;
        double denom = span > 1 ? span - 1 : 1;
        for (int i = 0; i < count; i++)
        {
            double u = draws ? Seekable.OpenUnit(prng.Next()) : 0;
            result.Add(gen.ValueAt((rowAt is null ? i : rowAt(i)) / denom, u));
        }

        return result;
    }

    public static PatternGen Of(
        IReadOnlyDictionary<string, string> attrs, string? baseDir = null,
        IReadOnlyList<string>? roots = null)
    {
        double spread = Spread(attrs);
        int decimals = DecimalsOf(attrs);
        double[]? yRange = YRange(attrs.GetValueOrDefault("y_range"));
        Interp interp = InterpOf(attrs.GetValueOrDefault("interp"));

        PatternGen gen;
        string? upperRaw = attrs.GetValueOrDefault("upper");
        if (!string.IsNullOrWhiteSpace(upperRaw))
        {
            IReadOnlyList<double[]> upperPts = Points(upperRaw);
            string? lowerRaw = attrs.GetValueOrDefault("lower");
            IReadOnlyList<double[]>? lowerPts =
                string.IsNullOrWhiteSpace(lowerRaw) ? null : Points(lowerRaw);
            gen = Corridor(upperPts, lowerPts, yRange, decimals, interp, spread);
        }
        else
        {
            string? pointsRaw = attrs.GetValueOrDefault("points");
            if (string.IsNullOrWhiteSpace(pointsRaw))
            {
                string? src = attrs.GetValueOrDefault("src");
                if (string.IsNullOrWhiteSpace(src))
                {
                    throw new ArgumentException(
                        "pattern: needs \"points\"/\"src\", or \"upper\"[/\"lower\"]");
                }

                // A drawing from a file carries a shape and no placement, so fit= is the band
                // its own ends land on; absent, the whole y_range. Typed points already carry the
                // 0..100 board, which is why fit= is refused beside them (TDC300).
                double[]? target = Fit(attrs.GetValueOrDefault("fit"), yRange);
                gen = FromFile(
                    src.Trim(), baseDir, roots, attrs, target, decimals, interp, spread, yRange);
            }
            else
            {
                Curve c = Curve.Of(Points(pointsRaw), yRange, decimals, null, interp);
                gen = new PatternGen(Kind.Signal, c, null, null, null, spread, decimals, yRange);
            }
        }

        if (Mode(attrs.GetValueOrDefault("mode")) != "density")
        {
            return gen;
        }

        RefuseSpreadInDensity(spread);

        // A band contributes its top edge: the outline is the distribution, whatever its floor does.
        Curve source = gen._kind == Kind.Corridor ? gen._upper! : gen._curve!;
        return new PatternGen(
            Kind.DensityKind, null, null, null, Density.Of(source), 0, decimals, null);
    }

    /// <summary>
    /// <c>spread=</c> beside <c>mode="density"</c>: refused by the run and by <c>check</c>, in one
    /// sentence.
    /// </summary>
    internal static void RefuseSpreadInDensity(double spread)
    {
        if (spread > 0)
        {
            throw new ArgumentException(
                "pattern: \"spread\" has no meaning with mode=\"density\" — the drawing itself "
                + "sets the scatter");
        }
    }

    /// <summary>
    /// A drawing on disk: a picture, or a vector file.
    /// </summary>
    /// <remarks>
    /// Both are measured the same way — highest and lowest ink at each position — so one stroke
    /// gives an exact curve and two strokes, or a closed outline, give a band. A file may switch
    /// between the two along its own length, and a sketch usually does.
    /// </remarks>
    private static PatternGen FromFile(
        string src, string? baseDir, IReadOnlyList<string>? roots,
        IReadOnlyDictionary<string, string> attrs, double[]? target, int decimals, Interp interp,
        double spread, double[]? axis)
    {
        // The same resolution a file source gets, so a drawing may live in a data folder too.
        string path = Generators.FileGen.Resolve(src, baseDir, roots);
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (IOException e)
        {
            throw new ArgumentException($"pattern: cannot read \"{src}\"", e);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new ArgumentException($"pattern: cannot read \"{src}\"", e);
        }

        if (Png.IsPng(bytes))
        {
            Png.Image image = Png.Decode(bytes);
            SvgEnvelope traced = Png.Trace(image, InkThreshold(attrs));
            // The frame is the value scale: the picture's own height is what 0..max means.
            // A raster DOES carry a frame: the image is exactly as tall as it says, and a stroke
            // in its upper third means the upper third. Only a vector file has no trustworthy
            // frame — an editor crops the viewBox to the artwork — so only there is the ink
            // measured.
            return FromEnvelope(
                traced, target, decimals, interp, spread, new double[] { 0, image.Height - 1 }, axis);
        }

        string svg;
        try
        {
            svg = Tdcv2.Format.PlainText.Decode(bytes, path);
        }
        catch (ArgumentException e)
        {
            throw new ArgumentException($"pattern: {e.Message}", e);
        }

        SvgEnvelope envelope = SvgEnvelope.Of(svg);
        return FromEnvelope(envelope, target, decimals, interp, spread, null, axis);
    }

    /// <summary>
    /// A traced envelope becomes a plain line when its two edges coincide, and a band otherwise.
    /// </summary>
    private static PatternGen FromEnvelope(
        SvgEnvelope envelope, double[]? target, int decimals, Interp interp, double spread,
        double[]? frame, double[]? axis)
    {
        IReadOnlyList<double[]> top = envelope.Top;
        IReadOnlyList<double[]> bottom = envelope.Bottom;

        // A raster hands us its frame and that is the canvas. A vector file has none worth
        // trusting, so the canvas is the drawing's own extent — measured across BOTH strokes,
        // banded or not, because the two edges of a corridor are one drawing and measuring them
        // apart would let a narrow band and a wide one come out the same width.
        double lo = double.PositiveInfinity;
        double hi = double.NegativeInfinity;
        foreach (double[] p in top)
        {
            lo = Math.Min(lo, p[1]);
            hi = Math.Max(hi, p[1]);
        }

        foreach (double[] p in bottom)
        {
            lo = Math.Min(lo, p[1]);
            hi = Math.Max(hi, p[1]);
        }

        double[] extent = frame ?? new[] { lo, hi };

        bool banded = false;
        int n = Math.Min(top.Count, bottom.Count);
        for (int i = 0; i < n; i++)
        {
            if (Math.Abs(top[i][1] - bottom[i][1]) > 1e-9)
            {
                banded = true;
                break;
            }
        }

        if (!banded)
        {
            return new PatternGen(
                Kind.Signal, Curve.Of(top, target, decimals, extent, interp), null, null, null,
                spread, decimals, axis);
        }

        return new PatternGen(
            Kind.Corridor,
            null,
            Curve.Of(bottom, target, decimals, extent, interp),
            Curve.Of(top, target, decimals, extent, interp),
            null,
            spread,
            decimals,
            axis);
    }

    /// <summary><c>ink_threshold</c> — how dark counts as a line, on an opaque background.</summary>
    internal static double InkThreshold(IReadOnlyDictionary<string, string> attrs)
    {
        string? raw = attrs.GetValueOrDefault("ink_threshold");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0.5;
        }

        if (!double.TryParse(
                raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double t)
            || !double.IsFinite(t) || t <= 0 || t >= 1)
        {
            throw new ArgumentException(
                "pattern: \"ink_threshold\" must be a number strictly between 0 and 1");
        }

        return t;
    }

    /// <summary>
    /// A corridor: two lines in one value space.
    /// </summary>
    /// <remarks>
    /// Both are normalized against their <em>shared</em> height extent, so the band between them
    /// means something. Normalizing each against its own extent would stretch them to the same
    /// height and collapse the corridor.
    /// </remarks>
    private static PatternGen Corridor(
        IReadOnlyList<double[]> upperPts, IReadOnlyList<double[]>? lowerPts, double[]? yRange,
        int decimals, Interp interp, double spread)
    {
        var heights = new List<double>();
        foreach (double[] p in upperPts)
        {
            heights.Add(p[1]);
        }

        if (lowerPts is not null)
        {
            foreach (double[] p in lowerPts)
            {
                heights.Add(p[1]);
            }
        }
        else
        {
            // No lower line means a flat floor at zero, which belongs in the shared extent.
            heights.Add(0.0);
        }

        double rawLo = heights.Count == 0 ? 0 : heights.Min();
        double rawHi = heights.Count == 0 ? 0 : heights.Max();
        double[] extent = Curve.VectorCanvas(rawLo, rawHi);
        double lo = extent[0];

        Curve upper = Curve.Of(upperPts, yRange, decimals, extent, interp);
        Curve lower;
        if (lowerPts is not null)
        {
            lower = Curve.Of(lowerPts, yRange, decimals, extent, interp);
        }
        else
        {
            double x0 = upperPts[0][0];
            double xN = upperPts[^1][0];
            lower = Curve.Of(
                new[] { new[] { x0, lo }, new[] { xN, lo } }, yRange, decimals, extent, interp);
        }

        return new PatternGen(Kind.Corridor, null, lower, upper, null, spread, decimals, yRange);
    }

    /// <summary>Whether a row costs a draw: a band, a spread, or a density. A bare line costs none.</summary>
    public bool Draws => _kind != Kind.Signal || _spread > 0;

    public string ValueAt(double t, double u)
    {
        if (_kind == Kind.DensityKind)
        {
            // Position in the run means nothing here — the drawing is a distribution, so the row's
            // own draw picks the value and the order comes out random.
            return Format(_density!.ValueAt(u), _density.Decimals);
        }

        if (_kind == Kind.Signal)
        {
            double v = _curve!.ValueAt(t);
            return Format(WithinAxis(_spread > 0 ? v + (((2 * u) - 1) * _spread) : v, _axis), _decimals);
        }

        double a = _lower!.ValueAt(t);
        double b = _upper!.ValueAt(t);
        double low = Math.Min(a, b) - _spread;
        double high = Math.Max(a, b) + _spread;
        return Format(WithinAxis(low + (u * (high - low)), _axis), _decimals);
    }

    /// <summary><paramref name="v"/>, or the end of the value axis it went past.</summary>
    private static double WithinAxis(double v, double[]? axis) =>
        axis is null
            ? v
            : Math.Min(Math.Max(v, Math.Min(axis[0], axis[1])), Math.Max(axis[0], axis[1]));

    // ── attributes ───────────────────────────────────────────────────────────────────────────

    /// <summary>Every number in the text, in pairs. Whatever separates them is decoration.</summary>
    internal static IReadOnlyList<double[]> Points(string raw)
    {
        // A `;` is NOT a separator: every number is read in order, so
        // `0,20 100,20; 0,80 100,80` would silently become ONE curve of four points.
        // Somebody writing that meant a band, so name the spelling that works.
        if (raw.Contains(';', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "pattern: \";\" does not separate two lines in points= — every number is read "
                + "as one curve. For a band, draw the two edges separately: "
                + "upper=\"0,80 100,80\" lower=\"0,20 100,20\".");
        }

        var nums = new List<double>();
        foreach (Match m in Number.Matches(raw))
        {
            double value = double.Parse(m.Value, CultureInfo.InvariantCulture);
            if (!double.IsFinite(value))
            {
                throw new ArgumentException(
                    $"pattern: \"{m.Value}\" is too large a number for a coordinate");
            }

            nums.Add(value);
        }

        if (nums.Count == 0 || nums.Count % 2 != 0)
        {
            throw new ArgumentException(
                "pattern: points must be an even list of \"x,y\" coordinates (got "
                + $"{nums.Count} numbers)");
        }

        var points = new List<double[]>(nums.Count / 2);
        for (int i = 0; i < nums.Count; i += 2)
        {
            points.Add(new[] { nums[i], nums[i + 1] });
        }

        return points;
    }

    /// <summary>
    /// <c>y_range="min..max"</c> — the value axis, and REQUIRED. A drawing carries no units of
    /// its own: a curve exported from one tool runs 0..100, from another 0..10002345345. Without
    /// it every answer would be a guess about somebody's export settings.
    /// </summary>
    /// <summary>
    /// <c>fit="A..B"</c> — where a drawing read from a FILE lands on the value axis.
    /// </summary>
    /// <remarks>
    /// A file carries a shape and nothing else: not units, not an origin, not even which way is
    /// up. So its own lowest and highest point are the only two things that can be measured, and
    /// <c>fit=</c> says what they become. Absent, they become the ends of <c>y_range</c> — the
    /// drawing fills the axis.
    /// </remarks>
    internal static double[]? Fit(string? raw, double[]? yRange)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return yRange;
        }

        string[] parts = raw.Split("..");
        if (parts.Length != 2
            || !double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
            || !double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double b)
            || !double.IsFinite(a) || !double.IsFinite(b))
        {
            throw new ArgumentException(
                $"pattern: fit \"{raw}\" must be \"low..high\" with two numbers");
        }

        // A backwards band would have to mean "flip the drawing", which is a second thing wearing
        // one attribute's name. Refusing is reversible; the reading is not, once configs depend
        // on it.
        if (a > b)
        {
            throw new ArgumentException(
                $"pattern: fit \"{raw}\" counts down — write the lower number first");
        }

        if (WithinAxis(a, yRange) != a || WithinAxis(b, yRange) != b)
        {
            throw new ArgumentException(
                $"pattern: fit \"{raw}\" goes outside y_range "
                + $"\"{Stats.Numbers.ToText(yRange![0])}..{Stats.Numbers.ToText(yRange[1])}\"");
        }

        return new[] { a, b };
    }

    internal static double[]? YRange(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException(
                "pattern: y_range is required — it is the value axis a drawing is brought into, "
                + "and a drawing has no scale of its own. Write y_range=\"0..100\".");
        }

        string[] parts = raw.Split("..");
        if (parts.Length != 2
            || !double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
            || !double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double b)
            || !double.IsFinite(a) || !double.IsFinite(b))
        {
            throw new ArgumentException(
                $"pattern: y_range \"{raw}\" must be \"min..max\" with two numbers");
        }

        return new[] { a, b };
    }

    internal static Interp InterpOf(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Interp.Linear;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "linear" => Interp.Linear,
            "smooth" => Interp.Smooth,
            "step" => Interp.Step,
            _ => throw new ArgumentException(
                "pattern: \"interp\" must be \"linear\", \"smooth\" or \"step\""),
        };
    }

    internal static string Mode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "signal";
        }

        string v = raw.Trim().ToLowerInvariant();
        if (v != "signal" && v != "density")
        {
            throw new ArgumentException(
                "pattern: \"mode\" must be \"signal\" (a trajectory) or \"density\" (a distribution)");
        }

        return v;
    }

    internal static double Spread(IReadOnlyDictionary<string, string> attrs)
    {
        string? raw = attrs.GetValueOrDefault("spread");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double s)
            || !double.IsFinite(s) || s < 0)
        {
            throw new ArgumentException("pattern: \"spread\" must be a non-negative number");
        }

        return s;
    }

    internal static int DecimalsOf(IReadOnlyDictionary<string, string> attrs)
    {
        string? raw = attrs.GetValueOrDefault("decimals");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int d)
            || d is < 0 or > 100)
        {
            throw new ArgumentException("pattern: \"decimals\" must be a whole number from 0 to 100");
        }

        return d;
    }

    private static string Format(double v, int decimals) =>
        Stats.Distribution.ToFixed(v, decimals);
}
