using Tdcv2.Expr;
using Tdcv2.Generators;
using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// Which <c>if=</c> branches are a single value's rows — the subset a <c>&lt;switch&gt;</c> case
/// keyed on one value, or <c>parent="G.Male"</c>, names.
/// </summary>
/// <remarks>
/// Such a branch can be numbered a row at a time, by the row's rank in the subject's deck, so a
/// share inside it is exact on every engine and still streams. Every other branch's rows are an
/// intersection or a union the streaming engines cannot number; a share there is counted in row
/// order by the in-memory engine, and the router sends the config to it.
/// <para>
/// The in-memory engine, the streaming engine and the router all ask this one class, so they
/// cannot disagree about which branch is which.
/// </para>
/// </remarks>
internal static class IfBranchKey
{
    /// <summary>The column a branch tests and the one value of it whose rows the branch takes.</summary>
    internal sealed record Key(string On, string Value);

    /// <summary>
    /// The value branch <paramref name="k"/> is keyed on, or <c>null</c> when its rows are not one
    /// value's rows.
    /// </summary>
    /// <remarks>
    /// Branch <paramref name="k"/> and every branch before it must each test ONE column — the same
    /// one for all of them — against literals and bare words only: <c>G == 'Male'</c>,
    /// <c>G === Male</c>, <c>G.Male</c>, <c>G != 'Female'</c>. No function call, no second column.
    /// That column must be a list whose values <paramref name="valuesOf"/> knows. The branch then
    /// takes the values for which no earlier condition holds and its own does; those are found by
    /// asking the conditions themselves, so every operator keeps its meaning (<c>'1' == '01'</c> is
    /// true). Exactly one value, listed once, makes the branch rankable.
    /// <para>
    /// <paramref name="isColumn"/> says which names are columns rather than bare words. Callers
    /// pass the columns declared before this one, as the in-memory engine sees them when it
    /// evaluates the conditions.
    /// </para>
    /// </remarks>
    internal static Key? Of(
        IReadOnlyList<Branch> branches,
        int k,
        Func<string, IReadOnlyList<string>?> valuesOf,
        Func<string, bool> isColumn)
    {
        // A built-in (`_count`, `_first` …) changes from row to row like any column.
        bool ColumnLike(string name) => name.StartsWith('_') || isColumn(name);
        string? on = null;
        for (int j = 0; j <= k; j++)
        {
            string? subject = ConditionSubject(j < branches.Count ? branches[j].IfExpr : null, ColumnLike);
            if (subject is null || (on is not null && subject != on))
            {
                return null;
            }

            on = subject;
        }

        // A compound's field (`P.g`) is not a parent the streaming engine can rank by,
        // while the in-memory engine keeps a layout for it: ranking it here would make
        // the two engines deal the branch differently. It stays a whole-run branch.
        if (on is null || on.Contains('.'))
        {
            return null;
        }

        IReadOnlyList<string>? values = valuesOf(on);
        if (values is null)
        {
            return null;
        }

        var taken = new HashSet<string>(StringComparer.Ordinal);
        var scope = new OneColumnScope(on);
        foreach (string value in values)
        {
            scope.Bound = value;
            int winner = -1;
            try
            {
                for (int j = 0; j <= k && winner < 0; j++)
                {
                    if (Evaluate.AsCondition(branches[j].IfExpr ?? "", scope))
                    {
                        winner = j;
                    }
                }
            }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException or ArithmeticException or InvalidOperationException)
            {
                // A condition that fails on a value (`G % 0 == 1`) fails on the rows too,
                // where the error is reported; here it only means "not one value's rows".
                return null;
            }

            if (winner == k)
            {
                taken.Add(value);
            }
        }

        if (taken.Count != 1)
        {
            return null;
        }

