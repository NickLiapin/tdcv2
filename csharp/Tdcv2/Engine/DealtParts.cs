using System.Globalization;
using System.Text;
using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>What one part of a cell was dealt.</summary>
/// <param name="Pick">
/// The case of a mix, the length group of a number or the length of a list; null when none was dealt.
/// </param>
/// <param name="Text">What a generator printed; empty for a mix.</param>
/// <param name="Held">
/// What its elements were dealt, worked out when asked; null when nothing was.
/// </param>
internal readonly record struct DealtPart(
    int? Pick, string Text, Func<IReadOnlyList<HeldElement>?>? Held = null)
{
    /// <summary>What a redraw of the part keeps.</summary>
    internal Stays Stays => new(Pick, Held?.Invoke());
}

/// <summary>One part of a cell on the way its row took through the cases.</summary>
/// <param name="Gen">Null for a part that is a text.</param>
/// <param name="Dealt">What the generator was dealt; empty for a text.</param>
/// <param name="Text">The text as it is written, or what the generator printed.</param>
/// <param name="Sole">Is the generator the whole of the value?</param>
internal readonly record struct CellPart(Gen? Gen, DealtPart Dealt, string Text, bool Sole)
{
    /// <summary>
    /// How loose the part is. Beside other parts, one that <c>missing=</c> left blank stays blank, and
    /// one that decides by its own value whether it goes missing stays as it was: no text of the whole
    /// cell would say that the share has moved.
    /// </summary>
    internal Firmness FirmnessBy(Func<Gen, Firmness> firmnessOf) =>
        Gen is null
        || (!Sole
            && (DistinctRepair.MissingTextOf(Gen)(Text)
                || BoundColumns.ReadsOwnValue(Gen.Attr("missing_when"))))
            ? Firmness.Fixed
            : firmnessOf(Gen);
}

/// <summary>The parts of one cell.</summary>
/// <param name="Cases">
/// The case each <c>&lt;mix&gt;</c> on the way dealt the row. Which one it is, is a share.
/// </param>
internal sealed record CellParts(IReadOnlyList<CellPart> Parts, IReadOnlyList<int?> Cases)
{
    /// <summary>How loose the loosest generator of the cell is.</summary>
    internal Firmness Loosest(Func<Gen, Firmness> firmnessOf) =>
        Parts.Select(part => part.FirmnessBy(firmnessOf))
            .Aggregate(Firmness.Fixed, DistinctShares.Least);

    /// <summary>
    /// What the cell keeps when its loosest parts are drawn again, as a key: cells alike in it may
    /// print alike.
    /// </summary>
    internal string Kept(Func<Gen, Firmness> firmnessOf)
    {
        Firmness loose = Loosest(firmnessOf);
        var key = new StringBuilder();
        foreach (int? dealt in Cases)
        {
            key.Append(CultureInfo.InvariantCulture, $"{dealt}/");
        }

        foreach (CellPart part in Parts)
        {
            // The length first, so that no text can pass for the seam after it.
            bool again = part.Gen is not null && part.FirmnessBy(firmnessOf) == loose;
            string stays = again ? part.Dealt.Stays.Key : part.Text;
            key.Append(
                CultureInfo.InvariantCulture, $"{(again ? "#" : "")}{stays.Length}:{stays}");
        }

        return key.ToString();
    }
}

/// <summary>A cell of several parts, drawn again without moving a share.</summary>
/// <remarks>
/// <para>
/// A <c>&lt;case&gt;</c> may put a list beside a number: <c>a7</c>. When a <c>&lt;distinct&gt;</c> or
/// a <c>&lt;uniq&gt;</c> finds that text taken, any other number is as good, and any other word is
/// not: the word was dealt, and so were the case of a nested <c>&lt;mix&gt;</c>, the length of a
/// number and the place of a counter. So the loosest parts of the cell are drawn again
/// (<see cref="Firmness"/> says how loose), and the others print what they printed.
/// </para>
/// <para>
/// For that a column remembers, row by row, what its parts were dealt: a flat list in the order the
/// config writes them, one <see cref="DealtPart"/> for each <c>&lt;mix&gt;</c> and each
/// <c>&lt;gen&gt;</c> the row came through. The streaming engines work it out when asked; the
/// in-memory one notes it down while it builds, and only for the members of a <c>&lt;distinct&gt;</c>
/// or a <c>&lt;uniq&gt;</c> that have such a cell.
/// </para>
/// </remarks>
internal static class DealtParts
{
    /// <summary>Does a cell of this member have parts to tell apart?</summary>
    internal static bool TellsParts(SequenceSpec spec, MemoryEngine.Ctx ctx) =>
        spec.Mix is { } mix ? mix.Cases.Any(body => BodyTellsParts(body, ctx))
        : spec.SwitchSpec is { } sw
            && Enumerable.Range(0, SwitchBranches.Count(sw))
                .Any(k => BodyTellsParts(SwitchBranches.Body(sw, k), ctx));

    private static bool BodyTellsParts(Case body, MemoryEngine.Ctx ctx)
    {
        List<CasePart> drawn = body.Parts.Where(part => part.Text is null).ToList();
        return drawn.Count == 1
            ? drawn[0].Gen is not { } gen
                || DistinctShares.PickDeckOf(gen, "") is not null
                || HeldElements.DealsTo(gen, ctx)
            : drawn.Count > 1;
    }

    /// <summary>
    /// The parts of the cell a row was <paramref name="dealt"/>; <paramref name="subject"/> reads a
    /// column of that row.
    /// </summary>
    internal static CellParts Of(
        SequenceSpec spec, IReadOnlyList<DealtPart> dealt, Func<string, string> subject)
    {
        var parts = new List<CellPart>();
        var cases = new List<int?>();
        int next = 0;
        FollowMix(spec.Mix, true);
        FollowSwitch(spec.SwitchSpec, true);
        return new CellParts(parts, cases);

        void FollowMix(Mix? mix, bool sole)
        {
            if (mix is null)
            {
                return;
            }

            int? pick = dealt[next++].Pick;
            cases.Add(pick);
            if (pick is { } c)
            {
                FollowBody(mix.Cases[c], sole);
            }
        }

        void FollowSwitch(Switch? sw, bool sole)
        {
            if (sw is not null && SwitchBranches.Of(sw)(subject(sw.On)) is >= 0 and var branch)
            {
                FollowBody(SwitchBranches.Body(sw, branch), sole);
            }
        }

        void FollowBody(Case body, bool sole)
        {
            foreach (CasePart part in body.Parts)
            {
                bool whole = sole && ListItems.IsSolePart(body, part);
                if (part.Text is not null)
                {
                    parts.Add(new CellPart(null, default, part.Text, false));
                }
                else if (part.Gen is not null)
                {
                    DealtPart made = dealt[next++];
                    parts.Add(new CellPart(part.Gen, made, made.Text, whole));
                }
                else
                {
                    FollowMix(part.Mix, whole);
                    FollowSwitch(part.SwitchSpec, whole);
                }
            }
        }
    }
}
