namespace Tdcv2.Tests;

/// <summary>
/// The three constructs this engine learned last: a per-row assertion, a walked list with a
/// repeat, and a <c>&lt;data&gt;</c> inside a <c>&lt;case&gt;</c> that reads its row.
/// </summary>
/// <remarks>
/// The shared fixtures pin what each of them PRODUCES, because that is expressible as output.
/// What only lives here is the half a rendering fixture cannot hold: which row a refusal names,
/// and the equality between two configs — a claim only checked when both are run and compared.
/// </remarks>
public class NewConstructsTest
{
    /// <summary>2026-04-23T12:00:00Z, the fixed instant every implementation shares.</summary>
    private const long Now = 1777032000000L;

    private const string Amount =
        "<sequence name=\"Amount\"><gen type=\"number\" value=\"1..100\"/></sequence>";

    private const string Fee =
        "<sequence name=\"Fee\"><gen type=\"number\" value=\"-3..20\"/></sequence>";

    private const string City =
        "<sequence name=\"City\"><gen type=\"text\" value=\"Alpha,Beta,Gamma\"/></sequence>";

    private static string[] Rows(string env, int count, string line, string mode)
    {
        string config =
            $"<tdc><env count=\"{count}\" seed=\"s\" local=\"en\" mode=\"{mode}\">{env}</env>"
            + $"<block><line><data>{line}</data></line></block></tdc>";
        var tdc = new Tdc(new Tdc.Options { ConfigString = config, NowMillis = Now });
        return tdc.ToString().TrimEnd('\n').Split('\n');
    }

    private static string Refusal(string env, int count, string line, string mode)
    {
        Exception thrown = Assert.ThrowsAny<Exception>(() => Rows(env, count, line, mode));
        return thrown.Message;
    }

    // ── <assert each> ────────────────────────────────────────────────────────

    [Fact]
    public void APerRowAssertionThatHoldsSaysNothing() =>
        Rows(Amount + "<assert each=\"Amount > 0\" says=\"positive\"/>", 200, "${{Amount}}",
            "memory");

    [Fact]
    public void TheConfigTheWholeRunFormRefusesIsTheOneEachAccepts()
    {
        // The `that=` refusal names `each=` as the answer, so the two must not both reject it:
        // the signpost would point nowhere.
        Assert.Contains(
            "is not the same on every row",
            Refusal(Amount + "<assert that=\"Amount > 0\" says=\"positive\"/>", 20, "${{Amount}}",
                "memory"));
        Rows(Amount + "<assert each=\"Amount > 0\" says=\"positive\"/>", 20, "${{Amount}}",
            "memory");
    }

    [Fact]
    public void AFailureNamesTheFirstFailingRowAndTheValue()
    {
        string message = Refusal(
            Fee + "<assert each=\"Fee >= 0\" says=\"a fee is never negative\"/>", 20, "${{Fee}}",
            "memory");
        Assert.Contains("assert failed on row 3: a fee is never negative", message);
        Assert.Contains("Fee >= 0   with Fee = -1", message);
    }

    [Fact]
    public void TheStreamingEngineStopsOnTheSameRow() =>
        // The row loop is shared, and this is the proof. An engine that checked after writing
        // would name a different row.
        Assert.Contains(
            "assert failed on row 3",
            Refusal(Fee + "<assert each=\"Fee >= 0\" says=\"never negative\"/>", 20, "${{Fee}}",
                "disk"));

    [Fact]
    public void EveryPerRowAssertionIsCheckedNotOnlyTheFirst()
    {
        string env = Amount
            + "<assert each=\"Amount > 0\" says=\"positive\"/>"
            + "<assert each=\"Amount > 1000\" says=\"over a thousand\"/>";
        Assert.Contains("over a thousand", Refusal(env, 5, "${{Amount}}", "memory"));
    }

    // ── <assert each> split across workers ──────────────────────────────────

