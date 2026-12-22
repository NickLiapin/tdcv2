package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertNotEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.time.Instant;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;
import java.util.stream.Collectors;
import java.util.stream.Stream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.Arguments;
import org.junit.jupiter.params.provider.MethodSource;

/**
 * A run is the head of every longer run — the port of the reference's {@code
 * test/sequence/deck-prefix.test.ts}.
 *
 * <p>Every exact share is dealt from a deck — a fixed window of cards, shuffled per window by a
 * key, never by the run's length — so a row's value cannot depend on {@code count}. Each construct
 * that lays a share out is rendered at a short count and at a longer one, on every engine the
 * router lets run it, and three things are held:
 *
 * <ul>
 *   <li>the first rows of the long run ARE the short run, byte for byte;
 *   <li>every engine that renders the construct renders the same bytes;
 *   <li>over whole windows, each value appears exactly as often as its share says.
 * </ul>
 *
 * <p>The counts end inside a window, which is where a layout over the run would show: the old
 * quotas and permutations both read the count.
 */
class DeckPrefixTest {

  private static final ObjectMapper JSON = new ObjectMapper();
  private static final int SHORT = 150;
  private static final int LONG = 620;

  private static Path casesDir() {
    String dir = System.getProperty("tdc.fixtures");
    assertTrue(dir != null && !dir.isBlank(), "system property tdc.fixtures is not set");
    return Path.of(dir, "cross-language", "cases");
  }

  private static List<String> render(String config, int count, int engine) {
    String text =
        TDC.options()
            .configString(config)
            .count(count)
            .engine(engine)
            .now(Instant.parse("2026-04-23T12:00:00Z").toEpochMilli())
            .baseDir(casesDir().resolve("data"))
            .build()
            .toString();
    List<String> lines = new ArrayList<>(Arrays.asList(text.split("\n", -1)));
    if (!lines.isEmpty() && lines.get(lines.size() - 1).isEmpty()) {
      lines.remove(lines.size() - 1);
    }
    return lines;
  }

  /** A config with one {@code <line>} printing the named columns, {@code |}-separated. */
  private static String tdc(String locale, String body, String... columns) {
    String line =
        Arrays.stream(columns).map(c -> "${{" + c + "}}").collect(Collectors.joining("|"));
    return "<tdc><env seed=\"deck\" local=\""
        + locale
        + "\">"
        + body
        + "</env><block><line><data>"
        + line
        + "</data></line></block></tdc>";
  }

  private static String seq(String name, String inner) {
    return seq(name, inner, "");
  }

  private static String seq(String name, String inner, String extra) {
    return "<sequence name=\"" + name + "\"" + extra + ">" + inner + "</sequence>";
  }

  private static final String GENDER =
      seq("G", "<gen type=\"text\" value=\"a,b,c\" percent=\"50,30,20\"/>");

  /**
   * One construct. {@code memoryOnly}: only the in-memory layout can build it, so the streaming
   * engine must refuse it; engine 3 builds such a column in memory itself and is held to the same
   * bytes.
   */
  private record Construct(String name, String config, boolean memoryOnly) {
    @Override
    public String toString() {
      return name;
    }
  }

