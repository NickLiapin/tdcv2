package io.github.nickliapin.tdc;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.engine.DiskEngine;
import io.github.nickliapin.tdc.engine.EngineRouter;
import io.github.nickliapin.tdc.engine.MemoryEngine;
import io.github.nickliapin.tdc.engine.RowSource;
import io.github.nickliapin.tdc.engine.StreamEngine;
import io.github.nickliapin.tdc.errors.Diagnostic;
import io.github.nickliapin.tdc.errors.TdcDiagnosticException;
import io.github.nickliapin.tdc.format.PlainText;
import io.github.nickliapin.tdc.lib.Numbers;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.packs.ProjectConfig;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.TdcParserFacade;
import io.github.nickliapin.tdc.validator.Validator;
import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ThreadLocalRandom;

/**
 * Generate data from a {@code .tdc} config.
 *
 * <p>The entry point. Point it at a file or hand it the config as a string, then take the result
 * as text or as rows:
 *
 * <pre>{@code
 * var data = new TDC("users.tdc");
 * System.out.println(data);
 *
 * for (TDC.Row row : data.iterate()) {
 *     System.out.println(row.get("Gender"));
 * }
 * }</pre>
 *
 * <p>Rows are the reason to use the library rather than the command line. A test that asserts on
 * {@code row.get("Gender")} says what it means; the same test parsing CSV back out of a string
 * spends most of its lines on the parsing.
 *
 * <p>Text output and row output read the same generated values, so the two never disagree. Row
 * output ignores {@code <block>} and the wrappers entirely — those describe a file format, and a
 * row has no format.
 */
public final class TDC {

  private final Config config;
  private final String source;
  private final DataPacks packs;

  /**
   * Whether the seed was invented here because nothing declared one.
   *
   * <p>Stored rather than inferred from an empty seed: once one is generated the config carries it
   * like any other, and "is it empty" would then answer no to a question it used to answer yes to.
   */
  private final boolean seedGenerated;

  /**
   * How to build ANOTHER set of packs, identical to this run's.
   *
   * <p>Parallel generation needs one per thread: packs cache what they load in a plain map, and a
   * map filled from several threads at once is a data race that would surface as one wrong value
   * in a hundred million rows.
   */
  private final java.util.function.Supplier<DataPacks> packsFactory;
  private final long nowMillis;
  private final Path baseDir;
  private final io.github.nickliapin.tdc.engine.Progress onProgress;
  private final java.util.function.Consumer<String> onNote;
  /** One output and no more: see {@link Options#readOnce}. */
  private final boolean readOnce;
  private final List<Diagnostic> diagnostics;

  /** A materialized cell, roughly: a short string plus its object header and the slot holding it. */
  private static final int BYTES_PER_CELL = 40;

  /** A rendered record, roughly — enough to notice a run that will not fit. */
  private static final int BYTES_PER_RENDERED_CARD = 200;

  /** Past half the heap the run is worth a word; past nine tenths it is worth stopping for. */
  private static final double WARN_RATIO = 0.5;

  private static final double ERROR_RATIO = 0.9;
  private volatile RowSource rendered;

  /** One record: its sequences, addressable by the names the config gave them. */
  /** Why a parse failure is the only thing reported. */
  private static final String PARSE_FAILED_HINT =
      "The document did not parse, so the structural and semantic checks were skipped. Fix this"
          + " first — anything they reported would be describing the torn tree, not your config.";

  public static final class Row {
    private final RowSource source;
    private final int index;

    private Row(RowSource source, int index) {
      this.source = source;
      this.index = index;
    }

    /**
     * The value of one sequence on this row.
     *
     * @return {@code null} when the sequence does not apply here — a column declared with {@code
     *     parent="Gender.Male"} has no value on a female row, and an empty string would claim it
     *     had one that happened to be blank.
     */
    public String get(String sequence) {
      return source.value(sequence, index);
    }

    /** The 0-based position of this row in the run. */
    public int index() {
      return index;
    }

    /** Every sequence with a value here, in declaration order. */
    public Map<String, String> toMap() {
      Map<String, String> out = new LinkedHashMap<>();
      for (String name : source.sequenceNames()) {
        String value = source.value(name, index);
        if (value != null) {
          out.put(name, value);
        }
      }
      return out;
    }

