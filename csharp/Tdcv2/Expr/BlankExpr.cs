namespace Tdcv2.Expr;

/// <summary>
/// Can an expression leave its cell empty on some row? Asked by a typed output, before the first
/// row, about a <c>formula</c> and about a distribution parameter.
/// </summary>
/// <remarks>
/// Two ways lead there. A column the expression reads is empty on the row: the answer is then
/// empty too, whatever the rest says — unless <c>is_empty()</c> asked first, as
/// <c>is_empty(Age) ? 0 : Age</c> does. Or the answer is itself an empty text:
/// <c>Age &gt; 65 ? 'senior' : ''</c>, and <c>at</c> and <c>join</c>, which answer so past the end
/// of a list.
/// </remarks>
internal static class BlankExpr
{
    /// <param name="Blank">Can the column of this name be empty? A word that is no column cannot.</param>
    /// <param name="List">
    /// Does the column hold a list? The list functions read its elements, not its text.
    /// </param>
    internal sealed record Columns(Func<string, bool> Blank, Func<string, bool> List);

    /// <summary>Can a column that <paramref name="source"/> reads be empty on some row?</summary>
    internal static bool ReadsBlank(string source, Columns columns) =>
        Reads(Expr.Parse(source), columns);

    /// <summary>The same, or can the answer itself be an empty text?</summary>
    internal static bool CanBeBlank(string source, Columns columns)
    {
        Expr node = Expr.Parse(source);
        return Reads(node, columns) || AnswersEmpty(node);
    }

    private static bool Reads(Expr node, Columns columns)
    {
        switch (node)
        {
            case Expr.Name n:
                return columns.Blank(n.Value);
            case Expr.Member m:
            {
                // `Gender.Male` asks whether the column Gender holds Male, so it reads Gender.
                int dot = m.Dotted.IndexOf('.');
                return columns.Blank(m.Dotted) || (dot > 0 && columns.Blank(m.Dotted[..dot]));
            }

            case Expr.Call c when Evaluate.AsksAboutCell(c):
                return false;

            // `prev(X, 700)` answers with 700 where the row before had nothing.
            case Expr.Call { Callee: "prev" } c:
                return c.Args.Skip(1).Any(arg => Reads(arg, columns));
            case Expr.Call c:
            {
                bool lists = Evaluate.TakesList(c.Callee);

                // `sum` of no elements is 0; `max` of none has no answer, and the cell stays empty.
                bool IsList(Expr arg) => lists && NameOf(arg) is { } list && columns.List(list);
                return c.Args.Any(arg => !IsList(arg) && Reads(arg, columns))
                    || (Evaluate.NeedsElement(c.Callee)
                        && c.Args.All(arg => IsList(arg) && columns.Blank(NameOf(arg)!)));
            }

            case Expr.Binary b:
                return ChainReads(Chain.Of(b), columns);
            case Expr.Unary u:
                return Reads(u.Operand, columns);
            case Expr.Conditional t:
            {
                var seen = new List<string>();
                Expr rest = t;
                for (; rest is Expr.Conditional arm; rest = arm.Alternate)
                {
                    List<string> here = Joined(seen, FilledWhen(arm.Test, true));
                    if (Reads(arm.Test, Without(columns, seen))
                        || Reads(arm.Consequent, Without(columns, here)))
                    {
                        return true;
                    }

                    seen = Joined(seen, FilledWhen(arm.Test, false));
                }

                return Reads(rest, Without(columns, seen));
            }

            case Expr.Arr a:
                return a.Items.Any(item => Reads(item, columns));
            default:
                return false;
        }
    }

    private static bool ChainReads(Chain chain, Columns columns)
    {
        if (Reads(chain.First, columns))
        {
            return true;
        }

        // The cells that hold something where the chain so far came out true, and where false.
        List<string> held = FilledWhen(chain.First, true);
        List<string> failed = FilledWhen(chain.First, false);
        foreach (Expr.Binary next in chain.Operators)
        {
            // The right side of these two is read only when the left has not settled the answer.
            bool and = next.Op == "&&";
            bool or = next.Op == "||";
            if (Reads(next.Right, Without(columns, and ? held : or ? failed : new())))
            {
                return true;
            }

            held = and ? Joined(held, FilledWhen(next.Right, true)) : new();
            failed = or ? Joined(failed, FilledWhen(next.Right, false)) : new();
        }

        return false;
    }

    /// <summary>
    /// The cells that hold something on a row where <paramref name="test"/> came out as
    /// <paramref name="held"/>.
    /// </summary>
    private static List<string> FilledWhen(Expr test, bool held) => test switch
    {
        Expr.Unary { Op: "!" } u => FilledWhen(u.Operand, !held),
        Expr.Binary b => FilledWhen(Chain.Of(b), held),
        Expr.Call c when !held && Evaluate.AsksAboutCell(c) => new() { NameOf(c.Args[0])! },
        _ => new(),
    };

    private static List<string> FilledWhen(Chain chain, bool held)
    {
        List<string> cells = FilledWhen(chain.First, held);
        foreach (Expr.Binary next in chain.Operators)
        {
            // Any other operator says nothing of the cells below it.
            cells = next.Op == (held ? "&&" : "||")
                ? Joined(cells, FilledWhen(next.Right, held))
                : new();
        }

        return cells;
    }

    /// <summary>Each cell once: a long expression asks about the same few columns again and again.</summary>
    private static List<string> Joined(List<string> known, List<string> more) =>
        more.All(known.Contains) ? known : known.Union(more).ToList();

    /// <summary>
    /// The columns as they stand where these cells hold something, and the records they are of.
    /// </summary>
    private static Columns Without(Columns columns, List<string> filled) => filled.Count == 0
        ? columns
        : columns with
        {
            Blank = name => columns.Blank(name) && !filled.Any(
                cell => cell == name || cell.StartsWith(name + ".", StringComparison.Ordinal)),
        };

    /// <summary>Is the value this expression hands back an empty text on some row?</summary>
    private static bool AnswersEmpty(Expr node) => node switch
    {
        Expr.Str s => s.Value.Length == 0,
        Expr.Conditional t => AnAnswerEmpty(t),
        Expr.Call { Callee: "prev" } c => c.Args.Skip(1).Any(AnswersEmpty),
        Expr.Call c => c.Callee is "at" or "join",
        _ => false,
    };

    private static bool AnAnswerEmpty(Expr.Conditional first)
    {
        Expr rest = first;
        for (; rest is Expr.Conditional arm; rest = arm.Alternate)
        {
            if (AnswersEmpty(arm.Consequent))
            {
                return true;
            }
        }

        return AnswersEmpty(rest);
    }

    /// <summary>The column a node names, <c>Age</c> or <c>Doctor.age</c>; null for any other node.</summary>
    private static string? NameOf(Expr node) => node switch
    {
        Expr.Name n => n.Value,
        Expr.Member m => m.Dotted,
        _ => null,
    };
}
