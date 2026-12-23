using Tdcv2.Errors;

namespace Tdcv2.Validation;

/// <summary>
/// A pool named where a column belongs.
/// </summary>
/// <remarks>
/// <para><c>&lt;pool name="Doctors" count="30"&gt;</c> is a table the rows draw from. No row has a
/// <c>Doctors</c>, so an expression that names it reads the word: <c>count(Doctors)</c> and
/// <c>count(Doctors.age)</c> were one on every row, and the condition around them always true or
/// always false. A pool with a lifetime is different — its fields are columns of the row — and
/// answers through <see cref="ExprReads.Settled"/>.</para>
/// <para>Only where a word cannot be meant: a dotted name, or the subject of a function that reads
/// a list. <c>Role == Doctors</c> may well be about the word.</para>
/// </remarks>
internal static class PoolReads
{
    /// <summary>The functions whose first argument is a list.</summary>
    private static readonly HashSet<string> ListReadingFunctions = new(StringComparer.Ordinal)
    {
        "at", "count", "join", "mean", "median", "stddev", "sum",
    };

    /// <summary>These range over a list given alone, and over loose values otherwise.</summary>
    private static readonly HashSet<string> ListOrValuesFunctions = new(StringComparer.Ordinal)
    {
        "max", "min",
    };

    /// <summary>The argument a function reads as a list, or null when it reads none.</summary>
    internal static Expr.Expr? ListSubject(Expr.Expr.Call call)
    {
        bool reads = ListReadingFunctions.Contains(call.Callee)
            || (ListOrValuesFunctions.Contains(call.Callee) && call.Args.Count == 1);
        return reads ? call.Args.FirstOrDefault() : null;
    }

    /// <summary>TDC215 for such a name, in the words a condition has for any name nobody declared.</summary>
    /// <param name="read">The name, as it is written.</param>
    /// <param name="listed">Whether a function wants a list there: <c>count(Doctors)</c>.</param>
    /// <param name="tables">The pools built once for the run.</param>
    /// <param name="site">Where the complaint goes.</param>
    internal static Diagnostic? TableRead(
        ExprReads.Read read, bool listed, IEnumerable<string> tables, ExprReads.Site site) =>
        !tables.Contains(read.Root) || (read.Text == read.Root && !listed)
            ? null
            : Diagnostic.Error(
                "TDC215",
                $"\"{read.Text}\" is not a declared sequence — the condition reads it as the "
                + $"literal text \"{read.Text}\"",
                $"\"{read.Root}\" is a pool, a table the rows draw from. Draw a member in a "
                + $"<sequence> with <gen type=\"pool\" value=\"{read.Root}\"/>, and read a field of "
                + "that sequence.",
                site.Line,
                site.Column);
}
