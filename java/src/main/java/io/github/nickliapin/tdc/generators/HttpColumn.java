package io.github.nickliapin.tdc.generators;

import io.github.nickliapin.tdc.format.Whitespace;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeSet;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.CompletionException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.IntFunction;

/**
 * One {@code <gen type="http">} as a column of the run, fetched batch by batch.
 *
 * <p>The rule {@code http} runs on: the column is cut into batches of {@code batch=} rows,
 * numbered by the ABSOLUTE row of the run — batch k is rows [k·N, (k+1)·N). Wherever the
 * generator sits — a sequence of its own, a {@code parent=} child, a {@code <mix>} case, a field
 * — row i reads answer i, and the service is asked only for the batches somebody reads.
 *
 * <p>The in-memory engine asks for a whole column of rows at once; a reader walking row by row
 * finds the batch already fetched or on the wire. Memory holds a few batches, never the column.
 *
 * <p>{@code parallel=} is how many batches may be on the wire together. The default, 1, still
 * overlaps the network with the engine's own work: the next batch is requested the moment the
 * current one arrives, while its rows are written.
 *
 * <p>Mirrors {@code typescript/src/generators/http-column.ts}.
 */
public final class HttpColumn {

  /** Rows per request when {@code batch=} is absent — see the TypeScript twin for why. */
  public static final int DEFAULT_BATCH = 10_000;

  /** Everything one http generator needs, resolved once per run. */
  public record Spec(
      String sequence,
      String src,
      String inName,
      String seed,
      String secret,
      HttpGen.OnError onError,
      long timeoutMs,
      int batch,
      int parallel) {

    /** The same column with no number in it larger than {@code most}. */
    Spec within(int most) {
      return new Spec(
          sequence,
          src,
          inName,
          seed,
          secret,
          onError,
          timeoutMs,
          Math.min(batch, most),
          Math.min(parallel, most));
    }
  }

  /** A failed batch, worded for the reader — the sequence, the service and the rows. */
  public static final class ColumnException extends RuntimeException {
    private static final long serialVersionUID = 1L;

    ColumnException(String message, Throwable cause) {
      super(message, cause);
    }
  }

  private record InFlight(CompletableFuture<List<String>> future, int offset, int count) {}

  /** Request threads are daemons: a finished run must never wait on one to exit. */
  private static final ExecutorService POOL =
      Executors.newCachedThreadPool(
          task -> {
            Thread thread = new Thread(task, "tdc-http");
            thread.setDaemon(true);
            return thread;
          });

  private final Spec spec;
  private final int total;
  private final int batches;
  private final Map<Integer, InFlight> inFlight = new HashMap<>();
  /** Answered batches, oldest first; trimmed to {@link #keep}. */
  private final LinkedHashMap<Integer, List<String>> answered = new LinkedHashMap<>();
  private final int keep;
  private final java.util.function.Supplier<int[]> span;
  /** Where answers go when the column is read more than once; null otherwise. */
  private final KeptAnswers kept;

  public HttpColumn(Spec spec, int total) {
    this(spec, total, () -> null);
  }

  /**
   * @param span the rows this run writes, {@code [start, stop)}, when a worker writes only some
   *     of them; null for the whole run. Three more entries, when present, name the blocks a
   *     worker of a split run owns: {@code size}, {@code stride} and {@code offset} — see {@link
   *     Session#restrict(int, int, int, int, int)}
   */
  public HttpColumn(Spec spec, int total, java.util.function.Supplier<int[]> span) {
    this(spec, total, span, null);
  }

  private HttpColumn(
      Spec spec, int total, java.util.function.Supplier<int[]> span, KeptAnswers kept) {
    // A batch ends where the rows do: nothing past the run is asked for or kept.
    int most = Math.max(1, total);
    spec = spec.within(most);
    this.spec = spec;
    this.total = total;
    this.span = span;
    this.kept = kept;
    this.batches = (int) (((long) total + spec.batch() - 1) / spec.batch());
    // The batch being read, the one before it (a reader may look one row back across the seam)
    // and everything already on the wire.
    this.keep = spec.parallel() + 2;
  }

