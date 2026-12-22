using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;

namespace Tdcv2.Engine;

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
    private const int Fuse = 1000;

    /// <summary>Redraws of any kind.</summary>
    /// <remarks>
    /// Only <c>missing=</c> close to 1 comes near it: an attempt it blanked says nothing about
    /// whether the source has another value, so those are not counted against the fuse.
    /// </remarks>
    private const int Attempts = 100_000;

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

            string text = missing.Token;
            if (gen.Attrs.TryGetValue("mask", out string? mask))
            {
                text = Mask.Apply(mask, text);
            }

            if (gen.Attrs.TryGetValue("case", out string? kase) && Transforms.IsCaseTransform(kase))
            {
                text = Transforms.ApplyCase(kase, text);
            }

            texts.Add(text);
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

    /// <summary>
    /// The cell as its row keeps it: <paramref name="value"/>, or the first redraw nothing in
    /// <paramref name="seen"/> holds.
    /// </summary>
    /// <remarks>
    /// <paramref name="redraw"/> is told the attempt, 1 and up, which names the stream it draws on.
    /// <paramref name="seen"/> takes what was settled.
    /// </remarks>
    internal static string Settle(
        HashSet<string> seen,
        string value,
        Func<string, bool> missed,
        Func<int, string> redraw,
        Func<int, Exception> refuse)
    {
        if (value.Length == 0 || missed(value))
        {
            return value;
        }

        string settled = seen.Contains(value)
            ? RedrawFresh(seen.Contains, missed, Fuse, redraw, refuse).Value
            : value;
        if (settled.Length > 0)
        {
            seen.Add(settled);
        }

        return settled;
    }

    /// <summary>
    /// The first redraw that <c>missing=</c> left alone and <paramref name="taken"/> does not know,
    /// with its attempt.
    /// </summary>
    internal static (string Value, int Attempt) RedrawFresh(
        Func<string, bool> taken,
        Func<string, bool> missed,
        int fuse,
        Func<int, string> redraw,
        Func<int, Exception> refuse)
    {
        int tried = 0;
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            string value = redraw(attempt);
            if (missed(value))
            {
                continue;
            }

            if (!taken(value))
            {
                return (value, attempt);
            }

            tried++;
            if (tried == fuse)
            {
                throw refuse(fuse);
            }
        }

        throw refuse(Attempts);
    }
}
