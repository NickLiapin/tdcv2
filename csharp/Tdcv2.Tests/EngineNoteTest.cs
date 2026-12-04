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
    /// <summary>The shared cli.json case's config: the bounded repair cannot place 8 of its 25 rows.</summary>
    private const string Tight =
        "<tdc><env count=\"25\" seed=\"blocks\" local=\"en\"><uniq>"
        + "<sequence name=\"G\"><gen type=\"text\" value=\"M,F\" percent=\"50,50\"/></sequence>"
        + "<switch name=\"F\" on=\"G\"><case is=\"M\"><gen type=\"text\" value=\"m1,m2,m3\"/></case>"
        + "<case is=\"F\"><gen type=\"text\" value=\"f1,f2,f3\"/></case></switch>"
        + "<sequence name=\"L\"><gen type=\"text\" value=\"a,b,c,d,e\"/></sequence>"
        + "</uniq></env><block><line><data>${{G}}|${{F}}|${{L}}</data></line></block></tdc>";

    private const string Said =
        "uniq \"G × F × L\" is too tight to repair without holding the whole table (8 row(s) "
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
        _ = Build(notes, null, Tight.Replace("count=\"25\"", "count=\"10\"")).ToString();
        Assert.Empty(notes);
    }
}
