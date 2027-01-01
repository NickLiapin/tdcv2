using Tdcv2.Distribution;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Engine;

/// <summary>
/// Which rows a streaming column is built over, and how they are numbered: all of them, the rows a
/// <c>parent=</c> value selects, a <c>&lt;mix&gt;</c> or <c>&lt;switch&gt;</c> case's, an
/// <c>if=</c> branch's.
/// </summary>
/// <remarks>
/// One rule for every one of them: a group's rows are numbered 0, 1, 2 … in the order of the file.
/// A share inside the group is dealt from a deck read at those numbers, so it is exact on every full
/// window of the group's rows as they stand in the file. The in-memory engine has the rows in hand
/// and gets the same numbers by counting them; here they come from a <see cref="Tally"/>.
/// </remarks>
/// <param name="Has">
/// Is this row one of them? Never counts, so a column that needs no number pays for none.
/// </param>
/// <param name="PopIndexAt">The row's number among them, in file order; −1 when it is not one of them.</param>
/// <param name="Size">
/// How many of the run's rows are in it. Reads the whole run where no deck answers it.
/// </param>
/// <param name="Full">Every row of the run is in it.</param>
/// <param name="WholeRun">
/// The column takes part in a uniq: its layouts are dealt whole-run
/// (<see cref="Deck.ForWholeRun"/>) over <c>Size()</c> rows. The one place a size is a layout input —
/// see <c>WholeRun</c> on the in-memory engine's context for why uniq keeps it.
/// </param>
/// <param name="Lengths">
/// The lengths of a <c>repeat=</c> column by the row's number here, when something wider than these
/// rows dealt them; null otherwise. See <see cref="PerRow.Stream"/>.
/// </param>
internal sealed record Domain(
    Func<int, bool> Has, Func<int, int> PopIndexAt, Func<int> Size, bool Full, bool WholeRun,
    Repeat.ILengths? Lengths = null)
{
    /// <summary>The whole run: every row is its own number.</summary>
    internal static Domain Whole(int count, bool wholeRun = false) =>
        new(_ => true, row => row, () => count, true, wholeRun);

    /// <summary>The rows a sequence applies to: every one, or the ones its <c>parent=</c> names.</summary>
    /// <param name="spec">The sequence.</param>
    /// <param name="parents">The columns above it that are dealt from a list.</param>
    /// <param name="isColumn">Is a column of this name declared above?</param>
    /// <param name="parentCell">
    /// What the parent of this name DREW on a row, null when it has nothing there (see
    /// <see cref="DrawnValues"/>).
    /// </param>
    /// <param name="count">The run's rows.</param>
    /// <param name="wholeRun">The column takes part in a uniq.</param>
    internal static Domain Of(
        SequenceSpec spec,
        IReadOnlyDictionary<string, ParentCapable> parents,
        Func<string, bool> isColumn,
        Func<string, Func<int, string?>> parentCell,
        int count,
        bool wholeRun)
    {
        if (string.IsNullOrEmpty(spec.Parent))
        {
            return Whole(count, wholeRun);
        }

        int dot = spec.Parent.IndexOf('.');
        string name = dot < 0 ? spec.Parent : spec.Parent[..dot];
        string? value = dot < 0 ? null : spec.Parent[(dot + 1)..];
        if (value is not null && parents.TryGetValue(name, out ParentCapable? dealt))
        {
            return dealt.RowsOf(value) with { WholeRun = wholeRun };
        }

        if (!isColumn(name))
        {
            throw StreamEngine.Unsupported(
                $"parent \"{name}\" (no column of that name is declared above)", spec.Name);
        }

        Func<int, string?> cellAt = parentCell(name);
        return Partition.Counted(
            row =>
            {
                string? cell = cellAt(row);
                return (value is null ? cell is not null : cell == value) ? 0 : -1;
            },
            1,
            count,
            wholeRun).Domain(0);
    }

    /// <summary>
    /// The rows of the domain by their numbers in it, which are asked for one after another.
    /// </summary>
    internal Func<int, int> RowsInTurn()
    {
        if (Full)
        {
            return place => place;
        }

        int next = 0;
        return _ =>
        {
            while (!Has(next))
            {
                next++;
            }

            return next++;
        };
    }

    /// <summary>
    /// The deck a layout over this domain is dealt from: in windows, whole-run inside a uniq, or
    /// together with the other members of a <c>&lt;distinct&gt;</c> (<paramref name="joint"/>).
    /// </summary>
    /// <remarks>
    /// Weights that cannot be dealt are refused here, not at the first row. A whole-run deck itself
    /// waits: how many rows it holds may be known only once every column above this one is settled.
    /// </remarks>
    internal Func<Deck> DeckOf(
        double[] weights, string seed, string streamId, JointDecks? joint = null)
    {
        if (!WholeRun)
        {
            Deck windowed =
                joint?.Of(seed, streamId) ?? Deck.Of(weights, Permute.Key(seed, streamId));
            return () => windowed;
        }

        Deck.ShapeOf(weights);
        Deck? whole = null;
        return () => whole ??= Deck.ForWholeRun(Size(), weights, seed, streamId);
    }
}

