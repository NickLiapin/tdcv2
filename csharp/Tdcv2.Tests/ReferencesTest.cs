using System.Diagnostics;
using Tdcv2.Format;
using Tdcv2.Packs;

namespace Tdcv2.Tests;

/// <summary>The references written in a text, found in one pass.</summary>
public class ReferencesTest
{
    private static string[] Bodies(string text) =>
        References.In(text).Select(r => r.Body).ToArray();

    [Fact]
    public void TheFirstClosingBraceEndsAReference()
    {
        Assert.Equal(new[] { "X", " Y | upper " }, Bodies("a${{X}}b${{ Y | upper }}"));
        Assert.Equal(new[] { "c" }, Bodies("${{a}b}}${{c}}"));
        Assert.Equal(new[] { "a${{b" }, Bodies("${{a${{b}}"));
        Assert.Equal(new[] { "" }, Bodies("${{}}"));
        Assert.Empty(Bodies("${{a} ${{b"));
        Assert.Equal(new[] { "é" }, Bodies("$${{é}}}"));
    }

    [Fact]
    public void AReferenceKnowsWhereItStands()
    {
        Assert.Equal(new WrittenReference("X", 2, 8), Assert.Single(References.In("ab${{X}}c")));
    }

    [Fact]
    public void TheTextAroundTheColumnsOfAnAddress()
    {
        Assert.Equal(
            new[] { "person.", ".firstName" },
            DynamicAddress.Pieces("person.${{Gender}}.firstName"));
        Assert.Equal(new[] { "", "", "" }, DynamicAddress.Pieces("${{A}}${{B}}"));
        Assert.Equal(new[] { "person.lastName" }, DynamicAddress.Pieces("person.lastName"));
        Assert.Equal(new[] { "a.${{B" }, DynamicAddress.Pieces("a.${{B"));
    }

    /// <summary>Reading on to the end of the text from every opening, this took minutes.</summary>
    [Fact]
    public void ALongRunOfOpeningsIsReadOnce()
    {
        var clock = Stopwatch.StartNew();
        Assert.Empty(References.In(string.Concat(Enumerable.Repeat("${{", 200_000))));
        Assert.Empty(References.In(string.Concat(Enumerable.Repeat("${{a}", 200_000))));
        Assert.Single(DynamicAddress.Pieces(string.Concat(Enumerable.Repeat("${{", 200_000))));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
    }
}
