package io.github.nickliapin.tdc.engine;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;

import io.github.nickliapin.tdc.TDC;
import java.io.ByteArrayOutputStream;
import java.util.stream.Stream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.Arguments;
import org.junit.jupiter.params.provider.MethodSource;

/**
 * A run long enough to split itself into threads writes what one thread writes.
 *
 * <p>Past {@link Parallel#MIN_ROWS} rows a config is split without being asked, and a worker has no
 * other engine to fall back to: a config the router names for the wrong one stops there, while the
 * same config at ten rows renders. So each shape here is run at that length — the ones that reach
 * an engine by their members' shape, and a list whose elements are worked out only when a row asks,
 * by whichever thread asks first.
 */
class LargeRunRouteTest {

  private static final int ROWS = Parallel.MIN_ROWS + 1_000;

  private static final String POOL =
      "<pool name=\"P\" count=\"400\"><sequence name=\"n\"><gen type=\"increment\" value=\"1\"/>"
          + "</sequence></pool>";

  private static Stream<Arguments> configs() {
    return Stream.of(
        Arguments.of(
            "a pool reference under a parent",
            POOL
                + "<sequence name=\"G\"><gen type=\"text\" value=\"x,y\"/></sequence>"
                + "<sequence name=\"R\" parent=\"G.x\"><gen type=\"pool\" value=\"P\"/></sequence>",
            "${{G}} ${{R.n}}"),
        Arguments.of(
            "a <uniq> over two pool references",
            POOL
                + "<uniq><sequence name=\"A\"><gen type=\"pool\" value=\"P\"/></sequence>"
                + "<sequence name=\"B\"><gen type=\"pool\" value=\"P\"/></sequence></uniq>",
            "${{A.n}} ${{B.n}}"),
        Arguments.of(
            "a <distinct> with a <mix> and a composed member",
            "<distinct><mix name=\"A\" percent=\"50,50\"><case><data>a1</data></case><case>"
                + "<gen type=\"number\" value=\"1..9\"/></case></mix>"
                + "<sequence name=\"B\"><data>a</data><gen type=\"number\" value=\"1..3\"/>"
                + "</sequence>"
                + "</distinct>",
            "${{A}} ${{B}}"),
        Arguments.of(
            "a list a <uniq> group moved",
            "<uniq><sequence name=\"L\"><gen type=\"number\" value=\"1..90\" repeat=\"1..3\"/>"
                + "</sequence><sequence name=\"K\"><gen type=\"number\" value=\"1..900\"/>"
                + "</sequence></uniq><sequence name=\"S\"><gen type=\"formula\""
                + " expr=\"count(L) * 1000 + sum(L)\"/></sequence>",
            "${{L}} ${{K}} ${{S}}"));
  }

  @ParameterizedTest(name = "{0}")
  @MethodSource("configs")
  @DisplayName("the machine's own number of threads writes the bytes one thread writes")
  void aLongRunIsWhatOneThreadWrites(String name, String env, String line) {
    String config =
        "<tdc><env count=\"" + ROWS + "\" seed=\"long\" local=\"en\">" + env
            + "</env><block><line><data>" + line + "</data></line></block></tdc>";
    assertArrayEquals(write(config, 1), write(config, 0), name);
    assertArrayEquals(write(config, 1), write(config, 3), name + ", on three threads");
  }

  private static byte[] write(String config, int workers) {
    ByteArrayOutputStream out = new ByteArrayOutputStream();
    TDC.options().configString(config).build().writeTo(out, workers);
    return out.toByteArray();
  }
}
