using Tdcv2.Date;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Sequence;

namespace Tdcv2.Engine;

/// <summary>
/// The date behind a cell's text, for every shape that can print one.
/// </summary>
/// <remarks>
/// <para>
/// A date's cell is a RENDERING: <c>March 2</c> has lost the year, <c>2026-01-19</c> has lost the
/// time. So a column some <c>&lt;gen type="date" of="…"&gt;</c> measures from keeps the instant it
/// generated beside the text, and the offset reads that. This holds whatever produced the cell — a
/// plain column, a field of a compound, a branch, a case, a member of a pool, a pack — because each
/// builder hands on the instant of the one <c>&lt;gen&gt;</c> that made the whole of the value, the
/// way <see cref="ListItems"/> hands on a list's elements. A value put together from several parts is
/// a text, not a date.
/// </para>
/// <para>
/// An instant is <c>null</c> when no date generator made the cell — its text is all there is to
/// read — and <see cref="NoDate"/> when one did and the cell holds no date.
/// </para>
/// <para>
/// Only a column that is measured from keeps anything (<see cref="Measured"/>). A streaming column
/// keeps nothing at all: it draws the row again when it is asked.
/// </para>
/// </remarks>
internal static class Instants
{
    /// <summary>
    /// The cell came from a date generator and holds no date: <c>missing=</c> blanked it. Not the
    /// same as no instant at all: <c>missing_as="N/A"</c> prints a word nobody may mistake for a date
    /// that TDC failed to read.
    /// </summary>
    internal const long NoDate = long.MinValue;

    /// <summary>
    /// Every column some date offset measures from, wherever the offset stands — a whole column, a
    /// <c>&lt;case&gt;</c> at any depth, an <c>if=</c> branch, a member of a pool built inside the
    /// rows.
    /// </summary>
    internal static HashSet<string> Measured(IEnumerable<SequenceSpec> specs)
    {
        var sources = new HashSet<string>(StringComparer.Ordinal);
        void Visit(Gen? gen)
        {
            if (gen is not null && DateOffset.IsOffset(gen.Type, gen.Attrs))
            {
                sources.Add(DateOffset.SourceOf(gen.Attrs));
            }
        }

        void VisitCase(Case c)
        {
            foreach (CasePart part in c.Parts)
            {
                if (part.Gen is not null)
                {
                    Visit(part.Gen);
                }
                else if (part.Mix is not null)
                {
                    foreach (Case inner in part.Mix.Cases)
                    {
                        VisitCase(inner);
                    }
                }
                else if (part.SwitchSpec is not null)
                {
                    VisitSwitch(part.SwitchSpec);
                }
            }
        }

        void VisitSwitch(Switch sw)
        {
            foreach (SwitchEntry entry in sw.Entries)
            {
                VisitCase(entry.Value);
            }

            if (sw.Fallback is not null)
            {
                VisitCase(sw.Fallback);
            }
        }

        foreach (SequenceSpec spec in specs)
        {
            Visit(spec.Gen);
            foreach (Branch branch in spec.Branches ?? Array.Empty<Branch>())
            {
                Visit(branch.Gen);
            }

            foreach (Case c in spec.Mix?.Cases ?? Array.Empty<Case>())
            {
                VisitCase(c);
            }

            if (spec.SwitchSpec is not null)
            {
                VisitSwitch(spec.SwitchSpec);
            }

            // A member of a per-row pool may measure from a column of its row — the visit after
            // the patient's own admission — so that column has to keep its instants too.
            if (spec.RowPool is not null)
            {
                sources.UnionWith(Measured(spec.RowPool.Body.Sequences));
            }
        }

        return sources;
    }

    /// <summary>
    /// The fields of <paramref name="pool"/> that <paramref name="measured"/> reads through the
    /// references among <paramref name="specs"/>: with <c>&lt;gen type="pool" value="Doctors"/&gt;</c>
    /// named <c>Doc</c>, the column <c>Doc.hired</c> is the field <c>hired</c>.
    /// </summary>
    internal static HashSet<string> MeasuredFields(
        string pool, IEnumerable<SequenceSpec> specs, IReadOnlySet<string> measured)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (SequenceSpec spec in specs)
        {
            if (spec.Gen is not { Type: "pool" } gen || (gen.Attr("value") ?? "").Trim() != pool)
            {
                continue;
            }

            string prefix = spec.Name + ".";
            fields.UnionWith(measured
                .Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
                .Select(name => name[prefix.Length..]));
        }

