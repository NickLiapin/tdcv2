using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// How firmly a cell stands where another one of its row holds the same text. The least firm is
/// drawn again first.
/// </summary>
internal enum Firmness
{
    /// <summary>It belongs to its row, a fellow member answers to it, or it has nothing else to be.</summary>
    Fixed,

    /// <summary>It is a card of a deck, and its share would move.</summary>
    Dealt,

    /// <summary>
    /// One of many plain values, each as frequent as the next: a redraw moves two counts by one.
    /// </summary>
    Even,

    /// <summary>
    /// It holds no share, and any other draw is as good: the one kind of cell a <c>&lt;uniq&gt;</c>
    /// draws again.
    /// </summary>
    Drawn,
}

/// <summary>What a cell drawn again keeps of what its row was dealt.</summary>
internal enum Keep
{
    Nothing,

    /// <summary>The case its mix dealt the row, or the length, of a number or of a list.</summary>
    Pick,

    /// <summary>Every part of it but the loosest (<see cref="DealtParts"/>).</summary>
    Dealt,
}

/// <summary>One member's cell on one row of a <c>&lt;distinct&gt;</c>.</summary>
/// <param name="Value">What the row holds; empty for a blank.</param>
/// <param name="Firmness">How firmly it stands.</param>
/// <param name="Missed">Is this the text of <c>missing=</c>?</param>
/// <param name="Keeps">The most a redraw of it can keep and still print another text.</param>
/// <param name="Redraw">
/// Draws the cell again and keeps that much. The attempt, 1 and up, names the stream it draws on.
/// </param>
/// <param name="Refuse">The refusal after so many attempts.</param>
internal sealed record RowCell(
    string Value,
    Firmness Firmness,
    Func<string, bool> Missed,
    Keep Keeps,
    Func<int, Keep, DrawnCell> Redraw,
    Func<int, Exception> Refuse);

/// <summary>
/// The one loop behind every <c>&lt;distinct&gt;</c>: settle a cell against what its row already
/// holds.
/// </summary>
/// <remarks>
/// <para>
/// Four places repair a row — the fields of a compound and the members of an env-level group, each
/// on the in-memory and on the streaming engines — and a list under <c>distinct="true"</c> repairs
/// its elements the same way. They read different streams and refuse in different words; the rule is
/// here, once.
/// </para>
/// <para>
/// The rule about blanks is the part worth stating. <b>A blank is not a value</b>, so two of them on
/// a row do not collide, wherever they came from: <c>parent=</c>, a <c>&lt;switch&gt;</c> with no
/// match, <c>missing=</c>. And <c>missing=</c> keeps its share only if a redraw cannot move it: the
/// cell that collided held a value, so a redraw that <c>missing=</c> blanked is no answer and the
/// next attempt is asked. Counted as a collision instead, two members blank on 60% of rows came out
/// blank on 60% and 28%, and a pair blank on the same condition stopped the run.
/// </para>
/// </remarks>
internal static class DistinctRepair
{
    /// <summary>Redraws that gave a value, all of them taken, before a <c>&lt;distinct&gt;</c> cell is given up.</summary>
    internal const int Fuse = 1000;

    /// <summary>Redraws a drawn cell is given before the others are asked to make room for it.</summary>
    private const int FirstTries = 100;

    /// <summary>
    /// Redraws for each text seen that bring no other one, before a cell that can keep less gives up.
    /// </summary>
    /// <remarks>
    /// Two words and no third are plain after a hundred; a thousand on every such row would take
    /// minutes.
    /// </remarks>
    private const int Patience = 50;

    /// <summary>Redraws of any kind.</summary>
    /// <remarks>
    /// Only <c>missing=</c> close to 1 comes near it: an attempt it blanked says nothing about
    /// whether the source has another value, so those are not counted against the fuse.
    /// </remarks>
    internal const int Attempts = 100_000;

    /// <summary>
    /// What <c>missing=</c> prints in a cell these generators fill on their own — its token, after
    /// <c>mask=</c> and <c>case=</c> had their turn at it.
    /// </summary>
    internal static Func<string, bool> MissingTextOf(params Gen?[] gens)
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        foreach (Gen? gen in gens)
        {
            if (gen is null || Imperfections.ParseMissing(gen.Attrs) is not { Probability: > 0 } missing)
            {
                continue;
            }

            gen.Attrs.TryGetValue("mask", out string? mask);
            gen.Attrs.TryGetValue("case", out string? kase);
            texts.Add(Transforms.FormatCell(mask, kase, missing.Token));
        }

