package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Function;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Nested;
import org.junit.jupiter.api.Test;

/**
 * A share inside an {@code if=} branch is a quota over THE ROWS THAT BRANCH TAKES (#74).
 *
 * <p>Every branch used to be dealt over the whole run, and the condition only picked which rows
 * kept their value. {@code percent="70,20,10"} was then exact over all the rows — the ones the
 * condition turned away included — and whatever subset the condition kept came out near the share,
 * never on it.
 *
 * <p>An {@code if=} branch now follows the {@code <switch>} rule: its rows are counted in the order
 * of the file and the branch is dealt over them, whatever the condition reads and on every engine.
 *
 * <p>One seed proves nothing — the old behaviour landed on the right count by luck now and then —
 * so each test sweeps seeds and asks for the same count every time.
 */
class IfBranchShareTest {

  private static List<String> rowsOf(String config) {
    return Arrays.stream(TDC.options().configString(config).build().toString().split("\n"))
        .filter(line -> !line.isEmpty())
        .toList();
  }

  private static List<List<String>> perSeedRows(Function<String, String> config, int seeds) {
    List<List<String>> runs = new ArrayList<>();
    for (int s = 0; s < seeds; s++) {
      runs.add(rowsOf(config.apply("s" + s)));
    }
    return runs;
  }

  /** The distinct tallies of {@code value} across the seeds — exactness is a set of one. */
  private static Set<Long> tallies(List<List<String>> runs, String value) {
    Set<Long> out = new HashSet<>();
    for (List<String> rows : runs) {
      out.add(rows.stream().filter(value::equals).count());
    }
    return out;
  }

  private static String engineAttr(String engine) {
    return engine == null ? "" : " engine=\"" + engine + "\"";
  }

  /** 200 rows, a hundred of them Male; the Male branch spends 20% on SPECIAL. */
  private static String simple(String seed, String engine) {
    return "<tdc><env count=\"200\" seed=\"" + seed + "\" local=\"en\"" + engineAttr(engine) + ">"
        + "<sequence name=\"G\"><gen type=\"text\" value=\"Male,Female\" percent=\"50,50\"/>"
        + "</sequence><sequence name=\"D\">"
        + "<gen type=\"text\" value=\"SPECIAL,ordinary\" percent=\"20,80\" if=\"G == 'Male'\"/>"
        + "<gen type=\"text\" value=\"other\" if=\"G == 'Female'\"/>"
        + "</sequence></env><block><line><data>${{G}},${{D}}</data></line></block></tdc>";
  }

  @Nested
  @DisplayName("a share inside an if= branch keyed on one value")
  class KeyedOnOneValue {

    @Test
    @DisplayName("is a quota over the branch, not over the run")
    void quotaOverTheBranch() {
      assertEquals(Set.of(20L), tallies(perSeedRows(s -> simple(s, null), 20), "Male,SPECIAL"));
    }

    @Test
    @DisplayName("gives the same rows on the in-memory and the streaming engine")
    void sameOnBothEngines() {
      List<List<String>> memory = perSeedRows(s -> simple(s, "1"), 20);
      assertEquals(memory, perSeedRows(s -> simple(s, "2"), 20));
      assertEquals(Set.of(20L), tallies(memory, "Male,SPECIAL"));
    }

    @Test
    @DisplayName("reads G.Male and a bare word the same way as a quoted value")
    void spellings() {
      for (String cond : List.of("G.Male", "G == Male")) {
        Function<String, String> memory =
            s -> simple(s, "1").replace("if=\"G == 'Male'\"", "if=\"" + cond + "\"");
        Function<String, String> streaming =
            s -> simple(s, "2").replace("if=\"G == 'Male'\"", "if=\"" + cond + "\"");
        List<List<String>> rows = perSeedRows(memory, 5);
        assertEquals(rows, perSeedRows(streaming, 5), cond);
        assertEquals(rows, perSeedRows(s -> simple(s, "1"), 5), cond);
        assertEquals(Set.of(20L), tallies(rows, "Male,SPECIAL"), cond);
      }
    }

