using Tdcv2.Format;
using Tdcv2.Distribution;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Engine;

/// <summary>
/// How the in-memory engine derives a column the way the streaming engine does.
/// </summary>
/// <remarks>
/// The two engines were built on different ideas of randomness. Engine 1 threaded one PRNG
/// through every sequence in declaration order, so a column's values depended on how many draws
/// the columns before it had made; engines 2 and 3 derive each cell from
/// <c>(seed, streamId, row)</c> and are independent of one another. Two architectures, and no
/// seed could ever make them agree.
/// <para>
/// This is engine 1 adopting the second scheme — the port of the reference's
/// <c>sequence/per-row.ts</c>, with the same names so the two can be read side by side. A
/// column's identity travels beside it as a <see cref="Stream"/>; absent, everything falls back
/// to the sequential PRNG, which is what an inline generator or a nested pack body wants.
/// </para>
/// </remarks>
internal static class PerRow
{
    /// <summary>
    /// Generators whose value for a row depends on nothing but that row.
    /// </summary>
    /// <remarks>
    /// A generator is off this list when its column is a PLAN rather than a series of draws.
    /// <c>text</c> is the clearest case: even an UNWEIGHTED list is spread evenly over the column
    /// and permuted, never picked independently per row, so <see cref="ExactTextLayout"/> handles
    /// it instead. The rest are conditional and checked in <see cref="PerRowBuildable"/>.
    /// </remarks>
    internal static readonly HashSet<string> PerRowTypes = new(StringComparer.Ordinal)
    {
        "number", "regex", "symbol", "date", "template", "file", "advanced_regex",
    };

    /// <summary>
    /// Types the streaming engine builds INLINE — it reads the row's position rather than
    /// deriving a value from the row — and whose <c>anomaly=</c>/<c>missing=</c> draws it
    /// therefore takes from dedicated <c>#anom</c> and <c>#miss</c> streams instead of from the
    /// generator's own.
    /// </summary>
    internal static readonly HashSet<string> InlineAnomalyTypes = new(StringComparer.Ordinal)
    {
        "text", "increment", "decrement", "timeseries", "pattern",
    };

    /// <summary>
    /// The column a build belongs to: the seed it derives from, its name on the wire, and — when
    /// it does not cover every row — the ABSOLUTE row each drawn position belongs to.
    /// </summary>
    /// <remarks>
    /// The rows come in the order of the file, so a position is the row's NUMBER in its group: what
    /// a layout deals from, a counter counts and a walk steps through. The streaming engine counts
    /// the same rows to the same number (<see cref="Domain"/>), and it never depends on the rows
    /// below, so a longer run only extends the list.
    /// <para>
    /// <paramref name="Lengths"/> are the lengths of a <c>repeat=</c> column, by position, when
    /// something wider than this build dealt them: the rows of one address of a <c>${{…}}</c>
    /// template share the lengths of the whole column.
    /// </para>
    /// </remarks>
    internal sealed record Stream(
        string Seed, string Id, IReadOnlyList<int>? Rows, Repeat.ILengths? Lengths = null)
    {
        /// <summary>The same stream under a different name, keeping the rows.</summary>
        internal Stream Named(string id) => this with { Id = id };

        /// <summary>The absolute row a drawn position belongs to.</summary>
        /// <remarks>
        /// Random draws are keyed by the row — and so is a time axis (timeseries, a pattern
        /// stretched over the run), whose row 7 is row 7 of the run whichever subset produced it.
        /// </remarks>
        internal int RowAt(int position) =>
            this.Rows is null
                ? position
                : (position < this.Rows.Count ? this.Rows[position] : position);
    }