    /// <summary>
    /// Four hundred rows over four workers, cut into blocks of thirteen (block-plan.json), block b
    /// going to worker b mod 4. The claim fails on the LAST row of block 0 and on the FIRST row of
    /// blocks 1, 2 and 3, so the three later workers fail almost at once while the first is still
    /// rendering: a coordinator that reports whichever failure arrives first names 14, 27 or 40.
    /// Only ranking by block names 13, the row one thread names.
    /// </summary>
    private const string FailsInEveryRange =
        "<tdc><env count=\"400\" seed=\"split\">"
        + "<sequence name=\"Id\"><gen type=\"increment\" value=\"1\"/></sequence>"
        + "<assert each=\"Id != 13 && Id != 14 && Id != 27 && Id != 40\""
        + " says=\"four rows are refused\"/>"
        + "</env><block><line><data>${{Id}}</data></line></block></tdc>";

    [Fact]
    public void APerRowAssertionNoLongerKeepsTheRunOnOneThread()
    {
        // The shared case can only prove this in the reference, the one implementation that says
        // when it cannot split; here the decision is a function, so it is pinned directly.
        Model.Config config = Parser.ConfigBuilder.Build(
            Parser.TdcParserFacade.Parse(FailsInEveryRange).Tree);
        Assert.Contains(config.Asserts, a => a.Each.Length != 0);
        Assert.True(Engine.ParallelWrite.CanSplit(config, Packs.DataPacks.Discover()));
        Assert.Equal(4, Engine.ParallelWrite.ResolveWorkers(4, true, config.Count));
    }

