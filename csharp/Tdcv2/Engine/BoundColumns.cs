using System.Text.RegularExpressions;
using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Stats;

namespace Tdcv2.Engine;

/// <summary>What a cell, or every cell of a group, answers to.</summary>
/// <param name="Columns">Columns, by their value on the row.</param>
/// <param name="Conditions">Conditions of <c>missing_when=</c>, by their truth on the row.</param>
/// <param name="Tested">The columns those conditions read.</param>
/// <param name="Own">The cell belongs to its row, whatever stands beside it.</param>
internal sealed record RowTies(
    IReadOnlyList<string> Columns, IReadOnlyList<string> Conditions,
    IReadOnlyList<string> Tested, bool Own)
{
    /// <summary>Everything the ties of several cells name, each once.</summary>
    internal static RowTies Merged(IReadOnlyCollection<RowTies> ties) => new(
        Once(ties.SelectMany(tie => tie.Columns)),
        Once(ties.SelectMany(tie => tie.Conditions)),
        Once(ties.SelectMany(tie => tie.Tested)),
        ties.Any(tie => tie.Own));

    internal static List<string> Once(IEnumerable<string> names) =>
        names.Distinct(StringComparer.Ordinal).ToList();
}

/// <summary>
/// What a cell answers to on its row: move the cell to another row and it no longer fits there.
/// </summary>
/// <remarks>
/// <para>
/// <c>uniq</c> makes its records unique by trading values between rows. A <c>&lt;switch&gt;</c>
/// answers the subject of its own row, so it may only trade with rows of the same subject — and so
/// does a <c>&lt;switch&gt;</c> nested in a <c>&lt;case&gt;</c>, a <c>&lt;data&gt;</c> there that
/// prints a column, and every generator that reads one: <c>person.${{Gender}}.firstName</c> moved
/// to another row is a man's name beside <c>female</c>, and a number drawn around
/// <c>mean="Base"</c> is drawn around the Base of a row it no longer stands on.
/// </para>
/// <para>
/// Two things are not answered by the value of a column. THE ROW ITSELF: a cell of a <c>row=</c>
/// link is one cell of a line, a walked list and a time series are a course down the file, and a
/// counter counts the rows. Such a column answers to itself: it never changes place, and the columns
/// beside it do the moving. And A <c>missing_when=</c>: all that matters is whether the condition
/// holds, so the rows where it does may trade, whatever the columns it reads say. By their values,
/// <c>Id % 2 == 0</c> left every row with nobody to trade with, and a run that has a solution
/// stopped.
/// </para>
/// <para>
/// A <c>parent=</c> and an <c>if=</c> leave a cell blank on its row, and a blank never moves
/// (<see cref="GroupTies.Keys"/>). Here they only name the fellow member that decided it: that
/// member may not leave the rows where the answer is the same.
/// </para>
/// </remarks>
internal static class BoundColumns
{
    /// <summary>What a scalar column answers to, in all the places its value can come from.</summary>
    /// <param name="moves">Names the columns the same <c>uniq</c> rearranges.</param>
    internal static RowTies Of(
        SequenceSpec? spec, string? inject, Func<string, bool> isColumn, Func<string, bool> moves)
    {
        var ties = new List<RowTies>();
        void Read(IEnumerable<string> names) =>
            ties.Add(new RowTies(
                names.Where(isColumn).ToList(), Array.Empty<string>(), Array.Empty<string>(), false));

        void InGen(Gen? gen)
        {
            if (gen is not null)
            {
                ties.Add(OfGen(gen, isColumn, moves));
            }
        }

        void InMix(Mix? mix)
        {
            // The flag says which case the row took, so the case stays beside it.
            Read(new[] { (mix?.Flag ?? "").Trimmed() });
            foreach (Case body in mix?.Cases ?? Array.Empty<Case>())
            {
                InCase(body);
            }
        }

        void InSwitch(Switch? sw)
        {
            if (sw is null)
            {
                return;
            }

            Read(new[] { sw.On });
            foreach (SwitchEntry entry in sw.Entries)
            {
                InCase(entry.Value);
            }

            InCase(sw.Fallback);
        }

        void InCase(Case? body)
        {
            foreach (CasePart part in body?.Parts ?? Array.Empty<CasePart>())
            {
                InGen(part.Gen);
                InMix(part.Mix);
                InSwitch(part.SwitchSpec);
                Read(Interpolate.NamesIn(part.Text ?? "", inject));
            }
        }

        // What `parent=` or `if=` asks before the cell gets a value.
        void FilledBy(string? condition)
        {
            List<string> tested = ColumnsIn(condition ?? "", isColumn).ToList();
            List<string> fellows = tested.Where(moves).ToList();
            // One name answers with the truth, as in `OfGen`; beside another it keeps its value.
            bool byValue = RowTies.Once(tested).Count > 1;
            ties.Add(new RowTies(
                byValue ? fellows : Array.Empty<string>(), Array.Empty<string>(), fellows, false));
        }

        if (spec is not null)
        {
            FilledBy(spec.Parent);
            InSwitch(spec.SwitchSpec);
            InMix(spec.Mix);
            InGen(spec.Gen);
            foreach (Item item in spec.Items ?? Array.Empty<Item>())
            {
                InGen(item.Gen);
            }

            foreach (Branch branch in spec.Branches ?? Array.Empty<Branch>())
            {
                InGen(branch.Gen);
                FilledBy(branch.IfExpr);
            }
        }

        return RowTies.Merged(ties);
    }