  private static Stream<Arguments> constructs() {
    List<Construct> all =
        List.of(
            new Construct(
                "text percent",
                tdc("en", seq("T", "<gen type=\"text\" value=\"x,y,z\" percent=\"50,30,20\"/>"), "T"),
                false),
            new Construct(
                "text percent with an inferred share",
                tdc("en", seq("T", "<gen type=\"text\" value=\"x,y,z\" percent=\"12.5,\"/>"), "T"),
                false),
            new Construct(
                "plain text list",
                tdc("en", seq("T", "<gen type=\"text\" value=\"p,q,r,s,t,u,v\"/>"), "T"),
                false),
            new Construct(
                "weighted pack",
                tdc("en", seq("N", "<gen type=\"template\" value=\"person.lastName\"/>"), "N"),
                false),
            new Construct(
                "plain pack list",
                tdc("en", seq("A", "<gen type=\"template\" value=\"medical.allergy\"/>"), "A"),
                false),
            new Construct(
                "plain file list",
                tdc("en", seq("F", "<gen type=\"file\" src=\"five-fruits.txt\"/>"), "F"),
                false),
            new Construct(
                "file weight=",
                tdc(
                    "en",
                    seq(
                        "C",
                        "<gen type=\"file\" src=\"weighted-cities.csv\" column=\"city\""
                            + " weight=\"pop\"/>"),
                    "C"),
                false),
            new Construct(
                "file weight= with row=",
                tdc(
                    "en",
                    seq(
                            "C",
                            "<gen type=\"file\" src=\"weighted-cities.csv\" column=\"city\""
                                + " weight=\"pop\" row=\"r\"/>")
                        + seq(
                            "S",
                            "<gen type=\"file\" src=\"weighted-cities.csv\" column=\"state\""
                                + " row=\"r\"/>"),
                    "C",
                    "S"),
                true),
            new Construct(
                "pack generator body with shares",
                tdc(
                    "hu",
                    seq("N", "<gen type=\"template\" value=\"hu.person.male.fullName\"/>"),
                    "N"),
                false),
            new Construct(
                "number length percent",
                tdc(
                    "en",
                    seq("V", "<gen type=\"number\" length=\"2,10-12\" percent=\"85,15\"/>"),
                    "V"),
                false),
            new Construct(
                "advanced_regex weighted choice",
                tdc(
                    "en",
                    seq(
                            "P",
                            "<gen type=\"advanced_regex\""
                                + " value=\"(?%{70:RU;20:US;10:DE})-[0-9]{3}\"/>")
                        + seq(
                            "Q",
                            "<gen type=\"advanced_regex\""
                                + " value=\"(?%{60:(?%{50:aa;50:ab});40:b}){2}\"/>"),
                    "P",
                    "Q"),
                true),
            new Construct(
                "repeat lengths over listed values",
                tdc(
                    "en",
                    seq(
                        "R",
                        "<gen type=\"text\" value=\"x,y,z\" percent=\"50,30,20\" repeat=\"1..3\""
                            + " lengths=\"50,30,20\" separator=\";\"/>"),
                    "R"),
                false),
            new Construct(
                "repeat lengths over drawn values",
                tdc(
                    "en",
                    seq(
                        "R",
                        "<gen type=\"number\" value=\"1..9\" repeat=\"0..3\" separator=\";\"/>"),
                    "R"),
                false),
            new Construct(
                "fixed repeat over a plain pack",
                tdc(
                    "en",
                    seq(
                        "R",
                        "<gen type=\"template\" value=\"medical.allergy\" repeat=\"2\""
                            + " separator=\";\"/>"),
                    "R"),
                false),
            new Construct(
                "mix percent and nested mix",
                tdc(
                    "en",
                    "<mix name=\"M\" percent=\"30,70\"><case><data>A</data></case><case>"
                        + "<data>B</data><mix percent=\"25,75\"><case><data>X</data></case>"
                        + "<case><gen type=\"text\" value=\"p,q\" percent=\"40,60\"/></case>"
                        + "</mix></case></mix>",
                    "M"),
                false),
            new Construct(
                "switch on a single key",
                tdc(
                    "en",
                    GENDER
                        + "<switch name=\"S\" on=\"G\"><case is=\"a\"><gen type=\"text\""
                        + " value=\"u,v\" percent=\"40,60\"/></case><case is=\"b\"><mix"
                        + " percent=\"20,80\"><case><data>m</data></case><case><data>n</data>"
                        + "</case></mix></case></switch>",
                    "G",
                    "S"),
                false),
            new Construct(
                "switch multi-key and default without a share",
                tdc(
                    "en",
                    GENDER
                        + "<switch name=\"S\" on=\"G\"><case is=\"a|b\"><gen type=\"text\""
                        + " value=\"u,v,w\"/></case><default><gen type=\"text\" value=\"k,l\"/>"
                        + "</default></switch>",
                    "G",
                    "S"),
                false),
            new Construct(
                "switch multi-key and default with a share",
                tdc(
                    "en",
                    GENDER
                        + "<switch name=\"S\" on=\"G\"><case is=\"a|b\"><gen type=\"text\""
                        + " value=\"u,v\" percent=\"30,70\"/></case><default><mix"
                        + " percent=\"10,90\"><case><data>m</data></case><case><data>n</data>"
                        + "</case></mix></default></switch>",
                    "G",
                    "S"),
                false),
            new Construct(
                "if= branches",
                tdc(
                    "en",
                    GENDER
                        + seq(
                            "I",
                            "<gen type=\"text\" value=\"m,n\" percent=\"20,80\" if=\"G == a\"/>"
                                + "<gen type=\"text\" value=\"o,p,q\"/>"),
                    "G",
                    "I"),
                false),
            new Construct(
                "parent= children",
                tdc(
                    "en",
                    GENDER
                        + seq(
                            "C",
                            "<gen type=\"text\" value=\"k,l\" percent=\"25,75\"/>",
                            " parent=\"G.a\"")
                        + seq("K", "<gen type=\"increment\" value=\"1\"/>", " parent=\"G.b\"")
                        + seq("D", "<gen type=\"text\" value=\"d,e\"/>", " parent=\"C.l\""),
                    "G",
                    "C",
                    "K",
                    "D"),
                false),
            new Construct(
                "quantile sample=\"exact\"",
                tdc(
                    "en",
                    seq(
                        "Q",
                        "<gen type=\"file\" src=\"sample-repeats.txt\" read=\"quantile\""
                            + " sample=\"exact\"/>"),
                    "Q"),
                false));
    return all.stream().map(Arguments::of);
  }