    /**
     * The same row with compound sequences nested.
     *
     * <p>A compound is one thing with parts, so it reads as one entry holding a map rather than
     * as several sibling entries whose shared prefix the caller has to notice: {@code
     * row.nested().get("Address")} gives the whole address, keyed by field.
     *
     * <p>A sequence with a value of its own beside a named part keeps the name for the value, and
     * the part stays under its full one: {@code row.nested().get("AgeGroup.scheme")}.
     */
    public Map<String, Object> nested() {
      Set<String> names = new HashSet<>(source.sequenceNames());
      Map<String, Object> out = new LinkedHashMap<>();
      Map<String, Map<String, String>> groups = new HashMap<>();
      toMap()
          .forEach(
              (key, value) -> {
                int dot = key.indexOf('.');
                if (dot < 0 || names.contains(key.substring(0, dot))) {
                  out.put(key, value);
                  return;
                }
                String parent = key.substring(0, dot);
                Map<String, String> group =
                    groups.computeIfAbsent(parent, unknown -> new LinkedHashMap<>());
                group.put(key.substring(dot + 1), value);
                out.put(parent, group);
              });
      return out;
    }

    @Override
    public String toString() {
      return toMap().toString();
    }
  }

  /** What {@link #seedInfo()} reports: the seed used, and whether the config supplied it. */
  public record SeedInfo(String seed, boolean generated) {}

  /**
   * Everything a run needs. Exactly one of {@code configFile} and {@code configString} is
   * required; the rest override what {@code <env>} declares.
   */
  public static final class Options {
    private Path configFile;
    private String configString;
    private Integer count;
    private String seed;
    private String locale;
    private Long now;
    private Path packsDir;
    private List<Path> dataPaths = List.of();
    private Path baseDir;
    private Integer engine;
    private String mode;
    private io.github.nickliapin.tdc.engine.Progress onProgress;
    private java.util.function.Consumer<String> onNote;
    private boolean readOnce;

    public Options configFile(Path value) {
      this.configFile = value;
      return this;
    }

    public Options configFile(String value) {
      return configFile(Path.of(value));
    }

    public Options configString(String value) {
      this.configString = value;
      return this;
    }

    public Options count(int value) {
      this.count = value;
      return this;
    }

    public Options seed(String value) {
      this.seed = value;
      return this;
    }

    public Options locale(String value) {
      this.locale = value;
      return this;
    }

    /**
     * The instant "now" means, in milliseconds since the epoch.
     *
     * <p>Worth setting in a test. A config with a date generator reads the clock, so the same
     * seed produces different data tomorrow — pinning the clock is what makes such a test stable
     * for longer than a day.
     */
    public Options now(long epochMillis) {
      this.now = epochMillis;
      return this;
    }

    /** Where the data packs live. Defaults to the packs the library ships with. */
    public Options packsDir(Path value) {
      this.packsDir = value;
      return this;
    }

    /**
     * Extra pack roots, on top of what the project's config already names.
     *
     * <p>The command line's {@code --data-path}. Unlike {@link #packsDir}, which replaces the
     * lookup entirely, these are layered on last — so they shadow the config's roots and the
     * bundled packs without hiding either.
     */
    public Options dataPaths(List<Path> value) {
      this.dataPaths = List.copyOf(value);
      return this;
    }

    /**
     * The folder the config belongs to: a relative {@code src=} resolves against it, and the
     * {@code tdcv2.config.json} of the project is looked for from it.
     *
     * <p>Only needed with {@code configString}: a config read from a file belongs to that file's
     * folder.
     */
    public Options baseDir(Path value) {
      this.baseDir = value;
      return this;
    }

    /**
     * Run on one named engine — 1 in memory, 2 streaming, 3 exact on disk.
     *
     * <p>Overrides everything the config says. NAMING an engine means it refuses rather than
     * quietly running another — including engine 3 on a {@code <uniq>} too tight for its bounded
     * repair, which used to fall back to the in-memory engine without a word, so a benchmark of
     * engine 3 was a benchmark of engine 1. {@code <env mode="disk">} says what the run may COST
     * instead, and a config that says that may still be handed to another engine. Naming one is
     * what makes this useful for a benchmark and wrong for ordinary use.
     */
    public Options engine(int value) {
      this.engine = value;
      return this;
    }

    /**
     * {@code "memory"} or {@code "disk"} — what the run may cost, in place of the config's own
     * {@code mode=} and {@code engine=}. An {@link #engine} named beside it wins.
     */
    public Options mode(String value) {
      this.mode = value;
      return this;
    }

