using System;
using System.Collections.Generic;
using System.Linq;
using Tdcv2.Distribution;
using Tdcv2.Prng;
using Xunit;

namespace Tdcv2.Tests;

/// <summary>
/// Several decks dealt together: what a <c>&lt;distinct&gt;</c> keeps of the shares, and what it
/// costs.
/// </summary>
public class JointDealTest
{
    private sealed record Held(string[] Texts, double[] Weights);

    private static readonly Held Half = Listed("a,b,c", "50,30,20");
    private static readonly Held Thirds = Listed("a,b,c", "33,33,34");

    private static Held Listed(string values, string percent)
    {
        string[] texts = values.Split(',');
        return new Held(texts, Deck.PercentWeights(percent, texts.Length));
    }

    /// <summary>A list like one of names: every weight is light, and their sum is the total.</summary>
    private static Held Names(int n, int total)
    {
        int rest = total - (n * (n + 1) / 2);
        return new Held(
            Enumerable.Range(0, n).Select(i => "n" + i).ToArray(),
            Enumerable.Range(0, n)
                .Select(i => (double)(n - i + (rest / n) + (i < rest % n ? 1 : 0)))
                .ToArray());
    }

    private static List<Deck> Alone(IEnumerable<Held> lists) =>
        lists.Select((held, m) => Deck.Of(held.Weights, Permute.Key("joint", "M" + m))).ToList();

    /// <summary>
    /// The decks of the lists dealt together; every card whose text is asked lands in
    /// <paramref name="asked"/>.
    /// </summary>
    private static List<Deck> DecksOf(IReadOnlyList<Held> lists, List<int> asked)
    {
        List<Deck> alone = Alone(lists);
        return JointDeal.DealTogether(lists
            .Select((held, m) => new JointDeal.Member(
                alone[m],
                card =>
                {
                    asked.Add(card);
                    return held.Texts[card];
                },
                JointDeal.CrowdOf(Deck.ShapeOf(held.Weights), card => held.Texts[card])))
            .ToList());
    }

    private static List<string[]> Deal(IReadOnlyList<Held> lists, int count)
    {
        List<Deck> decks = DecksOf(lists, new List<int>());
        return Enumerable.Range(0, count)
            .Select(row => lists.Select((held, m) => held.Texts[decks[m].CategoryAt(row)]).ToArray())
            .ToList();
    }

    private static int Repeats(IEnumerable<string[]> rows) =>
        rows.Count(row => row.Distinct().Count() < row.Length);

    private static string Counted(IEnumerable<string> texts) =>
        string.Join(" ", texts.GroupBy(text => text)
            .OrderBy(held => held.Key, StringComparer.Ordinal)
            .Select(held => $"{held.Key}:{held.Count()}"));

    [Fact]
    public void Keeps_both_shares_and_repeats_nothing_from_the_first_ten_rows_on()
    {
        List<string[]> rows = Deal(new[] { Half, Half }, 1000);
        Assert.Equal(0, Repeats(rows));
        for (int m = 0; m < 2; m++)
        {
            Assert.Equal("a:500 b:300 c:200", Counted(rows.Select(row => row[m])));
            Assert.Equal("a:5 b:3 c:2", Counted(rows.Take(10).Select(row => row[m])));
        }
    }

    [Fact]
    public void Leaves_the_rows_that_have_no_arrangement_and_no_more_of_them()
    {
        List<string[]> rows = Deal(new[] { Listed("a,b", "60,40"), Half }, 1000);
        Assert.Equal(100, Repeats(rows));
        Assert.Equal("a:600 b:400", Counted(rows.Select(row => row[0])));
        Assert.Equal("a:500 b:300 c:200", Counted(rows.Select(row => row[1])));
    }

    [Fact]
    public void A_row_of_names_costs_ten_rows_and_not_the_whole_block()
    {
        foreach (Held[] lists in new[]
                 {
                     new[] { Names(200, 30_000), Names(200, 30_000) },
                     new[] { Names(200, 30_011), Names(200, 30_011) },
                     new[] { Names(200, 30_011), Half },
                 })
        {
            var asked = new List<int>();
            List<Deck> decks = DecksOf(lists, asked);
            for (int row = 0; row < 10; row++)
            {
                foreach (Deck deck in decks)
                {
                    deck.CategoryAt(row);
                }
            }

            Assert.Equal(20, asked.Count);
        }
    }

    [Fact]
    public void Parts_of_any_size_repeat_nothing_and_keep_every_window()
    {
        foreach (Held[] lists in new[]
                 {
                     new[] { Thirds, Thirds },
                     new[] { Names(90, 5_011), Names(90, 5_011) },
                     new[] { Names(120, 7_919), Names(120, 7_919), Names(120, 7_919) },
                     new[] { Names(90, 5_011), Names(120, 7_919), Thirds },
                 })
        {
            const int count = 9_000;
            List<string[]> rows = Deal(lists, count);
            Assert.Equal(0, Repeats(rows));
            List<Deck> alone = Alone(lists);
            for (int m = 0; m < lists.Length; m++)
            {
                int w = alone[m].W;
                for (int start = 0; start + w <= count; start += w)
                {
                    IEnumerable<string> dealt = Enumerable.Range(start, w)
                        .Select(row => lists[m].Texts[alone[m].CategoryAt(row)]);
                    Assert.Equal(
                        Counted(dealt), Counted(rows.Skip(start).Take(w).Select(row => row[m])));
                }
            }
        }
    }

    [Fact]
    public void No_ten_rows_pass_the_crowd_of_a_deck()
    {
        foreach (Held held in new[]
                 {
                     Half,
                     Thirds,
                     Listed("a,b,a", "41,42,17"),
                     new Held(new[] { "a", "b", "c", "a" }, new double[] { 50, 61, 7, 5 }),
                     new Held(new[] { "a", "b", "c", "a" }, new double[] { 500, 611, 72, 59 }),
                 })
        {
            long crowd = JointDeal.CrowdOf(Deck.ShapeOf(held.Weights), card => held.Texts[card]);
            for (int seed = 0; seed < 20; seed++)
            {
                Deck deck = Deck.Of(held.Weights, Permute.Key("crowd", seed.ToString()));
                for (int ten = 0; ten < deck.W; ten += 10)
                {
                    int most = Enumerable.Range(ten, Math.Min(10, deck.W - ten))
                        .GroupBy(row => held.Texts[deck.CategoryAt(row)])
                        .Max(rows => rows.Count());
                    Assert.True(most <= crowd, $"{most} rows of ten, and the crowd is {crowd}");
                }
            }
        }
    }
}
