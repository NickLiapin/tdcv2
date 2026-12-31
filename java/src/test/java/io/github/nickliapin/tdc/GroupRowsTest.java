package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.stream.IntStream;
import java.util.stream.Stream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.Arguments;
import org.junit.jupiter.params.provider.MethodSource;

/**
 * A share inside a group is exact on every hundred of the group's rows.
 *
 * <p>A child of {@code parent=}, a case of a {@code <mix>}, a branch of a {@code <switch>}, an
 * {@code if=} branch: each is dealt from a deck of its own, exact on every full window of the rows
 * it is dealt over. Those rows are numbered in the order of the file, whatever picks them, so a
 * hundred of them taken from the file are one window of the deck.
 *
 * <p>The claim is about EVERY hundred, so every hundred is looked at: an average, or the first one,
 * would let any other numbering through.
 */
class GroupRowsTest {

  private static final int COUNT = 6000;
  private static final String SHARE = "type=\"text\" value=\"k,l,m\" percent=\"33,33,34\"";
  private static final String T = "<gen " + SHARE + "/>";
  private static final String XY = "<gen type=\"text\" value=\"x,y\"/>";
  private static final String XYZ = "<gen type=\"text\" value=\"x,y,z\"/>";
  private static final String DASH = "<case><data>-</data></case>";
  private static final String G =
      seq("G", "<gen type=\"text\" value=\"a,b,c\" percent=\"37,41,22\"/>");
  private static final String N = seq("N", "<gen type=\"number\" value=\"1..4\"/>");

  private static String seq(String name, String body) {
    return "<sequence name=\"" + name + "\">" + body + "</sequence>";
  }

  private static String seq(String name, String body, String parent) {
    return "<sequence name=\"" + name + "\" parent=\"" + parent + "\">" + body + "</sequence>";
  }

  private static String on(String subject, String cases) {
    return "<switch name=\"C\" on=\"" + subject + "\">" + cases + "</switch>";
  }

  /** Column C holds k, l and m on the rows of one group, and something else — or nothing — beside. */
  private static Map<String, String> groups() {
    Map<String, String> out = new LinkedHashMap<>();
    out.put("a parent= child", G + seq("C", T, "G.a"));
    out.put("a child of a child", G + seq("P", XY, "G.a") + seq("C", T, "P.x"));
    out.put("a bare parent", G + seq("P", XY, "G.a") + seq("C", T, "P"));
    out.put("a parent that is a number", N + seq("C", T, "N.3"));
    out.put(
        "a parent with missing cells",
        seq("G", "<gen type=\"text\" value=\"a,b\" missing=\"0.2\" case=\"upper\"/>")
            + seq("C", T, "G.a"));
    out.put(
        "a value the parent lists twice",
        seq("G", "<gen type=\"text\" value=\"a,a,b\"/>") + seq("C", T, "G.a"));
    out.put(
        "a child of a <distinct> member",
        "<distinct>" + seq("A", XYZ) + seq("B", XYZ) + "</distinct>" + seq("C", T, "A.x"));
    out.put(
        "a <mix> case",
        "<mix name=\"C\" percent=\"60,40\"><case>" + T + "</case>" + DASH + "</mix>");
    out.put(
        "a <mix> inside a <mix>",
        "<mix name=\"C\" percent=\"60,40\"><case><mix percent=\"70,30\"><case>" + T + "</case>"
            + DASH + "</mix></case>" + DASH + "</mix>");
    out.put("a <case> with one key", G + on("G", "<case is=\"a\">" + T + "</case>"));
    out.put("a <case> with two keys", G + on("G", "<case is=\"a|c\">" + T + "</case>"));
    out.put(
        "a <default>",
        G + on("G", "<case is=\"a\"><data>-</data></case><default>" + T + "</default>"));
    out.put("a <switch> on a number", N + on("N", "<case is=\"2\">" + T + "</case>"));
    out.put(
        "a <switch> inside a <case>",
        G + N
            + on("G", "<case is=\"a|b\"><switch on=\"N\"><case is=\"1|2\">" + T
                + "</case></switch></case>"));
    out.put("an if= branch", G + seq("C", "<gen if=\"G == 'a'\" " + SHARE + "/>"));
    out.put(
        "an if= branch reading two columns",
        G + N + seq("C", "<gen if=\"G == 'a' || N > 2\" " + SHARE + "/>"));
    out.put(
        "the branch with no if=",
        G + seq("C", "<gen if=\"G == 'a'\" type=\"text\" value=\"-\"/>" + T));
    return out;
  }