    /**
     * Called as the run advances, so a caller with a long run can say more than "working".
     *
     * <p>Phases: {@code uniq-scan} (every row's tuple hashed), {@code uniq-sort} (piles sorted),
     * {@code uniq-repair} (the tuples that repeat checked and rearranged — usually the longest of
     * the four on a large run), {@code render} (rows written). It is called often — about two
     * hundred times per phase — so it must be cheap; the command line throttles it to once a
     * second before writing anything down.
     *
     * <p>Within a phase the numbers only ever RISE, and a phase ends at its own total, so a bar
     * drawn from them never jumps backwards and never stops short of full.
     */
    public Options onProgress(io.github.nickliapin.tdc.engine.Progress value) {
      this.onProgress = value;
      return this;
    }

    /**
     * Called with a sentence for the person running the config — no data, no diagnostic.
     *
     * <p>Today it says when engine 3 hands a {@code <uniq>} group too tight for its bounded repair
     * to the in-memory engine: a run {@code check} called "on disk" whose memory then grows with
     * the row count. Whether the repair can place every row is known only once the run has tried,
     * so this is the first moment it can be said. The library never prints it; the command line
     * puts it on stderr as a {@code note:}. Called at most once per run, from the thread that
     * builds it.
     */
    public Options onNote(java.util.function.Consumer<String> value) {
      this.onNote = value;
      return this;
    }

    /**
     * Only one output will be taken from the object, as the command line takes one.
     *
     * <p>The object then does not keep the answers of a web service for the next, and a run that
     * asks one may be split across threads. Read again all the same, it asks the service again.
     */
    public Options readOnce() {
      this.readOnce = true;
      return this;
    }

    public TDC build() {
      return new TDC(this);
    }
  }

  public static Options options() {
    return new Options();
  }

  /** A config file, everything else from {@code <env>}. */
  public TDC(String configFile) {
    this(new Options().configFile(configFile));
  }

  public TDC(Path configFile) {
    this(new Options().configFile(configFile));
  }

  private TDC(Options options) {
    if ((options.configFile == null) == (options.configString == null)) {
      throw new IllegalArgumentException(
          "TDC needs exactly one of configFile and configString");
    }
    refuseBadOptions(options);
    String source =
        PlainText.of(
            options.configString != null ? options.configString : read(options.configFile));

    TdcParserFacade.Result parsed = TdcParserFacade.parse(source);
    if (!parsed.ok()) {
      // Thrown as diagnostics rather than as prose so that a caller — the command line above all
      // — can render the offending line instead of only quoting the message.
      // The hint goes on the FIRST problem only: it explains why nothing ELSE was reported, and
      // repeating it under every line of a torn document would bury the errors it is introducing.
      // Without it a reader with one unclosed tag sees a single complaint and takes it for the
      // whole story -- the validator never ran.
      List<Diagnostic> syntax = new ArrayList<>();
      for (TdcParserFacade.SyntaxProblem problem : parsed.problems()) {
        syntax.add(
            Diagnostic.error(
                "TDC001",
                problem.message(),
                syntax.isEmpty() ? PARSE_FAILED_HINT : "",
                problem.line(),
                problem.column()));
      }
      throw new TdcDiagnosticException(syntax, source);
    }
    // A pack directory named outright wins; otherwise the project's own tdcv2.config.json is
    // consulted, so a downloaded pack is found by whichever runtime reads the config next.
    java.nio.file.Path packsRoot = options.packsDir;
    // With a config file, a relative src= is relative to that file. With a config string there
    // is no file to be relative to, so the caller says where — and if they do not, the working
    // directory is the only honest answer left. The project is the one of the same folder.
    Path configDir =
        options.baseDir != null
            ? options.baseDir.toAbsolutePath().normalize()
            : options.configFile != null ? options.configFile.toAbsolutePath().getParent() : null;
    Path projectDir = configDir != null ? configDir : Path.of("").toAbsolutePath();
    List<java.nio.file.Path> extraPaths = options.dataPaths;
    this.packsFactory =
        () ->
            packsRoot != null
                ? new DataPacks(packsRoot)
                : DataPacks.forProject(projectDir, extraPaths);
    this.packs = packsFactory.get();

    // Validate before building. A config the reference refuses must be refused here too, or the
    // two implementations disagree about which configs are legal — which is a portability bug
    // even when every value either of them produces is right.
    // `--count` decides how many rows there will be, so the warnings that are arithmetic over
    // the count have to be about that number and not the one in <env>.
    // The locale comes from outside too: `--locale`, or the project config's for a config that names
    // none. That is the same file the packs came from, so a project that installed `ru` and wrote it
    // down gets Russian without repeating itself in every .tdc.
    String projectLocale = ProjectConfig.load(projectDir).locale();
    List<Diagnostic> problems =
        new ArrayList<>(
            Validator.validate(
                parsed.tree(),
                configDir,
                packs,
                options.count == null ? null : Long.valueOf(options.count.longValue()),
                options.locale,
                projectLocale));
    // A seed given from outside — `--seed`, or the `seed` option — fixes the file after all, so
    // the config's missing one is no longer news.
    if (options.seed != null && !options.seed.isEmpty()) {
      problems.removeIf(d -> Validator.NO_SEED_CODE.equals(d.code()));
    }
    if (Diagnostic.hasErrors(problems)) {
      throw new TdcDiagnosticException(problems, source);
    }
    this.diagnostics = problems;
    this.source = source;

    Config built =
        ConfigBuilder.build(parsed.tree(), projectLocale)
            .override(options.count, options.seed, options.locale);
    Config chosen =
        built.withEngineSelection(
            options.engine == null ? null : String.valueOf(options.engine), options.mode);

    // Nothing named a seed, so one is invented — and USED, which is the whole point. Leaving it
    // empty would make every seedless run produce the same bytes while seedInfo() reported a random
    // seed of "", advice that reproduces nothing. Randomness here is the reference's behaviour: a
    // seedless run is a different sample each time, and the seed reported beside it is how you get
    // that sample back. Shaped like the reference's String(Math.random()) so the value looks the
    // same whichever implementation printed it.
    this.seedGenerated = chosen.seed().isEmpty();
    this.config =
        seedGenerated
            ? chosen.override(null, Double.toString(ThreadLocalRandom.current().nextDouble()), null)
            : chosen;

    // Reading the clock once, here, rather than per value: a run that straddled midnight would
    // otherwise put two different dates in one file from one "today".
    this.nowMillis = options.now != null ? options.now : System.currentTimeMillis();
    this.baseDir = configDir;
    this.onProgress = options.onProgress;
    this.onNote = options.onNote;
    this.readOnce = options.readOnce;
  }

