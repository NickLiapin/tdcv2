using Tdcv2.Format;
using System.Globalization;
using Tdcv2.Date;
using Tdcv2.Engine;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Parser;

namespace Tdcv2.Validation;

/// <summary>More rows than there are values, where nothing may come twice.</summary>
/// <remarks>
/// Two constructs promise that and can be counted before the run: a list walked with
/// <c>cycle="false"</c>, and a <c>&lt;uniq&gt;</c> group. A <c>count</c> past what they hold stopped
/// the run — after three rows of two hundred thousand, or before the first — from a config
/// <c>check</c> had called valid. Both are asked here with the engine's own arithmetic, and only
/// where the answer is certain: a file, a pack or a branch taken on some rows is left to the run.
/// </remarks>
public sealed partial class Validator
{
    /// <summary>
    /// TDC340: <c>order="sequential" cycle="false"</c> over fewer values than the column has rows.
    /// </summary>
    private void CheckWalkIsLongEnough(TDCParser.OpenCloseElementContext sequence)
    {
        // A parent or a condition gives the column some of the rows, and which ones is the run's
        // to say.
        if (Attributes(sequence.attr()).ContainsKey("parent"))
        {
            return;
        }

        List<GenNode> gens = SequenceGens(sequence).ToList();
        if (gens.Any(g => Attributes(g.Attrs).ContainsKey("if")))
        {
            return;
        }

        // The run's rows, or the members of the pool the sequence stands in.
        bool member = poolMemberNodes.Contains(sequence);
        long count = member ? _poolMemberSize.GetValueOrDefault(sequence) : _rows;
        foreach (GenNode gen in gens)
        {
            IReadOnlyDictionary<string, string> attrs = Attributes(gen.Attrs);
            if (attrs.GetValueOrDefault("order") != "sequential"
                || attrs.GetValueOrDefault("cycle") != "false"
                || WalkLength(attrs) is not { } values
                || PerRow(attrs) is not { } each
                || values >= count * each)
            {
                continue;
            }

            long whole = values / each;
            (int line, int column) = At(gen.Attrs, "cycle", gen.Line, gen.Column);
            string list = attrs.GetValueOrDefault("type") == "date" ? "range" : "list";
            Error(
                "TDC340",
                $"cycle=\"false\" ends the walk after {values} {(values == 1 ? "value" : "values")}, "
                + $"so {(member ? "member" : "row")} {whole + 1} of {count} has none",
                $"Ask for {whole} with count=, lengthen the {list}, or drop cycle=\"false\" and the "
                + "walk starts again from the first value.",
                line, column);
        }
    }

    /// <summary>The number of values the walk holds, or null where only the run can tell.</summary>
    private long? WalkLength(IReadOnlyDictionary<string, string> attrs)
    {
        string? type = attrs.GetValueOrDefault("type");
        if (type == "text")
        {
            string list = attrs.GetValueOrDefault("value") ?? "";
            return Whitespace.IsBlank(list) ? null : list.Split(',').Length;
        }

        if (type != "date")
        {
            return null;
        }

        try
        {
            return DateGen.DateAxis(
                attrs, _locale, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Size;
        }
        catch (Exception)
        {
            return null; // a range that does not read is another check's to report
        }
    }

    /// <summary>Values one row takes: <c>repeat=</c>, or one. Null when it is not one number.</summary>
    private static int? PerRow(IReadOnlyDictionary<string, string> attrs)
    {
        try
        {
            Repeat.Spec? repeat = Repeat.Parse(attrs);
            if (repeat is not { } spec)
            {
                return 1;
            }

            return spec.Min == spec.Max && spec.Min > 0 ? spec.Min : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// TDC341: a <c>&lt;uniq&gt;</c> group whose members cannot make <c>count</c> different rows
    /// between them.
    /// </summary>
    private void CheckUniqGroupsFit(
        TDCParser.DocumentContext document, TDCParser.OpenCloseElementContext env)
    {
        List<TDCParser.OpenCloseElementContext> groups = env.content().element()
            .Select(child => child.openCloseElement())
            .Where(open => open is not null && open.name.Text == "uniq")
            .ToList();
        if (groups.Count == 0)
        {
            return;
        }

        Config config = ConfigBuilder.Build(document);
        foreach (TDCParser.OpenCloseElementContext group in groups)
        {
            List<string> members = group.content().element()
                .Select(child => child.openCloseElement())
                .Where(open => open is not null && open.name.Text is "sequence" or "mix" or "switch")
                .Select(open => Attributes(open.attr()).GetValueOrDefault("name") ?? "")
                .Where(name => name.Length > 0)
                .ToList();
            if (MemoryEngine.UniqGroupShortfall(config, members, _rows) is { } message)
            {
                Error("TDC341", message, "", Line(group), Column(group));
            }
        }
    }
}
