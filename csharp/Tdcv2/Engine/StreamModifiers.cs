using Tdcv2.Generators;
using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// A column as it is drawn: single values, or the lists of a column with <c>repeat=</c>.
/// </summary>
/// <param name="Column">Null for a column of lists.</param>
/// <param name="ListAt">
/// Null for a column of single values; answers null on a row without one.
/// </param>
/// <param name="Dates">The date behind each row's cell; null when the column can print none.</param>
/// <param name="PickAt">See <see cref="StreamEngine.Built"/>.</param>
internal sealed record RawColumn(
    StreamEngine.Column? Column, Func<int, Modifiers.RawList?>? ListAt = null,
    ParentCapable? Parent = null, Func<int, long?>? Dates = null, Func<int, int?>? PickAt = null)
{
    internal static RawColumn OfLists(Func<int, Modifiers.RawList?> listAt) => new(null, listAt);
}

/// <summary>A column as it is printed.</summary>
/// <param name="Eligible">
/// Which rows <c>missing_when=</c> picked, where it asks about the value: <see cref="Fate.Eligible"/>;
/// null anywhere else.
/// </param>
internal sealed record FinishedColumn(
    StreamEngine.Column Column, string? FlagName = null, StreamEngine.Column? Flag = null,
    Func<int, long?>? Dates = null, Func<int, bool>? Eligible = null);

/// <summary>
/// <c>missing=</c>, <c>anomaly=</c> and the formatting for the streaming engines: a column finished a
/// row at a time, with its <c>anomaly_flag=</c> and its dates beside it.
/// </summary>
/// <remarks>
/// <para>
/// The decks are the ones the in-memory engine deals from (<see cref="Modifiers"/>). What a row needs
/// beside them is a number: its own in the group of rows the column has, or, under
/// <c>missing_when=</c>, how many of the rows above it the condition picked. That one is counted from
/// the first row, as the rows of an <c>if=</c> branch are, unless a deck answers it.
/// </para>
/// <para>The port of the reference's <c>sequence/stream-modifiers.ts</c>.</para>
/// </remarks>
internal static class StreamModifiers
{
    /// <summary>Where a column stands: its stream, its rows, and the columns beside it.</summary>
    /// <param name="Count">The run's rows.</param>
    /// <param name="Dealt">
    /// The columns whose deck answers a condition on them; null for any other name.
    /// </param>
    internal sealed record Place(
        string StreamId, string Seed, Domain Domain, int Count, StreamEngine.Reads Columns,
        Func<string, ParentCapable?> Dealt)
    {
        internal PerRow.Draws Key() => new(Seed, StreamId, true);
    }

    /// <summary>
    /// The column <paramref name="raw"/> with everything its generator does to a value once it is
    /// drawn.
    /// </summary>
    internal static FinishedColumn Finish(Gen gen, RawColumn raw, Place place)
    {
        Modifiers? own = Modifiers.Of(gen);
        if (Repeat.Parse(gen.Attrs) is { } spec)
        {
            return FinishedLists(gen, spec, own ?? Modifiers.None, raw.ListAt!, place);
        }

        StreamEngine.Column drawn = raw.Column!;
        return own is null ? new FinishedColumn(drawn, Dates: raw.Dates)
            : own.Deals ? FinishedValues(gen, own, drawn, raw.Dates, place)
            : new FinishedColumn(
                row => drawn(row) is { } text ? own.Format!(text) : null, Dates: raw.Dates);
    }

    /// <summary>One value and what it was dealt.</summary>
    private sealed record DealtValue(string Raw, Fate Fate);

    private static FinishedColumn FinishedValues(
        Gen gen, Modifiers own, StreamEngine.Column drawn, Func<int, long?>? dateOf, Place place)
    {
        Modifiers.FateDecks decks = own.DecksOf(place.Key);
        Domain domain = place.Domain;

        // A condition on the value asks for it before the cell does.
        Func<int, string?> rawAt = LastRow(row => drawn(row));
        bool IsSpiked(int row) =>
            own.Anomaly is not null && decks.Spiked(Math.Max(0, domain.PopIndexAt(row)));
        string? when = own.Missing?.When;
        Func<int, int>? picked = when is null
            ? null
            : PickedRows(
                when, place,
                row => rawAt(row) is { } text ? own.AfterSpike(text, IsSpiked(row)) : null);
        Func<int, DealtValue?> dealtAt = LastRow(row =>
        {
            // A row with no value has none to lose.
            if (rawAt(row) is not { } text)
            {
                return null;
            }

            bool blank = false;
            if (own.Missing is not null)
            {
                int number = picked is null ? domain.PopIndexAt(row) : picked(row);
                blank = number >= 0 && decks.Blank(number);
            }

            return new DealtValue(text, new Fate(IsSpiked(row), blank));
        });
        string? name = Modifiers.FlagNameOf(gen);
        return new FinishedColumn(
            row => dealtAt(row) is { } dealt ? own.Printed(dealt.Raw, dealt.Fate) : null,
            name,
            name is null
                ? null
                : row => dealtAt(row) is { } dealt
                    ? Modifiers.LabelOf(own.IsOutlier(dealt.Raw, dealt.Fate))
                    : null,
            dateOf is null
                ? null
                : row => dateOf(row) is not { } date ? null
                    : dealtAt(row)?.Fate.Blank == true ? Instants.NoDate
                    : date,
            picked is not null && BoundColumns.ReadsOwnValue(when) ? row => picked(row) >= 0 : null);
    }