  /** Refuses the option that makes no sense, in the words the other four use. */
  private static void refuseBadOptions(Options options) {
    if (options.count != null && options.count < 0) {
      throw new IllegalArgumentException(
          "invalid count \"" + options.count + "\" — expected a non-negative integer");
    }
    if (options.engine != null && (options.engine < 1 || options.engine > 3)) {
      throw new IllegalArgumentException(
          "invalid engine \""
              + options.engine
              + "\" — expected \"1\" (in-memory), \"2\" (streaming), or \"3\" (exact-on-disk)");
    }
    if (options.mode != null && !List.of("memory", "disk").contains(options.mode)) {
      throw new IllegalArgumentException(
          "invalid mode \"" + options.mode + "\" — expected \"memory\" or \"disk\"");
    }
  }

  /** The whole output as one string. For a run too large to hold, see {@link #writeTo}. */
  @Override
  public String toString() {
    return run().text();
  }

  /**
   * Write the output to a file, replacing whatever is there.
   *
   * <p>On a streaming engine the records go to the file as they are produced, so this is the one
   * call that can write a run larger than the machine's memory. Asking for the same run as a
   * string first would defeat that, so it does not.
   */
  public void writeFile(Path target) {
    writeFile(target, 1);
  }

  /**
   * The same, across {@code workers} threads.
   *
   * <p>Pass 0 for "decide from the machine". The count never changes the bytes — every row is a
   * function of its own number, and the workers' blocks are written in order — so this is a speed
   * knob and nothing else. It applies only to the streaming engine and only to a run big enough to
   * pay for the threads; anything else quietly uses one, which is slower and never wrong.
   *
   * <p>Parquet is written by one thread whatever is asked: its output is a single framed file with
   * a footer, not a concatenation of pieces. So is a config that calls a web service, whose answers
   * this object asks for once and keeps; {@code parallel=} on the generator is how many requests may
   * be out together.
   */
  public void writeFile(Path target, int workers) {
    try {
      // A .parquet name asks for the typed binary form. The extension is the whole switch —
      // there is no flag to remember and no second call to make.
      // Beside the destination and moved over it at the end (see output.AtomicFile): a run that
      // stops partway leaves the previous file exactly as it was.
      if (target.toString().toLowerCase(java.util.Locale.ROOT).endsWith(".parquet")) {
        try (io.github.nickliapin.tdc.output.AtomicFile file =
                io.github.nickliapin.tdc.output.AtomicFile.open(target);
            java.io.OutputStream out = new java.io.BufferedOutputStream(file.stream(), 1 << 16)) {
          io.github.nickliapin.tdc.output.ParquetOutput.write(config, run(), out, onProgress);
          out.flush();
          file.commit();
        }
        return;
      }
      try (io.github.nickliapin.tdc.output.AtomicFile file =
          io.github.nickliapin.tdc.output.AtomicFile.open(target)) {
        if (!writeSplit(file.stream(), workers)) {
          java.io.Writer out =
              new java.io.BufferedWriter(
                  new java.io.OutputStreamWriter(file.stream(), StandardCharsets.UTF_8), 1 << 16);
          run().writeTo(out);
          out.flush();
        }
        file.commit();
      }
    } catch (IOException e) {
      throw new UncheckedIOException("cannot write " + target, e);
    }
  }

