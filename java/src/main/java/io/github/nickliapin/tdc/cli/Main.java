package io.github.nickliapin.tdc.cli;

import io.github.nickliapin.tdc.output.AtomicFile;
import io.github.nickliapin.tdc.TDC;
import io.github.nickliapin.tdc.errors.Diagnostic;
import io.github.nickliapin.tdc.errors.DiagnosticRenderer;
import io.github.nickliapin.tdc.errors.TdcDiagnosticException;
import io.github.nickliapin.tdc.format.PlainText;
import io.github.nickliapin.tdc.formatter.TdcFormatter;
import java.nio.charset.StandardCharsets;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

/**
 * {@code tdcv2} — the command line.
 *
 * <p>The library is the recommended way to embed TDC; this exists so that a {@code .tdc} file can
 * be run without writing a program around it, and so that a Java user never needs another
 * language's toolchain to do it. The surface deliberately matches the TypeScript and Python CLIs
 * flag for flag: the same config run through any of them must behave the same way, including its
 * exit codes.
 *
 * <p>Three commands beyond generating:
 *
 * <ul>
 *   <li>{@code init} — write a {@code tdcv2.config.json}, by asking rather than by making anyone
 *       hand-write JSON
 *   <li>{@code pack} — list, install and remove data packs from the shared registry
 *   <li>{@code check} — validate a config and say nothing when it is fine
 * </ul>
 *
 * <p>Exit codes: 0 fine, 1 the run failed (an invalid config, a refused preflight), 2 the command
 * line itself was wrong.
 */
public final class Main {

  private Main() {}

  /**
   * The version, taken from the build rather than written down a second time.
   *
   * <p>A constant maintained by hand is a number that agrees with itself and with nothing else: a
   * release bumped the build's version and left this one behind, so {@code tdcv2 --version}
   * reported a number no artefact ever carried. {@code BuildInfo} is generated from that one
   * declaration, so the two can no longer disagree.
   */
  public static final String VERSION = BuildInfo.VERSION;

  private static final String HELP =
      """
      tdcv2 — The Data Constructor

      Usage:
        tdcv2 <input.tdc> [options]       Generate data from a config
        tdcv2 init [--global]             Set up a config (asks where; --yes for defaults)
        tdcv2 pack [list|add|remove <id>] Install / remove data packs (menu with no args)
        tdcv2 check [--brief] <input.tdc> Validate a config without generating anything
                                         (--brief: one line per diagnostic, no excerpt)
        tdcv2 format [-w] <file.tdc>      Pretty-print a config (-w writes it in place)

      Options:
        -o, --output <path>      Write generated content to <path> (default: stdout)
        --seed <seed>            Override the seed declared in <env>
        --count <n>              Override the count declared in <env>
        --locale <loc>           Override the default locale (default: en)
        --now <date>             Pin the clock date generators read as "now" —
                                 YYYY-MM-DD or YYYY-MM-DDTHH:mm:ss, always UTC.
                                 Without it the run reads the real clock, so a config
                                 using today / now / b_day cannot be reproduced later
        --data-path <dir>        Add a data folder for @data/... sources (repeatable)
        --jobs <n>               Worker threads for a large streaming run, written
                                 to -o or to stdout alike. By default TDC uses one
                                 per core bar one. The count never changes the
                                 output, but it does change the cost: each thread
                                 keeps its own buffers, so memory grows with it.
                                 Use --jobs 1 when memory matters more than time.
        --mode <memory|disk>     Advanced. disk (default): bounded memory, scales to
                                 any size — TDC picks the streaming or exact engine
                                 automatically from the config. memory: the small,
                                 in-RAM engine (an escape hatch; does not scale)
        --disk                   Shortcut for --mode disk (already the default)
        --progress               Write <output>.progress — a small JSON status file
                                 refreshed about once a second (phase, rows done,
                                 percent). Needs -o. Poll it, or watch its mtime as
                                 a heartbeat: not updated for minutes = not running
        --engine <1|2|3>         Advanced: force a specific engine
        --stream                 Legacy alias for --engine 2
        -h, --help               Show this message
        -v, --version            Show version and exit

      Data paths also come from tdcv2.config.json (nearest one up from the .tdc file)
      and ~/.config/tdcv2/config.json — { "dataPaths": [...], "locale": ".." }.
      Order of priority: --data-path > project config > global config > bundled packs.

      See https://github.com/NickLiapin/tdcv2 for the DSL reference.
      """;

