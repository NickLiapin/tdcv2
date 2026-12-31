using Tdcv2.Errors;

namespace Tdcv2.Validation;

/// <summary>
/// What an expression reads: which of its words are columns, and which are just words.
/// </summary>
/// <remarks>
/// <para>TDC lets a bare word stand for its own text — <c>if="Gender == Male"</c>,
/// <c>expr="BMI > 25 ? over : normal"</c> — so an unknown name is not an error everywhere. WHERE
/// it stands decides. Arithmetic, a function's argument, the left of a comparison, the test of a
/// ternary: a NAME, and one that is no column is a typo. The right of a comparison and the
/// branches of a ternary: a WORD, when no column has that name.</para>
/// <para>The second half is what the checks here watch. <c>N > 5 ? Pricee : 0</c> prints the word
/// "Pricee" on half the rows, which is right if it is a label and wrong if it is a typo for
/// <c>Price</c>; TDC330 says which reading the run takes. And a record — a compound, a pool
/// reference, a pool with a lifetime — is never a word: <c>LP.zz</c> where LP has no such field
/// used to be read as the five characters "LP.zz", and <c>count()</c> of them is one.</para>
/// </remarks>
internal static class ExprReads
{
    /// <summary>One name or word of an expression.</summary>
    /// <param name="Text">As it is written: <c>Price</c>, <c>Lines.total</c>.</param>
    /// <param name="Beside">The column this word is compared with, when there is exactly that on the other side.</param>
    /// <param name="Matched">A bare word right of <c>==</c> or <c>!=</c>: the text to match, whatever else has that name.</param>
    internal sealed record Read(string Text, string? Beside, bool Matched = false)
    {
        /// <summary>The part before the first dot.</summary>
        internal string Root => Text.Contains('.') ? Text[..Text.IndexOf('.')] : Text;
    }

    /// <summary>The names an expression can see, and what is known about them.</summary>
    /// <param name="Declared">Every declared name, fields included, in the order declared.</param>
    /// <param name="Records">Of those, the ones that have fields and no value of their own.</param>
    /// <param name="FiniteValues">The columns whose values the config writes down.</param>
    internal sealed record VisibleNames(
        IReadOnlyList<string> Declared,
        IReadOnlySet<string> Records,
        IReadOnlyDictionary<string, List<string>> FiniteValues)
    {
        /// <summary>The fields of <paramref name="root"/> when it is a record; null for a column, a word and an unknown name.</summary>
        internal List<string>? FieldsOf(string root)
        {
            // A pool with a lifetime is no sequence: only its fields are declared, never its name.
            if (!Records.Contains(root) && Declared.Contains(root))
            {
                return null;
            }

            List<string> fields = Declared
                .Where(n => n.StartsWith(root + ".", StringComparison.Ordinal))
                .Select(n => n[(root.Length + 1)..])
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return fields.Count == 0 ? null : fields;
        }
    }

    /// <summary>Where a complaint about a read goes, and the attribute as the message names it.</summary>
    internal sealed record Site(string Attribute, int Line, int Column);

    /// <summary>Operators whose right side may be a bare word rather than a name.</summary>
    internal static bool IsComparison(string op) =>
        op is "==" or "!=" or "===" or "!==" or "<" or ">" or "<=" or ">=";

    /// <summary>The name a node spells, or null when it spells none (<c>a.b[0]</c> is TDC103's business).</summary>
    internal static Read? Of(Expr.Expr node, string? beside = null) => node switch
    {
        Expr.Expr.Name n => new Read(n.Value, beside),
        Expr.Expr.Member m => new Read(m.Dotted, beside),
        _ => null,
    };

    /// <summary>The bare word an equality matches a value of the row with, or null when there is none.</summary>
    /// <remarks>A number written out is never equal to a word.</remarks>
    internal static Read? MatchedWord(Expr.Expr.Binary binary) =>
        binary.Op is "==" or "!=" or "===" or "!=="
        && binary.Left is Expr.Expr.Name or Expr.Expr.Member or Expr.Expr.Call
        && binary.Right is Expr.Expr.Name word
            ? new Read(word.Value, ComparedColumn(binary.Left), Matched: true)
            : null;

    /// <summary>The plain column name on the other side of a comparison.</summary>
    internal static string? ComparedColumn(Expr.Expr node) => (node as Expr.Expr.Name)?.Value;

    /// <summary>
    /// Every name and word of an expression whose VALUE is wanted — <c>expr=</c> and a
    /// distribution's parameters. A condition sorts its own: there <c>starts_with(Name, Pan)</c>
    /// has a word in it.
    /// </summary>
    internal static (List<Read> Names, List<Read> Words) In(Expr.Expr root)
    {
        var names = new List<Read>();
        var words = new List<Read>();
        void Walk(Expr.Expr node, bool word, string? beside)
        {
            switch (node)
            {
                case Expr.Expr.Name or Expr.Expr.Member:
                    Add(word ? words : names, Of(node, beside)!);
                    return;
                case Expr.Expr.Binary binary:
                {
                    Expr.Chain chain = Expr.Chain.Of(binary);
                    Walk(chain.First, false, null);
                    foreach (Expr.Expr.Binary next in chain.Operators)
                    {
                        bool compare = IsComparison(next.Op);
                        if (MatchedWord(next) is { } matched)
                        {
                            Add(words, matched);
                            continue;
                        }

                        // What stands on the left of an operator is a value, even where a word is
                        // wanted.
                        bool asWord = compare || (word && ReferenceEquals(next, binary));
                        Walk(next.Right, asWord, compare ? ComparedColumn(next.Left) : null);
                    }

                    return;
                }

                case Expr.Expr.Unary unary:
                    Walk(unary.Operand, word, null);
                    return;
                case Expr.Expr.Conditional ternary:
                {
                    Expr.Expr rest = ternary;
                    for (; rest is Expr.Expr.Conditional arm; rest = arm.Alternate)
                    {
                        Walk(arm.Test, false, null);
                        Walk(arm.Consequent, true, null);
                    }

                    Walk(rest, true, null);
                    return;
                }

                case Expr.Expr.Call call:
                    foreach (Expr.Expr arg in call.Args)
                    {
                        Walk(arg, false, null);
                    }

                    return;
                default:
                    // The elements of a [list] are values by definition: nothing in one is a typo.
                    return;
            }
        }

        Walk(root, false, null);
        return (names, words);
    }

