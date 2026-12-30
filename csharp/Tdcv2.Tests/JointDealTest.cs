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
        return JointDeal.DealTogether(
                lists
                    .Select((held, m) => new[]
                    {
                        new JointDeal.Member(
                            alone[m],
                            card =>
                            {
                                asked.Add(card);
                                return held.Texts[card];
                            },
                            JointDeal.CrowdOf(Deck.ShapeOf(held.Weights), card => held.Texts[card])),
                    })
                    .ToList(),
                long.MaxValue)
            .SelectMany(decks => decks)
            .ToList();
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

    // Decks on some of the rows: those where K is M, or F.
    private static readonly Held Deciding = Listed("M,F", "40,60");
    private static readonly Deck DecidingDeck = Named(Deciding, "K");

    private static Deck Named(Held held, string name) =>
        Deck.Of(held.Weights, Permute.Key("joint", name));

    private static JointDeal.Standing Where(string value)
    {
        int[] laneOf = Deciding.Texts.Select(one => one == value ? 0 : -1).ToArray();
        Tally rows = Tally.OfDeck(DecidingDeck, 1, laneOf);
        return new JointDeal.Standing(rows.Before, held => rows.RowOf(0, held), DecidingDeck.W);
    }

    private static JointDeal.Member MemberOf(
        Held held, string name, JointDeal.Standing? stands = null, bool still = false) =>
        new(
            Named(held, name), card => held.Texts[card],
            JointDeal.CrowdOf(Deck.ShapeOf(held.Weights), card => held.Texts[card]), stands, still);

    /// <summary>
    /// A list of a member, and the value of K on whose rows it stands; null for every row.
    /// </summary>
    private sealed record Part(string? On, Held List);

    private static readonly Part[][] Beside =
    {
        new[] { new Part(null, Half) },
        new[] { new Part("M", Half), new Part("F", Listed("c,d", "50,50")) },
    };

    private static List<List<Deck>> Seated(Part[][] sides) =>
        JointDeal.DealTogether(
            sides
                .Select((side, m) => side
                    .Select((part, d) => MemberOf(
                        part.List, $"{m}#{d}", part.On is null ? null : Where(part.On)))
                    .ToList())
                .ToList(),
            long.MaxValue);

    /// <summary>The text of every member on every row; blank where it has none.</summary>
    private static List<string[]> RowsOf(Part[][] sides, int count)
    {
        List<List<Deck>> decks = Seated(sides);
        var places = new Dictionary<string, JointDeal.Standing>
        {
            ["M"] = Where("M"),
            ["F"] = Where("F"),
        };
        string TextOf(int m, int row)
        {
            for (int d = 0; d < sides[m].Length; d++)
            {
                Part part = sides[m][d];
                long place = part.On is null ? row : places[part.On].PlaceOf(row);
                if (place >= 0)
                {
                    return part.List.Texts[decks[m][d].CategoryAt(place)];
                }
            }

            return "";
        }

        return Enumerable.Range(0, count)
            .Select(row => Enumerable.Range(0, sides.Length).Select(m => TextOf(m, row)).ToArray())
            .ToList();
    }

    private static int Clashes(IEnumerable<string[]> rows) =>
        Repeats(rows.Select(row => row.Where(text => text.Length > 0).ToArray()));

    [Fact]
    public void Decks_on_some_of_the_rows_keep_their_shares_and_so_does_the_one_on_every_row()
    {
        List<string[]> rows = RowsOf(Beside, 1000);
        Assert.Equal(0, Clashes(rows));
        Assert.Equal("a:500 b:300 c:200", Counted(rows.Select(row => row[0])));
        IEnumerable<string> At(int card) =>
            rows.Where((_, row) => DecidingDeck.CategoryAt(row) == card).Select(row => row[1]);
        Assert.Equal("a:200 b:120 c:80", Counted(At(0)));
        Assert.Equal("c:300 d:300", Counted(At(1)));
    }

    [Fact]
    public void A_text_that_fills_their_rows_is_taken_off_the_deck_on_every_row()
    {
        // c stands on 60 + 40 percent of the M rows, so the first deck prints none there.
        List<string[]> rows = RowsOf(
            new[]
            {
                new[] { new Part(null, Listed("c,a,b", "40,40,20")) },
                new[] { new Part("M", Listed("c,b", "60,40")) },
                new[]
                {
                    new Part("M", Listed("a,b,c,d", "10,10,40,40")),
                    new Part("F", Listed("d,b,a,c", "40,30,20,10")),
                },
            },
            1000);
        Assert.Equal(0, Clashes(rows));
        Assert.Equal("a:400 b:200 c:400", Counted(rows.Select(row => row[0])));
        Assert.Equal(":600 b:160 c:240", Counted(rows.Select(row => row[1])));
        Assert.Equal("a:160 b:220 c:220 d:400", Counted(rows.Select(row => row[2])));
    }

    [Fact]
    public void Decks_on_some_of_the_rows_are_read_the_same_whichever_place_is_asked_for_first()
    {
        List<Deck> decks = Seated(Beside).SelectMany(side => side).ToList();
        List<Deck> again = Seated(Beside).SelectMany(side => side).ToList();
        for (int d = 0; d < decks.Count; d++)
        {
            int[] inOrder =
                Enumerable.Range(0, 2500).Select(place => decks[d].CategoryAt(place)).ToArray();
            for (int k = 0; k < 2500; k += 13)
            {
                int place = k * 1601 % 2500;
                Assert.Equal(inOrder[place], again[d].CategoryAt(place));
            }
        }
    }

    [Fact]
    public void Decks_another_column_counts_keep_the_cards_they_were_dealt()
    {
        Deck own = Named(Half, "B");
        List<List<Deck>> decks = JointDeal.DealTogether(
            new[]
            {
                new[] { MemberOf(Half, "A") },
                new[] { MemberOf(Half, "B", Where("M"), still: true) },
            },
            long.MaxValue);
        for (int place = 0; place < 800; place++)
        {
            Assert.Equal(own.CategoryAt(place), decks[1][0].CategoryAt(place));
        }
    }

    [Fact]
    public void The_looking_stops_where_no_arrangement_exists()
    {
        // Every M row holds a and b already, and the first deck has nothing else to print.
        List<string[]> rows = RowsOf(
            new[]
            {
                new[] { new Part(null, Listed("a,b", "50,50")) },
                new[] { new Part("M", Listed("a,b", "50,50")) },
                new[] { new Part("M", Listed("b,a", "50,50")) },
            },
            1000);
        Assert.Equal("a:500 b:500", Counted(rows.Select(row => row[0])));
        Assert.Equal(400, Clashes(rows));
    }

    [Theory]
    [InlineData(3, 10)]
    [InlineData(12, 100)]
    [InlineData(101, 1000)]
    public void A_deck_with_few_rows_to_read_is_worked_out_ten_or_a_hundred_at_a_time(int most, int rows)
    {
        int asked = 0;
        JointDeal.Standing own = Where("M");
        JointDeal.Standing counted = own with
        {
            PlaceOf = idx =>
            {
                asked++;
                return own.PlaceOf(idx);
            },
        };
        List<List<Deck>> decks = JointDeal.DealTogether(
            new[] { new[] { MemberOf(Half, "A") }, new[] { MemberOf(Half, "B", counted) } }, most);
        decks[0][0].CategoryAt(0);
        Assert.Equal(rows, asked);
    }
}
