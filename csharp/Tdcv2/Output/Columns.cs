using Tdcv2.Format;
using System.Globalization;
using Tdcv2.Generators;
using Tdcv2.Model;

namespace Tdcv2.Output;

/// <summary>
/// The typed columns a <c>&lt;block&gt;</c> declares, and the types they carry.
/// </summary>
/// <remarks>
/// <para>
/// A <c>&lt;data&gt;</c> with a <c>name</c> is a column; one without is decorative text and columnar
/// output ignores it. Which <c>&lt;line&gt;</c> it sits on does not matter — the columns are every
/// named <c>&lt;data&gt;</c> in document order. That keeps the text block and the schema the same
/// construct, so a config gains typed output without learning a second way to describe itself.
/// </para>
/// <para>
/// A column's type is resolved in one order, and the order is the point: an explicit <c>type=</c>
/// wins; failing that, the generator feeding the column is asked; failing that, it is text. Nothing
/// is ever guessed from the rendered values, because that is exactly how <c>007</c> turns into
/// <c>7</c>.
/// </para>
/// </remarks>
public static class Columns
{
    /// <summary>One declared column: its name, the text it renders from, and its type if it declared one.</summary>
    public sealed record Declared(string Name, string Template, ColumnType? Type);

    /// <summary>
    /// The type of a <c>&lt;data&gt;</c> column that declared none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asked of the generator that feeds it, and text when that does not say: we never guess from
    /// values, and a string never corrupts data. The column is nullable when the config can leave
    /// its cell empty — such a row is a NULL, not a reason to stop, because nobody declared the
    /// column required.
    /// </para>
    /// <para>
    /// A generator that repeats, and a field of a per-row pool, put several values in one cell:
    /// that is a LIST of whatever a single value would have been, its elements text when they
    /// cannot be told. A list has no NULL of its own, an empty cell being an empty list; its
    /// ELEMENTS are nullable where one of them can be empty.
    /// </para>
    /// </remarks>
    internal static ColumnType Infer(
        string template, string inject, IReadOnlyList<SequenceSpec> specs, BlankCells blanks)
    {
        string? sole = SoleReference(template, inject);
        ColumnSource? source = sole is null ? null : ColumnSource.Resolve(sole, specs, blanks.Pools);
        if (source is null)
        {
            return Scalar("string", blanks.Template(template, specs));
        }

        string kind = source.Made ?? KindOf(source.Name, source.Specs) ?? "string";
        bool repeats = SeparatorOf(source.Name, source.Specs) is not null
            || HoldsFlagList(source.Name, source.Specs);
        if (source.List)
        {
            // A member that holds a list of its own is one element here, its values joined.
            return ListOf(repeats ? "string" : kind, blanks.Value(source));
        }

        return repeats
            ? ListOf(kind, blanks.Element(source))
            : Scalar(kind, blanks.Template(template, specs));
    }

    private static ColumnType Scalar(string kind, bool nullable) =>
        ColumnType.Parse(nullable ? kind + "|null" : kind);

    private static ColumnType ListOf(string element, bool nullable) =>
        ColumnType.ParseOutput("[]" + element + (nullable ? "|null" : ""));

    /// <summary>
    /// The single sequence a template refers to, when it is exactly one substitution and nothing else
    /// (<c>${{Id}}</c>).
    /// </summary>
    /// <remarks>
    /// Composite text has no single source type: <c>${{First}} ${{Last}}</c> is a sentence, not a
    /// number that happens to be spelled with a space in it.
    /// </remarks>
    public static string? SoleReference(string template, string inject)
    {
        int marker = inject.IndexOf('%');
        if (marker < 0)
        {
            return null;
        }

        string prefix = inject[..marker];
        string suffix = inject[(marker + 1)..];
        string text = template.Trimmed();
        if (!text.StartsWith(prefix, StringComparison.Ordinal)
            || !text.EndsWith(suffix, StringComparison.Ordinal))
        {
            return null;
        }

        string inner = text[prefix.Length..(text.Length - suffix.Length)];
        // A second marker means more than one substitution, or literal text between them.
        return inner.Length == 0 || inner.Contains(prefix) || inner.Contains('|')
            ? null
            : inner.Trimmed();
    }

    /// <summary>
    /// A column's type from the generator that feeds it, or <c>null</c> when it cannot be told.
    /// </summary>
    /// <remarks>
    /// The reliable middle step: a column that came from <c>type="number"</c> with no decimals is an
    /// int64, which is knowledge rather than inference. Everything uncertain returns nothing and
    /// becomes text. Whether the column can be blank is <see cref="BlankCells"/>' question, not this
    /// one's.
    /// </remarks>
    /// <param name="keepZeros">
    /// Off for a sum: <c>007</c> is text in a column of its own, and still the number 7 when it is
    /// added up.
    /// </param>
    private static string? KindOf(
        string name, IReadOnlyList<SequenceSpec> specs, bool keepZeros = true)
    {
        SequenceSpec? spec = ColumnSource.SpecNamed(name, specs);
        if (spec is null)
        {
            // A ground-truth flag column is minted by a gen's anomaly_flag or a <mix flag=>, and is
            // never declared as a <sequence> of its own.
            return FlagKind(name, specs);
        }

        if (spec.IsMix)
        {
            return MixKind(spec.Mix!, specs, keepZeros);
        }

        if (spec.Branches is not null)
        {
            return Agreed(spec.Branches.Select(b => b.Gen), specs, keepZeros);
        }

        return spec.Gen is null ? null : GenKind(spec.Gen, specs, keepZeros);
    }

