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
    /// <param name="keep">
    /// Holds the cell to the case, or to the length group, the row was dealt, so that the redraw moves
    /// no share.
    /// </param>
    internal delegate DrawnCell CellRedraw(int row, string tag, bool keep);

    /// <summary>
    /// One fresh value for a sequence of any shape, on one row and off the stream of this name.
    /// </summary>
    internal delegate DrawnCell Drawing(SequenceSpec spec, string stream, int row, int? pick);

    /// <summary>One member of a group: its column, and how a cell of it is drawn again.</summary>
    /// <param name="At">The column as it stood before the group; null on a row without a value.</param>
    /// <param name="Missed">Is this text what <c>missing=</c> leaves in its cell?</param>
    /// <param name="PickAt">
    /// The case, or the length group, a row was dealt; null when it was dealt none.
    /// </param>
    /// <param name="FreeAt">May a <c>&lt;uniq&gt;</c> draw this cell again?</param>
    internal sealed record Member(
        string Name,
        SequenceSpec Spec,
        Func<int, string?> At,
        Func<string, bool> Missed,
        Func<int, int?> PickAt,
        Func<int, Firmness> FirmnessAt,
        Func<int, bool> FreeAt,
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
        Func<SequenceSpec, Func<int, int?>> picksOf,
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

            DistinctShares.Stands stands = DistinctShares.StandsOf(spec, read.Contains(name), ctx);
            DistinctShares.Free free = DistinctShares.FreeToRedraw(spec, read.Contains(name), ctx);
            Func<int, int?> picks = picksOf(spec);
            int? PickAt(int row) => column(row) is null ? null : picks(row);
            Func<string, string> SubjectsAt(int row) =>
                other => columnOf(other)?.Invoke(row) ?? "";
            members.Add(new Member(
                name,
                spec,
                column,
                DistinctRepair.MissingTextOf(DistinctRepair.CellGens(spec)),
                PickAt,
                row => stands(PickAt(row), SubjectsAt(row)),
                row => free(PickAt(row), SubjectsAt(row)),
                (row, tag, keep) =>
                    drawing(spec, $"{name}#{tag}", row, keep ? PickAt(row) : null)));
        }

        return members;
    }

    /// <summary>
    /// One field of a record, on the rows the record has: how a cell of it is drawn again.
    /// </summary>
    /// <param name="Free">May a <c>uniq="true"</c> draw its cells again?</param>
    /// <param name="PickAt">By the place among the record's rows, as in <c>Redraw</c>.</param>
    internal sealed record RecordField(
        string Name,
        Func<string, bool> Missed,
        Firmness Firmness,
        bool Free,
        Func<int, int?> PickAt,
        CellRedraw Redraw,
        bool Flagged);

    /// <summary>
    /// A cell with a flag column beside it stays: the flag says whether THIS draw was an anomaly.
    /// </summary>
    internal static bool HasFlag(Gen? gen) => !string.IsNullOrWhiteSpace(gen?.Attr("anomaly_flag"));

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
                && members[m].FreeAt(rowOf(k)),
            (m, k) => members[m].PickAt(rowOf(k)),
            (m, k, attempt) => UnlessBlank(
                members[m].Redraw(rowOf(k), $"uq{attempt}", true), members[m].Missed));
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
            (m, k) => fields[m] is { Free: true, Flagged: false } field
                && !kept[m]
                && columns[m][k] is { Length: > 0 } value
                && !field.Missed(value),
            (m, k) => fields[m].PickAt(k),
            (m, k, attempt) =>
                UnlessBlank(fields[m].Redraw(k, $"uq{attempt}", true), fields[m].Missed));

    private static DrawnCell? UnlessBlank(DrawnCell cell, Func<string, bool> missed) =>
        cell.Value.Length == 0 || missed(cell.Value) ? null : cell;
}
