using Tdcv2.Format;
using System.Collections.Concurrent;
using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// What a config-level <c>&lt;distinct&gt;</c> and a <c>&lt;uniq&gt;</c> need to know of a member to
/// draw its cell again.
/// </summary>
/// <remarks>
/// Every engine and both kinds of group ask the same questions — may this cell be drawn again, on
/// which stream, held to which case — so they are answered here, once.
/// </remarks>
internal static class GroupMembers
{
    /// <summary>The cell of a row drawn again, on the stream <paramref name="tag"/> names.</summary>
    /// <param name="keep">How much of what the row was dealt the redraw leaves as it is.</param>
    internal delegate DrawnCell CellRedraw(int row, string tag, Keep keep);

    /// <summary>What draws a cell again, on one row and off the stream of a name.</summary>
    /// <param name="Cell">One fresh value for a sequence of any shape: spec, stream, row, what stays.</param>
    /// <param name="Parts">
    /// A cell with the parts the second argument names as they were, and the others anew.
    /// </param>
    /// <param name="DealtOf">
    /// What the parts of a column's cells were dealt; null for a column that does not say.
    /// </param>
    internal sealed record Drawing(
        Func<SequenceSpec, string, int, Stays, DrawnCell> Cell,
        Func<CellParts, Func<CellPart, bool>, string, int, DrawnCell> Parts,
        Func<string, Func<int, IReadOnlyList<DealtPart>?>?> DealtOf);

    /// <summary>One member of a group: its column, and how a cell of it is drawn again.</summary>
    /// <param name="At">The column as it stood before the group; null on a row without a value.</param>
    /// <param name="Missed">Is this text what <c>missing=</c> leaves in its cell?</param>
    /// <param name="KeepsAt">The most a redraw of the cell can keep.</param>
    /// <param name="KeptAt">
    /// What the cell keeps when a <c>&lt;uniq&gt;</c> draws it again: cells alike in it have the same
    /// choice.
    /// </param>
    internal sealed record Member(
        string Name,
        SequenceSpec Spec,
        Func<int, string?> At,
        Func<string, bool> Missed,
        Func<int, Firmness> FirmnessAt,
        Func<int, Keep> KeepsAt,
        Func<int, string> KeptAt,
        CellRedraw Redraw);

    /// <summary>
    /// The members of <paramref name="group"/> that have a column, in the order of the config.
    /// </summary>
    /// <param name="columnOf">
    /// The columns a redraw reads, the members' own among them; null for a name that is no column.
    /// </param>
    /// <param name="ctx">The run, for the lists the members draw from.</param>
    internal static List<Member> Of(
        IReadOnlyList<string> group,
        IReadOnlyDictionary<string, SequenceSpec> byName,
        Func<string, Func<int, string?>?> columnOf,
        MemoryEngine.Ctx ctx,
        Func<SequenceSpec, DealtRows> dealtTo,
        Drawing drawing)
    {
        IReadOnlySet<string> read = DistinctShares.ReadByFellows(
            group.Where(byName.ContainsKey).Select(name => byName[name]).ToList(),
            ctx.Config.Inject);
        var members = new List<Member>();
        foreach (string name in group)
        {
            if (!byName.TryGetValue(name, out SequenceSpec? spec)
                || !MemoryEngine.IsScalarSpec(spec)
                || columnOf(name) is not { } column)
            {
                continue;
            }

            DealtRows dealt = dealtTo(spec);
            var cells = new Cells(
                spec,
                read.Contains(name),
                new DealtRows(
                    row => column(row) is null ? null : dealt.PickAt(row),
                    dealt.HeldAt is { } heldAt
                        ? row => column(row) is null ? null : heldAt(row)
                        : null),
                row => other => columnOf(other)?.Invoke(row) ?? "",
                ctx,
                drawing);
            members.Add(new Member(
                name,
                spec,
                column,
                DistinctRepair.MissingTextOf(DistinctRepair.CellGens(spec)),
                cells.FirmnessAt,
                cells.KeepsAt,
                cells.KeptAt,
                cells.Redraw));
        }

        return members;
    }

    /// <summary>What one member of a group answers about each of its cells.</summary>
    private sealed class Cells
    {
        private readonly SequenceSpec _spec;
        private readonly bool _read;
        private readonly DealtRows _dealt;
        private readonly Func<int, Func<string, string>> _subjectsAt;
        private readonly DistinctShares.Stands _stands;
        private readonly Func<Gen, Firmness> _firmnessOf;
        private readonly Drawing _drawing;
        private readonly Func<int, IReadOnlyList<DealtPart>?>? _dealtAt;

        /// <summary>The parts of the last cell asked for: a cell is drawn again many times.</summary>
        private LastCell _last = new(-1, null);

        internal Cells(
            SequenceSpec spec, bool read, DealtRows dealt,
            Func<int, Func<string, string>> subjectsAt, MemoryEngine.Ctx ctx, Drawing drawing)
        {
            _spec = spec;
            _read = read;
            _dealt = dealt;
            _subjectsAt = subjectsAt;
            _stands = DistinctShares.StandsOf(spec, read, ctx);
            var known = new ConcurrentDictionary<Gen, Firmness>();
            _firmnessOf = gen => known.GetOrAdd(gen, one => DistinctShares.FirmnessOf(one, ctx));
            _drawing = drawing;
            _dealtAt = DealtParts.TellsParts(spec, ctx) ? drawing.DealtOf(spec.Name) : null;
        }