  public static void main(String[] argv) {
    if (!stdoutIsTerminal()) {
      // UTF-8 for a file or another program, as the generated rows already are. System.out
      // encodes with the system's charset, and `tdcv2 format a.tdc > b.tdc` on Windows wrote "???"
      // for every letter that charset lacks. A terminal keeps its own: it could not show UTF-8.
      System.setOut(new java.io.PrintStream(System.out, true, StandardCharsets.UTF_8));
    }
    System.exit(run(Arrays.asList(argv)));
  }

  private static boolean stdoutIsTerminal() {
    java.io.Console console = System.console();
    if (console == null) {
      return false;
    }
    try {
      // Since Java 22 there is a Console even when nothing is a terminal, and it says so itself.
      return (boolean) java.io.Console.class.getMethod("isTerminal").invoke(console);
    } catch (ReflectiveOperationException e) {
      return true;
    }
  }

  /** Run the CLI. Returns the exit code rather than calling exit, so tests can drive it. */
  public static int run(List<String> argv) {
    if (!argv.isEmpty() && argv.get(0).equals("init")) {
      return Init.run(argv.subList(1, argv.size()), Path.of("").toAbsolutePath());
    }
    if (!argv.isEmpty() && argv.get(0).equals("pack")) {
      return Pack.run(argv.subList(1, argv.size()), Path.of("").toAbsolutePath());
    }
    if (!argv.isEmpty() && argv.get(0).equals("check")) {
      return check(argv.subList(1, argv.size()));
    }
    if (!argv.isEmpty() && argv.get(0).equals("format")) {
      return format(argv.subList(1, argv.size()));
    }

    Args.Options options;
    try {
      options = Args.parse(argv);
    } catch (Args.UsageException e) {
      fail(e.getMessage(), true);
      return 2;
    }

    if (options.help()) {
      System.out.print(HELP);
      return 0;
    }
    if (options.version()) {
      System.out.println("tdcv2 " + VERSION);
      return 0;
    }
    if (options.input() == null) {
      fail("input file is required", true);
      return 2;
    }
    return generate(options);
  }

  /**
   * What to say when the config named on the command line is not there.
   *
   * <p>Byte-identical in all five: it is one command with five front ends, and a reader who
   * hits this in one must not get less help in the next.
   */
  static String missingConfigMessage(String file) {
    return "tdcv2: no config file at \"" + file + "\"\n\n"
        + "  `tdcv2 init` writes a config and three worked examples into this folder,\n"
        + "  then prints the command that runs the first one.\n";
  }

  /** Whether there is such a file. A name the system does not allow is one that is not there. */
  private static boolean exists(String file) {
    try {
      return java.nio.file.Files.exists(Path.of(file));
    } catch (java.nio.file.InvalidPathException e) {
      return false;
    }
  }

  private static int generate(Args.Options options) {
    // Checked here rather than left to the reader: this is the first error a newcomer can hit
    // and it used to be the worst one in the product — a bare "cannot read config" with no
    // code, no hint and no mention of the command that would have created something to run.
    if (options.input() != null && !exists(options.input())) {
      System.err.print(missingConfigMessage(options.input()));
      return 1;
    }

    StatusFile status = null;
    if (options.progress()) {
      if (options.output() == null) {
        System.err.print("tdcv2: --progress needs -o (the status file lives beside the output)\n");
        return 2;
      }
      status = new StatusFile(Path.of(options.output() + ".progress"));
    }

    TDC data;
    try {
      // A sentence from the engine for the person running the config: beside the data, never in
      // it. The library hands it over rather than printing, so this is where it reaches stderr.
      TDC.Options built =
          TDC.options()
              .configFile(options.input())
              .onNote(message -> note("note: " + message))
              .readOnce();
      if (status != null) {
        built.onProgress(status::report);
      }
      if (options.count() != null) {
        built.count(options.count());
      }
      if (options.seed() != null) {
        built.seed(options.seed());
      }
      if (options.locale() != null) {
        built.locale(options.locale());
      }
      if (options.now() != null) {
        built.now(options.now());
      }
      if (!options.dataPaths().isEmpty()) {
        List<Path> roots = new ArrayList<>();
        for (String p : options.dataPaths()) {
          roots.add(Path.of(p));
        }
        built.dataPaths(roots);
      }
      if (options.engine() != null) {
        built.engine(options.engine());
      }
      built.mode(options.mode());
      data = built.build();

      int code = produce(data, options);
      if (code == 0 && status != null) {
        status.finish();
      }
      return code;
    } catch (TdcDiagnosticException e) {
      report(forTheRun(e.diagnostics()), options.input(), e.source());
      return 1;
    } catch (RuntimeException e) {
      fail(e.getMessage(), false);
      return 1;
    }
  }

