using System.Text.Json;

namespace Tdcv2.Tests;

/// <summary>
/// A run is the head of every longer run.
/// </summary>
/// <remarks>
/// Every exact share is dealt from a deck — a fixed window of cards, shuffled per window by a key,
/// never by the run's length — so a row's value cannot depend on the count. Each construct that
/// lays a share out is rendered at a short count and at a longer one, on every engine that runs
/// it, and three things are held: the first rows of the long run ARE the short run, every engine
/// renders the same bytes, and over whole windows each value appears exactly as often as its share
/// says. The counts end inside a window, which is where a layout over the run would show. Ported
/// from <c>typescript/test/sequence/deck-prefix.test.ts</c>.
/// </remarks>
public class DeckPrefixTest
{
    private const int Short = 150;
    private const int Long = 620;

    private static readonly long Now =
        DateTimeOffset.Parse("2026-04-23T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture)
            .ToUnixTimeMilliseconds();

    private static string Data => Path.Combine(PrngVectorsTest.FixturesDir(), "cases", "data");

    private static string[] Render(string config, int count, int engine)
    {
        string text = new Tdc(new Tdc.Options
        {
            ConfigString = config,
            Count = count,
            Engine = engine,
            NowMillis = Now,
            DataPaths = new[] { Data },
        }).ToString();
        return Lines(text);
    }

    private static string[] Lines(string text)
    {
        string[] lines = text.Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>A config with one <c>&lt;line&gt;</c> printing the named columns, <c>|</c>-separated.</summary>
    private static string Config(string locale, string body, params string[] columns) =>
        $"<tdc><env seed=\"deck\" local=\"{locale}\">{body}</env>"
        + $"<block><line><data>{string.Join("|", columns.Select(c => "${{" + c + "}}"))}</data></line></block></tdc>";

    private static string Seq(string name, string inner, string extra = "") =>
        $"<sequence name=\"{name}\"{extra}>{inner}</sequence>";

    private static readonly string Gender =
        Seq("G", "<gen type=\"text\" value=\"a,b,c\" percent=\"50,30,20\"/>");

    /// <summary>
    /// Each construct, and whether only the in-memory layout can build it — the streaming engine
    /// must then refuse it, while engine 3 builds such a column in memory itself and is held to the
    /// same bytes.
    /// </summary>
    private static readonly (string Name, string Config, bool MemoryOnly)[] Constructs =
    {
        ("text percent",
            Config("en", Seq("T", "<gen type=\"text\" value=\"x,y,z\" percent=\"50,30,20\"/>"), "T"), false),
        ("text percent with an inferred share",
            Config("en", Seq("T", "<gen type=\"text\" value=\"x,y,z\" percent=\"12.5,\"/>"), "T"), false),
        ("plain text list",
            Config("en", Seq("T", "<gen type=\"text\" value=\"p,q,r,s,t,u,v\"/>"), "T"), false),
        ("weighted pack",
            Config("en", Seq("N", "<gen type=\"template\" value=\"person.lastName\"/>"), "N"), false),
        ("plain pack list",
            Config("en", Seq("A", "<gen type=\"template\" value=\"medical.allergy\"/>"), "A"), false),
        ("plain file list",
            Config("en", Seq("F", "<gen type=\"file\" src=\"five-fruits.txt\"/>"), "F"), false),
        ("file weight=",
            Config(
                "en",
                Seq("C", "<gen type=\"file\" src=\"weighted-cities.csv\" column=\"city\" weight=\"pop\"/>"),
                "C"),
            false),
        ("file weight= with row=",
            Config(
                "en",
                Seq("C", "<gen type=\"file\" src=\"weighted-cities.csv\" column=\"city\" weight=\"pop\" row=\"r\"/>")
                + Seq("S", "<gen type=\"file\" src=\"weighted-cities.csv\" column=\"state\" row=\"r\"/>"),
                "C",
                "S"),
            true),
        ("pack generator body with shares",
            Config("hu", Seq("N", "<gen type=\"template\" value=\"hu.person.male.fullName\"/>"), "N"), false),
        ("number length percent",
            Config("en", Seq("V", "<gen type=\"number\" length=\"2,10-12\" percent=\"85,15\"/>"), "V"), false),
        ("advanced_regex weighted choice",
            Config(
                "en",
                Seq("P", "<gen type=\"advanced_regex\" value=\"(?%{70:RU;20:US;10:DE})-[0-9]{3}\"/>")
                + Seq("Q", "<gen type=\"advanced_regex\" value=\"(?%{60:(?%{50:aa;50:ab});40:b}){2}\"/>"),
                "P",
                "Q"),
            true),
        ("repeat lengths over listed values",
            Config(
                "en",
                Seq(
                    "R",
                    "<gen type=\"text\" value=\"x,y,z\" percent=\"50,30,20\" repeat=\"1..3\" lengths=\"50,30,20\" separator=\";\"/>"),
                "R"),
            false),
        ("repeat lengths over drawn values",
            Config("en", Seq("R", "<gen type=\"number\" value=\"1..9\" repeat=\"0..3\" separator=\";\"/>"), "R"),
            false),
        ("fixed repeat over a plain pack",
            Config(
                "en",
                Seq("R", "<gen type=\"template\" value=\"medical.allergy\" repeat=\"2\" separator=\";\"/>"),
                "R"),
            false),
        ("mix percent and nested mix",
            Config(
                "en",
                "<mix name=\"M\" percent=\"30,70\"><case><data>A</data></case><case><data>B</data>"
                + "<mix percent=\"25,75\"><case><data>X</data></case><case>"
                + "<gen type=\"text\" value=\"p,q\" percent=\"40,60\"/></case></mix></case></mix>",
                "M"),
            false),
        ("switch on a single key",
            Config(
                "en",
                Gender
                + "<switch name=\"S\" on=\"G\"><case is=\"a\"><gen type=\"text\" value=\"u,v\" percent=\"40,60\"/>"
                + "</case><case is=\"b\"><mix percent=\"20,80\"><case><data>m</data></case>"
                + "<case><data>n</data></case></mix></case></switch>",
                "G",
                "S"),
            false),
        ("switch multi-key and default without a share",
            Config(
                "en",
                Gender
                + "<switch name=\"S\" on=\"G\"><case is=\"a|b\"><gen type=\"text\" value=\"u,v,w\"/></case>"
                + "<default><gen type=\"text\" value=\"k,l\"/></default></switch>",
                "G",
                "S"),
            false),
        ("switch multi-key and default with a share",
            Config(
                "en",
                Gender
                + "<switch name=\"S\" on=\"G\"><case is=\"a|b\"><gen type=\"text\" value=\"u,v\" percent=\"30,70\"/>"
                + "</case><default><mix percent=\"10,90\"><case><data>m</data></case>"
                + "<case><data>n</data></case></mix></default></switch>",
                "G",
                "S"),
            false),
        ("if= branches",
            Config(
                "en",
                Gender
                + Seq(
                    "I",
                    "<gen type=\"text\" value=\"m,n\" percent=\"20,80\" if=\"G == a\"/>"
                    + "<gen type=\"text\" value=\"o,p,q\"/>"),
                "G",
                "I"),
            false),
        ("parent= children",
            Config(
                "en",
                Gender
                + Seq("C", "<gen type=\"text\" value=\"k,l\" percent=\"25,75\"/>", " parent=\"G.a\"")
                + Seq("K", "<gen type=\"increment\" value=\"1\"/>", " parent=\"G.b\"")
                + Seq("D", "<gen type=\"text\" value=\"d,e\"/>", " parent=\"C.l\""),
                "G",
                "C",
                "K",
                "D"),
            false),
        ("quantile sample=\"exact\"",
            Config(
                "en",
                Seq("Q", "<gen type=\"file\" src=\"sample-repeats.txt\" read=\"quantile\" sample=\"exact\"/>"),
                "Q"),
            false),
    };

    public static IEnumerable<object[]> ConstructNames() =>
        Constructs.Select(c => new object[] { c.Name });

    [Theory]
    [MemberData(nameof(ConstructNames))]
    public void TheShortRunIsTheHeadOfTheLongOneOnEveryEngine(string name)
    {
        (string _, string config, bool memoryOnly) = Constructs.Single(c => c.Name == name);
        var rendered = new SortedDictionary<int, (string[] Short, string[] Long)>();
        var refused = new List<int>();
        foreach (int engine in new[] { 1, 2, 3 })
        {
            try
            {
                rendered[engine] = (Render(config, Short, engine), Render(config, Long, engine));
            }
            catch (Exception e) when (engine != 1)
            {
                _ = e;
                refused.Add(engine);
            }
        }

        // The in-memory engine builds everything; a streaming one may refuse only what the
        // construct says it must.
        Assert.Equal(memoryOnly ? new[] { 2 } : Array.Empty<int>(), refused.ToArray());

        string[] first = rendered[1].Long;
        foreach ((int engine, (string[] shortRun, string[] longRun)) in rendered)
        {
            Assert.True(shortRun.Length == Short, $"engine {engine}: the short run has {shortRun.Length} rows");
            Assert.True(
                longRun.Take(Short).SequenceEqual(shortRun),
                $"engine {engine}: the long run's head is not the short run");
            Assert.True(longRun.SequenceEqual(first), $"engine {engine} differs from engine 1");
        }
    }

    /// <summary>A <c>&lt;uniq&gt;</c> group of a 50/50 subject, a switched member and a free list.</summary>
    private static string[] Group(int count, string mode, string free = "a,b,c") =>
        Lines(new Tdc(new Tdc.Options
        {
            ConfigString =
                $"<tdc><env count=\"{count}\" seed=\"whole\" local=\"en\" {mode}><uniq>"
                + Seq("G", "<gen type=\"text\" value=\"M,F\" percent=\"50,50\"/>")
                + "<switch name=\"F\" on=\"G\"><case is=\"M\"><gen type=\"text\" value=\"m1,m2\"/></case>"
                + "<case is=\"F\"><gen type=\"text\" value=\"f1,f2\"/></case></switch>"
                + Seq("L", $"<gen type=\"text\" value=\"{free}\"/>")
                + "</uniq></env><block><line><data>${{G}}|${{F}}|${{L}}</data></line></block></tdc>",
        }).ToString()).Where(l => l.Length > 0).ToArray();

    [Fact]
    public void AUniqGroupFillsItsTwelveRowsWithEveryShareExact()
    {
        // uniq is the exception to the prefix property: its members keep one deck dealt over the
        // whole population, which is what lets a 2×2×3 group fill all twelve rows on every seed.
        string[] rows = Group(12, "");
        Assert.Equal(12, rows.Distinct().Count());
        Assert.Equal(6, rows.Count(r => r.StartsWith("M|", StringComparison.Ordinal)));
        foreach (string v in new[] { "a", "b", "c" })
        {
            Assert.Equal(4, rows.Count(r => r.EndsWith("|" + v, StringComparison.Ordinal)));
        }
    }

    [Fact]
    public void AUniqGroupDealsTheSameColumnsInMemoryAndStreaming()
    {
        // The ARRANGEMENT may differ — the in-memory engine settles the group over the whole
        // table, the streaming one repairs only the rows that collide — but what each column was
        // dealt may not.
        string[] memory = Group(20, "mode=\"memory\"", "a,b,c,d,e,f,g,h,i,j");
        string[] streamed = Group(20, "mode=\"stream\"", "a,b,c,d,e,f,g,h,i,j");
        static string[] Tally(string[] rows, int c) =>
            rows.Select(r => r.Split('|')[c]).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        foreach (int c in new[] { 0, 2 })
        {
            Assert.Equal(Tally(memory, c), Tally(streamed, c));
        }

        // The switched member per subject: it may only move inside its own block.
        static string[] Switched(string[] rows) =>
            rows.Select(r => string.Join("|", r.Split('|').Take(2)))
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();
        Assert.Equal(Switched(memory), Switched(streamed));
        Assert.Equal(20, streamed.Distinct().Count());
    }

    [Fact]
    public void AUniqGroupIsNotTheHeadOfALongerRun()
    {
        // Twelve rows over two shares are 6/6; the first twelve of twenty are whatever the 10/10
        // layout put there. Asserting the difference keeps this honest about what is excluded.
        Assert.NotEqual(
            Group(12, "", "a,b,c,d,e,f,g,h,i,j"),
            Group(20, "", "a,b,c,d,e,f,g,h,i,j").Take(12).ToArray());
    }

    private static Dictionary<string, int> Tally(IEnumerable<string> lines)
    {
        var tally = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            tally[line] = tally.GetValueOrDefault(line) + 1;
        }

        return tally;
    }

    [Fact]
    public void AWholeNumberPercentHoldsAtEveryHundredRows()
    {
        string config = Config("en", Seq("T", "<gen type=\"text\" value=\"x,y,z\" percent=\"50,30,20\"/>"), "T");
        foreach (int k in new[] { 1, 3, 7 })
        {
            Dictionary<string, int> tally = Tally(Render(config, 100 * k, 2));
            Assert.Equal(
                new Dictionary<string, int> { ["x"] = 50 * k, ["y"] = 30 * k, ["z"] = 20 * k },
                tally);
        }
    }

    [Fact]
    public void APlainListOfThreeHoldsAtEveryThreeHundredRows()
    {
        string config = Config("en", Seq("T", "<gen type=\"text\" value=\"p,q,r\"/>"), "T");
        Assert.Equal(
            new Dictionary<string, int> { ["p"] = 200, ["q"] = 200, ["r"] = 200 },
            Tally(Render(config, 600, 1)));
    }

    [Fact]
    public void AMixAndAChildUnderAParentHoldTheirSharesOverWholeWindows()
    {
        string config = Config(
            "en",
            "<mix name=\"M\" percent=\"30,70\"><case><data>A</data></case><case><data>B</data></case></mix>"
            + Gender
            + Seq("C", "<gen type=\"text\" value=\"k,l\" percent=\"25,75\"/>", " parent=\"G.a\""),
            "M",
            "C");

        // G is a 50/30/20 deck, so 400 rows hold 200 of `a` — four whole windows of C's deck.
        string[] lines = Render(config, 400, 1);
        Assert.Equal(
            new Dictionary<string, int> { ["A"] = 120, ["B"] = 280 },
            Tally(lines.Select(l => l.Split('|')[0])));
        Assert.Equal(
            new Dictionary<string, int> { ["k"] = 50, ["l"] = 150 },
            Tally(lines.Select(l => l.Split('|')[1]).Where(v => v.Length > 0)));
    }

    [Fact]
    public void TheSharedPrefixCasesPairEveryShortRunWithItsLongOne()
    {
        using JsonDocument file = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(PrngVectorsTest.FixturesDir(), "cases", "deck-prefix.json")));
        var byName = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (JsonElement c in file.RootElement.GetProperty("cases").EnumerateArray())
        {
            byName[c.GetProperty("name").GetString()!] =
                c.GetProperty("expected").EnumerateArray().Select(e => e.GetString()!).ToArray();
        }

        string[] pairs = byName.Keys
            .Where(n => n.EndsWith("-at-8", StringComparison.Ordinal))
            .Select(n => n[..^"-at-8".Length])
            .ToArray();
        Assert.True(pairs.Length >= 10);
        foreach (string name in pairs)
        {
            Assert.True(byName.ContainsKey($"{name}-at-30"), name);
            string[] shortRun = byName[$"{name}-at-8"];
            string[] longRun = byName[$"{name}-at-30"];
            Assert.Equal(8, shortRun.Length);
            Assert.Equal(30, longRun.Length);
            Assert.Equal(shortRun, longRun.Take(8).ToArray());
        }
    }
}
