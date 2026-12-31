using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Matrix = Tdcv2.Pattern.SvgPath.Matrix;

namespace Tdcv2.Pattern;

/// <summary>
/// The shapes an SVG file draws.
/// </summary>
/// <remarks>
/// What a browser would not draw is not read: comments, a shape that only stands in
/// <c>&lt;defs&gt;</c>, <c>&lt;clipPath&gt;</c>, <c>&lt;marker&gt;</c> or <c>&lt;symbol&gt;</c>, and
/// what <c>display</c> or <c>visibility</c> hides. A shape that <c>&lt;use&gt;</c> draws is read
/// where it is drawn. Colours, opacity and line widths are not looked at, and neither is a style
/// sheet inside the file.
/// </remarks>
internal sealed class SvgDocument
{
    private const string Namespace = "http://www.w3.org/2000/svg";

    /// <summary>
    /// Elements that hold no shapes, so one left without its closing tag swallows nothing.
    /// </summary>
    private static readonly HashSet<string> Leaves = new(StringComparer.Ordinal)
    {
        "path", "polyline", "polygon", "line", "rect", "circle", "ellipse", "use",
    };

    private static readonly Regex Entity =
        new("&(#[0-9]+|#x[0-9A-Fa-f]+|[a-z]+);", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> Named = new(StringComparer.Ordinal)
    {
        ["lt"] = "<",
        ["gt"] = ">",
        ["amp"] = "&",
        ["quot"] = "\"",
        ["apos"] = "'",
    };

    /// <summary>
    /// One unit in the units of the drawing, at the 96 to an inch that CSS fixes.
    /// </summary>
    private static readonly Dictionary<string, double> Units = new(StringComparer.Ordinal)
    {
        [string.Empty] = 1,
        ["px"] = 1,
        ["in"] = 96,
        ["cm"] = 96 / 2.54,
        ["mm"] = 96 / 25.4,
        ["q"] = 96 / 101.6,
        ["pt"] = 96.0 / 72,
        ["pc"] = 16,
    };

    private readonly Element _root = new("g", string.Empty);
    private readonly Dictionary<string, Element> _ids = new(StringComparer.Ordinal);

    /// <summary>The prefixes that stand for SVG itself: <c>&lt;svg:path&gt;</c>.</summary>
    private readonly HashSet<string> _prefixes = new(StringComparer.Ordinal) { string.Empty, "svg" };

    private readonly List<Curve> _found = new();

    /// <summary>
    /// The targets of the <c>&lt;use&gt;</c> being drawn: one that draws itself is not followed.
    /// </summary>
    private readonly List<Element> _using = new();

    private SvgDocument()
    {
    }

    private enum Side
    {
        Width,
        Height,
        Both,
    }

    /// <summary>Every curve the file draws, in the order it draws them.</summary>
    public static List<Curve> Curves(string svg)
    {
        var doc = new SvgDocument();
        doc.Parse(svg);
        foreach (Element e in doc._root.Children)
        {
            doc.Draw(e, SvgPath.Identity, null, true);
        }

        return doc._found;
    }

    // ── reading ──────────────────────────────────────────────────────────────────────────────

    /// <summary>A–Z only: the same in every implementation, whatever the culture.</summary>
    private static string Lower(string s)
    {
        var output = new StringBuilder(s);
        for (int i = 0; i < output.Length; i++)
        {
            if (output[i] is >= 'A' and <= 'Z')
            {
                output[i] = (char)(output[i] + 32);
            }
        }

        return output.ToString();
    }

    /// <summary>
    /// <c>&amp;#10;</c> and its like, which an editor writes for the line breaks in a long path.
    /// </summary>
    private static string Decode(string raw) => raw.Contains('&')
        ? Entity.Replace(raw, hit => Character(hit.Groups[1].Value, hit.Value))
        : raw;

    private static string Character(string name, string whole)
    {
        if (name[0] != '#')
        {
            return Named.TryGetValue(name, out string? known) ? known : whole;
        }

        bool hex = name[1] == 'x';
        string digits = name[(hex ? 2 : 1)..].TrimStart('0');

        // Three digits hold everything below 128, and a longer number is not worth reading.
        int code = digits.Length switch
        {
            0 => 0,
            > 3 => 128,
            _ => int.Parse(
                digits,
                hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture),
        };
        return code < 128 ? ((char)code).ToString() : whole;
    }

    /// <summary>The position after <paramref name="mark"/>, or the end of the text.</summary>
    private static int Past(string svg, string mark, int from)
    {
        int at = from >= svg.Length ? -1 : svg.IndexOf(mark, from, StringComparison.Ordinal);
        return at < 0 ? svg.Length : at + mark.Length;
    }

    private static bool StartsWith(string svg, int at, string mark) =>
        string.CompareOrdinal(svg, at, mark, 0, mark.Length) == 0;

    private static bool EndsName(char c) => SvgNumbers.IsSpace(c) || c is '/' or '>';

    private static int SkipSpaces(string svg, int from)
    {
        int at = from;
        while (at < svg.Length && SvgNumbers.IsSpace(svg[at]))
        {
            at++;
        }

        return at;
    }

    /// <summary>
    /// A hand-rolled reader, not a full XML parser: names, attributes and nesting are all it needs.
    /// </summary>
    private void Parse(string svg)
    {
        var open = new List<Element> { _root };
        int i = 0;
        while (i < svg.Length)
        {
            i = svg.IndexOf('<', i);
            if (i < 0 || i + 1 >= svg.Length)
            {
                break;
            }

            if (StartsWith(svg, i, "<!--"))
            {
                i = Past(svg, "-->", i + 4);
                continue;
            }

            if (StartsWith(svg, i, "<![CDATA["))
            {
                i = Past(svg, "]]>", i + 9);
                continue;
            }

            if (StartsWith(svg, i, "<!"))
            {
                // A DOCTYPE, which may hold declarations of its own between square brackets.
                int end = Past(svg, ">", i);
                int inner = svg.IndexOf('[', i);
                i = inner >= 0 && inner < end ? Past(svg, ">", Past(svg, "]", inner)) : end;
                continue;
            }

            if (StartsWith(svg, i, "<?"))
            {
                i = Past(svg, "?>", i + 2);
                continue;
            }

            bool closing = svg[i + 1] == '/';
            int from = closing ? i + 2 : i + 1;
            if (from >= svg.Length || !(svg[from] == '_' || SvgNumbers.IsLetter(svg[from])))
            {
                i++;
                continue;
            }

            int at = from;
            while (at < svg.Length && !EndsName(svg[at]))
            {
                at++;
            }

            string full = svg[from..at];
            int colon = full.IndexOf(':');
            string name = Lower(full[(colon + 1)..]);
            string prefix = colon < 0 ? string.Empty : full[..colon];

            if (closing)
            {
                int k = open.Count - 1;
                while (k > 0 && !(open[k].Name == name && open[k].Prefix == prefix))
                {
                    k--;
                }

                if (k > 0)
                {
                    open.RemoveRange(k, open.Count - k);
                }

                i = Past(svg, ">", at);
                continue;
            }

            var element = new Element(name, prefix);
            at = ReadAttributes(svg, at, element, out bool selfClosing);
            if (at >= svg.Length)
            {
                break;
            }

            i = at + 1;
            open[^1].Children.Add(element);
            if (element.Attributes.TryGetValue("id", out string? id))
            {
                _ids.TryAdd(id, element);
            }

            if (!selfClosing && !Leaves.Contains(name))
            {
                open.Add(element);
            }
        }
    }

    /// <summary>
    /// The attributes of the element whose name ends at <paramref name="at"/>; returns where its
    /// tag ends.
    /// </summary>
    private int ReadAttributes(string svg, int at, Element element, out bool selfClosing)
    {
        selfClosing = false;
        while (at < svg.Length && svg[at] != '>')
        {
            char c = svg[at];
            if (SvgNumbers.IsSpace(c) || c is '/' or '=')
            {
                selfClosing = c == '/';
                at++;
                continue;
            }

            selfClosing = false;
            int nameFrom = at;
            while (at < svg.Length && !EndsName(svg[at]) && svg[at] != '=')
            {
                at++;
            }

            string key = svg[nameFrom..at];
            at = SkipSpaces(svg, at);
            if (at >= svg.Length || svg[at] != '=')
            {
                continue;
            }

            at = SkipSpaces(svg, at + 1);
            if (at >= svg.Length || svg[at] is not ('"' or '\''))
            {
                continue;
            }

            int valueFrom = at + 1;
            at = Past(svg, svg[at].ToString(), valueFrom);

            // A value nothing closes runs to the end of the text, and its element is dropped.
            string value = Decode(svg[valueFrom..Math.Max(valueFrom, at - 1)]);
            if (key.StartsWith("xmlns:", StringComparison.Ordinal) && value == Namespace)
            {
                _prefixes.Add(key[6..]);
            }

            element.Attributes.TryAdd(Lower(key), value);
        }

        return at;
    }

    // ── attributes ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>display</c> and its like: the declaration in <c>style=</c> wins over the attribute.
    /// </summary>
    private static string Property(Element e, string name)
    {
        string value = e.Text(name);
        foreach (string declaration in e.Text("style").Split(';'))
        {
            int colon = declaration.IndexOf(':');
            if (colon > 0 && Lower(SvgNumbers.Trimmed(declaration[..colon])) == name)
            {
                value = declaration[(colon + 1)..].Split('!')[0];
            }
        }

        return Lower(SvgNumbers.Trimmed(value));
    }

    private static double PercentOf(Viewport view, Side side) => side switch
    {
        Side.Width => view.Width,
        Side.Height => view.Height,
        _ => Math.Sqrt(((view.Width * view.Width) + (view.Height * view.Height)) / 2),
    };

    /// <summary>
    /// A number and its unit, or null when the text is not a length this can read.
    /// </summary>
    private static Size? Measure(string raw)
    {
        var r = new SvgNumbers(raw, "size");
        if (r.TryNumber() is not { } n)
        {
            return null;
        }

        string unit = Lower(raw[r.At..]);
        if (unit == "%")
        {
            return new Size(n, true);
        }

        return Units.TryGetValue(unit, out double size) ? new Size(n * size, false) : null;
    }

    /// <summary>A length attribute, or null when it is absent or <c>auto</c>.</summary>
    private static double? Length(Element e, string name, Side side, Viewport? view)
    {
        string raw = SvgNumbers.Trimmed(e.Text(name));
        if (raw is "" or "auto")
        {
            return null;
        }

        if (Measure(raw) is not { } size)
        {
            throw new ArgumentException(
                $"pattern: the SVG has {name}=\"{raw}\" on a <{e.Name}>, which is not a size that "
                + "can be read. Write a plain number");
        }

        if (!size.Percent)
        {
            return size.Value;
        }

        if (view is not { } canvas)
        {
            throw new ArgumentException(
                $"pattern: the SVG has {name}=\"{raw}\" on a <{e.Name}>, and its <svg> has neither "
                + "a viewBox nor a width and height to take it from");
        }

        return size.Value / 100 * PercentOf(canvas, side);
    }

    /// <summary>
    /// The four numbers of a <c>viewBox</c>, or null when there is none or it has no size.
    /// </summary>
    private static double[]? ViewBox(Element e)
    {
        string raw = e.Text("viewbox");
        if (SvgNumbers.Trimmed(raw).Length == 0)
        {
            return null;
        }

        var r = new SvgNumbers(raw, "viewBox");
        r.Space();
        var box = new double[4];
        for (int k = 0; k < 4; k++)
        {
            if (k > 0)
            {
                r.Comma();
            }

            box[k] = r.Number();
        }

        r.Space();
        if (!r.Done)
        {
            throw r.Broken();
        }

        return box[2] > 0 && box[3] > 0 ? box : null;
    }

    /// <summary>
    /// What the outermost <c>&lt;svg&gt;</c> measures. Its own scale is left out: <c>y_range</c>
    /// sets the scale.
    /// </summary>
    private static Viewport? CanvasOf(Element e)
    {
        if (ViewBox(e) is { } box)
        {
            return new Viewport(box[2], box[3]);
        }

        Size? width = Measure(SvgNumbers.Trimmed(e.Text("width")));
        Size? height = Measure(SvgNumbers.Trimmed(e.Text("height")));
        return width is { Percent: false } w && height is { Percent: false } h
            ? new Viewport(w.Value, h.Value)
            : null;
    }

    // ── shapes ───────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A <c>&lt;rect&gt;</c> as the closed outline it draws. <c>rx</c>/<c>ry</c> round the corners
    /// the way the SVG spec says (a missing one copies the other; both clamp to half a side), and
    /// each rounded corner is the same elliptical arc the path reader follows, so a Figma rounded
    /// card reads as drawn rather than as a sharp box.
    /// </summary>
    private static Curve? Rect(Element e, Viewport? view)
    {
        if (view is null
            && SvgNumbers.Trimmed(e.Text("width")) == "100%"
            && SvgNumbers.Trimmed(e.Text("height")) == "100%")
        {
            // The whole canvas, whatever its size: a background, and nothing to measure.
            return null;
        }

        double x = Length(e, "x", Side.Width, view) ?? 0;
        double y = Length(e, "y", Side.Height, view) ?? 0;
        double w = Length(e, "width", Side.Width, view) ?? 0;
        double h = Length(e, "height", Side.Height, view) ?? 0;
        if (w <= 0 || h <= 0)
        {
            return null;
        }

        double? givenRx = Length(e, "rx", Side.Width, view);
        double? givenRy = Length(e, "ry", Side.Height, view);
        double rx = givenRx ?? givenRy ?? 0;
        double ry = givenRy ?? rx;
        rx = Math.Min(Math.Max(rx, 0), w / 2);
        ry = Math.Min(Math.Max(ry, 0), h / 2);
        var corners = new List<double[]>
        {
            new[] { x, y },
            new[] { x + w, y },
            new[] { x + w, y + h },
            new[] { x, y + h },
            new[] { x, y },
        };
        if (rx == 0 || ry == 0)
        {
            return new Curve(corners, true, corners);
        }

        var output = new List<double[]> { new[] { x + rx, y } };
        output.Add(new[] { x + w - rx, y });
        ArcInto(output, rx, ry, new[] { x + w, y + ry });
        output.Add(new[] { x + w, y + h - ry });
        ArcInto(output, rx, ry, new[] { x + w - rx, y + h });
        output.Add(new[] { x + rx, y + h });
        ArcInto(output, rx, ry, new[] { x, y + h - ry });
        output.Add(new[] { x, y + ry });
        ArcInto(output, rx, ry, new[] { x + rx, y });
        return new Curve(output, true, corners);
    }

    private static void ArcInto(List<double[]> output, double rx, double ry, double[] to) =>
        output.AddRange(SvgPath.Arc(output[^1], rx, ry, 0, false, true, to));

    /// <summary>
    /// A <c>&lt;circle&gt;</c>/<c>&lt;ellipse&gt;</c> as a closed curve: two half-turns of the same
    /// endpoint-parametrized arc the path reader uses.
    /// </summary>
    private static Curve? Ellipse(Element e, Viewport? view)
    {
        double cx = Length(e, "cx", Side.Width, view) ?? 0;
        double cy = Length(e, "cy", Side.Height, view) ?? 0;
        double? givenRx;
        double? givenRy;
        if (e.Name == "circle")
        {
            givenRx = givenRy = Length(e, "r", Side.Both, view);
        }
        else
        {
            givenRx = Length(e, "rx", Side.Width, view);
            givenRy = Length(e, "ry", Side.Height, view);
        }

        double rx = givenRx ?? givenRy ?? 0;
        double ry = givenRy ?? rx;
        if (rx <= 0 || ry <= 0)
        {
            return null;
        }

        double[] west = { cx - rx, cy };
        double[] east = { cx + rx, cy };
        var output = new List<double[]> { west };
        output.AddRange(SvgPath.Arc(west, rx, ry, 0, false, true, east));
        output.AddRange(SvgPath.Arc(east, rx, ry, 0, false, true, west));
        return new Curve(output, true);
    }

    /// <summary><c>points="x,y x,y"</c> of a polyline or a polygon, as pairs.</summary>
    private static List<double[]> ReadPoints(string raw)
    {
        var r = new SvgNumbers(raw, "list of points");
        var output = new List<double[]>();
        r.Space();
        while (!r.Done)
        {
            double x = r.Number();
            r.Comma();
            output.Add(new[] { x, r.Number() });
            if (r.Comma() && r.Done)
            {
                throw r.Broken();
            }
        }

        return output;
    }

    /// <summary>The curves of one shape, in its own units.</summary>
    private static IEnumerable<Curve> CurvesOf(Element e, Viewport? view)
    {
        switch (e.Name)
        {
            case "path":
            {
                string d = e.Text("d");
                return SvgNumbers.Trimmed(d) == "none"
                    ? Array.Empty<Curve>()
                    : SvgPath.FlattenPath(d).Select(points => new Curve(points, false));
            }

            case "polyline":
                return new[] { new Curve(ReadPoints(e.Text("points")), false) };

            case "polygon":
            {
                List<double[]> points = ReadPoints(e.Text("points"));
                if (points.Count > 0)
                {
                    points.Add(points[0]);
                }

                return new[] { new Curve(points, false) };
            }

            case "line":
            {
                double x1 = Length(e, "x1", Side.Width, view) ?? 0;
                double y1 = Length(e, "y1", Side.Height, view) ?? 0;
                double x2 = Length(e, "x2", Side.Width, view) ?? 0;
                double y2 = Length(e, "y2", Side.Height, view) ?? 0;
                return new[] { new Curve(new[] { new[] { x1, y1 }, new[] { x2, y2 } }, false) };
            }

            default:
            {
                Curve? curve = e.Name == "rect" ? Rect(e, view) : Ellipse(e, view);
                return curve is null ? Array.Empty<Curve>() : new[] { curve };
            }
        }
    }

    // ── drawing ──────────────────────────────────────────────────────────────────────────────

    private static List<double[]> Placed(Matrix m, IReadOnlyList<double[]> points) =>
        points.Select(p => SvgPath.Apply(m, p)).ToList();

    private bool IsDrawn(Element e) =>
        _prefixes.Contains(e.Prefix) && Property(e, "display") != "none";

    private void Draw(Element e, Matrix outer, Viewport? view, bool shown)
    {
        if (!IsDrawn(e))
        {
            return;
        }

        string visibility = Property(e, "visibility");
        bool seen = visibility == "visible" || (shown && visibility is not ("hidden" or "collapse"));
        Matrix m = SvgPath.Multiply(outer, SvgPath.ParseTransform(e.Text("transform")));
        switch (e.Name)
        {
            case "g" or "a":
                foreach (Element child in e.Children)
                {
                    Draw(child, m, view, seen);
                }

                break;

            case "svg":
                DrawSvg(e, m, view, seen, null);
                break;

            case "switch":
            {
                // One of its children is drawn: the first that asks for no extension.
                Element? first =
                    e.Children.Find(c => !c.Attributes.ContainsKey("requiredextensions"));
                if (first is not null)
                {
                    Draw(first, m, view, seen);
                }

                break;
            }

            case "use":
                DrawUse(e, m, view, seen);
                break;

            default:
                if (!seen || !Leaves.Contains(e.Name))
                {
                    return;
                }

                foreach (Curve curve in CurvesOf(e, view))
                {
                    if (curve.Points.Count >= 2)
                    {
                        _found.Add(new Curve(
                            Placed(m, curve.Points),
                            curve.Primitive,
                            curve.Corners is null ? null : Placed(m, curve.Corners)));
                    }
                }

                break;
        }
    }

    private void DrawUse(Element e, Matrix m, Viewport? view, bool seen)
    {
        string href = SvgNumbers.Trimmed(
            e.Attributes.TryGetValue("href", out string? plain) ? plain : e.Text("xlink:href"));
        if (!href.StartsWith('#')
            || !_ids.TryGetValue(href[1..], out Element? target)
            || _using.Contains(target))
        {
            return;
        }

        double x = Length(e, "x", Side.Width, view) ?? 0;
        double y = Length(e, "y", Side.Height, view) ?? 0;
        Matrix at = SvgPath.Multiply(m, new Matrix(1, 0, 0, 1, x, y));
        _using.Add(target);
        if (target.Name is "symbol" or "svg")
        {
            if (IsDrawn(target))
            {
                Matrix own = SvgPath.ParseTransform(target.Text("transform"));
                DrawSvg(target, SvgPath.Multiply(at, own), view, seen, e);
            }
        }
        else
        {
            Draw(target, at, view, seen);
        }

        _using.RemoveAt(_using.Count - 1);
    }

    /// <summary>
    /// What an <c>&lt;svg&gt;</c> or a drawn <c>&lt;symbol&gt;</c> holds; <paramref name="use"/> is
    /// the element that draws it.
    /// </summary>
    private void DrawSvg(Element e, Matrix m, Viewport? view, bool shown, Element? use)
    {
        Viewport? own;
        if (use is null && _root.Children.Contains(e))
        {
            own = CanvasOf(e);
        }
        else
        {
            if (e.Name == "svg")
            {
                double x = Length(e, "x", Side.Width, view) ?? 0;
                double y = Length(e, "y", Side.Height, view) ?? 0;
                m = SvgPath.Multiply(m, new Matrix(1, 0, 0, 1, x, y));
            }

            double? Place(string name, Side side) =>
                (use is null ? null : Length(use, name, side, view)) ?? Length(e, name, side, view);

            double? width = Place("width", Side.Width) ?? view?.Width;
            double? height = Place("height", Side.Height) ?? view?.Height;
            if (ViewBox(e) is { } box)
            {
                m = SvgPath.Multiply(m, Fit(e, box, width ?? box[2], height ?? box[3]));
                own = new Viewport(box[2], box[3]);
            }
            else
            {
                own = width is { } w && height is { } h ? new Viewport(w, h) : null;
            }
        }

        foreach (Element child in e.Children)
        {
            Draw(child, m, own, shown);
        }
    }

    /// <summary>A <c>viewBox</c> fitted into the place its element is given.</summary>
    private static Matrix Fit(Element e, double[] box, double width, double height)
    {
        string how = Lower(e.Text("preserveaspectratio"));
        double sx = width / box[2];
        double sy = height / box[3];
        if (!how.Contains("none", StringComparison.Ordinal))
        {
            sx = how.Contains("slice", StringComparison.Ordinal) ? Math.Max(sx, sy) : Math.Min(sx, sy);
            sy = sx;
        }

        double Align(string low, string high) =>
            how.Contains(low, StringComparison.Ordinal) ? 0
            : how.Contains(high, StringComparison.Ordinal) ? 1
            : 0.5;

        double tx = ((width - (sx * box[2])) * Align("xmin", "xmax")) - (sx * box[0]);
        double ty = ((height - (sy * box[3])) * Align("ymin", "ymax")) - (sy * box[1]);
        return new Matrix(sx, 0, 0, sy, tx, ty);
    }

    /// <summary>One curve found in the document, already in user space.</summary>
    /// <param name="Points">Its points.</param>
    /// <param name="Primitive">
    /// A shape PRIMITIVE — <c>&lt;rect&gt;</c>, <c>&lt;circle&gt;</c>, <c>&lt;ellipse&gt;</c> —
    /// rather than a drawn curve. In a chart export these are frames, backgrounds and dots.
    /// </param>
    /// <param name="Corners">
    /// The four corners of a <c>&lt;rect&gt;</c>, however round it draws them.
    /// </param>
    internal sealed record Curve(
        IReadOnlyList<double[]> Points, bool Primitive, IReadOnlyList<double[]>? Corners = null);

    /// <summary>What a length in <c>%</c> is measured against.</summary>
    private readonly record struct Viewport(double Width, double Height);

    /// <summary>A number, and whether it is a share in <c>%</c>.</summary>
    private readonly record struct Size(double Value, bool Percent);

    /// <summary>An element: its name without the prefix, in lower case, and what it holds.</summary>
    private sealed class Element
    {
        public Element(string name, string prefix)
        {
            Name = name;
            Prefix = prefix;
        }

        public string Name { get; }

        public string Prefix { get; }

        public Dictionary<string, string> Attributes { get; } = new(StringComparer.Ordinal);

        public List<Element> Children { get; } = new();

        /// <summary>The attribute's text, or an empty one.</summary>
        public string Text(string attribute) =>
            Attributes.TryGetValue(attribute, out string? value) ? value : string.Empty;
    }
}