  /**
   * The {@code --progress} status file: one small JSON object, rewritten in place.
   *
   * <p>Written atomically (temp + rename) so a poller never reads half a JSON, and throttled to
   * about once a second so watching costs nothing. The file itself is the heartbeat — an mtime
   * that stops moving for minutes means the process is gone, whatever the content says. On success
   * the last write says {@code "phase":"done"} with the wall-clock seconds the run took.
   *
   * <p>A run split across workers is counted whole: every worker reports the rows it has written
   * and the coordinator adds them up, so the percent is the FILE's, not one worker's.
   */
  private static final class StatusFile {

    private final Path path;
    private final long startedAt = System.currentTimeMillis();
    private volatile long lastWrite;
    /** The last object written, so the heartbeat can repeat it with a fresh stamp. */
    private volatile String last;
    private final java.util.Timer beat = new java.util.Timer("tdc-progress", true);

    StatusFile(Path path) {
      this.path = path;
      // The file exists from the first moment, under a phase that is TRUE. A watcher that finds
      // no file cannot tell "not started yet" from "died", and this moment used to be marked
      // `render` — a phase still ahead of the work.
      write("{\"phase\":\"starting\",\"percent\":0,\"startedAt\":" + startedAt
          + ",\"updatedAt\":" + startedAt + ",\"pid\":" + ProcessHandle.current().pid() + "}");
      /*
       * The heartbeat, which used to be a promise the file could not keep.
       *
       * Nothing wrote unless a phase reported, and a phase that is working reports nothing, so a
       * healthy run could leave the file untouched for over two minutes — long enough for a
       * watcher following the reference page to call it dead. The last state is rewritten with a
       * fresh `updatedAt` whenever a second passes with no report.
       */
      beat.scheduleAtFixedRate(new java.util.TimerTask() {
        @Override
        public void run() {
          String payload = last;
          long now = System.currentTimeMillis();
          if (payload == null || now - lastWrite < 1000) {
            return;
          }
          write(payload.replaceFirst(
              ",\"updatedAt\":[0-9]+", java.util.regex.Matcher.quoteReplacement(
                  ",\"updatedAt\":" + now)));
        }
      }, 1000L, 1000L);
    }

    private void write(String payload) {
      // Named by the process: another run writing the same output has a status of its own to rename.
      Path tmp = path.resolveSibling(path.getFileName() + "." + ProcessHandle.current().pid() + ".tmp");
      try {
        java.nio.file.Files.writeString(tmp, payload + "\n");
        java.nio.file.Files.move(tmp, path, java.nio.file.StandardCopyOption.REPLACE_EXISTING);
      } catch (java.io.IOException e) {
        // A status file nobody can write is not a reason to lose the run it describes.
      }
      lastWrite = System.currentTimeMillis();
      last = payload;
    }

    void report(String phase, int done, int total) {
      long now = System.currentTimeMillis();
      // A finished phase is always written, throttle or not: forty-four piles can finish inside
      // one second, and the throttle then dropped every report after the first — leaving the file
      // saying "1 of 44" while the run had moved on.
      if (done != total && now - lastWrite < 1000) {
        return;
      }
      double percent = total > 0 ? Math.round((double) done / total * 1000) / 10.0 : 0;
      write(
          "{\"phase\":\"" + phase + "\",\"done\":" + done + ",\"total\":" + total
              + ",\"percent\":" + number(percent) + ",\"startedAt\":" + startedAt
              + ",\"updatedAt\":" + now + ",\"pid\":" + ProcessHandle.current().pid() + "}");
    }

    void finish() {
      beat.cancel();
      long now = System.currentTimeMillis();
      write(
          "{\"phase\":\"done\",\"percent\":100,\"startedAt\":" + startedAt
              + ",\"updatedAt\":" + now
              + ",\"elapsedSeconds\":" + Math.round((now - startedAt) / 1000.0)
              + ",\"pid\":" + ProcessHandle.current().pid() + "}");
    }

