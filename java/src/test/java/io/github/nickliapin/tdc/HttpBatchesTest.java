package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import com.sun.net.httpserver.HttpExchange;
import com.sun.net.httpserver.HttpServer;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.List;
import java.util.Set;
import java.util.TreeSet;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.stream.Stream;
import org.junit.jupiter.api.DynamicTest;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.TestFactory;

/**
 * {@code fixtures/cross-language/http-batches.json}, against a real local service.
 *
 * <p>The other four implementations run the same file; between them they hold the batch contract
 * — what each request carries, where each answer lands, and what a column reading an answer sees —
 * to one behaviour.
 */
class HttpBatchesTest {

  private static final ObjectMapper JSON = new ObjectMapper();

  private record Seen(int count, int offset, Integer total, Integer input) {}

  private static JsonNode fixture() throws IOException {
    String dir = System.getProperty("tdc.fixtures");
    assertTrue(dir != null && !dir.isBlank(), "system property tdc.fixtures is not set");
    return JSON.readTree(
        Files.readString(Path.of(dir, "cross-language", "http-batches.json")));
  }

  /** A running copy of one of the fixture's services. */
  private static final class Service implements AutoCloseable {
    final HttpServer server;
    final String url;
    final List<Seen> seen = Collections.synchronizedList(new ArrayList<>());
    final List<String> seeds = Collections.synchronizedList(new ArrayList<>());
    private final AtomicInteger answers = new AtomicInteger();

    Service(String name) throws IOException {
      server = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
      server.setExecutor(Executors.newCachedThreadPool());
      server.createContext("/gen", exchange -> handle(name, exchange));
      server.start();
      url = "http://127.0.0.1:" + server.getAddress().getPort() + "/gen";
    }

    private void handle(String name, HttpExchange exchange) throws IOException {
      var headers = exchange.getRequestHeaders();
      int count = Integer.parseInt(headers.getFirst("X-TDC-Count"));
      String offsetHeader = headers.getFirst("X-TDC-Offset");
      int offset = offsetHeader == null ? 0 : Integer.parseInt(offsetHeader);
      String totalHeader = headers.getFirst("X-TDC-Total");
      String declared = headers.getFirst("X-TDC-Input");
      String body;
      try (InputStream in = exchange.getRequestBody()) {
        body = new String(in.readAllBytes(), StandardCharsets.UTF_8);
      }
      List<String> inputs =
          declared == null || "0".equals(declared)
              ? List.of()
              : body.isEmpty() ? List.of("") : List.of(body.split("\n", -1));
      String seed = headers.getFirst("X-TDC-Seed");
      seeds.add(seed == null ? "" : seed);
      int served;
      synchronized (seen) {
        seen.add(
            new Seen(
                count,
                offset,
                totalHeader == null ? null : Integer.valueOf(totalHeader),
                declared == null ? null : Integer.valueOf(declared)));
        served = seen.size();
      }

      int status = 200;
      List<String> lines = new ArrayList<>();
      boolean echo = true;
      if ("fail-second".equals(name) && served > 1) {
        status = 500;
      } else if ("upper".equals(name) || "upper-no-echo".equals(name)) {
        for (String line : inputs) {
          lines.add("H" + line);
        }
        echo = "upper".equals(name);
      } else if (name.startsWith("echo")) {
        lines.addAll(inputs);
        if (!"echo".equals(name)) {
          lines.add(""); // a last line of nothing is a line break after the one before it
        }
      } else if ("row-repeat".equals(name)) {
        for (int i = 0; i < count; i++) {
          lines.add("r" + (offset + i == 3 ? 1 : offset + i));
        }
      } else if ("fresh".equals(name)) {
        // Never the same answer twice: a batch asked for again shows in the data.
        for (int i = 0; i < count; i++) {
          lines.add("a" + answers.incrementAndGet());
        }
      } else if ("fresh-long".equals(name)) {
        for (int i = 0; i < count; i++) {
          lines.add("a" + answers.incrementAndGet() + "ю".repeat(300_000));
        }
      } else if ("row-no-echo".equals(name)) {
        for (int i = 0; i < count; i++) {
          lines.add("r" + i);
        }
        echo = false;
      } else {
        for (int i = 0; i < count; i++) {
          lines.add("r" + (offset + i));
        }
      }
      byte[] payload = payload(name, lines);
      exchange.getResponseHeaders().set("Content-Type", "text/plain");
      if (echo) {
        exchange.getResponseHeaders().set("X-TDC-Offset", String.valueOf(offset));
      }
      exchange.sendResponseHeaders(status, payload.length == 0 ? -1 : payload.length);
      try (OutputStream out = exchange.getResponseBody()) {
        out.write(payload);
      }
    }

