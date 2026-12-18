using System.Text.Json;
using Tdcv2.Engine;
using Tdcv2.Parser;
using Tdcv2.Validation;

namespace Tdcv2.Tests;

/// <summary>
/// A share inside an <c>if=</c> branch is a quota over THE ROWS THAT BRANCH TAKES (#74).
/// </summary>
/// <remarks>
/// <para>
/// Every branch used to be dealt over the whole run, and the condition only picked which rows kept
/// their value. <c>percent="70,20,10"</c> was then exact over all the rows — the ones the condition
/// turned away included — and whatever subset the condition kept came out near the share, never
/// on it.
/// </para>
/// <para>
/// An <c>if=</c> branch now follows the <c>&lt;switch&gt;</c> rule. A branch keyed on ONE value of
/// a plain list (every branch before it a test of the same column) is the subset
/// <c>parent="G.Male"</c> names: both engines number it by the rank in G's deck, so it streams and
/// the two agree row for row. Any other condition with a share in the branch is numbered in row
/// order, which only the in-memory engine can do; the router sends the config there.
/// </para>
/// <para>
/// One seed proves nothing — the old behaviour landed on the right count by luck now and then — so
/// each test sweeps seeds and asks for the same count EVERY time.
/// </para>
/// </remarks>
public class IfBranchQuotaTest
{
    private static string[] RowsOf(string config) =>
        new Tdc(new Tdc.Options { ConfigString = config }).ToString()
            .Split('\n')
            .Where(line => line.Length > 0)
            .ToArray();

    private static List<string[]> PerSeedRows(Func<string, string> config, int seeds = 20)
    {
        var runs = new List<string[]>();
        for (int s = 0; s < seeds; s++)
        {
            runs.Add(RowsOf(config("s" + s)));
        }

        return runs;
    }

    /// <summary>The distinct tallies of <paramref name="value"/> across the seeds — exactness is a set of one.</summary>
    private static int[] Tallies(IEnumerable<string[]> runs, string value) =>
        runs.Select(rows => rows.Count(r => r == value)).Distinct().OrderBy(n => n).ToArray();

    private static string EngineAttr(string? engine) => engine is null ? "" : $" engine=\"{engine}\"";

    /// <summary>200 rows, a hundred of them Male; the Male branch spends 20% on SPECIAL.</summary>
    private static string Simple(string seed, string? engine = null, string cond = "G == 'Male'") =>
        $"<tdc><env count=\"200\" seed=\"{seed}\" local=\"en\"{EngineAttr(engine)}>"
        + "<sequence name=\"G\"><gen type=\"text\" value=\"Male,Female\" percent=\"50,50\"/></sequence>"
        + "<sequence name=\"D\">"
        + $"<gen type=\"text\" value=\"SPECIAL,ordinary\" percent=\"20,80\" if=\"{cond}\"/>"
        + "<gen type=\"text\" value=\"other\" if=\"G == 'Female'\"/>"
        + "</sequence></env><block><line><data>${{G}},${{D}}</data></line></block></tdc>";

    private static void SameRuns(List<string[]> want, List<string[]> got)
    {
        Assert.Equal(want.Count, got.Count);
        for (int i = 0; i < want.Count; i++)
        {
            Assert.Equal(want[i], got[i]);
        }
    }

    // ── a branch keyed on one value ─────────────────────────────────────────────────────────────

    [Fact]
    public void AShareKeyedOnOneValueIsAQuotaOverTheBranch() =>
        Assert.Equal(new[] { 20 }, Tallies(PerSeedRows(s => Simple(s)), "Male,SPECIAL"));

    [Fact]
    public void AShareKeyedOnOneValueGivesTheSameRowsInMemoryAndStreaming()
    {
        List<string[]> memory = PerSeedRows(s => Simple(s, "1"));
        SameRuns(memory, PerSeedRows(s => Simple(s, "2")));
        Assert.Equal(new[] { 20 }, Tallies(memory, "Male,SPECIAL"));
    }