    /** A whole percentage prints without its ".0", the way every other runtime writes it. */
    private static String number(double value) {
      return value == Math.rint(value)
          ? String.valueOf((long) value)
          : String.valueOf(value);
    }
  }

  /**
   * Everything after the config is built: report, seed note, preflight, write.
   *
   * <p>Split out so it sits INSIDE the caller's try rather than between two of them. It used to
   * sit between, and the engine router throws from {@code preflight} — so a plain
   * {@code mode="nonsense"} escaped both catches and printed a Java stack trace where the
   * reference prints one line. The reader saw "the program broke" instead of "your config is
   * wrong", with our own file names as the evidence.
   */
  private static int produce(TDC data, Args.Options options) {
    report(forTheRun(data.diagnostics()), options.input(), data.source());

    // A run with no seed anywhere gets a random one. Print it, or the output cannot be reproduced —
    // which is the one promise the whole library is built to keep.
    TDC.SeedInfo seed = data.seedInfo();
    if (seed.generated()) {
      note(
          "no seed specified — using random seed \""
              + seed.seed()
              + "\". Re-run with --seed \""
              + seed.seed()
              + "\" to reproduce this exact output.");
    }

    // Engine 3 asked for by name, on a config only engine 1 can build: engine 1 runs it, and the
    // run says so. It used to happen in silence, so a time or a memory reading taken under
    // `--engine 3` was quietly one of engine 1.
    io.github.nickliapin.tdc.engine.EngineRouter.Choice choice = data.engineChoice();
    if (choice.downgraded()) {
      note(
          "note: engine 3 cannot build this config, so engine 1 (in memory) runs it: "
              + choice.why());
    }

    // Ask what the run will cost before starting it. A config that cannot fit says so in a
    // millisecond here and takes minutes to say so by thrashing.
    //
    // Not charged for the output as one string, on stdout any more than on -o: both write the run
    // through writeTo, record by record, as the reference's CLI does. (Engine 1 keeps its rendered
    // text beside its columns whichever way it is written; the estimate leaves that out on both.)
    Diagnostic budget = data.preflight(false);
    if (budget != null) {
      reportOne(budget, options.input(), data.source());
      if (budget.severity() == Diagnostic.Severity.ERROR) {
        return 1;
      }
    }

    // No --jobs means "decide from the machine". The worker count never changes the bytes — every
    // row is a function of its own number, and the workers' blocks are written in order — so it
    // is safe to pick from the hardware, unlike the engine, which follows from the config.
    int jobs = options.jobs() == null ? 0 : options.jobs();
    // Only a number that was TYPED and cannot be honoured is worth a line; auto stays quiet.
    String refusal = jobs > 1 ? data.splitRefusal() : null;
    if (refusal != null) {
      note(refusal + ". Running single-threaded.");
    }
    if (options.output() != null) {
      data.writeFile(Path.of(options.output()), jobs);
    } else {
      // Record by record, the way -o writes: `tdcv2 big.tdc | gzip` is how a big output is meant
      // to be taken, and printing the run as one string held all of it first — 1.3 GB of heap for
      // 100,000 records of 3 KB, and OutOfMemoryError further on, where -o stayed flat.
      //
      // Split as -o is. stdout is one stream, in order, and so is a split run's output now: the
      // workers' blocks are written as they come, in turn. It used to run one thread here and say
      // that --jobs needs -o, because a worker owned a range of rows written at its own offset in
      // a file, and a pipe has no offsets.
      //
      // UTF-8 whatever the platform says, as the file is: the bytes of a run must not depend on
      // the locale of the terminal that started it. System.out encodes with that locale, and
      // under LANG=C it turned every non-ASCII letter into "?".
      Stdout sink = new Stdout(System.out);
      try {
        data.writeTo(sink, jobs);
      } catch (RuntimeException e) {
        // `tdcv2 big.tdc | head`: the reader took the lines it wanted and closed the pipe. That is
        // the ordinary end of the run, not a failure worth a message nobody is left to read.
        if (sink.readerLeft()) {
          return 0;
        }
        throw e;
      }
    }

    return 0;
  }

