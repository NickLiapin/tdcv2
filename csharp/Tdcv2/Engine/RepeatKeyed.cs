using Tdcv2.Distribution;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Engine;

/// <summary>
/// <c>repeat=</c> built in memory the way the streaming engine builds it.
/// </summary>
/// <remarks>
/// A repeating column has two deals, not one. How MANY values a row keeps is dealt from the
/// lengths deck (<c>#replen</c>, see <see cref="Repeat.DealOf"/>), by the row's number in its
/// group. What those values ARE then depends on the generator: a list is dealt from a values deck
/// over the slot space and read at the row's slots — and so is a pack whose body keeps a share —
/// while anything drawn takes one seekable sub-stream per element, <c>#e0</c>, <c>#e1</c>, and so
/// on, with whatever share it declares dealt over the slots (see <see cref="RepeatShares"/>).
/// <para>
/// Both halves are keyed by <c>(seed, streamId)</c> and mirror the reference's
/// <c>repeat-keyed.ts</c>. A build with nothing to key by — an inline generator inside a pack
/// body — is handed a key drawn from its PRNG (see <see cref="PerRow.LayoutDraws"/>) and takes the
/// same road.
/// </para>
/// <para>
/// Every method here answers with the elements as they were drawn, a position at a time and in
/// order. What happens to them afterwards is in <see cref="Modifiers"/>.
/// </para>
/// </remarks>
internal static class RepeatKeyed
{
    /// <summary>
    /// What one element of a repeating column is built from: the generator that draws it, the row it
    /// stands on, its own stream and the draws of it.
    /// </summary>
    internal readonly record struct Element(Gen Gen, int Row, string StreamId, Sfc32 Prng);

    /// <summary>
    /// A repeating column of DRAWN values.
    /// </summary>
    /// <remarks>
    /// Element k of a row comes off the row's own <c>#e{k}</c> stream, so the row still resolves
    /// alone — which is also what lets a worker render a range of rows without seeing the rest.
    /// </remarks>
    /// <param name="rowAt">The row of the run behind a position.</param>
    internal static Func<int, Modifiers.RawList> OfDraws(
        Gen gen, Repeat.ILengths deal, Func<int, int> rowAt, PerRow.Draws key, int regexMaxLength,
        Func<Element, string> build)
    {
        Gen single = new(gen.Type, Repeat.Without(gen.Attrs));
        Func<long, Gen>? groupAt = RepeatShares.LengthGroupAt(single, key.Seed, key.Id);
        Func<IElementWalk>? walks =
            RepeatShares.ElementWalks(single, regexMaxLength, key.Seed, key.Id);
        return position =>
        {
            int row = rowAt(position);
            (int keep, long start) =
                groupAt is null ? (deal.KeepAt(position), 0) : deal.At(position);
            var elements = new Gen[keep];
            for (int k = 0; k < keep; k++)
            {
                HeldElement? dealt = gen.Held?[k];
                Gen own = dealt?.Gen ?? (groupAt is null ? single : groupAt(start + k));

                // A walk is asked for once per element, in the order of the file.
                if (walks is not null && dealt?.Walk is null)
                {
                    dealt = new HeldElement(null, walks(), "");
                }

                elements[k] = dealt is null ? own : own with { Held = new[] { dealt } };
            }

            string DrawAt(int k, string suffix)
            {
                string id = $"{key.Id}#e{k}{suffix}";
                return build(
                    new Element(elements[k], row, id, Seekable.Generator(key.Seed, id, row)));
            }

            var raws = new string[keep];
            for (int k = 0; k < keep; k++)
            {
                raws[k] = DrawAt(k, "");
            }

            return new Modifiers.RawList(raws, DrawAt);
        };
    }

    /// <summary>
    /// A repeating column of LISTED values.
    /// </summary>
    /// <remarks>
    /// The values deck is dealt over the slot space — every element of every row — and a row reads the
    /// slots its length deal gave it. Both decks are read by the row's number in its group, so a
    /// longer run deals the same slots to the same rows.
    /// </remarks>
    internal static Func<int, Modifiers.RawList> OfListed(
        IReadOnlyList<string> values, double[] weights, Repeat.Spec spec, Repeat.ILengths deal,
        Func<int, int> rowAt, PerRow.Draws key)
    {
        if (spec.Distinct)
        {
            return position => new Modifiers.RawList(
                Chosen(values, weights, spec, deal.KeepAt(position), key, rowAt(position)));
        }

        Deck deck = Deck.Of(weights, Permute.Key(key.Seed, key.Id));
        return position => new Modifiers.RawList(Dealt(values, deck, deal.At(position)));
    }

    /// <summary>The values a deck dealt the slots of a row.</summary>
    internal static IReadOnlyList<string> Dealt(
        IReadOnlyList<string> values, Deck deck, (int Keep, long Start) slots)
    {
        var raws = new string[slots.Keep];
        for (int k = 0; k < raws.Length; k++)
        {
            int v = deck.CategoryAt(slots.Start + k);
            raws[k] = v < values.Count ? values[v] : "";
        }

        return raws;
    }

    /// <summary>
    /// The elements of a row under <c>distinct="true"</c>, for every engine.
    /// </summary>
    /// <remarks>
    /// <c>distinct</c> leaves the deck behind: a row that must not repeat itself has to CHOOSE from
    /// the pool, and a choice cannot be read off a dealt slot. One uniform per pick off the row's own
    /// <c>#dist</c> stream, budgeted at the maximum length, so the row still resolves alone.
    /// </remarks>
    internal static IReadOnlyList<string> Chosen(
        IReadOnlyList<string> values, double[] weights, Repeat.Spec spec, int keep,
        PerRow.Draws key, int row)
    {
        double[] draws = Seekable.Uniforms(key.Seed, $"{key.Id}#dist", row, spec.Max);
        int at = 0;
        return Repeat.DrawDistinct(
            values, weights, keep, () => at < draws.Length ? draws[at++] : 1.0, "the value list");
    }

    /// <summary>
    /// A repeating column over a pack whose BODY keeps a share of its own.
    /// </summary>
    /// <remarks>
    /// <paramref name="overSlots"/> builds the body over the slots, one cell per element, and a row
    /// reads the slots its length deal gave it. Built an element at a time, the share came down to
    /// chance.
    /// </remarks>
    internal static Func<int, Modifiers.RawList> OfBody(
        Repeat.ILengths deal, int count, Func<int, IReadOnlyList<string>> overSlots)
    {
        (int lastKeep, long lastStart) = count > 0 ? deal.At(count - 1) : (0, 0);
        int slots = checked((int)(lastStart + lastKeep));
        IReadOnlyList<string> cells = slots == 0 ? Array.Empty<string>() : overSlots(slots);
        return position =>
        {
            (int keep, long start) = deal.At(position);
            var raws = new string[keep];
            for (int k = 0; k < keep; k++)
            {
                raws[k] = cells[(int)start + k];
            }

            return new Modifiers.RawList(raws);
        };
    }
}
