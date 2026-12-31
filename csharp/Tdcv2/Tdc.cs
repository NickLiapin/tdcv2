using System.Globalization;
using Tdcv2.Engine;
using Tdcv2.Errors;
using Tdcv2.Format;
using Tdcv2.Model;
using Tdcv2.Output;
using Tdcv2.Packs;
using Tdcv2.Parser;
using Tdcv2.Validation;

namespace Tdcv2;

/// <summary>
/// Generate data from a <c>.tdc</c> config.
/// </summary>
/// <remarks>
/// <para>
/// The entry point. Point it at a file or hand it the config as a string, then take the result as
/// text or as rows:
/// </para>
/// <code>
/// var data = new Tdc("users.tdc");
/// Console.WriteLine(data);
///
/// foreach (Tdc.Row row in data.Rows())
/// {
///     Console.WriteLine(row["Gender"]);
/// }
/// </code>
/// <para>
/// Rows are the reason to use the library rather than the command line. A test that asserts on
/// <c>row["Gender"]</c> says what it means; the same test parsing CSV back out of a string spends
/// most of its lines on the parsing.
/// </para>
/// <para>
/// Text output and row output read the same generated values, so the two never disagree. Row output
/// ignores <c>&lt;block&gt;</c> and the wrappers entirely — those describe a file format, and a row
/// has no format.
/// </para>
/// </remarks>
public sealed class Tdc
{
    /// <summary>
    /// What one generated value is assumed to cost, held as a string.
    /// </summary>
    /// <remarks>
    /// A name, a number or a short date lands in the twenty-to-forty byte range once the object
    /// header is counted. The figure is shared with the other four implementations so that a config
    /// refused on one is refused on all of them.
    /// </remarks>
    private const int BytesPerCell = 40;

    /// <summary>What one rendered record is assumed to cost: its literal text plus the values in it.</summary>
    private const int BytesPerRenderedCard = 200;

    /// <summary>
    /// Warn once the estimate reaches this share of the machine's RAM.
    /// </summary>
    /// <remarks>
    /// The run will take a big part of the machine and may lean on swap if anything else is busy,
    /// but it can still finish — so it is worth saying and not worth stopping for.
    /// </remarks>
    private const double WarnRatio = 0.5;

    /// <summary>
    /// Refuse once the estimate reaches this share of the machine's RAM.
    /// </summary>
    /// <remarks>
    /// Headroom below 1.0 leaves room for the operating system, for everything else running, and
    /// for the estimate's own roughness.
    /// </remarks>
    private const double ErrorRatio = 0.9;

    private readonly Config _config;
    private readonly DataPacks _packs;
    private readonly long _nowMillis;
    private readonly string? _baseDir;
    private readonly Progress? _onProgress;
    private readonly Action<string>? _onNote;
    private readonly bool _readOnce;
    private readonly Lazy<IRowSource> _run;

    /// <summary>
    /// Where the packs came from, kept so a parallel write can build one registry per worker.
    /// </summary>
    /// <remarks>
    /// The registry itself cannot be shared: it caches what it loads in a plain dictionary, and
    /// filling one from several threads at once is a data race. Rebuilding needs the same two
    /// inputs the constructor used, so those are what is stored rather than the result.
    /// </remarks>
    private readonly string? _packsDir;
    private readonly IReadOnlyList<string> _dataPaths;

    /// <summary>
    /// Whether the seed was invented here because nothing declared one.
    /// </summary>
    /// <remarks>
    /// Stored rather than inferred from an empty seed: once one is generated the config carries it
    /// like any other, and "is it empty" would then answer no to a question it used to answer yes
    /// to.
    /// </remarks>
    private readonly bool _seedGenerated;

    /// <summary>One record: its sequences, addressable by the names the config gave them.</summary>
    /// <summary>Why a parse failure is the only thing reported.</summary>
    private const string ParseFailedHint =
        "The document did not parse, so the structural and semantic checks were skipped. Fix "
        + "this first — anything they reported would be describing the torn tree, not your config.";

    public sealed class Row
    {
        private readonly IRowSource _source;

        internal Row(IRowSource source, int index)
        {
            _source = source;
            Index = index;
        }

        /// <summary>The 0-based position of this row in the run.</summary>
        public int Index { get; }

        /// <summary>
        /// The value of one sequence on this row.
        /// </summary>
        /// <returns>
        /// <c>null</c> when the sequence does not apply here — a column declared with
        /// <c>parent="Gender.Male"</c> has no value on a female row, and an empty string would claim
        /// it had one that happened to be blank.
        /// </returns>
        public string? this[string sequence] => _source.Value(sequence, Index);

