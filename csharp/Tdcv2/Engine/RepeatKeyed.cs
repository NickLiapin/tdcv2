using Tdcv2.Distribution;
using Tdcv2.Generators;
using Tdcv2.Prng;

namespace Tdcv2.Engine;

/// <summary>
/// <c>repeat=</c> built in memory the way the streaming engine builds it.
/// </summary>
/// <remarks>
/// A repeating column has two deals, not one. How MANY values a row keeps is dealt from the
/// lengths deck (<c>#replen</c>, see <see cref="Repeat.DealOf"/>), by the row's own population
/// index. What those values ARE then depends on the generator: a list is dealt from a values deck
/// over the slot space and read at the row's slots, while anything drawn takes one seekable
/// sub-stream per element, <c>#e0</c>, <c>#e1</c>, and so on.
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
    /// A repeating column of DRAWN values.
    /// </summary>
    /// <remarks>
    /// Element k of a row comes off the row's own <c>#e{k}</c> stream, so the row still resolves
    /// alone — which is also what lets a worker render a range of rows without seeing the rest.
    /// </remarks>
    internal static IReadOnlyList<string> BuildDraws(
        Repeat.Spec spec,
        int count,
        PerRow.Stream stream,
        string genType,
        Func<int, string, Sfc32, bool[], string> oneElement,
        List<string>? flagTextOut)
    {
        Repeat.Deal deal = Repeat.DealOf(spec, stream.Seed, stream.Id);
        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int row = stream.RowAt(i);
            int keep = deal.At(stream.PopAt(i)).Keep;
            var parts = new List<string>(keep);
            var marks = new List<string>(keep);
            for (int k = 0; k < keep; k++)
            {
                var flag = new bool[1];
                int at = k;
                int atRow = row;

                // A drawn generator has no pool to draw down, so `distinct` is rejection
                // sampling on fresh sub-streams — the same ids the reference uses, so the two
                // agree value for value. The element's stream travels with it, so whatever the
                // element is built from can key off it the way the streaming engine's one-row
                // build does.
                string DrawAt(string suffix)
                {
                    string elementId = $"{stream.Id}#e{at}{suffix}";
                    return oneElement(
                        atRow, elementId, Seekable.Generator(stream.Seed, elementId, atRow), flag);
                }

                parts.Add(
                    spec.Distinct
                        ? Repeat.RedrawUntilFresh(parts, genType, DrawAt)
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
    /// A repeating column of LISTED values.
    /// </summary>
    /// <remarks>
    /// The values deck is dealt over the slot space, and a row reads the slots its length deal
    /// gave it. <paramref name="flagTextOut"/>, when the column names an <c>anomaly_flag</c>,
    /// receives one label per element, parallel to the values, exactly as a drawn repeat labels
    /// its own (see <see cref="ElementFlag"/>): this path used to leave the flag column all
    /// <c>false</c>, one label a row, even beside a spiked element.
    /// </remarks>
    internal static IReadOnlyList<string> BuildLayout(
        Repeat.Spec spec,
        IReadOnlyList<string> values,
        double[] weights,
        int count,
        PerRow.Stream stream,
        Func<int, string, int, string>? modify,
        IReadOnlyDictionary<string, string>? attrs = null,
        List<string>? flagTextOut = null)
    {
        Repeat.Deal deal = Repeat.DealOf(spec, stream.Seed, stream.Id);
        Deck deck = Deck.Of(weights, Permute.Key(stream.Seed, stream.Id));
        Func<int, string, int, bool>? flag =
            flagTextOut is not null && attrs is not null ? ElementFlag(attrs, spec, stream) : null;

        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int row = stream.RowAt(i);
            (int keep, long start) = deal.At(stream.PopAt(i));
            List<string> raws;

            // `distinct` leaves the deck behind: a row that must not repeat itself has to CHOOSE
            // from the pool, and a choice cannot be read off a dealt slot. One uniform per pick off
            // the row's own stream, budgeted at the maximum length, so the row still resolves
            // alone.
            if (spec.Distinct)
            {
                double[] draws =
                    Seekable.Uniforms(stream.Seed, $"{stream.Id}#dist", row, spec.Max);
                int at = 0;
                raws = Repeat.DrawDistinct(
                    values,
                    weights,
                    keep,
                    () => at < draws.Length ? draws[at++] : 1.0,
                    "the value list");
            }
            else
            {
                raws = new List<string>(keep);
                for (int k = 0; k < keep; k++)
                {
                    int v = deck.CategoryAt(start + k);
                    raws.Add(v < values.Count ? values[v] : "");
                }
            }

            var parts = new List<string>(raws.Count);
            for (int k = 0; k < raws.Count; k++)
            {
                parts.Add(modify is null ? raws[k] : modify(row, raws[k], k));
            }

            result.Add(Repeat.Join(parts, spec));
            if (flag is not null)
            {
                var marks = new List<string>(raws.Count);
                for (int k = 0; k < raws.Count; k++)
                {
                    marks.Add(flag(row, raws[k], k) ? "true" : "false");
                }

                // A parallel list of true/false joins with the separator alone, as a drawn
                // repeat's flag does.
                flagTextOut!.Add(string.Join(spec.Separator, marks));
            }
        }

        return result;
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
        string name = (attrs.GetValueOrDefault("anomaly_flag") ?? "").Trim();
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
    /// length, so which uniform element k gets does not depend on how long its row turned out.
    /// </remarks>
    internal static Func<int, int, double> ElementUniforms(
        PerRow.Stream stream, string purpose, int budget)
    {
        string id = stream.Id + purpose;
        int cachedRow = -1;
        double[]? cached = null;
        return (row, k) =>
        {
            if (cached is null || cachedRow != row)
            {
                cached = Seekable.Uniforms(stream.Seed, id, row, budget);
                cachedRow = row;
            }

            return k < cached.Length ? cached[k] : 1.0;
        };
    }
}
