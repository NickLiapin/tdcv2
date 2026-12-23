using System.Text.RegularExpressions;
using Tdcv2.Expr;
using Tdcv2.Generators;

namespace Tdcv2.Validation;

/// <summary>
/// What a column reads while it is being built has to be declared above it.
/// </summary>
/// <remarks>
/// <para>
/// A <c>filter=</c>, a pack address with a <c>${{Field}}</c> in it and a <c>&lt;data&gt;</c> inside
/// a <c>&lt;case&gt;</c> are all answered while their own column is built. The in-memory engine
/// builds the columns in the order they are declared, so a name declared below does not exist yet: a
/// filter found no member, an address found no pack, and a case printed the braces. The streaming
/// engines build a column when it is asked for, so the same config worked there — and two filters
/// that read each other asked for each other until the stack ran out.
/// </para>
/// <para>
/// <c>if=</c> answers this with TDC308 and <c>running</c>, <c>stat</c>, <c>formula</c> and
/// <c>of=</c> with TDC240. The three places here take TDC240's words, on every engine, before a row
/// is drawn.
/// </para>
/// </remarks>
internal static class ReadAbove
{
    /// <summary>The names readable at one place, taken while the walk stands there.</summary>
    /// <param name="Above">Declared above this place, so already built.</param>
    /// <param name="All">
    /// Every name of the pool this place is in; null at the top level, where it is the run's.
    /// </param>
    /// <param name="PoolReferences">Of those, the ones that draw a member of another pool.</param>
    internal sealed record Scope(
        IReadOnlyList<string> Above,
        IReadOnlyList<string>? All,
        IReadOnlyCollection<string>? PoolReferences)
    {
        internal IEnumerable<string> References => PoolReferences ?? Array.Empty<string>();
    }

    private static readonly Regex AddressRef = new(@"\$\{\{([^}]*)\}\}", RegexOptions.Compiled);

    /// <summary><c>Doctor.dept</c> is readable as itself, and <c>Gender.Male</c> through its column.</summary>
    private static string RootOf(string name)
    {
        int dot = name.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? name : name[..dot];
    }

    private static bool Reads(IReadOnlyList<string> names, string name) =>
        names.Contains(name, StringComparer.Ordinal)
        || names.Contains(RootOf(name), StringComparer.Ordinal);

    /// <summary>Declared somewhere, but not above: the name as it should be reported, or null.</summary>
    internal static string? DeclaredBelow(string name, Scope scope, IReadOnlyList<string> declared)
    {
        if (Checks.IsRowBuiltin(RootOf(name)) || Reads(scope.Above, name))
        {
            return null;
        }

        IReadOnlyList<string> all = scope.All ?? declared;
        if (!Reads(all, name))
        {
            return null;
        }

        return all.Contains(RootOf(name), StringComparer.Ordinal) ? RootOf(name) : name;
    }

    /// <summary>The columns a pack address reads, in the order it names them, without repeats.</summary>
    internal static IReadOnlyList<string> AddressColumns(string address) =>
        AddressRef.Matches(address)
            .Select(m => m.Groups[1].Value.Split('|')[0].Trim())
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>One name a <c>filter=</c> reads from the row.</summary>
    /// <param name="Name">As it is written.</param>
    /// <param name="Listed">Whether a function wants a list there: <c>count(Doctor)</c>.</param>
    internal sealed record FilterRead(string Name, bool Listed);

    /// <summary>The names <c>filter=</c> reads from the row rather than from the candidate member.</summary>
    /// <remarks>
    /// Which of them are columns is not known yet: a bare word no sequence has is text, and
    /// <c>filter="clinic == North"</c> says "northern only". So every name is put aside and only one
    /// that turns out to be declared BELOW, or to be a record read as if it were a value, is
    /// reported.
    /// </remarks>
    internal static IReadOnlyList<FilterRead> FilterReads(
        string expression, string pool, IReadOnlyList<string> poolFields)
    {
        Expr.Expr parsed;
        try
        {
            parsed = Expr.Expr.Parse(expression);
        }
        catch (ArgumentException)
        {
            return Array.Empty<FilterRead>(); // Already reported as TDC100.
        }

        var found = new List<FilterRead>();
        void Read(string name, bool listed)
        {
            string root = RootOf(name);
            if (root == pool || poolFields.Contains(root) || poolFields.Contains(name))
            {
                return;
            }

            int seen = found.FindIndex(read => read.Name == name);
            if (seen < 0)
            {
                found.Add(new FilterRead(name, listed));
            }
            else if (listed)
            {
                found[seen] = new FilterRead(name, listed);
            }
        }

        void Walk(Expr.Expr node, bool listed = false)
        {
            switch (node)
            {
                case Expr.Expr.Name n:
                    Read(n.Value, listed);
                    break;
                case Expr.Expr.Member m:
                    Read(m.Dotted, listed);
                    break;
                case Expr.Expr.Unary u:
                    Walk(u.Operand);
                    break;
                case Expr.Expr.Binary b:
                    Walk(b.Left);
                    Walk(b.Right);
                    break;
                case Expr.Expr.Conditional c:
                    Walk(c.Test);
                    Walk(c.Consequent);
                    Walk(c.Alternate);
                    break;
                case Expr.Expr.Call c:
                    // The name of a function being called is not a column.
                    Expr.Expr? subject = PoolReads.ListSubject(c);
                    foreach (Expr.Expr arg in c.Args)
                    {
                        Walk(arg, ReferenceEquals(arg, subject));
                    }

                    break;
                case Expr.Expr.Arr a:
                    foreach (Expr.Expr item in a.Items)
                    {
                        Walk(item);
                    }

                    break;
                case Expr.Expr.Computed c:
                    Walk(c.Object);
                    break;
                default:
                    break;
            }
        }

        Walk(parsed);
        return found;
    }
}