        private sealed record LastCell(int Row, CellParts? Cell);

        internal Firmness FirmnessAt(int row)
        {
            if (_read || CellAt(row) is not { } cell)
            {
                return _stands(_dealt.PickAt(row), _subjectsAt(row));
            }

            // Which case a mix deals is a share, whatever stands in the case.
            return DistinctShares.Least(
                cell.Loosest(_firmnessOf), cell.Cases.Count > 0 ? Firmness.Dealt : Firmness.Fixed);
        }

        internal Keep KeepsAt(int row)
        {
            if (CellAt(row) is { } cell)
            {
                return cell.Loosest(_firmnessOf) > Firmness.Fixed ? Keep.Dealt : Keep.Nothing;
            }

            bool literal = _spec.Mix is { } mix
                && _dealt.PickAt(row) is { } pick
                && mix.Cases[pick].Parts.All(part => part.Gen is null);
            return literal || !_dealt.Any(row) ? Keep.Nothing : Keep.Pick;
        }

        internal string KeptAt(int row) =>
            CellAt(row) is { } cell ? cell.Kept(_firmnessOf) : _dealt.At(row).Key;

        internal DrawnCell Redraw(int row, string tag, Keep keep)
        {
            string stream = $"{_spec.Name}#{tag}";
            if (keep == Keep.Dealt && CellAt(row) is { } cell)
            {
                Firmness loose = cell.Loosest(_firmnessOf);
                return _drawing.Parts(
                    cell, part => part.FirmnessBy(_firmnessOf) < loose, stream, row);
            }

            return _drawing.Cell(
                _spec, stream, row, keep == Keep.Nothing ? default : _dealt.At(row));
        }

        /// <summary>The parts of the cell of this row; null when it has none to tell apart.</summary>
        private CellParts? CellAt(int row)
        {
            LastCell seen = _last;
            if (seen.Row != row)
            {
                seen = new LastCell(
                    row,
                    _dealtAt?.Invoke(row) is { } parts
                        ? DealtParts.Of(_spec, parts, _subjectsAt(row))
                        : null);
                _last = seen;
            }

            return seen.Cell;
        }
    }

    /// <summary>
    /// One field of a record, on the rows the record has: how a cell of it is drawn again.
    /// </summary>
    /// <param name="Dealt">By the place among the record's rows, as in <c>Redraw</c>.</param>
    internal sealed record RecordField(
        string Name,
        Func<string, bool> Missed,
        Firmness Firmness,
        DealtRows Dealt,
        CellRedraw Redraw,
        bool Flagged)
    {
        /// <summary>The most a redraw of the cell can keep.</summary>
        internal Keep KeepsAt(int k) => Dealt.Any(k) ? Keep.Pick : Keep.Nothing;
    }

    /// <summary>
    /// A cell with a flag column beside it stays: the flag says whether THIS draw was an anomaly.
    /// </summary>
    internal static bool HasFlag(Gen? gen) => !Whitespace.IsBlank(gen?.Attr("anomaly_flag"));

    /// <summary>
    /// The cells of a <c>&lt;uniq&gt;</c> group; <paramref name="rowOf"/> names the row of each place.
    /// </summary>
    internal static UniqCells CellsOf(IReadOnlyList<Member> members, Func<int, int> rowOf)
    {
        bool[] flagged = members
            .Select(member => DistinctRepair.CellGens(member.Spec).Any(HasFlag))
            .ToArray();
        string At(int m, int k) => members[m].At(rowOf(k)) ?? "";
        return new UniqCells(
            At,
            (m, k) => !flagged[m]
                && At(m, k) is { Length: > 0 } value
                && !members[m].Missed(value)
                && members[m].FirmnessAt(rowOf(k)) == Firmness.Drawn,
            (m, k) => members[m].KeptAt(rowOf(k)),
            (m, k, attempt) => UnlessBlank(
                members[m].Redraw(rowOf(k), $"uq{attempt}", Keep.Dealt), members[m].Missed));
    }

    /// <summary>
    /// The cells of a record under <c>uniq="true"</c>; <paramref name="kept"/> marks the fields that
    /// belong to their rows.
    /// </summary>
    internal static UniqCells CellsOfRecord(
        IReadOnlyList<RecordField> fields, IReadOnlyList<IReadOnlyList<string>> columns,
        IReadOnlyList<bool> kept) =>
        new(
            (m, k) => columns[m][k],
            (m, k) => fields[m] is { Firmness: Firmness.Drawn, Flagged: false } field
                && !kept[m]
                && columns[m][k] is { Length: > 0 } value
                && !field.Missed(value),
            (m, k) => fields[m].Dealt.At(k).Key,
            (m, k, attempt) =>
                UnlessBlank(fields[m].Redraw(k, $"uq{attempt}", Keep.Pick), fields[m].Missed));

    private static DrawnCell? UnlessBlank(DrawnCell cell, Func<string, bool> missed) =>
        cell.Value.Length == 0 || missed(cell.Value) ? null : cell;
}
