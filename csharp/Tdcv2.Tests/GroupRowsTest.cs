using Tdcv2.Engine;
using Tdcv2.Generators;
using Tdcv2.Parser;

namespace Tdcv2.Tests;

/// <summary>
/// A share inside a group is exact on every hundred of the group's rows.
/// </summary>
/// <remarks>
/// <para>
/// A child of <c>parent=</c>, a case of a <c>&lt;mix&gt;</c>, a branch of a <c>&lt;switch&gt;</c>, an
/// <c>if=</c> branch: each is dealt from a deck of its own, exact on every full window of the rows
/// it is dealt over. Those rows used to be numbered by their place in the parent's deck — a shuffle
/// — so a hundred of them taken from the file held cards of several windows, and 33/33/34 came out
/// as 29/39/32. A few kinds of branch had no such place at all and could only be built in memory.
/// </para>
/// <para>
/// They are numbered in the order of the file now, whatever picks them. The claim is about EVERY
/// hundred, so every hundred is looked at: an average, or the first one, would let the shuffle back.
/// </para>
/// </remarks>
public class GroupRowsTest
{
    private const int Rows = 6000;
    private const string Share = "type=\"text\" value=\"k,l,m\" percent=\"33,33,34\"";
    private const string T = "<gen " + Share + "/>";
    private const string G =
        "<sequence name=\"G\"><gen type=\"text\" value=\"a,b,c\" percent=\"37,41,22\"/></sequence>";

    private const string N = "<sequence name=\"N\"><gen type=\"number\" value=\"1..4\"/></sequence>";
    private const string XY = "<gen type=\"text\" value=\"x,y\"/>";
    private const string XYZ = "<gen type=\"text\" value=\"x,y,z\"/>";
    private const string Num = "<gen type=\"number\" value=\"1..3\"/>";
    private const string Dash = "<case><data>-</data></case>";