        /// <summary>Every sequence with a value here, in declaration order.</summary>
        public IReadOnlyDictionary<string, string> ToDictionary()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string name in _source.SequenceNames)
            {
                if (_source.Value(name, Index) is { } value)
                {
                    result[name] = value;
                }
            }

            return result;
        }

        /// <summary>
        /// The same row with compound sequences nested.
        /// </summary>
        /// <remarks>
        /// A compound is one thing with parts, so it reads as one entry holding a map rather than as
        /// several sibling entries whose shared prefix the caller has to notice:
        /// <c>row.Nested()["Address"]</c> gives the whole address, keyed by field. A sequence with a
        /// value of its own beside a named part keeps the name for the value, and the part stays
        /// under its full one: <c>row.Nested()["AgeGroup.scheme"]</c>.
        /// </remarks>
        public IReadOnlyDictionary<string, object> Nested()
        {
            var names = new HashSet<string>(_source.SequenceNames, StringComparer.Ordinal);
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> entry in ToDictionary())
            {
                int dot = entry.Key.IndexOf('.');
                if (dot < 0 || names.Contains(entry.Key[..dot]))
                {
                    result[entry.Key] = entry.Value;
                    continue;
                }

                string parent = entry.Key[..dot];
                string field = entry.Key[(dot + 1)..];
                if (result.TryGetValue(parent, out object? existing)
                    && existing is Dictionary<string, string> group)
                {
                    group[field] = entry.Value;
                }
                else
                {
                    result[parent] = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [field] = entry.Value,
                    };
                }
            }

            return result;
        }

        public override string ToString() =>
            "{" + string.Join(", ", ToDictionary().Select(e => $"{e.Key}={e.Value}")) + "}";
    }

    /// <summary>What <see cref="SeedInfo"/> reports: the seed used, and whether the config supplied it.</summary>
    public readonly record struct Seed(string Value, bool Generated);

    /// <summary>Everything a run can be told, for the cases the constructors do not cover.</summary>
    public sealed class Options
    {
        public string? ConfigFile { get; set; }

        public string? ConfigString { get; set; }

        public int? Count { get; set; }

        public string? SeedValue { get; set; }

        public string? Locale { get; set; }

        /// <summary>
        /// The clock, for <c>value="today"</c> and for a birth date's age window.
        /// </summary>
        /// <remarks>
        /// A parameter so a test can pin it; without that a test asserting on a generated date would
        /// pass today and fail tomorrow.
        /// </remarks>
        public long? NowMillis { get; set; }

        /// <summary>Where the data packs live. Defaults to the ones this build can discover.</summary>
        public string? PacksDir { get; set; }

        /// <summary>
        /// Extra folders an <c>@data/…</c> source may name, highest priority last.
        /// </summary>
        /// <remarks>
        /// Layered ON TOP of the discovered packs rather than replacing them: a config that adds one
        /// folder for its own CSVs must not lose every bundled locale by doing so.
        /// </remarks>
        public IReadOnlyList<string> DataPaths { get; set; } = Array.Empty<string>();

        /// <summary>
        /// The folder the config belongs to: a relative <c>src=</c> is read from it, and the
        /// <c>tdcv2.config.json</c> of the project is looked for from it.
        /// </summary>
        /// <remarks>
        /// With a config file it defaults to that file's folder. With a config string there is no
        /// file to be relative to, so the caller says where — and if they do not, the working
        /// directory is the only honest answer left.
        /// </remarks>
        public string? BaseDir { get; set; }

        /// <summary>
        /// Run on one named engine — 1 in memory, 2 streaming, 3 exact on disk.
        /// </summary>
        /// <remarks>
        /// Overrides everything the config says, <see cref="Mode"/> included. Engine 2 throws on a
        /// config it cannot stream. Engine 3 hands a config it cannot build to engine 1, and
        /// <see cref="EngineChoice"/> says so in <c>Downgraded</c>. It refuses in one case: a
        /// <c>&lt;uniq&gt;</c> group too tight for its bounded repair, because running that in
        /// memory would give up the very thing engine 3 was named for. Naming an engine suits a
        /// benchmark; for ordinary use <see cref="Mode"/> says what the run may cost instead.
        /// </remarks>
        public int? Engine { get; set; }

        /// <summary>
        /// Called as the run advances, so a caller with a long run can say more than "working".
        /// </summary>
        /// <remarks>
        /// Phases: <c>uniq-scan</c> (every row's tuple hashed), <c>uniq-sort</c> (piles sorted),
        /// <c>uniq-repair</c> (the tuples that repeat checked and rearranged — usually the longest
        /// of the four on a large run), <c>render</c> (rows written). It is called often — about
        /// two hundred times per phase — so it must be cheap; the command line throttles it to
        /// once a second before writing anything down.
        /// <para>
        /// Within a phase the numbers only ever RISE, and a phase ends at its own total, so a bar
        /// drawn from them never jumps backwards and never stops short of full.
        /// </para>
        /// </remarks>
        public Progress? OnProgress { get; set; }

        /// <summary>
        /// Called with a sentence for the person running the config: no data, no diagnostic.
        /// </summary>
        /// <remarks>
        /// Today it says one thing: that engine 3 handed a <c>&lt;uniq&gt;</c> group too tight for
        /// its bounded repair to the in-memory engine, whose memory grows with the row count — a
        /// run <c>check</c> had called "on disk". It is said at most once per run, however the
        /// output is taken. The library never prints it on its own; the command line puts it on
        /// stderr as a <c>note:</c>.
        /// </remarks>
        public Action<string>? OnNote { get; set; }

        /// <summary>
        /// <c>memory</c> or <c>disk</c> — how much of the run may be held at once.
        /// </summary>
        /// <remarks>
        /// A constraint rather than a choice: the router picks the fastest engine that can honour
        /// it, so a config that turns out to need the whole column still renders correctly. Beaten
        /// by <see cref="Engine"/>, and beats whatever <c>&lt;env&gt;</c> declared.
        /// </remarks>
        public string? Mode { get; set; }

        /// <summary>Only one output will be taken from the object, as the command line takes one.</summary>
        /// <remarks>
        /// The object then does not keep the answers of a web service for the next, and a run that
        /// asks one may be split across threads.
        /// </remarks>
        internal bool ReadOnce { get; set; }
    }

    /// <summary>A config file, everything else from <c>&lt;env&gt;</c>.</summary>
    public Tdc(string configFile)
        : this(new Options { ConfigFile = configFile })
    {
    }

    public Tdc(Options options)
    {
        if (options.ConfigFile is null == (options.ConfigString is null))
        {
            throw new ArgumentException(
                "Tdc needs exactly one of ConfigFile and ConfigString");
        }

        RefuseBadOptions(options);

        Source = options.ConfigString is { } text
            ? PlainText.Of(text)
            : PlainText.Read(options.ConfigFile!);

        TdcParserFacade.Result parsed = TdcParserFacade.Parse(Source);
        if (!parsed.Ok)
        {
            // Thrown as diagnostics rather than as prose so that a caller can render the offending
            // line instead of only quoting the message.
            // The hint goes on the FIRST problem only: it explains why nothing ELSE was reported,
            // and repeating it under every line of a torn document would bury the errors it is
            // introducing. Without it a reader with one unclosed tag sees a single complaint and
            // takes it for the whole story -- the validator never ran.
            throw new TdcDiagnosticException(
                parsed.Problems
                    .Select((p, i) => Diagnostic.ErrorAt(
                        "TDC001", p.Message, i == 0 ? ParseFailedHint : "", p.Line, p.Column))
                    .ToList(),
                Source);
        }

        _baseDir = options.BaseDir is not null
            ? Path.GetFullPath(options.BaseDir)
            : options.ConfigFile is not null
                ? Path.GetDirectoryName(Path.GetFullPath(options.ConfigFile))
                : null;
        _onProgress = options.OnProgress;
        _onNote = options.OnNote;
        _readOnce = options.ReadOnce;

        // A pack directory named outright wins; otherwise the project's own tdcv2.config.json is
        // consulted, so a pack downloaded by any implementation is found by this one. Searched from
        // the CONFIG FILE's folder, not from the shell: a .tdc file belongs to the project it sits
        // in, and running it from one directory up must not quietly lose that project's packs.
        _packsDir = options.PacksDir;
        _dataPaths = options.DataPaths;
        _packs = PacksForWorker();

        // Validate before building. A config the reference refuses must be refused here too, or the
        // two implementations disagree about which configs are legal — which is a portability bug
        // even when every value either of them produces is right.
        // `--count` decides how many rows there will be, so the warnings that are arithmetic
        // over the count have to be about that number and not the one in <env>.
        // The locale comes from outside too: `--locale`, or the project config's for a config that
        // names none. That is the same file the packs came from, so a project that installed `ru`
        // and wrote it down gets Russian without repeating itself in every .tdc.
        string? projectLocale =
            ProjectConfig.Load(_baseDir ?? Directory.GetCurrentDirectory()).Locale;
        IReadOnlyList<Diagnostic> found = Validator.Validate(
            parsed.Tree, _baseDir, _packs, options.Count, options.Locale, projectLocale);
        // A seed given from outside — `--seed`, or the SeedValue option — fixes the file after
        // all, so the config's missing one is no longer news.
        Diagnostics = string.IsNullOrEmpty(options.SeedValue)
            ? found
            : found.Where(d => d.Code != Validator.NoSeedCode).ToList();
        if (Diagnostic.HasErrors(Diagnostics))
        {
            throw new TdcDiagnosticException(Diagnostics, Source);
        }

        _config = ConfigBuilder
            .Build(parsed.Tree, projectLocale)
            .Override(options.Count, options.SeedValue, options.Locale)
            .WithEngineSelection(
                options.Engine?.ToString(CultureInfo.InvariantCulture), options.Mode);

        // Nothing named a seed, so one is invented — and USED, which is the whole point. Leaving it
        // empty would make every seedless run produce the same bytes while SeedInfo reported a
        // random seed of "", advice that reproduces nothing. Randomness here is the reference's
        // behaviour: a seedless run is a different sample each time, and the seed reported beside it
        // is how you get that sample back. Shaped like the reference's String(Math.random()) so the
        // value looks the same whichever implementation printed it.
        _seedGenerated = _config.Seed.Length == 0;
        if (_seedGenerated)
        {
            _config = _config.Override(
                null, Random.Shared.NextDouble().ToString("R", CultureInfo.InvariantCulture), null);
        }

        // Read once, here, rather than per value: a run that straddled midnight would otherwise put
        // two different dates in one file from one "today".
        _nowMillis = options.NowMillis ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Generated once and kept: asking for text and then for rows must not run the generator
        // twice, which would be both slow and — with a generated seed — a different answer.
        _run = new Lazy<IRowSource>(
            () => Engines.Run(
                _config, _packs, _nowMillis, _baseDir, _onProgress, _onNote, !_readOnce),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// The config text this run was built from.
    /// </summary>
    /// <remarks>
    /// Exposed because a diagnostic names a line, and showing that line is what makes the complaint
    /// act on rather than look up.
    /// </remarks>
    public string Source { get; }

    /// <summary>
    /// Anything the config was warned about but not refused for.
    /// </summary>
    /// <remarks>
    /// Errors are thrown from the constructor, so whatever is left here is worth saying and not
    /// worth stopping for.
    /// </remarks>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <summary>The number of records this run produces.</summary>
    public int Count => _config.Count;

    /// <summary>
    /// The seed in effect.
    /// </summary>
    /// <remarks>
    /// <c>Generated</c> is true when the config named no seed, in which case one was invented and
    /// this is the only record of it — worth logging, since re-running without it produces a
    /// different sample.
    /// </remarks>
    public Seed SeedInfo => new(_config.Seed, _seedGenerated);

    /// <summary>
    /// Why no number of threads can split this run, or null when it can be split.
    /// </summary>
    /// <remarks>
    /// For the command line, which says so when a number was typed: a run that was asked to use
    /// eight threads and used one looks slow for no reason the reader can see.
    /// </remarks>
    public string? SplitRefusal()
    {
        if (Engine == 1)
        {
            return "--jobs needs an engine that resolves each row on its own; this config uses the "
                + "in-memory engine";
        }

        if (ParallelWrite.CanSplit(_config, _packs))
        {
            return null;
        }

        return "--jobs can't split this config: " + (_config.Sequences.Any(UniqShape.NeedsColumn)
            ? "the config has uniq=\"true\" on a sequence, which rearranges the generators inside "
                + "one compound column — a worker resolving a row on its own cannot reproduce that"
            : _config.Sequences.Any(spec => spec.Uniq && spec.Gen?.Type == "http")
            ? "the config has uniq=\"true\" on a type=\"http\" sequence, and only a thread that sees "
                + "every answer of the service can tell a repeat"
            : "the config asks a web service and picks rows by something other than a plain list, "
                + "so a worker would ask the service again for every row above its own");
    }

    /// <summary>
    /// Which engine this config runs on: 1 in memory, 2 streaming, 3 exact on disk.
    /// </summary>
    /// <remarks>
    /// Worth exposing because it explains the run's memory profile, and because a config that asked
    /// for disk mode and got engine 1 back is being told something useful — it uses a feature that
    /// has to see the whole column.
    /// </remarks>
    public int Engine => EngineRouter.Resolve(_config, _packs);

    /// <summary>
    /// The engine this config runs on and why, in words — what <c>check</c> prints.
    /// <c>Downgraded</c> says engine 3 was asked for and engine 1 runs the config instead.
    /// </summary>
    public EngineRouter.Choice EngineChoice => EngineRouter.Explain(_config, _packs);

    /// <summary>
    /// TDC342: the config names the streaming engine, and that engine cannot build one of its
    /// columns. Null when the run will not stop there.
    /// </summary>
    /// <remarks>
    /// <c>check</c> named engine 2 for such a config and called it valid, and the run then stopped
    /// with the builder's refusal. The columns are BUILT here to answer, not looked up in a list: a
    /// list would have to be kept in step with every refusal of the builder, and each one missing
    /// from it is a config called valid that does not run. Building costs what it costs the run,
    /// which for this engine is nothing that grows with the rows.
    /// </remarks>
    internal Diagnostic? EngineRefusal()
    {
        if (!EngineRouter.Forced(_config) || Engine != 2)
        {
            return null;
        }

        try
        {
            StreamEngine.BuildOnly(_config, _packs, _nowMillis, _baseDir);
            return null;
        }
        catch (StreamEngine.UnsupportedHere e)
        {
            return Validator.NamedEngineRefuses(TdcParserFacade.Parse(Source).Tree, e.Message);
        }
    }

    /// <summary>
    /// What this run is likely to cost in memory, or <c>null</c> when the answer is "not much".
    /// </summary>
    /// <remarks>
    /// <para>
    /// Worth asking before a large run rather than after: a config that will not fit says so in a
    /// millisecond here, and takes minutes to say so by thrashing. The estimate is deliberately
    /// crude — a cell is assumed to cost about forty bytes and a rendered record about two hundred —
    /// because the decision it informs is "is this the right order of magnitude", not "how many
    /// bytes exactly".
    /// </para>
    /// <para>
    /// It is measured against the machine's TOTAL memory rather than what the operating system calls
    /// free. Modern systems keep RAM busy with caches they hand back the moment a process asks for
    /// it, so the free figure reads far below what a run can actually have and would refuse jobs
    /// that run perfectly well. What bounds a run is what fits in physical memory before it thrashes.
    /// </para>
    /// </remarks>
    /// <param name="materialized">
    /// Whether the whole output will be held as one string, as <see cref="ToString"/> does. A run
    /// written straight to a file or a stream (<see cref="WriteFile(string)"/>,
    /// <see cref="WriteTo(Stream)"/>) does not pay that.
    /// </param>
    public Diagnostic? Preflight(bool materialized = true)
    {
        // A streaming engine holds one row, not the run, so its cost does not grow with count.
        bool streaming = Engine != 1;
        long slots = 4; // _count, _first, _last, _total
        foreach (SequenceSpec spec in _config.Sequences)
        {
            slots += spec.IsCompound && spec.Fields is not null ? spec.Fields.Count : 1;
        }

        long cells = streaming ? slots : (long)_config.Count * slots;
        long estimated = cells * BytesPerCell;
        if (!streaming && materialized)
        {
            estimated += (long)_config.Count * BytesPerRenderedCard;
        }

        long total = TotalMemory();
        double ratio = total > 0 ? (double)estimated / total : double.PositiveInfinity;
        if (ratio < WarnRatio)
        {
            return null;
        }

        string estimatedText = HumanBytes.Format(estimated);
        string totalText = HumanBytes.Format(total);
        return ratio >= ErrorRatio
            ? Diagnostic.Error(
                "TDC201",
                $"estimated memory need (~{estimatedText}) exceeds this machine's RAM "
                + $"({totalText}) — run will likely thrash or crash",
                "Reduce count, split the generation into smaller batches, or switch to disk mode "
                + "(mode=\"disk\") which is bounded-memory.",
                1,
                0)
            : Diagnostic.Warning(
                "TDC200",
                $"estimated memory need (~{estimatedText}) is a large share of this machine's RAM "
                + $"({totalText}) — may lean on swap and slow down",
                "This will still run; for very large datasets mode=\"disk\" keeps memory flat "
                + "regardless of count.",
                1,
                0);
    }

    /// <summary>The whole output as one string.</summary>
    public override string ToString() => _run.Value.Text();

    /// <summary>
    /// Write the output to a file, replacing whatever is there.
    /// </summary>
    /// <remarks>
    /// One thread, because a caller who did not ask for several should not silently get them. The
    /// overload below is where that is asked for.
    /// </remarks>
    public void WriteFile(string target) => WriteFile(target, 1);

    /// <summary>
    /// The same, across <paramref name="workers"/> threads.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Zero means "decide from the machine". The worker count never changes the bytes — a block is
    /// a run of rows and every row is a function of its own number — so it is a speed knob and
    /// nothing else, unlike the engine, which has to be chosen from the config.
    /// </para>
    /// <para>
    /// It applies only to the streaming engine and only to a run big enough to pay for the threads;
    /// anything else writes on one thread, which is a slower answer and never a wrong one. Parquet
    /// is one of those: the file is a single framed container ending in a footer, not a
    /// concatenation of pieces. So is a config that calls a web service, whose answers this object
    /// asks for once and keeps; <c>parallel=</c> on the generator is how many requests may be out
    /// together.
    /// </para>
    /// </remarks>
    public void WriteFile(string target, int workers)
    {
        // A .parquet name asks for the typed binary form. The extension is the whole switch — the
        // same rule the reference and the other ports use — so there is no flag to remember and no
        // second call to make; the columns still come from the named <data> in the block.
        if (target.EndsWith(".parquet", StringComparison.OrdinalIgnoreCase))
        {
            // Beside the destination and moved over it at the end (see Output.AtomicFile).
            using AtomicFile file = AtomicFile.Open(target);
            ParquetOutput.Write(_config, _run.Value, file.Stream, _onProgress);
            file.Commit();
            return;
        }

        // Beside the destination and moved over it at the end (see Output.AtomicFile): a run that
        // stops partway leaves the previous file exactly as it was. It used to open the file
        // before the run was built, so a refusal left it truncated to nothing.
        using AtomicFile atomic = AtomicFile.Open(target);
        WriteTo(atomic.Stream, workers);
        atomic.Commit();
    }

    /// <summary>
    /// Write the output to <paramref name="output"/> as UTF-8 — the bytes <see cref="WriteFile(string)"/>
    /// puts in a file — record by record where the engine streams.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The way to send a large run down a pipe or a socket: a streaming engine hands over one record
    /// at a time, so memory stays flat however many there are, where <see cref="ToString"/> holds the
    /// whole output first. The stream is left open — it belongs to the caller.
    /// </para>
    /// <para>
    /// A run that fails partway has already written every record before the failing one, and they
    /// are flushed to <paramref name="output"/> before the error is thrown: a reader downstream may
    /// be consuming them as they come, and holding back rows it has every right to would make a
    /// failure on row three million look like a failure before row one. Never a part of a record —
    /// each one is handed over whole.
    /// </para>
    /// <para>
    /// One thread, for the reason <see cref="WriteFile(string)"/> gives; the overload below is
    /// where several are asked for.
    /// </para>
    /// </remarks>
    public void WriteTo(Stream output) => WriteTo(output, 1);

    /// <summary>
    /// The same, across <paramref name="workers"/> threads, zero meaning "decide from the machine".
    /// </summary>
    /// <remarks>
    /// The rows still arrive in order and as they are made: the run is cut into small blocks, the
    /// workers render them, and this thread writes each one the moment its turn comes. The bytes are
    /// the ones a single thread writes, failure included — the rows before a failing one, then its
    /// error.
    /// </remarks>
    public void WriteTo(Stream output, int workers)
    {
        // No byte-order mark: the output is data another program reads, and a BOM would be three
        // bytes in front of its first field that the file path never writes.
        var writer = new StreamWriter(output, new System.Text.UTF8Encoding(false), 1 << 16, leaveOpen: true);
        try
        {
            WriteTo(writer, workers);
        }
        catch
        {
            // The error that stopped the run is the news; a sink that also refuses the rows before
            // it (a reader that has gone away) must not replace it with its own complaint.
            try
            {
                writer.Dispose();
            }
            catch (IOException)
            {
            }

            throw;
        }

        writer.Dispose();
    }

    /// <summary>
    /// The same, into a <see cref="TextWriter"/> the caller owns; it is written to and not flushed
    /// or closed.
    /// </summary>
    public void WriteTo(TextWriter output) => WriteTo(output, 1);

    /// <summary>
    /// The same, across <paramref name="workers"/> threads, zero meaning "decide from the machine".
    /// </summary>
    public void WriteTo(TextWriter output, int workers)
    {
        if (WriteSplit(output, workers))
        {
            return;
        }

        // The engine is settled HERE, before the first character goes out. Building the run is
        // where a config the router sent to a streaming engine can be turned away — a construct
        // that needs the whole column, a uniq the bounded repair cannot place — and handed to the
        // in-memory engine instead. Those refusals are raised while the columns are built, never
        // while a row is read, so by the time anything is written the engine that will write
        // every row is the one already chosen: a pipe cannot be told to forget what it was sent.
        IRowSource run = _run.Value;
        run.WriteTo(output);
    }

    /// <summary>
    /// Write the run across several threads when it can be split and the count asks for it; false,
    /// with nothing written, when it is one thread's job.
    /// </summary>
    /// <remarks>
    /// It applies only to the streaming engines and only to a run big enough to pay for the
    /// threads; anything else writes on one thread, which is a slower answer and never a wrong one.
    /// </remarks>
    private bool WriteSplit(TextWriter output, int workers)
    {
        // A config that calls a web service runs ONE worker unless told otherwise: splitting it
        // on its own would hand the service several requests at once, which `parallel=` is the
        // place to allow, not the size of this machine.
        bool asksService = Tdcv2.Generators.HttpColumn.BatchesIn(_config).Count > 0;
        int? asked = workers > 0 ? workers : asksService ? 1 : null;
        // One thread asked for is one thread, whatever the config: no need to ask the router.
        if (asked == 1)
        {
            return false;
        }

        // Each worker asks the service for its own rows, and this object would have to ask again
        // for whatever is read next: other answers than the ones just written, from a service that
        // does not answer alike twice.
        if (asksService && !_readOnce)
        {
            return false;
        }

        int resolved = ParallelWrite.ResolveWorkers(
            asked, ParallelWrite.CanSplit(_config, _packs), _config.Count);
        if (resolved <= 1)
        {
            return false;
        }

        try
        {
            // Which engine the config asks for travels with it: a <uniq> group needs engine 3, and
            // a worker told to build it any other way would answer a different question.
            ParallelWrite.WriteTo(
                _config, PacksForWorker, _nowMillis, _baseDir, output, resolved, _config.Count,
                _onProgress, Engine == 3, EngineRouter.Forced(_config) && Engine == 3);
            return true;
        }
        catch (ExactUniq.RepairNeeded)
        {
            // The bounded repair cannot arrange this run and nothing named an engine: the
            // in-memory engine has to build the table, and it must build it ONCE. Thrown while the
            // arrangement is worked out, before the first block is written, so the one-thread write
            // the caller falls through to starts on an untouched output — instead of every worker
            // taking the fallback separately. A NAMED engine 3 never lands here: the coordinator
            // words its refusal and throws it as its answer. The planning pass that found the
            // tightness kept quiet; the one-thread run takes the fallback, so it is the one that
            // says so — once.
            return false;
        }
    }

    /// <summary>The records one at a time, without building a list of them.</summary>
    /// <summary>
    /// The run as COLUMNS rather than rows, with numbers as numbers.
    ///
    /// A column comes back as a <c>double[]</c> only when EVERY cell in it is a finite
    /// number, and as a <c>string?[]</c> otherwise — the type therefore says which, and a
    /// caller reading a numeric column never has to check for a label hiding in it.
    ///
    /// All-or-nothing on purpose: an array of doubles cannot hold "no value", and filling
    /// the gaps with NaN would put a number nobody generated where a <c>parent=</c> filter
    /// deliberately left nothing.
    ///
    /// Not a way to skip the number-to-string conversion: sequences hold their values as
    /// text, so this parses them. It is for the ergonomics, and for not building the whole
    /// file as one string first.
    /// </summary>
    public IReadOnlyDictionary<string, object> ToColumns()
    {
        IRowSource source = _run.Value;
        for (int i = 0; i < source.Count; i++)
        {
            CheckRow(source, i);
        }

        var out_ = new Dictionary<string, object>();
        foreach (string name in source.SequenceNames)
        {
            var text = new string?[source.Count];
            for (int i = 0; i < source.Count; i++)
            {
                text[i] = source.Value(name, i);
            }

            double[]? numbers = AsFiniteNumbers(text);
            out_[name] = numbers is not null ? numbers : text;
        }

        return out_;
    }

    /// <summary>Every cell as a finite double, or null when even one of them is not.</summary>
    private static double[]? AsFiniteNumbers(string?[] text)
    {
        var out_ = new double[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            double value = text[i] is string cell ? Stats.Numbers.Plain(cell) : double.NaN;
            if (!double.IsFinite(value))
            {
                return null;
            }

            out_[i] = value;
        }

        return out_;
    }

    public IEnumerable<Row> Rows()
    {
        IRowSource source = _run.Value;
        for (int i = 0; i < source.Count; i++)
        {
            CheckRow(source, i);
            yield return new Row(source, i);
        }
    }

    /// <summary>Every record, one at a time — the name the other four implementations use.</summary>
    /// <remarks>
    /// The same sequence <see cref="Rows"/> yields. One vocabulary across five languages is worth
    /// more here than each one's local habit, because this library exists to be used BESIDE the
    /// generator: a reader following an example written in another language should not have to
    /// translate the method names. <see cref="Rows"/> keeps working and is not deprecated.
    /// </remarks>
    public IEnumerable<Row> Iterate() => Rows();

    /// <summary>Every record, materialised — the name the other four implementations use.</summary>
    public IReadOnlyList<Row> ToArray()
    {
        IRowSource source = _run.Value;
        var out_ = new List<Row>(source.Count);
        for (int i = 0; i < source.Count; i++)
        {
            CheckRow(source, i);
            out_.Add(new Row(source, i));
        }

        return out_;
    }

    /// <summary>One record by position — the same as the indexer, under the shared name.</summary>
    public Row GetAt(int index) => this[index];

    /// <summary>One record by position.</summary>
    public Row this[int index]
    {
        get
        {
            IRowSource source = _run.Value;
            if (index < 0 || index >= source.Count)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(index), $"row {index} is outside a run of {source.Count}");
            }

            CheckRow(source, index);
            return new Row(source, index);
        }
    }

    /// <summary>
    /// An <c>&lt;assert each=&gt;</c> holds for every row a reader is handed, or the reader
    /// refuses.
    /// </summary>
    /// <remarks>
    /// The text output always kept this promise; the row and column readers did not.
    /// <c>that=</c> is checked while the run is built, so it stopped every reader, but
    /// <c>each=</c> was checked only in the loop that writes text — so <c>ToArray</c>,
    /// <c>ToColumns</c>, <c>Iterate</c> and <c>GetAt</c> handed back the rows that failed it
    /// without a word. What each reader checks is what it hands back: every row for the whole-run
    /// readers, each row just before it is yielded, and for <c>GetAt</c> the row it returns.
    /// </remarks>
    private void CheckRow(IRowSource source, int index) =>
        Sequence.Assertions.CheckRow(_config, source.Value, source.Has, source.Items, index);

    /// <summary>The declared sequences, in declaration order.</summary>
    public IReadOnlyList<string> SequenceNames => _run.Value.SequenceNames;

    /// <summary>Refuses the option that makes no sense, in the words the other four use.</summary>
    private static void RefuseBadOptions(Options options)
    {
        if (options.Count < 0)
        {
            throw new ArgumentException(
                $"invalid count \"{options.Count}\" — expected a non-negative integer");
        }

        if (options.Engine is < 1 or > 3)
        {
            throw new ArgumentException(
                $"invalid engine \"{options.Engine}\" — expected \"1\" (in-memory), \"2\" (streaming), "
                + "or \"3\" (exact-on-disk)");
        }

        if (options.Mode is not (null or "memory" or "disk"))
        {
            throw new ArgumentException(
                $"invalid mode \"{options.Mode}\" — expected \"memory\" or \"disk\"");
        }
    }

    /// <summary>This machine's RAM, or zero when the runtime will not say.</summary>
    /// <remarks>
    /// The garbage collector's own figure, which is the machine's physical memory — or the
    /// container's limit where there is one, which is the number that actually bounds the run.
    /// </remarks>
    private static long TotalMemory() => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>A registry of its own for one worker, built from the inputs this run was given.</summary>
    private DataPacks PacksForWorker() =>
        _packsDir is not null
            ? new DataPacks(_packsDir)
            : DataPacks.ForProject(_baseDir ?? Directory.GetCurrentDirectory(), _dataPaths);
}