  /**
   * Write the output to {@code out} as UTF-8, across {@code workers} threads.
   *
   * <p>Pass 0 for "decide from the machine", as for {@link #writeFile(Path, int)}, and the bytes
   * are the same whatever is passed. A split run writes its blocks in order as they are finished,
   * so a reader at the other end of a pipe has the first records while the rest are still being
   * made, and nothing is held on disk on the way. A run that does not split is written as {@link
   * #writeTo(java.io.Writer)} writes it.
   *
   * <p>Flushed when the run ends, and when a record fails: the complete records before it are with
   * the reader by the time the error reaches the caller. The caller keeps {@code out} and closes
   * it. A failure to write to it arrives as an {@link UncheckedIOException}.
   */
  public void writeTo(java.io.OutputStream out, int workers) {
    if (writeSplit(out, workers)) {
      return;
    }
    writeTo(
        new java.io.BufferedWriter(
            new java.io.OutputStreamWriter(out, StandardCharsets.UTF_8), 1 << 16));
  }

  /**
   * Render across threads into {@code out}, when the run qualifies.
   *
   * @return false, with nothing written, when the run belongs on one thread: too small to pay for
   *     the threads, not splittable, or a uniq the bounded repair cannot arrange
   */
  private boolean writeSplit(java.io.OutputStream out, int workers) {
    int count = config.count();
    boolean asksService =
        !io.github.nickliapin.tdc.generators.HttpColumn.batchesIn(config).isEmpty();
    // Each worker asks the service for its own rows, and this object would have to ask again for
    // whatever is read next: other answers than the ones just written, from a service that does
    // not answer alike twice.
    if (asksService && !readOnce) {
      return false;
    }
    int resolved =
        io.github.nickliapin.tdc.engine.Parallel.resolveWorkers(
            // A config that calls a web service runs ONE worker unless told otherwise: splitting
            // it on its own would hand the service several requests at once, which `parallel=`
            // is the place to allow, not the size of this machine.
            workers > 0
                ? Integer.valueOf(workers)
                : asksService ? Integer.valueOf(1) : null,
            io.github.nickliapin.tdc.engine.Parallel.canSplit(config, packs),
            count);
    if (resolved <= 1) {
      return false;
    }
    try {
      // Which engine the config asks for travels with it: a <uniq> group needs engine 3,
      // and a worker told to build it any other way would answer a different question.
      io.github.nickliapin.tdc.engine.Parallel.write(
          config,
          packsFactory,
          nowMillis,
          baseDir,
          out,
          resolved,
          count,
          onProgress,
          engine() == 3,
          forcedEngine() && engine() == 3);
      return true;
    } catch (io.github.nickliapin.tdc.engine.Parallel.NeedsWholeTable e) {
      // The bounded repair cannot arrange this run and nothing named an engine: the
      // in-memory engine has to build the table, and it must build it ONCE. The caller falls
      // through to the single-threaded write — the same door writeFile(target, 1) uses —
      // instead of letting every worker take the fallback separately. A NAMED engine 3
      // never lands here: the coordinator words its refusal and throws it as its answer.
      // The planning pass learned the run is too tight and kept quiet; run() takes the
      // fallback, so that is where onNote hears of it — once.
      return false;
    }
  }