  private static TDC run(String body, int engine, int count, String line) {
    return TDC.options()
        .configString(
            "<tdc><env count=\"" + count + "\" seed=\"rows\" local=\"en\" engine=\"" + engine
                + "\">" + body + "</env><block><line><data>" + line
                + "</data></line></block></tdc>")
        .build();
  }

  private static List<String> lines(String body, int engine, int count, String line) {
    String[] all = run(body, engine, count, line).toString().split("\n", -1);
    return Arrays.asList(all).subList(0, count);
  }

  private static List<String> column(String body, int engine, int count) {
    return lines(body, engine, count, "${{C}}");
  }

  /** How many k, l and m each full hundred holds. */
  private static List<String> perHundred(List<String> values) {
    List<String> out = new ArrayList<>();
    for (int i = 0; i + 100 <= values.size(); i += 100) {
      List<String> hundred = values.subList(i, i + 100);
      List<String> held = new ArrayList<>();
      for (String v : List.of("k", "l", "m")) {
        held.add(String.valueOf(hundred.stream().filter(v::equals).count()));
      }
      out.add(String.join("/", held));
    }
    return out;
  }

  private static Stream<Arguments> everyGroup() {
    return groups().entrySet().stream().map(e -> Arguments.of(e.getKey(), e.getValue()));
  }

  @ParameterizedTest(name = "{0}")
  @MethodSource("everyGroup")
  @DisplayName("every hundred rows of a group hold the share, on every engine")
  void everyHundred(String name, String body) {
    List<String> memory = column(body, 1, COUNT);
    List<String> hundreds =
        perHundred(memory.stream().filter(v -> v.matches("[klm]")).toList());
    assertTrue(hundreds.size() > 4, name + ": " + hundreds.size() + " hundreds");
    assertEquals(Set.of("33/33/34"), new HashSet<>(hundreds), name);
    assertEquals(memory, column(body, 2, COUNT), name + " on engine 2");
    assertEquals(memory, column(body, 3, COUNT), name + " on engine 3");
  }

  @Test
  @DisplayName("every hundred values of a repeat of varying length hold the share")
  void repeatOfVaryingLength() {
    String body = seq("C", "<gen " + SHARE + " repeat=\"1..3\" separator=\",\"/>");
    List<String> memory = column(body, 1, COUNT);
    List<String> hundreds =
        perHundred(memory.stream().flatMap(row -> Arrays.stream(row.split(","))).toList());
    assertTrue(hundreds.size() > 100);
    assertEquals(Set.of("33/33/34"), new HashSet<>(hundreds));
    assertEquals(memory, column(body, 2, COUNT));
  }

  @Test
  @DisplayName("a counter in a group counts its rows down the file")
  void counters() {
    String counter = "<gen type=\"increment\" value=\"1\"/>";
    for (String body :
        List.of(
            G + seq("C", counter, "G.a"),
            G + on("G", "<case is=\"a|c\">" + counter + "</case>"),
            G + N + seq("C", counter.replace("/>", " if=\"N > 2\"/>")),
            "<mix name=\"C\" percent=\"60,40\"><case>" + counter
                + "</case><case><data></data></case></mix>")) {
      for (int engine : new int[] {1, 2}) {
        List<String> numbers =
            column(body, engine, 600).stream().filter(v -> !v.isEmpty()).toList();
        List<String> expected =
            IntStream.rangeClosed(1, numbers.size()).mapToObj(String::valueOf).toList();
        assertTrue(numbers.size() > 100, body);
        assertEquals(expected, numbers, body + " on engine " + engine);
      }
    }
  }

