using System.Text;
using Tdcv2.Model;
using Tdcv2.Packs;

namespace Tdcv2.Engine;

/// <summary>
/// One run split across threads.
/// </summary>
/// <remarks>
/// <para>
/// A TDC run is the easy case for this. The streaming engine keys every draw by
/// <c>seed|stream|index</c>, so row nine million is a function of its own number and needs to know
/// nothing about row eight million. A shard can therefore be computed with no coordination at all —
/// which is the entire reason the seekable generator exists.
/// </para>
/// <para>
/// The run is cut into small blocks dealt in turn to the workers: worker k renders blocks k,
/// k + N, k + 2N, … from one engine it builds once from the same config, and hands each block over
/// whole. The calling thread writes them to the destination IN ORDER as they arrive (see
/// <see cref="BlockQueue"/>), so the output is byte-identical to one thread's whatever the worker
/// count, and a pipe gets its first rows while the rest are still being made.
/// </para>
/// <para>
/// Nothing goes to disk. Each worker used to render one contiguous range into a temporary file
/// that was copied out at the end: the whole output on disk twice, nothing written until the last
/// worker finished, and the files left behind when the run was killed. A worker now never runs
/// more than a few blocks ahead of the writer, so a run of any size holds a few blocks per worker.
/// </para>
/// <para>
/// Each worker also gets its OWN <see cref="DataPacks"/>. Packs cache what they load in a plain
/// dictionary, and a dictionary being filled from several threads at once is a data race — one that
/// would show up as a corrupted value in one row of a hundred million, which is the worst kind of
/// bug to go looking for. Loading a pack twice is cheap; finding that bug is not.
/// </para>
/// <para>
/// Only the streaming engine qualifies. The in-memory engine holds the whole run anyway, so
/// splitting it would multiply the memory rather than the throughput, and the exact engine carries
/// state across rows that a shard cannot reconstruct. Both fall back to one thread, which is a
/// slower answer and never a wrong one.
/// </para>
/// <para>
/// The class is not called <c>Parallel</c> because <c>System.Threading.Tasks.Parallel</c> is in
/// scope everywhere implicit usings are on, and a name that resolves to two different types
/// depending on the file is worse than a longer one.
/// </para>
/// </remarks>
public static class ParallelWrite
{
    /// <summary>
    /// Below this, a thread costs more to start than its rows cost to generate.
    /// </summary>
    /// <remarks>
    /// Threads are cheaper than the processes Python needs, but a worker still builds its columns
    /// and loads its packs before it renders anything.
    /// </remarks>
    public const int MinRows = 100_000;

    /// <summary>The most rows one block of a split run holds.</summary>
    /// <remarks>
    /// Small enough that a few blocks per worker waiting for their turn stay a few megabytes even
    /// for long records (an HL7 message is about 3 KB a row), large enough that handing one over
    /// costs nothing next to rendering it.
    /// </remarks>
    public const int StreamBlockRows = 1_000;

    /// <summary>
    /// How many blocks each worker gets, at least, when the run is small enough that full-size
    /// blocks would leave some workers with one or none.
    /// </summary>
    private const int BlocksPerJob = 8;

    /// <summary>
    /// How many blocks per worker may be finished and waiting for their turn. Enough that a worker
    /// whose block came out slow does not stall the others; few enough that what waits stays small.
    /// </summary>
    private const int BlocksAheadPerJob = 4;

    /// <summary>One worker per core bar one, so the machine stays usable while a run is going.</summary>
    public static int DefaultWorkers() => Math.Max(1, Environment.ProcessorCount - 1);

    /// <summary>
    /// How many workers to actually use.
    /// </summary>
    /// <remarks>
    /// Safe to decide from the hardware because the worker count NEVER changes the output — unlike
    /// the engine, which has to be chosen from the config.
    /// </remarks>
    public static int ResolveWorkers(int? asked, bool canSplit, int count)
    {
        if (asked is not null)
        {
            return canSplit ? Math.Max(1, asked.Value) : 1;
        }

        return !canSplit || count < MinRows ? 1 : DefaultWorkers();
    }