  /** The answer for one absolute row. */
  public String valueAt(int row, IntFunction<String> inputAt) {
    int size = spec.batch();
    int k = row / size;
    List<Integer> ahead = new ArrayList<>();
    for (int j = k + 1; j < Math.min(k + spec.parallel(), batches); j++) {
      ahead.add(j);
    }
    List<String> values = batch(k, k + 1, ahead, inputAt);
    int at = row - k * size;
    return at < values.size() ? values.get(at) : "";
  }

  /**
   * The answers for these absolute rows, in the order given. Only the batches holding them are
   * requested, in ascending order, each exactly once.
   */
  public List<String> valuesAt(int[] rows, IntFunction<String> inputAt) {
    int size = spec.batch();
    TreeSet<Integer> set = new TreeSet<>();
    for (int row : rows) {
      set.add(row / size);
    }
    List<Integer> needed = new ArrayList<>(set);
    Map<Integer, List<String>> byBatch = new HashMap<>();
    for (int i = 0; i < needed.size(); i++) {
      int k = needed.get(i);
      Integer next = i + 1 < needed.size() ? needed.get(i + 1) : null;
      int end = Math.min(i + spec.parallel(), needed.size());
      List<Integer> ahead = needed.subList(Math.min(i + 1, end), end);
      byBatch.put(k, batch(k, next, ahead, inputAt));
    }
    List<String> out = new ArrayList<>(rows.length);
    for (int row : rows) {
      int k = row / size;
      List<String> values = byBatch.getOrDefault(k, List.of());
      int at = row - k * size;
      out.add(at < values.size() ? values.get(at) : "");
    }
    return out;
  }

  private List<String> batch(
      int k, Integer next, List<Integer> ahead, IntFunction<String> inputAt) {
    List<String> done = answered.get(k);
    if (done != null) {
      return done;
    }
    // Answered once already and kept: read back, never asked again.
    List<String> back = kept == null ? null : kept.read(k);
    if (back != null) {
      remember(k, back);
      return back;
    }
    // The batch being read always goes out — the limit governs what is sent AHEAD, not what the
    // reader is waiting for.
    send(k, true, inputAt);
    for (int j : ahead) {
      send(j, false, inputAt);
    }
    InFlight flight = inFlight.remove(k);
    if (flight == null) {
      return List.of();
    }
    List<String> values = answer(flight);
    if (kept != null) {
      kept.write(k, values);
    }
    remember(k, values);
    if (next != null && next < batches) {
      send(next, false, inputAt);
    }
    return values;
  }

  private void send(int k, boolean needed, IntFunction<String> inputAt) {
    if (k < 0 || k >= batches || inFlight.containsKey(k) || answered.containsKey(k)) {
      return;
    }
    if (kept != null && kept.has(k)) {
      return;
    }
    // Read-ahead stops at this worker's last row: the batch past it belongs to the next worker,
    // and asking for it here would send it twice.
    if (!needed && !inSpan(k)) {
      return;
    }
    // Never more than `parallel` out at once: a service that is not safe to call concurrently
    // gets exactly one request at a time under the default.
    if (!needed && inFlight.size() >= spec.parallel()) {
      return;
    }
    int offset = k * spec.batch();
    int count = Math.min(spec.batch(), total - offset);
    List<String> inputs = null;
    if (spec.inName() != null) {
      inputs = new ArrayList<>(count);
      for (int i = 0; i < count; i++) {
        inputs.add(inputAt.apply(offset + i));
      }
    }
    List<String> body = inputs;
    CompletableFuture<List<String>> future =
        CompletableFuture.supplyAsync(
            () ->
                HttpGen.fetch(
                    spec.src(),
                    count,
                    offset,
                    total,
                    body,
                    spec.seed(),
                    spec.onError(),
                    spec.timeoutMs(),
                    spec.secret()),
            POOL);
    inFlight.put(k, new InFlight(future, offset, count));
  }