        return texts.Count == 0 ? _ => false : texts.Contains;
    }

    /// <summary>The generators that can fill a whole cell of this member of a group, whatever its shape.</summary>
    internal static Gen?[] CellGens(SequenceSpec spec)
    {
        var gens = new List<Gen?> { spec.Gen, ListItems.SoleItem(spec.Items) };
        gens.AddRange((spec.Branches ?? Array.Empty<Branch>()).Select(branch => branch.Gen));
        gens.AddRange(OfMix(spec.Mix));
        gens.AddRange(OfSwitch(spec.SwitchSpec));
        return gens.ToArray();
    }

    private static IEnumerable<Gen?> OfMix(Mix? mix) =>
        mix is null ? Array.Empty<Gen?>() : mix.Cases.SelectMany(OfCase);

    private static IEnumerable<Gen?> OfSwitch(Switch? sw) =>
        sw is null
            ? Array.Empty<Gen?>()
            : sw.Entries.SelectMany(entry => OfCase(entry.Value))
                .Concat(sw.Fallback is null ? Array.Empty<Gen?>() : OfCase(sw.Fallback));

    private static IEnumerable<Gen?> OfCase(Case body)
    {
        CasePart? part = body.Parts.FirstOrDefault(p => ListItems.IsSolePart(body, p));
        return part is null ? Array.Empty<Gen?>()
            : part.Gen is not null ? new[] { part.Gen }
            : OfMix(part.Mix).Concat(OfSwitch(part.SwitchSpec));
    }

    /// <summary>Do two of these texts repeat? A blank repeats nothing.</summary>
    internal static bool RepeatsOnRow(IEnumerable<string?> values)
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        return values.Any(value => !string.IsNullOrEmpty(value) && !held.Add(value));
    }

    /// <summary>
    /// Settle a row: what each cell was drawn as again, null for one that keeps its value.
    /// </summary>
    /// <remarks>
    /// The firmest cell is settled first and the others make way, in the order they are declared. A
    /// cell that finds nothing else to be — one value in its source, a case of plain text — is then
    /// settled before all the others that can move, and they make way for it. Only when that has been
    /// tried too may a redraw keep less of what the row was dealt, a step at a time, and only when it
    /// keeps nothing is the row refused.
    /// </remarks>
    internal static DrawnCell?[] SettleRow(IReadOnlyList<RowCell> cells)
    {
        List<int> order = Enumerable.Range(0, cells.Count).OrderBy(m => cells[m].Firmness).ToList();
        var first = new HashSet<int>();
        Keep[] keeps = cells.Select(cell => cell.Keeps).ToArray();
        while (true)
        {
            (DrawnCell?[] drawn, int stuck, int tries) = SettleInOrder(cells, order, first, keeps);
            if (stuck < 0)
            {
                return drawn;
            }

            RowCell cell = cells[stuck];
            if (first.Add(stuck))
            {
                order.Remove(stuck);
                int ahead = cell.Firmness == Firmness.Fixed
                    ? 0
                    : order.TakeWhile(m => cells[m].Firmness == Firmness.Fixed).Count();
                order.Insert(ahead, stuck);
            }
            else if (keeps[stuck] > Keep.Nothing)
            {
                keeps[stuck]--;
            }
            else
            {
                throw cell.Refuse(tries);
            }
        }
    }

    /// <summary>
    /// One pass over a row: what was drawn, and the cell that found nothing in so many redraws, or −1.
    /// </summary>
    private static (DrawnCell?[] Drawn, int Stuck, int Tries) SettleInOrder(
        IReadOnlyList<RowCell> cells, List<int> order, HashSet<int> first, Keep[] keeps)
    {
        var drawn = new DrawnCell?[cells.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (int m in order)
        {
            RowCell cell = cells[m];
            string value = cell.Value;
            if (value.Length == 0 || cell.Missed(value))
            {
                continue;
            }

            if (seen.Contains(value))
            {
                Keep keep = keeps[m];
                // A share can sit on a value one draw in a hundred gives, and a drawn cell has no
                // such.
                int fuse = cell.Firmness == Firmness.Dealt || first.Contains(m) ? Fuse : FirstTries;
                (DrawnCell? fresh, int attempt) = RedrawFresh(
                    seen.Contains, cell.Missed, fuse, n => cell.Redraw(n, keep),
                    keep == Keep.Nothing ? null : Patience);
                if (fresh is not { } found)
                {
                    return (drawn, m, attempt);
                }

                drawn[m] = found;
                value = found.Value;
            }

            if (value.Length > 0)
            {
                seen.Add(value);
            }
        }

        return (drawn, -1, 0);
    }

    /// <summary>
    /// The first redraw that <c>missing=</c> left alone and <paramref name="taken"/> does not know,
    /// with its attempt; none, and how many were tried, when <paramref name="fuse"/> redraws that gave
    /// a value were all taken — or fewer, when <paramref name="patience"/> of them for each text they
    /// gave brought no other.
    /// </summary>
    internal static (DrawnCell? Drawn, int Attempt) RedrawFresh(
        Func<string, bool> taken, Func<string, bool> missed, int fuse, Func<int, DrawnCell> redraw,
        int? patience = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int since = 0;
        int tried = 0;
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            DrawnCell drawn = redraw(attempt);
            if (missed(drawn.Value))
            {
                continue;
            }

            if (!taken(drawn.Value))
            {
                return (drawn, attempt);
            }

            tried++;
            if (tried == fuse)
            {
                return (null, fuse);
            }

            if (patience is not { } wait)
            {
                continue;
            }

            since = seen.Add(drawn.Value) ? 0 : since + 1;
            if (since == wait * seen.Count)
            {
                return (null, attempt);
            }
        }

        return (null, Attempts);
    }
}