    /// <summary>Does this <c>missing_when=</c> ask about the very value it may blank?</summary>
    internal static bool ReadsOwnValue(string? when) =>
        when is not null && ColumnsIn(when, name => name == Imperfections.MissingValueName).Any();

    /// <summary>What one generator answers to.</summary>
    /// <param name="moves">Names the columns the same <c>uniq</c> rearranges.</param>
    internal static RowTies OfGen(Gen gen, Func<string, bool> isColumn, Func<string, bool> moves)
    {
        IEnumerable<string> columns = ReadBy(gen, isColumn);
        bool own = BelongsToItsRow(gen);
        if (Imperfections.ParseMissing(gen.Attrs) is not { Probability: > 0, When: { } when })
        {
            return new RowTies(
                columns.ToList(), Array.Empty<string>(), Array.Empty<string>(), own);
        }

        // `_value` is the cell itself, so the truth is about the pair of them, and only the same
        // values beside it keep it. A fellow column that moves too keeps the truth by its value,
        // unless it is the only thing the condition reads: then the truth goes with it.
        List<string> tested = ColumnsIn(when, isColumn).ToList();
        bool byValue = ReadsOwnValue(when);
        IEnumerable<string> held =
            byValue ? tested
            : RowTies.Once(tested).Count > 1 ? tested.Where(moves)
            : Array.Empty<string>();
        return new RowTies(
            columns.Concat(held).ToList(),
            tested.Count > 0 && !byValue ? new[] { when } : Array.Empty<string>(),
            tested,
            own);
    }

    /// <summary>The types <c>order="sequential"</c> walks.</summary>
    private static readonly string[] Walked = { "text", "file", "date" };

    /// <summary>The types that say something about the order of the rows.</summary>
    private static readonly string[] Courses = { "timeseries", "pattern", "increment", "decrement" };

    /// <summary>Is what this generator makes decided by the row it stands on?</summary>
    internal static bool BelongsToItsRow(Gen gen) =>
        (gen.Type == "file" && !Whitespace.IsBlank(gen.Attr("row")))
        || (Walked.Contains(gen.Type) && gen.Attr("order") == "sequential")
        || Courses.Contains(gen.Type);

    /// <summary>The attributes that hold an expression over the columns of the row.</summary>
    private static readonly string[] Expressions = { "expr", "filter" };

    /// <summary>The columns one generator reads on its row, and the flag that describes its value.</summary>
    private static IEnumerable<string> ReadBy(Gen gen, Func<string, bool> isColumn)
    {
        var found = new List<string>();
        if (gen.Type == "template")
        {
            found.AddRange(Interpolate.NamesIn(gen.Attr("value") ?? "", null).Where(isColumn));
        }

        IEnumerable<string> parameters = gen.Attr("distribution") is null
            ? Array.Empty<string>()
            : DistParams.ExpressionParams(gen.Attrs);
        foreach (string name in parameters.Concat(Expressions))
        {
            found.AddRange(ColumnsIn(gen.Attr(name) ?? "", isColumn));
        }

        // `plus="Term days"` names its column first, and `plus="3 days"` names none.
        if (gen.Attr("of") is { } of)
        {
            found.AddRange(ColumnsIn(of, isColumn));
            found.AddRange(ColumnsIn(gen.Attr("plus") ?? "", isColumn));
        }

        string flag = (gen.Attr("anomaly_flag") ?? "").Trimmed();
        if (isColumn(flag))
        {
            found.Add(flag);
        }

        return found;
    }

    private static readonly Regex Quoted = new("\"[^\"]*\"|'[^']*'", RegexOptions.CultureInvariant);

    private static readonly Regex Name = new(
        @"[\p{L}_][\p{L}\p{N}_]*(?:\.[\p{L}_][\p{L}\p{N}_]*)*", RegexOptions.CultureInvariant);

    /// <summary>
    /// The columns an expression names: <c>Doctor.dept</c> is one, and <c>Gender.Male</c> asks about
    /// <c>Gender</c>.
    /// </summary>
    private static IEnumerable<string> ColumnsIn(string expression, Func<string, bool> isColumn)
    {
        foreach (Match match in Name.Matches(Quoted.Replace(expression, " ")))
        {
            string name = match.Value;
            while (!isColumn(name) && name.Contains('.', StringComparison.Ordinal))
            {
                name = name[..name.LastIndexOf('.')];
            }

            if (isColumn(name))
            {
                yield return name;
            }
        }
    }
}
