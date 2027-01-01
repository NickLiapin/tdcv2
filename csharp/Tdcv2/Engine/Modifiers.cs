using Tdcv2.Distribution;
using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Engine;

/// <summary>
/// What happens to a value after it is drawn: <c>anomaly=</c> spikes it, <c>missing=</c> blanks it,
/// <c>mask=</c> and <c>case=</c> spell it.
/// </summary>
/// <remarks>
/// <para>
/// The two shares are exact, as every share of the language is. Which values are spiked and which are
/// blanked is dealt from decks (<c>#anom</c> and <c>#miss</c> of the column's stream), read at the
/// number of the value in its column: the row's number in its group, or the element's among the
/// elements of a list column. <c>missing_when=</c> picks the values that may go missing, and those are
/// numbered on their own, in the order of the file, so the share is a share of them.
/// </para>
/// <para>
/// One file for every engine. The in-memory one finishes a column it holds (<see cref="FinishValues"/>),
/// the streaming ones a row at a time (<see cref="StreamModifiers"/>), and both ask the same decks. The
/// port of the reference's <c>sequence/modifiers.ts</c>.
/// </para>
/// </remarks>
/// <param name="Anomaly">Null without <c>anomaly=</c>.</param>
/// <param name="Missing">Null without a <c>missing=</c> above zero.</param>
/// <param name="Format"><c>mask=</c> and then <c>case=</c>; null without either.</param>
internal sealed record Modifiers(
    Imperfections.Anomaly? Anomaly, Imperfections.Missing? Missing, Func<string, string>? Format)
{
    /// <summary>What a generator without any of them does: nothing.</summary>
    internal static readonly Modifiers None = new(null, null, null);

    /// <summary>The modifiers of a generator; null when it prints what it drew.</summary>
    internal static Modifiers? Of(Gen gen)
    {
        Imperfections.Anomaly? anomaly = Imperfections.ParseAnomaly(gen.Attrs);
        Imperfections.Missing? missing =
            Imperfections.ParseMissing(gen.Attrs) is { Probability: > 0 } some ? some : null;
        string? mask = gen.Attr("mask");
        string? kase = gen.Attr("case");
        bool spelled = mask is not null || (kase is not null && Transforms.IsCaseTransform(kase));
        return anomaly is null && missing is null && !spelled
            ? null
            : new Modifiers(
                anomaly, missing, spelled ? text => Transforms.FormatCell(mask, kase, text) : null);
    }

    /// <summary>Does this generator deal a spike or a blank, so that a redraw has one to keep?</summary>
    internal static bool DealsFates(Gen gen) =>
        Of(gen) is { } own && (own.Missing is not null || own.Anomaly is { Probability: > 0 });

    /// <summary>Does it change any value, and not only the spelling?</summary>
    internal bool Deals => Anomaly is not null || Missing is not null;

    /// <summary>
    /// The companion column <c>anomaly_flag=</c> names, when there is an <c>anomaly=</c> to label.
    /// </summary>
    internal static string? FlagNameOf(Gen gen)
    {
        string name = (gen.Attr("anomaly_flag") ?? "").Trimmed();
        return name.Length == 0 || Imperfections.ParseAnomaly(gen.Attrs) is null ? null : name;
    }

    /// <summary>Which values of a column are spiked and which are blanked, by their numbers.</summary>
    internal sealed record FateDecks(Func<long, bool> Spiked, Func<long, bool> Blank)
    {
        internal Fate At(long number) => new(Spiked(number), Blank(number));
    }

    /// <summary>
    /// The decks of a column. <paramref name="keyOf"/> is asked only when there is a share to deal: a
    /// build without a key pays a draw for one.
    /// </summary>
    internal FateDecks DecksOf(Func<PerRow.Draws> keyOf) =>
        new(
            Deal(Anomaly?.Probability ?? 0, "#anom", keyOf),
            Deal(Missing?.Probability ?? 0, "#miss", keyOf));

    private static Func<long, bool> Deal(double p, string purpose, Func<PerRow.Draws> keyOf)
    {
        if (p <= 0)
        {
            return _ => false;
        }

        if (p >= 1)
        {
            return _ => true;
        }

        PerRow.Draws key = keyOf();
        Deck deck = Deck.Of(
            Deck.DecimalWeights(new[] { p, 1 - p }), Permute.Key(key.Seed, key.Id + purpose));
        return number => deck.CategoryAt(number) == 0;
    }

    /// <summary>
    /// The value as the spike left it. A spike multiplies a number, and leaves any other text alone.
    /// </summary>
    internal string AfterSpike(string raw, bool spiked) =>
        spiked && Anomaly is { } anomaly ? Imperfections.SpikeOf(raw, anomaly.Factor) ?? raw : raw;

    /// <summary>What is printed of a value that was dealt <paramref name="fate"/>.</summary>
    internal string Printed(string raw, Fate fate)
    {
        string text =
            fate.Blank && Missing is { } missing ? missing.Token : AfterSpike(raw, fate.Spiked);
        return Format is null ? text : Format(text);
    }

    /// <summary>
    /// What <c>anomaly_flag=</c> says of a value: that the spike changed it, and that it is there to
    /// be seen. A selected text, or a zero, stays what it was, and a label beside it would teach a
    /// detector an outlier that is not one.
    /// </summary>
    internal bool IsOutlier(string raw, Fate fate) =>
        fate.Spiked && !fate.Blank && AfterSpike(raw, true) != raw;

    /// <summary>A label as a column prints it.</summary>
    internal static string LabelOf(bool outlier) => outlier ? "true" : "false";

    /// <summary>A list as it was drawn.</summary>
    /// <param name="Again">
    /// Draws an element again on the sub-stream the suffix names, for <c>distinct="true"</c> over a
    /// generator that has no list to pick from; or null.
    /// </param>
    internal sealed record RawList(
        IReadOnlyList<string> Raws, Func<int, string, string>? Again = null);

    /// <summary>The elements of a list as they are printed, and whether each is an outlier.</summary>
    internal sealed record FinishedList(IReadOnlyList<string> Texts, bool[] Outliers)
    {
        /// <summary>
        /// A parallel list of true/false, never a running total — accumulating it would mean nothing —
        /// so it joins with the separator alone.
        /// </summary>
        internal string Labels(string separator) =>
            string.Join(separator, Outliers.Select(LabelOf));
    }

    /// <summary>
    /// A list whose first element is number <paramref name="start"/> of its column. Under
    /// <c>distinct="true"</c> it is the finished texts that differ; a blank is not a value and may
    /// repeat.
    /// </summary>
    internal FinishedList FinishList(
        Gen gen, Repeat.Spec spec, RawList drawn, FateDecks decks, long start)
    {
        int size = drawn.Raws.Count;
        var texts = new List<string>(size);
        var outliers = new bool[size];
        int values = 0;
        for (int k = 0; k < size; k++)
        {
            string raw = drawn.Raws[k];
            Fate fate = gen.Held?[k].Fate ?? decks.At(start + k);
            string text = Printed(raw, fate);
            if (spec.Distinct && drawn.Again is { } again && !fate.Blank && texts.Contains(text))
            {
                int at = k;
                (raw, text) = Repeat.FreshElement(
                    texts, values, gen,
                    suffix =>
                    {
                        string one = again(at, suffix);
                        return (one, Printed(one, fate));
                    });
            }

            if (!fate.Blank)
            {
                values++;
            }

            texts.Add(text);
            outliers[k] = IsOutlier(raw, fate);
        }

        return new FinishedList(texts, outliers);
    }

    /// <summary>
    /// A column of single values, finished. A value left blank has no date and is no outlier.
    /// </summary>
    /// <param name="stream">The column the build belongs to, or null.</param>
    /// <param name="ctx">The build: the columns beside this one, and the rows it stands on.</param>
    /// <param name="flags">Receives the label of each value; or null.</param>
    /// <param name="instants">The date behind each value, one for one; or null.</param>
    internal IReadOnlyList<string> FinishValues(
        Gen gen, IReadOnlyList<string> raws, PerRow.Stream? stream, MemoryEngine.Ctx ctx,
        Func<PerRow.Draws> keyOf, string[]? flags, List<long?>? instants)
    {
        var result = new string[raws.Count];
        if (!Deals)
        {
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = Format!(raws[i]);
            }

            return result;
        }

        // A cell drawn again keeps what it was dealt.
        Fate? held = gen.Held is { Count: > 0 } elements ? elements[0].Fate : null;
        FateDecks decks = held is { } dealt
            ? new FateDecks(_ => dealt.Spiked, _ => false)
            : DecksOf(keyOf);
        string? when = Missing?.When;
        List<bool>? noted =
            BoundColumns.ReadsOwnValue(when) ? ctx.NoteEligible(stream) : null;
        long number = 0;
        for (int i = 0; i < result.Length; i++)
        {
            string raw = raws[i];
            bool spiked = decks.Spiked(i);
            bool may = when is null
                || MemoryEngine.MissingRowEligible(
                    when, ctx.HasSibling, ctx.SiblingAt, ctx.ItemsOf, ctx.RowOf(stream, i),
                    AfterSpike(raw, spiked));
            noted?.Add(may);
            bool blank = may && decks.Blank(number);
            if (may)
            {
                number++;
            }

            // A value the condition answers otherwise about would change the share among those it
            // picks.
            if (held?.Eligible is { } eligible)
            {
                blank = may != eligible;
            }

            var fate = new Fate(spiked, blank);
            if (blank && instants is not null && i < instants.Count && instants[i] is not null)
            {
                instants[i] = Instants.NoDate;
            }

            if (flags is not null)
            {
                flags[i] = LabelOf(IsOutlier(raw, fate));
            }

            result[i] = Printed(raw, fate);
        }

        return result;
    }
}
