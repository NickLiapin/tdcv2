using Tdcv2.Engine;
using Tdcv2.Errors;

namespace Tdcv2.Tests;

/// <summary>
/// The public surface: what a caller actually touches.
/// </summary>
/// <remarks>
/// The contract worth testing here is not that values are right — the shared cases prove that. It is
/// that the two views agree, that asking twice gives the same answer, and that a sequence with no
/// value on a row says so instead of returning a blank that reads as a real one.
/// </remarks>
public class TdcTest
{
    private const string People =
        "<tdc><env count=\"6\" seed=\"facade\" local=\"en\" mode=\"memory\">"
        + "<sequence name=\"Gender\"><gen type=\"text\" value=\"Male, Female\" percent=\"50,50\"/></sequence>"
        + "<sequence name=\"Beard\" parent=\"Gender.Male\">"
        + "<gen type=\"text\" value=\"yes, no\"/></sequence>"
        + "<sequence name=\"Address\"><gen name=\"city\" type=\"text\" value=\"Berlin, Munich\"/>"
        + "<gen name=\"zip\" type=\"number\" value=\"10000..99999\"/></sequence>"
        + "</env><block><line><data>${{Gender}}</data></line></block></tdc>";

    /// <summary>The same run without <c>mode="memory"</c>, so the router sends it to engine 2.</summary>
    private const string Streamable =
        "<tdc><env count=\"6\" seed=\"facade\" local=\"en\">"
        + "<sequence name=\"N\"><gen type=\"number\" value=\"1..999\"/></sequence>"
        + "<sequence name=\"W\"><gen type=\"regex\" value=\"[a-z]{5}\"/></sequence>"
        + "</env><block><line><data>${{N}},${{W}}</data></line></block></tdc>";

    private static Tdc Build(string config) =>
        new(new Tdc.Options { ConfigString = config });

    [Fact]
    public void TextAndRowsReadTheSameGeneratedValues()
    {
        Tdc data = Build(People);

        string[] lines = data.ToString().TrimEnd('\n').Split('\n');
        Assert.Equal(6, lines.Length);
        Assert.Equal(lines, data.Rows().Select(r => r["Gender"]));
    }

    [Fact]
    public void AskingTwiceGivesTheSameRun()
    {
        Tdc data = Build(People);
        Assert.Equal(data.ToString(), data.ToString());
        // And rows do not re-run the generator either — that would be both slow and, with a
        // generated seed, a different answer.
        Assert.Equal(data.Rows().First()["Gender"], data[0]["Gender"]);
    }

    [Fact]
    public void ASequenceThatDoesNotApplyToARowReturnsNullNotBlank()
    {
        Tdc data = Build(People);

        // parent="Gender.Male" has no value on a female row. An empty string would claim it had
        // one that happened to be blank, which a caller cannot tell from a real empty value.
        foreach (Tdc.Row row in data.Rows())
        {
            if (row["Gender"] == "Female")
            {
                Assert.Null(row["Beard"]);
                Assert.DoesNotContain("Beard", row.ToDictionary().Keys);
            }
            else
            {
                Assert.NotNull(row["Beard"]);
            }
        }
    }

    [Fact]
    public void ACompoundReadsAsOneThingWithParts()
    {
        Tdc.Row row = Build(People)[0];

        // Flat, the caller has to notice the shared prefix.
        Assert.Equal(row["Address.city"], ((IReadOnlyDictionary<string, string>)row.Nested()["Address"])["city"]);
        Assert.Contains("Address.zip", row.ToDictionary().Keys);
        Assert.DoesNotContain("Address", row.ToDictionary().Keys);
    }

    [Fact]
    public void TheSeedSaysWhetherTheRunIsReproducible()
    {
        Assert.Equal(new Tdc.Seed("facade", false), Build(People).SeedInfo);

        Tdc unseeded = Build(Unseeded);
        Assert.True(unseeded.SeedInfo.Generated);

        // A generated seed has to BE a seed: an empty one makes the advice to re-run with it
        // reproduce nothing.
        Assert.NotEqual("", unseeded.SeedInfo.Value);
    }

    [Fact]
    public void AnEmptySeedIsNoSeed()
    {
        string empty = Unseeded.Replace("count=", "seed=\"\" count=");
        foreach (Tdc.Options options in new[]
        {
            new Tdc.Options { ConfigString = empty },
            new Tdc.Options { ConfigString = Unseeded, SeedValue = "" },
        })
        {
            var run = new Tdc(options);
            Assert.True(run.SeedInfo.Generated);
            Assert.NotEqual("", run.SeedInfo.Value);
            Assert.Equal(new[] { "TDC309" }, run.Diagnostics.Select(d => d.Code));
        }

        Assert.Empty(new Tdc(new Tdc.Options { ConfigString = empty, SeedValue = "7" }).Diagnostics);
    }

