package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

/**
 * What the exact engine exists for: declared shares and uniqueness, at the same time, at size.
 *
 * <p>The streaming engine gives one or the other — its unique combinations are uniform by
 * construction. The in-memory engine gives both by holding the whole table. These check that the
 * third gives both without holding it, which is the only reason to have a third.
 */
class ExactDiskTest {

  /**
   * Ten weighted values against sixty, for a hundred records.
   *
   * <p>Six hundred combinations for a hundred rows: comfortable enough that the construction
   * usually lands clean, tight enough that a1's fifty copies need sixty partners to choose from.
   * The b list is built rather than written out — sixty literals would hide the shape.
   */
  private static String uniqConfig() {
    List<String> b = new ArrayList<>();
    for (int i = 1; i <= 60; i++) {
      b.add("b" + i);
    }
    return """
        <tdc><env count="100" seed="exact" local="en" engine="3">
        <sequence name="K" uniq="true">
        <gen name="a" type="text" value="a1,a2,a3,a4,a5,a6,a7,a8,a9,a10" \
        percent="50,20,10,5,5,4,3,1,1,1"/>
        <gen name="b" type="text" value="%s"/>
        </sequence></env><block><line><data>${{K.a}}|${{K.b}}</data></line></block></tdc>"""
        .formatted(String.join(",", b));
  }

  @Test
  @DisplayName("uniqueness and exact shares hold together, which no other engine manages lazily")
  void exactSharesAndUniqueness() {
    TDC tdc = TDC.options().configString(uniqConfig()).build();
    assertEquals(3, tdc.engine());

    Set<String> seen = new HashSet<>();
    Map<String, Integer> shares = new HashMap<>();
    for (TDC.Row row : tdc.iterate()) {
      String a = row.get("K.a");
      assertTrue(seen.add(a + "|" + row.get("K.b")), "a repeated pair at row " + row.index());
      shares.merge(a, 1, Integer::sum);
    }
    assertEquals(100, seen.size());

    // Exactly the declared shares, not approximately. Half the run is a1, and an engine that
    // answers 47 has quietly turned a stated proportion into a sample. Half the combination
    // space is asked for, so collisions are near-certain and the repair really does run —
    // preserving each column's multiset is what keeps these numbers whole.
    assertEquals(50, shares.get("a1"));
    assertEquals(20, shares.get("a2"));
    assertEquals(10, shares.get("a3"));
    assertEquals(5, shares.get("a4"));
    assertEquals(5, shares.get("a5"));
    assertEquals(4, shares.get("a6"));
    assertEquals(3, shares.get("a7"));
    assertEquals(1, shares.get("a8"));
    assertEquals(1, shares.get("a9"));
    assertEquals(1, shares.get("a10"));
  }

  @Test
  @DisplayName("a config the exact construction cannot do still renders, from memory")
  void fallsBackRatherThanFailing() {
    // A weighted advanced_regex needs the whole column, which the seekable path refuses. Engine 3
    // answers anyway — correctness first, memory profile second. It says so before the run: the
    // router names engine 1 for this config, so asking for engine 3 reports the engine that runs.
    String config =
        """
        <tdc><env count="20" seed="fallback" local="en" engine="3">
        <sequence name="V"><gen type="advanced_regex" value="(?%{70:A;30:B})-[0-9]{2}"/></sequence>
        </env><block><line><data>${{V}}</data></line></block></tdc>""";

    TDC tdc = TDC.options().configString(config).build();
    assertEquals(1, tdc.engine());
    int a = 0;
    for (TDC.Row row : tdc.iterate()) {
      assertTrue(row.get("V").matches("[AB]-[0-9]{2}"), "unexpected value " + row.get("V"));
      if (row.get("V").startsWith("A")) {
        a++;
      }
    }
    assertEquals(14, a, "the 70/30 split should still be exact — 14 of 20");
  }

  @Test
  @DisplayName("uniqueness is refused, not approximated, when the data cannot supply it")
  void refusesTheImpossible() {
    String config =
        """
        <tdc><env count="50" seed="tight" local="en" engine="3">
        <sequence name="K" uniq="true">
        <gen name="a" type="text" value="x,y"/>
        <gen name="b" type="text" value="p,q"/>
        </sequence></env><block><line><data>${{K.a}}${{K.b}}</data></line></block></tdc>""";

    // Four combinations, fifty rows asked for. There is no arrangement, and saying so beats
    // shipping fifty rows of which forty-six are duplicates.
    RuntimeException e =
        assertThrows(
            RuntimeException.class, () -> TDC.options().configString(config).build().toString());
    assertTrue(
        e.getMessage().contains("infeasible") || e.getMessage().contains("distinct"),
        "unhelpful message: " + e.getMessage());
  }

