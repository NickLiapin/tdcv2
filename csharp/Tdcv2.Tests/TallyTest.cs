using Tdcv2.Distribution;
using Tdcv2.Prng;

namespace Tdcv2.Tests;

/// <summary>Counting rows in the order of the file — see <see cref="Tally"/>.</summary>
public class TallyTest
{
    private static readonly int Key = Permute.Key("tally-seed", "Column");

    /// <summary>The number every row must get: how many earlier rows count in the same lane.</summary>
    private static long[] Counted(Deck deck, int n, Func<int, int> laneOf)
    {
        var seen = new Dictionary<int, long>();
        var numbers = new long[n];
        for (int i = 0; i < n; i++)
        {
            int lane = laneOf(deck.CategoryAt(i));
            numbers[i] = lane < 0 ? -1 : seen.GetValueOrDefault(lane);
            seen[lane] = numbers[i] + 1;
        }

        return numbers;
    }

    private static long[] Counted(Deck deck, int n) => Counted(deck, n, card => card);

    private static long[] Read(Tally tally, int n) =>
        Enumerable.Range(0, n).Select(i => tally.Before(i)).ToArray();

    private static Deck ThreeValues() => Deck.Of(new double[] { 37, 41, 22 }, Key);

    /// <summary>20,011 is prime, so its rows never line up with a power of two.</summary>
    private static Deck LongWindow()
    {
        Deck deck = Deck.Of(new double[] { 7000, 13011 }, Key);
        Assert.Equal(20_011, deck.W);
        return deck;
    }

    [Fact]
    public void NumbersEachValuesRowsInTheOrderOfTheRows()
    {
        Deck deck = ThreeValues();
        Assert.Equal(Counted(deck, 2500), Read(Tally.OfDeck(deck, 3), 2500));
    }

    [Fact]
    public void GivesARowTheSameNumberWhicheverRowsWereAskedForBeforeIt()
    {
        Deck deck = ThreeValues();
        long[] expected = Counted(deck, 2500);
        Tally tally = Tally.OfDeck(deck, 3);
        for (int k = 0; k < 2500; k++)
        {
            int i = k * 1601 % 2500;
            Assert.Equal(expected[i], tally.Before(i));
        }
    }

    [Fact]
    public void FindsTheRowOfANumber()
    {
        Deck deck = ThreeValues();
        long[] expected = Counted(deck, 2500);
        Tally tally = Tally.OfDeck(deck, 3);
        for (int i = 0; i < 2500; i++)
        {
            Assert.Equal(i, tally.RowOf(deck.CategoryAt(i), expected[i]));
        }
    }

    [Fact]
    public void CountsSeveralValuesAsOneLaneAndLeavesOutACardInNoLane()
    {
        Deck deck = ThreeValues();
        Tally tally = Tally.OfDeck(deck, 1, new[] { 0, -1, 0 });
        Assert.Equal(Counted(deck, 1000, card => card == 1 ? -1 : 0), Read(tally, 1000));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(250)]
    [InlineData(2500)]
    public void SaysHowMuchEachLaneHoldsBeforeARow(int n)
    {
        Deck deck = ThreeValues();
        var want = new long[3];
        for (int i = 0; i < n; i++)
        {
            want[deck.CategoryAt(i)]++;
        }

        Assert.Equal(want, Tally.OfDeck(deck, 3).Totals(n));
    }

    [Fact]
    public void AddsUpAStepOfItsOwnForEachCard()
    {
        Deck deck = ThreeValues();
        int[] steps = { 1, 2, 3 };
        Tally tally = Tally.OfDeck(deck, 1, new[] { 0, 0, 0 }, steps);
        long sum = 0;
        for (int i = 0; i < 1000; i++)
        {
            Assert.Equal(sum, tally.Before(i));
            sum += steps[deck.CategoryAt(i)];
        }
    }

    [Fact]
    public void ALongWindowNumbersEveryRowReadingForward()
    {
        Deck deck = LongWindow();
        int n = (3 * deck.W) + 500;
        Assert.Equal(Counted(deck, n), Read(Tally.OfDeck(deck, 2), n));
    }

    [Fact]
    public void ALongWindowNumbersARowReachedByAJumpForwardOrBack()
    {
        Deck deck = LongWindow();
        long[] expected = Counted(deck, (3 * deck.W) + 500);
        Tally tally = Tally.OfDeck(deck, 2);
        foreach (int i in new[] { 45_000, 45_001, 3, 19_999, 60_100, 20_011, 20_010, 0, 59_000 })
        {
            Assert.Equal(expected[i], tally.Before(i));
        }
    }

    [Fact]
    public void ALongWindowKeepsAnsweringAReaderThatLooksAheadAndComesBack()
    {
        Deck deck = LongWindow();
        long[] expected = Counted(deck, 9000);
        Tally tally = Tally.OfDeck(deck, 2);
        for (int i = 0; i + 300 < 9000; i += 100)
        {
            Assert.Equal(expected[i + 300], tally.Before(i + 300));
            Assert.Equal(expected[i], tally.Before(i));
        }
    }

    [Fact]
    public void AColumnWithNoWindowCountsFromTheFirstRow()
    {
        int asked = 0;
        var tally = new Tally(2, i =>
        {
            asked++;
            return (int)(i % 3) - 1;
        });
        Assert.Equal(-1, tally.Before(0));
        Assert.Equal(3333, tally.Before(10_000));
        Assert.Equal(-1, tally.Before(9_999));
        Assert.Equal(3332, tally.Before(9_998));
        Assert.Equal(new long[] { 3333, 3333 }, tally.Totals(9_999));
        // A row is worked out once however often its neighbours are asked for.
        Assert.True(asked < 2 * 10_001, $"asked {asked} times");
    }

    [Fact]
    public void ReadsOneRowWithoutCountingAnything()
    {
        int asked = 0;
        var tally = new Tally(1, _ =>
        {
            asked++;
            return 0;
        });
        Assert.Equal(0, tally.Card(5_000_000));
        Assert.Equal(1, asked);
    }

    [Fact]
    public void ADeckDealtOnceOverTheWholeRunNumbersItsValuesInRowOrderToo()
    {
        Deck deck = Deck.ForWholeRun(777, new double[] { 20, 80 }, "seed", "G");
        Tally tally = Tally.OfDeck(deck, 2);
        Assert.Equal(Counted(deck, 777), Read(tally, 777));
        Assert.Equal(deck.Q.Select(q => (long)q), tally.Totals(777));
    }
}
