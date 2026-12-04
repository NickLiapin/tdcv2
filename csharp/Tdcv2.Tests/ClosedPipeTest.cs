using Tdcv2.Cli;

namespace Tdcv2.Tests;

/// <summary>
/// A reader that goes away — <c>tdcv2 big.tdc | head</c> — ends the run at once, quietly, with
/// exit 0, as it does in the other four implementations.
/// </summary>
/// <remarks>
/// The stream here stands in for descriptor 1 opened on a pipe: once its reader has gone, every
/// write fails with EPIPE. The run must stop on the first refusal rather than produce the rest for
/// nobody, and must not report it: the reader got the lines it asked for.
/// </remarks>
public class ClosedPipeTest
{
    /// <summary>A pipe whose reader leaves after <c>limit</c> bytes.</summary>
    private sealed class ClosingPipe : Stream
    {
        private readonly long _limit;

        internal ClosingPipe(long limit) => _limit = limit;

        internal long Written { get; private set; }

        internal int Refused { get; private set; }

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
            if (Written >= _limit)
            {
                Refused++;
                // What .NET raises for EPIPE on Linux and macOS: the errno as the HResult.
                throw new IOException("Broken pipe", OperatingSystem.IsWindows() ? unchecked((int)0x8007006D) : 32);
            }

            Written += buffer.Length;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Fact]
    public void AReaderThatGoesAwayEndsTheRunQuietlyAndAtOnce()
    {
        string dir = Path.Combine(Path.GetTempPath(), "tdc-closed-pipe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string config = Path.Combine(dir, "big.tdc");
            File.WriteAllText(
                config,
                "<tdc><env count=\"200000\" seed=\"s\"><sequence name=\"Id\"><gen type=\"increment\" value=\"1\"/>"
                + "</sequence></env><block><line><data>row ${{Id}}</data></line></block></tdc>");
            var pipe = new ClosingPipe(1 << 16);
            var stdout = new StringWriter();
            var stderr = new StringWriter();

            int code = Main.Run(new[] { config }, stdout, stderr, pipe);

            Assert.Equal(0, code);
            Assert.Equal("", stderr.ToString());
            // One refused write ends it. A run that carried on would be refused once per buffer.
            Assert.Equal(1, pipe.Refused);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