    /// <summary>Each spelling once, where it first stood and beside what it last did.</summary>
    private static void Add(List<Read> reads, Read read)
    {
        int at = reads.FindIndex(r => r.Text == read.Text);
        if (at < 0)
        {
            reads.Add(read);
        }
        else
        {
            reads[at] = read;
        }
    }

    /// <summary>
    /// TDC215 for a record read as if it were a value, or by a field it does not have.
    /// </summary>
    /// <returns>
    /// Whether the read is settled — a record's own field included — so that nothing else is
    /// asked about it.
    /// </returns>
    internal static bool Settled(Read read, VisibleNames names, Site site, out Diagnostic? complaint)
    {
        complaint = null;
        if (names.Declared.Contains(read.Text) && !names.Records.Contains(read.Text))
        {
            return true;
        }

        if (names.FieldsOf(read.Root) is not { } fields)
        {
            return false;
        }

        if (read.Text == read.Root)
        {
            // `Gender == Male` beside a record called Male asks about the word, and reads it. Only a
            // column known never to hold it leaves the record as what was meant.
            if (read.Matched
                && !(read.Beside is not null && names.FiniteValues.TryGetValue(read.Beside, out var held)
                    && !held.Contains(read.Text)))
            {
                return true;
            }

            complaint = Diagnostic.Error(
                "TDC215",
                $"\"{read.Text}\" in {site.Attribute}= has no value of its own — it is a group of fields",
                $"Read one of them: {string.Join(", ", fields.Select(f => $"{read.Root}.{f}"))}.",
                site.Line, site.Column);
            return true;
        }

        string near = Diagnostic.ClosestMatch(read.Text[(read.Root.Length + 1)..], fields);
        complaint = Diagnostic.Error(
            "TDC215",
            $"\"{read.Text}\" in {site.Attribute}= is not a field of \"{read.Root}\"",
            $"Fields of \"{read.Root}\": {string.Join(", ", fields)}.",
            site.Line, site.Column) with
        {
            Suggestion = Diagnostic.DidYouMean(near.Length == 0 ? "" : $"{read.Root}.{near}"),
        };
        return true;
    }

    /// <summary>
    /// TDC330: a word read as text that looks like a column misspelled. A warning — it may be a label.
    /// </summary>
    internal static Diagnostic? NearColumnWarning(Read read, VisibleNames names, Site site)
    {
        // Where the other side's values are written down they answer the question: the word is
        // one of them, or TDC216 says it never comes up.
        if (read.Beside is not null && names.FiniteValues.ContainsKey(read.Beside))
        {
            return null;
        }

        string near = NearColumn(read.Text, names);
        return near.Length == 0
            ? null
            : Diagnostic.Warning(
                "TDC330",
                $"\"{read.Text}\" in {site.Attribute}= names no column, so it is read as the text \"{read.Text}\"",
                $"For the column, write {near}. If the word itself is meant, quote it — "
                + $"'{read.Text}' — and this warning goes away.",
                site.Line, site.Column) with
            {
                Suggestion = Diagnostic.DidYouMean(near),
            };
    }

    /// <summary>The column a word is one slip away from, or "".</summary>
    /// <remarks>
    /// Closer than the usual "did you mean", which is asked about a name already known to be wrong
    /// and may guess freely. Here the word is probably right: three edits turn <c>Male</c> into
    /// <c>Age</c>, and one turns <c>Mc</c> into nothing like <c>N</c>. So one slip for a short word
    /// — a letter too many, too few or wrong, or two neighbours swapped — two for a longer one, and
    /// in a word of one or two letters only the case.
    /// </remarks>
    private static string NearColumn(string word, VisibleNames names)
    {
        List<string> known = names.Declared.Concat(Checks.RowBuiltinOrder).ToList();
        if (known.Contains(word))
        {
            return "";
        }

        bool dotted = word.Contains('.');
        List<string> columns = known
            .Where(n => n.Contains('.') == dotted && !names.Records.Contains(n))
            .ToList();
        if (word.Length < 3)
        {
            return columns.Find(n => n.ToLowerInvariant() == word.ToLowerInvariant()) ?? "";
        }

        return columns.Find(n => NeighboursSwapped(word, n))
            ?? Diagnostic.ClosestMatch(word, columns, word.Length < 5 ? 1 : 2);
    }

    private static bool NeighboursSwapped(string a, string b)
    {
        int i = 0;
        while (i < a.Length && i < b.Length && a[i] == b[i])
        {
            i++;
        }

        return i + 1 < a.Length && i + 1 < b.Length && a[i] == b[i + 1] && a[i + 1] == b[i]
            && a[(i + 2)..] == b[(i + 2)..];
    }
}
