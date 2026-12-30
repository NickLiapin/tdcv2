using System.Text;
using Tdcv2.Expr;
using Tdcv2.Prng;
using Tdcv2.Sequence;

namespace Tdcv2.Engine;

/// <summary>A reference to a pool, and what its <c>filter=</c> asks.</summary>
internal sealed class PoolReference
{
    private readonly string _pool;
    private readonly List<int> _all;
    private readonly (string Field, string Column)? _equality;
    private readonly Dictionary<string, List<int>>? _buckets;

    internal PoolReference(
        string name, string pool, PoolTable table, string filter, Func<string, bool> isColumn)
    {
        Name = name;
        _pool = pool;
        Table = table;
        Filter = filter;
        _all = Enumerable.Range(0, table.Count).ToList();
        _equality =
            filter.Length == 0 ? null : Pool.ParseEqualityFilter(filter, table, isColumn);
        _buckets = _equality is { } equal ? Pool.BucketByField(table, equal.Field) : null;
    }

    internal string Name { get; }

    internal PoolTable Table { get; }

    internal string Filter { get; }

    /// <summary>
    /// The members <paramref name="row"/> may draw from, all of them or what the filter leaves, and
    /// what the filter read there.
    /// </summary>
    /// <param name="columns">The columns of the run.</param>
    /// <param name="row">The row.</param>
    /// <param name="fellows">The group's references on this row; null outside a group.</param>
    internal (List<int> Members, string Detail) Eligible(
        Dictionary<string, string[]> columns, int row, Fellows? fellows)
    {
        if (Filter.Length == 0)
        {
            return (_all, "");
        }

        if (_equality is { } equal && _buckets is not null)
        {
            string wanted = fellows?.Text(equal.Column)
                ?? (columns.TryGetValue(equal.Column, out string[]? driver) ? driver[row] : null)
                ?? "";
            return (
                _buckets.GetValueOrDefault(MatchKey.Of(wanted)) ?? new List<int>(),
                $" ({equal.Column}=\"{wanted}\")");
        }

        var read = new Dictionary<string, string>(StringComparer.Ordinal);
        List<int> found = _all.FindAll(
            m => Evaluate.AsCondition(
                Filter, new MemberScope(columns, fellows, Table, m, row, read)));
        return (found, Pool.RowValuesDetail(read));
    }

    /// <summary>The same members. Throws when there are none.</summary>
    internal List<int> Candidates(Dictionary<string, string[]> columns, int row, Fellows? fellows)
    {
        (List<int> members, string detail) = Eligible(columns, row, fellows);
        return members.Count > 0
            ? members
            : throw new InvalidOperationException(
                Pool.NoCandidateMessage(_pool, Filter, row, detail));
    }

    /// <summary>
    /// Draw one of <paramref name="candidates"/> for <paramref name="row"/>, on the reference's own
    /// stream.
    /// </summary>
    /// <param name="seed">The seed of the run.</param>
    /// <param name="candidates">The members to draw from.</param>
    /// <param name="row">The row.</param>
    /// <param name="attempt">
    /// Null for the plain draw. A group's repair is a NEW stream named for the attempt, so a
    /// reference in no group produces exactly what it always did. Both names are part of the
    /// cross-language contract.
    /// </param>
    internal int Draw(string seed, List<int> candidates, int row, string? attempt = null)
    {
        string stream = Pool.RefStream(Name);
        int slot = Seekable.NextInt(
            seed, attempt is null ? stream : $"{stream}#{attempt}", row, candidates.Count);
        return slot < candidates.Count ? candidates[slot] : 0;
    }

