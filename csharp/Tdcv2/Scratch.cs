using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tdcv2;

/// <summary>The files a run makes for itself, and their removal however the run ends.</summary>
/// <remarks>
/// A hunt for repeated records over a large run keeps its piles on disk, and <c>-o</c> is written
/// beside its destination first. Both are gone when the run finishes or fails: the code that made
/// them removes them. A run stopped from outside, by Ctrl-C or a <c>kill</c>, never gets there, so
/// everything of the kind is written down here, and the command line
/// (<see cref="CleanUpWhenStopped"/>) removes it first and stops then.
/// <para>
/// The folders go where the system keeps temporary files and never beside the config: a config may
/// sit in a folder that cannot be written to, and the rows must not depend on that.
/// </para>
/// </remarks>
internal static class Scratch
{
    private static readonly HashSet<string> Held = new(StringComparer.Ordinal);
    private static bool _stopped;

    /// <summary>Kept, because a registration that is collected no longer listens.</summary>
    private static readonly List<PosixSignalRegistration> Listening = new();

    /// <summary><paramref name="path"/> goes with the run if it is stopped before <see cref="Release"/>.</summary>
    internal static void Hold(string path)
    {
        lock (Held)
        {
            WaitIfStopped();
            Held.Add(path);
        }
    }

    /// <summary>
    /// Runs <paramref name="step"/>, and a stop waits for its end. One that came after a file was
    /// made and before it was written down here left the file.
    /// </summary>
    internal static T InOneStep<T>(Func<T> step)
    {
        lock (Held)
        {
            WaitIfStopped();
            return step();
        }
    }

    /// <summary><paramref name="path"/> is gone, or is the run's output now: nothing is to be removed.</summary>
    internal static void Release(string path)
    {
        lock (Held)
        {
            WaitIfStopped();
            Held.Remove(path);
        }
    }

    /// <summary>The rest of a run that is being stopped is not to meet files that are gone.</summary>
    private static void WaitIfStopped()
    {
        while (_stopped)
        {
            Monitor.Wait(Held);
        }
    }

    /// <summary>From here on Ctrl-C, a <c>kill</c> and a closed terminal leave nothing of the run.</summary>
    /// <remarks>
    /// For the command line: what a signal does belongs to the program, never to a library in it.
    /// The signal is not cancelled, so the process still ends the way it would have.
    /// </remarks>
    internal static void CleanUpWhenStopped()
    {
        foreach (PosixSignal signal in
            new[] { PosixSignal.SIGHUP, PosixSignal.SIGINT, PosixSignal.SIGTERM })
        {
            Listening.Add(PosixSignalRegistration.Create(signal, _ => RemoveAll()));
        }
    }

    private static void RemoveAll()
    {
        lock (Held)
        {
            _stopped = true;
            foreach (string path in Held)
            {
                // A file still being written into a folder can keep it from going at the first try.
                for (int attempt = 0; attempt < 20 && !Remove(path); attempt++)
                {
                    Thread.Sleep(5);
                }
            }
        }
    }

    /// <summary>The file, or the folder and all in it; whether it is gone.</summary>
    private static bool Remove(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else
            {
                File.Delete(path);
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// A folder of the run's own among the system's temporary files, made when it is first asked for.
    /// </summary>
    internal sealed class Folder : IDisposable
    {
        private readonly string _prefix;
        private string? _path;

        internal Folder(string prefix) => _prefix = prefix;

        internal string Path => _path ??= InOneStep(() => Make(_prefix));

        public void Dispose()
        {
            if (_path is not null)
            {
                Remove(_path);
                Release(_path);
                _path = null;
            }
        }
    }

    private static string Make(string prefix)
    {
        string root = Path.GetTempPath();
        string path = Path.Combine(root, prefix + Guid.NewGuid().ToString("N"));
        bool made;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                made = Directory.Exists(root) && Directory.CreateDirectory(path).Exists;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                made = false;
            }
        }
        else
        {
            // The folder it is made in is everybody's, and the values are the owner's. .NET 6 has no
            // call that says so, and `CreateDirectory` would make a missing root as well.
            made = MakeDirectory(path, 0b111_000_000) == 0;
        }

        if (!made)
        {
            throw new IOException(
                $"cannot write temporary files to \"{root.TrimEnd(Path.DirectorySeparatorChar)}\" — "
                + $"set {(OperatingSystem.IsWindows() ? "TEMP" : "TMPDIR")} to a folder that can be "
                + "written to");
        }

        Hold(path);
        return path;
    }

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int MakeDirectory(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
}