    /// <summary>Whether this run can be split at all.</summary>
    /// <remarks>
    /// Engine 1 holds the whole run and has nothing to split. Everything else resolves a row
    /// from its own number — that is what the seekable generator buys — EXCEPT <c>uniq="true"</c>
    /// on a sequence, which rearranges the generators inside one compound column: a worker
    /// resolving a row on its own cannot reproduce that. A counter asks for no arrangement, so it
    /// splits like any other column; on an <c>http</c> column only a worker that sees every answer
    /// of the service can tell a repeat.
    /// <para>
    /// An env-level <c>&lt;uniq&gt;</c> group is not in that class and used to be excluded
    /// anyway, because this asked for engine 2 and every uniq routes to engine 3. It splits now:
    /// the coordinator works the arrangement out once and hands it to the workers.
    /// </para>
    /// <para>
    /// A config that calls a web service and counts a group's rows from the first one stays on one
    /// thread as well — see <see cref="HttpGroups"/>.
    /// </para>
    /// </remarks>
    public static bool CanSplit(Config config, DataPacks packs)
    {
        if (EngineRouter.Resolve(config, packs) == 1)
        {
            return false;
        }

        foreach (SequenceSpec spec in config.Sequences)
        {
            if (UniqShape.NeedsColumn(spec) || (spec.Uniq && spec.Gen?.Type == "http"))
            {
                return false;
            }
        }

        if (HttpGroups.CountsRowsBesideHttp(config))
        {
            return false;
        }

        // An `each=` assertion does not block the split. The row it names is a statement about the
        // whole run, and it stays one: each worker checks its own blocks in order, and the run
        // reports the EARLIEST block's failure, which is the row one thread stops on (see
        // BlockQueue). It used to keep the run on one thread, which cost three to five times the
        // time for a check that costs a few percent.
        return true;
    }

    /// <summary>How a split run is cut: blocks of <c>Size</c> rows, <c>Blocks</c> of them.</summary>
    public readonly record struct BlockPlan(int Size, int Blocks);

    /// <summary>
    /// Cut <c>[0, count)</c> into blocks for <paramref name="jobs"/> workers — the rule
    /// <c>fixtures/cross-language/block-plan.json</c> pins for every implementation.
    /// </summary>
    /// <remarks>
    /// The block size is never above <see cref="StreamBlockRows"/>, and smaller on a short run so
    /// that every worker still gets several blocks — which is also what lets a test of a few hundred
    /// rows reach the seams a run of millions has. With <paramref name="align"/> above 1 the size is
    /// a whole number of <paramref name="align"/> rows, so every seam falls on a batch boundary and
    /// no http batch is fetched by two workers.
    /// </remarks>
    public static BlockPlan PlanBlocks(int count, int jobs, int align = 1)
    {
        long unit = Math.Max(1, align);
        long perJob = (long)Math.Max(1, jobs) * BlocksPerJob;
        long wanted = Math.Min(StreamBlockRows, Math.Max(1, (count + perJob - 1) / perJob));
        long size = (wanted + unit - 1) / unit * unit;
        long blocks = Math.Max(1, (count + size - 1) / size);
        return new BlockPlan((int)Math.Min(int.MaxValue, size), (int)blocks);
    }

    /// <summary>Rows <c>[Start, End)</c> of block <paramref name="b"/>.</summary>
    public static (int Start, int End) BlockSpan(BlockPlan plan, int count, int b) =>
        ((int)Math.Min(count, (long)b * plan.Size), (int)Math.Min(count, (b + 1L) * plan.Size));

