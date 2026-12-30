using Tdcv2.Engine;

namespace Tdcv2.Tests;

/// <summary>The repair pool of a <c>&lt;uniq&gt;</c> group: what it looks at, not only what it answers.</summary>
public class UniqPoolTest
{
    private sealed class Counting : ExactUniq.IMembership
    {
        internal int Asked { get; private set; }

        public bool Has(string key)
        {
            this.Asked++;
            return false;
        }
    }

    [Fact]
    public void RowsThatShareABlankAreNotComparedPairByPair()
    {
        // A member skipped by its parent= is blank on every row here, so only the sums vary and a
        // trade moves whole records. Every repeated row used to be tried against every other: 20,000
        // rows took seconds, and each doubling took four times longer.
        const int size = 2000;
        List<int> rows = Enumerable.Range(0, size).ToList();
        var columns = new IReadOnlyList<string>[]
        {
            rows.ConvertAll(_ => string.Empty),
            rows.ConvertAll(i => (i % 1800).ToString()),
        };
        var taken = new Counting();
        Assert.Null(UniqPool.EachBlock(columns, rows, null, taken, new ExactUniq.RepairReport(null)));
        Assert.True(taken.Asked <= size, $"asked {taken.Asked} times");
    }
}
