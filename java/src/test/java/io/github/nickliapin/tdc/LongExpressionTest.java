package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;

import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;

/**
 * An expression has no length limit: its terms stand side by side, one after another, and each walk
 * over them is a loop. A walk that called itself for every term ended the run in a stack overflow.
 */
class LongExpressionTest {

  private static final int TERMS = 50_000;

  @DisplayName("fifty thousand terms are worked out")
  @ParameterizedTest(name = "{0}X{1}")
  @CsvSource({"'', +1-1, 1 2 3", "X==0||, ==2, false true false", "is_empty(X)?0:, ==2, false true false"})
  void fiftyThousandTerms(String before, String after, String expected) {
    String expression = before.repeat(TERMS) + "X" + (before.isEmpty() ? after.repeat(TERMS / 2) : after);
    String config =
        "<tdc><env count=\"3\" seed=\"s\">"
            + "<sequence name=\"X\"><gen type=\"increment\" value=\"1\"/></sequence>"
            + "<sequence name=\"A\"><gen type=\"formula\" expr=\"" + expression + "\"/></sequence>"
            + "</env><block><line><data>${{A}}</data></line></block></tdc>";
    assertEquals(
        expected.replace(' ', '\n') + "\n", TDC.options().configString(config).build().toString());
  }
}