    private static byte[] payload(String name, List<String> lines) {
      if ("not-utf8".equals(name)) {
        // The two letters below are the bytes C4 C0 in this encoding.
        return String.join("\n", Collections.nCopies(lines.size(), "\u00C4\u00C0"))
            .getBytes(StandardCharsets.ISO_8859_1);
      }
      String text =
          "echo-windows".equals(name)
              ? "\uFEFF" + String.join("\r\n", lines)
              : String.join("\n", lines);
      return text.getBytes(StandardCharsets.UTF_8);
    }

    @Override
    public void close() {
      server.stop(0);
    }
  }

  @Test
  void everyServiceTheFixtureNamesIsRunHere() throws IOException {
    Set<String> names = new TreeSet<>();
    fixture().get("services").fieldNames().forEachRemaining(names::add);
    assertEquals(
        new TreeSet<>(
            List.of(
                "echo",
                "echo-nl",
                "echo-windows",
                "fail-second",
                "not-utf8",
                "row",
                "row-no-echo",
                "row-repeat",
                "upper",
                "upper-no-echo")),
        names);
  }

  @Test
  void aParallelSplitFallsOnBatchBoundariesSoNoBatchIsFetchedTwice() {
    // The same splits as the TypeScript and Python twins.
    assertEquals(
        List.of(List.of(0, 40), List.of(40, 70), List.of(70, 100)),
        spans(io.github.nickliapin.tdc.engine.Parallel.shards(100, 3, 10)));
    assertEquals(
        List.of(List.of(0, 50), List.of(50, 95)),
        spans(io.github.nickliapin.tdc.engine.Parallel.shards(95, 2, 10)));
    assertEquals(
        List.of(List.of(0, 10), List.of(10, 20), List.of(20, 25)),
        spans(io.github.nickliapin.tdc.engine.Parallel.shards(25, 8, 10)));
  }

  @Test
  void everyHttpGeneratorIsFoundWhereverItSits() {
    String text =
        "<tdc><env count=\"3\" seed=\"s\">"
            + "<sequence name=\"K\"><gen type=\"text\" value=\"x,y\"/></sequence>"
            + "<switch name=\"S\" on=\"K\"><case is=\"x\"><gen type=\"http\""
            + " src=\"http://127.0.0.1:9/\" batch=\"4\"/></case><default><gen type=\"text\""
            + " value=\"-\"/></default></switch>"
            + "<sequence name=\"F\"><gen name=\"a\" type=\"http\" src=\"http://127.0.0.1:9/\""
            + " batch=\"6\"/><gen name=\"b\" type=\"text\" value=\"z\"/></sequence>"
            + "</env><block><line><data>${{S}}</data></line></block></tdc>";
    io.github.nickliapin.tdc.model.Config config =
        io.github.nickliapin.tdc.parser.ConfigBuilder.build(
            io.github.nickliapin.tdc.parser.TdcParserFacade.parse(text).tree());
    List<Integer> sizes =
        new ArrayList<>(io.github.nickliapin.tdc.generators.HttpColumn.batchesIn(config));
    Collections.sort(sizes);
    assertEquals(List.of(4, 6), sizes);
    assertEquals(12, io.github.nickliapin.tdc.generators.HttpColumn.alignment(config));
  }

  @Test
  void aWorkerReadsAheadNoFurtherThanItsOwnRows() throws Exception {
    // A worker renders a range; the batch after its last row belongs to the next worker.
    int[][] cases = {{0, 20, 0, 10}, {20, 40, 20, 30}};
    for (int[] c : cases) {
      try (Service service = new Service("row")) {
        String text =
            "<tdc><env count=\"40\" seed=\"s\"><sequence name=\"Out\"><gen type=\"http\" src=\""
                + service.url
                + "\" batch=\"10\"/></sequence></env><block><line><data>${{Out}}</data></line>"
                + "</block></tdc>";
        io.github.nickliapin.tdc.model.Config config =
            io.github.nickliapin.tdc.parser.ConfigBuilder.build(
                io.github.nickliapin.tdc.parser.TdcParserFacade.parse(text).tree());
        StringBuilder out = new StringBuilder();
        io.github.nickliapin.tdc.engine.StreamEngine.renderRows(
            config,
            io.github.nickliapin.tdc.packs.DataPacks.bundled(),
            0L,
            null,
            out,
            c[0],
            c[1]);
        assertEquals("r" + c[0], out.toString().split("\n")[0]);
        // A request sent ahead travels on its own thread; give one the time to arrive, since
        // what is checked is that none does.
        Thread.sleep(500);
        List<Integer> offsets = new ArrayList<>();
        service.seen.forEach(s -> offsets.add(s.offset()));
        Collections.sort(offsets);
        assertEquals(List.of(c[2], c[3]), offsets);
      }
    }
  }

