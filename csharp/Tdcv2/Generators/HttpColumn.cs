using Tdcv2.Format;
using System.Runtime.CompilerServices;

namespace Tdcv2.Generators;

/// <summary>
/// One <c>&lt;gen type="http"&gt;</c> as a column of the run, fetched batch by batch.
/// </summary>
/// <remarks>
/// The rule <c>http</c> runs on: the column is cut into batches of <c>batch=</c> rows, numbered by
/// the ABSOLUTE row of the run — batch k is rows [k·N, (k+1)·N). Wherever the generator sits — a
/// sequence of its own, a <c>parent=</c> child, a <c>&lt;mix&gt;</c> case, a field — row i reads
/// answer i, and the service is asked only for the batches somebody reads.
///
/// The in-memory engine asks for a whole column of rows at once; a reader walking row by row finds
/// the batch already fetched or on the wire. Memory holds a few batches, never the column.
///
/// <c>parallel=</c> is how many batches may be on the wire together. The default, 1, still overlaps
/// the network with the engine's own work: the next batch is requested the moment the current one
/// arrives, while its rows are written.
///
/// Mirrors <c>typescript/src/generators/http-column.ts</c>.
/// </remarks>
public sealed class HttpColumn
{
    /// <summary>Rows per request when <c>batch=</c> is absent — see the TypeScript twin.</summary>
    public const int DefaultBatch = 10_000;

    /// <summary>Everything one http generator needs, resolved once per run.</summary>
    public sealed record Spec(
        string Sequence,
        string Src,
        string? InName,
        string Seed,
        string? Secret,
        HttpGen.OnErrorMode OnError,
        long TimeoutMs,
        int Batch,
        int Parallel);

    /// <summary>A failed batch, worded for the reader — the sequence, the service and the rows.</summary>
    public sealed class ColumnException : Exception
    {
        internal ColumnException(string message, Exception inner) : base(message, inner)
        {
        }
    }

    private sealed record InFlight(Task<IReadOnlyList<string>> Task, int Offset, int Count);

    private readonly Spec _spec;
    private readonly int _total;
    private readonly int _batches;
    private readonly Dictionary<int, InFlight> _inFlight = new();
    private readonly LinkedList<(int K, IReadOnlyList<string> Values)> _answered = new();
    private readonly int _keep;
    private readonly Func<(int Start, int End)?> _span;
    private readonly Func<(int Size, int Stride, int Offset)?> _blocks;

    /// <summary>Where answers go when the column is read more than once; null otherwise.</summary>
    private readonly KeptAnswers? _kept;

    public HttpColumn(Spec spec, int total, Func<(int Start, int End)?>? span = null)
        : this(spec, total, span, null, null)
    {
    }

    private HttpColumn(
        Spec spec,
        int total,
        Func<(int Start, int End)?>? span,
        Func<(int Size, int Stride, int Offset)?>? blocks,
        KeptAnswers? kept)
    {
        _kept = kept;
        // A batch ends where the rows do: nothing past the run is asked for or kept.
        int most = Math.Max(1, total);
        spec = spec with { Batch = Math.Min(spec.Batch, most), Parallel = Math.Min(spec.Parallel, most) };
        _spec = spec;
        _total = total;
        // The rows this run writes, when a worker writes only some of them; null for the whole run.
        _span = span ?? (() => null);
        _blocks = blocks ?? (() => null);
        _batches = (int)(((long)total + spec.Batch - 1) / spec.Batch);
        // The batch being read, the one before it (a reader may look one row back across the
        // seam) and everything already on the wire.
        _keep = spec.Parallel + 2;
    }

    /// <summary>The answer for one absolute row.</summary>
    public string ValueAt(int row, Func<int, string> inputAt)
    {
        int size = _spec.Batch;
        int k = row / size;
        var ahead = new List<int>();
        for (int j = k + 1; j < Math.Min(k + _spec.Parallel, _batches); j++)
        {
            ahead.Add(j);
        }

        IReadOnlyList<string> values = Batch(k, k + 1, ahead, inputAt);
        int at = row - k * size;
        return at < values.Count ? values[at] : "";
    }

