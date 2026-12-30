package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertNotEquals;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/**
 * The invariants behind {@code uniq} and {@code <distinct>}.
 *
 * <p>The shared cases already pin the exact output, which proves Java and TypeScript agree.
 * These prove the agreed answer is also <em>correct</em>: every tuple really is distinct, and
 * every column really does keep the values it was drawn with. Two implementations can agree on
 * a wrong answer, and only a property check notices.
 */
class UniqDistinctTest {

  private static List<String> lines(String config) {
    return TDC.options().configString(config).build().toString().lines().toList();
  }

  @Test
  @DisplayName("uniq makes every row's tuple distinct")
  void tuplesAreDistinct() {
    List<String> rows =
        lines(
            """
            <tdc><env mode="memory" count="20" seed="u" local="en">
              <sequence name="K" uniq="true">
                <gen name="a" type="text" value="a1,a2,a3,a4"/>
                <gen name="b" type="text" value="b1,b2,b3,b4,b5,b6,b7,b8"/>
              </sequence>
            </env><block><line><data>${{K.a}}-${{K.b}}</data></line></block></tdc>
            """);
    assertEquals(20, rows.size());
    assertEquals(20, new HashSet<>(rows).size(), "duplicate tuples: " + rows);
  }

  @Test
  @DisplayName("uniq only rearranges, so a declared share survives it exactly")
  void sharesSurvive() {
    List<String> rows =
        lines(
            """
            <tdc><env mode="memory" count="8" seed="u-shares" local="en">
              <sequence name="K" uniq="true">
                <gen name="a" type="text" value="a1,a2" percent="25,75"/>
                <gen name="b" type="text" value="b1,b2,b3,b4,b5,b6,b7,b8"/>
              </sequence>
            </env><block><line><data>${{K.a}}|${{K.b}}</data></line></block></tdc>
            """);
    assertEquals(8, new HashSet<>(rows).size(), "tuples are not distinct");

    Map<String, Integer> shares = new HashMap<>();
    for (String row : rows) {
      shares.merge(row.split("\\|")[0], 1, Integer::sum);
    }
    // 25% and 75% of 8 — exactly, not approximately. This is the property that makes uniq a
    // rearrangement rather than a redraw: a share and uniqueness do not trade against each other.
    assertEquals(2, shares.get("a1"));
    assertEquals(6, shares.get("a2"));
  }

  @Test
  @DisplayName("an impossible uniq is refused before any output, and says what it could reach")
  void impossibleUniqIsRefused() {
    // Four combinations exist and ten were asked for. Emitting duplicates quietly would be the
    // worst outcome: the run would look successful and the data would fail downstream.
    //
    // The wording is the reference's, verbatim. A list is dealt in exact shares, and those decide
    // how many records there can be; numbers are drawn again, so what stops them is their range.
    assertEquals(
        "uniq: sequence \"K\" cannot produce 10 unique combinations. Its values are drawn to an"
            + " exact share (percent=, or a weighted pack), so their proportions are fixed by the"
            + " config, and those proportions allow at most 4 distinct rows. Add more values to a"
            + " field (more distinct names, wider ranges…), relax the share, or lower the count.",
        tooFewFor(
            "<gen name=\"a\" type=\"text\" value=\"x,y\"/>"
                + "<gen name=\"b\" type=\"text\" value=\"p,q\"/>"));
    assertEquals(
        "uniq: sequence \"K\" cannot produce 10 unique combinations — its fields allow about 4. Add"
            + " more values to a field (more distinct names, wider ranges…) or lower the count.",
        tooFewFor(
            "<gen name=\"a\" type=\"number\" value=\"1..2\"/>"
                + "<gen name=\"b\" type=\"number\" value=\"1..2\"/>"));
  }

  /** What ten unique rows of these two fields are refused with. */
  private static String tooFewFor(String fields) {
    return assertThrows(
            IllegalStateException.class,
            () ->
                lines(
                    "<tdc><env mode=\"memory\" count=\"10\" seed=\"tiny\" local=\"en\">"
                        + "<sequence name=\"K\" uniq=\"true\">" + fields + "</sequence></env>"
                        + "<block><line><data>${{K.a}}${{K.b}}</data></line></block></tdc>"))
        .getMessage();
  }

  @Test
  @DisplayName("distinct fields never coincide within a row")
  void distinctHolds() {
    for (String row :
        lines(
            """
            <tdc><env mode="memory" count="40" seed="distinct-1" local="en">
              <sequence name="P"><distinct>
                <gen name="A" type="text" value="X,Y"/>
                <gen name="B" type="text" value="X,Y"/>
              </distinct></sequence>
            </env><block><line><data>${{P.A}}|${{P.B}}</data></line></block></tdc>
            """)) {
      String[] parts = row.split("\\|");
      assertNotEquals(parts[0], parts[1], "row " + row);
      assertTrue(Set.of("X", "Y").contains(parts[0]), row);
      assertTrue(Set.of("X", "Y").contains(parts[1]), row);
    }
  }