        return fields;
    }

    /// <summary>
    /// For each run-wide pool, the fields measured from by the rows (<paramref name="specs"/>), by
    /// the pools built inside the rows, and by the pools declared below it. Worked from the last pool
    /// up, because a pool sees only the ones above it.
    /// </summary>
    internal static IReadOnlyDictionary<string, HashSet<string>> MeasuredPoolFields(
        IReadOnlyList<PoolSpec> pools, IReadOnlyList<SequenceSpec> specs)
    {
        HashSet<string> inRows = Measured(specs);
        var readers = new List<(IReadOnlyList<SequenceSpec> Specs, HashSet<string> Measured)>
        {
            (specs, inRows),
        };
        foreach (SequenceSpec spec in specs)
        {
            if (spec.RowPool is { } rowPool)
            {
                HashSet<string> own = Measured(rowPool.Body.Sequences);
                own.UnionWith(MeasuredFields(rowPool.Name, specs, inRows));
                readers.Add((rowPool.Body.Sequences, own));
            }
        }

        var wanted = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (PoolSpec pool in pools.Reverse())
        {
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach ((IReadOnlyList<SequenceSpec> readerSpecs, HashSet<string> measured) in readers)
            {
                fields.UnionWith(MeasuredFields(pool.Name, readerSpecs, measured));
            }

            wanted[pool.Name] = fields;
            HashSet<string> inside = Measured(pool.Sequences);
            inside.UnionWith(fields);
            readers.Add((pool.Sequences, inside));
        }

        return wanted;
    }

    /// <summary>
    /// One instant per value built: a builder that made no date wrote none, and its cells are texts.
    /// </summary>
    internal static void Fill(List<long?>? instants, int count)
    {
        while (instants is not null && instants.Count < count)
        {
            instants.Add(null);
        }
    }

    /// <summary>
    /// The instants laid over the real rows exactly as the values are: a filtered column builds
    /// compacted and is spread afterwards, and an offset must not measure row 3 from row 1's date.
    /// </summary>
    internal static long?[] Over(IReadOnlyList<int> rows, IReadOnlyList<long?> built, int count)
    {
        var over = new long?[count];
        for (int at = 0; at < rows.Count && at < built.Count; at++)
        {
            over[rows[at]] = built[at];
        }

        return over;
    }
}

/// <summary>
/// Where the builder of one sequence puts the dates of its cells: those of the sequence's own value
/// and of each named field, and only of the ones measured from.
/// </summary>
internal sealed class DateKeeper
{
    private readonly IReadOnlySet<string> _columns;
    private readonly string _name;

    internal DateKeeper(IReadOnlySet<string> columns, string name)
    {
        _columns = columns;
        _name = name;
    }

    /// <summary>The dates behind the sequence's own value, one per row built.</summary>
    internal List<long?>? Value { get; private set; }

    /// <summary>The same for each named field that is measured from.</summary>
    internal Dictionary<string, List<long?>> Fields { get; } = new(StringComparer.Ordinal);

    /// <summary>What to hand the generator that makes the sequence's own value.</summary>
    internal List<long?>? OfValue() => Value = _columns.Contains(_name) ? new List<long?>() : null;

    /// <summary>What to hand a named field's generator.</summary>
    internal List<long?>? OfField(string field)
    {
        if (!_columns.Contains($"{_name}.{field}"))
        {
            return null;
        }

        var dates = new List<long?>();
        Fields[field] = dates;
        return dates;
    }

    /// <summary>Publish what was kept beside the columns of the rows built.</summary>
    internal void Publish(IDictionary<string, long?[]> instants, IReadOnlyList<int> rows, int count)
    {
        if (Value is not null)
        {
            instants[_name] = Instants.Over(rows, Value, count);
        }

        foreach ((string field, List<long?> dates) in Fields)
        {
            instants[$"{_name}.{field}"] = Instants.Over(rows, dates, count);
        }
    }
}
