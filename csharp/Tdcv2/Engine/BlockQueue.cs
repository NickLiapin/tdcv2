using System.Runtime.ExceptionServices;

namespace Tdcv2.Engine;

/// <summary>
/// The finished blocks of a split run on their way from the workers to the one thread that writes
/// them, in order.
/// </summary>
/// <remarks>
/// <para>
/// A worker hands over each block it renders, whole; the writer takes them strictly by block
/// number, so whichever worker finishes first, the destination receives exactly the bytes one
/// thread would have written. A worker never runs more than <c>window</c> blocks past what has been
/// written: a slow block holds the others back instead of letting finished ones pile up, so a run
/// of any size holds a few blocks per worker and no more.
/// </para>
/// <para>
/// A failing row ends the run at its block. Its worker hands over the whole rows before it with the
/// error; the writer writes every block before that one, then those rows, and stops — exactly where
/// one thread stops, with the same error. The ranking is by block, not by arrival, because the
/// writer takes nothing out of order: a later block that failed first is never reached. The
/// workers after it see the failure in <see cref="FirstFailure"/> and stop.
/// </para>
/// <para>
/// Nothing here starts a thread, so a unit test can hand blocks over in any order and watch what
/// the writer makes of them.
/// </para>
/// </remarks>
internal sealed class BlockQueue
{
    private readonly object _gate = new();
    private readonly Dictionary<int, (string Text, Exception? Error)> _pending = new();
    private readonly int _blocks;
    private readonly int _window;
    private int _written;
    private int _running;
    private int _stopped;

    /// <param name="blocks">Blocks in the whole run.</param>
    /// <param name="window">How far past what has been written a worker may run.</param>
    /// <param name="workers">How many workers will hand blocks over.</param>
    internal BlockQueue(int blocks, int window, int workers)
    {
        _blocks = blocks;
        _window = Math.Max(1, window);
        _running = workers;
        Failures = new FirstFailure(blocks);
    }

    /// <summary>The earliest block known to have failed, shared with every worker.</summary>
    internal FirstFailure Failures { get; }

    /// <summary>Whether the writer has given up — a failure, or a destination that refused a write.</summary>
    internal bool Stopped => Volatile.Read(ref _stopped) != 0;

    /// <summary>Whether block <paramref name="b"/> can no longer reach the output.</summary>
    internal bool Abandoned(int b) => Stopped || Failures.SupersededAt(b);

    /// <summary>
    /// Wait until block <paramref name="b"/> is within the window; false when it never will be
    /// written and the worker should stop.
    /// </summary>
    internal bool WaitForTurn(int b)
    {
        lock (_gate)
        {
            while (!Abandoned(b) && b >= _written + _window)
            {
                Monitor.Wait(_gate);
            }

            return !Abandoned(b);
        }
    }

    /// <summary>A worker's finished block; with an error, <paramref name="text"/> is every whole row before it.</summary>
    internal void Hand(int b, string text, Exception? error = null)
    {
        if (error is not null)
        {
            // Said at once, so the workers rendering later blocks stop instead of finishing for
            // nobody.
            Failures.Claim(b);
        }

        lock (_gate)
        {
            _pending[b] = (text, error);
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>A worker has handed over everything it is going to.</summary>
    internal void WorkerDone()
    {
        lock (_gate)
        {
            _running--;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Tell every worker to stop: nothing more will be written.</summary>
    internal void Stop()
    {
        lock (_gate)
        {
            Volatile.Write(ref _stopped, 1);
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// Write every block to <paramref name="output"/> in order as it arrives, and throw the error
    /// of the first block that failed, after the rows before it.
    /// </summary>
    /// <param name="output">The destination; a refused write ends the run with its own error.</param>
    /// <param name="onWritten">Called after each block with the number of the block written.</param>
    internal void WriteAll(TextWriter output, Action<int>? onWritten = null)
    {
        try
        {
            for (int next = 0; next < _blocks; next++)
            {
                (string text, Exception? error) = Take(next);
                output.Write(text);
                if (error is not null)
                {
                    ExceptionDispatchInfo.Capture(error).Throw();
                }

                lock (_gate)
                {
                    _written = next + 1;
                    Monitor.PulseAll(_gate);
                }

                onWritten?.Invoke(next);
            }
        }
        catch
        {
            // A failed row or a refused write: either way nothing after this reaches the
            // destination, so the workers still rendering are working for nobody.
            Stop();
            throw;
        }
    }

    private (string Text, Exception? Error) Take(int b)
    {
        lock (_gate)
        {
            while (true)
            {
                if (_pending.Remove(b, out (string Text, Exception? Error) block))
                {
                    return block;
                }

                if (_running == 0)
                {
                    // Every worker hands over each of its blocks or stops because an earlier one
                    // failed, and the writer reaches the failed one first. Landing here is a
                    // broken promise inside this class, never something a config can cause.
                    throw new InvalidOperationException(
                        $"the workers finished with block {b} of {_blocks} never handed over");
                }

                Monitor.Wait(_gate);
            }
        }
    }
}
