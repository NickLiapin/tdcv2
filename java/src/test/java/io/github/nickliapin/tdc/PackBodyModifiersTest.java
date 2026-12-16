package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;
import java.util.List;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.io.TempDir;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * {@code missing=}, {@code anomaly=}, {@code mask=} and {@code case=} on a pack whose body
 * apportions a share over the whole column.
 *
 * <p>The streaming engines build such a body over the run and read it at the cell's population
 * index. They used to hand that value out untouched, so every one of these attributes was dropped
 * there without a word, while the reference applies them on the row's own {@code #miss} and
 * {@code #anom} streams. The rows below are the reference's own bytes for this config, the same
 * on all three engines since the in-memory one keys those two draws per row too, and since the
 * flag is read off the very {@code #anom} draw that spiked the value. It cannot be a shared case:
 * it needs packs of its own on disk.
 */
class PackBodyModifiersTest {

  @TempDir static Path root;

  /** What the reference prints for {@link #CONFIG} on every engine. */
  private static final List<String> REFERENCE =
      List.of(
          "10-charlie Delta|30|false|(o) 10-Alpha brav|20-CHARLIE DELTA|",
          "NULL|20|false|(o) 30-Alpha brav|10-ALPHA BRAVO|",
          "10-Alpha bravo|200|true|(a) 10-charlie Delt|10-CHARLIE DELTA|10-charlie delta",
          "10-Alpha bravo|30|false|(a) 10-charlie Delt|10-ALPHA BRAVO|",
          "NULL|200|true|(o) 10-Alpha brav|30-ALPHA BRAVO|",
          "20-Alpha bravo|20|false|(o) 30-Alpha brav|10-ALPHA BRAVO|10-charlie delta",
          "10-Alpha bravo|30|false|(a) 10-charlie Delt|20-ALPHA BRAVO|",
          "20-Alpha bravo|100|true|(o) 20-Alpha brav|20-CHARLIE DELTA|",
          "NULL|100|true|(o) 10-Alpha brav|30-CHARLIE DELTA|",
          "10-Alpha bravo|10|false|(o) 20-Alpha brav|10-CHARLIE DELTA|10-charlie delta",
          "10-charlie Delta|20|false|(o) 30-Alpha brav|30-ALPHA BRAVO|",
          "20-Alpha bravo|30|false|(a) 10-charlie Delt|20-ALPHA BRAVO|20-alpha bravo",
          "10-Alpha bravo|20|false|(o) 10-Alpha brav|30-CHARLIE DELTA|",
          "30-Alpha bravo|100|true|(o) 30-Alpha brav|20-CHARLIE DELTA|10-charlie delta",
          "10-Alpha bravo|100|true|(a) 10-charlie Delt|30-CHARLIE DELTA|",
          "NULL|10|false|(a) 20-charlie Delt|10-CHARLIE DELTA|");

  private static final String PHRASE = "<gen type=\"template\" value=\"common.demo.phrase\"";
  private static final String AMOUNT = "<gen type=\"template\" value=\"common.demo.amount\"";

  /** One column per attribute, plus one under a subset so the population index is exercised. */
  private static final String CONFIG =
      "<tdc><env count=\"16\" seed=\"pbmods\" local=\"en\" %s>"
          + "<sequence name=\"G\"><gen type=\"text\" value=\"x,y\" percent=\"50,50\"/></sequence>"
          + "<sequence name=\"M\">" + PHRASE + " missing=\"0.3\" missing_as=\"NULL\"/></sequence>"
          + "<sequence name=\"A\">" + AMOUNT + " anomaly=\"0.4\" anomaly_flag=\"F\"/></sequence>"
          + "<sequence name=\"K\">" + PHRASE + " mask=\"(x[-1]) *\"/></sequence>"
          + "<sequence name=\"C\">" + PHRASE + " case=\"upper\"/></sequence>"
          + "<sequence name=\"P\" parent=\"G.x\">" + PHRASE + " case=\"lower\" missing=\"0.3\"/>"
          + "</sequence></env>"
          + "<block><line><data>${{M}}|${{A}}|${{F}}|${{K}}|${{C}}|${{P}}</data></line></block>"
          + "</tdc>";

  private static void writePacks() throws IOException {
    Path dir = root.resolve("common").resolve("demo");
    Files.createDirectories(dir);
    Files.writeString(
        dir.resolve("phrase.tdc"),
        String.join(
            "\n",
            "---",
            "address: common.demo.phrase",
            "generator: tdc",
            "---",
            "<sequence name=\"n\"><gen type=\"text\" value=\"10,20,30\" percent=\"50,30,20\"/>"
                + "</sequence>",
            "<sequence name=\"w\"><gen type=\"text\" value=\"Alpha bravo,charlie Delta\""
                + " percent=\"60,40\"/></sequence>",
            "<data>${{n}}-${{w}}</data>"));
    Files.writeString(
        dir.resolve("amount.tdc"),
        String.join(
            "\n",
            "---",
            "address: common.demo.amount",
            "generator: tdc",
            "---",
            "<sequence name=\"n\"><gen type=\"text\" value=\"10,20,30\" percent=\"50,30,20\"/>"
                + "</sequence>",
            "<data>${{n}}</data>"));
  }

  @ParameterizedTest(name = "{0}")
  @ValueSource(strings = {"mode=\"memory\"", "mode=\"stream\"", "engine=\"3\""})
  @DisplayName("every engine applies the cell's modifiers to a whole-column pack body")
  void streamingEnginesMatchTheReference(String engine) throws IOException {
    writePacks();
    String text =
        TDC.options()
            .configString(String.format(CONFIG, engine))
            .dataPaths(List.of(root))
            .build()
            .toString();
    List<String> rows = Arrays.stream(text.split("\n")).filter(line -> !line.isEmpty()).toList();
    assertEquals(REFERENCE, rows, engine);
  }
}