    /// <summary>The absolute rows a mask lets through, in row order.</summary>
    internal static List<int> RowsOf(bool[] mask)
    {
        var rows = new List<int>();
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i])
            {
                rows.Add(i);
            }
        }

        return rows;
    }

    /// <summary>
    /// Can this generator be built row by row? <c>count &lt;= 1</c> is already one row.
    /// </summary>
    /// <remarks>
    /// A one-row build is refused, and only that: <paramref name="oneRow"/> says we are ALREADY
    /// inside one, not that this column happens to hold a single row. The test used to be
    /// <c>count &lt;= 1</c>, which refused a genuine one-row column too — a run of
    /// <c>count="1"</c>, or a <c>&lt;mix&gt;</c> case whose quota came to a single row. Those
    /// fell back to the threaded PRNG while the streaming engines drew from the seekable stream,
    /// so one config produced two different datasets depending on which engine ran it.
    /// </para>
    /// <para>
    /// <paramref name="weighted"/> and <paramref name="wholeColumn"/> are decided by the caller,
    /// which is the only place that can reach the pack registry without this class depending on
    /// it.
    /// </remarks>
    internal static bool PerRowBuildable(
        Gen gen, int count, bool weighted, bool wholeColumn, bool oneRow)
    {
        // `sample="exact"` on a quantile read is a PLAN too: every row takes its own point on
        // the sorted sample, and which point follows from a scatter over the whole column. Built
        // a row at a time it would see a count of one and hand every row the median.
        if ((gen.Attrs.GetValueOrDefault("sample") ?? "").Trimmed() == "exact")
        {
            return false;
        }

        if (count == 0 || oneRow || !PerRowTypes.Contains(gen.Type))
        {
            return false;
        }

        IReadOnlyDictionary<string, string> attrs = gen.Attrs;

        // order="sequential" reads the position, never the randomness.
        if (attrs.GetValueOrDefault("order") == "sequential")
        {
            return false;
        }

        // A weighted file column and a pack that declares shares are both exact quotas over the
        // whole column: the streaming engine lays them out the way it lays out weighted text.
        if (attrs.ContainsKey("weight") || weighted || wholeColumn)
        {
            return false;
        }

        // `row=` links several columns to ONE row of a file. That choice belongs to the row as a
        // whole, not to any single column reading from it.
        if (!Whitespace.IsBlank(attrs.GetValueOrDefault("row")))
        {
            return false;
        }

        // `percent=` on ANY type, not just text: a number can apportion its LENGTH groups the
        // same exact way (length="2,10-12" percent="85,15").
        if (attrs.ContainsKey("percent"))
        {
            return false;
        }

        // `repeat=` apportions the LENGTHS exactly across the column. That plan is separate, and
        // taking this path would skip it.
        return !attrs.ContainsKey("repeat");
    }

    /// <summary>
    /// The seed and stream a layout is keyed by, and whether they are the column's own.
    /// </summary>
    /// <remarks>
    /// A column's own, when the build has one and covers more than a single row — the same pair the
    /// streaming engine keys the same column by, so both deal the same deck. A build with no column
    /// of its own (an inline generator inside a pack body) or that is building ONE row draws a key
    /// from its own PRNG instead. The one-row case is the one that matters: keyed by the column,
    /// every row of a per-row build would read card 0 of the same window and get the same value.
    /// Drawn from the row's own stream, the key is the row's, and a deck dealt once is an exactly
    /// weighted pick.
    /// </remarks>
    internal static (string Seed, string Id, bool Keyed) LayoutDraws(
        Stream? stream, bool oneRow, int count, Sfc32 prng)
    {
        if (stream is not null && !(oneRow && count == 1))
        {
            return (stream.Seed, stream.Id, true);
        }

        // An sfc32 draw is a 32-bit integer over 2^32, so this is that integer exactly.
        uint drawn = (uint)(prng.Next() * 4294967296.0);
        return (drawn.ToString(System.Globalization.CultureInfo.InvariantCulture), "#drawn", false);
    }

    /// <summary>
    /// The key a deck with no column of its own is dealt with: one draw, read as the 32-bit
    /// integer it is.
    /// </summary>
    internal static int DrawnKey(Sfc32 prng) =>
        unchecked((int)(uint)(prng.Next() * 4294967296.0));

    /// <summary>Whether a layout over <paramref name="count"/> positions is dealt whole-run.</summary>
    /// <remarks>
    /// Only inside a uniq, and never for a ONE-ROW build: a row built on its own — a keyed
    /// <c>&lt;mix&gt;</c> branch, a redraw — is a pick, and a whole-run deck of one card would hand
    /// every such row the largest share.
    /// </remarks>
    internal static bool DealsWholeRun(bool wholeRun, bool oneRow, int count) =>
        wholeRun && !(oneRow && count == 1);

    /// <summary>
    /// The deck a layout over <paramref name="count"/> positions deals from, read at the positions.
    /// </summary>
    /// <remarks>
    /// Windowed everywhere but inside a uniq; there, whole-run over the positions. A member of a
    /// <c>&lt;distinct&gt;</c> takes the deck its group was dealt. A listed column, a
    /// <c>&lt;mix&gt;</c> and a number's length groups take their deck from here, so each has one road
    /// whichever kind it gets.
    /// </remarks>
    internal static Deck LayoutDeck(
        MemoryEngine.Ctx ctx, int count, double[] weights, string seed, string streamId) =>
        DealsWholeRun(ctx.WholeRun, ctx.OneRow, count)
            ? Deck.ForWholeRun(count, weights, seed, streamId)
            : ctx.Joint?.Of(seed, streamId) ?? Deck.Of(weights, Permute.Key(seed, streamId));

    /// <summary>
    /// A list of values dealt from a deck, the way the streaming engine deals it.
    /// </summary>
    /// <remarks>
    /// <paramref name="weights"/> are the deck's integer weights — a mask's, a pack's line
    /// counts, equal ones for a plain list. Position <c>i</c> gets the card its number is dealt, so
    /// nothing here reads <paramref name="count"/> except to know how many positions to fill: a
    /// longer run deals the same cards to the same rows and more after them.
    /// </remarks>
    internal static string[] ExactTextLayout(
        IReadOnlyList<string> values,
        double[] weights,
        int count,
        Stream? stream,
        MemoryEngine.Ctx ctx,
        Sfc32 prng)
    {
        if (count <= 0)
        {
            return Array.Empty<string>();
        }

        (string seed, string id, _) = LayoutDraws(stream, ctx.OneRow, count, prng);
        Deck deck = LayoutDeck(ctx, count, weights, seed, id);
        var result = new string[count];
        for (int i = 0; i < count; i++)
        {
            int v = deck.CategoryAt(i);
            result[i] = v < values.Count ? values[v] : "";
        }

        return result;
    }

    /// <summary>
    /// The uniform of row <paramref name="row"/> on one of the column's own purpose streams
    /// (<c>#anom</c>, <c>#miss</c>).
    /// </summary>
    internal static double PurposeDraw(Stream stream, string purpose, int row) =>
        Seekable.Uniforms(stream.Seed, stream.Id + purpose, row, 1)[0];

    /// <summary>The generator a single row draws from.</summary>
    internal static Sfc32 RowGenerator(Stream stream, int row) =>
        Seekable.Generator(stream.Seed, stream.Id, row);
}