    @Test
    @DisplayName("deals a later branch over its own value too")
    void laterBranch() {
      Function<String, Function<String, String>> config =
          engine ->
              seed ->
                  "<tdc><env count=\"200\" seed=\"" + seed + "\" local=\"en\""
                      + engineAttr(engine) + ">"
                      + "<sequence name=\"G\"><gen type=\"text\" value=\"Male,Female\""
                      + " percent=\"50,50\"/></sequence><sequence name=\"D\">"
                      + "<gen type=\"text\" value=\"m\" if=\"G == 'Male'\"/>"
                      + "<gen type=\"text\" value=\"RARE,usual\" percent=\"10,90\""
                      + " if=\"G === 'Female'\"/>"
                      + "</sequence></env><block><line><data>${{G}},${{D}}</data></line>"
                      + "</block></tdc>";
      List<List<String>> memory = perSeedRows(config.apply("1"), 20);
      assertEquals(memory, perSeedRows(config.apply("2"), 20));
      assertEquals(Set.of(10L), tallies(memory, "Female,RARE"));
    }

    @Test
    @DisplayName("spends an unweighted list evenly over the branch, on both engines")
    void unweightedEvenly() {
      Function<String, Function<String, String>> config =
          engine ->
              seed ->
                  "<tdc><env count=\"200\" seed=\"" + seed + "\" local=\"en\" engine=\""
                      + engine + "\">"
                      + "<sequence name=\"G\"><gen type=\"text\" value=\"M,F\" percent=\"50,50\"/>"
                      + "</sequence><sequence name=\"N\"><gen type=\"text\" value=\"a,b,c,d\""
                      + " if=\"G == 'M'\"/></sequence></env><block><line>"
                      + "<data>${{G}}-${{N}}</data></line></block></tdc>";
      List<List<String>> memory = perSeedRows(config.apply("1"), 20);
      assertEquals(memory, perSeedRows(config.apply("2"), 20));
      for (List<String> rows : memory) {
        for (String v : List.of("a", "b", "c", "d")) {
          assertEquals(25, rows.stream().filter(("M-" + v)::equals).count(), v);
        }
      }
    }
  }

  @Nested
  @DisplayName("a branch keyed on a compound's field")
  class CompoundField {

    // 200 rows: P.g is M on exactly 100, and the branch deals a,b,c,d over those hundred, 25 each.
    private static final String P =
        "<sequence name=\"P\"><gen name=\"g\" type=\"text\" value=\"M,F\"/>"
            + "<gen name=\"h\" type=\"number\" value=\"1..9\"/></sequence>";

    private static String config(String body, String seed, String engine) {
      return "<tdc><env count=\"200\" seed=\"" + seed + "\" local=\"en\"" + engineAttr(engine)
          + ">" + P + body + "</env><block><line><data>${{P.g}} ${{D}}</data></line></block></tdc>";
    }

    private void exactAndSameOnBothEngines(String body) {
      List<List<String>> memory = perSeedRows(s -> config(body, s, "1"), 5);
      assertEquals(memory, perSeedRows(s -> config(body, s, "2"), 5));
      for (String v : List.of("a", "b", "c", "d")) {
        assertEquals(Set.of(25L), tallies(memory, "M " + v), v);
      }
    }

    @Test
    @DisplayName("an if= branch is exact and the same on both engines")
    void ifBranch() {
      exactAndSameOnBothEngines(
          "<sequence name=\"D\"><gen type=\"text\" value=\"a,b,c,d\" if=\"P.g == 'M'\"/>"
              + "</sequence>");
    }

