package io.github.nickliapin.tdc.cli;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

/**
 * What leaves the command line for a file or another program is UTF-8, whatever the system says.
 *
 * <p>Generated rows always were. The rest went through {@code System.out}, which on Windows, and on
 * Java 17 under {@code LANG=C}, encodes with the system's own charset: {@code tdcv2 format a.tdc >
 * b.tdc} wrote {@code "???"} where the config said {@code "Жук"}, and said nothing. The charset is
 * fixed when the process starts, so this needs a process of its own.
 */
class StdoutEncodingTest {

  @TempDir Path folder;

  @Test
  void formatKeepsTheLetters() throws Exception {
    Path config = folder.resolve("a.tdc");
    Files.writeString(
        config,
        "<tdc><env count=\"1\" seed=\"s\"><sequence name=\"A\"><gen type=\"text\" value=\"Жук\"/>"
            + "</sequence></env><block><line><data>${{A}}</data></line></block></tdc>");
    String printed = run("format", config.toString());
    assertTrue(printed.contains("value=\"Жук\""), printed);
  }

  @Test
  void initSaysWhereThePacksGo() throws Exception {
    String printed = run("init", "--yes");
    assertTrue(printed.contains("data packs → "), printed);
  }

  private String run(String... args) throws IOException, InterruptedException {
    List<String> command = new ArrayList<>();
    command.add(Path.of(System.getProperty("java.home"), "bin", "java").toString());
    command.add("-Dfile.encoding=windows-1252");
    command.add("-Dstdout.encoding=windows-1252");
    command.add("-cp");
    command.add(System.getProperty("java.class.path"));
    command.add(Main.class.getName());
    command.addAll(List.of(args));
    Process process =
        new ProcessBuilder(command).directory(folder.toFile()).redirectErrorStream(true).start();
    String printed = new String(process.getInputStream().readAllBytes(), StandardCharsets.UTF_8);
    assertEquals(0, process.waitFor(), printed);
    return printed;
  }
}
