using System.Collections.Concurrent;
using System.Text;
using Tdcv2.Cli;

namespace Tdcv2.Tests;

/// <summary>
/// The tests that point the process's temp directory somewhere else, run with nothing beside them.
/// </summary>
/// <remarks>
/// <c>TMPDIR</c> is one variable for the whole process. A test running at the same time would make
/// its own scratch files in the directory being watched, and one running after the switch would
/// lose its own; neither is something these tests can tell from a regression.
/// </remarks>
[CollectionDefinition(nameof(TempDirectoryAlone), DisableParallelization = true)]
public class TempDirectoryAlone
{
}

/// <summary>
/// A split run streams: its rows reach the destination in order as they are made, and nothing of
/// them goes to disk on the way.
/// </summary>
/// <remarks>
/// A split run used to render each worker's share into a temp file and copy the files out at the
/// end: the whole output on disk twice, nothing written until the last worker finished, and the
/// files left behind when the run was killed. A pipe into a compressor saved no space at all.
/// </remarks>
[Collection(nameof(TempDirectoryAlone))]
public class StreamedSplitTest
{
    private const int Rows = 5_000;

    /// <summary>
    /// Long enough rows that the output passes the writer's buffer well before the run ends, so
    /// the first bytes are written while most rows are still to be made.
    /// </summary>
    private static readonly string Config =
        $"<tdc><env count=\"{Rows}\" seed=\"streams\" local=\"en\">"
        + "<before><line><data>id,word,n,note</data></line></before>"
        + "<sequence name=\"Id\"><gen type=\"increment\" value=\"1\"/></sequence>"
        + "<sequence name=\"W\"><gen type=\"text\" value=\"alpha,beta,gamma,delta\"/></sequence>"
        + "<sequence name=\"N\"><gen type=\"number\" value=\"1..99999\"/></sequence>"
        + "</env><block><line><data>${{Id}},${{W}},${{N}},"
        + "a row long enough to fill a buffer in a few thousand of them</data></line></block></tdc>";

    /// <summary>Stdout opened on a pipe, which notes what the temp directory held when the first bytes came.</summary>
    private sealed class WatchedPipe : Stream
    {
        private readonly string _watched;
        private readonly MemoryStream _bytes = new();

        internal WatchedPipe(string watched) => _watched = watched;

        internal string[]? AtFirstWrite { get; private set; }

        internal string Text => Encoding.UTF8.GetString(_bytes.ToArray());

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > 0 && AtFirstWrite is null)
            {
                AtFirstWrite = Directory.GetFileSystemEntries(_watched);
            }

            _bytes.Write(buffer);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Fact]
    public void TheFirstRowsArriveWhileTheTempDirectoryIsStillEmpty()
    {
        // The temp directory is TMPDIR on Linux and macOS; Windows reads other variables.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string work = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tdcv2-streamed-" + Guid.NewGuid().ToString("N"))).FullName;
        string tmp = Directory.CreateDirectory(Path.Combine(work, "tmp")).FullName;
        string config = Path.Combine(work, "stream.tdc");
        File.WriteAllText(config, Config);
        string? saved = Environment.GetEnvironmentVariable("TMPDIR");
        try
        {
            // One thread first, for the bytes the split run must reproduce.
            var single = new WatchedPipe(tmp);
            Assert.Equal(0, Main.Run(new[] { config, "--jobs", "1" }, new StringWriter(), new StringWriter(), single));
            string expected = single.Text;
            Assert.Equal(Rows + 1, expected.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

            Environment.SetEnvironmentVariable("TMPDIR", tmp);
            // Or the checks below would watch a directory nothing was ever going to write to.
            Assert.Equal(
                tmp.TrimEnd(Path.DirectorySeparatorChar),
                Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar));

            // To stdout.
            var pipe = new WatchedPipe(tmp);
            var stderr = new StringWriter();
            int code = Main.Run(new[] { config, "--jobs", "4" }, new StringWriter(), stderr, pipe);
            Assert.True(code == 0, stderr.ToString());
            Assert.Equal("", stderr.ToString());
            Assert.NotNull(pipe.AtFirstWrite);
            Assert.Empty(pipe.AtFirstWrite!);
            Assert.Equal(expected, pipe.Text);

            // To a file, watched for the whole run: the rows used to sit in the temp directory
            // until the last worker finished.
            string target = Path.Combine(work, "out.csv");
            var seen = new ConcurrentBag<string>();
            using var done = new ManualResetEventSlim();
            var watcher = new Thread(() =>
            {
                while (!done.IsSet)
                {
                    foreach (string entry in Directory.GetFileSystemEntries(tmp))
                    {
                        seen.Add(entry);
                    }
                }
            });
            watcher.Start();
            try
            {
                code = Main.Run(
                    new[] { config, "-o", target, "--jobs", "4" }, new StringWriter(), stderr);
            }
            finally
            {
                done.Set();
                watcher.Join();
            }

            Assert.True(code == 0, stderr.ToString());
            Assert.Empty(seen);
            Assert.Equal(expected, File.ReadAllText(target));
            Assert.Empty(Directory.GetFileSystemEntries(tmp));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", saved);
            Directory.Delete(work, recursive: true);
        }
    }
}