        string key = taken.First();
        // A value listed twice is two sub-populations, each ranked from zero.
        return IndexOf(values, key) != LastIndexOf(values, key) ? null : new Key(on, key);
    }

    /// <summary>
    /// Does this branch's generator declare a share — a quota whose denominator has to be the
    /// branch's own rows? <c>percent=</c>, or a weighted choice in an advanced_regex.
    /// </summary>
    internal static bool GenCarriesShare(Gen gen) => GenCarriesPercent(gen) || GenHasWeightedChoice(gen);

    /// <summary>
    /// <c>percent=</c> on the generator — the share the streaming engines refuse over a subset they
    /// cannot number.
    /// </summary>
    internal static bool GenCarriesPercent(Gen gen) => !string.IsNullOrWhiteSpace(gen.Attr("percent"));

    /// <summary>A weighted choice <c>(?%{…})</c> in an advanced_regex.</summary>
    internal static bool GenHasWeightedChoice(Gen gen) =>
        gen.Type == "advanced_regex" && AdvancedRegexGen.HasWeightedChoice(gen.Attr("value") ?? "");

    /// <summary>
    /// The one column a condition reads, or <c>null</c> when it reads none, several, or calls a
    /// function.
    /// </summary>
    private static string? ConditionSubject(string? cond, Func<string, bool> isColumn)
    {
        if (cond is null)
        {
            return null;
        }

        Expr.Expr? node;
        try
        {
            node = Expr.Expr.ParseForNames(cond);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
        {
            return null;
        }

        var columns = new HashSet<string>(StringComparer.Ordinal);
        if (node is null || !CollectColumns(node, isColumn, columns) || columns.Count != 1)
        {
            return null;
        }

        return columns.First();
    }

    /// <summary>
    /// Add every column <paramref name="node"/> reads to <paramref name="found"/>. False for
    /// anything but literals, names, dotted names and operators — a function call, a list, a
    /// ternary.
    /// </summary>
    /// <remarks>
    /// A dotted name is a column of its own when one is declared by that name (a compound's field);
    /// otherwise it is <c>Base.Value</c>, which reads <c>Base</c>.
    /// </remarks>
    private static bool CollectColumns(Expr.Expr node, Func<string, bool> isColumn, HashSet<string> found)
    {
        switch (node)
        {
            case Expr.Expr.Num:
            case Expr.Expr.Int:
            case Expr.Expr.Str:
            case Expr.Expr.Bool:
            case Expr.Expr.Null:
                return true;
            case Expr.Expr.Name name:
                if (isColumn(name.Value))
                {
                    found.Add(name.Value);
                }

                return true;
            case Expr.Expr.Member member:
            {
                string dotted = member.Dotted;
                int dot = dotted.IndexOf('.');
                string baseName = dot < 0 ? "" : dotted[..dot];
                if (isColumn(dotted))
                {
                    found.Add(dotted);
                }
                else if (isColumn(baseName))
                {
                    found.Add(baseName);
                }

                return true;
            }

            case Expr.Expr.Binary binary:
                return CollectColumns(binary.Left, isColumn, found)
                    && CollectColumns(binary.Right, isColumn, found);
            case Expr.Expr.Unary unary:
                return CollectColumns(unary.Operand, isColumn, found);
            default:
                return false;
        }
    }

    private static int IndexOf(IReadOnlyList<string> values, string value)
    {
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] == value)
            {
                return i;
            }
        }

        return -1;
    }

    private static int LastIndexOf(IReadOnlyList<string> values, string value)
    {
        for (int i = values.Count - 1; i >= 0; i--)
        {
            if (values[i] == value)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>A scope that knows ONE column, bound to one of its values; every other name is a bare word.</summary>
    private sealed class OneColumnScope : Evaluate.IScope
    {
        private readonly string _column;

        internal OneColumnScope(string column) => _column = column;

        internal string Bound { get; set; } = "";

        public bool Has(string name) => name == _column;

        public string Value(string name) => name == _column ? Bound : "";
    }
}