  @ParameterizedTest(name = "{0}")
  @MethodSource("constructs")
  @DisplayName("a run is the head of every longer run, on every engine that builds it")
  void prefix(Construct construct) {
    Map<Integer, List<List<String>>> rendered = new LinkedHashMap<>();
    List<Integer> refused = new ArrayList<>();
    for (int engine : new int[] {1, 2, 3}) {
      try {
        rendered.put(
            engine,
            List.of(render(construct.config(), SHORT, engine),
                render(construct.config(), LONG, engine)));
      } catch (RuntimeException e) {
        refused.add(engine);
      }
    }
    // The in-memory engine builds everything; a streaming one may refuse only what the construct
    // says it must.
    assertTrue(rendered.containsKey(1), construct.name() + ": the in-memory engine refused it");
    assertEquals(construct.memoryOnly() ? List.of(2) : List.of(), refused, construct.name());

    List<String> first = rendered.get(1).get(1);
    for (Map.Entry<Integer, List<List<String>>> entry : rendered.entrySet()) {
      List<String> shortRun = entry.getValue().get(0);
      List<String> longRun = entry.getValue().get(1);
      String engine = "engine " + entry.getKey();
      assertEquals(SHORT, shortRun.size(), engine + ": the short run");
      assertEquals(shortRun, longRun.subList(0, SHORT), engine + ": the long run's head");
      assertEquals(first, longRun, engine + " against engine 1");
    }
  }

  // ------------------------------------------- uniq members: dealt over the whole population

  /*
   * EXCLUDED from the prefix property: every column that takes part in a uniq — a field of a
   * compound uniq="true", a member of a <uniq> group (env-level or inside a <pool>), and anything
   * built over the rows such a column picks. uniq rearranges rows by looking at the whole run, so it can never
   * be the head of a longer run, and its columns keep one deck dealt over the whole population.
   * What still holds for them is pinned below.
   */
  private static List<String> group(int count, String mode, String free) {
    String config =
        "<tdc><env count=\""
            + count
            + "\" seed=\"whole\" local=\"en\" "
            + mode
            + "><uniq>"
            + seq("G", "<gen type=\"text\" value=\"M,F\" percent=\"50,50\"/>")
            + "<switch name=\"F\" on=\"G\"><case is=\"M\"><gen type=\"text\" value=\"m1,m2\"/>"
            + "</case><case is=\"F\"><gen type=\"text\" value=\"f1,f2\"/></case></switch>"
            + seq("L", "<gen type=\"text\" value=\"" + free + "\"/>")
            + "</uniq></env><block><line><data>${{G}}|${{F}}|${{L}}</data></line></block></tdc>";
    return Arrays.stream(TDC.options().configString(config).build().toString().split("\n"))
        .filter(line -> !line.isEmpty())
        .toList();
  }

  @Test
  @DisplayName("a uniq group fills a 2x2x3 group to its twelve rows, every share exact")
  void uniqGroupFills() {
    List<String> rows = group(12, "", "a,b,c");
    assertEquals(12, new HashSet<>(rows).size());
    assertEquals(6, rows.stream().filter(r -> r.startsWith("M|")).count());
    for (String v : List.of("a", "b", "c")) {
      assertEquals(4, rows.stream().filter(r -> r.endsWith("|" + v)).count(), v);
    }
  }

