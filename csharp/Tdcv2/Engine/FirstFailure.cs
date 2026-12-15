namespace Tdcv2.Engine;

/// <summary>
/// Which block of a split run has failed earliest — the one whose row a single thread would have
/// reached first.
/// </summary>
/// <remarks>
/// <para>
/// A split run is cut into blocks and a worker renders each of its blocks in order, so the first
/// row that fails in the whole file is the first failure of the EARLIEST block that has one. That
/// is the whole rule, and it is why a run with <c>&lt;assert each="…"&gt;</c> may be split at all:
/// the row it names is a statement about the whole run, and "whichever worker reported first" would
/// make it a different number on every run of the same config and seed. The writer takes the blocks
/// strictly in order (see <see cref="BlockQueue"/>), so the failure it meets first is that one.
/// </para>
/// <para>
/// A block AFTER the failing one can never change the answer, so its worker is told to stop: a run
/// whose third row breaks the claim should not keep seven threads busy rendering the rest of the
/// file for nobody. A block before it may still fail itself, earlier in the file, so those go on.
/// </para>
/// <para>
/// The flag is one shared integer, the index of the earliest block known to have failed. A worker
/// lowers it the moment it fails, so the others see it without a message having to travel; a
/// worker checks it between rows and stops when an earlier block holds it. Nothing here starts a
/// thread, so a unit test reaches all of it.
/// </para>
/// </remarks>
internal sealed class FirstFailure
{
    /// <summary>Thrown inside a worker that stopped because an earlier block already failed.</summary>
    internal sealed class SupersededByEarlierRange : Exception
    {
        internal SupersededByEarlierRange()
            : base("stopped: an earlier block already failed")
        {
        }
    }

    private int _earliest;

    /// <summary>The shared flag for a run of <paramref name="blocks"/> blocks: none has failed yet.</summary>
    internal FirstFailure(int blocks) => _earliest = blocks;

    /// <summary>The earliest block known to have failed, or the block count when none has.</summary>
    internal int Earliest => Volatile.Read(ref _earliest);

    /// <summary>Record that block <paramref name="index"/> failed, unless an earlier one already has.</summary>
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

    /// <summary>Whether a block before <paramref name="index"/> has failed, so this one can no longer matter.</summary>
    internal bool SupersededAt(int index) => Volatile.Read(ref _earliest) < index;
}