    [Theory]
    [InlineData("G.Male")]
    [InlineData("G == Male")]
    public void TheDottedAndBareWordSpellingsNameTheSameRows(string cond)
    {
        List<string[]> memory = PerSeedRows(s => Simple(s, "1", cond), 5);
        SameRuns(memory, PerSeedRows(s => Simple(s, "2", cond), 5));
        SameRuns(memory, PerSeedRows(s => Simple(s, "1"), 5));
        Assert.Equal(new[] { 20 }, Tallies(memory, "Male,SPECIAL"));
    }

    [Fact]
    public void ALaterBranchIsDealtOverItsOwnValueToo()
    {
        // The second branch's rows are G == 'Female' minus whatever the first took, which is
        // nothing — still one value's rows, still rankable.
        string Config(string seed, string engine) =>
            $"<tdc><env count=\"200\" seed=\"{seed}\" local=\"en\"{EngineAttr(engine)}>"
            + "<sequence name=\"G\"><gen type=\"text\" value=\"Male,Female\" percent=\"50,50\"/></sequence>"
            + "<sequence name=\"D\">"
            + "<gen type=\"text\" value=\"m\" if=\"G == 'Male'\"/>"
            + "<gen type=\"text\" value=\"RARE,usual\" percent=\"10,90\" if=\"G === 'Female'\"/>"
            + "</sequence></env><block><line><data>${{G}},${{D}}</data></line></block></tdc>";
        List<string[]> memory = PerSeedRows(s => Config(s, "1"));
        SameRuns(memory, PerSeedRows(s => Config(s, "2")));
        Assert.Equal(new[] { 10 }, Tallies(memory, "Female,RARE"));
    }

    [Fact]
    public void AnUnweightedListIsSpentEvenlyOverTheBranchOnBothEngines()
    {
        // As a single-key <case> does: the whole branch is the subset, not only a branch that
        // declares a percentage.
        string Config(string seed, string engine) =>
            $"<tdc><env count=\"200\" seed=\"{seed}\" local=\"en\" engine=\"{engine}\">"
            + "<sequence name=\"G\"><gen type=\"text\" value=\"M,F\" percent=\"50,50\"/></sequence>"
            + "<sequence name=\"N\"><gen type=\"text\" value=\"a,b,c,d\" if=\"G == 'M'\"/></sequence>"
            + "</env><block><line><data>${{G}}-${{N}}</data></line></block></tdc>";
        List<string[]> memory = PerSeedRows(s => Config(s, "1"));
        SameRuns(memory, PerSeedRows(s => Config(s, "2")));
        foreach (string[] rows in memory)
        {
            foreach (string v in new[] { "a", "b", "c", "d" })
            {
                Assert.Equal(25, rows.Count(r => r == "M-" + v));
            }
        }
    }

    // ── a branch keyed on a compound's field ────────────────────────────────────────────────────

    // A compound's field is dealt from its own deck, and both engines number a branch by it — the
    // in-memory engine from the field's layout, the streaming engine from the field advertised as
    // a parent. 200 rows: P.g is M on exactly 100, and the branch deals a,b,c,d over those hundred
    // ranks, 25 each.
    private const string Compound =
        "<sequence name=\"P\"><gen name=\"g\" type=\"text\" value=\"M,F\"/>"
        + "<gen name=\"h\" type=\"number\" value=\"1..9\"/></sequence>";

    private static string OnAField(string body, string seed, string? engine = null) =>
        $"<tdc><env count=\"200\" seed=\"{seed}\" local=\"en\"{EngineAttr(engine)}>{Compound}{body}</env>"
        + "<block><line><data>${{P.g}} ${{D}}</data></line></block></tdc>";