    private const string Unseeded =
        "<tdc><env count=\"8\" mode=\"memory\"><sequence name=\"N\">"
        + "<gen type=\"number\" value=\"1..999999\"/></sequence></env>"
        + "<block><line><data>${{N}}</data></line></block></tdc>";

    [Fact]
    public void ARunThatNamesNoSeedGetsAFreshOneAndSaysWhatItWas()
    {
        // A seedless run is a fresh sample every time, as it is in the reference.
        Tdc first = Build(Unseeded);
        Tdc second = Build(Unseeded);
        Assert.NotEqual(first.SeedInfo.Value, second.SeedInfo.Value);
        Assert.NotEqual(first.ToString(), second.ToString());

        // And the reported seed is the way back to it — the only reason to report it.
        var replayed = new Tdc(
            new Tdc.Options { ConfigString = Unseeded, SeedValue = first.SeedInfo.Value });
        Assert.Equal(first.ToString(), replayed.ToString());
        Assert.False(replayed.SeedInfo.Generated);
    }

    [Fact]
    public void CodeOverridesWhatTheConfigDeclared()
    {
        // A test that pins the count needs that value to hold even when the config it borrowed
        // carries one of its own — otherwise the override would be advice rather than a setting.
        var data = new Tdc(new Tdc.Options { ConfigString = People, Count = 2, SeedValue = "other" });
        Assert.Equal(2, data.Count);
        Assert.Equal(2, data.Rows().Count());
        Assert.Equal("other", data.SeedInfo.Value);
    }

    [Fact]
    public void ARowOutsideTheRunIsRefusedRatherThanWrappedOrEmpty()
    {
        Tdc data = Build(People);
        Assert.Throws<ArgumentOutOfRangeException>(() => data[6]);
        Assert.Throws<ArgumentOutOfRangeException>(() => data[-1]);
    }

    [Fact]
    public void NeitherBothNorNeitherSourceIsAccepted()
    {
        Assert.Throws<ArgumentException>(() => new Tdc(new Tdc.Options()));
        Assert.Throws<ArgumentException>(
            () => new Tdc(new Tdc.Options { ConfigString = People, ConfigFile = "x.tdc" }));
    }

