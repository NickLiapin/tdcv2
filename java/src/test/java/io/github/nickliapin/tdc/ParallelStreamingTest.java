package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertNotNull;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicReference;
import java.util.stream.Stream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

/**
 * A split run streams its rows: nothing goes through the temp directory on the way out.
 *
 * <p>A split run used to write every worker's share to a temp file and copy the files out at the
 * end: the whole output on disk twice, nothing written until the last worker had finished, and the
 * files left behind when the run was killed. On stdout it did not split at all and said so.
 *
 * <p>The command line runs in a JVM of its own, so that its temp directory can be pointed at an
 * empty folder: a JVM reads {@code java.io.tmpdir} once, and this one has long since read it.
 */
class ParallelStreamingTest {

  // An exact percentage, a counter and a compound — each a different way for a seam between two
  // workers' blocks to go wrong — between an opening and a closing fixture.
  private static final String CONFIG =
      "<tdc><env count=\"20000\" seed=\"par-e2e\" inject=\"${{%}}\" mode=\"stream\">"
          + "<before><line><data>HEAD</data></line></before>"
          + "<after><line><data>TAIL</data></line></after>"
          + "<sequence name=\"G\"><gen type=\"text\" value=\"M,F\" percent=\"70,30\"/></sequence>"
          + "<sequence name=\"Id\"><gen type=\"increment\" value=\"1\"/></sequence>"
          + "<sequence name=\"K\">"
          + "<gen name=\"a\" type=\"text\" value=\"a0,a1,a2,a3,a4,a5,a6,a7,a8,a9\"/>"
          + "<gen name=\"b\" type=\"text\" value=\"b0,b1,b2,b3,b4,b5,b6,b7,b8,b9\"/>"
          + "<gen name=\"c\" type=\"text\" value=\"c0,c1,c2,c3,c4,c5,c6,c7,c8,c9\"/>"
          + "</sequence></env>"
          + "<block><line><data>${{Id}},${{G}},${{K.a}}${{K.b}}${{K.c}}</data></line></block>"
          + "</tdc>\n";

  /** The command line in a JVM of its own, with its temp directory at {@code tmp}. */
  private static Process cli(Path tmp, String... args) throws IOException {
    List<String> command = new ArrayList<>();
    command.add(Path.of(System.getProperty("java.home"), "bin", "java").toString());
    // The JVM's own performance-counter file is the one thing it would put in a temp folder.
    command.add("-XX:-UsePerfData");
    command.add("-Djava.io.tmpdir=" + tmp);
    command.add("-cp");
    command.add(System.getProperty("java.class.path"));
    command.add("io.github.nickliapin.tdc.cli.Main");
    command.addAll(List.of(args));
    return new ProcessBuilder(command).start();
  }

  private static List<String> entries(Path dir) {
    try (Stream<Path> list = Files.list(dir)) {
      return list.map(p -> p.getFileName().toString()).sorted().toList();
    } catch (IOException e) {
      return List.of("<cannot list " + dir + ": " + e.getMessage() + ">");
    }
  }

  /** Everything a stream holds, read on a thread of its own so a full pipe cannot stall the run. */
  private static Thread drain(InputStream in, ByteArrayOutputStream into, Runnable onFirst) {
    Thread reader =
        new Thread(
            () -> {
              byte[] buffer = new byte[1 << 16];
              boolean first = true;
              try {
                for (int n = in.read(buffer); n >= 0; n = in.read(buffer)) {
                  if (first && n > 0 && onFirst != null) {
                    onFirst.run();
                    first = false;
                  }
                  synchronized (into) {
                    into.write(buffer, 0, n);
                  }
                }
              } catch (IOException ignored) {
                // The process has gone; what arrived is what is compared.
              }
            });
    reader.start();
    return reader;
  }

  private record Ran(int exit, byte[] stdout, String stderr, List<String> tmpAtFirstByte) {}

  private static Ran run(Path tmp, String... args) throws Exception {
    Process process = cli(tmp, args);
    process.getOutputStream().close();
    AtomicReference<List<String>> atFirst = new AtomicReference<>();
    ByteArrayOutputStream out = new ByteArrayOutputStream();
    ByteArrayOutputStream err = new ByteArrayOutputStream();
    Thread stdout = drain(process.getInputStream(), out, () -> atFirst.set(entries(tmp)));
    Thread stderr = drain(process.getErrorStream(), err, null);
    assertTrue(process.waitFor(120, TimeUnit.SECONDS), "the command line did not finish");
    stdout.join();
    stderr.join();
    return new Ran(
        process.exitValue(),
        out.toByteArray(),
        err.toString(StandardCharsets.UTF_8),
        atFirst.get());
  }

  @Test
  @DisplayName("streams: the first rows arrive while the temp directory is still empty")
  void firstRowsBeforeAnyTempFile(@TempDir Path dir) throws Exception {
    Path config = dir.resolve("stream.tdc");
    Files.writeString(config, CONFIG, StandardCharsets.UTF_8);
    Path tmp = Files.createDirectory(dir.resolve("tmp"));

    Ran split = run(tmp, config.toString(), "--jobs", "4", "--now", "2026-01-01");
    assertEquals(0, split.exit(), split.stderr());
    // Nothing to say: --jobs is obeyed on stdout as it is with -o.
    assertEquals("", split.stderr());
    assertNotNull(split.tmpAtFirstByte(), "no output arrived");
    assertEquals(List.of(), split.tmpAtFirstByte(), "the rows went through the temp directory");

    Ran one = run(tmp, config.toString(), "--jobs", "1", "--now", "2026-01-01");
    assertEquals(0, one.exit(), one.stderr());
    assertEquals(20_000 + 2, new String(one.stdout(), StandardCharsets.UTF_8).split("\n").length);
    assertArrayEquals(one.stdout(), split.stdout(), "four workers printed other bytes than one");
  }

  @Test
  @DisplayName("a split run to a file puts nothing in the temp directory at any moment")
  void nothingInTempWritingAFile(@TempDir Path dir) throws Exception {
    // Larger, so the run lasts long enough to be watched: the temp files of the old split lived
    // exactly as long as the run did.
    Path config = dir.resolve("file.tdc");
    Files.writeString(
        config, CONFIG.replace("count=\"20000\"", "count=\"200000\""), StandardCharsets.UTF_8);
    Path tmp = Files.createDirectory(dir.resolve("tmp"));
    Path target = dir.resolve("out.txt");

    Process process =
        cli(tmp, config.toString(), "--jobs", "4", "--now", "2026-01-01", "-o", target.toString());
    process.getOutputStream().close();
    ByteArrayOutputStream err = new ByteArrayOutputStream();
    Thread stderr = drain(process.getErrorStream(), err, null);
    Thread stdout = drain(process.getInputStream(), new ByteArrayOutputStream(), null);
    List<String> seen = new ArrayList<>();
    while (process.isAlive()) {
      for (String name : entries(tmp)) {
        if (!seen.contains(name)) {
          seen.add(name);
        }
      }
      Thread.onSpinWait();
    }
    stderr.join();
    stdout.join();
    assertEquals(0, process.exitValue(), err.toString(StandardCharsets.UTF_8));
    assertEquals(List.of(), seen, "the split run wrote into the temp directory");

    Path single = dir.resolve("one.txt");
    TDC.options().configFile(config).now(1_767_225_600_000L).build().writeFile(single, 1);
    assertArrayEquals(
        Files.readAllBytes(single), Files.readAllBytes(target), "four workers wrote other bytes");
  }
}
