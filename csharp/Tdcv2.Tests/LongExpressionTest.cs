namespace Tdcv2.Tests;

/// <summary>
/// An expression has no length limit: its terms stand side by side, one after another, and each walk
/// over them is a loop. A walk that called itself for every term ended the process.
/// </summary>
public class LongExpressionTest
{
    private const int Terms = 50_000;

    [Theory]
    [InlineData("", "+1-1", "1\n2\n3\n")]
    [InlineData("X==0||", "==2", "false\ntrue\nfalse\n")]
    [InlineData("is_empty(X)?0:", "==2", "false\ntrue\nfalse\n")]
    public void FiftyThousandTermsAreWorkedOut(string before, string after, string expected)
    {
        string expression = Repeat(before, Terms) + "X" + (before == "" ? Repeat(after, Terms / 2) : after);
        string config = "<tdc><env count=\"3\" seed=\"s\">"
            + "<sequence name=\"X\"><gen type=\"increment\" value=\"1\"/></sequence>"
            + $"<sequence name=\"A\"><gen type=\"formula\" expr=\"{expression}\"/></sequence>"
            + "</env><block><line><data>${{A}}</data></line></block></tdc>";

        Assert.Equal(expected, new Tdc(new Tdc.Options { ConfigString = config }).ToString());
    }

    private static string Repeat(string text, int times) => string.Concat(Enumerable.Repeat(text, times));
}