  /**
   * Write the output to {@code out} — a pipe, a socket, a stream the caller already holds.
   *
   * <p>On a streaming engine the records go out as they are produced, so this, like {@link
   * #writeFile}, can write a run larger than the machine's memory. {@code toString()} cannot: it
   * is the whole run as one value. The engine is settled before the first character is written,
   * a fallback to the in-memory engine included — nothing written to a stream can be taken back,
   * so the choice cannot be left to the middle of the run.
   *
   * <p>{@code out} is flushed when the run ends, and also when a record fails partway through: the
   * complete records before the failure are with the reader by the time the error reaches the
   * caller, so a reader piping the output on already has them. A record is never written in part.
   * The caller keeps {@code out} and closes it. A failure to write to it arrives as an {@link
   * UncheckedIOException}, as it does from {@link #writeFile}.
   */
  public void writeTo(java.io.Writer out) {
    RowSource rows = run();
    try {
      rows.writeTo(out);
    } catch (RuntimeException e) {
      try {
        out.flush();
      } catch (IOException | RuntimeException secondary) {
        // The destination itself may be what failed; the first error is the one worth telling.
        e.addSuppressed(secondary);
      }
      throw e;
    }
    try {
      out.flush();
    } catch (IOException e) {
      throw new UncheckedIOException("cannot write the generated data", e);
    }
  }

  /**
   * Every record, as rows — the name the other four implementations use.
   *
   * <p>The same thing {@link #toList()} returns. One vocabulary across five languages is worth
   * more here than each one's local habit, because this library exists to be used BESIDE the
   * generator: a reader following an example written in another language should not have to
   * translate the method names. {@code toList()} keeps working and is not deprecated.
   */
  public List<Row> toArray() {
    return toList();
  }

  /** Every record, as rows. */
  public List<Row> toList() {
    RowSource result = run();
    List<Row> out = new ArrayList<>(result.count());
    for (int i = 0; i < result.count(); i++) {
      checkRow(result, i);
      out.add(new Row(result, i));
    }
    return Collections.unmodifiableList(out);
  }

  /**
   * The run as COLUMNS rather than rows, with numbers as numbers.
   *
   * <p>A column comes back as a {@code double[]} only when EVERY cell in it is a finite
   * number, and as a {@code String[]} otherwise — the type therefore says which, and a
   * caller reading a numeric column never has to check for a label hiding in it.
   *
   * <p>All-or-nothing on purpose: an array of doubles cannot hold "no value", and filling
   * the gaps with NaN would put a number nobody generated where a {@code parent=} filter
   * deliberately left nothing. A cell with no value is {@code null} in the string form.
   *
   * <p>Not a way to skip the number-to-string conversion: sequences hold their values as
   * text, so this parses them. It is for the ergonomics, and for not building the whole
   * file as one string first.
   */
  public Map<String, Object> toColumns() {
    RowSource result = run();
    for (int i = 0; i < result.count(); i++) {
      checkRow(result, i);
    }
    Map<String, Object> out = new LinkedHashMap<>();
    for (String name : result.sequenceNames()) {
      String[] text = new String[result.count()];
      for (int i = 0; i < result.count(); i++) {
        text[i] = result.value(name, i);
      }
      double[] numbers = asFiniteNumbers(text);
      out.put(name, numbers != null ? numbers : text);
    }
    return Collections.unmodifiableMap(out);
  }

  /** Every cell as a finite double, or null when even one of them is not. */
  private static double[] asFiniteNumbers(String[] text) {
    double[] out = new double[text.length];
    for (int i = 0; i < text.length; i++) {
      double value = text[i] == null ? Double.NaN : Numbers.plain(Whitespace.trim(text[i]));
      if (!Double.isFinite(value)) {
        return null;
      }
      out[i] = value;
    }
    return out;
  }

  /** The records one at a time, without building the list. */
  public Iterable<Row> iterate() {
    RowSource result = run();
    return () ->
        new Iterator<>() {
          private int next;

          @Override
          public boolean hasNext() {
            return next < result.count();
          }

          @Override
          public Row next() {
            if (!hasNext()) {
              throw new java.util.NoSuchElementException();
            }
            checkRow(result, next);
            return new Row(result, next++);
          }
        };
  }

  /** One record by position. */
  public Row getAt(int index) {
    RowSource result = run();
    if (index < 0 || index >= result.count()) {
      throw new IndexOutOfBoundsException(
          "row " + index + " is outside a run of " + result.count());
    }
    checkRow(result, index);
    return new Row(result, index);
  }