    /// <summary>A candidate member's fields first, then the row's columns.</summary>
    /// <remarks>
    /// A qualified <c>Pool.field</c> always means the member's field. A name that is both a field
    /// and a column is refused by the validator, so this never has to guess.
    /// </remarks>
    /// <param name="Columns">The columns of the run.</param>
    /// <param name="Fellows">The group's references on this row.</param>
    /// <param name="Table">The pool.</param>
    /// <param name="Member">The candidate.</param>
    /// <param name="Row">The row.</param>
    /// <param name="Read">The ROW columns the filter read — see <c>Pool.RowValuesDetail</c>.</param>
    private sealed record MemberScope(
        Dictionary<string, string[]> Columns,
        Fellows? Fellows,
        PoolTable Table,
        int Member,
        int Row,
        Dictionary<string, string> Read) : Evaluate.IScope
    {
        public bool Has(string name) =>
            Field(name) is not null || IsFellow(name) || Columns.ContainsKey(name);

        /// <summary>
        /// The same places, asked for the elements. The row's column is read as text too, so that
        /// the refusal for "nobody matched" can say what it held.
        /// </summary>
        public IReadOnlyList<string>? List(string name)
        {
            string field = FieldName(name);
            if (Table.Columns.ContainsKey(field))
            {
                return Table.ListAt(field, Member);
            }

            IReadOnlyList<string>? items = IsFellow(name)
                ? Fellows?.Items(name)
                : (Columns as RunColumns)?.ListAt(name, Row);
            if (items is not null)
            {
                Value(name);
            }

            return items;
        }

        public string Value(string name)
        {
            if (Field(name) is { } found)
            {
                return found;
            }

            string? value = Fellows?.Text(name);
            if (value is null)
            {
                if (!Columns.TryGetValue(name, out string[]? column))
                {
                    return "";
                }

                value = column[Row] ?? "";
            }

            Read[name] = value;
            return value;
        }

        private bool IsFellow(string name) => Fellows?.Has(name) == true;

        private string FieldName(string name)
        {
            string prefix = Table.Name + ".";
            return name.StartsWith(prefix, StringComparison.Ordinal)
                ? name.Substring(prefix.Length)
                : name;
        }

        private string? Field(string name) =>
            Table.Columns.TryGetValue(FieldName(name), out IReadOnlyList<string>? column)
                ? (Member < column.Count ? column[Member] : "")
                : null;
    }
}

/// <summary>The fields of a group's references, on the row being picked.</summary>
/// <remarks>
/// <c>filter="dept == Lead.dept"</c> asks for the member <c>Lead</c> takes on this row, and while the
/// group is being settled no column says that yet.
/// </remarks>
internal sealed class Fellows
{
    private readonly List<PoolReference> _refs;

    internal Fellows(List<PoolReference> refs)
    {
        _refs = refs;
    }

    /// <summary>The members picked so far on the row, in the order of the references.</summary>
    internal IReadOnlyList<int> Picks { get; set; } = Array.Empty<int>();

    internal bool Has(string column) => At(column) is not null;

    /// <summary>Null for a name that is no field of a reference of the group.</summary>
    internal string? Text(string column) =>
        At(column) is not { } at ? null
            : at.Member < 0 ? ""
            : at.Table.Columns[at.Field][at.Member];

    internal IReadOnlyList<string>? Items(string column) =>
        At(column) is not { } at || !at.Table.Lists.ContainsKey(at.Field) ? null
            : at.Member < 0 ? Array.Empty<string>()
            : at.Table.ListAt(at.Field, at.Member);

    private (PoolTable Table, string Field, int Member)? At(string column)
    {
        int dot = column.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
        {
            return null;
        }

        string name = column.Substring(0, dot);
        string field = column.Substring(dot + 1);
        int m = _refs.FindIndex(one => string.Equals(one.Name, name, StringComparison.Ordinal));
        return m < 0 || !_refs[m].Table.Columns.ContainsKey(field)
            ? null
            : (_refs[m].Table, field, m < Picks.Count ? Picks[m] : -1);
    }
}

/// <summary>The references of a config-level group.</summary>
/// <param name="Refs">Two or more references to one pool.</param>
/// <param name="Masks">
/// The rows each of them has a member on: a <c>parent=</c> narrows them.
/// </param>
internal sealed record PoolGroup(List<PoolReference> Refs, List<bool[]> Masks)
{
    /// <summary><c>&lt;distinct&gt;</c> around the references, by their names.</summary>
    /// <remarks>
    /// A record has no value of its own to compare, so the group keeps its promise by IDENTITY:
    /// no two of its references hand one row the same member. Settled while the members are being
    /// picked, not on the finished columns — a column declared after the group must read the
    /// repaired value. A collision draws again from what the row has not already given away.
    /// </remarks>
    internal Dictionary<string, int[]> Distinct(
        Dictionary<string, string[]> columns, int count, string seed)
    {
        Dictionary<string, int[]> settled = NoMembers(count);
        var fellows = new Fellows(Refs);
        for (int row = 0; row < count; row++)
        {
            var picks = new List<int>();
            fellows.Picks = picks;
            for (int r = 0; r < Refs.Count; r++)
            {
                // A row this reference does not cover prints nothing, so it takes nothing:
                // counting it would let an absent column narrow a present one.
                if (!Masks[r][row])
                {
                    picks.Add(-1);
                    continue;
                }

                PoolReference one = Refs[r];
                List<int> candidates = one.Candidates(columns, row, fellows);
                int pick = one.Draw(seed, candidates, row);
                if (picks.Contains(pick))
                {
                    List<int> free = candidates.FindAll(m => !picks.Contains(m));
                    if (free.Count == 0)
                    {
                        throw new InvalidOperationException(
                            $"<distinct> across sequences: row {row} has no member left for "
                            + $"\"{one.Name}\" — the sequences in this group have taken every "
                            + $"candidate the pool offers. A group of {Refs.Count} references "
                            + $"needs {Refs.Count} members to choose from.");
                    }

                    pick = one.Draw(seed, free, row, "ed1");
                }

                picks.Add(pick);
                settled[one.Name][row] = pick;
            }
        }

        return settled;
    }