    [Fact]
    public void WriteFileProducesExactlyWhatToStringDoes()
    {
        Tdc data = Build(People);
        string target = Path.Combine(Path.GetTempPath(), "tdcv2-facade-" + Guid.NewGuid().ToString("N"));
        try
        {
            data.WriteFile(target);
            Assert.Equal(data.ToString(), File.ReadAllText(target));
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public void SplittingTheWriteAcrossThreadsChangesNothingButTheClock()
    {
        // The worker count is safe to pick from the hardware only because it cannot change the
        // bytes: a shard is a range of rows, and every row is a function of its own number.
        Tdc data = Build(Streamable);
        string one = Path.Combine(Path.GetTempPath(), "tdcv2-one-" + Guid.NewGuid().ToString("N"));
        string many = Path.Combine(Path.GetTempPath(), "tdcv2-many-" + Guid.NewGuid().ToString("N"));
        try
        {
            data.WriteFile(one, 1);
            data.WriteFile(many, 4);
            Assert.Equal(File.ReadAllText(one), File.ReadAllText(many));
            Assert.Equal(data.ToString(), File.ReadAllText(many));
        }
        finally
        {
            File.Delete(one);
            File.Delete(many);
        }
    }

    [Fact]
    public void ASplitRunRefusesAUniqGroupThatCannotCoverTheCountBeforeLookingForIt()
    {
        // Nine combinations cannot make a thousand distinct rows, and one thread says so from the
        // specs in milliseconds. A split run never went through that check: it went straight to
        // working out the arrangement — on a billion rows, filling the disk with fingerprint piles
        // before anything was said. Engine 3 is named so the run cannot quietly fall back to one
        // thread and be refused there instead.
        const string impossible =
            "<tdc><env count=\"1000\" seed=\"s\"><uniq>"
            + "<sequence name=\"A\"><gen type=\"text\" value=\"a,b,c\"/></sequence>"
            + "<sequence name=\"B\"><gen type=\"text\" value=\"x,y,z\"/></sequence>"
            + "</uniq></env><block><line><data>${{A}}${{B}}</data></line></block></tdc>";
        var output = new StringWriter();
        Exception refused = Assert.ThrowsAny<Exception>(
            () => new Tdc(new Tdc.Options { ConfigString = impossible, Engine = 3 }).WriteTo(output, 4));
        Assert.Contains("uniq: group \"A × B\" cannot produce 1000 unique combinations", refused.Message);
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public void AWorkerStartingInsideARenewedGroupWalksBackToItsFirstRow()
    {
        // Here through the library, beside the shared case's command line. Four workers over
        // twenty rows take blocks of one row in turn, so every worker lands inside a group and
        // skips the rows between its blocks: each must find the row its group began on and build
        // that group's table, or its shelf comes out different from the one-thread run's.
        using var fixture = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(PrngVectorsTest.FixturesDir(), "cli.json")));
        System.Text.Json.JsonElement root = fixture.RootElement;
        string config = root.GetProperty("configs").GetProperty("renewAcrossJobs").GetString()!;
        string expected = root.GetProperty("cases").EnumerateArray()
            .First(c => c.GetProperty("name").GetString()
                == "a pool renewed by a condition gives the same bytes split over four jobs")
            .GetProperty("wrote").GetProperty("out.txt").GetString()!;
        Tdc data = Build(config);
        Assert.NotEqual(1, data.Engine);
        string many = Path.Combine(Path.GetTempPath(), "tdcv2-renew-" + Guid.NewGuid().ToString("N"));
        try
        {
            data.WriteFile(many, 4);
            Assert.Equal(expected, File.ReadAllText(many));
        }
        finally
        {
            File.Delete(many);
        }
    }

    [Fact]
    public void AnEngineNamedByTheCallerBeatsWhateverTheConfigDeclared()
    {
        Assert.Equal(2, Build(Streamable).Engine);
        Assert.Equal(1, new Tdc(new Tdc.Options { ConfigString = Streamable, Engine = 1 }).Engine);

        // A mode is a constraint rather than a choice, and it too outranks <env> — a flag typed on
        // this run is a more recent statement of intent than a line in the file.
        Assert.Equal(1, new Tdc(new Tdc.Options { ConfigString = People }).Engine);
        Assert.Equal(
            2, new Tdc(new Tdc.Options { ConfigString = People, Mode = "disk" }).Engine);
    }

    /// <summary>A config engine 2 cannot build, which nothing named an engine for.</summary>
    /// <remarks>
    /// A running total: row nine million IS the sum of everything before it, so no engine that works
    /// a row at a time can answer it. The router used to send it to engine 2 and find out when the
    /// build refused; it now reads the shape first, as the reference does, so a run split into
    /// threads never hands a worker that refusal.
    /// </remarks>
    private const string RoutedThenRefused =
        "<tdc><env count=\"6\" seed=\"ledger\" local=\"en\">"
        + "<sequence name=\"Op\"><gen type=\"number\" value=\"-400..500\"/></sequence>"
        + "<sequence name=\"Balance\"><gen type=\"running\" of=\"Op\" accumulate=\"sum\"/></sequence>"
        + "</env><block><line><data>${{Op}} ${{Balance}}</data></line></block></tdc>";

    [Fact]
    public void AConfigTheRouterSentToStreamingFallsBackInsteadOfFailing()
    {
        // Nothing asked for the streaming engine, so nothing is owed a refusal: the run belongs to
        // whichever engine can answer it, and the answer is the in-memory engine's.
        Assert.Equal(1, Build(RoutedThenRefused).Engine);
        Assert.Equal(
            "399 399\n-246 153\n-270 -117\n159 42\n24 66\n-400 -334\n",
            Build(RoutedThenRefused).ToString());

        // Same run, same bytes, whether the constraint was stated or left to the default.
        Assert.Equal(
            Build(RoutedThenRefused).ToString(),
            new Tdc(new Tdc.Options { ConfigString = RoutedThenRefused, Mode = "disk" }).ToString());
    }

    [Fact]
    public void AnEngineNamedOutrightRefusesRatherThanQuietlyRunningElsewhere()
    {
        // The opposite half of the rule above. Forcing an engine is a request to be told when it
        // cannot do the job; falling back would answer a question nobody asked.
        foreach (Tdc.Options forced in new[]
                 {
                     new Tdc.Options { ConfigString = RoutedThenRefused, Engine = 2 },
                     new Tdc.Options
                     {
                         ConfigString = RoutedThenRefused.Replace(
                             "local=\"en\"", "local=\"en\" engine=\"2\"", StringComparison.Ordinal),
                     },
                     new Tdc.Options
                     {
                         ConfigString = RoutedThenRefused.Replace(
                             "local=\"en\"", "local=\"en\" mode=\"stream\"", StringComparison.Ordinal),
                     },
                 })
        {
            Assert.Throws<StreamEngine.UnsupportedHere>(() => new Tdc(forced).ToString());
        }
    }

    [Fact]
    public void AParquetNameAsksForTheTypedBinaryForm()
    {
        // The extension is the whole switch, as it is in the reference and the other ports. The
        // magic number is what says a Parquet writer ran rather than the text one.
        Tdc data = Build(
            "<tdc><env count=\"6\" seed=\"facade\" local=\"en\">"
            + "<sequence name=\"N\"><gen type=\"number\" value=\"1..999\"/></sequence>"
            + "</env><block><line><data name=\"n\">${{N}}</data></line></block></tdc>");
        string target = Path.Combine(
            Path.GetTempPath(), "tdcv2-pq-" + Guid.NewGuid().ToString("N") + ".PARQUET");
        try
        {
            data.WriteFile(target, 4);
            byte[] written = File.ReadAllBytes(target);
            Assert.Equal("PAR1", System.Text.Encoding.ASCII.GetString(written, 0, 4));
            Assert.Equal("PAR1", System.Text.Encoding.ASCII.GetString(written, written.Length - 4, 4));
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public void ARunThatCannotFitIsRefusedBeforeItStarts()
    {
        // Held in memory, a billion records need hundreds of gigabytes on any machine this will
        // ever run on, so the answer does not depend on the one running the test.
        Diagnostic? refused = new Tdc(new Tdc.Options
        {
            ConfigString = People.Replace("count=\"6\"", "count=\"1000000000\""),
        }).Preflight();
        Assert.NotNull(refused);
        Assert.Equal("TDC201", refused!.Code);
        Assert.Equal(Severity.Error, refused.Severity);

        // Six records, and a streaming engine holding one row at a time, are both silent.
        Assert.Null(Build(People).Preflight());
        Assert.Null(
            new Tdc(new Tdc.Options
            {
                ConfigString = Streamable.Replace("count=\"6\"", "count=\"1000000000\""),
            }).Preflight());
    }

    [Fact]
    public void TheClockIsAParameterSoADateTestDoesNotExpireOvernight()
    {
        var data = new Tdc(new Tdc.Options
        {
            ConfigString =
                "<tdc><env count=\"2\" seed=\"s\" local=\"en\" mode=\"memory\"><sequence name=\"D\">"
                + "<gen type=\"date\" value=\"today\" format=\"ISO\"/></sequence></env>"
                + "<block><line><data>${{D}}</data></line></block></tdc>",
            NowMillis = DateTimeOffset.Parse("2026-04-23T12:00:00Z").ToUnixTimeMilliseconds(),
        });

        Assert.Equal("2026-04-23\n2026-04-23\n", data.ToString());
    }

    /// <summary>
    /// ToColumns is the numeric way out of a run. What matters is that it says the SAME
    /// thing as the text output — a second way to read one run, not a second run.
    /// </summary>
    [Fact]
    public void ToColumnsAgreesWithTheTextOutput()
    {
        const string config = "<tdc><env count=\"4\" seed=\"c\"><sequence name=\"N\"><gen type=\"increment\" value=\"1\"/></sequence><sequence name=\"MV\"><gen type=\"formula\" expr=\"gauss(N, 2, 1)\"/></sequence><sequence name=\"Label\"><gen type=\"text\" value=\"a,b\" percent=\"50,50\"/></sequence></env><block><line><data>${{N}}</data></line></block></tdc>";
        Tdc tdc = new(new Tdc.Options { ConfigString = config });
        var columns = tdc.ToColumns();
        string[] rows = tdc.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(4, rows.Length);
        // A column of numbers is a double[]; anything else stays a string?[].
        Assert.IsType<double[]>(columns["N"]);
        Assert.IsType<double[]>(columns["MV"]);
        Assert.IsType<string?[]>(columns["Label"]);
        // The numbers are the same doubles the text prints, not a rounding of them.
        var n = (double[])columns["N"];
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.Equal(double.Parse(rows[i], System.Globalization.CultureInfo.InvariantCulture), n[i]);
        }
    }
}