    /// <summary>The rules for one generator, shared between a plain sequence and a mix's cases.</summary>
    private static string? GenKind(Gen gen, IReadOnlyList<SequenceSpec> specs, bool keepZeros)
    {
        // Output formatting rewrites the text, so the value is no longer of its raw type.
        if (gen.Attrs.ContainsKey("mask") || gen.Attrs.ContainsKey("case"))
        {
            return null;
        }

        // `missing_as="NULL"` prints a WORD where the value went missing, so the column holds text —
        // calling it int64 killed the run on the first missing row.
        if (Imperfections.ParseMissing(gen.Attrs) is { Probability: > 0, Token: not "" })
        {
            return null;
        }

        switch (gen.Type)
        {
            case "number":
                // `0000..9999` and `length="6"` ask for a width, and a number has none: `0970` would
                // be written as 970. The zeros are what the config asked for, so the column is text.
                return keepZeros && NumberGen.KeepsLeadingZeros(gen.Attrs) ? null : Whole(gen);
            case "timeseries":
            // A pattern draws a NUMBER from a shape — `y_range="1..30"` is a range of numbers
            // whatever the curve looks like — so it types exactly like a timeseries.
            case "pattern":
                return Whole(gen);
            case "increment":
            case "decrement":
            {
                // A counter is whole until the config says otherwise. `value="9.99"` or
                // `step="0.50"` — the fractional steps the counters page teaches — make every
                // cell fractional, and calling that an int64 does not merely mislabel it: the
                // Parquet writer refuses the first row and the run dies, on a config that
                // prints perfectly well as text.
                return Counter.Of(gen.Attrs, gen.Type == "increment").Decimals > 0
                    ? "double"
                    : "int64";
            }
            case "running":
                // A running total is the arithmetic of the column it reads, so its type is that
                // column's — recursively, since `of=` may name another derived one. `decimals=` on
                // the running gen itself makes it fractional whatever the source was.
                return Decimals(gen) > 0
                    ? "double"
                    : NumericKind(gen, specs, keepZeros && Accumulate.Read(gen.Attrs) != "sum");
            case "stat":
            {
                // A statistic's type follows the OPERATION, which is declared. Counting is whole by
                // definition; a mean, a median and a standard deviation are not, whatever they are
                // computed from; a sum, a minimum and a maximum keep the source column's type.
                if (Decimals(gen) > 0)
                {
                    return "double";
                }

                string op = (gen.Attrs.GetValueOrDefault("op") ?? "").Trimmed();
                return op switch
                {
                    "count" => "int64",
                    "mean" or "median" or "stddev" => "double",
                    "sum" or "min" or "max" => NumericKind(gen, specs, keepZeros && op != "sum"),
                    _ => null,
                };
            }

            case "formula":
            {
                // A formula's type is knowable exactly when the config declared how many digits it
                // wants, and not otherwise: `expr="A + 1"` is a whole number, `expr="A / 2"` is
                // not, and `expr="A > 5 ? over : under"` is a WORD. So `decimals=` is the one
                // honest signal, and without it the column stays text.
                int? places = DeclaredDecimals(gen);
                return places is null ? null : places > 0 ? "double" : "int64";
            }

            case "file":
                // A file is a bag of whatever the file holds, so an ordinary read stays text.
                // `read="quantile"` is the exception, and not by inspection of the values: the file
                // MUST be numeric or the run refuses, so the column is a number by construction.
                //
                // Which number is decided by the config alone, because this layer never opens the
                // file. `decimals="0"` is the one declaration that promises whole values; without
                // it the precision comes from the source and may be fractional, so the safe numeric
                // answer is a double.
                return (gen.Attrs.GetValueOrDefault("read") ?? "").Trimmed() != "quantile"
                    ? null
                    : DeclaredDecimals(gen) == 0 ? "int64" : "double";
            case "date":
                // The default rendering is locale-shaped (05/25/1996), not ISO, so a date column is
                // only safe to infer when the config asked for ISO. Otherwise it stays text, and the
                // author can still say type="date" if they mean it.
                return gen.Attrs.GetValueOrDefault("format") == "YYYY-MM-DD" ? "date" : null;
            case "template":
                return gen.Attrs.GetValueOrDefault("value", "")
                    .EndsWith(".uuid", StringComparison.Ordinal)
                    ? "uuid"
                    : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// A <c>&lt;mix&gt;</c> column's type, when every branch agrees on one.
    /// </summary>
    /// <remarks>
    /// Deliberately strict: each case must be exactly one generator, and all of them must derive to
    /// the same type. A mix of a number and a word is text, and any doubt falls back to text — the
    /// rule that keeps a leading zero from being optimised away.
    /// </remarks>
    private static string? MixKind(Mix mix, IReadOnlyList<SequenceSpec> specs, bool keepZeros)
    {
        var gens = new List<Gen>();
        foreach (Case caseSpec in mix.Cases)
        {
            if (caseSpec.Parts.Count != 1 || caseSpec.Parts[0].Gen is null)
            {
                return null;
            }

            gens.Add(caseSpec.Parts[0].Gen!);
        }

        return Agreed(gens, specs, keepZeros);
    }

    /// <summary>
    /// The one type every gen derives to, or <c>null</c> when one cannot be typed or two disagree. A
    /// <c>&lt;mix&gt;</c>'s cases and an <c>if=</c> sequence's branches are both "one of these gens
    /// per row", so both are typed by this rule. That one branch can be blank and another cannot is
    /// no disagreement: the column is nullable.
    /// </summary>
    private static string? Agreed(
        IEnumerable<Gen> gens, IReadOnlyList<SequenceSpec> specs, bool keepZeros)
    {
        // A branch that repeats puts a list in the cell, and `3,1` is no number.
        List<string?> kinds = gens
            .Select(gen => Repeats(gen) ? null : GenKind(gen, specs, keepZeros))
            .Distinct()
            .ToList();
        return kinds.Count == 1 ? kinds[0] : null;
    }

    /// <summary>
    /// The separator of the generator feeding <paramref name="name"/>, or <c>null</c> when it does
    /// not repeat.
    /// </summary>
    /// <remarks>
    /// A list column splits its rendered text on exactly this, so the text view and the typed view
    /// can never disagree about where one value ends and the next begins.
    /// </remarks>
    internal static string? SeparatorOf(string name, IReadOnlyList<SequenceSpec> specs)
    {
        Gen? gen = ColumnSource.SpecNamed(name, specs)?.Gen;
        return Repeats(gen) ? gen!.Attrs.GetValueOrDefault("separator", ",") : null;
    }

    /// <summary>
    /// Is <paramref name="name"/> the <c>anomaly_flag</c> of a generator that repeats? Its cell
    /// holds a flag per element of the value beside it.
    /// </summary>
    internal static bool HoldsFlagList(string name, IReadOnlyList<SequenceSpec> specs) =>
        ColumnSource.SpecNamed(name, specs) is null
        && Repeats(ColumnSource.FlagOwner(name, specs)?.Gen);

    /// <summary>
    /// A flag is true or false; one a branch writes per element is a list on some rows, so text.
    /// </summary>
    private static string? FlagKind(string name, IReadOnlyList<SequenceSpec> specs)
    {
        SequenceSpec? owner = ColumnSource.FlagOwner(name, specs);
        bool lists = owner?.Branches?.Any(branch =>
            ColumnSource.WritesFlag(branch.Gen, name) && Repeats(branch.Gen)) == true;
        return owner is null || lists ? null : "bool";
    }

    private static bool Repeats(Gen? gen) => !Whitespace.IsBlank(gen?.Attr("repeat"));

    /// <summary>Refuse a duplicate name before anything is written — two columns cannot share one.</summary>
    public static void CheckUnique(IReadOnlyList<Declared> columns)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Declared column in columns)
        {
            if (!seen.Add(column.Name))
            {
                throw new ArgumentException($"duplicate column name \"{column.Name}\"");
            }
        }
    }