    /// <summary>
    /// <c>&lt;uniq&gt;</c> around the references: no two ROWS take the same combination of members.
    /// </summary>
    /// <remarks>
    /// A row that repeats an earlier one is handed other members, see <see cref="PoolUniq"/>, and
    /// the fields follow for free: a field is a pure function of the member.
    /// </remarks>
    internal Dictionary<string, int[]> Uniq(
        Dictionary<string, string[]> columns, int count, string seed)
    {
        // As for scalars: only a row where every reference is absent has no combination, and an
        // absent one stays absent on its row.
        List<int> rows =
            Enumerable.Range(0, count).Where(row => Masks.Exists(mask => mask[row])).ToList();
        var fellows = new Fellows(Refs);

        // What a filter lets through depends on the columns it names, and on nothing else of the row.
        List<List<string>> named = Refs.ConvertAll(
            one => columns.Keys
                .Where(name => one.Filter.Contains(name, StringComparison.Ordinal))
                .ToList());
        var placed = new PoolUniq(new PickedRows(
            rows.Count,
            (k, attempt) => DrawRow(rows[k], attempt, columns, seed, fellows),
            k => EveryOf(rows[k], columns, fellows),
            k => KindOf(rows[k], columns, named)));
        if (placed.Placed < rows.Count)
        {
            throw new InvalidOperationException(MemoryEngine.UniqGroupMessage(
                string.Join(" × ", Refs.Select(one => one.Name)), rows.Count, placed.Placed));
        }

        Dictionary<string, int[]> settled = NoMembers(count);
        for (int r = 0; r < Refs.Count; r++)
        {
            int[] column = settled[Refs[r].Name];
            for (int k = 0; k < rows.Count; k++)
            {
                column[rows[k]] = placed.Of(k)[r];
            }
        }

        return settled;
    }

    private string KindOf(
        int row, Dictionary<string, string[]> columns, List<List<string>> named)
    {
        var kind = new StringBuilder();
        void Add(string? text) => kind.Append(text?.Length ?? -1).Append(':').Append(text);
        for (int r = 0; r < named.Count; r++)
        {
            kind.Append(Masks[r][row] ? '+' : '-');
            foreach (string name in Masks[r][row] ? named[r] : new List<string>())
            {
                Add(columns[name][row]);
                foreach (string item in (columns as RunColumns)?.ListAt(name, row)
                    ?? Array.Empty<string>())
                {
                    Add(item);
                }

                kind.Append(';');
            }
        }

        return kind.ToString();
    }

    private int[]? DrawRow(
        int row, int attempt, Dictionary<string, string[]> columns, string seed, Fellows fellows)
    {
        var picks = new List<int>(Refs.Count);
        fellows.Picks = picks;
        for (int r = 0; r < Refs.Count; r++)
        {
            if (!Masks[r][row])
            {
                picks.Add(-1);
                continue;
            }

            PoolReference one = Refs[r];
            if (attempt == 0)
            {
                picks.Add(one.Draw(seed, one.Candidates(columns, row, fellows), row));
                continue;
            }

            List<int> among = one.Eligible(columns, row, fellows).Members;
            if (among.Count == 0)
            {
                return null;
            }

            picks.Add(one.Draw(seed, among, row, $"uq{attempt}"));
        }

        return picks.ToArray();
    }

    private List<int[]> EveryOf(int row, Dictionary<string, string[]> columns, Fellows fellows)
    {
        var found = new List<int[]> { Array.Empty<int>() };
        var absent = new List<int> { -1 };
        for (int r = 0; r < Refs.Count; r++)
        {
            var longer = new List<int[]>();
            foreach (int[] picks in found)
            {
                fellows.Picks = picks;
                List<int> among =
                    Masks[r][row] ? Refs[r].Eligible(columns, row, fellows).Members : absent;
                longer.AddRange(among.Select(one => picks.Append(one).ToArray()));
            }

            found = longer;
        }

        return found;
    }

    /// <summary>The members each reference takes, by its name; -1 on a row it has none.</summary>
    private Dictionary<string, int[]> NoMembers(int count)
    {
        var none = new Dictionary<string, int[]>(StringComparer.Ordinal);
        foreach (PoolReference one in Refs)
        {
            none[one.Name] = new int[count];
            Array.Fill(none[one.Name], -1);
        }

        return none;
    }
}