    @Test
    @DisplayName("a single-key <case> is exact and the same on both engines")
    void singleKeyCase() {
      exactAndSameOnBothEngines(
          "<switch name=\"D\" on=\"P.g\"><case is=\"M\"><gen type=\"text\" value=\"a,b,c,d\"/>"
              + "</case></switch>");
    }

    @Test
    @DisplayName("follows the field <distinct> rearranged, not the one it was dealt")
    void distinctCompound() {
      // After <distinct> the field's deck no longer says which row holds which value.
      String body =
          "<sequence name=\"Q\"><distinct><gen name=\"g\" type=\"text\" value=\"X,Y\"/>"
              + "<gen name=\"h\" type=\"text\" value=\"X,Y\"/></distinct></sequence>"
              + "<switch name=\"D\" on=\"Q.g\"><case is=\"X\"><gen type=\"text\""
              + " value=\"a,b,c,d\"/></case></switch>";
      Function<String, Function<String, String>> distinct =
          engine -> seed -> config(body, seed, engine).replace("${{P.g}}", "${{Q.g}}");
      assertEquals(perSeedRows(distinct.apply("1"), 5), perSeedRows(distinct.apply("2"), 5));
    }
  }

  @Nested
  @DisplayName("a share inside any other if= branch")
  class AnyOtherCondition {

    /** Four values a quarter each; the branch takes two of them — a hundred rows of 200. */
    private String union(String seed, String engine) {
      return "<tdc><env count=\"200\" seed=\"" + seed + "\" local=\"en\"" + engineAttr(engine)
          + "><sequence name=\"X\"><gen type=\"text\" value=\"a,b,c,d\"/></sequence>"
          + "<sequence name=\"D\"><gen type=\"text\" value=\"SPECIAL,ordinary\""
          + " percent=\"20,80\" if=\"X == 'a' || X == 'b'\"/></sequence></env>"
          + "<block><line><data>${{D}}</data></line></block></tdc>";
    }

    @Test
    @DisplayName("is still a quota over the branch")
    void stillAQuota() {
      assertEquals(Set.of(20L), tallies(perSeedRows(s -> union(s, null), 20), "SPECIAL"));
    }

    @Test
    @DisplayName("prints the same rows on the in-memory and the streaming engine")
    void sameOnBothEngines() {
      assertEquals(perSeedRows(s -> union(s, "1"), 20), perSeedRows(s -> union(s, "2"), 20));
    }

    @Test
    @DisplayName("counts the fallback branch over the rows it takes")
    void fallbackBranch() {
      Function<String, String> config =
          seed ->
              "<tdc><env count=\"200\" seed=\"" + seed + "\" local=\"en\">"
                  + "<sequence name=\"G\"><gen type=\"text\" value=\"M,F\" percent=\"50,50\"/>"
                  + "</sequence><sequence name=\"D\">"
                  + "<gen type=\"text\" value=\"m\" if=\"G == 'M'\"/>"
                  + "<gen type=\"text\" value=\"RARE,usual\" percent=\"10,90\"/>"
                  + "</sequence></env><block><line><data>${{G}},${{D}}</data></line></block>"
                  + "</tdc>";
      assertEquals(Set.of(10L), tallies(perSeedRows(config, 20), "F,RARE"));
    }
  }

  @Nested
  @DisplayName("a weighted choice in advanced_regex inside a branch")
  class WeightedChoice {

    private Map<String, Integer> tally(List<String> rows) {
      Map<String, Integer> out = new LinkedHashMap<>();
      for (String r : rows) {
        out.merge(r.substring(0, Math.min(2, r.length())), 1, Integer::sum);
      }
      return out;
    }

    private static final String PATTERN = "(?%{70:RU;20:US;10:DE})-[0-9]{2}";

