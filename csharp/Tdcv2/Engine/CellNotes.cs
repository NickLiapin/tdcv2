using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// What a build says about each of its cells beside the text: what joins the list the cell holds
/// (<see cref="ListItems"/>), the date it was printed from (<see cref="Engine.Instants"/>), and what
/// each part of it was dealt (<see cref="DealtParts"/>).
/// </summary>
/// <remarks>
/// A <c>&lt;mix&gt;</c> and a <c>&lt;switch&gt;</c> hand their cells up through as many levels as
/// the config nests them, and the notes travel the same way. The first two belong to a cell only when
/// ONE part made the whole of it; the last collects every part. A note nobody asked for is not
/// collected.
/// </remarks>
internal sealed class CellNotes
{
    private CellNotes(string?[]? separators, long?[]? instants, List<DealtPart>[]? dealt)
    {
        Separators = separators;
        Instants = instants;
        Dealt = dealt;
    }

    internal string?[]? Separators { get; }

    internal long?[]? Instants { get; }

    internal List<DealtPart>[]? Dealt { get; }

    /// <summary>Empty notes of the kinds asked for; nothing when none is.</summary>
    internal static CellNotes? Of(int count, bool lists, bool dates, bool parts = false) =>
        lists || dates || parts
            ? new CellNotes(
                lists ? new string?[count] : null,
                dates ? new long?[count] : null,
                parts ? Enumerable.Range(0, count).Select(_ => new List<DealtPart>()).ToArray() : null)
            : null;

    /// <summary>Empty notes of the same kinds for <paramref name="count"/> cells.</summary>
    internal CellNotes Fresh(int count) =>
        Of(count, Separators is not null, Instants is not null, Dealt is not null)!;

    /// <summary>
    /// The notes for one part of these cells: all of them for the <paramref name="sole"/> part of the
    /// value; any other says only what it was dealt.
    /// </summary>
    internal CellNotes? OfPart(bool sole) =>
        sole ? this : Dealt is null ? null : new CellNotes(null, null, Dealt);

    /// <summary>Say of every cell that <paramref name="gen"/> made it, alone.</summary>
    internal void Made(Gen gen, List<long?>? dates)
    {
        if (Separators is not null)
        {
            Array.Fill(Separators, ListItems.SeparatorOf(gen));
        }

        for (int i = 0; Instants is not null && dates is not null && i < dates.Count; i++)
        {
            Instants[i] = dates[i];
        }
    }

    /// <summary>What <paramref name="from"/> says of cell <paramref name="i"/> is said of cell <paramref name="at"/>.</summary>
    internal void Take(int at, CellNotes? from, int i)
    {
        if (Separators is not null)
        {
            Separators[at] = from?.Separators?[i];
        }

        if (Instants is not null)
        {
            Instants[at] = from?.Instants?[i];
        }

        if (from?.Dealt is { } dealt)
        {
            Dealt?[at].AddRange(dealt[i]);
        }
    }
}
