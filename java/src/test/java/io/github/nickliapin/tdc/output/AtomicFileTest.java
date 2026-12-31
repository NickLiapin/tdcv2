package io.github.nickliapin.tdc.output;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.condition.DisabledOnOs;
import org.junit.jupiter.api.condition.OS;
import org.junit.jupiter.api.io.TempDir;

/**
 * A run's output reaches its destination whole, or not at all.
 *
 * <p>The shared CLI fixture pins what matters most — a failed run leaves the previous file byte
 * for byte, for text, Parquet and a parallel run. These pin the edges a config cannot reach: a
 * link stays a link, a device is written in place, and closing without a commit takes the partial
 * file with it.
 */
class AtomicFileTest {
  @TempDir Path dir;

  @Test
  void replacesTheDestinationOnlyOnCommit() throws IOException {
    Path out = dir.resolve("out.csv");
    Files.writeString(out, "old\n");
    try (AtomicFile file = AtomicFile.open(out)) {
      file.stream().write("new\n".getBytes(StandardCharsets.UTF_8));
      assertEquals("old\n", Files.readString(out));
      assertTrue(Files.exists(AtomicFile.partialPath(out, 1)));
      file.commit();
    }
    assertEquals("new\n", Files.readString(out));
    assertFalse(Files.exists(AtomicFile.partialPath(out, 1)));
  }

  @Test
  void twoRunsThatWriteOneDestinationHaveAPartialFileEach() throws IOException {
    Path out = dir.resolve("out.csv");
    try (AtomicFile first = AtomicFile.open(out)) {
      first.stream().write("first, begun\n".getBytes(StandardCharsets.UTF_8));
      try (AtomicFile second = AtomicFile.open(out)) {
        assertTrue(Files.exists(AtomicFile.partialPath(out, 2)));
        second.stream().write("second\n".getBytes(StandardCharsets.UTF_8));
        second.commit();
      }
      assertEquals("second\n", Files.readString(out));
      first.stream().write("first, finished\n".getBytes(StandardCharsets.UTF_8));
      first.commit();
    }
    assertEquals("first, begun\nfirst, finished\n", Files.readString(out));
    assertFalse(Files.exists(AtomicFile.partialPath(out, 1)));
    assertFalse(Files.exists(AtomicFile.partialPath(out, 2)));
  }

  @Test
  void aPartialFileAlreadyThereBelongsToAnotherRunAndStays() throws IOException {
    Path out = dir.resolve("out.csv");
    Files.writeString(AtomicFile.partialPath(out, 1), "another run");
    try (AtomicFile file = AtomicFile.open(out)) {
      file.stream().write("new\n".getBytes(StandardCharsets.UTF_8));
      file.commit();
    }
    assertEquals("new\n", Files.readString(out));
    assertEquals("another run", Files.readString(AtomicFile.partialPath(out, 1)));
  }

  @Test
  void closedWithoutACommitLeavesTheDestinationAndNoPartialFile() throws IOException {
    Path out = dir.resolve("out.csv");
    Files.writeString(out, "old\n");
    try (AtomicFile file = AtomicFile.open(out)) {
      file.stream().write("half of a ".getBytes(StandardCharsets.UTF_8));
    }
    assertEquals("old\n", Files.readString(out));
    assertFalse(Files.exists(AtomicFile.partialPath(out, 1)));
  }

  @Test
  void writesThroughASymbolicLinkWhichStaysALink() throws IOException {
    Path real = dir.resolve("real.csv");
    Path link = dir.resolve("link.csv");
    Files.writeString(real, "old\n");
    Files.createSymbolicLink(link, real);
    try (AtomicFile file = AtomicFile.open(link)) {
      file.stream().write("new\n".getBytes(StandardCharsets.UTF_8));
      file.commit();
    }
    assertTrue(Files.isSymbolicLink(link));
    assertEquals("new\n", Files.readString(real));
  }

  @Test
  @DisabledOnOs(value = OS.WINDOWS, disabledReason = "Windows has no files under /dev")
  void writesADeviceInPlace() throws IOException {
    try (AtomicFile file = AtomicFile.open(Path.of("/dev/null"))) {
      file.stream().write('x');
      file.commit();
    }
  }

  /**
   * On Linux the name behind {@code /dev/stdout} is {@code /proc/self/fd/pipe:[22826]}, which no
   * call finds, and the run stopped on it.
   */
  @Test
  @DisabledOnOs(value = OS.WINDOWS, disabledReason = "Windows has no files under /dev")
  void writesIntoThePipeBehindDevStdout() throws Exception {
    Path config =
        Files.writeString(
            dir.resolve("ids.tdc"),
            "<tdc><env count=\"3\"><sequence name=\"Id\"><gen type=\"increment\" value=\"1\"/>"
                + "</sequence></env><block><line><data>${{Id}}</data></line></block></tdc>");
    Path said = dir.resolve("said");
    Process run =
        new ProcessBuilder(
                Path.of(System.getProperty("java.home"), "bin", "java").toString(),
                "-cp",
                System.getProperty("java.class.path"),
                "io.github.nickliapin.tdc.cli.Main",
                config.toString(),
                "-o",
                "/dev/stdout")
            .redirectError(said.toFile())
            .start();
    String printed = new String(run.getInputStream().readAllBytes(), StandardCharsets.UTF_8);
    assertEquals(0, run.waitFor(), Files.readString(said));
    assertEquals("1\n2\n3\n", printed);
  }
}
