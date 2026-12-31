using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Tdcv2.Engine;
using Xunit;

namespace Tdcv2.Tests;

/// <summary>A run's temporary files: where they go, and that they go away again.</summary>
/// <remarks>
/// A hunt for repeated records writes its piles on disk. They used to go beside the config, so a
/// config in a folder that cannot be written to stopped the run, and a run that failed or was
/// stopped left them there.
/// </remarks>
[Collection(nameof(TemporaryFolder))]
public class TemporaryFilesTest : IDisposable
{
    private const string Pairs = @"
<tdc><env count=""1000000"" seed=""b"" local=""en"" mode=""disk""><uniq>
  <sequence name=""A""><gen type=""number"" value=""1..60000""/></sequence>
  <sequence name=""B""><gen type=""number"" value=""1..60000""/></sequence>
</uniq></env><block><line><data>${{A}},${{B}}</data></line></block></tdc>";

    private static readonly string Variable = OperatingSystem.IsWindows() ? "TMP" : "TMPDIR";

    private readonly string? _systems = Environment.GetEnvironmentVariable(Variable);

    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "tdc-temporary-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Variable, _systems);
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void ASortThatSpilledRemovesItsRuns()
    {
        Environment.SetEnvironmentVariable(Variable, _root);
        using IEnumerator<string> sorted =
            ExternalSort.Sort(Enumerable.Range(0, 60).Select(i => $"{i}"), 4).GetEnumerator();
        Assert.True(sorted.MoveNext());
        Assert.StartsWith("tdc-esort-", Assert.Single(Names(_root)), StringComparison.Ordinal);
        while (sorted.MoveNext())
        {
        }

        Assert.Empty(Names(_root));
    }

    [Fact]
    public void ASortWhoseRecordsFailRemovesItsRuns()
    {
        Environment.SetEnvironmentVariable(Variable, _root);
        IEnumerable<string> Records()
        {
            for (int i = 0; i < 10; i++)
            {
                yield return $"{i}";
            }

            Assert.Single(Names(_root));
            throw new InvalidOperationException("no more");
        }

        Assert.Throws<InvalidOperationException>(() => ExternalSort.Sort(Records(), 3));
        Assert.Empty(Names(_root));
    }

    [Fact]
    public void AHuntThatFailsRemovesItsPiles()
    {
        Environment.SetEnvironmentVariable(Variable, _root);
        Assert.Throws<InvalidOperationException>(() => Hunt(row =>
        {
            if (row == 700)
            {
                Assert.Single(Names(_root));
                throw new InvalidOperationException("row 700 has no value");
            }

            return $"{row}";
        }));
        Assert.Empty(Names(_root));
    }

    [Fact]
    public void ATemporaryFolderThatCannotBeWrittenToIsNamed()
    {
        string absent = Path.Combine(_root, "absent");
        Environment.SetEnvironmentVariable(Variable, absent);
        IOException refused = Assert.Throws<IOException>(() => Hunt(row => $"{row}"));
        Assert.StartsWith(
            $"cannot write temporary files to \"{absent}\" — set ",
            refused.Message,
            StringComparison.Ordinal);
    }

    private static void Hunt(ExactUniq.Resolver column) =>
        ExactUniq.Repair(new[] { "A" }, new[] { column }, 1000, "\"g\"", null, fingerprintBuckets: 4);

    [Fact]
    public void AStoppedRunLeavesNothing()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // no `kill` to stop it with
        }

        string temp = Directory.CreateDirectory(Path.Combine(_root, "temp")).FullName;
        string config = Path.Combine(_root, "pairs.tdc");
        File.WriteAllText(config, Pairs);
        var start = new ProcessStartInfo("dotnet") { RedirectStandardError = true };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Tdcv2.Cli.dll"));
        start.ArgumentList.Add(config);
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add(Path.Combine(_root, "out.csv"));
        start.Environment["TMPDIR"] = temp;
        using Process run = Process.Start(start)!;
        try
        {
            var waited = Stopwatch.StartNew();
            while (!Names(temp).Any(name => name.StartsWith("tdc-fp-", StringComparison.Ordinal)))
            {
                Assert.True(waited.Elapsed.TotalSeconds < 60 && !run.HasExited, "no piles");
                Thread.Sleep(5);
            }

            // Not Ctrl-C's signal: a test run started in the background has that one ignored, and so
            // do its children. The command line treats the two alike.
            using (Process kill = Process.Start("kill", $"{run.Id}"))
            {
                kill.WaitForExit();
            }

            string said = run.StandardError.ReadToEnd();
            run.WaitForExit();
            Assert.Equal(string.Empty, said);
            Assert.Equal(143, run.ExitCode);
            Assert.DoesNotContain(
                Names(temp), name => name.StartsWith("tdc-", StringComparison.Ordinal));
            Assert.Equal(new[] { "pairs.tdc", "temp" }, Names(_root));
        }
        finally
        {
            if (!run.HasExited)
            {
                run.Kill();
            }
        }
    }

    private static List<string> Names(string folder) =>
        Directory.EnumerateFileSystemEntries(folder)
            .Select(path => Path.GetFileName(path))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
}

/// <summary>Tests that move the process's temporary folder: never beside another test.</summary>
[CollectionDefinition(nameof(TemporaryFolder), DisableParallelization = true)]
public sealed class TemporaryFolder
{
}
