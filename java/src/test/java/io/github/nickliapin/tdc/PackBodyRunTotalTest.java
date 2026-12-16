package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;
import java.util.List;
import java.util.stream.Stream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.io.TempDir;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.Arguments;
import org.junit.jupiter.params.provider.MethodSource;

/**
 * A pack body's {@code _total} and {@code _last} under a subset — the port of the reference's
 * "a body's _total and _last under a subset" in {@code test/data-pack/generator.test.ts}.
 *
 * <p>A body that apportions a share is built over every population index its column reaches.
 * Under a subset that span is neither the run nor the subset, and the in-memory engine used to
 * report it as {@code _total} where the streaming engines, which build the body over the run,
 * reported the run. Both now speak for the run, on every engine and under every kind of subset.
 * It cannot be a shared case: it needs a pack of its own on disk.
 */
class PackBodyRunTotalTest {

  @TempDir static Path root;

  private static final String G =
      "<sequence name=\"G\"><gen type=\"text\" value=\"a,b\" percent=\"50,50\"/></sequence>";
  private static final String TICK = "<gen type=\"template\" value=\"common.demo.tick\"/>";

  private static Stream<Arguments> shapes() {
    return Stream.of(
        Arguments.of(
            "a parent= child", G + "<sequence name=\"T\" parent=\"G.a\">" + TICK + "</sequence>"),
        Arguments.of(
            "a switch case",
            G
                + "<switch name=\"T\" on=\"G\"><case is=\"a\">"
                + TICK
                + "</case><default><gen type=\"text\" value=\"-\"/></default></switch>"),
        Arguments.of(
            "a mix case",
            G
                + "<mix name=\"T\" percent=\"30,70\"><case>"
                + TICK
                + "</case><case><gen type=\"text\" value=\"-\"/></case></mix>"),
        Arguments.of(
            "an if= branch",
            G
                + "<sequence name=\"T\"><gen if=\"G == 'a'\" type=\"template\""
                + " value=\"common.demo.tick\"/><gen type=\"text\" value=\"-\"/></sequence>"),
        Arguments.of("the whole run", G + "<sequence name=\"T\">" + TICK + "</sequence>"));
  }

  private static void writePack() throws IOException {
    Path dir = root.resolve("common").resolve("demo");
    Files.createDirectories(dir);
    Path pack = dir.resolve("tick.tdc");
    if (Files.exists(pack)) {
      return;
    }
    Files.writeString(
        pack,
        String.join(
            "\n",
            "---",
            "address: common.demo.tick",
            "generator: tdc",
            "---",
            "<sequence name=\"s\"><gen type=\"text\" value=\"x,y\" percent=\"50,50\"/></sequence>",
            "<data>${{s}}${{_count}}/${{_total}}:${{_last}}</data>"));
  }

  private static List<String> render(String body, String mode) throws IOException {
    writePack();
    String config =
        "<tdc><env count=\"20\" seed=\"d5\" local=\"en\" inject=\"${{%}}\" "
            + mode
            + ">"
            + body
            + "</env><block><line><data>${{T}}</data></line></block></tdc>";
    String text = TDC.options().configString(config).dataPaths(List.of(root)).build().toString();
    return Arrays.stream(text.split("\n")).filter(line -> !line.isEmpty()).toList();
  }

  @ParameterizedTest(name = "{0}: every engine prints the run's total")
  @MethodSource("shapes")
  @DisplayName("a body's _total and _last answer for the run under every kind of subset")
  void runTotal(String name, String body) throws IOException {
    List<String> memory = render(body, "mode=\"memory\"");
    assertEquals(memory, render(body, "mode=\"stream\""), name + ": stream");
    assertEquals(memory, render(body, "engine=\"3\""), name + ": engine 3");
    List<String> ticks = memory.stream().filter(v -> !"-".equals(v)).toList();
    assertFalse(ticks.isEmpty(), name);
    for (String v : ticks) {
      assertTrue(v.matches("^[xy]\\d+/20:(true|false)$"), name + ": " + v);
    }
  }
}
