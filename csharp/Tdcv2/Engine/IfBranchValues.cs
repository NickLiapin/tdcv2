using Tdcv2.Expr;
using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// Which <c>if=</c> branches are decided by the values of one list.
/// </summary>
/// <remarks>
/// <c>&lt;gen if="G == 'Male'"&gt;</c> takes the rows a <c>&lt;case is="Male"&gt;</c> would, and
/// <c>if="G != 'a'"</c> the rows of <c>is="b|c"</c>. Such a branch's rows are counted from the
/// subject's deck, one window at a time, which is what lets a run split over <c>--jobs</c> start in
/// the middle. Every other branch — a condition on two columns, on a number, a function call — has
/// its rows counted from the first one. Both give the same numbers; only the cost differs.
/// </remarks>
internal static class IfBranchValues
{
    /// <summary>The column that decides a branch, and the values of it whose rows the branch takes.</summary>
    internal sealed record Taken(string On, IReadOnlySet<string> Values);

    /// <summary>
    /// The values branch <paramref name="k"/> takes, or <c>null</c> when no single list decides it.
    /// </summary>
    /// <remarks>
    /// Branch <paramref name="k"/> and every branch before it must each test ONE column — the same
    /// one for all of them — against literals and bare words only: <c>G == 'Male'</c>,
    /// <c>G === Male</c>, <c>G.Male</c>, <c>G != 'Female'</c>. No function call, no second column.
    /// A branch with no <c>if=</c> tests nothing and takes what the ones before it left. The column
    /// must be a list whose values <paramref name="valuesOf"/> knows. The branch then takes the
    /// values for which no earlier condition holds and its own does; those are found by asking the
    /// conditions themselves, so every operator keeps its meaning (<c>'1' == '01'</c> is true).
    /// <para>
    /// <paramref name="isColumn"/> says which names are columns rather than bare words: the columns
    /// declared before this one.
    /// </para>
    /// </remarks>
    internal static Taken? Of(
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
            if (branches[j].IfExpr is null)
            {
                continue;
            }

            string? subject = ConditionSubject(branches[j].IfExpr, ColumnLike);
            if (subject is null || (on is not null && subject != on))
            {
                return null;
            }

            on = subject;
        }

        if (on is null)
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
        foreach (string value in values.Distinct(StringComparer.Ordinal))
        {
            scope.Bound = value;
            int winner = -1;
            try
            {
                for (int j = 0; j <= k && winner < 0; j++)
                {
                    if (branches[j].IfExpr is not { } cond || Evaluate.AsCondition(cond, scope))
                    {
                        winner = j;
                    }
                }
            }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException or ArithmeticException or InvalidOperationException)
            {
                // A condition that fails on a value (`G % 0 == 1`) fails on the rows too,
                // where the error is reported.
                return null;
            }

            if (winner == k)
            {
                taken.Add(value);
            }
        }

        return new Taken(on, taken);
    }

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
            {
                Expr.Chain chain = Expr.Chain.Of(binary);
                return CollectColumns(chain.First, isColumn, found)
                    && chain.Operators.All(next => CollectColumns(next.Right, isColumn, found));
            }

            case Expr.Expr.Unary unary:
                return CollectColumns(unary.Operand, isColumn, found);
            default:
                return false;
        }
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
