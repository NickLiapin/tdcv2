using System.Text.Json;
using Tdcv2.Distribution;
using Tdcv2.Generators;
using Tdcv2.Prng;

namespace Tdcv2.Tests;

/// <summary>
/// The shared deck vectors, read the way every port reads them.
/// </summary>
/// <remarks>
/// Every key, weight source, shape, rescale, deal, whole-run deck and repeat slot is recomputed
/// from what <c>deck-vectors.json</c> states and compared with what it pins. A deck is how every
/// exact share is laid out, so a port that drifts here drifts on every weighted column at once.
/// </remarks>
public class DeckVectorsTest
{
    private static readonly Lazy<JsonDocument> Vectors = new(() =>
    {
        string dir = PrngVectorsTest.FixturesDir();
        using JsonDocument manifest = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir, "manifest.json")));
        string file = manifest.RootElement.GetProperty("vectorFiles").GetProperty("deck").GetString()!;
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, file)));
    });

    private static JsonElement Section(string name) => Vectors.Value.RootElement.GetProperty(name);

    private static double[] Numbers(JsonElement array) =>
        array.EnumerateArray().Select(e => e.GetDouble()).ToArray();

    private static long[] Longs(JsonElement array) =>
        array.EnumerateArray().Select(e => e.GetInt64()).ToArray();

    private static void AssertShape(JsonElement expected, double[] weights, string context)
    {
        Deck.Shape shape = Deck.ShapeOf(weights);
        Assert.True(
            Longs(expected.GetProperty("a")).SequenceEqual(shape.A.Select(x => (long)x)),
            $"a of {context}: [{string.Join(",", shape.A)}]");
        Assert.Equal(expected.GetProperty("S").GetInt64(), shape.S);
        Assert.Equal(expected.GetProperty("W").GetInt64(), shape.W);
        Assert.True(
            Longs(expected.GetProperty("q")).SequenceEqual(shape.Q.Select(x => (long)x)),
            $"q of {context}: [{string.Join(",", shape.Q)}]");
    }

    [Fact]
    public void UsesSchemaOneAndPinsEverySection()
    {
        Assert.Equal(1, Vectors.Value.RootElement.GetProperty("schemaVersion").GetInt32());
        foreach (string name in new[]
                 {
                     "windowKey", "evenSlots", "permuteKey", "weights", "rescale", "deals", "tallies",
                     "repeats", "wholeRun",
                 })
        {
            Assert.True(Section(name).GetArrayLength() > 0, $"{name} is empty");
        }
    }

    [Fact]
    public void WindowKey()
    {
        foreach (JsonElement v in Section("windowKey").EnumerateArray())
        {
            Assert.Equal(
                v.GetProperty("expected").GetUInt32(),
                EvenDeal.WindowKey(v.GetProperty("key").GetUInt32(), v.GetProperty("w").GetInt64()));
        }
    }

    [Fact]
    public void AWindowIsDealtEvenlyPlaceByPlace()
    {
        foreach (JsonElement v in Section("evenSlots").EnumerateArray())
        {
            int n = v.GetProperty("n").GetInt32();
            uint key = v.GetProperty("key").GetUInt32();
            var deal = new EvenDeal(n);
            Assert.Equal(
                Longs(v.GetProperty("slots")),
                Longs(v.GetProperty("places")).Select(o => (long)deal.Slot((int)o, key)));
        }
    }

    [Fact]
    public void PermuteKey()
    {
        foreach (JsonElement v in Section("permuteKey").EnumerateArray())
        {
            // The reference reads the key as an unsigned 32-bit number; this port keeps the bits
            // in an int, so the comparison is on the bits.
            Assert.Equal(
                v.GetProperty("expected").GetUInt32(),
                unchecked((uint)Permute.Key(
                    v.GetProperty("seed").GetString()!, v.GetProperty("stream").GetString()!)));
        }
    }

    [Fact]
    public void WeightSourcesBecomeThePinnedIntegersAndShapes()
    {
        foreach (JsonElement v in Section("weights").EnumerateArray())
        {
            string source = v.GetProperty("source").GetString()!;
            double[] weights = source switch
            {
                "mask" => Deck.MaskWeights(
                    v.GetProperty("mask").GetString()!, v.GetProperty("valueCount").GetInt32()),
                "equal" => Deck.EqualWeights(v.GetProperty("valueCount").GetInt32()),
                "decimal" => Deck.DecimalWeights(Numbers(v.GetProperty("values"))),
                _ => Numbers(v.GetProperty("weights")),
            };
            string context = v.GetRawText();
            Assert.True(
                Numbers(v.GetProperty("weights")).SequenceEqual(weights),
                $"weights of {context}: [{string.Join(",", weights)}]");
            AssertShape(v.GetProperty("shape"), weights, context);
        }
    }

    [Fact]
    public void DecksHeavierThanTwoToTheThirtyRescaleToThePinnedShape()
    {
        foreach (JsonElement v in Section("rescale").EnumerateArray())
        {
            AssertShape(v.GetProperty("shape"), Numbers(v.GetProperty("weights")), v.GetRawText());
            Assert.True(v.GetProperty("shape").GetProperty("S").GetInt64() <= 1L << 30);
        }
    }

    [Fact]
    public void DealsThePinnedSlotCategoryAndRankAtEveryRow()
    {
        foreach (JsonElement v in Section("deals").EnumerateArray())
        {
            int key = Permute.Key(v.GetProperty("seed").GetString()!, v.GetProperty("stream").GetString()!);
            Assert.Equal(v.GetProperty("key").GetUInt32(), unchecked((uint)key));
            Deck deck = Deck.Of(Numbers(v.GetProperty("weights")), key);
            Assert.Equal(v.GetProperty("W").GetInt32(), deck.W);
            AssertDealt(v, deck);
        }
    }

    /// <summary>The slot, the card and the row's place among its card's rows, at every pinned row.</summary>
    private static void AssertDealt(JsonElement vector, Deck deck)
    {
        Tally tally = Tally.OfDeck(deck, vector.GetProperty("weights").GetArrayLength());
        foreach (JsonElement row in vector.GetProperty("rows").EnumerateArray())
        {
            long idx = row.GetProperty("idx").GetInt64();
            Assert.Equal(row.GetProperty("slot").GetInt32(), deck.SlotAt(idx));
            Assert.Equal(row.GetProperty("category").GetInt32(), deck.CategoryAt(idx));
            // Left out where counting to the row would walk half a billion cards.
            if (row.TryGetProperty("rank", out JsonElement rank))
            {
                Assert.Equal(rank.GetInt64(), tally.Before(idx));
            }
        }
    }

    [Fact]
    public void CountsTheRowsOfALaneAboveEveryPinnedRow()
    {
        foreach (JsonElement v in Section("tallies").EnumerateArray())
        {
            int[] lanes = v.GetProperty("lanes").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            Deck deck = Deck.Of(
                Numbers(v.GetProperty("weights")),
                Permute.Key(v.GetProperty("seed").GetString()!, v.GetProperty("stream").GetString()!));
            Tally tally = Tally.OfDeck(deck, lanes.Max() + 1, lanes);
            foreach (JsonElement row in v.GetProperty("rows").EnumerateArray())
            {
                long idx = row.GetProperty("idx").GetInt64();
                JsonElement before = row.GetProperty("before");
                Assert.Equal(
                    before.ValueKind == JsonValueKind.Null ? -1 : before.GetInt64(), tally.Before(idx));
                Assert.Equal(Longs(row.GetProperty("totals")), tally.Totals(idx));
            }
        }
    }

    [Fact]
    public void AUniqMemberIsDealtFromOneWindowTheSizeOfItsPopulation()
    {
        foreach (JsonElement v in Section("wholeRun").EnumerateArray())
        {
            int n = v.GetProperty("n").GetInt32();
            Deck deck = Deck.ForWholeRun(
                n,
                Numbers(v.GetProperty("weights")),
                v.GetProperty("seed").GetString()!,
                v.GetProperty("stream").GetString()!);
            Assert.Equal(v.GetProperty("key").GetUInt32(), unchecked((uint)deck.Key));
            Assert.Equal(n, deck.W);
            long[] q = Longs(v.GetProperty("q"));
            Assert.True(q.SequenceEqual(deck.Q.Select(x => (long)x)), $"q: [{string.Join(",", deck.Q)}]");
            Assert.Equal(n, q.Sum());
            AssertDealt(v, deck);
        }
    }

    [Fact]
    public void RepeatSlotArithmeticOverTheLengthsDeck()
    {
        foreach (JsonElement v in Section("repeats").EnumerateArray())
        {
            JsonElement repeat = v.GetProperty("repeat");
            var spec = new Repeat.Spec(
                repeat.GetProperty("min").GetInt32(),
                repeat.GetProperty("max").GetInt32(),
                ",",
                null,
                false,
                repeat.TryGetProperty("lengths", out JsonElement lengths) ? Numbers(lengths) : null);
            Repeat.Deal deal = Repeat.DealOf(
                spec, v.GetProperty("seed").GetString()!, v.GetProperty("stream").GetString()!);
            foreach (JsonElement row in v.GetProperty("rows").EnumerateArray())
            {
                Assert.Equal(
                    (row.GetProperty("keep").GetInt32(), row.GetProperty("start").GetInt64()),
                    deal.At(row.GetProperty("p").GetInt64()));
            }
        }
    }
}
