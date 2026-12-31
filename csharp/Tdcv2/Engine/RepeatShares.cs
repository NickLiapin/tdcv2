using System.Globalization;
using Tdcv2.Distribution;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Engine;

/// <summary>The shares a repeating column deals over its ELEMENTS.</summary>
/// <remarks>
/// <para>
/// A declared share is exact on every hundred of whatever is numbered. Without <c>repeat=</c> that
/// is the rows of the column; with it, the elements, counted down the file: a row's first element
/// stands at the number of elements the rows above it keep (see <see cref="Repeat.DealOf"/>). A
/// <c>text</c> list and a weighted pack have always been dealt so. Three shares are not lists and
/// used to be decided for one element at a time, off the element's own draws, so 70/30 over 2,000
/// elements came out 1429/571: the length groups of a number, a weighted choice in an
/// advanced_regex, and a share kept inside a pack's own body.
/// </para>
/// <para>
/// What an element DRAWS — the digits, the characters of a class — still comes off its own
/// <c>#e{k}</c> stream; only the share moves to the slot. Under <c>distinct="true"</c> a pack's
/// body stays with the element: a cell that may not repeat a value has to choose, as it does over
/// a list.
/// </para>
/// </remarks>
internal static class RepeatShares
{
    /// <summary>
    /// The generator that draws the element at a slot: the number, held to the length group the
    /// slot was dealt. Null when the lengths are no share.
    /// </summary>
    /// <remarks>The deck is the one a column without <c>repeat=</c> reads at its rows.</remarks>
    internal static Func<long, Gen>? LengthGroupAt(Gen gen, string seed, string streamId)
    {
        if (gen.Type != "number"
            || NumberGen.WeightedLengthChoices(gen.Attrs) is not { Count: > 1 } lengths)
        {
            return null;
        }

        Deck deck = Deck.Of(
            Deck.PercentWeights(gen.Attr("percent"), lengths.Count),
            Permute.Key(seed, streamId + "#lenpct"));
        Gen[] held = lengths
            .Select(group => new Gen(gen.Type, NumberGen.WithLength(gen.Attrs, group)))
            .ToArray();
        return slot => held[deck.CategoryAt(slot)];
    }

    /// <summary>Walks tried for one redraw before it answers with the value it was asked to replace.</summary>
    private const int WalksPerRedraw = 64;

    /// <summary>
    /// One walk per element of a pattern that holds a weighted choice, handed out in the order of the
    /// file so that the decks deal in it. Null for any other generator.
    /// </summary>
    /// <remarks>
    /// Asked a second time — <c>distinct="true"</c> turned the value down — a walk keeps the
    /// branches the element was dealt and draws the rest afresh, as a <c>uniq="true"</c> column
    /// does, so no share moves. A draw that leads past another choice than the element met is
    /// thrown away; when none stays on the branches, the first value comes back and is turned down
    /// again.
    /// </remarks>
    internal static Func<IElementWalk>? ElementWalks(
        Gen gen, int documentMaxLength, string seed, string streamId)
    {
        string pattern = gen.Attr("value") ?? "";
        if (gen.Type != "advanced_regex" || !AdvancedRegexGen.HasWeightedChoice(pattern))
        {
            return null;
        }

        AdvancedRegexGen.Node root = AdvancedRegexGen.Compile(
            pattern, RegexGen.LimitOf(gen.Attrs, documentMaxLength));
        Func<AdvancedRegexGen.Node.Weighted, int> deal =
            AdvancedRegexGen.ChoiceDealer(root, seed, streamId);
        var ids = new Dictionary<AdvancedRegexGen.Node.Weighted, int>(
            ReferenceEqualityComparer.Instance);
        AdvancedRegexGen.NumberWeighted(root, ids);
        return () => new Walk(root, deal, ids);
    }

    private sealed class Walk : IElementWalk
    {
        private readonly AdvancedRegexGen.Node _root;
        private readonly Func<AdvancedRegexGen.Node.Weighted, int> _deal;
        private readonly IReadOnlyDictionary<AdvancedRegexGen.Node.Weighted, int> _ids;
        private AdvancedRegexGen.RowState? _first;

        internal Walk(
            AdvancedRegexGen.Node root, Func<AdvancedRegexGen.Node.Weighted, int> deal,
            IReadOnlyDictionary<AdvancedRegexGen.Node.Weighted, int> ids)
        {
            _root = root;
            _deal = deal;
            _ids = ids;
        }

        public string Path => string.Concat(_first!.Dealt!.Select(met =>
            string.Create(CultureInfo.InvariantCulture, $"{_ids[met.Node]}.{met.Branch}/")));

        public string Draw(Sfc32 prng)
        {
            if (_first is null)
            {
                _first = AdvancedRegexGen.DealtRow(_root, prng, _deal);
                return _first.Out.ToString();
            }

            for (int walk = 0; walk < WalksPerRedraw; walk++)
            {
                if (AdvancedRegexGen.WalkAlong(_root, _first.Dealt!, prng) is { } again)
                {
                    return again;
                }
            }

            return _first.Out.ToString();
        }
    }
}
