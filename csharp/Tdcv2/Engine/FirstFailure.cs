using System.Runtime.ExceptionServices;

namespace Tdcv2.Engine;

/// <summary>
/// Which worker's failure a split run reports — the one a single thread would have reached.
/// </summary>
/// <remarks>
/// <para>
/// A worker owns a contiguous range and renders it in order, so the first row that fails in the
/// whole file is the first failure of the EARLIEST range that has one. That is the whole rule, and
/// it is why a run with <c>&lt;assert each="…"&gt;</c> may be split at all: the row it names is a
/// statement about the whole run, and "whichever worker reported first" would make it a different
/// number on every run of the same config and seed. Ranking by range rather than by arrival gives
/// back the row one thread names.
/// </para>
/// <para>
/// The ranking needs every earlier range to have finished — a range before the failing one may
/// still fail itself, earlier in the file. A range AFTER it can never change the answer, so its
/// worker is told to stop: a run whose third row breaks the claim should not keep seven threads
/// busy rendering the rest of the file for nobody.
/// </para>
/// <para>
/// The flag is one shared integer, the index of the earliest range known to have failed. A worker
/// lowers it the moment it fails, so the others see it without a message having to travel; a
/// worker checks it between rows and stops when an earlier range holds it. Nothing here starts a
/// thread, so a unit test reaches all of it.
/// </para>
/// </remarks>
internal sealed class FirstFailure
{
    /// <summary>Thrown inside a worker that stopped because an earlier range already failed.</summary>
    internal sealed class SupersededByEarlierRange : Exception
    {
        internal SupersededByEarlierRange()
            : base("stopped: an earlier range already failed")
        {
        }
    }

    private int _earliest;

    /// <summary>The shared flag for <paramref name="ranges"/> workers: no range has failed yet.</summary>
    internal FirstFailure(int ranges) => _earliest = ranges;

    /// <summary>The earliest range known to have failed, or the range count when none has.</summary>
    internal int Earliest => Volatile.Read(ref _earliest);

    /// <summary>Record that range <paramref name="index"/> failed, unless an earlier one already has.</summary>
    internal void Claim(int index)
    {
        int current = Volatile.Read(ref _earliest);
        while (index < current)
        {
            int seen = Interlocked.CompareExchange(ref _earliest, index, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    /// <summary>Whether a range before <paramref name="index"/> has failed, so this one can no longer matter.</summary>
    internal bool SupersededAt(int index) => Volatile.Read(ref _earliest) < index;

    /// <summary>
    /// The failure to report, from every worker's finished task in range order: the earliest range
    /// that failed, or null when every range succeeded.
    /// </summary>
    /// <remarks>
    /// A worker that stopped because it was superseded has failed too, but always behind the range
    /// that superseded it, so the earliest failure is never one of those.
    /// </remarks>
    internal static (int Index, Exception Cause)? EarliestFailure(IReadOnlyList<Task> outcomes)
    {
        for (int i = 0; i < outcomes.Count; i++)
        {
            AggregateException? fault = outcomes[i].Exception;
            if (fault is not null)
            {
                return (i, fault.InnerExceptions.Count == 1 ? fault.InnerExceptions[0] : fault);
            }
        }

        return null;
    }

    /// <summary>Rethrow the earliest failure as it was raised, stack trace included; nothing when none.</summary>
    internal static void ThrowEarliest(IReadOnlyList<Task> outcomes)
    {
        if (EarliestFailure(outcomes) is { } failed)
        {
            ExceptionDispatchInfo.Capture(failed.Cause).Throw();
        }
    }
}
