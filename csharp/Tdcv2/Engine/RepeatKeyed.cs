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
/// </remarks>
internal static class RepeatKeyed
{
    /// <summary>
    /// What one element of a repeating column is built from: the generator that draws it, the row
    /// it stands on, its own stream and draws, the walk that writes it when it is a pattern with
    /// weighted choices, and where to say it was spiked.
    /// </summary>
    internal readonly record struct Element(
        Gen Gen, int Row, string StreamId, Sfc32 Prng, IElementWalk? Walk, bool[] Flag);

    /// <summary>
    /// A repeating column of DRAWN values.
    /// </summary>
    /// <remarks>
    /// Element k of a row comes off the row's own <c>#e{k}</c> stream, so the row still resolves
    /// alone — which is also what lets a worker render a range of rows without seeing the rest.
    /// <para>
    /// <paramref name="held"/> is what each element of the one cell was dealt, when the cell is
    /// drawn again.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<string> BuildDraws(
        Repeat.Spec spec,
        int count,
        PerRow.Stream stream,
        Gen single,
        IReadOnlyList<HeldElement>? held,
        int regexMaxLength,
        Func<Element, string> oneElement,
        List<string>? flagTextOut)
    {
        Repeat.ILengths deal = stream.Lengths ?? Repeat.DealOf(spec, stream.Seed, stream.Id);
        Func<long, Gen>? groupAt = RepeatShares.LengthGroupAt(single, stream.Seed, stream.Id);
        Func<IElementWalk>? walks =
            RepeatShares.ElementWalks(single, regexMaxLength, stream.Seed, stream.Id);
        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int row = stream.RowAt(i);
            (int keep, long start) = groupAt is null ? (deal.KeepAt(i), 0) : deal.At(i);
            var parts = new List<string>(keep);
            var marks = new List<string>(keep);
            for (int k = 0; k < keep; k++)
            {
                var flag = new bool[1];
                int at = k;
                int atRow = row;
                HeldElement? dealt = held?[k];
                Gen drawn = dealt?.Gen
                    ?? (dealt is not null || groupAt is null ? single : groupAt(start + k));
                if (dealt?.Body is not null)
                {
                    drawn = drawn with { Held = new[] { dealt } };
                }

                IElementWalk? walk = dealt is null ? walks?.Invoke() : dealt.Walk;

                // A drawn generator has no pool to draw down, so `distinct` is rejection
                // sampling on fresh sub-streams — the same ids the reference uses, so the two
                // agree value for value. The element's stream travels with it, so whatever the
                // element is built from can key off it the way the streaming engine's one-row
                // build does.
                string DrawAt(string suffix)
                {
                    string elementId = $"{stream.Id}#e{at}{suffix}";
                    return oneElement(new Element(
                        drawn, atRow, elementId, Seekable.Generator(stream.Seed, elementId, atRow),
                        walk, flag));
                }

                parts.Add(
                    spec.Distinct
                        ? Repeat.RedrawUntilFresh(parts, single, DrawAt)
                        : DrawAt(""));
                marks.Add(flag[0] ? "true" : "false");
            }

            result.Add(Repeat.Join(parts, spec));

            // A parallel list of true/false, never a running total — accumulating it would mean
            // nothing — so it joins with the separator alone.
            flagTextOut?.Add(string.Join(spec.Separator, marks));
        }

        return result;
    }

    /// <summary>
    /// A repeating column whose elements were LAID OUT over the slot space rather than drawn.
    /// </summary>
    /// <remarks>
    /// <paramref name="rawsAt"/> answers with the elements of the row at a position, and every
    /// modifier takes them one by one. <paramref name="flagTextOut"/>, when the column names an
    /// <c>anomaly_flag</c>, receives one label per element, parallel to the values, exactly as a
    /// drawn repeat labels its own (see <see cref="ElementFlag"/>): this path used to leave the
    /// flag column all <c>false</c>, one label a row, even beside a spiked element.
    /// </remarks>
    private static IReadOnlyList<string> LaidOut(
        Repeat.Spec spec,
        int count,
        PerRow.Stream stream,
        Func<int, int, IReadOnlyList<string>> rawsAt,
        Func<int, string, int, string>? modify,
        IReadOnlyDictionary<string, string> attrs,
        List<string>? flagTextOut)
    {
        Func<int, string, int, bool>? flag =
            flagTextOut is null ? null : ElementFlag(attrs, spec, stream);
        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int row = stream.RowAt(i);
            IReadOnlyList<string> raws = rawsAt(i, row);
            result.Add(Repeat.Join(
                modify is null ? raws : raws.Select((raw, k) => modify(row, raw, k)).ToList(),
                spec));

            // A parallel list of true/false joins with the separator alone, as a drawn repeat's
            // flag does.
            if (flag is not null)
            {
                flagTextOut!.Add(string.Join(
                    spec.Separator, raws.Select((raw, k) => flag(row, raw, k) ? "true" : "false")));
            }
        }

        return result;
    }

    /// <summary>
    /// A repeating column of LISTED values.
    /// </summary>
    /// <remarks>
    /// The values deck is dealt over the slot space, and a row reads the slots its length deal
    /// gave it.
    /// </remarks>
    internal static IReadOnlyList<string> BuildLayout(
        Repeat.Spec spec,
        IReadOnlyList<string> values,
        double[] weights,
        int count,
        PerRow.Stream stream,
        Func<int, string, int, string>? modify,
        IReadOnlyDictionary<string, string> attrs,
        List<string>? flagTextOut)
    {
        Repeat.ILengths deal = stream.Lengths ?? Repeat.DealOf(spec, stream.Seed, stream.Id);
        Deck deck = Deck.Of(weights, Permute.Key(stream.Seed, stream.Id));
        IReadOnlyList<string> RawsAt(int i, int row)
        {
            (int keep, long start) = deal.At(i);

            // `distinct` leaves the deck behind: a row that must not repeat itself has to CHOOSE
            // from the pool, and a choice cannot be read off a dealt slot. One uniform per pick off
            // the row's own stream, budgeted at the maximum length, so the row still resolves
            // alone.
            if (spec.Distinct)
            {
                double[] draws =
                    Seekable.Uniforms(stream.Seed, $"{stream.Id}#dist", row, spec.Max);
                int at = 0;
                return Repeat.DrawDistinct(
                    values,
                    weights,
                    keep,
                    () => at < draws.Length ? draws[at++] : 1.0,
                    "the value list");
            }

            var raws = new List<string>(keep);
            for (int k = 0; k < keep; k++)
            {
                int v = deck.CategoryAt(start + k);
                raws.Add(v < values.Count ? values[v] : "");
            }

            return raws;
        }

        return LaidOut(spec, count, stream, RawsAt, modify, attrs, flagTextOut);
    }

    /// <summary>
    /// A repeating column over a pack whose BODY keeps a share of its own.
    /// </summary>
    /// <remarks>
    /// <paramref name="overSlots"/> builds the body over the slots, one cell per element, and a row
    /// reads the slots its length deal gave it. Built an element at a time, the share came down to
    /// chance.
    /// </remarks>
    internal static IReadOnlyList<string> BuildBody(
        Repeat.Spec spec,
        int count,
        PerRow.Stream stream,
        Func<int, IReadOnlyList<string>> overSlots,
        Func<int, string, int, string>? modify,
        IReadOnlyDictionary<string, string> attrs,
        List<string>? flagTextOut)
    {
        Repeat.ILengths deal = stream.Lengths ?? Repeat.DealOf(spec, stream.Seed, stream.Id);
        (int lastKeep, long lastStart) = count > 0 ? deal.At(count - 1) : (0, 0);
        int slots = checked((int)(lastStart + lastKeep));
        IReadOnlyList<string> cells = slots == 0 ? Array.Empty<string>() : overSlots(slots);
        IReadOnlyList<string> RawsAt(int i, int row)
        {
            (int keep, long start) = deal.At(i);
            return cells.Skip((int)start).Take(keep).ToList();
        }

        return LaidOut(spec, count, stream, RawsAt, modify, attrs, flagTextOut);
    }

    /// <summary>
    /// The <c>anomaly_flag</c> label of ONE element of a repeating listed column, or null when the
    /// generator asks for no flag.
    /// </summary>
    /// <remarks>
    /// Element k is <c>true</c> when that element was really spiked — selected on the
    /// <c>#anom</c> draw and a number the spike printed differently — and then not blanked on the
    /// <c>#miss</c> draw: the very draws the element modifier makes, so the label and the value
    /// never disagree. Shared by every engine, which is the point: a listed repeat used to print
    /// no real label on the in-memory engine and ignore <c>missing=</c> on the streaming ones.
    /// </remarks>
    internal static Func<int, string, int, bool>? ElementFlag(
        IReadOnlyDictionary<string, string> attrs, Repeat.Spec spec, PerRow.Stream stream)
    {
        string name = (attrs.GetValueOrDefault("anomaly_flag") ?? "").Trimmed();
        Imperfections.Anomaly? parsed = Imperfections.ParseAnomaly(attrs);
        if (name.Length == 0 || parsed is not { } anomaly)
        {
            return null;
        }

        Imperfections.Missing? missing = Imperfections.ParseMissing(attrs);
        int budget = Math.Max(1, spec.Max);
        Func<int, int, double> anomAt = ElementUniforms(stream, "#anom", budget);
        Func<int, int, double>? missAt = missing is { Probability: > 0 }
            ? ElementUniforms(stream, "#miss", budget)
            : null;
        return (row, raw, k) =>
            anomaly.Probability > 0
            && anomAt(row, k) < anomaly.Probability
            && Imperfections.SpikeOf(raw, anomaly.Factor) is not null
            && !(missAt is not null && missAt(row, k) < missing!.Value.Probability);
    }

    /// <summary>
    /// The <c>anomaly=</c>/<c>missing=</c> draw for one element of a repeating LISTED column.
    /// </summary>
    /// <remarks>
    /// One draw per element, pulled a whole row at a time — the budget is the row's maximum
    /// length, so which uniform element k gets does not depend on how long its row turned out. The
    /// row and its draws are one record swapped whole, so a reader on another thread sees both or
    /// draws its own.
    /// </remarks>
    internal static Func<int, int, double> ElementUniforms(
        PerRow.Stream stream, string purpose, int budget)
    {
        string id = stream.Id + purpose;
        RowUniforms? last = null;
        return (row, k) =>
        {
            RowUniforms? drawn = Volatile.Read(ref last);
            if (drawn is null || drawn.Row != row)
            {
                drawn = new RowUniforms(row, Seekable.Uniforms(stream.Seed, id, row, budget));
                Volatile.Write(ref last, drawn);
            }

            return k < drawn.Values.Length ? drawn.Values[k] : 1.0;
        };
    }

    /// <summary>What the elements of one row were given.</summary>
    private sealed record RowUniforms(int Row, double[] Values);
}
