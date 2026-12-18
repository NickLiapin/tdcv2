using Tdcv2.Distribution;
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
    /// What a column's deck gave each row.
    /// </summary>
    /// <remarks>
    /// Kept so a child that filters on this column can be numbered the way the streaming engine
    /// numbers it: a child's population index inside its parent's subset is its RANK in the
    /// parent's deck — its index among the rows dealt the same value — not its ordinal among the
    /// matching rows.
    /// </remarks>
    internal sealed record ExactLayout(
        IReadOnlyList<string> Values,
        Dictionary<int, int> RankByRow);

    /// <summary>
    /// The column a build belongs to: the seed it derives from, its name on the wire, and — when
    /// it does not cover every row — the ABSOLUTE row each drawn position belongs to.
    /// </summary>
    /// <remarks>
    /// <c>Pops</c> is the POPULATION index of each drawn position, parallel to <c>Rows</c>, when
    /// it is not the position itself. A subset's members are numbered by their rank in the deck
    /// that chose them, and that rank is what a layout deals from, a counter counts and a walk
    /// steps through, on every engine. The ranks are not 0, 1, 2 … in general: the last partial
    /// window of the parent's deck leaves gaps, and numbering by position instead would make a
    /// child's values depend on how long the run is.
    /// </remarks>
    internal sealed record Stream(
        string Seed, string Id, IReadOnlyList<int>? Rows, IReadOnlyList<int>? Pops = null)
    {
        /// <summary>The same stream under a different name, keeping the rows and their numbers.</summary>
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

        /// <summary>
        /// The population index of a drawn position — what a layout deals from, what a counter
        /// counts and what a walk steps through.
        /// </summary>
        /// <remarks>
        /// For a column over every row it is the row's position. Inside a subset — a
        /// <c>parent=</c> child, a <c>&lt;mix&gt;</c> case, a <c>&lt;switch&gt;</c> branch — it is
        /// the row's rank in the deck that chose it, which is exactly what the streaming engine's
        /// <c>PopIndexAt</c> hands the same cell.
        /// </remarks>
        internal int PopAt(int position) =>
            this.Pops is null
                ? position
                : (position < this.Pops.Count ? this.Pops[position] : position);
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
        if ((gen.Attrs.GetValueOrDefault("sample") ?? "").Trim() == "exact")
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
        if (!string.IsNullOrWhiteSpace(attrs.GetValueOrDefault("row")))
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
    /// Each position's index in population ORDER, 0 … count − 1: the rank of its population index
    /// among all of them, ties by position.
    /// </summary>
    /// <remarks>
    /// A whole-run deck has exactly <c>count</c> cards, so it is read at these rather than at the
    /// population indices themselves, which skip numbers wherever a windowed parent's last window
    /// was only partly dealt.
    /// </remarks>
    internal static int[] DenseIndexes(IReadOnlyList<int> pops)
    {
        int[] order = Enumerable.Range(0, pops.Count).ToArray();
        Array.Sort(order, (x, y) =>
        {
            int byPop = pops[x].CompareTo(pops[y]);
            return byPop != 0 ? byPop : x.CompareTo(y);
        });
        var dense = new int[pops.Count];
        for (int rank = 0; rank < order.Length; rank++)
        {
            dense[order[rank]] = rank;
        }

        return dense;
    }

    /// <summary>
    /// The deck a layout over <paramref name="count"/> positions deals from, and the index each
    /// position reads it at.
    /// </summary>
    /// <remarks>
    /// Windowed, at the population index, everywhere but inside a uniq; there, whole-run over the
    /// positions, at their dense index. A listed column, a <c>&lt;mix&gt;</c> and a number's
    /// length groups take their deck from here, so each has one road whichever kind it gets.
    /// </remarks>
    internal static (Deck Deck, Func<int, long> At) LayoutDeal(
        IReadOnlyList<int>? pops,
        bool wholeRun,
        bool oneRow,
        int count,
        double[] weights,
        string seed,
        string streamId)
    {
        if (!DealsWholeRun(wholeRun, oneRow, count))
        {
            return (
                Deck.Of(weights, Permute.Key(seed, streamId)),
                i => pops is null ? i : (i < pops.Count ? pops[i] : i));
        }

        int[]? dense = pops is null ? null : DenseIndexes(pops);
        return (
            Deck.ForWholeRun(count, weights, seed, streamId),
            i => dense is null ? i : (i < dense.Length ? dense[i] : i));
    }

    /// <summary>
    /// A list of values dealt from a deck, the way the streaming engine deals it.
    /// </summary>
    /// <remarks>
    /// <paramref name="weights"/> are the deck's integer weights — a mask's, a pack's line
    /// counts, equal ones for a plain list. Row <c>i</c> gets the value its population index is
    /// dealt, so nothing here reads <paramref name="count"/> except to know how many positions to
    /// fill: a longer run deals the same cards to the same rows and more after them.
    /// <para>The rank each row got is remembered in <paramref name="layouts"/> for any child that
    /// filters on this column: it is the child's population index, and the streaming engine hands
    /// a child exactly that number. Only a column's own deck is remembered — a key drawn from the
    /// PRNG names no column.</para>
    /// </remarks>
    internal static string[] ExactTextLayout(
        IReadOnlyList<string> values,
        double[] weights,
        int count,
        Stream? stream,
        bool oneRow,
        bool wholeRun,
        Sfc32 prng,
        Dictionary<string, ExactLayout>? layouts)
    {
        if (count <= 0)
        {
            return Array.Empty<string>();
        }

        (string seed, string id, bool keyed) = LayoutDraws(stream, oneRow, count, prng);
        (Deck deck, Func<int, long> at) = LayoutDeal(
            stream?.Pops, wholeRun, oneRow, count, weights, seed, id);
        Dictionary<int, int>? rankByRow = keyed && layouts is not null
            ? new Dictionary<int, int>(count)
            : null;
        var result = new string[count];
        for (int i = 0; i < count; i++)
        {
            (int v, long r) = deck.RankAt(at(i));
            result[i] = v < values.Count ? values[v] : "";
            if (rankByRow is not null)
            {
                rankByRow[stream!.RowAt(i)] = (int)r;
            }
        }

        if (rankByRow is not null)
        {
            layouts![id] = new ExactLayout(values.ToList(), rankByRow);
        }

        return result;
    }

    /// <summary>
    /// The rows a sequence builds, and the population index of each.
    /// </summary>
    /// <remarks>
    /// For an unparented column that is simply every row, each its own index. For a child it is
    /// the rows the parent selected, in row order, each numbered by its RANK in the parent's deck —
    /// the number the streaming engine hands the same cell, and one that does not move when the run
    /// grows. <c>Pops</c> is null when the parent kept no deck — a bare <c>parent="Name"</c> with no
    /// value, or a parent the streaming engine would refuse as a parent anyway — and the child is
    /// then numbered by its ordinal in row order, which a longer run only extends.
    /// </remarks>
    internal static (List<int> Rows, int[]? Pops) OrderedRows(
        string? parent, bool[] mask, Dictionary<string, ExactLayout> layouts)
    {
        List<int> rows = RowsOf(mask);
        if (parent is null)
        {
            return (rows, null);
        }

        int dot = parent.IndexOf('.');
        if (dot < 0)
        {
            return (rows, null);
        }

        if (!layouts.TryGetValue(parent.Substring(0, dot), out ExactLayout? plan)
            || !plan.Values.Contains(parent.Substring(dot + 1)))
        {
            return (rows, null);
        }

        return (rows, SubsetRanks(rows, plan));
    }

    /// <summary>
    /// Drop the decks a compound's fields were dealt from once <c>&lt;distinct&gt;</c> or
    /// <c>uniq="true"</c> has rearranged them.
    /// </summary>
    /// <remarks>
    /// A deck then no longer says which row holds which value, so a <c>&lt;switch on="P.g"&gt;</c>
    /// must not be numbered by it. The streaming engine never advertises such a field as a parent
    /// either (<c>AdvertiseFields</c>).
    /// </remarks>
    internal static void ForgetFieldLayouts(
        SequenceSpec spec, IEnumerable<string> fieldNames, Dictionary<string, ExactLayout> layouts)
    {
        if (spec.DistinctGroups is null && !spec.Uniq)
        {
            return;
        }

        foreach (string name in fieldNames)
        {
            layouts.Remove(spec.Name + "." + name);
        }
    }

    /// <summary>Each row's rank in a deck, or null when the deck never dealt one of them.</summary>
    internal static int[]? SubsetRanks(IReadOnlyList<int> rows, ExactLayout plan)
    {
        var pops = new int[rows.Count];
        for (int k = 0; k < rows.Count; k++)
        {
            if (!plan.RankByRow.TryGetValue(rows[k], out int rank))
            {
                return null;
            }

            pops[k] = rank;
        }

        return pops;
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
