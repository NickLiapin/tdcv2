namespace Tdcv2.Engine;

/// <summary>The rows of a <c>&lt;uniq&gt;</c> group of references, and what each may have.</summary>
/// <param name="Count">How many rows there are.</param>
/// <param name="Draw">
/// What a row draws, by the attempt after the row, 0 being its plain draw; null when a filter lets
/// none through.
/// </param>
/// <param name="Every">Every combination a row may have.</param>
/// <param name="Kind">Rows of one kind may have the same combinations.</param>
internal sealed record PickedRows(
    int Count, Func<int, int, int[]?> Draw, Func<int, List<int[]>> Every, Func<int, string> Kind);

/// <summary>
/// <c>&lt;uniq&gt;</c> around references to one pool: no two rows take the same combination of
/// members.
/// </summary>
/// <remarks>
/// <para>
/// A pick holds no share, so a row that repeats an earlier one may take any other members that the
/// <c>filter=</c> of each reference lets through there. The picks used to trade rows, as the values
/// of a list do, and a row was handed a member its own filter had refused.
/// </para>
/// <list type="number">
/// <item><description>
/// A row that repeats an earlier one draws again, a thousand times at most.
/// </description></item>
/// <item><description>
/// By then nearly everything it may have is taken. It gets the first combination that is still free,
/// or the one of a row that can move on to another (an augmenting path of a bipartite matching). So
/// a run is refused only when there are too few combinations for its rows.
/// </description></item>
/// </list>
/// <para>
/// A combination is the member each reference takes on the row, -1 where it has none.
/// </para>
/// </remarks>
internal sealed class PoolUniq
{
    private readonly PickedRows _rows;
    private readonly List<int[]> _picks = new();
    private readonly Dictionary<int[], int> _holders = new(SamePicks.Instance);
    private readonly Dictionary<string, KindOfRow> _kinds = new(StringComparer.Ordinal);

    /// <summary>
    /// The kinds that hold everything they may have, as does every row they could ask to move on.
    /// </summary>
    private readonly HashSet<string> _full = new(StringComparer.Ordinal);

    internal PoolUniq(PickedRows rows)
    {
        _rows = rows;
        var repeated = new List<int>();
        for (int k = 0; k < rows.Count; k++)
        {
            int[] first = rows.Draw(k, 0) ?? Array.Empty<int>();
            _picks.Add(first);
            if (!_holders.TryAdd(first, k))
            {
                repeated.Add(k);
            }
        }

        Placed = rows.Count - repeated.Count;
        foreach (int k in repeated)
        {
            if (!_full.Contains(rows.Kind(k)) && (DrawAgain(k) || MakeRoom(k)))
            {
                Placed++;
            }
        }
    }

    /// <summary>
    /// How many rows have a combination of their own: all of them, or as many as there can be.
    /// </summary>
    internal int Placed { get; }

    internal int[] Of(int k) => _picks[k];

    private void Take(int k, int[] taken)
    {
        _picks[k] = taken;
        _holders[taken] = k;
    }

    private bool DrawAgain(int k)
    {
        for (int attempt = 1; attempt <= DistinctRepair.Fuse; attempt++)
        {
            if (_rows.Draw(k, attempt) is { } drawn && !_holders.ContainsKey(drawn))
            {
                Take(k, drawn);
                return true;
            }
        }

        return false;
    }

    private bool MakeRoom(int k)
    {
        // Which row would take a combination, were it given up.
        var askedBy = new Dictionary<int[], int>(SamePicks.Instance);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<int>();
        queue.Enqueue(k);
        while (queue.TryDequeue(out int asked))
        {
            string name = _rows.Kind(asked);
            if (_full.Contains(name) || !seen.Add(name))
            {
                continue;
            }

            if (!_kinds.TryGetValue(name, out KindOfRow? kind))
            {
                kind = new KindOfRow(_rows.Every(asked));
                _kinds[name] = kind;
            }

            while (kind.Next < kind.Every.Count && _holders.ContainsKey(kind.Every[kind.Next]))
            {
                kind.Next++;
            }

            if (kind.Next < kind.Every.Count)
            {
                HandOn(k, asked, kind.Every[kind.Next], askedBy);
                return true;
            }

            foreach (int[] one in kind.Every)
            {
                if (askedBy.TryAdd(one, asked))
                {
                    queue.Enqueue(_holders[one]);
                }
            }
        }

        _full.UnionWith(seen);
        return false;
    }

    /// <summary>Each row on the way hands what it held to the one that asked for it.</summary>
    private void HandOn(int k, int row, int[] given, Dictionary<int[], int> askedBy)
    {
        while (true)
        {
            int[] held = _picks[row];
            Take(row, given);
            if (row == k)
            {
                return;
            }

            row = askedBy[held];
            given = held;
        }
    }

    /// <summary>
    /// What the rows of one kind may have, and the place of the first that nobody holds. Nothing
    /// taken is ever given back, so the place only grows.
    /// </summary>
    private sealed class KindOfRow
    {
        internal KindOfRow(List<int[]> every)
        {
            Every = every;
        }

        internal List<int[]> Every { get; }

        internal int Next { get; set; }
    }

    private sealed class SamePicks : IEqualityComparer<int[]>
    {
        internal static readonly SamePicks Instance = new();

        public bool Equals(int[]? x, int[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(int[] picks)
        {
            var hash = default(HashCode);
            foreach (int member in picks)
            {
                hash.Add(member);
            }

            return hash.ToHashCode();
        }
    }
}