  /**
   * {@code System.out} as a plain byte stream that says when the reader has gone.
   *
   * <p>Bytes, not text: written through it, the output is encoded once, as UTF-8, by the caller.
   * And {@code System.out} rather than the file descriptor beneath it, so that whatever stands in
   * for stdout — a test capturing it, an embedding program — receives the run.
   *
   * <p>A {@link java.io.PrintStream} swallows a failed write and only records it, so a closed pipe
   * used to go unnoticed and the run went on generating records for nobody. The check after each
   * write turns it into an error that stops the run; {@link #readerLeft} lets the caller tell that
   * error from a real one. It is asked once per buffer, not per record, so it costs nothing.
   *
   * <p>The stream keeps no cause, so a full disk under {@code > out.txt} reads the same as a closed
   * pipe and ends the run at exit 0 — as every failed write to stdout did before this existed.
   */
  private static final class Stdout extends java.io.OutputStream {

    private final java.io.PrintStream out;
    private boolean readerLeft;

    Stdout(java.io.PrintStream out) {
      this.out = out;
    }

    @Override
    public void write(int b) throws java.io.IOException {
      out.write(b);
      check();
    }

    @Override
    public void write(byte[] b, int off, int len) throws java.io.IOException {
      out.write(b, off, len);
      check();
    }

    @Override
    public void flush() throws java.io.IOException {
      out.flush();
      check();
    }

    /** Whether a write to stdout failed — the reader closed the pipe. */
    boolean readerLeft() {
      return readerLeft;
    }

    private void check() throws java.io.IOException {
      // checkError() flushes first, so a failure still inside the stream's buffer is seen too.
      if (out.checkError()) {
        readerLeft = true;
        throw new java.io.IOException("stdout is closed");
      }
    }
  }

  /** {@code tdcv2 check <file>} — the validator alone, for an editor or a pre-commit hook. */
  private static int check(List<String> argv) {
    // `--brief` prints one line per diagnostic and no source excerpt: an editor listing
    // errors in a panel wants rows, not a picture of the file.
    boolean brief = argv.contains("--brief");
    List<String> files = new ArrayList<>();
    boolean unknownFlag = false;
    for (String arg : argv) {
      if (!arg.startsWith("-")) {
        files.add(arg);
      } else if (!"--brief".equals(arg)) {
        unknownFlag = true;
      }
    }
    if (unknownFlag || files.size() != 1) {
      fail("usage: tdcv2 check [--brief] <input.tdc>", false);
      return 2;
    }

    if (!exists(files.get(0))) {
      System.err.print(missingConfigMessage(files.get(0)));
      return 1;
    }

    TDC data;
    try {
      data = new TDC(files.get(0));
      // The one refusal that needs the engine to answer: a config that names an engine which
      // cannot build it is not one the run accepts.
      Diagnostic refusal = data.engineRefusal();
      if (refusal != null) {
        List<Diagnostic> all = new ArrayList<>(data.diagnostics());
        all.add(refusal);
        throw new TdcDiagnosticException(all, data.source());
      }
    } catch (TdcDiagnosticException e) {
      report(e.diagnostics(), files.get(0), e.source(), brief);
      return 1;
    } catch (RuntimeException e) {
      fail(e.getMessage(), false);
      return 1;
    }

    List<Diagnostic> problems = data.diagnostics();
    report(problems, files.get(0), data.source(), brief);
    if (problems.isEmpty()) {
      System.err.println("tdcv2: " + files.get(0) + " is valid");
    }
    // Which engine will run it, and why — the full report only; `--brief` is a format other
    // programs read line by line, and this is not a diagnostic.
    if (!brief) {
      System.err.println("tdcv2: " + data.engineChoice().describe());
    }
    return 0;
  }