    /// <summary>
    /// The answers for these absolute rows, in the order given. Only the batches holding them are
    /// requested, in ascending order, each exactly once.
    /// </summary>
    public IReadOnlyList<string> ValuesAt(IReadOnlyList<int> rows, Func<int, string> inputAt)
    {
        int size = _spec.Batch;
        List<int> needed = rows.Select(row => row / size).Distinct().OrderBy(k => k).ToList();
        var byBatch = new Dictionary<int, IReadOnlyList<string>>();
        for (int i = 0; i < needed.Count; i++)
        {
            int k = needed[i];
            int? next = i + 1 < needed.Count ? needed[i + 1] : null;
            int end = Math.Min(i + _spec.Parallel, needed.Count);
            List<int> ahead = needed.GetRange(Math.Min(i + 1, end), end - Math.Min(i + 1, end));
            byBatch[k] = Batch(k, next, ahead, inputAt);
        }

        var output = new string[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            int k = rows[i] / size;
            IReadOnlyList<string> values = byBatch.GetValueOrDefault(k) ?? Array.Empty<string>();
            int at = rows[i] - k * size;
            output[i] = at < values.Count ? values[at] : "";
        }

        return output;
    }

    private IReadOnlyList<string> Batch(
        int k, int? next, IReadOnlyList<int> ahead, Func<int, string> inputAt)
    {
        foreach ((int at, IReadOnlyList<string> values) in _answered)
        {
            if (at == k)
            {
                return values;
            }
        }

        // Answered once already and kept: read back, never asked again.
        IReadOnlyList<string>? back = _kept?.Read(k);
        if (back is not null)
        {
            Remember(k, back);
            return back;
        }

        // The batch being read always goes out — the limit governs what is sent AHEAD, not what
        // the reader is waiting for.
        Send(k, true, inputAt);
        foreach (int j in ahead)
        {
            Send(j, false, inputAt);
        }

        if (!_inFlight.Remove(k, out InFlight? flight))
        {
            return Array.Empty<string>();
        }

        IReadOnlyList<string> answer = Answer(flight);
        _kept?.Write(k, answer);
        Remember(k, answer);
        if (next is int n && n < _batches)
        {
            Send(n, false, inputAt);
        }

        return answer;
    }

    private void Send(int k, bool needed, Func<int, string> inputAt)
    {
        if (k < 0 || k >= _batches || _inFlight.ContainsKey(k) || _answered.Any(a => a.K == k))
        {
            return;
        }

        if (_kept is not null && _kept.Has(k))
        {
            return;
        }

        // Read-ahead stays inside this worker's rows: a batch outside them belongs to another
        // worker, and asking for it here would send it twice.
        if (!needed && !InSpan(k))
        {
            return;
        }

        // Never more than `parallel` out at once: a service that is not safe to call concurrently
        // gets exactly one request at a time under the default.
        if (!needed && _inFlight.Count >= _spec.Parallel)
        {
            return;
        }

        int offset = k * _spec.Batch;
        int count = Math.Min(_spec.Batch, _total - offset);
        string[]? inputs = null;
        if (_spec.InName is not null)
        {
            inputs = new string[count];
            for (int i = 0; i < count; i++)
            {
                inputs[i] = inputAt(offset + i);
            }
        }

        Spec spec = _spec;
        int total = _total;
        var task = Task.Run(() => HttpGen.Fetch(
            spec.Src, count, offset, total, inputs, spec.Seed, spec.OnError, spec.TimeoutMs,
            spec.Secret));
        _inFlight[k] = new InFlight(task, offset, count);
    }

    /// <summary>Wait for a batch, naming its rows in a failure when the column has several.</summary>
    private IReadOnlyList<string> Answer(InFlight flight)
    {
        try
        {
            return flight.Task.GetAwaiter().GetResult();
        }
        catch (HttpGen.ServiceException e)
        {
            string where = _batches > 1
                ? $" (rows {flight.Offset}–{flight.Offset + flight.Count - 1})"
                : "";
            throw new ColumnException(
                $"http service for sequence \"{_spec.Sequence}\" at {e.Url}{where} {e.Message}", e);
        }
    }

