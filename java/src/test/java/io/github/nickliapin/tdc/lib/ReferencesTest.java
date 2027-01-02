package io.github.nickliapin.tdc.lib;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTimeout;

import io.github.nickliapin.tdc.packs.DynamicAddress;
import java.time.Duration;
import java.util.List;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/** The references written in a text, found in one pass. */
class ReferencesTest {

  private static List<String> bodies(String text) {
    return References.in(text).stream().map(References.Written::body).toList();
  }

  @Test
  @DisplayName("the first closing brace ends a reference")
  void bodiesOfReferences() {
    assertEquals(List.of("X", " Y | upper "), bodies("a${{X}}b${{ Y | upper }}"));
    assertEquals(List.of("c"), bodies("${{a}b}}${{c}}"));
    assertEquals(List.of("a${{b"), bodies("${{a${{b}}"));
    assertEquals(List.of(""), bodies("${{}}"));
    assertEquals(List.of(), bodies("${{a} ${{b"));
    assertEquals(List.of("é"), bodies("$${{é}}}"));
  }

  @Test
  @DisplayName("a reference knows where it stands")
  void positions() {
    assertEquals(List.of(new References.Written("X", 2, 8)), References.in("ab${{X}}c"));
  }

  @Test
  @DisplayName("the text around the columns of an address")
  void pieces() {
    assertArrayEquals(
        new String[] {"person.", ".firstName"},
        DynamicAddress.pieces("person.${{Gender}}.firstName"));
    assertArrayEquals(new String[] {"", "", ""}, DynamicAddress.pieces("${{A}}${{B}}"));
    assertArrayEquals(new String[] {"person.lastName"}, DynamicAddress.pieces("person.lastName"));
    assertArrayEquals(new String[] {"a.${{B"}, DynamicAddress.pieces("a.${{B"));
  }

  @Test
  @DisplayName("a long run of openings is read once")
  void linear() {
    // Reading on to the end of the text from every opening, this took minutes.
    assertTimeout(
        Duration.ofSeconds(5),
        () -> {
          assertEquals(List.of(), References.in("${{".repeat(200_000)));
          assertEquals(List.of(), References.in("${{a}".repeat(200_000)));
          assertEquals(1, DynamicAddress.pieces("${{".repeat(200_000)).length);
        });
  }
}
