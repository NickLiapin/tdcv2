using System.Text.RegularExpressions;
using Tdcv2.Format;
using Tdcv2.Model;
using Tdcv2.Stats;

namespace Tdcv2.Engine;

/// <summary>
/// The columns a cell answers to: move the cell to another row and it no longer fits there.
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
/// The conditions of <c>if=</c> are not here: a branch tests its row, and a group takes only the
/// rows where the branch gave a value.
/// </para>
/// </remarks>
internal static class BoundColumns
{
    /// <summary>The names, in the order the spec reads them, without repeats.</summary>
    internal static IReadOnlyList<string> Of(
        SequenceSpec? spec, string? inject, Func<string, bool> isColumn)
    {
        var found = new List<string>();
        void Add(string name)
        {
            if (isColumn(name) && !found.Contains(name, StringComparer.Ordinal))
            {
                found.Add(name);
            }
        }

        void InGen(Gen? gen)
        {
            foreach (string name in gen is null ? Array.Empty<string>() : ReadBy(gen, isColumn))
            {
                Add(name);
            }
        }

        void InMix(Mix? mix)
        {
            // The flag says which case the row took, so the case stays beside it.
            Add((mix?.Flag ?? "").Trim());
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

            Add(sw.On);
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
                foreach (string name in Interpolate.NamesIn(part.Text ?? "", inject))
                {
                    Add(name);
                }
            }
        }

        if (spec is not null)
        {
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
            }
        }

        return found;
    }

    /// <summary>The attributes that hold an expression over the columns of the row.</summary>
    private static readonly string[] Expressions = { "expr", "filter", "missing_when" };

    /// <summary>The columns one generator reads on its row, and the flag that describes its value.</summary>
    internal static IReadOnlyList<string> ReadBy(Gen gen, Func<string, bool> isColumn)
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

        string flag = (gen.Attr("anomaly_flag") ?? "").Trim();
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
