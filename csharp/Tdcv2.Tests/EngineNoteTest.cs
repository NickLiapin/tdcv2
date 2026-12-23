using System;
using System.Collections.Generic;
using System.IO;
using Tdcv2;
using Xunit;

namespace Tdcv2.Tests;

/// <summary>
/// <c>Tdc.Options.OnNote</c>: engine 3 handing a too-tight <c>&lt;uniq&gt;</c> to the in-memory
/// engine is said once, through the callback, whichever way the output is taken.
/// </summary>
/// <remarks>
/// The command line's wording is pinned by the shared cli.json case; these pin what only the
/// library can show — that the parallel write, which discovers the tightness in a planning pass
/// and then falls back, still says it exactly once.
/// </remarks>
public class EngineNoteTest
{
    /// <summary>The shared cli.json case's config: the four rows of F need all four letters, and
    /// the one <c>d</c> stands on a row the bounded repair does not look at.</summary>
    private const string Tight =
        "<tdc><env count=\"50\" seed=\"pool\" local=\"en\"><uniq>"
        + "<sequence name=\"G\"><gen type=\"text\" value=\"M,F\" percent=\"92,8\"/></sequence>"
        + "<switch name=\"F\" on=\"G\"><case is=\"M\"><gen type=\"number\" value=\"1..900\"/></case>"
        + "<case is=\"F\"><gen type=\"text\" value=\"f1\"/></case></switch>"
        + "<sequence name=\"L\"><gen type=\"text\" value=\"a,b,c,d\" percent=\"32,32,34,2\"/></sequence>"
        + "</uniq></env><block><line><data>${{G}}|${{F}}|${{L}}</data></line></block></tdc>";

    private const string Said =
        "uniq \"G × F × L\" is too tight to repair without holding the whole table (1 row(s) "
        + "couldn't be placed), so engine 1 (in memory) runs it and its memory grows with the row "
        + "count";

    private static Tdc Build(List<string> notes, int? engine = null, string config = Tight) =>
        new(new Tdc.Options { ConfigString = config, Engine = engine, OnNote = notes.Add });

    [Fact]
    public void TheFallbackIsSaidOnceWhenTheTextIsTaken()
    {
        var notes = new List<string>();
        Tdc data = Build(notes);
        _ = data.ToString();
        _ = data.ToString();
        Assert.Equal(new[] { Said }, notes);
    }

    [Fact]
    public void AParallelWriteSaysItOnceAndNotOncePerPass()
    {
        var notes = new List<string>();
        string target = Path.Combine(
            Path.GetTempPath(), "tdcv2-note-" + Guid.NewGuid().ToString("N"));
        try
        {
            Build(notes).WriteFile(target, 4);
            Assert.Equal(new[] { Said }, notes);
            Assert.Equal(Build(new List<string>()).ToString(), File.ReadAllText(target));
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public void ANamedEngineRefusesAndSaysNothingElse()
    {
        var notes = new List<string>();
        Assert.Throws<InvalidOperationException>(() => Build(notes, 3).ToString());
        Assert.Empty(notes);
    }

    [Fact]
    public void ARepairThatSucceedsIsNotNews()
    {
        var notes = new List<string>();
        _ = Build(notes, null, Tight.Replace("32,32,34,2", "25,25,25,25")).ToString();
        Assert.Empty(notes);
    }
}
