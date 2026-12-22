using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Tdcv2.Maths;
using Xunit;

namespace Tdcv2.Tests;

/// <summary>TdcMath against the shared cross-language vectors, bit for bit.</summary>
/// <remarks>
/// The reference implementation checks that <c>value</c> is within 4 ulp of the true answer. What a
/// port has to show is that it returns the SAME double, at the arguments where a different order of
/// operations or a host libm would not: next to zeros and poles, and very far out.
/// </remarks>
public class MathVectorsTest
{
    [Fact]
    public void EveryFunctionGivesTheSharedDouble()
    {
        using JsonDocument fixture = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(PrngVectorsTest.FixturesDir(), "math-vectors.json")));
        int seen = 0;
        foreach (JsonElement vector in fixture.RootElement.GetProperty("vectors").EnumerateArray())
        {
            string fn = vector.GetProperty("fn").GetString()!;
            double[] a = vector.GetProperty("args").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            double expected = vector.GetProperty("value").GetDouble();
            double actual = Call(fn, a);
            Assert.True(
                BitConverter.DoubleToInt64Bits(expected) == BitConverter.DoubleToInt64Bits(actual),
                $"{fn}({string.Join(", ", a.Select(x => x.ToString("R")))}): {actual:R}, expected {expected:R}");
            seen++;
        }

        Assert.True(seen > 500);
    }

    private static double Call(string fn, double[] a) => fn switch
    {
        "sqrt" => TdcMath.Sqrt(a[0]),
        "exp" => TdcMath.Exp(a[0]),
        "log" => TdcMath.Log(a[0]),
        "log2" => TdcMath.Log2(a[0]),
        "log10" => TdcMath.Log10(a[0]),
        "log1p" => TdcMath.Log1p(a[0]),
        "expm1" => TdcMath.Expm1(a[0]),
        "sin" => TdcMath.Sin(a[0]),
        "cos" => TdcMath.Cos(a[0]),
        "tan" => TdcMath.Tan(a[0]),
        "asin" => TdcMath.Asin(a[0]),
        "acos" => TdcMath.Acos(a[0]),
        "atan" => TdcMath.Atan(a[0]),
        "atan2" => TdcMath.Atan2(a[0], a[1]),
        "sinh" => TdcMath.Sinh(a[0]),
        "cosh" => TdcMath.Cosh(a[0]),
        "tanh" => TdcMath.Tanh(a[0]),
        "asinh" => TdcMath.Asinh(a[0]),
        "acosh" => TdcMath.Acosh(a[0]),
        "atanh" => TdcMath.Atanh(a[0]),
        "cbrt" => TdcMath.Cbrt(a[0]),
        "hypot" => TdcMath.Hypot(a[0], a[1]),
        "pow" => TdcMath.Pow(a[0], a[1]),
        "gauss" => TdcMath.Gauss(a[0], a[1], a[2]),
        "erf" => TdcMath.Erf(a[0]),
        "erfc" => TdcMath.Erfc(a[0]),
        "gamma" => TdcMath.Gamma(a[0]),
        "lgamma" => TdcMath.Lgamma(a[0]),
        "digamma" => TdcMath.Digamma(a[0]),
        "zeta" => TdcMath.Zeta(a[0]),
        "beta" => TdcMath.Beta(a[0], a[1]),
        "degrees" => TdcMath.Degrees(a[0]),
        "radians" => TdcMath.Radians(a[0]),
        _ => throw new ArgumentException("no such function: " + fn),
    };
}
