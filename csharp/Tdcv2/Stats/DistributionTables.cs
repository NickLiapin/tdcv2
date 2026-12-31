namespace Tdcv2.Stats;

/// <summary>
/// The cumulative tables <c>poisson</c> and <c>zipf</c> are drawn through, kept between values.
/// </summary>
/// <remarks>
/// A table depends on the parameters alone, and one over ten thousand ranks takes milliseconds to
/// work out. An engine that makes a row at a time reads the parameters again for every row, so
/// without this it built the whole table for each value.
/// </remarks>
internal static class DistributionTables
{
    /// <summary>How many tables are kept: a parameter that reads a column asks for a new one on many rows.</summary>
    private const int MostTables = 64;

    /// <summary>How many numbers the kept tables may hold together; the largest table alone fits.</summary>
    private const long MostNumbers = 1 << 24;

    private sealed record Kept(string Name, double First, double Second, double[] Table);

    private static readonly object Keeping = new();

    /// <summary>Newest first. Replaced whole and never changed, so a reader needs no lock.</summary>
    private static volatile Kept[] _kept = Array.Empty<Kept>();

    /// <summary>
    /// The table of this distribution and these parameters, worked out the first time it is asked for.
    /// </summary>
    internal static double[] Of(string name, double first, double second, Func<double[]> build)
    {
        if (Find(name, first, second) is { } known)
        {
            return known;
        }

        lock (Keeping)
        {
            return Find(name, first, second) ?? Keep(new Kept(name, first, second, build()));
        }
    }

    private static double[]? Find(string name, double first, double second)
    {
        foreach (Kept each in _kept)
        {
            if (each.First == first && each.Second == second && each.Name == name)
            {
                return each.Table;
            }
        }

        return null;
    }

    private static double[] Keep(Kept made)
    {
        long numbers = made.Table.Length;
        _kept = _kept.Take(MostTables - 1)
            .TakeWhile(each => (numbers += each.Table.Length) <= MostNumbers)
            .Prepend(made).ToArray();
        return made.Table;
    }
}