  /**
   * Rows enough for each of four threads to get several blocks of the deal, over a group the deck of
   * a list counts and over groups only a walk down the file can count.
   */
  @Test
  @DisplayName("a run split over threads writes the bytes of one thread")
  void splitOverThreads(@TempDir Path dir) throws IOException {
    String counter = "<gen type=\"increment\" value=\"1\"/>";
    String body =
        G + N
            + seq("D", T, "G.a")
            + seq("Dn", counter, "G.a")
            + seq("C", T, "N.3")
            + seq("Cn", counter, "N.3")
            + seq("In", counter.replace("/>", " if=\"G == 'a' || N > 2\"/>"));
    String line = "${{G}} ${{N}} [${{D}}] [${{Dn}}] [${{C}}] [${{Cn}}] [${{In}}]";
    int count = 40_000;
    Path one = dir.resolve("one.txt");
    Path four = dir.resolve("four.txt");
    run(body, 2, count, line).writeFile(one, 1);
    run(body, 2, count, line).writeFile(four, 4);
    byte[] expected = Files.readAllBytes(one);
    assertArrayEquals(expected, Files.readAllBytes(four));
    assertArrayEquals(
        String.join("\n", lines(body, 1, count, line)).getBytes(),
        Arrays.copyOf(expected, expected.length - 1),
        "engine 1 writes the same file");
  }

  /** A library run hands out rows that are computed when read, and nothing says by which thread. */
  @Test
  @DisplayName("rows of one streaming run read from several threads are the rows of the file")
  void readFromSeveralThreads() {
    String body = N + seq("C", "<gen type=\"increment\" value=\"1\"/>", "N.3") + seq("D", T, "C");
    int count = 30_000;
    TDC run = run(body, 2, count, "${{C}}");
    List<TDC.Row> rows = run.toList();
    List<String> expected = lines(body, 1, count, "${{C}}/${{D}}");
    List<String> read =
        IntStream.range(0, count)
            .parallel()
            .mapToObj(
                i -> {
                  // Down the file on one half of the calls and up it on the other.
                  int row = i % 2 == 0 ? i : count - i;
                  TDC.Row at = rows.get(row);
                  return row + ":" + cell(at.get("C")) + "/" + cell(at.get("D"));
                })
            .toList();
    for (String answer : read) {
      int colon = answer.indexOf(':');
      int row = Integer.parseInt(answer.substring(0, colon));
      assertEquals(expected.get(row), answer.substring(colon + 1), "row " + row);
    }
  }

  /** The draws of a list's elements are kept for the row in hand, and each thread has its own. */
  @Test
  @DisplayName("a list and the spikes of its elements read from several threads are the file's")
  void listReadFromSeveralThreads() {
    String body =
        seq(
            "C",
            "<gen type=\"text\" value=\"10,20,30\" repeat=\"1..3\" missing=\"0.2\" anomaly=\"0.4\""
                + " anomaly_factor=\"10\" anomaly_flag=\"F\"/>");
    int count = 30_000;
    List<TDC.Row> rows = run(body, 2, count, "${{C}}").toList();
    List<String> expected = lines(body, 1, count, "${{C}}/${{F}}");
    List<String> read =
        IntStream.range(0, count)
            .parallel()
            .mapToObj(i -> cell(rows.get(i).get("C")) + "/" + cell(rows.get(i).get("F")))
            .toList();
    assertEquals(expected, read);
  }

  private static String cell(String value) {
    return value == null ? "" : value;
  }

  // Two members of one <distinct> may read each other, and then they read what was DRAWN. A
  // repaired cell is worked out from every member of its row, so a member that asked for a
  // repaired one would wait for itself.

  private static final String NUM = "<gen type=\"number\" value=\"1..3\"/>";

  private static String hole(String when) {
    return "<gen type=\"number\" value=\"1..3\" missing=\"0.5\" missing_when=\"" + when + "\"/>";
  }

  private static String distinct(String... members) {
    return "<distinct>" + String.join("", members) + "</distinct>";
  }

