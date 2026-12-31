using Tdcv2.Stats;

namespace Tdcv2.Tests;

/// <summary>
/// The tables of <c>poisson</c> and <c>zipf</c> are worked out once for the same parameters: the
/// engine that makes a row at a time reads the parameters again for every row.
/// </summary>
public sealed class DistributionTablesTest
{
    private static double[] Table(params string[] pairs)
    {
        var attrs = new Dictionary<string, string>();
        for (int i = 0; i < pairs.Length; i += 2)
        {
            attrs[pairs[i]] = pairs[i + 1];
        }

        return Stats.Distribution.Parse(attrs).Table!;
    }

    private static double[] Zipf(string n, string s) => Table("distribution", "zipf", "n", n, "s", s);

    private static double[] Poisson(string lambda) => Table("distribution", "poisson", "lambda", lambda);

    [Fact]
    public void TheSameParametersGiveTheSameTable()
    {
        Assert.Same(Zipf("500", "1.1"), Zipf("500", "1.1"));
        Assert.Same(Poisson("40"), Poisson("40"));
    }

    [Fact]
    public void OtherParametersGiveAnother()
    {
        Assert.NotEqual(Zipf("500", "1.1"), Zipf("500", "1.2"));
        Assert.Equal(501, Zipf("501", "1.1").Length);
        Assert.NotEqual(Poisson("40"), Poisson("41"));
    }

    [Fact]
    public void ATableIsRightAfterManyOthersWereAskedFor()
    {
        double[] before = Zipf("300", "1.3");
        for (int n = 1; n <= 200; n++)
        {
            Zipf($"{n}", "0.9");
        }

        Assert.Equal(before, Zipf("300", "1.3"));
    }
}
