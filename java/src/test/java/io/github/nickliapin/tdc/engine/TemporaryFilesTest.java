package io.github.nickliapin.tdc.engine;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.List;
import java.util.stream.Stream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.condition.DisabledOnOs;
import org.junit.jupiter.api.condition.OS;
import org.junit.jupiter.api.io.TempDir;

/**
 * A run's temporary files: where they go, and that they go away again.
 *
 * <p>A hunt for repeated records writes its piles on disk. They used to go beside the config, so a
 * config in a folder that cannot be written to stopped the run, and a run that failed or was stopped
 * left them there.
 */
class TemporaryFilesTest {
  private static final String PAIRS =
      """
      <tdc><env count="1000000" seed="b" local="en" mode="disk"><uniq>
        <sequence name="A"><gen type="number" value="1..60000"/></sequence>
        <sequence name="B"><gen type="number" value="1..60000"/></sequence>
      </uniq></env><block><line><data>${{A}},${{B}}</data></line></block></tdc>
      """;

  @TempDir Path root;

  @Test
  @DisplayName("a hunt that fails on a row removes its piles")
  void aFailedHuntLeavesNothing() throws IOException {
    String systems = System.setProperty("java.io.tmpdir", root.toString());
    try {
      ExactUniq.Resolver broken =
          row -> {
            if (row == 700) {
              assertEquals(1, names(root).size());
              throw new IllegalArgumentException("row 700 has no value");
            }
            return String.valueOf(row);
          };
      assertThrows(IllegalArgumentException.class, () -> hunt(broken));
      assertEquals(List.of(), names(root));
    } finally {
      System.setProperty("java.io.tmpdir", systems);
    }
  }

  @Test
  @DisplayName("a temporary folder that cannot be written to is named")
  void anUnusableFolderIsNamed() {
    Path absent = root.resolve("absent");
    String systems = System.setProperty("java.io.tmpdir", absent.toString());
    try {
      var refused = assertThrows(IllegalStateException.class, () -> hunt(String::valueOf));
      assertTrue(
          refused
              .getMessage()
              .startsWith("cannot write temporary files to \"" + absent + "\" — set "),
          refused.getMessage());
    } finally {
      System.setProperty("java.io.tmpdir", systems);
    }
  }

  private static void hunt(ExactUniq.Resolver column) {
    ExactUniq.repair(
        List.of("A"), List.of(column), 1000, "\"g\"", null, null, null, 4, null, null);
  }

  @Test
  @DisabledOnOs(OS.WINDOWS)
  @DisplayName("a stopped run leaves nothing")
  void aStoppedRunLeavesNothing() throws Exception {
    Path temp = Files.createDirectory(root.resolve("temp"));
    Path configs = Files.createDirectory(root.resolve("configs"));
    Path config = Files.writeString(configs.resolve("pairs.tdc"), PAIRS);
    File folder = configs.toFile();
    assertTrue(folder.setWritable(false));
    Path said = root.resolve("said");
    ProcessBuilder command =
        new ProcessBuilder(
            Path.of(System.getProperty("java.home"), "bin", "java").toString(),
            "-cp",
            System.getProperty("java.class.path"),
            "io.github.nickliapin.tdc.cli.Main",
            config.toString(),
            "-o",
            root.resolve("out.csv").toString());
    command.environment().put("TMPDIR", temp.toString());
    Process run = command.redirectErrorStream(true).redirectOutput(said.toFile()).start();
    try {
      long end = System.nanoTime() + 60_000_000_000L;
      while (names(temp).stream().noneMatch(name -> name.startsWith("tdc-fp-"))) {
        assertTrue(System.nanoTime() < end && run.isAlive(), "no piles: " + Files.readString(said));
        Thread.sleep(5);
      }
      // Not Ctrl-C's signal: a test run started in the background has that one ignored, and so do
      // its children. The JVM treats the two alike.
      run.destroy();
      assertEquals(143, run.waitFor());
      assertEquals("", Files.readString(said, StandardCharsets.UTF_8));
      assertEquals(List.of(), names(temp));
      assertEquals(List.of("pairs.tdc"), names(configs));
      assertEquals(List.of("configs", "said", "temp"), names(root));
    } finally {
      run.destroyForcibly();
      folder.setWritable(true);
    }
  }

  /**
   * Between the file being made and the JVM knowing that it is to be removed there was a gap, and in
   * a third of the runs stopped this soon the file stayed.
   */
  @Test
  @DisabledOnOs(OS.WINDOWS)
  @DisplayName("a run stopped the moment its output is opened leaves nothing")
  void aRunStoppedAtOnceLeavesNothing() throws Exception {
    Path config =
        Files.writeString(root.resolve("pairs.tdc"), PAIRS.replaceAll("</?uniq>", ""));
    Path partial = root.resolve("out.csv.partial");
    for (int i = 0; i < 4; i++) {
      Process run =
          new ProcessBuilder(
                  Path.of(System.getProperty("java.home"), "bin", "java").toString(),
                  "-cp",
                  System.getProperty("java.class.path"),
                  "io.github.nickliapin.tdc.cli.Main",
                  config.toString(),
                  "-o",
                  root.resolve("out.csv").toString())
              .redirectErrorStream(true)
              .redirectOutput(ProcessBuilder.Redirect.DISCARD)
              .start();
      try {
        long end = System.nanoTime() + 60_000_000_000L;
        // Without a pause: a look every few milliseconds comes too late.
        while (Files.notExists(partial)) {
          assertTrue(System.nanoTime() < end && run.isAlive(), "no output was opened");
        }
        run.destroy();
        assertEquals(143, run.waitFor());
        assertEquals(List.of("pairs.tdc"), names(root));
      } finally {
        run.destroyForcibly();
      }
    }
  }

  private static List<String> names(Path folder) {
    try (Stream<Path> inside = Files.list(folder)) {
      return inside.map(path -> path.getFileName().toString()).sorted().toList();
    } catch (IOException e) {
      throw new java.io.UncheckedIOException(e);
    }
  }
}