    /// <summary>
    /// Render the whole run into <paramref name="target"/> using <paramref name="workers"/> threads.
    /// </summary>
    /// <remarks>
    /// Beside the destination and moved over it only once the last block is in (see
    /// <see cref="Output.AtomicFile"/>), so a run that fails leaves the file as it found it.
    /// </remarks>
    /// <param name="packsFor">
    /// Builds a fresh <see cref="DataPacks"/> for a worker — see the note about caches above.
    /// </param>
    public static void WriteFile(
        Config config,
        Func<DataPacks> packsFor,
        long nowMillis,
        string? baseDir,
        string target,
        int workers,
        int count,
        Progress? onProgress = null,
        bool exactUniq = false,
        bool named = false,
        IReadOnlyDictionary<string, Dictionary<int, List<string>>>? given = null)
    {
        using Output.AtomicFile file = Output.AtomicFile.Open(target);
        // No byte-order mark: the output is data another program reads, and a single thread
        // writes none either.
        var writer = new StreamWriter(file.Stream, new UTF8Encoding(false), 1 << 16, leaveOpen: true);
        WriteTo(
            config, packsFor, nowMillis, baseDir, writer, workers, count, onProgress, exactUniq,
            named, given);
        writer.Flush();
        file.Commit();
    }

    /// <summary>
    /// Render the whole run into <paramref name="output"/> using <paramref name="workers"/>
    /// threads, block by block in order as the blocks are made.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The output is written to as the run goes, so a pipe gets its first rows while the rest are
    /// still being made, and nothing goes to disk on the way. A failing row stops the run where one
    /// thread stops: every row before it is in <paramref name="output"/>, which is not flushed or
    /// closed — it belongs to the caller — and the error is the one a single thread raises.
    /// </para>
    /// <para>
    /// <see cref="ExactUniq.RepairNeeded"/> comes only from working out a <c>&lt;uniq&gt;</c>
    /// arrangement, which is done before the first block is written: a caller that catches it and
    /// writes the run on one thread instead finds <paramref name="output"/> untouched.
    /// </para>
    /// </remarks>
    public static void WriteTo(
        Config config,
        Func<DataPacks> packsFor,
        long nowMillis,
        string? baseDir,
        TextWriter output,
        int workers,
        int count,
        Progress? onProgress = null,
        bool exactUniq = false,
        bool named = false,
        IReadOnlyDictionary<string, Dictionary<int, List<string>>>? given = null)
    {
        // Can the uniq groups cover the count at all? Asked here as Engines.Run asks it for one
        // thread, because this path never goes through there. Without it a group that cannot
        // produce a billion distinct rows was not refused in milliseconds: the arrangement below
        // went looking for them, and filled the disk with fingerprint piles first.
        MemoryEngine.CheckEnvUniqCapacity(config, count);
        IReadOnlyDictionary<string, Dictionary<int, List<string>>> uniqPlan =
            PlanUniq(config, packsFor, nowMillis, baseDir, onProgress, exactUniq, named, given);
        // Seams on http batch boundaries, so no batch is fetched by two workers.
        BlockPlan plan = PlanBlocks(count, workers, Tdcv2.Generators.HttpColumn.Alignment(config));
        int jobs = Math.Max(1, Math.Min(workers, plan.Blocks));
        var queue = new BlockQueue(plan.Blocks, jobs * BlocksAheadPerJob, jobs);

        var threads = new Thread[jobs];
        for (int k = 0; k < jobs; k++)
        {
            int offset = k;
            threads[k] = new Thread(() => RenderBlocks(
                config, packsFor, nowMillis, baseDir, exactUniq, uniqPlan, plan, count, jobs, offset,
                queue))
            {
                IsBackground = true,
                Name = "tdcv2 worker " + k.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
        }

        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        try
        {
            // Without this a split run said nothing until the moment it ended — and above a
            // hundred thousand rows the command line chooses to split by itself. Counted where the
            // rows are WRITTEN, so the figure only rises and is the file's, not one worker's; about
            // two hundred reports, as one thread makes.
            int step = Math.Max(1, count / 200);
            int reported = 0;
            onProgress?.Invoke("render", 0, count);
            queue.WriteAll(output, b =>
            {
                int done = BlockSpan(plan, count, b).End;
                if (onProgress is not null && (done - reported >= step || done == count))
                {
                    reported = done;
                    onProgress("render", done, count);
                }
            });
        }
        finally
        {
            // Every worker has either finished or been told to stop, and stops within a row: the
            // run is not over while one of them may still be loading packs or asking a service.
            foreach (Thread thread in threads)
            {
                thread.Join();
            }
        }
    }

    /// <summary>
    /// The env-level <c>&lt;uniq&gt;</c> arrangements, worked out ONCE, before a single worker exists.
    /// </summary>
    /// <remarks>
    /// Empty for the configs that have no env-level group, which is most of them, and then this
    /// costs nothing. <paramref name="given"/> is for a caller that already holds one, and for the
    /// test that proves the workers actually OBEY it: told something false, the run has to come
    /// out different, or the arrangement was never used.
    /// </remarks>
    private static IReadOnlyDictionary<string, Dictionary<int, List<string>>> PlanUniq(
        Config config,
        Func<DataPacks> packsFor,
        long nowMillis,
        string? baseDir,
        Progress? onProgress,
        bool exactUniq,
        bool named,
        IReadOnlyDictionary<string, Dictionary<int, List<string>>>? given)
    {
        var uniqPlan = new Dictionary<string, Dictionary<int, List<string>>>(StringComparer.Ordinal);
        if (given is not null)
        {
            foreach (KeyValuePair<string, Dictionary<int, List<string>>> entry in given)
            {
                uniqPlan[entry.Key] = entry.Value;
            }
        }
        else if (config.EnvUniqGroups.Count > 0)
        {
            try
            {
                StreamEngine.PlanUniq(
                    config, packsFor(), nowMillis, baseDir, exactUniq, onProgress,
                    (label, moved) => uniqPlan[label] = moved);
            }
            catch (ExactUniq.RepairNeeded e)
            {
                // The named refusal (and the past-the-fallback-cap one) must not change wording
                // just because the run went parallel; the single-threaded path words both in
                // DiskEngine.
                DiskEngine.RefuseIfItMust(e, config.Count, named);
                throw;
            }
        }

        return uniqPlan;
    }

    /// <summary>
    /// One worker: build the engine once, then render blocks <paramref name="offset"/>,
    /// <paramref name="offset"/> + <paramref name="stride"/>, … in order and hand each one over.
    /// </summary>
    private static void RenderBlocks(
        Config config,
        Func<DataPacks> packsFor,
        long nowMillis,
        string? baseDir,
        bool exactUniq,
        IReadOnlyDictionary<string, Dictionary<int, List<string>>> uniqPlan,
        BlockPlan plan,
        int count,
        int stride,
        int offset,
        BlockQueue queue)
    {
        int b = offset;
        try
        {
            // Built once: the packs and the columns are the expensive half, and every block reads
            // the same ones. The blocks this worker owns go with it, so an http column reads ahead
            // into this worker's blocks and never into another's.
            StreamEngine.BlockRenderer engine = StreamEngine.ForBlocks(
                config, packsFor(), nowMillis, baseDir, exactUniq, uniqPlan, plan, stride, offset);
            for (; b < plan.Blocks; b += stride)
            {
                if (!queue.WaitForTurn(b))
                {
                    return;
                }

                (int start, int end) = BlockSpan(plan, count, b);
                var text = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
                int block = b;
                try
                {
                    // Asked between rows: once an earlier block has failed, or the writer has
                    // stopped, nothing this worker renders can reach the output.
                    engine.Render(text, start, end, () => queue.Abandoned(block));
                }
                catch (FirstFailure.SupersededByEarlierRange)
                {
                    return;
                }
                catch (Exception e)
                {
                    // A row failed — its own assertion, or anything else. The engine hands each
                    // record over whole and never the failing one, so what is in `text` is every
                    // whole row before it: written in its turn, as one thread would have.
                    queue.Hand(b, text.ToString(), e);
                    return;
                }

                queue.Hand(b, text.ToString());
            }
        }
        catch (Exception e)
        {
            // The engine refused to build — the same refusal for every worker, so the earliest
            // block's is what the run reports, before a single row, as one thread reports it.
            queue.Hand(b, "", e);
        }
        finally
        {
            queue.WorkerDone();
        }
    }
}
