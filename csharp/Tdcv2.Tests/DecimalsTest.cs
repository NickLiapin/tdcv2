using System;
using System.IO;
using System.Text.Json;
using Tdcv2.Stats;
using Xunit;

namespace Tdcv2.Tests;

/// <summary>Arithmetic on the numbers as they are written, against answers worked out on fractions.</summary>
public class DecimalsTest
{
    private static JsonDocument Fixture() => JsonDocument.Parse(File.ReadAllText(
        Path.Combine(PrngVectorsTest.FixturesDir(), "decimal-vectors.json")));

    [Fact]
    public void AnOperatorGivesTheDoubleNearestToTheExactAnswer()
    {
        using JsonDocument fixture = Fixture();
        int seen = 0;
        foreach (JsonElement v in fixture.RootElement.GetProperty("arithmetic").EnumerateArray())
        {
            double a = v.GetProperty("a").GetDouble();
            double b = v.GetProperty("b").GetDouble();
            double expected = v.GetProperty("value").GetDouble();
            double actual = v.GetProperty("op").GetString() switch
            {
                "+" => Decimals.Plus(a, b),
                "-" => Decimals.Minus(a, b),
                "*" => Decimals.Times(a, b),
                "/" => Decimals.DividedBy(a, b),
                "%" => Decimals.Remainder(a, b),
                "pow" => Decimals.Power(a, b),
                _ => throw new InvalidOperationException(v.ToString()),
            };
            Assert.True(
                BitConverter.DoubleToInt64Bits(expected) == BitConverter.DoubleToInt64Bits(actual),
                $"{v}: {actual:R}");
            seen++;
        }

        Assert.True(seen > 1000);
    }

    [Fact]
    public void WhatIsRoundedIsTheNumberThatIsPrinted()
    {
        using JsonDocument fixture = Fixture();
        foreach (JsonElement v in fixture.RootElement.GetProperty("rounding").EnumerateArray())
        {
            Assert.Equal(
                v.GetProperty("text").GetString(),
                Stats.Distribution.ToFixed(v.GetProperty("number").GetDouble(), v.GetProperty("decimals").GetInt32()));
        }
    }

    [Fact]
    public void WhatIsNoNumberIsLeftToTheDouble()
    {
        Assert.Equal(double.NaN, Decimals.Plus(double.NaN, 1));
        Assert.Equal(double.PositiveInfinity, Decimals.Times(double.PositiveInfinity, 2));
        Assert.Equal(double.PositiveInfinity, Decimals.DividedBy(1, 0));
        Assert.Equal(double.NaN, Decimals.DividedBy(0, 0));
    }
}
