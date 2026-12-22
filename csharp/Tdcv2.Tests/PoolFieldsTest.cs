using Tdcv2.Errors;
using Tdcv2.Packs;
using Tdcv2.Parser;
using Tdcv2.Validation;

namespace Tdcv2.Tests;

/// <summary>The dotted names a pool member's named fields are read by.</summary>
public class PoolFieldsTest
{
    /// <summary>Fields b and a are kept apart; z stands above them and c below.</summary>
    private const string Member =
        "<sequence name=\"s\"><gen name=\"z\" type=\"number\" value=\"1..3\"/>"
        + "<distinct><gen name=\"b\" type=\"number\" value=\"1..3\"/>"
        + "<gen name=\"a\" type=\"number\" value=\"1..3\"></gen></distinct>"
        + "<gen name=\"c\" type=\"number\" value=\"1..3\"/></sequence>";

    private static List<Diagnostic> Check(string cell)
    {
        string config =
            "<tdc><env count=\"6\" seed=\"s\" local=\"en\">"
            + $"<pool name=\"P\" count=\"6\">{Member}</pool>"
            + $"<pool name=\"W\" count=\"2\" per=\"row\">{Member}</pool>"
            + "<sequence name=\"R\"><gen type=\"pool\" value=\"P\"/></sequence></env>"
            + $"<block><line><data>{cell}</data></line></block></tdc>";
        return Validator
            .Validate(TdcParserFacade.Parse(config).Tree, null, DataPacks.Discover())
            .ToList();
    }

    [Theory]
    [InlineData("${{R.s.z}} ${{R.s.b}} ${{R.s.a}} ${{R.s.c}}")]
    [InlineData("${{W.s.z}} ${{W.s.b}} ${{W.s.a}} ${{W.s.c}}")]
    public void AFieldADistinctKeepsApartIsAFieldOfTheMember(string cell) =>
        Assert.Empty(Check(cell));

    [Fact]
    public void TheFieldsAreListedInTheOrderTheyAreWritten()
    {
        Diagnostic typo = Assert.Single(Check("${{R.s.bb}}"));
        Assert.Equal("TDC193", typo.Code);
        Assert.Equal("Fields of \"R\": s, s.z, s.b, s.a, s.c.", typo.Hint);
    }
}