    [Theory]
    [InlineData("<sequence name=\"D\"><gen type=\"text\" value=\"a,b,c,d\" if=\"P.g == 'M'\"/></sequence>")]
    [InlineData("<switch name=\"D\" on=\"P.g\"><case is=\"M\"><gen type=\"text\" value=\"a,b,c,d\"/></case></switch>")]
    public void ABranchKeyedOnACompoundsFieldIsExactAndTheSameOnBothEngines(string body)
    {
        List<string[]> memory = PerSeedRows(s => OnAField(body, s, "1"), 5);
        SameRuns(memory, PerSeedRows(s => OnAField(body, s, "2"), 5));
        foreach (string v in new[] { "a", "b", "c", "d" })
        {
            Assert.Equal(new[] { 25 }, Tallies(memory, "M " + v));
        }
    }

    [Fact]
    public void AFieldDistinctRearrangedNumbersNoBranchOnEitherEngine()
    {
        // After <distinct> the field's deck no longer says which row holds which value.
        const string body =
            "<sequence name=\"Q\"><distinct><gen name=\"g\" type=\"text\" value=\"X,Y\"/>"
            + "<gen name=\"h\" type=\"text\" value=\"X,Y\"/></distinct></sequence>"
            + "<switch name=\"D\" on=\"Q.g\"><case is=\"X\"><gen type=\"text\" value=\"a,b,c,d\"/></case></switch>";
        string Distinct(string seed, string engine) =>
            OnAField(body, seed, engine).Replace("${{P.g}}", "${{Q.g}}");
        SameRuns(PerSeedRows(s => Distinct(s, "1"), 5), PerSeedRows(s => Distinct(s, "2"), 5));
    }

    // ── a branch the streaming engines cannot number ────────────────────────────────────────────

    /// <summary>Four values a quarter each; the branch takes two of them — a hundred rows of 200.</summary>
    private static string Union(string seed, string? engine = null) =>
        $"<tdc><env count=\"200\" seed=\"{seed}\" local=\"en\"{EngineAttr(engine)}>"
        + "<sequence name=\"X\"><gen type=\"text\" value=\"a,b,c,d\"/></sequence>"
        + "<sequence name=\"D\">"
        + "<gen type=\"text\" value=\"SPECIAL,ordinary\" percent=\"20,80\" if=\"X == 'a' || X == 'b'\"/>"
        + "</sequence></env><block><line><data>${{D}}</data></line></block></tdc>";

    [Fact]
    public void AShareOverAUnionIsStillAQuotaOverTheBranch() =>
        Assert.Equal(new[] { 20 }, Tallies(PerSeedRows(s => Union(s)), "SPECIAL"));

    [Fact]
    public void TheStreamingEngineRefusesAShareOverAUnionRatherThanApproximateIt()
    {
        Exception thrown = Assert.ThrowsAny<Exception>(() => RowsOf(Union("s0", "2")));
        Assert.Contains(
            "a percentage inside the if= branch if=\"X == 'a' || X == 'b'\" (\"D\")", thrown.Message);
    }

    [Fact]
    public void TheFallbackBranchIsCountedOverTheRowsItTakes()
    {
        string Config(string seed) =>
            $"<tdc><env count=\"200\" seed=\"{seed}\" local=\"en\">"
            + "<sequence name=\"G\"><gen type=\"text\" value=\"M,F\" percent=\"50,50\"/></sequence>"
            + "<sequence name=\"D\">"
            + "<gen type=\"text\" value=\"m\" if=\"G == 'M'\"/>"
            + "<gen type=\"text\" value=\"RARE,usual\" percent=\"10,90\"/>"
            + "</sequence></env><block><line><data>${{G}},${{D}}</data></line></block></tdc>";
        Assert.Equal(new[] { 10 }, Tallies(PerSeedRows(Config), "F,RARE"));
        Exception thrown = Assert.ThrowsAny<Exception>(
            () => RowsOf(Config("s0").Replace("local=\"en\"", "local=\"en\" engine=\"2\"")));
        Assert.Contains("a percentage inside the branch with no if= (\"D\")", thrown.Message);
    }