  @Test
  void aStreamedWorkerAsksOnlyForTheBatchesInItsOwnBlocks() throws Exception {
    // Under a streamed split a worker owns every other block, not one range: reading ahead into
    // the block between its own would send that batch twice.
    try (Service service = new Service("row")) {
      String text =
          "<tdc><env count=\"60\" seed=\"s\"><sequence name=\"Out\"><gen type=\"http\" src=\""
              + service.url
              + "\" batch=\"10\"/></sequence></env><block><line><data>${{Out}}</data></line>"
              + "</block></tdc>";
      io.github.nickliapin.tdc.model.Config config =
          io.github.nickliapin.tdc.parser.ConfigBuilder.build(
              io.github.nickliapin.tdc.parser.TdcParserFacade.parse(text).tree());
      // Worker 0 of 2, blocks of 20 rows: it owns rows 0–19 and 40–59.
      io.github.nickliapin.tdc.engine.StreamEngine.Prepared worker =
          io.github.nickliapin.tdc.engine.StreamEngine.prepare(
              config,
              io.github.nickliapin.tdc.packs.DataPacks.bundled(),
              0L,
              null,
              null,
              false,
              null,
              20,
              2,
              0);
      StringBuilder out = new StringBuilder();
      worker.writeRows(out, 0, 20);
      worker.writeRows(out, 40, 60);
      List<String> want = new ArrayList<>();
      for (int i = 0; i < 20; i++) {
        want.add("r" + i);
      }
      for (int i = 40; i < 60; i++) {
        want.add("r" + i);
      }
      assertEquals(want, List.of(out.toString().split("\n")));
      // A request sent ahead travels on its own thread; give one the time to arrive, since what
      // is checked is that none does.
      Thread.sleep(500);
      List<Integer> offsets = new ArrayList<>();
      service.seen.forEach(s -> offsets.add(s.offset()));
      Collections.sort(offsets);
      assertEquals(List.of(0, 10, 40, 50), offsets);
    }
  }

  @TestFactory
  Stream<DynamicTest> oneObjectAsksTheServiceOnceWhateverIsReadFromIt() {
    return Stream.of(1, 2, 3)
        .map(engine -> DynamicTest.dynamicTest("engine " + engine, () -> askedOnce(engine)));
  }

  private static void askedOnce(int engine) throws IOException {
    Path dir = Files.createTempDirectory("tdc-one-run-");
    Path file = dir.resolve("out.txt");
    try (Service service = new Service("fresh")) {
      // Ten batches a column: more than a column keeps in memory.
      String http = "type=\"http\" src=\"" + service.url + "\" batch=\"3\"";
      String text =
          "<tdc><env count=\"30\" seed=\"s\">"
              + "<sequence name=\"N\"><gen type=\"increment\"/></sequence>"
              + "<sequence name=\"Id\"><gen " + http + "/></sequence>"
              + "<sequence name=\"Hash\"><gen " + http + " in=\"N\" parallel=\"2\"/></sequence>"
              + "<sequence name=\"Loud\"><gen " + http + " case=\"upper\" missing=\"0.4\"/></sequence>"
              + "<sequence name=\"Pair\"><gen name=\"a\" type=\"text\" value=\"x\"/><gen name=\"b\" "
              + http + "/></sequence></env><block><line><data>${{Id}},${{Hash}},${{Loud}},${{Pair.b}}"
              + "</data></line></block></tdc>";
      TDC tdc = render(text, engine);
      String first = tdc.toString();
      List<String> lines = List.of(first.split("\n"));
      assertEquals(30, lines.size());

      assertEquals(first, tdc.toString());
      assertEquals(lines, tdc.toList().stream().map(HttpBatchesTest::line).toList());
      assertEquals(lines.get(17), line(tdc.getAt(17)));
      assertEquals(lines.get(2), line(tdc.getAt(2)));
      assertEquals(
          lines.stream().map(l -> l.split(",")[1]).toList(),
          List.of((String[]) tdc.toColumns().get("Hash")));
      tdc.writeFile(file);
      assertEquals(first, Files.readString(file));
      tdc.writeFile(file, 2);
      assertEquals(first, Files.readString(file));

      // Four columns of ten batches, each asked for once whatever was read.
      assertEquals(40, service.seen.size());
    } finally {
      Files.deleteIfExists(file);
      Files.deleteIfExists(dir);
    }
  }