  private boolean inSpan(int k) {
    int[] rows = span.get();
    if (rows == null) {
      return true;
    }
    long first = (long) k * spec.batch();
    if (first >= rows[1] || first + spec.batch() <= rows[0]) {
      return false;
    }
    // A worker of a split run owns every stride-th block rather than one range, and the block
    // between two of its own is another worker's. A block is a whole number of batches, so the
    // batch's first row says which block the whole batch is in.
    return rows.length < 5 || (first / rows[2]) % rows[3] == rows[4];
  }

  /** Wait for a batch, naming its rows in a failure when the column has several. */
  private List<String> answer(InFlight flight) {
    try {
      return flight.future().join();
    } catch (CompletionException e) {
      if (e.getCause() instanceof HttpGen.ServiceException failed) {
        String where =
            batches > 1
                ? " (rows " + flight.offset() + "–" + (flight.offset() + flight.count() - 1) + ")"
                : "";
        throw new ColumnException(
            "http service for sequence \""
                + spec.sequence()
                + "\" at "
                + failed.url
                + where
                + " "
                + failed.getMessage(),
            failed);
      }
      if (e.getCause() instanceof RuntimeException runtime) {
        throw runtime;
      }
      throw e;
    }
  }

  private void remember(int k, List<String> values) {
    answered.put(k, values);
    while (answered.size() > keep) {
      Integer oldest = answered.keySet().iterator().next();
      answered.remove(oldest);
    }
  }

  /**
   * Every answer of a column, for a column read more than once.
   *
   * <p>{@code uniq="true"} on an http column reads every answer to check them, then reads them
   * again to write the rows; and a {@code TDC} may be read any number of times. A column holds only
   * its last few batches, and the service must be asked once — a second request costs its time and,
   * from a service that does not answer alike twice, gives rows other than the ones already checked
   * or handed out. So each batch is kept here as it arrives: the first few megabytes in memory, so
   * that a small run needs no file, and the rest on disk. Answers are lines of the reply, so none
   * holds a newline, and one joins them. The file is deleted when the channel closes, and at exit.
   */
  private static final class KeptAnswers {
    /** Bytes of a column's answers held in memory before the rest go to a file. */
    private static final long IN_MEMORY = 4L * 1024 * 1024;

    private java.nio.channels.FileChannel channel;
    private long end;
    private long held;
    private final Map<Integer, byte[]> small = new HashMap<>();
    private final Map<Integer, long[]> where = new HashMap<>();

    boolean has(int k) {
      return small.containsKey(k) || where.containsKey(k);
    }

    void write(int k, List<String> values) {
      if (has(k)) {
        return;
      }
      byte[] bytes = String.join("\n", values).getBytes(java.nio.charset.StandardCharsets.UTF_8);
      if (held + bytes.length <= IN_MEMORY) {
        small.put(k, bytes);
        held += bytes.length;
        return;
      }
      try {
        if (channel == null) {
          Path path = java.nio.file.Files.createTempFile("tdc-http-", ".answers");
          path.toFile().deleteOnExit();
          channel =
              java.nio.channels.FileChannel.open(
                  path,
                  java.nio.file.StandardOpenOption.READ,
                  java.nio.file.StandardOpenOption.WRITE,
                  java.nio.file.StandardOpenOption.DELETE_ON_CLOSE);
        }
        java.nio.ByteBuffer buffer = java.nio.ByteBuffer.wrap(bytes);
        long at = end;
        while (buffer.hasRemaining()) {
          at += channel.write(buffer, at);
        }
        where.put(k, new long[] {end, bytes.length});
        end += bytes.length;
      } catch (java.io.IOException e) {
        throw new java.io.UncheckedIOException("cannot keep http answers", e);
      }
    }