    /// <summary>The if-branch-shares cases engine 2 of the reference refuses, with its words.</summary>
    public static TheoryData<string, string> StreamingRefusals()
    {
        using JsonDocument engines = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(PrngVectorsTest.FixturesDir(), "engines.json")));
        using JsonDocument cases = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(PrngVectorsTest.FixturesDir(), "cases", "if-branch-shares.json")));
        var data = new TheoryData<string, string>();
        foreach (JsonElement node in cases.RootElement.GetProperty("cases").EnumerateArray())
        {
            string name = node.GetProperty("name").GetString()!;
            if (engines.RootElement.GetProperty("cases")
                    .TryGetProperty("if-branch-shares/" + name, out JsonElement entry)
                && entry.GetProperty("engine2").TryGetProperty("refused", out JsonElement refused))
            {
                data.Add(node.GetProperty("config").GetString()!, refused.GetString()!);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(StreamingRefusals))]
    public void TheStreamingEngineRefusesInTheReferencesWords(string config, string refused)
    {
        var built = ConfigBuilder.Build(TdcParserFacade.Parse(config).Tree);
        StreamEngine.UnsupportedHere thrown = Assert.Throws<StreamEngine.UnsupportedHere>(
            () => StreamEngine.Rows(built, Tdcv2.Packs.DataPacks.Discover(), 0L, null).Text());
        Assert.Equal(refused, thrown.Message);
    }

    // ── a weighted choice in advanced_regex ─────────────────────────────────────────────────────

    private static Dictionary<string, int> Tally(IEnumerable<string> rows) =>
        rows.GroupBy(r => r.Length >= 2 ? r[..2] : r)
            .ToDictionary(g => g.Key, g => g.Count());

    private const string WeightedChoice =
        "<gen type=\"advanced_regex\" value=\"(?%{70:RU;20:US;10:DE})-[0-9]{2}\"";

    [Fact]
    public void AWeightedChoiceIsExactOverAnIfBranch()
    {
        string[] rows = RowsOf(
            "<tdc><env count=\"1000\" seed=\"h6\" local=\"en\">"
            + "<sequence name=\"X\"><gen type=\"text\" value=\"a,b\"/></sequence>"
            + $"<sequence name=\"P\">{WeightedChoice} if=\"X == 'a'\"/></sequence>"
            + "</env><block><line><data>${{P}}</data></line></block></tdc>");
        Assert.Equal(
            new Dictionary<string, int> { ["RU"] = 350, ["US"] = 100, ["DE"] = 50 }, Tally(rows));
    }

    [Fact]
    public void AWeightedChoiceIsExactOverAMultiKeyCase()
    {
        string[] rows = RowsOf(
            "<tdc><env count=\"1000\" seed=\"h6\" local=\"en\">"
            + "<sequence name=\"X\"><gen type=\"text\" value=\"a,b,c,d\"/></sequence>"
            + $"<switch name=\"P\" on=\"X\"><case is=\"a|b\">{WeightedChoice}/></case></switch>"
            + "</env><block><line><data>${{P}}</data></line></block></tdc>");
        Assert.Equal(
            new Dictionary<string, int> { ["RU"] = 350, ["US"] = 100, ["DE"] = 50 }, Tally(rows));
    }

    [Fact]
    public void AWeightedChoiceIsExactOverDefault()
    {
        string[] rows = RowsOf(
            "<tdc><env count=\"1000\" seed=\"h6\" local=\"en\">"
            + "<sequence name=\"X\"><gen type=\"text\" value=\"a,b\"/></sequence>"
            + "<switch name=\"P\" on=\"X\"><case is=\"b\"><data>-</data></case>"
            + $"<default>{WeightedChoice}/></default></switch>"
            + "</env><block><line><data>${{P}}</data></line></block></tdc>");
        Assert.Equal(
            new Dictionary<string, int> { ["-"] = 500, ["RU"] = 350, ["US"] = 100, ["DE"] = 50 },
            Tally(rows));
    }

    // ── routing ─────────────────────────────────────────────────────────────────────────────────

    private const string G =
        "<sequence name=\"G\"><gen type=\"text\" value=\"M,F\" percent=\"50,50\"/></sequence>";

    private const string Share = "type=\"text\" value=\"x,y\" percent=\"20,80\"";

    private const string Drawn = "<gen type=\"number\" value=\"1..10\"/>";

    private static int EngineFor(string body)
    {
        string text = $"<tdc><env count=\"10\" seed=\"s\">{body}</env>"
            + "<block><line><data>x</data></line></block></tdc>";
        return EngineRouter.Explain(ConfigBuilder.Build(TdcParserFacade.Parse(text).Tree), null).Engine;
    }

    [Fact]
    public void AShareKeyedOnOneValueOfAPlainListStreams() =>
        Assert.Equal(2, EngineFor($"{G}<sequence name=\"D\"><gen {Share} if=\"G == 'M'\"/></sequence>"));

    [Theory]
    [InlineData("G.M")]
    [InlineData("G == M")]
    [InlineData("G != 'F'")]
    [InlineData("'M' === G")]
    public void TheSpellingsTheDocsUseStream(string cond) =>
        Assert.Equal(2, EngineFor($"{G}<sequence name=\"D\"><gen {Share} if=\"{cond}\"/></sequence>"));

    [Theory]
    [InlineData("G == 'M' && H == 'M'")]
    [InlineData("abs(G) == 1")]
    [InlineData("G == H")]
    public void ASecondColumnOrAFunctionInTheConditionGoesToMemory(string cond) =>
        Assert.Equal(1, EngineFor(
            $"{G}<sequence name=\"H\"><gen type=\"text\" value=\"M,F\"/></sequence>"
            + $"<sequence name=\"D\"><gen {Share} if=\"{cond}\"/></sequence>"));

    [Fact]
    public void ALaterBranchKeyedOnOneValueOfTheSameListStreams() =>
        Assert.Equal(2, EngineFor(
            $"{G}<sequence name=\"D\"><gen type=\"text\" value=\"m\" if=\"G == 'M'\"/>"
            + $"<gen {Share} if=\"G === 'F'\"/></sequence>"));

    [Fact]
    public void AnyOtherConditionGoesToMemoryWithTheSwitchReason()
    {
        string text = $"<tdc><env count=\"10\" seed=\"s\">{G}"
            + $"<sequence name=\"D\"><gen {Share} if=\"G == 'M' || G == 'F'\"/></sequence></env>"
            + "<block><line><data>x</data></line></block></tdc>";
        EngineRouter.Choice choice =
            EngineRouter.Explain(ConfigBuilder.Build(TdcParserFacade.Parse(text).Tree), null);
        Assert.Equal(1, choice.Engine);
        Assert.Equal("a share inside \"D\" needs the whole column", choice.Why);
        Assert.Equal(1, EngineFor(
            $"<sequence name=\"A\">{Drawn}</sequence><sequence name=\"D\"><gen {Share} if=\"A > 5\"/></sequence>"));
    }

    // `X % 0` throws when asked about a value; the rows report it, the router must not.
    [Fact]
    public void AConditionThatFailsOnAValueGoesToMemoryNotACrash() =>
        Assert.Equal(1, EngineFor(
            $"<sequence name=\"X\"><gen type=\"text\" value=\"1,2\"/></sequence><sequence name=\"D\"><gen {Share} if=\"X % 0 == 1\"/></sequence>"));

    [Fact]
    public void TheFallbackBranchGoesToMemory() =>
        Assert.Equal(1, EngineFor(
            $"{G}<sequence name=\"D\"><gen type=\"text\" value=\"m\" if=\"G == 'M'\"/><gen {Share}/></sequence>"));

    [Fact]
    public void ABranchWithNoShareStreamsWhateverItsCondition() =>
        Assert.Equal(2, EngineFor(
            $"<sequence name=\"A\">{Drawn}</sequence>"
            + "<sequence name=\"D\"><gen type=\"text\" value=\"x,y\" if=\"A > 5\"/></sequence>"));
}
