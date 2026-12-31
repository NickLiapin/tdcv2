using System.Reflection;
using System;
using System.IO;

namespace Tdcv2.Output;

/// <summary>Writing a run's output so a failed run leaves the destination as it found it.</summary>
/// <remarks>
/// The output is written to <c>&lt;path&gt;.partial</c> beside the destination and moved over it
/// only on <see cref="Commit"/>; disposed without a commit, or stopped, the partial file is removed
/// and the destination is untouched. Two runs that write one destination at once have a partial file
/// each — the second takes <c>&lt;path&gt;.2.partial</c> — so neither can put its rows into the
/// other's. The move is within one directory, so within one filesystem, and therefore atomic: a
/// reader sees the old file or the new one, never half of either.
/// <para>
/// Measured before this class, on all five implementations: a run that failed with
/// <c>-o out.csv</c> destroyed an existing <c>out.csv</c> — four truncated it to nothing, one
/// deleted it.
/// </para>
/// <para>
/// A symbolic link is resolved first and its TARGET written, so the link stays a link. A device
/// (<c>-o /dev/stdout</c>) cannot be replaced by a move, so it is written directly, by the name it
/// was given — and so is any destination whose directory refuses a file beside it. .NET 6 cannot
/// ask Unix for a file's type, so a device is recognised by living under <c>/dev/</c>; a named pipe
/// elsewhere would be replaced by a regular file, where the reference writes into it.
/// </para>
/// </remarks>
internal sealed class AtomicFile : IDisposable
{
    private readonly string? _temp;
    private readonly string _target;
    private bool _done;

    private AtomicFile(FileStream stream, string? temp, string target)
    {
        Stream = stream;
        _temp = temp;
        _target = target;
    }

    /// <summary>Where the output goes until it is committed.</summary>
    internal FileStream Stream { get; }

    /// <summary>
    /// The partial file beside a destination: the <paramref name="n"/>th, when earlier ones belong
    /// to other runs.
    /// </summary>
    internal static string PartialPath(string path, int n = 1) =>
        path + (n == 1 ? string.Empty : $".{n}") + ".partial";

    /// <summary>Open <paramref name="path"/> for a run's output.</summary>
    internal static AtomicFile Open(string path)
    {
        string target = Path.GetFullPath(path);
        if (File.Exists(target)
            && new FileInfo(target).ResolveLinkTarget(returnFinalTarget: true) is { } real)
        {
            target = real.FullName;
        }

        if (Directory.Exists(target))
        {
            // A folder cannot be written. Opening it says so, and nothing has been made beside it yet.
            return new AtomicFile(Create(path), null, target);
        }

        bool device = target.StartsWith("/dev/", StringComparison.Ordinal);
        for (int n = 1; !device; n++)
        {
            string temp = PartialPath(target, n);
            try
            {
                FileStream own = Scratch.InOneStep(() =>
                {
                    FileStream made = MakeOwn(temp, target);
                    Scratch.Hold(temp);
                    return made;
                });
                return new AtomicFile(own, temp, target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (AlreadyThere(e) || Directory.Exists(temp))
                {
                    continue; // another run's
                }

                // No file can be made beside it: written in place, below.
                break;
            }
        }

        return new AtomicFile(Create(path), null, target);
    }

    /// <summary>
    /// Whether a file was not made because one is there. Asked of the error, not of the folder: the
    /// other run may have finished since, and its file is gone.
    /// </summary>
    private static bool AlreadyThere(Exception e) =>
        e is IOException
        && (OperatingSystem.IsWindows()
            ? (e.HResult & 0xFFFF) is 80 or 183 // ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS
            : e.HResult == 17); // EEXIST

    /// <summary>The partial file, made here or not at all: a file already there is another run's.</summary>
    /// <remarks>
    /// A file written again stays as closed, or as open, as it was, and a read-only one is opened
    /// before it is closed to writing. .NET 6 can neither read nor set a file's permissions, and the
    /// copy the system makes carries them, so the partial file starts as one; opening it for the
    /// output empties it. From .NET 7 on there is a call for each, and a large file is not copied for
    /// its permissions alone.
    /// </remarks>
    private static FileStream MakeOwn(string temp, string target)
    {
        bool keep = !OperatingSystem.IsWindows() && File.Exists(target);
        if (keep && (GetMode is null || SetMode is null))
        {
            File.Copy(target, temp, overwrite: false);
            return OpenCopy(temp);
        }

        FileStream stream = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
        if (keep)
        {
            try
            {
                SetMode!.Invoke(null, new[] { temp, GetMode!.Invoke(null, new object[] { target }) });
            }
            catch (TargetInvocationException)
            {
                // A filesystem without permissions has none to keep.
            }
        }

        return stream;
    }

    private static FileStream OpenCopy(string temp)
    {
        var copy = new FileInfo(temp);
        bool closed = copy.IsReadOnly;
        try
        {
            copy.IsReadOnly = false;
            FileStream stream = Create(temp);
            copy.IsReadOnly = closed;
            return stream;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            File.Delete(temp);
            throw;
        }
    }

    private static readonly MethodInfo? GetMode =
        typeof(File).GetMethod("GetUnixFileMode", new[] { typeof(string) });

    private static readonly MethodInfo? SetMode = GetMode is null
        ? null
        : typeof(File).GetMethod("SetUnixFileMode", new[] { typeof(string), GetMode.ReturnType });

    /// <summary>The finished output takes the destination's place.</summary>
    internal void Commit()
    {
        Stream.Dispose();
        _done = true;
        if (_temp is null)
        {
            return;
        }

        Scratch.InOneStep(() =>
        {
            // First, or the name would be free for another run while this one still meant to remove
            // it.
            Scratch.Release(_temp);
            try
            {
                File.Move(_temp, _target, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                File.Delete(_temp);
                throw;
            }

            return true;
        });
    }

    /// <summary>Without a commit: the partial file goes, and the destination stays as it was.</summary>
    public void Dispose()
    {
        if (_done)
        {
            return;
        }

        _done = true;
        Stream.Dispose();
        if (_temp is not null)
        {
            File.Delete(_temp);
            Scratch.Release(_temp);
        }
    }

    private static FileStream Create(string path) =>
        new(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
}