    @Test
    @DisplayName("is exact over an if= branch")
    void ifBranch() {
      List<String> rows =
          rowsOf(
              "<tdc><env count=\"1000\" seed=\"h6\" local=\"en\">"
                  + "<sequence name=\"X\"><gen type=\"text\" value=\"a,b\"/></sequence>"
                  + "<sequence name=\"P\"><gen type=\"advanced_regex\" value=\"" + PATTERN
                  + "\" if=\"X == 'a'\"/></sequence>"
                  + "</env><block><line><data>${{P}}</data></line></block></tdc>");
      assertEquals(Map.of("RU", 350, "US", 100, "DE", 50), tally(rows));
    }

    @Test
    @DisplayName("is exact over a multi-key <case>")
    void multiKeyCase() {
      List<String> rows =
          rowsOf(
              "<tdc><env count=\"1000\" seed=\"h6\" local=\"en\">"
                  + "<sequence name=\"X\"><gen type=\"text\" value=\"a,b,c,d\"/></sequence>"
                  + "<switch name=\"P\" on=\"X\"><case is=\"a|b\"><gen type=\"advanced_regex\""
                  + " value=\"" + PATTERN + "\"/></case></switch>"
                  + "</env><block><line><data>${{P}}</data></line></block></tdc>");
      assertEquals(Map.of("RU", 350, "US", 100, "DE", 50), tally(rows));
    }

    @Test
    @DisplayName("is exact over <default>")
    void defaultBranch() {
      List<String> rows =
          rowsOf(
              "<tdc><env count=\"1000\" seed=\"h6\" local=\"en\">"
                  + "<sequence name=\"X\"><gen type=\"text\" value=\"a,b\"/></sequence>"
                  + "<switch name=\"P\" on=\"X\"><case is=\"b\"><data>-</data></case><default>"
                  + "<gen type=\"advanced_regex\" value=\"" + PATTERN + "\"/></default></switch>"
                  + "</env><block><line><data>${{P}}</data></line></block></tdc>");
      assertEquals(Map.of("-", 500, "RU", 350, "US", 100, "DE", 50), tally(rows));
    }
  }

  @Nested
  @DisplayName("a share inside a branch streams, whatever picks its rows")
  class Routing {

    private static final String G =
        "<sequence name=\"G\"><gen type=\"text\" value=\"M,F\" percent=\"50,50\"/></sequence>";
    private static final String SHARE = "type=\"text\" value=\"x,y\" percent=\"20,80\"";
    private static final String DRAWN = "<gen type=\"number\" value=\"1..1000\"/>";

    private int engineFor(String envBody) {
      return TDC.options()
          .configString(
              "<tdc><env count=\"5\" seed=\"s\" local=\"en\" mode=\"disk\">" + envBody
                  + "</env><block><line><data>x</data></line></block></tdc>")
          .build()
          .engine();
    }

    @Test
    @DisplayName("keyed on one value of a plain list, as a single-key <case>")
    void oneValue() {
      assertEquals(
          2, engineFor(G + "<sequence name=\"D\"><gen " + SHARE + " if=\"G == 'M'\"/></sequence>"));
    }

    @Test
    @DisplayName("the spellings the docs use — G.M, a bare word, != over two values")
    void spellings() {
      for (String cond : List.of("G.M", "G == M", "G != 'F'", "'M' === G")) {
        assertEquals(
            2,
            engineFor(G + "<sequence name=\"D\"><gen " + SHARE + " if=\"" + cond + "\"/></sequence>"),
            cond);
      }
    }

    @Test
    @DisplayName("a second column or a function in the condition")
    void secondColumnOrCall() {
      for (String cond : List.of("G == 'M' && H == 'M'", "abs(G) == 1", "G == H")) {
        assertEquals(
            2,
            engineFor(
                G + "<sequence name=\"H\"><gen type=\"text\" value=\"M,F\"/></sequence>"
                    + "<sequence name=\"D\"><gen " + SHARE + " if=\"" + cond + "\"/></sequence>"),
            cond);
      }
    }