  /**
   * {@code tdcv2 format [-w] <file.tdc>} — pretty-print a config.
   *
   * <p>Prints to stdout by default; {@code -w} overwrites the file. A file with a syntax error is
   * reported and left alone: reformatting something that cannot be parsed would be a guess about
   * what the author meant.
   */
  private static int format(List<String> argv) {
    boolean write = false;
    List<String> files = new ArrayList<>();
    for (String arg : argv) {
      if (arg.equals("-w") || arg.equals("--write")) {
        write = true;
      } else if (arg.equals("-h") || arg.equals("--help")) {
        System.out.println("Usage: tdcv2 format [-w|--write] <file.tdc>");
        return 0;
      } else if (arg.startsWith("-")) {
        fail("format: unknown option: " + arg, false);
        return 2;
      } else if (!files.isEmpty()) {
        fail("format: unexpected argument: " + arg, false);
        return 2;
      } else {
        files.add(arg);
      }
    }

    if (files.size() != 1) {
      fail("format: a .tdc file is required", false);
      return 2;
    }

    if (!exists(files.get(0))) {
      System.err.print(missingConfigMessage(files.get(0)));
      return 1;
    }
    Path path = Path.of(files.get(0));
    String source;
    try {
      source = PlainText.read(path);
    } catch (java.io.IOException | IllegalArgumentException e) {
      fail("format: cannot read " + files.get(0) + ": " + e.getMessage(), false);
      return 1;
    }

    // Never format a file we cannot fully parse — report the syntax error instead.
    var parsed = io.github.nickliapin.tdc.parser.TdcParserFacade.parse(source);
    if (!parsed.ok()) {
      List<Diagnostic> problems = new ArrayList<>();
      for (var problem : parsed.problems()) {
        problems.add(
            Diagnostic.error("TDC001", problem.message(), "", problem.line(), problem.column()));
      }
      report(problems, files.get(0), source);
      return 1;
    }

    String formatted = TdcFormatter.format(source);
    if (!write) {
      System.out.print(formatted);
      return 0;
    }

    try {
      if (!formatted.equals(source)) {
        try (AtomicFile out = AtomicFile.open(path)) {
          out.stream().write(formatted.getBytes(java.nio.charset.StandardCharsets.UTF_8));
          out.commit();
        }
        note("formatted " + files.get(0));
      } else {
        note(files.get(0) + " is already formatted");
      }
    } catch (java.io.IOException e) {
      fail("format: cannot write " + files.get(0) + ": " + e.getMessage(), false);
      return 1;
    }
    return 0;
  }

  /** Diagnostics to stderr, so they stay out of a piped or redirected run's data. */
  /**
   * What a run prints of the validator's report: all of it but the missing seed.
   *
   * <p>A run that succeeds says which seed it drew, in words that also say how to draw it again,
   * and a run that fails wrote nothing to reproduce — so TDC309 would only repeat the one or
   * distract from the other. {@code check} prints it.
   */
  private static List<Diagnostic> forTheRun(List<Diagnostic> problems) {
    return problems.stream()
        .filter(d -> !io.github.nickliapin.tdc.validator.Validator.NO_SEED_CODE.equals(d.code()))
        .toList();
  }

  private static void report(List<Diagnostic> problems, String filename, String source) {
    report(problems, filename, source, false);
  }

  private static void report(
      List<Diagnostic> problems, String filename, String source, boolean brief) {
    if (problems.isEmpty()) {
      return;
    }
    if (brief) {
      StringBuilder out = new StringBuilder();
      for (Diagnostic d : problems) {
        if (out.length() > 0) {
          out.append('\n');
        }
        out.append(briefLine(d));
      }
      System.err.println(out);
      return;
    }
    System.err.println(
        DiagnosticRenderer.formatAll(
            problems, source, filename == null ? "<input>" : filename, false));
  }

  /**
   * One diagnostic on one line: code, position, message, hint after {@code ::}, near name last.
   *
   * <p>The hint is kept because it carries the list of what IS allowed, which is the half a
   * reader — or a model — acts on. The near name ("did you mean …") is the one line that fixes a
   * typo on the first try, and this form used to drop it; it goes last, labelled {@code help:},
   * so a caller that read the hint as the second field still does. No trailing count either, so
   * a caller parsing rows need not skip a sentence at the end.
   *
   * <p>The column is counted from 1, as the full report counts it; it used to print the internal
   * count from 0, so the two forms of one diagnostic named different columns.
   */
  private static String briefLine(Diagnostic d) {
    String code = d.code() == null || d.code().isEmpty()
        ? (d.severity() == Diagnostic.Severity.WARNING ? "WARN" : "ERROR")
        : d.code();
    String hint = d.hint() == null || d.hint().isEmpty() ? "" : " :: " + d.hint();
    String help =
        d.suggestion() == null || d.suggestion().isEmpty() ? "" : " :: help: " + d.suggestion();
    return code + " " + d.line() + ":" + (d.column() + 1) + " " + d.message() + hint + help;
  }

  private static void reportOne(Diagnostic problem, String filename, String source) {
    System.err.println(
        DiagnosticRenderer.format(problem, source, filename == null ? "<input>" : filename, false));
  }

  static void fail(String message, boolean usage) {
    System.err.println("tdcv2: " + message);
    if (usage) {
      System.err.println("Run `tdcv2 --help` for usage.");
    }
  }

  static void note(String message) {
    System.err.println("tdcv2: " + message);
  }
}
