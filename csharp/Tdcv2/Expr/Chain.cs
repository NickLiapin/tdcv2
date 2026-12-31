namespace Tdcv2.Expr;

/// <summary>
/// <c>a + b - c</c>: the first term, and the operators in the order they are worked out,
/// <c>a + b</c> and then <c>… - c</c>. The right side of each is the term it brings in.
/// </summary>
/// <remarks>
/// A sum is flat to the eye and deep in the tree: the parser hangs every term under the next one,
/// and a ladder of <c>? :</c> grows the same way on its other side. A walk that calls itself for
/// each of them takes a stack frame per term, and running out of stack kills a .NET process
/// outright. So a walk goes along the chain in a loop and calls itself only for what is really
/// inside: a bracket, an argument, the middle of <c>? :</c> — and the ceiling in
/// <see cref="Expr"/> limits how deep those go.
/// </remarks>
internal sealed record Chain(Expr First, IReadOnlyList<Expr.Binary> Operators)
{
    internal static Chain Of(Expr.Binary last)
    {
        var operators = new List<Expr.Binary> { last };
        Expr first = last.Left;
        for (; first is Expr.Binary binary; first = binary.Left)
        {
            operators.Add(binary);
        }

        operators.Reverse();
        return new Chain(first, operators);
    }

    /// <summary>Every node of an expression, in the order it is written.</summary>
    internal static IEnumerable<Expr> EachNode(Expr root)
    {
        var left = new Stack<Expr>();
        left.Push(root);
        while (left.Count > 0)
        {
            Expr node = left.Pop();
            yield return node;
            IReadOnlyList<Expr> parts = PartsOf(node);
            for (int i = parts.Count - 1; i >= 0; i--)
            {
                left.Push(parts[i]);
            }
        }
    }

    private static IReadOnlyList<Expr> PartsOf(Expr node) => node switch
    {
        Expr.Unary u => new[] { u.Operand },
        Expr.Binary b => new[] { b.Left, b.Right },
        Expr.Conditional t => new[] { t.Test, t.Consequent, t.Alternate },
        Expr.Call c => c.Args,
        Expr.Arr a => a.Items,
        Expr.Computed c => new[] { c.Object },
        _ => Array.Empty<Expr>(),
    };
}
