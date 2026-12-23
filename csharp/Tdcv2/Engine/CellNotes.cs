using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// What a build says about each of its cells beside the text: what joins the list the cell holds
/// (<see cref="ListItems"/>) and the date it was printed from (<see cref="Engine.Instants"/>).
/// </summary>
/// <remarks>
/// A <c>&lt;mix&gt;</c> and a <c>&lt;switch&gt;</c> hand their cells up through as many levels as
/// the config nests them, and both notes travel the same way: a note belongs to a cell only when ONE
/// part made the whole of it. A note nobody asked for is not collected.
/// </remarks>
internal sealed class CellNotes
{
    private CellNotes(int count, bool lists, bool dates)
    {
        Separators = lists ? new string?[count] : null;
        Instants = dates ? new long?[count] : null;
    }

    internal string?[]? Separators { get; }

    internal long?[]? Instants { get; }

    /// <summary>Empty notes of the kinds asked for; nothing when none is.</summary>
    internal static CellNotes? Of(int count, bool lists, bool dates) =>
        lists || dates ? new CellNotes(count, lists, dates) : null;

    /// <summary>Empty notes of the same kinds for <paramref name="count"/> cells.</summary>
    internal CellNotes Fresh(int count) => new(count, Separators is not null, Instants is not null);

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
    }
}
