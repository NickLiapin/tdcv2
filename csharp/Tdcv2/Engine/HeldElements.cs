using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Engine;

/// <summary>What the elements of a cell were dealt, for a cell that is drawn again.</summary>
/// <remarks>
/// <para>
/// Two generators deal a share to each value they draw: a weighted choice in an
/// <c>advanced_regex</c>, <c>(?%{70:RU;30:US})-[0-9]</c>, and the length groups of a number in a list
/// (<see cref="RepeatShares"/>). When a <c>&lt;distinct&gt;</c> or a <c>&lt;uniq&gt;</c> finds the
/// text of a cell taken, the digits may be drawn again and the share may not. So the generator that
/// draws the cell again is told what each of its elements was dealt (<see cref="Gen.Held"/>): the
/// branches, or the length group.
/// </para>
/// <para>
/// It is worked out when a cell is drawn again and not before: most columns never need it. A length
/// group follows from the element's number alone; the branches of a pattern do not, since which rows
/// reach a choice under a repeat is decided by the rows above, and the column is walked once more.
/// The port of the reference's <c>sequence/held-elements.ts</c>.
/// </para>
/// </remarks>
internal static class HeldElements
{
    /// <summary>Does this generator deal a share to its elements?</summary>
    internal static bool DealsTo(Gen gen) =>
        gen.Type == "advanced_regex"
            ? AdvancedRegexGen.HasWeightedChoice(gen.Attr("value") ?? "")
            : gen.Type == "number"
                && Repeat.Parse(gen.Attrs) is not null
                && NumberGen.WeightedLengthChoices(gen.Attrs) is { Count: > 1 };

    /// <summary>
    /// What the elements of the cell at a place were dealt; null for any other generator.
    /// </summary>
    /// <param name="gen">The generator of the column whose cells are drawn again.</param>
    /// <param name="stream">
    /// The column: its places are numbered as its decks number them, and it holds the lengths of a
    /// list when something wider dealt them.
    /// </param>
    /// <param name="regexMaxLength">The document's own limit on a pattern.</param>
    internal static Func<int, IReadOnlyList<HeldElement>>? Of(
        Gen gen, PerRow.Stream stream, int regexMaxLength)
    {
        if (!DealsTo(gen))
        {
            return null;
        }

        Repeat.Spec? repeat = Repeat.Parse(gen.Attrs);
        Gen single = repeat is null ? gen : new Gen(gen.Type, Repeat.Without(gen.Attrs));
        Repeat.ILengths? deal = repeat is { } list
            ? stream.Lengths ?? Repeat.DealOf(list, stream.Seed, stream.Id)
            : null;
        if (RepeatShares.LengthGroupAt(single, stream.Seed, stream.Id) is { } groupAt)
        {
            return place =>
            {
                (int keep, long start) = deal!.At(place);
                var held = new HeldElement[keep];
                for (int k = 0; k < keep; k++)
                {
                    Gen group = groupAt(start + k);
                    held[k] = new HeldElement(group, null, group.Attr("length") ?? "");
                }

                return held;
            };
        }

        if (RepeatShares.ElementWalks(single, regexMaxLength, stream.Seed, stream.Id)
            is not { } walks)
        {
            return null;
        }

        var known = new List<IReadOnlyList<HeldElement>>();
        return place =>
        {
            lock (known)
            {
                while (known.Count <= place)
                {
                    int row = stream.RowAt(known.Count);
                    var held = new HeldElement[deal?.KeepAt(known.Count) ?? 1];
                    for (int k = 0; k < held.Length; k++)
                    {
                        IElementWalk walk = walks();
                        walk.Draw(Seekable.Generator(
                            stream.Seed, repeat is null ? stream.Id : $"{stream.Id}#e{k}", row));
                        held[k] = new HeldElement(null, walk, walk.Path);
                    }

                    known.Add(held);
                }

                return known[place];
            }
        };
    }

    /// <summary>The same for cells alike in what their elements were dealt.</summary>
    internal static string KeyOf(IReadOnlyList<HeldElement>? held) =>
        held is null ? "" : string.Join(";", held.Select(element => element.Key));
}
