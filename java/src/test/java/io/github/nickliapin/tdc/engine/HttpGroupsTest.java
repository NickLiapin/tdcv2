package io.github.nickliapin.tdc.engine;

import static org.junit.jupiter.api.Assertions.assertNotNull;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertTrue;

import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.TdcParserFacade;
import java.util.List;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/**
 * A group counted from the first row beside an http column is not split over threads: every thread
 * would walk the rows above its own, and ask the service about them again.
 */
class HttpGroupsTest {

  private static final String HTTP =
      "<sequence name=\"H\"><gen type=\"http\" src=\"http://127.0.0.1:1/x\"/></sequence>";
  private static final String LIST =
      "<sequence name=\"G\"><gen type=\"text\" value=\"M,F\"/></sequence>";
  private static final String DRAW = "<gen type=\"text\" value=\"x,y\"/>";

  private static String reason(String body) {
    return Parallel.blockReason(
        ConfigBuilder.build(
            TdcParserFacade.parse(
                    "<tdc><env count=\"10\" seed=\"s\" local=\"en\">" + body
                        + "</env><block><line><data>x</data></line></block></tdc>")
                .tree()),
        DataPacks.bundled());
  }

  @Test
  @DisplayName("a list's deck says how many of its rows came before, so nothing is asked twice")
  void dealtGroupsSplit() {
    assertNull(reason(HTTP + LIST + "<sequence name=\"C\" parent=\"G.M\">" + DRAW + "</sequence>"));
    assertNull(
        reason(
            LIST + "<sequence name=\"C\"><gen if=\"G == 'M'\" type=\"text\" value=\"x\"/>"
                + "</sequence>"));
  }

  @Test
  @DisplayName("a group whose rows an answer picks is counted by one thread")
  void countedGroupsDoNot() {
    for (String body :
        List.of(
            "<sequence name=\"C\" parent=\"H.a\">" + DRAW + "</sequence>",
            "<switch name=\"C\" on=\"H\"><case is=\"a\">" + DRAW + "</case></switch>",
            "<sequence name=\"C\"><gen if=\"H == 'a'\" type=\"text\" value=\"x\"/>" + DRAW
                + "</sequence>",
            LIST + "<switch name=\"C\" on=\"G\"><case is=\"M\"><switch on=\"H\"><case is=\"a\">"
                + DRAW + "</case></switch></case></switch>")) {
      String said = reason(HTTP + body);
      assertNotNull(said, body);
      assertTrue(said.contains("asks a web service"), body + ": " + said);
    }
  }
}