    private void Remember(int k, IReadOnlyList<string> values)
    {
        _answered.AddLast((k, values));
        while (_answered.Count > _keep)
        {
            _answered.RemoveFirst();
        }
    }

    /// <summary>Whether batch <paramref name="k"/> holds rows this worker writes.</summary>
    /// <remarks>
    /// Under a split run a worker owns blocks, not one range: blocks of <c>Size</c> rows are dealt
    /// in turn to <c>Stride</c> workers, and this one writes those whose number leaves
    /// <c>Offset</c> when divided by <c>Stride</c>. <c>Size</c> is a whole number of batches, so
    /// every batch lies in one block.
    /// </remarks>
    private bool InSpan(int k)
    {
        if (_span() is not (int start, int end))
        {
            return true;
        }

        long first = (long)k * _spec.Batch;
        if (first >= end || first + _spec.Batch <= start)
        {
            return false;
        }

        return _blocks() is not (int size, int stride, int offset)
            || first / size % stride == offset;
    }

    /// <summary>Every answer of a column, for a column read more than once.</summary>
    /// <remarks>
    /// <c>uniq="true"</c> on an http column reads every answer to check them, then reads them again
    /// to write the rows; and a <c>Tdc</c> may be read any number of times. A column holds only its
    /// last few batches, and the service must be asked once — a second request costs its time and,
    /// from a service that does not answer alike twice, gives rows other than the ones already
    /// checked or handed out. So each batch is kept here as it arrives: the first few megabytes in
    /// memory, so that a small run needs no file, and the rest on disk. Answers are lines of the
    /// reply, so none holds a newline, and one joins them. The file is deleted when it is closed —
    /// at the latest, when the process ends.
    /// </remarks>
    private sealed class KeptAnswers
    {
        /// <summary>Bytes of a column's answers held in memory before the rest go to a file.</summary>
        private const long InMemory = 4L * 1024 * 1024;

        private FileStream? _file;
        private long _end;
        private long _held;
        private readonly Dictionary<int, byte[]> _small = new();
        private readonly Dictionary<int, (long At, int Length)> _where = new();

        public bool Has(int k) => _small.ContainsKey(k) || _where.ContainsKey(k);

        private static FileStream Open()
        {
            string path = Path.Combine(Path.GetTempPath(), "tdc-http-" + Guid.NewGuid().ToString("N"));
            var file = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                4096,
                FileOptions.DeleteOnClose);
            if (!OperatingSystem.IsWindows())
            {
                // Gone from the folder at once, so a run stopped from outside leaves nothing; an open
                // file is read and written all the same. Windows removes it with the process.
                File.Delete(path);
            }

            return file;
        }

        public void Write(int k, IReadOnlyList<string> values)
        {
            if (Has(k))
            {
                return;
            }

            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(string.Join("\n", values));
            if (_held + bytes.Length <= InMemory)
            {
                _small[k] = bytes;
                _held += bytes.Length;
                return;
            }

            _file ??= Open();
            _file.Position = _end;
            _file.Write(bytes, 0, bytes.Length);
            _where[k] = (_end, bytes.Length);
            _end += bytes.Length;
        }

