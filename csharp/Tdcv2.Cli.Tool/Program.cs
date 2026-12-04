// The process wrapper, and nothing else.
//
// Every decision lives in Tdcv2.Cli.Main, which takes its two writers as parameters and returns an
// exit code rather than calling Environment.Exit. That is what lets the whole command line be driven
// by the shared cli.json fixture in-process — a CLI tested by spawning processes is slow enough that
// it gets tested less, and the exit code is half the contract.
//
// Stdout goes in twice: the console's writer for what people read, the raw stream for generated
// rows (see Main.Run). Which raw stream depends on what descriptor 1 is.
using Stream rows = OpenRows();
return Tdcv2.Cli.Main.Run(args, Console.Out, Console.Error, rows);

// A pipe gets a stream over descriptor 1 itself; anything else gets the console's stream.
//
// The console's stream drops a write to a pipe whose reader has gone instead of raising it, so
// `tdcv2 big.tdc | head` printed its two lines and then generated the remaining millions for
// nobody. A stream over the descriptor raises EPIPE, and Main ends the run there, quietly, with
// exit 0. A pipe has no offset, so writing to it directly is safe. A regular file is not: a file
// stream pwrites at an offset it read once, which breaks `>>` and a shell group sharing the
// descriptor, so a seekable descriptor keeps the console's stream, which uses write(2). A file
// never refuses a write the way a pipe does, so it loses nothing. Windows keeps the console's
// stream: descriptor 1 is not a handle there.
static Stream OpenRows()
{
    if (!OperatingSystem.IsWindows())
    {
        FileStream? direct = null;
        try
        {
            direct = new FileStream(
                new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)1, ownsHandle: false),
                FileAccess.Write,
                bufferSize: 0);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // A closed or unusual descriptor: the console's stream copes with it as it always has.
        }

        if (direct is not null && !direct.CanSeek)
        {
            return direct;
        }

        direct?.Dispose();
    }

    return Console.OpenStandardOutput();
}