  @Test
  void answersTooManyForMemoryAreKeptInAFile() throws IOException {
    try (Service service = new Service("fresh-long")) {
      // Six batches of 1.2 MB and more: the first ones stay in memory, the others go to disk.
      TDC tdc =
          TDC.options()
              .configString(
                  "<tdc><env count=\"12\" seed=\"s\" mode=\"disk\"><sequence name=\"Id\"><gen type=\"http\""
                      + " src=\"" + service.url + "\" batch=\"2\"/></sequence></env><block><line>"
                      + "<data>${{Id}}</data></line></block></tdc>")
              .build();
      String text = tdc.toString();
      StringBuilder rows = new StringBuilder();
      tdc.toList().forEach(row -> rows.append(row.get("Id")).append('\n'));
      // Compared as truth values: a failure would print megabytes otherwise.
      assertTrue(tdc.toString().equals(text));
      assertTrue(rows.toString().equals(text));
      assertEquals(6, service.seen.size());
    }
  }

  private static String line(TDC.Row row) {
    return Stream.of("Id", "Hash", "Loud", "Pair.b")
        .map(name -> row.get(name) == null ? "" : row.get(name))
        .collect(java.util.stream.Collectors.joining(","));
  }

  private static List<List<Integer>> spans(List<int[]> ranges) {
    return ranges.stream().map(r -> List.of(r[0], r[1])).toList();
  }

  @TestFactory
  Stream<DynamicTest> everySharedHttpCase() throws IOException {
    List<DynamicTest> tests = new ArrayList<>();
    // Every engine reads the same batches: the in-memory one a column at a time, the two
    // streaming ones a row at a time. 0 is the router's choice.
    for (JsonNode c : fixture().get("cases")) {
      for (int engine : new int[] {0, 1, 2, 3}) {
        String label = c.get("name").asText() + " (engine " + (engine == 0 ? "auto" : engine) + ")";
        tests.add(DynamicTest.dynamicTest(label, () -> run(c, engine)));
      }
    }
    return tests.stream();
  }

  private static TDC render(String text, int engine) {
    TDC.Options options = TDC.options().configString(text);
    return (engine == 0 ? options : options.engine(engine)).build();
  }

  private static void run(JsonNode c, int engine) throws IOException {
    try (Service service = new Service(c.get("service").asText())) {
      String text = c.get("config").asText().replace("{{SRC}}", service.url);
      if (c.has("error")) {
        String want = c.get("error").asText().replace("{{SRC}}", service.url);
        RuntimeException e =
            assertThrows(
                RuntimeException.class,
                () -> render(text, engine).toString());
        assertTrue(
            String.valueOf(e.getMessage()).contains(want),
            "got " + e.getMessage() + "\nwant " + want);
      } else {
        assertEquals(
            c.get("output").asText(), render(text, engine).toString());
      }
      if (c.has("requests")) {
        List<Seen> want = new ArrayList<>();
        for (JsonNode r : c.get("requests")) {
          want.add(
              new Seen(
                  r.get("count").asInt(),
                  r.get("offset").asInt(),
                  r.get("total").isNull() ? null : r.get("total").asInt(),
                  r.get("input").isNull() ? null : r.get("input").asInt()));
        }
        List<Seen> seen = new ArrayList<>(service.seen);
        seen.sort(Comparator.comparingInt(Seen::offset));
        assertEquals(want, seen);
      }
      if (c.has("seeds")) {
        List<String> want = new ArrayList<>();
        c.get("seeds").forEach(s -> want.add(s.asText()));
        List<String> got = new ArrayList<>(service.seeds);
        Collections.sort(got);
        assertEquals(want, got);
      }
    }
  }
}