    /// <summary><c>decimals=</c> as the config WROTE it — null when it said nothing at all.</summary>
    /// <remarks>
    /// Different from <see cref="Decimals"/>, which reads an absent attribute as zero. Two
    /// generators need the difference: a formula is typed only when the config declared one, and a
    /// quantile read is whole only when it declared zero.
    /// </remarks>
    private static int? DeclaredDecimals(Gen gen)
    {
        string raw = (gen.Attrs.GetValueOrDefault("decimals") ?? "").Trimmed();
        if (raw.Length == 0)
        {
            return null;
        }

        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
            ? (int)d
            : null;
    }

    /// <summary>
    /// The type of a total or a statistic that keeps its source's own: a number, or not told.
    /// </summary>
    private static string? NumericKind(
        Gen gen, IReadOnlyList<SequenceSpec> specs, bool keepZeros)
    {
        string source = gen.Attrs.GetValueOrDefault("of", "").Trimmed();
        string? kind = source.Length == 0 ? null : KindOf(source, specs, keepZeros);
        return kind is "int64" or "double" ? kind : null;
    }

    private static string Whole(Gen gen) => Decimals(gen) > 0 ? "double" : "int64";

    private static int Decimals(Gen gen) =>
        double.TryParse(
            gen.Attrs.GetValueOrDefault("decimals", "0"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out double d)
            ? (int)d
            : 0;
}