    @Test
    @DisplayName("a later branch keyed on one value of the same list")
    void laterBranch() {
      assertEquals(
          2,
          engineFor(
              G + "<sequence name=\"D\"><gen type=\"text\" value=\"m\" if=\"G == 'M'\"/><gen "
                  + SHARE + " if=\"G === 'F'\"/></sequence>"));
    }

    @Test
    @DisplayName("two values of one list, a comparison of a number")
    void otherConditions() {
      assertEquals(
          2,
          engineFor(
              G + "<sequence name=\"D\"><gen " + SHARE + " if=\"G == 'M' || G == 'F'\"/>"
                  + "</sequence>"));
      assertEquals(
          2,
          engineFor(
              "<sequence name=\"A\">" + DRAWN + "</sequence><sequence name=\"D\"><gen " + SHARE
                  + " if=\"A > 5\"/></sequence>"));
    }

    @Test
    @DisplayName("a field of a compound")
    void compoundField() {
      assertEquals(
          2,
          engineFor(
              "<sequence name=\"P\"><gen name=\"g\" type=\"text\" value=\"M,F\"/>"
                  + "<gen name=\"h\" type=\"number\" value=\"1..9\"/></sequence>"
                  + "<sequence name=\"D\"><gen " + SHARE + " if=\"P.g == 'M'\"/></sequence>"));
    }

    @Test
    @DisplayName("a condition that fails on a value — the rows report it, the router does not fail on it")
    void failingCondition() {
      assertEquals(
          2,
          engineFor(
              "<sequence name=\"G\"><gen type=\"text\" value=\"1,2\"/></sequence>"
                  + "<sequence name=\"D\"><gen " + SHARE + " if=\"G % 0 == 1\"/></sequence>"));
    }

    @Test
    @DisplayName("the branch with no if=")
    void fallback() {
      assertEquals(
          2,
          engineFor(
              G + "<sequence name=\"D\"><gen type=\"text\" value=\"m\" if=\"G == 'M'\"/><gen "
                  + SHARE + "/></sequence>"));
    }

    @Test
    @DisplayName("a <case> with several keys, <default>, a <switch> on a number or inside a <case>")
    void switchBranches() {
      String share = "<gen " + SHARE + "/>";
      String subjects =
          G + "<sequence name=\"H\"><gen type=\"text\" value=\"M,F\"/></sequence>"
              + "<sequence name=\"N\">" + DRAWN + "</sequence>";
      for (String body :
          List.of(
              "<switch name=\"D\" on=\"G\"><case is=\"M|F\">" + share + "</case></switch>",
              "<switch name=\"D\" on=\"G\"><case is=\"M\"><data>m</data></case><default>" + share
                  + "</default></switch>",
              "<switch name=\"D\" on=\"N\"><case is=\"3\">" + share + "</case></switch>",
              "<switch name=\"D\" on=\"G\"><case is=\"M\"><switch on=\"H\"><case is=\"M\">" + share
                  + "</case></switch></case></switch>")) {
        assertEquals(2, engineFor(subjects + body), body);
      }
    }

    @Test
    @DisplayName("a parent= with a value, a bare one, one with a trailing dot, one that is a number")
    void parents() {
      for (String parent : List.of("G.M", "G", "G.")) {
        assertEquals(
            2,
            engineFor(
                G + "<sequence name=\"C\" parent=\"" + parent + "\">" + DRAWN + "</sequence>"),
            parent);
      }
      assertEquals(
          2,
          engineFor(
              "<sequence name=\"N\">" + DRAWN + "</sequence><sequence name=\"C\" parent=\"N.3\">"
                  + "<gen " + SHARE + "/></sequence>"));
    }

    @Test
    @DisplayName("a branch with no share, whatever its condition")
    void noShare() {
      assertEquals(
          2,
          engineFor(
              "<sequence name=\"A\">" + DRAWN + "</sequence><sequence name=\"D\"><gen"
                  + " type=\"text\" value=\"x,y\" if=\"A > 5\"/></sequence>"));
    }
  }
}