    List<String> read(int k) {
      byte[] bytes = small.get(k);
      if (bytes != null) {
        return lines(bytes);
      }
      long[] place = where.get(k);
      if (place == null || channel == null) {
        return null;
      }
      try {
        java.nio.ByteBuffer buffer = java.nio.ByteBuffer.allocate((int) place[1]);
        long at = place[0];
        while (buffer.hasRemaining()) {
          int read = channel.read(buffer, at);
          if (read < 0) {
            break;
          }
          at += read;
        }
        return lines(buffer.array());
      } catch (java.io.IOException e) {
        throw new java.io.UncheckedIOException("cannot read kept http answers", e);
      }
    }

    private static List<String> lines(byte[] bytes) {
      String text = new String(bytes, java.nio.charset.StandardCharsets.UTF_8);
      return new ArrayList<>(List.of(text.split("\n", -1)));
    }
  }

  /** Rows per request for one {@code <gen type="http">}'s attributes. */
  public static int batchOf(Map<String, String> attrs) {
    return parseCount(attrs.get("batch"), DEFAULT_BATCH);
  }

  /**
   * The row count a parallel split must fall on so no batch of any http column straddles two
   * workers: the least common multiple of every {@code batch=} in the run, wherever the generator
   * sits, or 1 when nothing calls a service. Straddling would send the seam's batch twice.
   */
  public static int alignment(io.github.nickliapin.tdc.model.Config config) {
    long lcm = 1;
    for (int size : batchesIn(config)) {
      lcm = lcm / gcd(lcm, size) * size;
      if (lcm > Integer.MAX_VALUE) {
        return Integer.MAX_VALUE;
      }
    }
    return (int) lcm;
  }

  /** {@code batch=} of every {@code <gen type="http">} in the run, wherever it sits. */
  public static List<Integer> batchesIn(io.github.nickliapin.tdc.model.Config config) {
    List<Integer> sizes = new ArrayList<>();
    for (io.github.nickliapin.tdc.model.Config.Gen gen : httpGens(config)) {
      sizes.add(batchOf(gen.attrs()));
    }
    return sizes;
  }

  /**
   * Each column an {@code http} sends as {@code in=}, and how many of its rows to keep.
   *
   * <p>A batch reads {@code batch=} rows of its input before the line that prints them gets
   * there, and the input column used to draw each of those rows again when it did: the password
   * a service hashed was generated twice. Keeping the batch being written, the ones on the wire
   * and one more is enough for every row to be drawn once.
   */
  public static Map<String, Integer> inputWindows(
      io.github.nickliapin.tdc.model.Config config, int rows) {
    Map<String, Integer> out = new LinkedHashMap<>();
    for (io.github.nickliapin.tdc.model.Config.Gen gen : httpGens(config)) {
      String name = gen.attrs().get("in");
      if (name == null || Whitespace.trim(name).isEmpty()) {
        continue;
      }
      long batch = Math.min(rows, batchOf(gen.attrs()));
      long kept = Math.min(rows, parseCount(gen.attrs().get("parallel"), 1)) + 2L;
      out.merge(Whitespace.trim(name), (int) Math.min(rows, batch * kept), Math::max);
    }
    return out;
  }

  /** Every {@code <gen type="http">} in the run, wherever it sits. */
  private static List<io.github.nickliapin.tdc.model.Config.Gen> httpGens(
      io.github.nickliapin.tdc.model.Config config) {
    List<io.github.nickliapin.tdc.model.Config.Gen> gens = new ArrayList<>();
    for (io.github.nickliapin.tdc.model.Config.SequenceSpec spec : config.sequences()) {
      collect(spec.gen(), gens);
      if (spec.fields() != null) {
        spec.fields().forEach(f -> collect(f.gen(), gens));
      }
      if (spec.items() != null) {
        for (io.github.nickliapin.tdc.model.Config.Item item : spec.items()) {
          collect(item.gen(), gens);
          if (item.field() != null) {
            collect(item.field().gen(), gens);
          }
        }
      }
      if (spec.branches() != null) {
        spec.branches().forEach(b -> collect(b.gen(), gens));
      }
      collect(spec.mix(), gens);
      collect(spec.switchSpec(), gens);
    }
    return gens;
  }

