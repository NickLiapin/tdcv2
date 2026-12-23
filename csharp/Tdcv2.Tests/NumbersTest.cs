using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Tdcv2.Generators;
using Tdcv2.Prng;
using Tdcv2.Stats;

namespace Tdcv2.Tests;

/// <summary>How a number becomes text and is read back: a double against the shared vectors, a counter at its edges.</summary>
public class NumbersTest
{
    [Fact]
    public void ADoublePrintsAsTheReferencePrintsIt()
    {
        string path = Path.Combine(PrngVectorsTest.FixturesDir(), "number-vectors.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        int count = 0;
        foreach (JsonElement v in document.RootElement.GetProperty("vectors").EnumerateArray())
        {
            string bits = v.GetProperty("bits").GetString()!;
            double value = BitConverter.Int64BitsToDouble(
                unchecked((long)ulong.Parse(bits, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
            Assert.Equal($"{bits} {v.GetProperty("text").GetString()}", $"{bits} {Numbers.ToText(value)}");
            count++;
        }

        Assert.True(count > 400);
    }

    [Fact]
    public void ATextCountsAsTheNumberTheReferenceReads()
    {
        string path = Path.Combine(PrngVectorsTest.FixturesDir(), "number-vectors.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        int count = 0;
        foreach (JsonElement r in document.RootElement.GetProperty("reads").EnumerateArray())
        {
            string text = r.GetProperty("text").GetString()!;
            double value = Numbers.Parse(text);
            string bits = double.IsNaN(value)
                ? "NaN"
                : BitConverter.DoubleToInt64Bits(value).ToString("x16", CultureInfo.InvariantCulture);
            Assert.Equal($"{text}: {r.GetProperty("bits").GetString()}", $"{text}: {bits}");
            count++;
        }

        Assert.True(count > 80);
    }

    [Fact]
    public void ARangeWiderThanOneDrawReadsItsDrawsAsOneInteger()
    {
        string path = Path.Combine(PrngVectorsTest.FixturesDir(), "range-vectors.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        int count = 0;
        foreach (JsonElement v in document.RootElement.GetProperty("vectors").EnumerateArray())
        {
            BigInteger size = BigInteger.Parse(v.GetProperty("size").GetString()!, CultureInfo.InvariantCulture);
            uint[] draws = v.GetProperty("draws").EnumerateArray().Select(d => d.GetUInt32()).ToArray();
            string offset = v.GetProperty("offset").GetString()!;
            Assert.Equal($"{size}: {draws.Length}", $"{size}: {Offsets.DrawsNeeded(size)}");
            Assert.Equal($"{size}: {offset}", $"{size}: {Offsets.Of(size, draws)}");
            if (size <= long.MaxValue)
            {
                Assert.Equal($"{size}: {offset}", $"{size}: {Offsets.Of((long)size, draws[0], draws[1])}");
            }

            count++;
        }

        Assert.True(count > 100);
    }

    [Theory]
    [InlineData("0", "9223372036854775807", 1, true, "9223372036854775807")]
    [InlineData("9223372036854775807", "9223372036854775807", 2, false, "-9223372036854775807")]
    [InlineData("0", "-9223372036854775808", 1, true, "-9223372036854775808")]
    public void ACounterReachesTheEndsOfSixtyFourBits(
        string value, string step, long row, bool up, string expected) =>
        Assert.Equal(expected, Counter.ValueAt(Attrs(value, step), row, up));

    [Fact]
    public void ACounterPastTheEndIsRefusedByName()
    {
        var e = Assert.Throws<ArgumentException>(
            () => Counter.ValueAt(Attrs("0", "-9223372036854775808"), 1, false));
        Assert.Equal(
            "a counter cannot reach 9223372036854775808: it is outside the signed 64-bit range",
            e.Message);
    }

    private static Dictionary<string, string> Attrs(string value, string step) =>
        new() { ["value"] = value, ["step"] = step };
}