  private static Stream<Arguments> acrossSequences() {
    String above = N + distinct(seq("A", NUM), seq("C", hole("N > 2")));
    String on =
        "<switch name=\"C\" on=\"G\"><case is=\"a\">" + NUM + "</case><default>" + hole("A > 1")
            + "</default></switch>";
    return Stream.of(
        Arguments.of(
            "a member under a value of another", distinct(seq("A", NUM), seq("C", NUM, "A.2"))),
        Arguments.of("a member under a bare parent", distinct(seq("A", T), seq("C", T, "A"))),
        Arguments.of(
            "a member whose missing_when= asks about another",
            distinct(seq("A", NUM), seq("C", hole("A > 1")))),
        Arguments.of("a member whose missing_when= asks about a column above", above),
        Arguments.of(
            "a child below the group",
            distinct(seq("A", NUM), seq("B", NUM)) + seq("C", NUM, "A.2")),
        Arguments.of(
            "a formula below the group",
            distinct(seq("A", NUM), seq("B", NUM))
                + seq("C", "<gen type=\"formula\" expr=\"_count * 2\"/>", "B.2")),
        Arguments.of(
            "branches below the group",
            distinct(seq("A", NUM), seq("B", NUM))
                + seq("C", "<gen if=\"_count > 9\" type=\"increment\" value=\"1\"/>", "B.2")),
        Arguments.of(
            "a date offset below the group",
            distinct(seq("A", NUM), seq("B", NUM))
                + seq("X", "<gen type=\"date\" range=\"2024-01-01..2024-01-09\"/>")
                + seq("C", "<gen type=\"date\" of=\"X\" plus=\"1d\"/>", "B.2")),
        Arguments.of("a <switch> member", G + distinct(seq("A", NUM), on)));
  }

  @ParameterizedTest(name = "{0}")
  @MethodSource("acrossSequences")
  @DisplayName("a <distinct> across sequences repairs a row the same way on every engine")
  void distinctAcrossSequences(String name, String body) {
    List<String> memory = column(body, 1, 300);
    assertTrue(new HashSet<>(memory).size() > 1, name);
    if (!body.contains("<switch")) { // refused by engine 2, which does not repair a branch
      assertEquals(memory, column(body, 2, 300), name + " on engine 2");
    }
    assertEquals(memory, column(body, 3, 300), name + " on engine 3");
  }

  @Test
  @DisplayName("a <distinct> over a rare value takes hundreds of redraws and still finds one")
  void rareValue() {
    String rare = "<gen type=\"text\" value=\"x,y\" percent=\"99,1\"/>";
    String body = distinct(seq("A", rare), seq("C", rare));
    List<String> memory = column(body, 1, 300);
    assertEquals(Set.of("x", "y"), new HashSet<>(memory));
    assertEquals(memory, column(body, 2, 300));
  }

  @Test
  @DisplayName("a <distinct> redraws a drawn curve at its own row")
  void curveAtItsRow() {
    String band =
        "<gen type=\"pattern\" upper=\"0,20 50,40 100,20\" lower=\"0,5 50,10 100,5\""
            + " y_range=\"0..10\"/>";
    String body = distinct(seq("A", band), seq("C", band));
    List<String> memory = column(body, 1, 300);
    assertEquals(memory, column(body, 2, 300));
    assertEquals(memory, column(body, 3, 300));
  }

  private static final String WIDE = "<gen type=\"number\" value=\"1..999999999\"/>";

  private static String uniq(String... members) {
    return "<uniq>" + String.join("", members) + "</uniq>";
  }

  private static Stream<Arguments> uniqMembers() {
    String few = "<gen type=\"number\" value=\"1..4\"/>";
    // A blank is a value of the record, so something else has to tell those rows apart.
    String z = seq("Z", WIDE);
    return Stream.of(
        Arguments.of("under a value of another", uniq(seq("A", few), seq("C", WIDE, "A.2"), z)),
        Arguments.of(
            "under a bare parent",
            uniq(seq("A", few), seq("B", WIDE, "A.2"), seq("C", WIDE, "B"), z)),
        Arguments.of(
            "under a member with holes",
            uniq(
                seq("A", few.replace("/>", " missing=\"0.5\"/>")), seq("C", WIDE, "A.2"), z)),
        Arguments.of(
            "a counter below, on a member that is empty where its own parent is",
            uniq(seq("A", few), seq("B", WIDE, "A.1"), seq("D", WIDE, "A.2"), z)
                + seq("C", "<gen type=\"increment\" value=\"1\"/>", "D")));
  }