  private static void collect(
      io.github.nickliapin.tdc.model.Config.Gen gen,
      List<io.github.nickliapin.tdc.model.Config.Gen> out) {
    if (gen != null && "http".equals(gen.type())) {
      out.add(gen);
    }
  }

  private static void collect(
      io.github.nickliapin.tdc.model.Config.Mix mix,
      List<io.github.nickliapin.tdc.model.Config.Gen> out) {
    if (mix != null) {
      mix.cases().forEach(c -> collect(c, out));
    }
  }

  private static void collect(
      io.github.nickliapin.tdc.model.Config.Switch sw,
      List<io.github.nickliapin.tdc.model.Config.Gen> out) {
    if (sw != null) {
      sw.entries().forEach(e -> collect(e.value(), out));
      collect(sw.fallback(), out);
    }
  }

  private static void collect(
      io.github.nickliapin.tdc.model.Config.Case c,
      List<io.github.nickliapin.tdc.model.Config.Gen> out) {
    if (c == null) {
      return;
    }
    for (io.github.nickliapin.tdc.model.Config.CasePart part : c.parts()) {
      collect(part.gen(), out);
      collect(part.mix(), out);
      collect(part.switchSpec(), out);
    }
  }

  private static long gcd(long a, long b) {
    return b == 0 ? a : gcd(b, a % b);
  }

  /** A positive whole number from {@code batch=}/{@code parallel=}, or the default. */
  static int parseCount(String raw, int fallback) {
    if (raw == null) {
      return fallback;
    }
    String text = Whitespace.trim(raw);
    if (text.isEmpty() || !text.chars().allMatch(c -> c >= '0' && c <= '9')) {
      return fallback;
    }
    try {
      int n = Integer.parseInt(text);
      return n > 0 ? n : fallback;
    } catch (NumberFormatException e) {
      return Integer.MAX_VALUE; // digits only, so it is past every run
    }
  }

  /**
   * The http columns of one run, one per generator and column, made on first use and kept — so
   * a reader building one row at a time reads the batches the previous row fetched instead of
   * asking again.
   *
   * <p>Held per thread while a run builds ({@link #open}), because the generators are static and
   * the run that owns them is the one on this thread.
   */
  public static final class Session implements AutoCloseable {
    private static final ThreadLocal<Session> CURRENT = new ThreadLocal<>();

    private final String envSeed;
    private final Path baseDir;
    private final int total;
    /** By generator IDENTITY: two generators written alike are still two columns. */
    private final Map<Object, Map<String, HttpColumn>> columns = new java.util.IdentityHashMap<>();
    private final Session previous;
    private final java.util.function.BiFunction<String, Integer, String> reader;
    private volatile int[] span;
    /** Keep every answer, because the columns of the run are read more than once. */
    private boolean keepAnswers;

    private Session(
        String envSeed,
        Path baseDir,
        int total,
        java.util.function.BiFunction<String, Integer, String> reader,
        Session previous) {
      this.envSeed = envSeed;
      this.baseDir = baseDir;
      this.total = total;
      this.reader = reader;
      this.previous = previous;
    }

    /**
     * Open the session for a run on this thread. {@code reader} reads a finished column at an
     * absolute row — what an {@code in=} column is sent up from.
     */
    public static Session open(
        String envSeed,
        Path baseDir,
        int total,
        java.util.function.BiFunction<String, Integer, String> reader) {
      Session made = new Session(envSeed, baseDir, total, reader, CURRENT.get());
      CURRENT.set(made);
      return made;
    }