  /**
   * An {@code <assert each=>} holds for every row a reader is handed, or the reader refuses.
   *
   * <p>The text output always kept this promise; the row and column readers did not. {@code
   * that=} is checked while the run is built, so it stopped every reader, but {@code each=} was
   * checked only in the loop that writes text — so {@code toArray}, {@code toColumns}, {@code
   * iterate} and {@code getAt} handed back the rows that failed it without a word. What each
   * reader checks is what it hands back: every row for the whole-run readers, each row just
   * before the iterator returns it, and for {@code getAt} the row it returns.
   */
  private void checkRow(RowSource result, int index) {
    io.github.nickliapin.tdc.sequence.Assertions.checkRow(
        config, result::value, result::items, result::has, index);
  }

  /**
   * Anything the config was warned about but not refused for.
   *
   * <p>Errors are thrown from the constructor, so whatever is left here is worth saying and not
   * worth stopping for.
   */
  /**
   * The config text this run was built from.
   *
   * <p>Exposed because a diagnostic names a line, and showing that line is what makes the
   * complaint act on rather than look up.
   */
  public String source() {
    return source;
  }

  public List<Diagnostic> diagnostics() {
    return diagnostics;
  }

  /**
   * Whether this config calls a service — which makes the run non-reproducible.
   *
   * <p>Anywhere counts: a sequence, a field, a part, an {@code if=} branch, a {@code <mix>} or
   * {@code <switch>} case. It used to look at sequences and fields only, so a service called from
   * a case went unnoticed.
   */
  public boolean usesHttp() {
    return !io.github.nickliapin.tdc.generators.HttpColumn.batchesIn(config).isEmpty();
  }

  /**
   * What this run is likely to cost in memory, or nothing when the answer is "not much".
   *
   * <p>Worth asking before a large run rather than after: a config that will not fit says so in a
   * millisecond here, and takes minutes to say so by thrashing. The estimate is deliberately
   * crude — a cell is assumed to cost about forty bytes and a rendered record about two hundred —
   * because the decision it informs is "is this the right order of magnitude", not "how many
   * bytes exactly".
   *
   * @param materialized whether the whole output will be held as one string, as {@code
   *     toString()} does. A run written straight to a file does not pay that.
   */
  public Diagnostic preflight(boolean materialized) {
    // A streaming engine holds one row, not the run, so its cost does not grow with count.
    boolean streaming = engine() != 1;
    long slots = 4; // _count, _first, _last, _total
    for (Config.SequenceSpec spec : config.sequences()) {
      slots += spec.isCompound() ? spec.fields().size() : 1;
    }
    long cells = streaming ? slots : (long) config.count() * slots;
    long sequenceBytes = cells * BYTES_PER_CELL;
    long outputBytes =
        !streaming && materialized ? (long) config.count() * BYTES_PER_RENDERED_CARD : 0;

    long estimated = sequenceBytes + outputBytes;
    long total = Runtime.getRuntime().maxMemory();
    double ratio = total > 0 ? (double) estimated / total : Double.POSITIVE_INFINITY;
    if (ratio < WARN_RATIO) {
      return null;
    }

    String est = HumanBytes.format(estimated);
    String totalText = HumanBytes.format(total);
    if (ratio >= ERROR_RATIO) {
      return Diagnostic.error(
          "TDC201",
          "estimated memory need (~" + est + ") exceeds this machine's RAM ("
              + totalText + ") — run will likely thrash or crash",
          "Reduce count, split the generation into smaller batches, or switch to disk mode "
              + "(mode=\"disk\") which is bounded-memory.",
          1, 0);
    }
    return Diagnostic.warning(
        "TDC200",
        "estimated memory need (~" + est + ") is a large share of this machine's RAM ("
            + totalText + ") — may lean on swap and slow down",
        "This will still run; for very large datasets mode=\"disk\" keeps memory flat "
            + "regardless of count.",
        1, 0);
  }

  /** The same check for the common case: the whole output held as one string. */
  public Diagnostic preflight() {
    return preflight(true);
  }

  /** The number of records this run produces. */
  public int count() {
    return config.count();
  }

  /**
   * The seed in effect. {@code generated} is true when the config named no seed, in which case
   * the run is not reproducible — worth logging, since that is usually not what was wanted.
   */
  public SeedInfo seedInfo() {
    return new SeedInfo(config.seed(), seedGenerated);
  }

  /**
   * Which engine this config runs on: 1 in memory, 2 streaming, 3 exact on disk.
   *
   * <p>Worth exposing because it explains the run's memory profile, and because a config that
   * asked for disk mode and got engine 1 back is being told something useful — it uses a feature
   * that has to see the whole column.
   */
  public int engine() {
    return EngineRouter.resolve(config, packs);
  }