  /**
   * A group the bounded repair cannot finish: the four rows of F need all four letters, and the one
   * {@code d} stands on a row it does not look at.
   */
  private static final String TIGHT =
      """
      <tdc><env count="50" seed="pool" local="en"><uniq>\
      <sequence name="G"><gen type="text" value="M,F" percent="92,8"/></sequence>\
      <switch name="F" on="G"><case is="M"><gen type="number" value="1..900"/></case>\
      <case is="F"><gen type="text" value="f1"/></case></switch>\
      <sequence name="L"><gen type="text" value="a,b,c,d" percent="32,32,34,2"/></sequence></uniq></env>\
      <block><line><data>${{G}}|${{F}}|${{L}}</data></line></block></tdc>""";

  private static final String TIGHT_NOTE =
      "uniq \"G × F × L\" is too tight to repair without holding the whole table (1 row(s)"
          + " couldn't be placed), so engine 1 (in memory) runs it and its memory grows with the"
          + " row count";

  @Test
  @DisplayName("handing a tight uniq to the in-memory engine is said once, on every path")
  void tightUniqFallbackIsSaidOnce(@TempDir Path dir) throws Exception {
    // `check` calls this config engine 3, and the run then holds the whole table. Every door into
    // a run has to say so, and say it once: the parallel write plans first and then renders, and
    // a note from both passes would read as two fallbacks.
    List<String> notes = new ArrayList<>();
    TDC.options().configString(TIGHT).onNote(notes::add).build().toString();
    assertEquals(List.of(TIGHT_NOTE), notes, "toString");

    notes.clear();
    TDC.options().configString(TIGHT).onNote(notes::add).build().toList();
    assertEquals(List.of(TIGHT_NOTE), notes, "toList");

    notes.clear();
    TDC.options()
        .configString(TIGHT)
        .onNote(notes::add)
        .build()
        .writeTo(new java.io.StringWriter());
    assertEquals(List.of(TIGHT_NOTE), notes, "writeTo");

    notes.clear();
    Path csv = dir.resolve("out.csv");
    TDC.options().configString(TIGHT).onNote(notes::add).build().writeFile(csv, 4);
    assertEquals(List.of(TIGHT_NOTE), notes, "writeFile across four workers");
    assertEquals(
        TDC.options().configString(TIGHT).build().toString(),
        Files.readString(csv),
        "the note must not touch the data");

    // Parquet writes named columns only, so the same group with names on its data.
    notes.clear();
    String named =
        TIGHT.replace(
            "<data>${{G}}|${{F}}|${{L}}</data>",
            "<data name=\"g\">${{G}}</data><data name=\"f\">${{F}}</data>"
                + "<data name=\"l\">${{L}}</data>");
    TDC.options()
        .configString(named)
        .onNote(notes::add)
        .build()
        .writeFile(dir.resolve("out.parquet"));
    assertEquals(List.of(TIGHT_NOTE), notes, "Parquet");
  }

  @Test
  @DisplayName("no note where engine 3 refuses, or where it never gave up on its memory budget")
  void noNoteWithoutTheRepairFallback() {
    // Named: the refusal is the answer, and it already says everything the note would.
    List<String> notes = new ArrayList<>();
    TDC named = TDC.options().configString(TIGHT).engine(3).onNote(notes::add).build();
    RuntimeException refused = assertThrows(RuntimeException.class, named::toString);
    assertTrue(refused.getMessage().contains("asked for by name"), refused.getMessage());
    assertEquals(List.of(), notes, "named engine 3");

    // A shape the lazy path cannot express goes to engine 1 too, but that is covering what
    // engine 3 is for, not a run that tried and ran out of room — nothing to tell.
    String weighted =
        """
        <tdc><env count="20" seed="fallback" local="en" engine="3">
        <sequence name="V"><gen type="advanced_regex" value="(?%{70:A;30:B})-[0-9]{2}"/></sequence>
        </env><block><line><data>${{V}}</data></line></block></tdc>""";
    TDC.options().configString(weighted).onNote(notes::add).build().toString();
    assertEquals(List.of(), notes, "unsupported shape");
  }
}
