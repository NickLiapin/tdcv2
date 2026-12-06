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
/// Each worker builds its own engine from the same config and writes rows <c>[start, stop)</c> to
/// its own temporary file; the caller's file then receives them in order.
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
    /// resolving a row on its own cannot reproduce that.
    /// <para>
    /// An env-level <c>&lt;uniq&gt;</c> group is not in that class and used to be excluded
    /// anyway, because this asked for engine 2 and every uniq routes to engine 3. It splits now:
    /// the coordinator works the arrangement out once and hands it to the workers.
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
            if (spec.Uniq)
            {
                return false;
            }
        }

        // An `each=` assertion does not block the split. The row it names is a statement about the
        // whole run, and it stays one: each worker checks its own range in order, and the run
        // reports the EARLIEST range's failure, which is the row one thread stops on (see
        // FirstFailure). It used to keep the run on one thread, which cost three to five times
        // the time for a check that costs a few percent.
        return true;
    }

    /// <summary>Contiguous, balanced ranges covering <c>[0, count)</c>; the first few get one extra row.</summary>
    /// <remarks>
    /// With <paramref name="align"/> above 1 every seam falls on a multiple of it (the last range
    /// ends at <paramref name="count"/>), balanced in whole units of <paramref name="align"/> rows.
    /// An http column cut into batches of that size then has no batch shared by two workers, so
    /// the service is asked for each batch once.
    /// </remarks>
    public static IReadOnlyList<(int Start, int End)> Shards(int count, int workers, int align = 1)
    {
        long unit = Math.Max(1, align);
        long units = (count + unit - 1) / unit;
        int n = (int)Math.Max(1, Math.Min(workers, Math.Max(1, units)));
        long size = units / n;
        long remainder = units % n;
        var result = new List<(int, int)>(n);
        int start = 0;
        for (int i = 0; i < n; i++)
        {
            int end = (int)Math.Min(count, (start / unit + size + (i < remainder ? 1 : 0)) * unit);
            result.Add((start, end));
            start = end;
        }

        return result;
    }

    /// <summary>
    /// Render the whole run into <paramref name="target"/> using <paramref name="workers"/> threads.
    /// </summary>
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
        // Seams on http batch boundaries, so no batch is fetched by two workers.
        IReadOnlyList<(int Start, int End)> ranges =
            Shards(count, workers, Tdcv2.Generators.HttpColumn.Alignment(config));
        // Worked out ONCE, before a single worker exists. Empty for the configs that have no
        // env-level group, which is most of them, and then this costs one build of the columns.
        //
        // `given` is for a caller that already holds one, and for the test that proves the
        // workers actually OBEY it: told something false, the run has to come out different, or
        // the arrangement was never used.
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
        // One slot per worker, so a later report REPLACES that worker's earlier one instead of
        // being added to it. Reporting deltas would lose ground the moment a report went missing.
        // Without any of this a parallel run said nothing until the moment it ended — and above a
        // hundred thousand rows the command line chooses parallel by itself.
        var rendered = new long[ranges.Count];
        string scratch = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tdcv2-shards-" + Guid.NewGuid().ToString("N"))).FullName;

        try
        {
            var pieces = new string[ranges.Count];
            var pending = new Task[ranges.Count];
            // The earliest range known to have failed: what the run reports, and what tells the
            // workers after it to stop. See FirstFailure.
            var failures = new FirstFailure(ranges.Count);
            for (int i = 0; i < ranges.Count; i++)
            {
                (int start, int end) = ranges[i];
                string piece = Path.Combine(scratch, "part-" + i.ToString(
                    System.Globalization.CultureInfo.InvariantCulture));
                pieces[i] = piece;
                int slot = i;
                Progress? perWorker = onProgress is null
                    ? null
                    : (phase, done, unusedTotal) =>
                    {
                        Interlocked.Exchange(ref rendered[slot], done);
                        long sum = 0;
                        for (int k = 0; k < rendered.Length; k++)
                        {
                            sum += Interlocked.Read(ref rendered[k]);
                        }

                        onProgress("render", (int)sum, count);
                    };
                pending[i] = Task.Run(() =>
                {
                    // No BOM and no trailing newline of its own: the pieces are concatenated, so
                    // anything a writer adds on its own account lands in the middle of the output.
                    using var writer = new StreamWriter(
                        piece, append: false, new UTF8Encoding(false), 1 << 16);
                    try
                    {
                        // Asked between rows: once an earlier range has failed, nothing this
                        // worker renders can reach the output.
                        StreamEngine.RenderRows(
                            config, packsFor(), nowMillis, baseDir, writer, start, end, perWorker,
                            exactUniq, uniqPlan, () => failures.SupersededAt(slot));
                    }
                    catch (Exception e) when (e is not FirstFailure.SupersededByEarlierRange)
                    {
                        // A row failed — its own assertion, or anything else. Said at once, so
                        // the ranges after this one stop instead of finishing for nobody.
                        failures.Claim(slot);
                        throw;
                    }
                });
            }

            try
            {
                Task.WaitAll(pending);
            }
            catch (AggregateException)
            {
                // Read below, in range order rather than in the order the workers failed.
            }

            // A worker's failure is the run's failure, unwrapped so the caller sees the real cause
            // rather than "one or more errors occurred". Which one is not a matter of timing: the
            // EARLIEST range that failed, because that is the row one thread would have stopped
            // on, with the same words. Every range before it finished (any of them could have
            // failed earlier in the file); the ones after it were stopped and are ranked behind it.
            FirstFailure.ThrowEarliest(pending);

            // Moved over the destination only once every piece is in (see Output.AtomicFile).
            using (Output.AtomicFile output = Output.AtomicFile.Open(target))
            {
                foreach (string piece in pieces)
                {
                    using FileStream part = File.OpenRead(piece);
                    part.CopyTo(output.Stream);
                }

                output.Commit();
            }
        }
        finally
        {
            DeleteTree(scratch);
        }
    }

    private static void DeleteTree(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A leftover scratch directory in the system temp folder is not worth failing a
            // finished run.
        }
    }
}