  @Test
  @DisplayName("a field outside the group is left alone")
  void outsidersAreUnconstrained() {
    List<String> rows =
        lines(
            """
            <tdc><env mode="memory" count="40" seed="distinct-mixed" local="en">
              <sequence name="P">
                <distinct>
                  <gen name="A" type="text" value="X,Y"/>
                  <gen name="B" type="text" value="X,Y"/>
                </distinct>
                <gen name="C" type="text" value="X,Y"/>
              </sequence>
            </env><block><line><data>${{P.A}}${{P.B}}${{P.C}}</data></line></block></tdc>
            """);
    boolean sawCMatchA = false;
    for (String row : rows) {
      assertNotEquals(row.charAt(0), row.charAt(1), "A and B coincided in " + row);
      if (row.charAt(2) == row.charAt(0)) {
        sawCMatchA = true;
      }
    }
    // C shares the list but is outside the group, so it is free to equal A — and over forty rows
    // it does. Constraining it too would be a quiet overreach.
    assertTrue(sawCMatchA, "C never equalled A, so it may be constrained by mistake");
  }

  @Test
  @DisplayName("a source too small for distinctness is reported, not looped on")
  void impossibleDistinctIsRefused() {
    IllegalStateException e =
        assertThrows(
            IllegalStateException.class,
            () ->
                lines(
                    """
                    <tdc><env mode="memory" count="5" seed="distinct-fuse" local="en">
                      <sequence name="P"><distinct>
                        <gen name="A" type="text" value="ONLY"/>
                        <gen name="B" type="text" value="ONLY"/>
                      </distinct></sequence>
                    </env><block><line><data>${{P.A}}${{P.B}}</data></line></block></tdc>
                    """));
    assertTrue(e.getMessage().toLowerCase().contains("distinct"), e.getMessage());
  }

  @Test
  @DisplayName("a row with no subject and a row with an empty one share a block of a uniq group")
  void aMissingSubjectIsAnEmptyOne() {
    // Both take the switch's default, so their values may trade places. Kept apart, they leave
    // each block too small and nine rows are refused.
    List<String> rows =
        lines(
            """
            <tdc><env count="9" seed="s12" mode="memory" local="en">
              <sequence name="G"><gen type="text" value="x,y"/></sequence>
              <sequence name="S" parent="G.x"><gen type="text" value="p,,q"/></sequence>
              <uniq>
                <switch name="A" on="S">
                  <case is="p"><gen type="text" value="1,2,3"/></case>
                  <default><gen type="text" value="1,2,3,4"/></default>
                </switch>
                <switch name="B" on="S">
                  <case is="p"><gen type="text" value="a,b,c"/></case>
                  <default><gen type="text" value="a,b,c,d"/></default>
                </switch>
              </uniq>
            </env><block><line><data>${{A}} ${{B}}</data></line></block></tdc>
            """);
    assertEquals(
        List.of("3 b", "4 b", "2 d", "2 b", "1 a", "4 c", "3 d", "3 a", "1 c"), rows);
  }

  @Test
  @DisplayName("a field drawn again for uniq still reads the column its distribution names")
  void aRedrawReadsItsRow() {
    List<String> rows =
        lines(
            """
            <tdc><env count="7" seed="s2" mode="memory" local="en">
              <sequence name="M"><gen type="text" value="2,3"/></sequence>
              <sequence name="C" uniq="true">
                <gen name="a" type="number" distribution="normal" mean="M" sd="1" decimals="0"/>
                <gen name="b" type="number" value="1..2"/>
              </sequence>
            </env><block><line><data>${{M}} ${{C.a}} ${{C.b}}</data></line></block></tdc>
            """);
    assertEquals(List.of("3 4 1", "3 4 2", "2 0 1", "2 2 2", "2 1 2", "2 5 1", "3 3 1"), rows);
  }

  @Test
  @DisplayName("a repeated record draws its number again and leaves the shares of the list alone")
  void aRedrawKeepsTheShares() {
    // Two letters over nine rows are five of one and four of the other. The number holds no share,
    // so a row that repeats an earlier one takes another number and every other row stays.
    List<String> rows =
        lines(
            """
            <tdc><env count="9" seed="c" mode="memory" local="en">
              <sequence name="P" uniq="true">
                <gen name="a" type="text" value="M,F"/>
                <gen name="h" type="number" value="1..11"/>
              </sequence>
            </env><block><line><data>${{P.a}} ${{P.h}}</data></line></block></tdc>
            """);
    assertEquals(
        List.of("M 8", "F 6", "F 2", "M 2", "M 1", "F 1", "M 3", "M 10", "F 5"), rows);
  }

  @Test
  @DisplayName("both are deterministic")
  void deterministic() {
    String config =
        """
        <tdc><env mode="memory" count="30" seed="det" local="en">
          <sequence name="K" uniq="true">
            <gen name="a" type="text" value="a,b,c,d,e"/>
            <gen name="b" type="text" value="1,2,3,4,5,6,7,8"/>
          </sequence>
        </env><block><line><data>${{K.a}}${{K.b}}</data></line></block></tdc>
        """;
    assertEquals(new ArrayList<>(lines(config)), new ArrayList<>(lines(config)));
  }
}