/// <summary>Rows split into parts, each part a domain of its own.</summary>
/// <param name="PartAt">The part a row belongs to, −1 for none.</param>
/// <param name="Domain">The rows of one part.</param>
internal sealed record Partition(Func<int, int> PartAt, Func<int, Domain> Domain)
{
    /// <summary>The parts of a domain by the card each of its rows is dealt.</summary>
    /// <param name="deckAt">The deck, built when a row first needs it.</param>
    /// <param name="over">The rows being split.</param>
    /// <param name="parts">How many parts there are.</param>
    /// <param name="partOf">The part of each card, −1 for none; null when a card is its own part.</param>
    internal static Partition Dealt(Func<Deck> deckAt, Domain over, int parts, int[]? partOf)
    {
        Tally? tally = null;
        Tally Counted() => tally ??= Tally.OfDeck(deckAt(), parts, partOf);
        int PartOf(int number)
        {
            int card = Counted().Card(number);
            return partOf is null ? card : partOf[card];
        }

        int PartAt(int row)
        {
            int number = over.PopIndexAt(row);
            return number < 0 ? -1 : PartOf(number);
        }

        long[]? sizes = null;
        return new Partition(PartAt, part => new Domain(
            row => PartAt(row) == part,
            row =>
            {
                int number = over.PopIndexAt(row);
                return number < 0 || PartOf(number) != part ? -1 : (int)Counted().Before(number);
            },
            () => (int)(sizes ??= Counted().Totals(over.Size()))[part],
            false,
            over.WholeRun));
    }

    /// <summary>
    /// The parts of the run by a question about each row, for a group no single deck decides: a
    /// condition on two columns, a subject that is a formula, a parent that is a number. Its rows
    /// are counted from the first one. There may be more parts than <paramref name="parts"/> says:
    /// a row may be the first to name one.
    /// </summary>
    internal static Partition Counted(Func<int, int> partAt, int parts, int count, bool wholeRun)
    {
        // The same row is asked about once for the branch it takes and once for its number. The row
        // and its part are kept as ONE number, the row in the upper half, so a second thread reading
        // a finished run never pairs one row with another's part.
        long last = -1L << 32;
        int Once(int row)
        {
            long seen = Volatile.Read(ref last);
            if ((int)(seen >> 32) == row)
            {
                return (int)seen;
            }

            int part = partAt(row);
            Volatile.Write(ref last, ((long)row << 32) | (uint)part);
            return part;
        }

        var tally = new Tally(parts, row => Once((int)row));
        long[]? sizes = null;
        return new Partition(Once, part => new Domain(
            row => Once(row) == part,
            row => Once(row) == part ? (int)tally.Before(row) : -1,
            () => (int)(sizes ??= tally.Totals(count))[part],
            false,
            wholeRun));
    }
}

/// <summary>
/// A column dealt from a list, as its children, a <c>&lt;switch&gt;</c> on it and an <c>if=</c>
/// about it see it.
/// </summary>
internal sealed class ParentCapable
{
    private readonly Func<Deck> _deckAt;
    private readonly Domain _over;
    private readonly Dictionary<string, Domain> _rows = new(StringComparer.Ordinal);

    internal ParentCapable(
        Func<Deck> deckAt, Domain over, IReadOnlyList<string> values, bool printsWhatItDrew)
    {
        _deckAt = deckAt;
        _over = over;
        Values = values;
        Plain = printsWhatItDrew && over.Full;
    }

    /// <summary>The list's values, in order.</summary>
    internal IReadOnlyList<string> Values { get; }

    /// <summary>
    /// Every row of the run prints exactly the value it was dealt — no <c>missing=</c>,
    /// <c>anomaly=</c>, <c>mask=</c> or <c>case=</c>, no parent of its own — so a question about the
    /// printed cell is a question about the list.
    /// </summary>
    internal bool Plain { get; }

    /// <summary>The same column, when what it prints is not always what it was dealt.</summary>
    internal ParentCapable Reworded() => new(_deckAt, _over, Values, false);

    /// <summary>
    /// The column's rows by the value dealt: <paramref name="partOf"/> puts a value into a part, −1
    /// for none.
    /// </summary>
    internal Partition Split(Func<string, int> partOf, int parts) =>
        Partition.Dealt(_deckAt, _over, parts, Values.Select(partOf).ToArray());

    /// <summary>
    /// The rows dealt <paramref name="value"/>, however many times the list writes it.
    /// </summary>
    internal Domain RowsOf(string value)
    {
        if (!_rows.TryGetValue(value, out Domain? domain))
        {
            domain = Split(v => v == value ? 0 : -1, 1).Domain(0);
            _rows[value] = domain;
        }

        return domain;
    }
}