  @ParameterizedTest(name = "{0}")
  @MethodSource("uniqMembers")
  @DisplayName("a member of a <uniq> reads the others as they were drawn")
  void uniqMembersReadEachOther(String name, String body) {
    List<String> memory = column(body, 1, 300);
    assertTrue(new HashSet<>(memory).size() > 2, name);
    assertTrue(memory.contains(""), name);
    assertEquals(memory, column(body, 3, 300), name + " on engine 3");
  }

  private static final String K =
      seq("K", "<gen type=\"text\" value=\"u,v\" case=\"upper\"/>");

  private static String pool(String lifetime, String parent) {
    return "<pool name=\"Q\" count=\"1\" " + lifetime + ">"
        + seq("c", "<gen type=\"text\" value=\"hit\"/>", parent) + "</pool>";
  }

  private static List<String> poolRows(String body, int engine) {
    return lines(body, engine, 200, "${{K}}${{Q.c}}");
  }

  @Test
  @DisplayName("a pool member under parent= of a row column asks what that column drew")
  void poolMemberAsksWhatWasDrawn() {
    for (String lifetime : List.of("per=\"row\"", "renew=\"K == 'U' || K == 'V'\"")) {
      for (int engine : new int[] {1, 2, 3}) {
        assertEquals(
            Set.of("Uhit", "V"),
            new HashSet<>(poolRows(K + pool(lifetime, "K.u"), engine)),
            lifetime + " on engine " + engine);
      }
    }
    // Whether or not a column of the row names the same parent.
    String alone = K + pool("per=\"row\"", "K.u");
    assertEquals(
        poolRows(alone, 2),
        poolRows(alone + seq("Z", "<gen type=\"text\" value=\"z\"/>", "K.u"), 2));
  }

  @Test
  @DisplayName("a table shared by the rows of one K knows the K they share, as it is printed")
  void sharedTableKnowsWhatIsPrinted() {
    for (int engine : new int[] {1, 2, 3}) {
      assertEquals(
          Set.of("U", "V"), new HashSet<>(poolRows(K + pool("per=\"K\"", "K.u"), engine)));
      assertEquals(
          Set.of("Uhit", "V"), new HashSet<>(poolRows(K + pool("per=\"K\"", "K.U"), engine)));
    }
  }

  private static String fields(String a, String b, String rest) {
    return "<sequence name=\"C\"><distinct>" + a.replace("<gen", "<gen name=\"a\"")
        + b.replace("<gen", "<gen name=\"b\"") + "</distinct>" + rest + "</sequence>";
  }

  private static Stream<Arguments> insideASequence() {
    return Stream.of(
        Arguments.of("plain fields", fields(NUM, NUM, "")),
        Arguments.of(
            "fields beside the parts of a value",
            fields(NUM, NUM, "<data>x</data><gen type=\"text\" value=\"k,l\"/>")),
        Arguments.of("a field with holes", N + fields(NUM, hole("N > 2"), "")));
  }

  @ParameterizedTest(name = "{0}")
  @MethodSource("insideASequence")
  @DisplayName("a <distinct> inside a sequence repairs a row the same way on every engine")
  void distinctInsideASequence(String name, String body) {
    List<String> memory = lines(body, 1, 300, "${{C.a}}/${{C.b}}");
    for (String pair : memory) {
      assertTrue(!pair.matches("(.*)/\\1"), name + ": " + pair);
    }
    assertEquals(memory, lines(body, 2, 300, "${{C.a}}/${{C.b}}"), name + " on engine 2");
    assertEquals(memory, lines(body, 3, 300, "${{C.a}}/${{C.b}}"), name + " on engine 3");
  }
}