    [Fact]
    public void ASplitRunNamesTheEarliestRangesRowEveryTime()
    {
        // The single-thread answer first, so the split one is compared with it rather than with a
        // number written down here.
        string single = Assert.ThrowsAny<Exception>(
            () => new Tdc(new Tdc.Options { ConfigString = FailsInEveryRange }).ToString()).Message;
        Assert.Contains("assert failed on row 13: four rows are refused", single);
        Assert.Equal(new Engine.ParallelWrite.BlockPlan(13, 31), Engine.ParallelWrite.PlanBlocks(400, 4));

        string dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tdcv2-split-assert-" + Guid.NewGuid().ToString("N")))
            .FullName;
        try
        {
            string target = Path.Combine(dir, "out.txt");
            File.WriteAllText(target, "previous\n");
            // Repeated, because a race is the failure this guards against and one run can win it
            // by luck.
            for (int run = 0; run < 5; run++)
            {
                var data = new Tdc(new Tdc.Options { ConfigString = FailsInEveryRange });
                Exception thrown = Assert.ThrowsAny<Exception>(() => data.WriteFile(target, 4));
                Assert.Equal(single, thrown.Message);
                Assert.IsType<Sequence.Assertions.AssertionFailed>(thrown);
                // The file a failed run was going to replace keeps what it held, and nothing is
                // left beside it.
                Assert.Equal("previous\n", File.ReadAllText(target));
                Assert.Equal(new[] { target }, Directory.GetFiles(dir));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ASplitRunThatHoldsWritesTheSingleThreadBytes()
    {
        string config = FailsInEveryRange.Replace(
            "Id != 13 && Id != 14 && Id != 27 && Id != 40", "Id > 0",
            StringComparison.Ordinal);
        string dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tdcv2-split-holds-" + Guid.NewGuid().ToString("N")))
            .FullName;
        try
        {
            string one = Path.Combine(dir, "one.txt");
            string many = Path.Combine(dir, "many.txt");
            new Tdc(new Tdc.Options { ConfigString = config }).WriteFile(one, 1);
            new Tdc(new Tdc.Options { ConfigString = config }).WriteFile(many, 4);
            Assert.Equal(File.ReadAllBytes(one), File.ReadAllBytes(many));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AWorkerToldAnEarlierRangeFailedStopsBeforeItsNextRow()
    {
        // The other half of the rule: ranges after the failing one cannot change the answer, so
        // their workers stop rather than render the rest of the file for nobody.
        Model.Config config = Parser.ConfigBuilder.Build(
            Parser.TdcParserFacade.Parse(FailsInEveryRange).Tree);
        var written = new StringWriter();
        Assert.Throws<Engine.FirstFailure.SupersededByEarlierRange>(() =>
            Engine.StreamEngine.RenderRows(
                config, Packs.DataPacks.Discover(), Now, null, written, 200, 300,
                superseded: () => true));
        Assert.Equal(string.Empty, written.ToString());
    }

    [Fact]
    public void TheSharedFlagOnlyEverMovesToAnEarlierRange()
    {
        var flag = new Engine.FirstFailure(4);
        Assert.Equal(new[] { false, false, false, false },
            Enumerable.Range(0, 4).Select(flag.SupersededAt).ToArray());
        flag.Claim(3);
        flag.Claim(1);
        flag.Claim(2);
        Assert.Equal(1, flag.Earliest);
        Assert.Equal(new[] { false, false, true, true },
            Enumerable.Range(0, 4).Select(flag.SupersededAt).ToArray());
    }

    [Fact]
    public void TheFailureReportedIsTheEarliestBlocksWhateverArrivedFirst()
    {
        // Handed over latest first, as workers racing each other may: the writer still takes them
        // in order, so it writes block 0, then the rows block 1 finished before its failing one,
        // and stops there with block 1's error. Blocks 2 and 3 never reach the output.
        var queue = new Engine.BlockQueue(4, 8, 4);
        queue.Hand(3, "d\n", new InvalidOperationException("row 31"));
        queue.Hand(2, "c\n", new InvalidOperationException("row 21"));
        queue.Hand(1, "b\n", new InvalidOperationException("row 11"));
        queue.Hand(0, "a\n");
        for (int worker = 0; worker < 4; worker++)
        {
            queue.WorkerDone();
        }

        var output = new StringWriter();
        Exception thrown = Assert.Throws<InvalidOperationException>(() => queue.WriteAll(output));
        Assert.Equal("row 11", thrown.Message);
        Assert.Equal("a\nb\n", output.ToString());
        Assert.Equal(1, queue.Failures.Earliest);
        // The workers still rendering are told to stop: nothing they make can be written now.
        Assert.True(queue.Stopped);
        Assert.False(queue.WaitForTurn(5));
    }

    [Fact]
    public void BlocksAreWrittenInOrderWhateverOrderTheyArriveIn()
    {
        var queue = new Engine.BlockQueue(3, 8, 1);
        queue.Hand(2, "c");
        queue.Hand(0, "a");
        queue.Hand(1, "b");
        queue.WorkerDone();
        var output = new StringWriter();
        var written = new List<int>();
        queue.WriteAll(output, written.Add);
        Assert.Equal("abc", output.ToString());
        Assert.Equal(new[] { 0, 1, 2 }, written);
        Assert.False(queue.Stopped);
    }

    [Fact]
    public void AWorkerWaitsOnlyForBlocksPastTheWindow()
    {
        // Nothing written yet and a window of two: blocks 0 and 1 may be rendered now; a later
        // one waits — unless an earlier block has failed, when it is not worth rendering at all.
        var queue = new Engine.BlockQueue(10, 2, 1);
        Assert.True(queue.WaitForTurn(0));
        Assert.True(queue.WaitForTurn(1));
        queue.Hand(1, "", new InvalidOperationException("row 1"));
        Assert.False(queue.WaitForTurn(4));
        Assert.True(queue.Abandoned(4));
        Assert.False(queue.Abandoned(1));
    }

    // ── a walked list with a fixed repeat ────────────────────────────────────

    private static string Walked(string value, string extra) =>
        $"<sequence name=\"V\"><gen type=\"text\" value=\"{value}\" order=\"sequential\"{extra}/>"
        + "</sequence>";

    [Fact]
    public void ARepeatMatchingTheListGivesEveryRowTheWholeList() =>
        Assert.Equal(
            new[]
            {
                "created,paid,shipped,delivered",
                "created,paid,shipped,delivered",
                "created,paid,shipped,delivered",
            },
            Rows(Walked("created,paid,shipped,delivered", " repeat=\"4\""), 3, "${{V}}", "memory"));

    [Fact]
    public void TheWalkCarriesOnAcrossRowsRatherThanRestarting() =>
        // The part a single row cannot show: restarting would print `a,b` three times and pass
        // any test that only looked at row 0.
        Assert.Equal(
            new[] { "a,b", "c,a", "b,c" },
            Rows(Walked("a,b,c", " repeat=\"2\""), 3, "${{V}}", "memory"));

    [Fact]
    public void RepeatOneIsExactlyThePlainWalk()
    {
        // The property that makes carrying on a generalisation rather than a second meaning.
        string[] one = Rows(Walked("a,b,c", " repeat=\"1\""), 6, "${{V}}", "memory");
        Assert.Equal(Rows(Walked("a,b,c", ""), 6, "${{V}}", "memory"), one);
        Assert.Equal(new[] { "a", "b", "c", "a", "b", "c" }, one);
    }

    [Fact]
    public void BothEnginesWalkTheSameWay() =>
        Assert.Equal(
            Rows(Walked("a,b,c", " repeat=\"2\""), 8, "${{V}}", "memory"),
            Rows(Walked("a,b,c", " repeat=\"2\""), 8, "${{V}}", "disk"));

    [Fact]
    public void RunningOutUnderCycleFalseNamesTheElementAsWellAsTheRow() =>
        // The message names a position in the WALK, not a row number that is really an element
        // index — that would send a reader to the wrong attribute.
        //
        // Under a parent, because how many rows it has is known only once it is drawn: without one
        // `check` counts them and the run never starts (TDC340).
        Assert.Contains(
            "row 3 runs out at element 2",
            Refusal(
                "<sequence name=\"P\"><gen type=\"text\" value=\"x\"/></sequence>"
                + Walked("a,b,c,d,e", " repeat=\"2\" cycle=\"false\"")
                    .Replace("name=\"V\"", "name=\"V\" parent=\"P.x\""),
                5, "${{V}}", "memory"));

    // ── ${{Name}} inside a <case> ────────────────────────────────────────────

    [Fact]
    public void ACaseBodyPairsEachRowWithItsOwnValue()
    {
        // A case is built for the SUBSET of rows that chose it, so an implementation reading a
        // position rather than an absolute row pairs the wrong values and still looks plausible.
        string env = City
            + "<mix name=\"S\" percent=\"50\">"
            + "<case><data>${{City}}/north</data></case>"
            + "<case><data>${{City}}/south</data></case></mix>";
        foreach (string row in Rows(env, 12, "${{City}}|${{S}}", "memory"))
        {
            string[] halves = row.Split('|');
            Assert.StartsWith(halves[0] + "/", halves[1], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheFiltersALineMayUseWorkHereToo()
    {
        string env = City
            + "<mix name=\"S\" percent=\"0\">"
            + "<case><data>${{City}} plain</data></case>"
            + "<case><data>${{City|upper}} loud</data></case></mix>";
        foreach (string row in Rows(env, 4, "${{S}}", "memory"))
        {
            Assert.EndsWith(" loud", row, StringComparison.Ordinal);
            string head = row.Split(' ')[0];
            Assert.Equal(head.ToUpperInvariant(), head);
        }
    }

    [Fact]
    public void AColumnEmptyOnThisRowRendersEmptyNotMarked()
    {
        // A declared column with no value here is not the same thing as a name nobody declared:
        // printing the marker would read as a broken config rather than as an empty cell.
        string env =
            "<sequence name=\"K\"><gen type=\"text\" value=\"a,b\" percent=\"50,50\"/></sequence>"
            + "<sequence name=\"Only\" parent=\"K.a\"><gen type=\"text\" value=\"X\"/></sequence>"
            + "<mix name=\"S\" percent=\"100\"><case><data>[${{Only}}]</data></case>"
            + "<case><data>never</data></case></mix>";
        string[] rows = Rows(env, 6, "${{S}}", "memory");
        Assert.All(rows, r => Assert.True(r == "[X]" || r == "[]", r));
        Assert.Contains("[]", rows);
    }

    [Fact]
    public void BothEnginesReadACaseBodyTheSameWay()
    {
        string env = City
            + "<mix name=\"S\" percent=\"60\">"
            + "<case><data>${{City}} North</data></case>"
            + "<case><data>${{City|upper}} South</data></case></mix>";
        Assert.Equal(Rows(env, 12, "${{S}}", "memory"), Rows(env, 12, "${{S}}", "disk"));
    }

    [Fact]
    public void PlainTextInACaseIsLeftAlone()
    {
        string env = "<mix name=\"S\" percent=\"100\"><case><data>just text</data></case>"
            + "<case><data>never</data></case></mix>";
        Assert.Equal(new[] { "just text", "just text" }, Rows(env, 2, "${{S}}", "memory"));
    }
}