    private static string Seq(string name, string body, string? parent = null) =>
        $"<sequence name=\"{name}\"{(parent is null ? "" : $" parent=\"{parent}\"")}>{body}</sequence>";

    private static string Hole(string when) =>
        $"<gen type=\"number\" value=\"1..3\" missing=\"0.5\" missing_when=\"{when}\"/>";

    /// <summary>Column C holds k, l and m on the rows of one group, and something else — or nothing — beside.</summary>
    private static readonly Dictionary<string, string> Groups = new()
    {
        ["a parent= child"] = G + Seq("C", T, "G.a"),
        ["a child of a child"] = G + Seq("P", XY, "G.a") + Seq("C", T, "P.x"),
        ["a bare parent"] = G + Seq("P", XY, "G.a") + Seq("C", T, "P"),
        ["a parent that is a number"] = N + Seq("C", T, "N.3"),
        ["a parent with missing cells"] =
            Seq("G", "<gen type=\"text\" value=\"a,b\" missing=\"0.2\" case=\"upper\"/>") + Seq("C", T, "G.a"),
        ["a value the parent lists twice"] =
            Seq("G", "<gen type=\"text\" value=\"a,a,b\"/>") + Seq("C", T, "G.a"),
        ["a child of a <distinct> member"] =
            $"<distinct>{Seq("A", XYZ)}{Seq("B", XYZ)}</distinct>" + Seq("C", T, "A.x"),
        ["a <mix> case"] = $"<mix name=\"C\" percent=\"60,40\"><case>{T}</case>{Dash}</mix>",
        ["a <mix> inside a <mix>"] =
            $"<mix name=\"C\" percent=\"60,40\"><case><mix percent=\"70,30\"><case>{T}</case>{Dash}</mix></case>{Dash}</mix>",
        ["a <case> with one key"] = $"{G}<switch name=\"C\" on=\"G\"><case is=\"a\">{T}</case></switch>",
        ["a <case> with two keys"] = $"{G}<switch name=\"C\" on=\"G\"><case is=\"a|c\">{T}</case></switch>",
        ["a <default>"] =
            $"{G}<switch name=\"C\" on=\"G\"><case is=\"a\"><data>-</data></case><default>{T}</default></switch>",
        ["a <switch> on a number"] = $"{N}<switch name=\"C\" on=\"N\"><case is=\"2\">{T}</case></switch>",
        ["a <switch> inside a <case>"] =
            $"{G}{N}<switch name=\"C\" on=\"G\"><case is=\"a|b\"><switch on=\"N\"><case is=\"1|2\">{T}</case></switch></case></switch>",
        ["an if= branch"] = G + Seq("C", $"<gen if=\"G == 'a'\" {Share}/>"),
        ["an if= branch reading two columns"] =
            G + N + Seq("C", $"<gen if=\"G == 'a' || N > 2\" {Share}/>"),
        ["the branch with no if="] =
            G + Seq("C", $"<gen if=\"G == 'a'\" type=\"text\" value=\"-\"/>{T}"),
    };

    public static TheoryData<string> GroupNames() => Names(Groups);

    private static TheoryData<string> Names(Dictionary<string, string> bodies)
    {
        var names = new TheoryData<string>();
        foreach (string name in bodies.Keys)
        {
            names.Add(name);
        }

        return names;
    }

    private static string Config(string body, string cell, int count, string attrs) =>
        $"<tdc><env count=\"{count}\" seed=\"rows\" local=\"en\"{attrs}>{body}</env>"
        + $"<block><line><data>{cell}</data></line></block></tdc>";

    private static string[] Column(string body, int engine, int count = Rows, string cell = "${{C}}") =>
        new Tdc(new Tdc.Options { ConfigString = Config(body, cell, count, $" engine=\"{engine}\"") })
            .ToString().Split('\n').Take(count).ToArray();

    /// <summary>Asserts that every full hundred holds 33 k, 33 l and 34 m, and that there are enough of them.</summary>
    private static void AssertEveryHundred(IEnumerable<string> values, int atLeast)
    {
        List<string[]> hundreds = values.Chunk(100).Where(chunk => chunk.Length == 100).ToList();
        Assert.True(hundreds.Count > atLeast, $"only {hundreds.Count} full hundreds");
        Assert.All(hundreds, hundred => Assert.Equal(
            "33/33/34",
            string.Join("/", new[] { "k", "l", "m" }.Select(v => hundred.Count(x => x == v)))));
    }

    [Theory]
    [MemberData(nameof(GroupNames))]
    public void EveryHundredRowsOfAGroupHoldTheShare(string name)
    {
        string[] memory = Column(Groups[name], 1);
        AssertEveryHundred(memory.Where(v => v is "k" or "l" or "m"), 4);
        // And the streaming engines print the same file.
        Assert.Equal(memory, Column(Groups[name], 2));
        Assert.Equal(memory, Column(Groups[name], 3));
    }

    [Fact]
    public void EveryHundredValuesOfARepeatOfVaryingLengthHoldTheShare()
    {
        string body = Seq("C", $"<gen {Share} repeat=\"1..3\" separator=\",\"/>");
        string[] memory = Column(body, 1);
        AssertEveryHundred(memory.SelectMany(row => row.Split(',')), 100);
        Assert.Equal(memory, Column(body, 2));
    }

    [Theory]
    [InlineData("parent=")]
    [InlineData("<switch>")]
    [InlineData("if=")]
    [InlineData("<mix>")]
    public void ACounterInAGroupCountsItsRowsDownTheFile(string group)
    {
        const string counter = "<gen type=\"increment\" value=\"1\"/>";
        string body = group switch
        {
            "parent=" => G + Seq("C", counter, "G.a"),
            "<switch>" => $"{G}<switch name=\"C\" on=\"G\"><case is=\"a|c\">{counter}</case></switch>",
            "if=" => G + N + Seq("C", counter.Replace("/>", " if=\"N > 2\"/>")),
            _ => $"<mix name=\"C\" percent=\"60,40\"><case>{counter}</case><case><data></data></case></mix>",
        };
        foreach (int engine in new[] { 1, 2 })
        {
            string[] numbers = Column(body, engine, 600).Where(v => v.Length > 0).ToArray();
            Assert.True(numbers.Length > 50);
            Assert.Equal(Enumerable.Range(1, numbers.Length).Select(n => n.ToString()), numbers);
        }
    }

    [Fact]
    public void ARowOfARepeatTakesTheSlotsAfterTheOnesTheRowsAboveItTook()
    {
        // Read down the file, the values are the deck's cards in order — which is what makes every
        // hundred of them hold each share exactly.
        Repeat.Deal deal = Repeat.DealOf(new Repeat.Spec(1, 3, ",", null, false, null), "seed", "col");
        long taken = 0;
        for (int p = 0; p < 900; p++)
        {
            Assert.Equal((deal.KeepAt(p), taken), deal.At(p));
            taken += deal.KeepAt(p);
        }

        Repeat.Deal fixedLength =
            Repeat.DealOf(new Repeat.Spec(3, 3, ",", null, false, null), "seed", "col");
        foreach (long p in new long[] { 0, 1, 99, 100, 12_345 })
        {
            Assert.Equal((3, 3 * p), fixedLength.At(p));
        }
    }

    // ── a run split over several threads ────────────────────────────────────────────────────────

    /// <summary>
    /// A worker starts in the middle of the file, so it has to know how many of the group's rows
    /// stand above its first block — from the parent's deck where a list decides the group, by
    /// counting where anything else does.
    /// </summary>
    [Theory]
    [InlineData("a parent= child")]
    [InlineData("a <mix> inside a <mix>")]
    [InlineData("an if= branch reading two columns")]
    [InlineData("a <switch> inside a <case>")]
    public void ASplitRunWritesTheBytesOfOneThread(string name)
    {
        const int count = 120_000;
        const int workers = 4;
        // Every worker renders several blocks, and none of them next to each other.
        Assert.True(ParallelWrite.PlanBlocks(count, workers).Blocks >= 3 * workers);
        string text = Config(Groups[name], "${{_count}},${{C}}", count, "");
        Assert.True(ParallelWrite.CanSplit(
            ConfigBuilder.Build(TdcParserFacade.Parse(text).Tree), Packs.DataPacks.Discover()));

        byte[] Written(int threads)
        {
            using var output = new MemoryStream();
            new Tdc(new Tdc.Options { ConfigString = text }).WriteTo(output, threads);
            return output.ToArray();
        }

        byte[] one = Written(1);
        Assert.Equal(count, one.Count(b => b == (byte)'\n'));
        Assert.True(one.AsSpan().SequenceEqual(Written(workers)), $"{name}: the split run differs");
    }

    private const string Spiky =
        "type=\"text\" value=\"10,20,30\" repeat=\"1..3\" missing=\"0.2\" anomaly=\"0.4\" anomaly_factor=\"10\"";

    /// <summary>A finished run may be handed to several threads, and each reads the same rows.</summary>
    [Theory]
    [InlineData("a parent= child")]
    [InlineData("an if= branch reading two columns")]
    [InlineData("a list")]
    [InlineData("the spikes of a list")]
    public void SeveralThreadsReadingOneRunSeeTheRowsOneThreadSees(string name)
    {
        string body = name switch
        {
            "a list" => Seq("C", $"<gen {Spiky} anomaly_flag=\"F\"/>"),
            "the spikes of a list" => Seq("X", $"<gen {Spiky} anomaly_flag=\"C\"/>"),
            _ => Groups[name],
        };
        IRowSource Run() => StreamEngine.Rows(
            ConfigBuilder.Build(TdcParserFacade.Parse(Config(body, "x", Rows, "")).Tree),
            Packs.DataPacks.Discover(), 0L, null);
        IRowSource one = Run();
        string?[] want = Enumerable.Range(0, Rows).Select(row => one.Value("C", row)).ToArray();

        IRowSource shared = Run();
        var got = new string?[4][];
        Thread[] readers = Enumerable.Range(0, got.Length).Select(k => new Thread(() =>
        {
            var seen = new string?[Rows];
            // Each reader starts somewhere else, so they pull the count in different directions.
            for (int i = 0; i < Rows; i++)
            {
                int row = (i + (k * 1500)) % Rows;
                seen[row] = shared.Value("C", row);
            }

            got[k] = seen;
        })).ToArray();
        Array.ForEach(readers, reader => reader.Start());
        Array.ForEach(readers, reader => reader.Join());
        Assert.All(got, seen => Assert.Equal(want, seen));
    }

    [Fact]
    public void AGroupCountedFromTheFirstRowBesideAnHttpColumnKeepsTheRunOnOneThread()
    {
        const string http = "<sequence name=\"H\"><gen type=\"http\" src=\"http://127.0.0.1:1/x\"/></sequence>";
        const string list = "<sequence name=\"L\"><gen type=\"text\" value=\"M,F\"/></sequence>";
        static string? Refusal(string body) =>
            new Tdc(new Tdc.Options { ConfigString = Config(body, "x", 10, "") }).SplitRefusal();

        // A list's deck says how many of its rows came before; nothing is asked twice.
        Assert.Null(Refusal(http + list + Seq("C", XY, "L.M")));
        Assert.Null(Refusal(list + Seq("C", "<gen if=\"L == 'M'\" type=\"text\" value=\"x\"/>")));
        foreach (string body in new[]
                 {
                     Seq("C", XY, "H.a"),
                     $"<switch name=\"C\" on=\"H\"><case is=\"a\">{XY}</case></switch>",
                     Seq("C", $"<gen if=\"H == 'a'\" type=\"text\" value=\"x\"/>{XY}"),
                     $"{list}<switch name=\"C\" on=\"L\"><case is=\"M\"><switch on=\"H\"><case is=\"a\">{XY}</case></switch></case></switch>",
                 })
        {
            Assert.Equal(
                "--jobs can't split this config: the config asks a web service and picks rows by "
                + "something other than a plain list, so a worker would ask the service again for "
                + "every row above its own",
                Refusal(http + body));
        }
    }

    // ── <distinct> ──────────────────────────────────────────────────────────────────────────────

    private static string Distinct(params string[] members) =>
        $"<distinct>{string.Concat(members)}</distinct>";

    private static string Fields(string a, string b, string rest = "") =>
        "<sequence name=\"C\">"
        + Distinct(a.Replace("<gen", "<gen name=\"a\""), b.Replace("<gen", "<gen name=\"b\""))
        + rest + "</sequence>";

    /// <summary>
    /// Two members of one <c>&lt;distinct&gt;</c> may read each other, and then they read what was
    /// DRAWN. A repaired cell is worked out from every member of its row, so on the streaming
    /// engines a member that asked for a repaired one waited for itself until the stack ran out.
    /// </summary>
    private static readonly Dictionary<string, string> Repairs = new()
    {
        ["a member under a value of another"] = Distinct(Seq("A", Num), Seq("C", Num, "A.2")),
        ["a member under a bare parent"] = Distinct(Seq("A", T), Seq("C", T, "A")),
        ["two members under one parent"] =
            G + Distinct(Seq("A", Num, "G.a"), Seq("C", Num, "G.a")),
        ["a member whose missing_when= asks about another"] =
            Distinct(Seq("A", Num), Seq("C", Hole("A > 1"))),
        ["a member whose missing_when= asks about one that was repaired itself"] =
            Distinct(Seq("A", Num), Seq("B", Num), Seq("C", Hole("B > 1").Replace("1..3", "1..5"))),
        ["a member whose missing_when= asks about a column above"] =
            N + Distinct(Seq("A", Num), Seq("C", Hole("N > 2"))),
        ["a child below the group"] =
            Distinct(Seq("A", Num), Seq("B", Num)) + Seq("C", Num, "A.2"),
        ["a formula below the group"] =
            Distinct(Seq("A", Num), Seq("B", Num))
            + Seq("C", "<gen type=\"formula\" expr=\"_count * 2\"/>", "B.2"),
        ["branches below the group"] =
            Distinct(Seq("A", Num), Seq("B", Num))
            + Seq("C", "<gen if=\"_count > 9\" type=\"increment\" value=\"1\"/>", "B.2"),
        ["a date offset below the group"] =
            Distinct(Seq("A", Num), Seq("B", Num))
            + Seq("X", "<gen type=\"date\" range=\"2024-01-01..2024-01-09\"/>")
            + Seq("C", "<gen type=\"date\" of=\"X\" plus=\"1d\"/>", "B.2"),
    };

    public static TheoryData<string> RepairNames() => Names(Repairs);

    [Theory]
    [MemberData(nameof(RepairNames))]
    public void ADistinctRepairsTheSameRowTheSameWayOnEveryEngine(string name)
    {
        string[] memory = Column(Repairs[name], 1, 300);
        Assert.True(memory.Distinct().Count() > 1);
        Assert.Equal(memory, Column(Repairs[name], 2, 300));
        Assert.Equal(memory, Column(Repairs[name], 3, 300));
    }

    [Fact]
    public void ADistinctRepairsARareValueWhichTakesHundredsOfRedraws()
    {
        const string rare = "<gen type=\"text\" value=\"x,y\" percent=\"99,1\"/>";
        string body = Distinct(Seq("A", rare), Seq("C", rare));
        string[] memory = Column(body, 1, 300);
        Assert.Equal(new[] { "x", "y" }, memory.Distinct().OrderBy(v => v, StringComparer.Ordinal));
        Assert.Equal(memory, Column(body, 2, 300));
    }

    /// <summary>
    /// A list redrawn for row 13 draws its elements at row 13.
    /// </summary>
    /// <remarks>
    /// Both engines redraw with one piece of code, so comparing them cannot see it draw every
    /// repaired list at row 0: the rows here are the reference's own.
    /// </remarks>
    [Theory]
    [InlineData(
        "type=\"text\" value=\"k,l,m,n\" distinct=\"true\"",
        ":n; l:k l:;k;n :k;n; l:k;n k:m :;m k:n;l; :n;;k :l k:m l:;l :; k:l;m;n :k;l "
        + "l:; :;l;k :n k:m :k;n; k: l:m l:k k:l")]
    [InlineData(
        "type=\"text\" value=\"k,l,m,n\"",
        ":l; l:k l:;m;l :m;k; l:k;n k:l :;n k:l;k; :m;;n :m k:n l:;n :; k:k;k;l :k;n "
        + "l:; :;n;k :m k:l :k;l; k: l:k l:n k:l")]
    [InlineData(
        "type=\"number\" value=\"1..4\"",
        ":1; l:1 l:;3;3 :3;4; l:4;1 k:1 :;3 k:3;2; :2;;3 :3 k:4 l:;2 :; k:3;2;2 :3;2 "
        + "l:; :;4;2 :3 k:3 :1;1; k: l:2 l:1 k:1")]
    public void ADistinctRedrawsAListAtTheRowItRepairs(string gen, string expected)
    {
        string body = Distinct(
            Seq("A", "<gen type=\"text\" value=\"k,l\" missing=\"0.5\"/>"),
            Seq("C", $"<gen {gen} repeat=\"1..3\" separator=\";\" missing=\"0.3\"/>"));
        Assert.Equal(expected, string.Join(' ', Column(body, 1, 24, "${{A}}:${{C}}")));
        Assert.Equal(expected, string.Join(' ', Column(body, 2, 24, "${{A}}:${{C}}")));
    }

    /// <summary>A curve and a time axis are the run's: a value drawn again is read at its own row.</summary>
    /// <remarks>The rows are the reference's own, for the reason given above.</remarks>
    [Theory]
    [InlineData(
        "type=\"pattern\" upper=\"0,20 50,40 100,20\" lower=\"0,5 50,10 100,5\" "
        + "y_range=\"0..10\" decimals=\"0\"",
        "1:2 1:2 2:1 1:2 2:1 2:1 2:1 3:2 2:1 2:1 3:2 1:2 2:1 2:1 1:3 2:3 4:1 1:3 2:4 "
        + "2:4 2:3 3:1 3:2 2:4 3:2 2:3 2:3 1:2 2:3 2:1 2:3 2:1 2:3 2:1 2:1 1:2 2:1 1:2 "
        + "1:2 1:2")]
    [InlineData(
        "type=\"timeseries\" base=\"3\" trend=\"0.1\" noise=\"1\" decimals=\"0\"",
        "3:2 3:5 4:3 1:2 2:3 4:2 2:3 4:3 4:3 2:5 3:5 4:3 5:4 5:4 2:5 4:3 5:3 3:4 4:6 "
        + "5:4 3:5 5:3 5:6 4:6 5:6 5:4 5:6 5:6 7:6 3:7 7:6 7:6 6:5 7:6 5:6 8:7 5:6 6:8 "
        + "7:5 7:6")]
    [InlineData(
        "type=\"timeseries\" base=\"3\" trend=\"0.1\" noise=\"1\" "
        + "noise_correlation=\"0.7\" decimals=\"0\"",
        "3:2 3:4 3:4 1:2 2:3 2:4 2:3 3:2 4:3 3:5 4:3 4:2 6:3 5:4 3:4 4:3 5:3 4:6 4:5 "
        + "4:6 4:5 4:5 4:6 4:5 5:6 5:6 5:6 6:5 7:6 5:7 7:6 7:6 6:5 6:5 5:6 6:5 5:6 5:8 "
        + "7:4 7:5")]
    public void ADistinctRedrawsACurveAtTheRowItRepairs(string gen, string expected)
    {
        string body = Distinct(Seq("A", $"<gen {gen}/>"), Seq("C", $"<gen {gen}/>"));
        foreach (int engine in new[] { 1, 2, 3 })
        {
            Assert.Equal(expected, string.Join(' ', Column(body, engine, 40, "${{A}}:${{C}}")));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ADistinctNoSourceCanSatisfyIsRefusedAfterAThousandRedraws(int engine)
    {
        const string one = "<gen type=\"text\" value=\"x,x\"/>";
        Exception refused = Assert.ThrowsAny<Exception>(
            () => Column(Distinct(Seq("A", one), Seq("C", one)), engine, 5));
        Assert.Contains("after 1000 attempts", refused.Message);
        refused = Assert.ThrowsAny<Exception>(
            () => Column(Fields(one, one), engine, 5, "${{C.a}}/${{C.b}}"));
        Assert.Contains("after 1000 attempts", refused.Message);
    }

    private static readonly Dictionary<string, string> FieldRepairs = new()
    {
        ["plain fields"] = Fields(Num, Num),
        ["fields beside the parts of a value"] =
            Fields(Num, Num, "<data>x</data><gen type=\"text\" value=\"k,l\"/>"),
        ["a field with holes"] = N + Fields(Num, Hole("N > 2")),
    };

    public static TheoryData<string> FieldRepairNames() => Names(FieldRepairs);

    [Theory]
    [MemberData(nameof(FieldRepairNames))]
    public void ADistinctInsideASequenceRepairsTheSameRowTheSameWayOnEveryEngine(string name)
    {
        const string pair = "${{C.a}}/${{C.b}}";
        string[] memory = Column(FieldRepairs[name], 1, 300, pair);
        Assert.DoesNotContain(memory, cell => cell.Split('/')[0] == cell.Split('/')[1]);
        Assert.Equal(memory, Column(FieldRepairs[name], 2, 300, pair));
        Assert.Equal(memory, Column(FieldRepairs[name], 3, 300, pair));
    }

    // ── <uniq> ──────────────────────────────────────────────────────────────────────────────────

    private const string Wide = "<gen type=\"number\" value=\"1..999999999\"/>";
    private const string Few = "<gen type=\"number\" value=\"1..4\"/>";

    private static string Uniq(params string[] members) => $"<uniq>{string.Concat(members)}</uniq>";

    /// <summary>
    /// A member of a <c>&lt;uniq&gt;</c> reads the others as they were drawn. A blank is a value of
    /// the record, so <c>Z</c> tells the rows apart where the others are empty.
    /// </summary>
    private static readonly Dictionary<string, string> Arrangements = new()
    {
        ["under a value of another"] = Uniq(Seq("A", Few), Seq("C", Wide, "A.2"), Seq("Z", Wide)),
        ["under a bare parent"] = Uniq(
            Seq("A", Few), Seq("B", Wide, "A.2"), Seq("C", Wide, "B"), Seq("Z", Wide)),
        ["under a member with holes"] = Uniq(
            Seq("A", "<gen type=\"number\" value=\"1..4\" missing=\"0.5\"/>"), Seq("C", Wide, "A.2"),
            Seq("Z", Wide)),
        ["a counter below, on a member that is empty where its own parent is"] =
            Uniq(Seq("A", Few), Seq("B", Wide, "A.1"), Seq("D", Wide, "A.2"), Seq("Z", Wide))
            + Seq("C", "<gen type=\"increment\" value=\"1\"/>", "D"),
        ["branches that ask about another"] = Uniq(
            Seq("A", Few), Seq("C", "<gen if=\"A == 2\" type=\"number\" value=\"1..999999999\"/>"),
            Seq("Z", Wide)),
        ["a <switch> on another"] = Uniq(
            Seq("A", Few), $"<switch name=\"C\" on=\"A\"><case is=\"2\">{Wide}</case></switch>",
            Seq("Z", Wide)),
    };

    public static TheoryData<string> ArrangementNames() => Names(Arrangements);

    [Theory]
    [MemberData(nameof(ArrangementNames))]
    public void AMemberOfAUniqReadsTheOthersAsTheyWereDrawn(string name)
    {
        string[] memory = Column(Arrangements[name], 1, 300);
        Assert.True(memory.Distinct().Count() > 2);
        Assert.Contains("", memory);
        Assert.Equal(memory, Column(Arrangements[name], 3, 300));
    }

    // ── a pool built inside the rows ────────────────────────────────────────────────────────────

    /// <summary>K draws u and prints U.</summary>
    private const string Printed =
        "<sequence name=\"K\"><gen type=\"text\" value=\"u,v\" case=\"upper\"/></sequence>";

    private static string MemberUnder(string parent, string lifetime) =>
        $"<pool name=\"Q\" count=\"1\" {lifetime}>"
        + Seq("c", "<gen type=\"text\" value=\"hit\"/>", parent) + "</pool>";

    private static IEnumerable<string> Seen(string body, int engine) =>
        Column(body, engine, 200, "${{K}}${{Q.c}}").Distinct().OrderBy(v => v, StringComparer.Ordinal);

    [Theory]
    [InlineData("per=\"row\"")]
    [InlineData("renew=\"K == 'U' || K == 'V'\"")]
    public void APoolMemberUnderAColumnOfTheRowAsksWhatThatColumnDrew(string lifetime)
    {
        foreach (int engine in new[] { 1, 2, 3 })
        {
            Assert.Equal(new[] { "Uhit", "V" }, Seen(Printed + MemberUnder("K.u", lifetime), engine));
            // Whether or not a column of the row names the same parent.
            Assert.Equal(
                new[] { "Uhit", "V" },
                Seen(
                    Printed + MemberUnder("K.u", lifetime)
                    + Seq("Z", "<gen type=\"text\" value=\"z\"/>", "K.u"),
                    engine));
        }
    }

    [Fact]
    public void ATableSharedByTheRowsOfOneKeyKnowsTheKeyAsItIsPrinted()
    {
        foreach (int engine in new[] { 1, 2, 3 })
        {
            Assert.Equal(new[] { "U", "V" }, Seen(Printed + MemberUnder("K.u", "per=\"K\""), engine));
            Assert.Equal(new[] { "Uhit", "V" }, Seen(Printed + MemberUnder("K.U", "per=\"K\""), engine));
        }
    }

    // ── a repeating branch ──────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("type=\"number\" value=\"1..9\"")]
    [InlineData("type=\"text\" value=\"1,2,3,4\"")]
    [InlineData("type=\"text\" value=\"1,2,3,4\" order=\"sequential\"")]
    public void ARepeatingBranchFlagsEachValueAndTheOtherBranchOnce(string gen)
    {
        string body = G + Seq(
            "C",
            $"<gen if=\"G == 'a'\" {gen} repeat=\"2\" anomaly=\"0.3\" anomaly_flag=\"F\"/>"
            + "<gen type=\"text\" value=\"-\"/>");
        string[] memory = Column(body, 1, 300, "${{G}} ${{F}}");
        Assert.All(memory, row => Assert.Equal(row.StartsWith("a ") ? 2 : 1, row.Split(',').Length));
        Assert.Contains(memory, row => row is "a true,false" or "a false,true");
        Assert.Contains("b false", memory);
        Assert.Equal(memory, Column(body, 2, 300, "${{G}} ${{F}}"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AnAddressOnlyTheRowKnowsIsRefusedByTheTemplateItCameFrom(int engine)
    {
        string body = Seq("K", "<gen type=\"text\" value=\"nowhere\"/>")
            + Seq("C", "<gen type=\"template\" value=\"person.${{K}}\"/>");
        Exception refused = Assert.ThrowsAny<Exception>(() => Column(body, engine, 5));
        Assert.Contains(
            "sequence: template value \"person.${{K}}\" resolved to unknown address \"person.nowhere\"",
            refused.Message);
    }
}
