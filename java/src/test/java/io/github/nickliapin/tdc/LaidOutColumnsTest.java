package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.time.Instant;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeSet;
import java.util.function.Predicate;
import java.util.stream.Stream;
import org.junit.jupiter.api.BeforeAll;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.Arguments;
import org.junit.jupiter.params.provider.MethodSource;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * Columns that are LAID OUT over the run rather than drawn a row at a time, on all three engines.
 *
 * <p>The shared cases pin a handful of rows; these run longer columns of every such shape and ask
 * the engines to agree with each other, the way the reference's own suite asks it. They exist for
 * the places the shared cases cannot reach: packs written to disk for the test, and properties —
 * "missing= blanked about 30%, not half", "a blanked cell is never flagged", "every element is
 * labelled" — that a fixed list of rows only shows by accident.
 *
 * <p>Each group names the disagreement it guards against: modifiers drawn off the running PRNG on
 * one engine and off the keyed {@code #miss}/{@code #anom} streams on the others; modifiers applied
 * twice to number length groups; {@code repeat=} dropped on a whole-column pack body; a listed
 * repeat with no per-element flag; a single-{@code <gen>} pack body printing its own marker; and a
 * row link read by the field's position in its subset instead of by the output row.
 */
class LaidOutColumnsTest {

  @TempDir static Path dir;

  private static final long NOW = Instant.parse("2026-07-23T00:00:00Z").toEpochMilli();

  private static final Map<String, String> CODE =
      Map.of("Avon", "AV", "Brent", "BR", "Cora", "CO", "Dale", "DA", "Elm", "EL");

  @BeforeAll
  static void writeFiles() throws IOException {
    Files.writeString(dir.resolve("codes.txt"), "101\n202\n303\n404\n505\n");
    Files.writeString(
        dir.resolve("cities.csv"), "city,pop,code\nAvon,10,11\nBrent,30,22\nCora,60,33\n");
    Files.writeString(dir.resolve("ages.txt"), "34\n41\n29\n55\n62\n18\n47\n");
    Files.writeString(
        dir.resolve("linked.csv"),
        "city,code,pop\nAvon,AV,10\nBrent,BR,30\nCora,CO,60\nDale,DA,20\nElm,EL,40\n");

    Path es = dir.resolve("es");
    Files.createDirectories(es.resolve("person"));
    Files.writeString(es.resolve("_locale.json"), "{ \"code\": \"es\", \"direction\": \"ltr\" }");
    Files.writeString(
        es.resolve("person").resolve("single.txt"),
        String.join(
            "\n",
            "---",
            "address: es.person.single",
            "generator: tdc",
            "locale: es",
            "---",
            "<gen type=\"text\" value=\"AAA,BBB\" percent=\"70,30\"/>",
            ""));
    Files.writeString(
        es.resolve("person").resolve("share.txt"),
        String.join(
            "\n",
            "---",
            "address: es.person.share",
            "generator: tdc",
            "locale: es",
            "---",
            "<mix name=\"M\" percent=\"60,40\">",
            "  <case><gen type=\"text\" value=\"AAA,CCC\"/></case>",
            "  <case><gen type=\"text\" value=\"BBB\"/></case>",
            "</mix>",
            "<data>${{M}}</data>",
            ""));
  }

  private static String onEngine(String config, int engine) {
    return TDC.options()
        .configString(config)
        .engine(engine)
        .now(NOW)
        .dataPaths(List.of(dir))
        .build()
        .toString();
  }

  /** Every engine's text for one config, in engine order. */
  private static List<String> onEveryEngine(String config) {
    return List.of(onEngine(config, 1), onEngine(config, 2), onEngine(config, 3));
  }

  private static void assertAgree(List<String> texts) {
    assertEquals(texts.get(0), texts.get(1), "engine 2");
    assertEquals(texts.get(0), texts.get(2), "engine 3");
  }

  private static List<String[]> rowsOf(String text) {
    List<String[]> out = new ArrayList<>();
    for (String line : text.split("\n")) {
      if (!line.isEmpty()) {
        out.add(line.split("\\|", -1));
      }
    }
    return out;
  }

  private static final String MODIFIERS =
      "missing=\"0.3\" anomaly=\"0.3\" anomaly_factor=\"10\" anomaly_flag=\"F\"";

  /** One column of each shape the streaming engines lay out whole; every value is a number. */
  static Stream<Arguments> laidOut() {
    return Stream.of(
        Arguments.of(
            "a pack whose body declares a share",
            "type=\"template\" value=\"iceland.finance.bankCode\""),
        Arguments.of("a weighted pack", "type=\"template\" value=\"usa.phoneAreaCode\""),
        Arguments.of("number length groups", "type=\"number\" length=\"2,4\" percent=\"50,50\""),
        Arguments.of(
            "a date walked in order",
            "type=\"date\" from=\"2020-01-01\" to=\"2021-01-01\" format=\"YYYYMMDD\""
                + " order=\"sequential\""),
        Arguments.of("a plain file", "type=\"file\" src=\"codes.txt\""),
        Arguments.of(
            "a weighted file", "type=\"file\" src=\"cities.csv\" column=\"code\" weight=\"pop\""),
        Arguments.of(
            "a quantile read swept exactly",
            "type=\"file\" src=\"ages.txt\" read=\"quantile\" sample=\"exact\""),
        Arguments.of(
            "a file row link", "type=\"file\" src=\"cities.csv\" column=\"code\" row=\"K\""));
  }

  @ParameterizedTest(name = "{0}")
  @MethodSource("laidOut")
  @DisplayName("missing= and anomaly= blank and spike the same rows on every engine, once")
  void modifiersAreKeyedOnEveryEngine(String shape, String gen) {
    String config =
        "<tdc><env count=\"400\" seed=\"keyed-" + shape + "\" local=\"en\">"
            + "<sequence name=\"V\"><gen " + gen + " " + MODIFIERS + "/></sequence>"
            + "</env><block><line><data>${{V}}|${{F}}</data></line></block></tdc>";
    List<String> texts = onEveryEngine(config);
    assertAgree(texts);
    // Both modifiers really fired, so the agreement is about something — and missing= fired
    // ONCE: blanking twice, off two streams, empties about half the rows instead of 30%.
    List<String[]> rows = rowsOf(texts.get(0));
    double blank = rows.stream().filter(r -> r[0].isEmpty()).count() / (double) rows.size();
    assertTrue(blank > 0.2 && blank < 0.4, shape + ": blank share " + blank);
    assertTrue(rows.stream().anyMatch(r -> "true".equals(r[1])), shape + ": no flagged row");
    for (String[] row : rows) {
      if (row[0].isEmpty()) {
        assertEquals("false", row[1], shape + ": a blanked cell has no spike to label");
      }
    }
  }

  @Test
  @DisplayName("missing= blanks the same rows of a pack body of words on every engine")
  void packBodyOfWords() {
    String config =
        "<tdc><env count=\"200\" seed=\"keyed-names\" local=\"bg\">"
            + "<sequence name=\"V\"><gen type=\"template\" value=\"person.male.fullName\""
            + " missing=\"0.3\"/></sequence>"
            + "</env><block><line><data>[${{V}}]</data></line></block></tdc>";
    List<String> texts = onEveryEngine(config);
    assertAgree(texts);
    assertTrue(texts.get(0).contains("[]"));
  }

  @Test
  @DisplayName("mask= on number length groups prints its separator once on every engine")
  void lengthGroupMaskOnce() {
    String config =
        "<tdc><env count=\"60\" seed=\"length-mask\" local=\"en\">"
            + "<sequence name=\"K\"><gen type=\"number\" length=\"4,5\" percent=\"50,50\""
            + " mask=\"xx-xx*\"/></sequence>"
            + "</env><block><line><data>${{K}}</data></line></block></tdc>";
    List<String> texts = onEveryEngine(config);
    assertAgree(texts);
    for (String[] row : rowsOf(texts.get(0))) {
      assertTrue(row[0].matches("\\d\\d-\\d{2,3}"), row[0]);
    }
  }

  @Test
  @DisplayName("anomaly_flag beside missing_when= is decided with the row on every engine")
  void flagBesideMissingWhen() {
    String config =
        "<tdc><env count=\"400\" seed=\"flag-when\" local=\"en\">"
            + "<sequence name=\"C\"><gen type=\"text\" value=\"a,b\"/></sequence>"
            + "<sequence name=\"V\"><gen type=\"regex\" value=\"[1-9][0-9]{2}\" anomaly=\"0.3\""
            + " anomaly_factor=\"10\" anomaly_flag=\"F\" missing=\"0.5\" missing_when=\"C == a\"/>"
            + "</sequence></env><block><line><data>${{C}}|${{V}}|${{F}}</data></line></block></tdc>";
    List<String> texts = onEveryEngine(config);
    assertAgree(texts);
    List<String[]> rows = rowsOf(texts.get(0));
    for (String[] row : rows) {
      if (row[1].isEmpty()) {
        assertEquals("false", row[2]);
      }
    }
    assertTrue(rows.stream().anyMatch(r -> "a".equals(r[0]) && "true".equals(r[2])));
    assertTrue(rows.stream().anyMatch(r -> "b".equals(r[0]) && "true".equals(r[2])));
  }

  @Test
  @DisplayName("repeat= on number length groups draws each element on its own stream")
  void repeatOnLengthGroups() {
    String config =
        "<tdc><env count=\"60\" seed=\"length-repeat\" local=\"en\">"
            + "<sequence name=\"V\"><gen type=\"number\" length=\"2,4\" percent=\"50,50\""
            + " repeat=\"1..3\" separator=\";\"/></sequence>"
            + "</env><block><line><data>${{V}}</data></line></block></tdc>";
    List<String> texts = onEveryEngine(config);
    assertAgree(texts);
    Set<Integer> lengths = new TreeSet<>();
    for (String[] row : rowsOf(texts.get(0))) {
      lengths.add(row[0].split(";").length);
    }
    assertEquals(Set.of(1, 2, 3), lengths);
  }

  static Stream<Arguments> listed() {
    Predicate<String> fourDigits = v -> v.length() == 4;
    return Stream.of(
        Arguments.of(
            "a text list",
            "type=\"text\" value=\"10,20,30\"",
            (Predicate<String>) v -> Set.of("100", "200", "300").contains(v)),
        Arguments.of("a plain file", "type=\"file\" src=\"codes.txt\"", fourDigits),
        Arguments.of("a plain pack", "type=\"template\" value=\"usa.phoneAreaCode\"", fourDigits));
  }

  @ParameterizedTest(name = "{0}")
  @MethodSource("listed")
  @DisplayName("anomaly_flag on a repeating listed column labels each element on every engine")
  void listedRepeatFlagsEachElement(String shape, String gen, Predicate<String> spikes) {
    String config =
        "<tdc><env count=\"60\" seed=\"listed-flag\" local=\"en\">"
            + "<sequence name=\"V\"><gen " + gen + " repeat=\"1..3\" separator=\";\""
            + " anomaly=\"0.3\" anomaly_factor=\"10\" anomaly_flag=\"F\" missing=\"0.2\"/>"
            + "</sequence></env><block><line><data>${{V}}|${{F}}</data></line></block></tdc>";
    List<String> texts = onEveryEngine(config);
    assertAgree(texts);
    int flagged = 0;
    for (String[] row : rowsOf(texts.get(0))) {
      String[] values = row[0].split(";", -1);
      String[] flags = row[1].split(";", -1);
      assertEquals(values.length, flags.length, shape + ": " + row[0] + " | " + row[1]);
      for (int k = 0; k < values.length; k++) {
        assertEquals(
            spikes.test(values[k]) ? "true" : "false",
            flags[k],
            shape + ": element " + k + " of \"" + row[0] + "\"");
        if ("true".equals(flags[k])) {
          flagged++;
        }
      }
    }
    assertTrue(flagged > 0, shape + ": nothing flagged");
  }

  @Test
  @DisplayName("a pack whose whole body is one share-declaring <gen> prints its values everywhere")
  void singleGenPackBody() {
    String config =
        "<tdc><env count=\"100\" seed=\"s\" local=\"es\">"
            + "<sequence name=\"V\"><gen type=\"template\" value=\"es.person.single\"/></sequence>"
            + "</env><block><line><data>${{V}}</data></line></block></tdc>";
    List<String> texts = onEveryEngine(config);
    assertAgree(texts);
    List<String[]> rows = rowsOf(texts.get(0));
    assertEquals(100, rows.size());
    assertEquals(70, rows.stream().filter(r -> "AAA".equals(r[0])).count());
    assertEquals(30, rows.stream().filter(r -> "BBB".equals(r[0])).count());
  }

  @ParameterizedTest(name = "{0}")
  @ValueSource(
      strings = {
        "<sequence name=\"V\"><gen type=\"template\" value=\"es.person.share\" repeat=\"2\""
            + " separator=\";\"/></sequence>",
        "<sequence name=\"K\"><gen type=\"text\" value=\"x,y\"/></sequence>"
            + "<sequence name=\"V\" parent=\"K.x\"><gen type=\"template\" value=\"es.person.share\""
            + " repeat=\"1..3\" separator=\";\"/></sequence>"
      })
  @DisplayName("repeat= on a pack body that declares a share repeats, the same rows on each engine")
  void repeatOnPackBody(String sequences) {
    String config =
        "<tdc><env count=\"60\" seed=\"s\" local=\"es\">" + sequences
            + "</env><block><line><data>${{V}}</data></line></block></tdc>";
    List<String> texts = onEveryEngine(config);
    assertAgree(texts);
    Set<Integer> lengths = new TreeSet<>();
    for (String[] row : rowsOf(texts.get(0))) {
      if (!row[0].isEmpty()) {
        lengths.add(row[0].split(";").length);
      }
    }
    assertTrue(lengths.contains(2), "lengths " + lengths);
  }

  @ParameterizedTest(name = "{0}")
  @ValueSource(
      strings = {
        "<sequence name=\"C\"><gen type=\"text\" value=\"a,b\"/></sequence>"
            + "<sequence name=\"V\" parent=\"C.a\"><gen type=\"file\" src=\"linked.csv\""
            + " column=\"city\" row=\"K\"/></sequence>",
        "<mix name=\"V\" percent=\"60,40\"><case><gen type=\"file\" src=\"linked.csv\""
            + " column=\"city\" row=\"K\"/></case><case><gen type=\"text\" value=\"none\"/></case>"
            + "</mix>"
      })
  @DisplayName("a row link inside a subset reads the same lines on every engine")
  void rowLinkInsideASubset(String sequences) {
    String config =
        "<tdc><env count=\"40\" seed=\"link-subset\" local=\"en\">" + sequences
            + "</env><block><line><data>${{V}}</data></line></block></tdc>";
    assertAgree(onEveryEngine(config));
  }

  private static final String PAIR =
      "<tdc><env count=\"40\" seed=\"link-pair\" local=\"en\">"
          + "<sequence name=\"C\"><gen type=\"text\" value=\"a,b\"/></sequence>"
          + "<sequence name=\"Code\"><gen type=\"file\" src=\"linked.csv\" column=\"code\""
          + " row=\"K\"/></sequence>"
          + "<sequence name=\"City\" parent=\"C.a\"><gen type=\"file\" src=\"linked.csv\""
          + " column=\"city\" row=\"K\"/></sequence>"
          + "</env><block><line><data>${{C}}|${{Code}}|${{City}}</data></line></block></tdc>";

  private static void assertOneLine(String text) {
    List<String[]> rows = rowsOf(text);
    List<String[]> filled = rows.stream().filter(r -> "a".equals(r[0])).toList();
    assertTrue(filled.size() > 5, "only " + filled.size() + " filled rows");
    for (String[] row : filled) {
      assertEquals(row[1], CODE.get(row[2]), String.join("|", row));
    }
    for (String[] row : rows) {
      if ("b".equals(row[0])) {
        assertEquals("", row[2]);
      }
    }
  }

  @ParameterizedTest(name = "engine {0}")
  @ValueSource(ints = {1, 2, 3})
  @DisplayName("a link shared by a filtered and an unfiltered field keeps them on one line")
  void filteredAndUnfilteredShareALine(int engine) {
    assertOneLine(onEngine(PAIR, engine));
  }

  @Test
  @DisplayName("a WEIGHTED link shared by a filtered field keeps it on one line too")
  void weightedLinkKeepsOneLine() {
    // weight= beside row= runs on the in-memory engine only; the pairing rule is the same.
    assertOneLine(
        onEngine(
            PAIR.replace("column=\"code\" row=\"K\"", "column=\"code\" row=\"K\" weight=\"pop\""),
            1));
  }
}