  @Test
  @DisplayName("a uniq group deals the same columns on the in-memory and the streaming engine")
  void uniqGroupSameColumns() {
    // The ARRANGEMENT may differ — the in-memory engine settles the group over the whole table,
    // the streaming one repairs only the rows that collide — but what each column was dealt may
    // not.
    String free = "a,b,c,d,e,f,g,h,i,j";
    List<String> memory = group(20, "mode=\"memory\"", free);
    List<String> streamed = group(20, "mode=\"stream\"", free);
    for (int c : new int[] {0, 2}) {
      assertEquals(column(memory, c), column(streamed, c), "column " + c);
    }
    assertEquals(switched(memory), switched(streamed));
    assertEquals(20, new HashSet<>(streamed).size());
  }

  private static List<String> column(List<String> rows, int c) {
    return rows.stream().map(r -> r.split("\\|", -1)[c]).sorted().toList();
  }

  private static List<String> switched(List<String> rows) {
    return rows.stream()
        .map(r -> String.join("|", Arrays.asList(r.split("\\|", -1)).subList(0, 2)))
        .sorted()
        .toList();
  }

  @Test
  @DisplayName("a uniq group is not the head of a longer run — the exception")
  void uniqGroupIsTheException() {
    String free = "a,b,c,d,e,f,g,h,i,j";
    assertNotEquals(group(12, "", free), group(20, "", free).subList(0, 12));
  }

  // ------------------------------------------------------------ exact in every full window

  private static Map<String, Integer> tally(List<String> lines) {
    Map<String, Integer> out = new TreeMap<>();
    for (String line : lines) {
      out.merge(line, 1, Integer::sum);
    }
    return out;
  }

  @Test
  @DisplayName("a whole-number percent holds at every hundred rows")
  void wholePercentPerHundred() {
    String config =
        tdc("en", seq("T", "<gen type=\"text\" value=\"x,y,z\" percent=\"50,30,20\"/>"), "T");
    for (int k : new int[] {1, 3, 7}) {
      assertEquals(
          Map.of("x", 50 * k, "y", 30 * k, "z", 20 * k), tally(render(config, 100 * k, 2)));
    }
  }

  @Test
  @DisplayName("a plain list of three holds at every 300 rows")
  void plainListPerWindow() {
    String config = tdc("en", seq("T", "<gen type=\"text\" value=\"p,q,r\"/>"), "T");
    assertEquals(Map.of("p", 200, "q", 200, "r", 200), tally(render(config, 600, 1)));
  }

  @Test
  @DisplayName("a mix and a child under a parent hold their shares over whole windows")
  void mixAndChildPerWindow() {
    String config =
        tdc(
            "en",
            "<mix name=\"M\" percent=\"30,70\"><case><data>A</data></case><case><data>B</data>"
                + "</case></mix>"
                + GENDER
                + seq("C", "<gen type=\"text\" value=\"k,l\" percent=\"25,75\"/>", " parent=\"G.a\""),
            "M",
            "C");
    // G is a 50/30/20 deck, so 400 rows hold 200 of `a` — four whole windows of C's deck.
    List<String> lines = render(config, 400, 1);
    assertEquals(
        Map.of("A", 120, "B", 280), tally(lines.stream().map(l -> l.split("\\|", -1)[0]).toList()));
    assertEquals(
        Map.of("k", 50, "l", 150),
        tally(
            lines.stream()
                .map(l -> l.split("\\|", -1)[1])
                .filter(v -> !v.isEmpty())
                .toList()));
  }

  // ------------------------------------------------- the shared prefix cases, read as pairs

  @Test
  @DisplayName("the shared 8-row prefix cases are the heads of their 30-row twins")
  void sharedPairs() throws IOException {
    JsonNode file = JSON.readTree(Files.readString(casesDir().resolve("deck-prefix.json")));
    Map<String, List<String>> byName = new LinkedHashMap<>();
    for (JsonNode c : file.get("cases")) {
      List<String> expected = new ArrayList<>();
      c.get("expected").forEach(line -> expected.add(line.asText()));
      byName.put(c.get("name").asText(), expected);
    }
    List<String> pairs =
        byName.keySet().stream()
            .filter(n -> n.endsWith("-at-8"))
            .map(n -> n.substring(0, n.length() - "-at-8".length()))
            .toList();
    assertTrue(pairs.size() >= 10);
    for (String name : pairs) {
      List<String> shortRun = byName.get(name + "-at-8");
      List<String> longRun = byName.get(name + "-at-30");
      assertTrue(longRun != null, name);
      assertEquals(8, shortRun.size(), name);
      assertEquals(30, longRun.size(), name);
      assertEquals(shortRun, longRun.subList(0, 8), name);
    }
  }
}