  /**
   * The engine this config runs on and why, in words — what {@code check} prints. {@code
   * downgraded} says engine 3 was asked for and engine 1 runs the config instead.
   */
  public EngineRouter.Choice engineChoice() {
    return EngineRouter.explain(config, packs);
  }

  /**
   * TDC342: the config names the streaming engine, and that engine cannot build one of its columns.
   * Null when the run will not stop there.
   *
   * <p>{@code check} named engine 2 for such a config and called it valid, and the run then stopped
   * with the builder's refusal. The columns are BUILT here to answer, not looked up in a list: a
   * list would have to be kept in step with every refusal of the builder, and each one missing from
   * it is a config called valid that does not run. Building costs what it costs the run, which for
   * this engine is nothing that grows with the rows.
   */
  public Diagnostic engineRefusal() {
    if (!EngineRouter.forced(config) || engine() != 2) {
      return null;
    }
    try {
      io.github.nickliapin.tdc.engine.StreamEngine.buildOnly(config, packs, nowMillis, baseDir);
      return null;
    } catch (io.github.nickliapin.tdc.engine.StreamEngine.Unsupported e) {
      return Validator.namedEngineRefuses(TdcParserFacade.parse(source).tree(), e.getMessage());
    }
  }

  /**
   * Why no number of threads can split this run, or {@code null} when it can be split.
   *
   * <p>For the command line, which says so when a number was typed: a run that was asked to use
   * eight threads and used one looks slow for no reason the reader can see.
   */
  public String splitRefusal() {
    return io.github.nickliapin.tdc.engine.Parallel.blockReason(config, packs);
  }

  /** The parsed config, for an output format that needs the schema as well as the values. */
  Config config() {
    return config;
  }

  /** The built run, for the same reason. */
  RowSource rows() {
    return run();
  }

  /** Generated once and kept: asking for text and then for rows must not run the generator twice. */
  private RowSource run() {
    RowSource local = rendered;
    if (local == null) {
      synchronized (this) {
        local = rendered;
        if (local == null) {
          local = build();
          rendered = local;
        }
      }
    }
    return local;
  }

  /**
   * Whether the config named its engine rather than describing its constraint.
   *
   * <p>{@code engine="2"} and the older {@code mode="stream"} both say which engine to use. That
   * makes a refusal the answer: silently running elsewhere would hide exactly what the author
   * asked to be told. {@code mode="disk"} says what the run may cost instead, so falling back to
   * a slower engine honours it.
   */
  private boolean forcedEngine() {
    String engine = config.engine();
    return (engine != null && !Whitespace.trim(engine).isEmpty()) || "stream".equals(trim(config.mode()));
  }

  private static String trim(String value) {
    return value == null ? null : Whitespace.trim(value);
  }

  private RowSource build() {
    // Can the uniq groups cover count at all? Asked before an engine is chosen,
    // because the answer does not depend on which one runs. It used to be asked
    // inside the in-memory builder alone, so a config routed anywhere else got no
    // answer — an infeasible run went ahead instead of being turned away in
    // milliseconds. The check reads the SPECS; no column is built to answer it.
    io.github.nickliapin.tdc.engine.MemoryEngine.checkEnvUniqCapacity(config, config.count());

    int engine = engine();
    if (engine == 1) {
      return MemoryEngine.build(config, packs, nowMillis, baseDir, onProgress);
    }
    if (engine == 3) {
      // Engine 3 falls back on its own, so a config it cannot do exactly still renders — unless
      // the engine was NAMED, in which case the refusal is the answer, exactly as it is for the
      // streaming engine below.
      return DiskEngine.rows(
          config, packs, nowMillis, baseDir, onProgress, forcedEngine(), onNote, !readOnce);
    }
    try {
      return StreamEngine.rows(
          config, packs, nowMillis, baseDir, false, onProgress, !readOnce);
    } catch (StreamEngine.Unsupported e) {
      if (forcedEngine()) {
        throw e; // named outright, so the refusal is the answer
      }
      // Routed here rather than asked for: the config turned out to need the whole column after
      // all, and correct data matters more than the memory profile.
      return MemoryEngine.build(config, packs, nowMillis, baseDir, onProgress);
    }
  }

  private static String read(Path file) {
    try {
      return PlainText.read(file);
    } catch (IOException e) {
      throw new UncheckedIOException("cannot read config " + file, e);
    }
  }
}