    /** The session of the run building on this thread, or null. */
    public static Session current() {
      return CURRENT.get();
    }

    /**
     * A session no thread holds yet. The streaming engine keeps one for its whole run — rows are
     * written long after the engine is built — and makes it current ({@link #enter}) only while
     * an http generator is being read.
     */
    public static Session detached(
        String envSeed,
        Path baseDir,
        int total,
        java.util.function.BiFunction<String, Integer, String> reader,
        boolean keepAnswers) {
      Session made = new Session(envSeed, baseDir, total, reader, null);
      made.keepAnswers = keepAnswers;
      return made;
    }

    /** From here on every answer is kept: the rows of the run will be read more than once. */
    public void keepAnswers() {
      keepAnswers = true;
    }

    /** Make this the current session until the returned scope closes. */
    public Scope enter() {
      Session prior = CURRENT.get();
      CURRENT.set(this);
      return () -> {
        if (prior == null) {
          CURRENT.remove();
        } else {
          CURRENT.set(prior);
        }
      };
    }

    /** What {@link #enter} returns: closing it restores the session that was current before. */
    public interface Scope extends AutoCloseable {
      @Override
      void close();
    }

    /** Read ahead no further than rows {@code [start, stop)} — the rows this worker writes. */
    public void restrict(int start, int stop) {
      span = new int[] {start, stop};
    }

    /**
     * The same, for a worker of a split run, which owns blocks rather than one range: rows {@code
     * [start, stop)} are cut into blocks of {@code size} rows dealt in turn to {@code stride}
     * workers, and this one writes the blocks whose index leaves {@code offset} when divided by
     * {@code stride}. {@code size} must be a whole number of every column's batch.
     */
    public void restrict(int start, int stop, int size, int stride, int offset) {
      span = new int[] {start, stop, size, stride, offset};
    }

    /** Rows in the run — what every http column of it is long. */
    public int total() {
      return total;
    }

    /** The run's own reader of finished columns. */
    public String read(String name, int row) {
      String value = reader.apply(name, row);
      return value == null ? "" : value;
    }

    @Override
    public void close() {
      if (previous == null) {
        CURRENT.remove();
      } else {
        CURRENT.set(previous);
      }
    }

    /** The column for this generator, as {@code sequence} reads it. */
    public HttpColumn column(Object gen, Map<String, String> attrs, String sequence, int total) {
      Map<String, HttpColumn> bySequence =
          columns.computeIfAbsent(gen, key -> new HashMap<>());
      HttpColumn known = bySequence.get(sequence);
      if (known != null) {
        return known;
      }
      // Resolved per column and never cached: two sequences may sign with two different secrets,
      // and a config naming an unset variable should say so in terms of the sequence the reader
      // wrote.
      String secretSpec = attrs.get("secret");
      String secret = null;
      if (secretSpec != null && !Whitespace.trim(secretSpec).isEmpty()) {
        try {
          secret = HttpGen.resolveSecret(secretSpec, baseDir);
        } catch (HttpGen.SecretException e) {
          throw new ColumnException(
              "http service for sequence \"" + sequence + "\": " + e.getMessage(), e);
        }
      }
      String in = attrs.get("in");
      Spec spec =
          new Spec(
              sequence,
              attrs.getOrDefault("src", ""),
              in == null || Whitespace.trim(in).isEmpty() ? null : Whitespace.trim(in),
              HttpGen.seedFor(envSeed, sequence),
              secret,
              HttpGen.onError(attrs),
              HttpGen.timeoutMs(attrs.get("timeout")),
              batchOf(attrs),
              parseCount(attrs.get("parallel"), 1));
      HttpColumn made =
          new HttpColumn(spec, total, () -> span, keepAnswers ? new KeptAnswers() : null);
      bySequence.put(sequence, made);
      return made;
    }
  }
}