    /// <summary>
    /// The rows <c>missing_when=</c> picks, numbered in the order of the file; −1 for the others.
    /// </summary>
    private static Func<int, int> PickedRows(
        string when, Place place, StreamEngine.Column valueAt)
    {
        Domain domain = place.Domain;
        StreamEngine.Reads columns = place.Columns;

        // A condition on one dealt list is answered by its deck, and nothing is counted.
        if (domain.Full
            && IfBranchValues.Of(
                new[] { new Branch(when, null!) }, 0,
                name => place.Dealt(name) is { Plain: true } subject ? subject.Values : null,
                columns.Has)
            is { } taken)
        {
            return place.Dealt(taken.On)!
                .Split(value => taken.Values.Contains(value) ? 0 : -1, 1)
                .Domain(0).PopIndexAt;
        }

        // Asked about every row, picked or not: the count keeps up with the reading, and a row is
        // tested once.
        bool own = BoundColumns.ReadsOwnValue(when);
        return Partition.Counted(
            row => domain.Has(row)
                && (own ? valueAt(row) : "") is { } value
                && MemoryEngine.MissingRowEligible(
                    when, columns.Has, columns.ValueAt, columns.ItemsAt, row, value)
                    ? 0
                    : -1,
            1, place.Count, false).Domain(0).PopIndexAt;
    }

    /// <summary>
    /// The lists of a column, whose elements are numbered by the slots its lengths deal gave the rows.
    /// </summary>
    private static FinishedColumn FinishedLists(
        Gen gen, Repeat.Spec spec, Modifiers own, Func<int, Modifiers.RawList?> listAt, Place place)
    {
        Modifiers.FateDecks decks = own.DecksOf(place.Key);
        Domain domain = place.Domain;
        Repeat.ILengths lengths =
            domain.Lengths ?? Repeat.DealOf(spec, place.Seed, place.StreamId);
        Func<int, Modifiers.FinishedList?> finishedAt = LastRow(row =>
        {
            if (listAt(row) is not { } drawn)
            {
                return null;
            }

            long start = own.Deals ? lengths.At(Math.Max(0, domain.PopIndexAt(row))).Start : 0;
            return own.FinishList(gen, spec, drawn, decks, start);
        });
        string? name = Modifiers.FlagNameOf(gen);
        return new FinishedColumn(
            row => finishedAt(row) is { } finished ? Repeat.Join(finished.Texts, spec) : null,
            name,
            name is null ? null : row => finishedAt(row)?.Labels(spec.Separator));
    }

    /// <summary>
    /// <paramref name="column"/> with the cell of each row, its label and its date read from the column
    /// that <paramref name="chosenAt"/> names for the row.
    /// </summary>
    internal static FinishedColumn Printing(
        FinishedColumn column, Func<int, FinishedColumn> chosenAt) =>
        column with
        {
            Column = row => chosenAt(row).Column(row),
            Flag = column.Flag is null ? null : row => chosenAt(row).Flag?.Invoke(row),
            Dates = column.Dates is null ? null : row => chosenAt(row).Dates?.Invoke(row),
        };

    /// <summary>What was answered about one row, swapped whole: another thread sees both or neither.</summary>
    private sealed record Answer<T>(int Row, T Value);

    /// <summary>
    /// <paramref name="of"/>, answering a repeat question about the last row from memory: the value, its
    /// flag, its date.
    /// </summary>
    private static Func<int, T> LastRow<T>(Func<int, T> of)
    {
        Answer<T>? last = null;
        return row =>
        {
            Answer<T>? seen = Volatile.Read(ref last);
            if (seen is null || seen.Row != row)
            {
                seen = new Answer<T>(row, of(row));
                Volatile.Write(ref last, seen);
            }

            return seen.Value;
        };
    }
}