        public IReadOnlyList<string>? Read(int k)
        {
            if (_small.TryGetValue(k, out byte[]? held))
            {
                return System.Text.Encoding.UTF8.GetString(held).Split('\n');
            }

            if (_file is null || !_where.TryGetValue(k, out (long At, int Length) place))
            {
                return null;
            }

            var bytes = new byte[place.Length];
            _file.Position = place.At;
            int read = 0;
            while (read < bytes.Length)
            {
                int got = _file.Read(bytes, read, bytes.Length - read);
                if (got <= 0)
                {
                    break;
                }

                read += got;
            }

            return System.Text.Encoding.UTF8.GetString(bytes).Split('\n');
        }
    }

    /// <summary>Rows per request for one <c>&lt;gen type="http"&gt;</c>'s attributes.</summary>
    public static int BatchOf(IReadOnlyDictionary<string, string> attrs) =>
        ParseCount(attrs.GetValueOrDefault("batch"), DefaultBatch);

    /// <summary>
    /// <c>batch=</c> of every <c>&lt;gen type="http"&gt;</c> in the run, wherever it sits — a
    /// sequence, a field, a part, an <c>if=</c> branch, a <c>&lt;mix&gt;</c> or
    /// <c>&lt;switch&gt;</c> case.
    /// </summary>
    public static List<int> BatchesIn(Tdcv2.Model.Config config) =>
        HttpGens(config).Select(gen => BatchOf(gen.Attrs)).ToList();

    /// <summary>
    /// Each column an <c>http</c> sends as <c>in=</c>, and how many of its rows to keep.
    /// </summary>
    /// <remarks>
    /// A batch reads <c>batch=</c> rows of its input before the line that prints them gets there,
    /// and the input column used to draw each of those rows again when it did: the password a
    /// service hashed was generated twice. Keeping the batch being written, the ones on the wire
    /// and one more is enough for every row to be drawn once.
    /// </remarks>
    public static Dictionary<string, int> InputWindows(Tdcv2.Model.Config config, int rows)
    {
        var windows = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Tdcv2.Model.Gen gen in HttpGens(config))
        {
            string name = (gen.Attrs.GetValueOrDefault("in") ?? "").Trimmed();
            if (name.Length == 0)
            {
                continue;
            }

            long batch = Math.Min(rows, BatchOf(gen.Attrs));
            long kept = Math.Min(rows, ParseCount(gen.Attrs.GetValueOrDefault("parallel"), 1)) + 2L;
            windows[name] = Math.Max(windows.GetValueOrDefault(name), (int)Math.Min(rows, batch * kept));
        }

        return windows;
    }

    /// <summary>Every <c>&lt;gen type="http"&gt;</c> in the run, wherever it sits.</summary>
    private static List<Tdcv2.Model.Gen> HttpGens(Tdcv2.Model.Config config)
    {
        var gens = new List<Tdcv2.Model.Gen>();
        foreach (Tdcv2.Model.SequenceSpec spec in config.Sequences)
        {
            CollectGen(spec.Gen, gens);
            foreach (Tdcv2.Model.Field field in spec.Fields ?? Array.Empty<Tdcv2.Model.Field>())
            {
                CollectGen(field.Gen, gens);
            }

            foreach (Tdcv2.Model.Item item in spec.Items ?? Array.Empty<Tdcv2.Model.Item>())
            {
                CollectGen(item.Gen, gens);
                CollectGen(item.Field?.Gen, gens);
            }

            foreach (Tdcv2.Model.Branch branch in spec.Branches ?? Array.Empty<Tdcv2.Model.Branch>())
            {
                CollectGen(branch.Gen, gens);
            }

            CollectMix(spec.Mix, gens);
            CollectSwitch(spec.SwitchSpec, gens);
        }

        return gens;
    }

    private static void CollectGen(Tdcv2.Model.Gen? gen, List<Tdcv2.Model.Gen> gens)
    {
        if (gen is { Type: "http" } http)
        {
            gens.Add(http);
        }
    }

    private static void CollectCase(Tdcv2.Model.Case? c, List<Tdcv2.Model.Gen> gens)
    {
        foreach (Tdcv2.Model.CasePart part in c?.Parts ?? Array.Empty<Tdcv2.Model.CasePart>())
        {
            CollectGen(part.Gen, gens);
            CollectMix(part.Mix, gens);
            CollectSwitch(part.SwitchSpec, gens);
        }
    }

    private static void CollectMix(Tdcv2.Model.Mix? mix, List<Tdcv2.Model.Gen> gens)
    {
        foreach (Tdcv2.Model.Case c in mix?.Cases ?? Array.Empty<Tdcv2.Model.Case>())
        {
            CollectCase(c, gens);
        }
    }

    private static void CollectSwitch(Tdcv2.Model.Switch? sw, List<Tdcv2.Model.Gen> gens)
    {
        if (sw is null)
        {
            return;
        }

        foreach (Tdcv2.Model.SwitchEntry entry in sw.Entries)
        {
            CollectCase(entry.Value, gens);
        }

        CollectCase(sw.Fallback, gens);
    }

    /// <summary>
    /// The row count a parallel split must fall on so no batch of any http column straddles two
    /// workers: the least common multiple of <see cref="BatchesIn"/>, or 1 when nothing calls a
    /// service. Straddling would send the seam's batch twice.
    /// </summary>
    public static int Alignment(Tdcv2.Model.Config config)
    {
        long lcm = 1;
        foreach (int size in BatchesIn(config))
        {
            lcm = lcm / (long)System.Numerics.BigInteger.GreatestCommonDivisor(lcm, size) * size;
            if (lcm > int.MaxValue)
            {
                return int.MaxValue;
            }
        }

        return (int)lcm;
    }

    internal static int ParseCount(string? raw, int fallback)
    {
        if (raw is null)
        {
            return fallback;
        }

        string text = raw.Trimmed();
        if (text.Length == 0 || !text.All(c => c is >= '0' and <= '9'))
        {
            return fallback;
        }

        // Digits only, so what does not fit is past every run.
        if (!int.TryParse(text, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int n))
        {
            return int.MaxValue;
        }

        return n > 0 ? n : fallback;
    }

    /// <summary>
    /// The http columns of one run, one per generator and column, made on first use and kept — so
    /// a reader building one row at a time reads the batches the previous row fetched instead of
    /// asking again.
    /// </summary>
    public sealed class Session
    {
        private readonly string _envSeed;
        private readonly string _baseDir;

        /// <summary>By generator IDENTITY: two generators written alike are still two columns.</summary>
        private readonly ConditionalWeakTable<object, Dictionary<string, HttpColumn>> _columns = new();

        private (int Start, int End)? _span;
        private (int Size, int Stride, int Offset)? _blocks;

        /// <summary>Keep every answer, because the columns of the run are read more than once.</summary>
        private readonly bool _keepAnswers;

        public Session(string envSeed, string baseDir, bool keepAnswers = false)
        {
            _envSeed = envSeed;
            _baseDir = baseDir;
            _keepAnswers = keepAnswers;
        }

        /// <summary>Read ahead no further than rows <c>[start, end)</c> — the rows this worker writes.</summary>
        public void Restrict(int start, int end) => _span = (start, end);

        /// <summary>
        /// The same, for a worker of a split run that writes only the blocks of
        /// <paramref name="blocks"/> it owns within <c>[start, end)</c>.
        /// </summary>
        public void Restrict(int start, int end, (int Size, int Stride, int Offset) blocks)
        {
            _span = (start, end);
            _blocks = blocks;
        }

        /// <summary>The column for this generator, as <paramref name="sequence"/> reads it.</summary>
        public HttpColumn Column(
            object gen, IReadOnlyDictionary<string, string> attrs, string sequence, int total)
        {
            Dictionary<string, HttpColumn> bySequence = _columns.GetOrCreateValue(gen);
            if (bySequence.TryGetValue(sequence, out HttpColumn? known))
            {
                return known;
            }

            // Resolved per column and never cached: two sequences may sign with two different
            // secrets, and a config naming an unset variable should say so in terms of the
            // sequence the reader wrote.
            string? secretSpec = attrs.GetValueOrDefault("secret");
            string? secret = null;
            if (!Whitespace.IsBlank(secretSpec))
            {
                try
                {
                    secret = HttpGen.ResolveSecret(secretSpec, _baseDir);
                }
                catch (HttpGen.SecretException e)
                {
                    throw new ColumnException(
                        $"http service for sequence \"{sequence}\": {e.Message}", e);
                }
            }

            string? inName = attrs.GetValueOrDefault("in")?.Trimmed();
            var spec = new Spec(
                sequence,
                attrs.GetValueOrDefault("src") ?? "",
                string.IsNullOrEmpty(inName) ? null : inName,
                HttpGen.SeedFor(_envSeed, sequence),
                secret,
                HttpGen.OnError(attrs),
                HttpGen.TimeoutMs(attrs.GetValueOrDefault("timeout")),
                BatchOf(attrs),
                ParseCount(attrs.GetValueOrDefault("parallel"), 1));
            var made = new HttpColumn(
                spec, total, () => _span, () => _blocks, _keepAnswers ? new KeptAnswers() : null);
            bySequence[sequence] = made;
            return made;
        }
    }
}
