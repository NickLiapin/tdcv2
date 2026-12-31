package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNotEquals;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.quick.Quick;
import io.github.nickliapin.tdc.quick.TdcQuickException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.stream.IntStream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/**
 * The quick API: one value, one call, no config.
 *
 * <p>The values are pinned to the TypeScript implementation's, not merely to themselves. That is
 * the point of the feature existing here at all — a name in a Java unit test and a name in a
 * TypeScript fixture should come from the same list, in the same order, under the same seed. The
 * constants below were read out of the TypeScript reference, and change only when it does.
 */
class QuickTest {

  private static Quick demo() {
    return Quick.tdc().seed("demo").locale("en");
  }

  @Test
  @DisplayName("agrees with the TypeScript implementation, value for value")
  void agreesWithTheReference() {
    Quick tdc = demo();
    assertEquals("Harris", tdc.get("person.lastName"));
    assertEquals("Arthur", tdc.get("person.male.firstName"));
    assertEquals("Logistics", tdc.get("company.industry"));
    assertEquals("3ff6ff76-6ea7-4fad-8b99-3075a14cc7e9", tdc.get("common.id.uuid"));
    assertEquals("DE62299399441396459682", tdc.get("common.finance.iban"));
    assertEquals("699209702", tdc.get("usa.docs.ssn"));
  }

  @Test
  @DisplayName("a call takes the next value rather than re-rendering row one")
  void aCallAdvancesTheStream() {
    // The bug this prevents: a call that means "render one row" returns the same value forever,
    // so a loop of calls produces one name repeated.
    Quick tdc = demo();
    List<String> drawn = new ArrayList<>();
    for (int i = 0; i < 5; i++) {
      drawn.add(tdc.get("person.lastName"));
    }
    assertEquals(List.of("Harris", "Hall", "Matthews", "Mathews", "Snyder"), drawn);
  }

  @Test
  @DisplayName("many() is the same stream as repeated calls")
  void manyIsTheSameStream() {
    assertEquals(
        List.of("Harris", "Hall", "Matthews", "Mathews", "Snyder"),
        demo().many("person.lastName", 5));
  }

  @Test
  @DisplayName("two addresses are two streams")
  void addressesDrawIndependently() {
    Quick tdc = demo();
    tdc.get("company.industry");
    tdc.get("company.industry");
    assertEquals("Harris", tdc.get("person.lastName"));
  }

  @Test
  @DisplayName("the stream continues past one batch, in step with the reference")
  void theStreamCrossesTheBatchBoundary() {
    // BATCH_ROWS values come from one underlying run; the next batch reopens under a derived
    // seed. That boundary is where two implementations drift, so these four straddle it.
    List<String> many =
        Quick.tdc().seed("batch").locale("en").many("person.lastName", Quick.BATCH_ROWS + 88);
    assertEquals(Quick.BATCH_ROWS + 88, many.size());
    assertEquals(List.of("Middleton", "Jordan", "Villegas", "Brown"), many.subList(510, 514));
  }

  @Test
  @DisplayName("seed() and locale() return a new object")
  void seedAndLocaleDoNotMutate() {
    // Two tests must be able to hold two seeds at once without either leaking into the other.
    Quick one = Quick.tdc().seed("a").locale("en");
    Quick two = Quick.tdc().seed("b").locale("en");
    String firstOfOne = one.get("person.lastName");
    assertNotEquals(firstOfOne, two.get("person.lastName"));

    // The stream belongs to the OBJECT, not to the seed.
    assertNotEquals(firstOfOne, one.get("person.lastName"));
    assertEquals(firstOfOne, Quick.tdc().seed("a").locale("en").get("person.lastName"));
  }

  @Test
  @DisplayName("the locale decides what a bare address means")
  void theLocaleDecides() {
    String english = Quick.tdc().seed("l").locale("en").get("person.lastName");
    assertTrue(english.chars().allMatch(c -> c < 128), english);
  }

  @Test
  @DisplayName("an engine generator is reached by name")
  void engineGenerators() {
    assertEquals("66", Quick.tdc().seed("demo").gen("number", Map.of("value", "18..80")));
    assertEquals(
        List.of("332", "591", "349", "665"),
        Quick.tdc().seed("x").genMany("number", Map.of("value", "1..1000"), 4));
  }

  @Test
  @DisplayName("a misspelled address names the nearest one")
  void aMisspelledAddress() {
    TdcQuickException caught =
        assertThrows(
            TdcQuickException.class, () -> Quick.tdc().seed("e").locale("en").get("usa.docs.sn"));
    assertTrue(caught.getMessage().contains("Did you mean \"usa.docs.ssn\""), caught.getMessage());
  }

  @Test
  @DisplayName("a missing pack says so instead of proposing another language")
  void aMissingPack() {
    // The jar carries a starter set; the rest are downloaded. Answering `x-pseudo.person.lastName`
    // with "did you mean en.person.lastName?" offers English to someone who asked for a language nobody has installed.
    TdcQuickException caught =
        assertThrows(
            TdcQuickException.class,
            () -> Quick.tdc().seed("m").locale("en").get("x-pseudo.person.lastName"));
    String message = caught.getMessage();
    assertTrue(message.contains("\"x-pseudo\" pack is not installed"), message);
    assertTrue(message.contains("tdcv2 pack add x-pseudo"), message);
    // Maven puts no `tdcv2` on the PATH, so the advice also has to appear in a form a Java user
    // can type. The line above is the spelling the other four share and every port asserts.
    assertTrue(message.contains("java -jar tdcv2-cli.jar pack add x-pseudo"), message);
    assertFalse(message.contains("Did you mean"), message);
  }

  @Test
  @DisplayName("a count that is not a positive whole number is refused")
  void aBadCount() {
    assertThrows(TdcQuickException.class, () -> demo().many("person.lastName", 0));
  }

  @Test
  @DisplayName("no bundled address collides with a reserved name")
  void reservedNamesAreFree() {
    // The API answers to these words, so a pack category called one of them would be
    // unreachable. This says so when the pack is added rather than when a user cannot reach it.
    Set<String> addresses = DataPacks.bundled().addressList();
    Set<String> roots = new HashSet<>();
    for (String address : addresses) {
      roots.add(address.split("\\.", 2)[0]);
    }
    for (String reserved : Quick.RESERVED_ROOT_NAMES) {
      if (reserved.equals("lang") || reserved.equals("country")) {
        continue;
      }
      assertFalse(roots.contains(reserved), reserved);
    }

    // And the ones reserved at EVERY level, which is where the shared packs matter most: a
    // segment called `many` reads fine through Java's string addresses and is unreachable in
    // TypeScript, Python and C#, where it is the method that draws several values.
    Set<String> segments = new HashSet<>();
    for (String address : addresses) {
      segments.addAll(List.of(address.split("\\.")));
    }
    for (String reserved : Quick.RESERVED_PATH_NAMES) {
      assertFalse(segments.contains(reserved), reserved);
    }
  }

  @Test
  @DisplayName("a pack parameter reaches the generator behind the address")
  void aPackParameterReachesTheGenerator() {
    // `common.internet.email` declares a `domain` sequence in its body, and a caller may
    // override it. The parameter-carrying overloads existed here with nothing holding them:
    // dropping `params` on the floor would have passed every other test in this file.
    String one =
        Quick.seeded("p").locale("en").get("common.internet.email", Map.of("domain", "example.test"));
    assertTrue(one.endsWith("@example.test"), one);

    List<String> several =
        Quick.seeded("p")
            .locale("en")
            .many("common.internet.email", 3, Map.of("domain", "example.test"));
    assertEquals(3, several.size());
    for (String email : several) {
      assertTrue(email.endsWith("@example.test"), email);
    }
  }

  @Test
  @DisplayName("seeded() is the seed without the throwaway random one")
  void seededIsAStaticEntryPoint() {
    assertEquals(
        Quick.tdc().seed("demo").locale("en").get("person.lastName"),
        Quick.seeded("demo").locale("en").get("person.lastName"));
  }

  @Test
  @DisplayName("a bare string is the value attribute")
  void aBareStringIsTheValue() {
    assertEquals(
        Quick.seeded("demo").gen("number", Map.of("value", "18..80")),
        Quick.seeded("demo").gen("number", "18..80"));
    assertEquals(
        List.of("332", "591", "349", "665"), Quick.seeded("x").genMany("number", "1..1000", 4));
  }

  /**
   * The one file all five implementations answer to.
   *
   * <p>The constants above say what the values are; this says that the OTHER FOUR agree, because
   * every implementation reads this same file. It is generated from the reference, so a change to
   * the batch size, the derived seed or the synthesised config shows up here in whichever
   * implementation made it — rather than in a user's diff six months later.
   */
  @Test
  @DisplayName("matches the shared quick vectors")
  void matchesTheSharedQuickVectors() throws Exception {
    String dir = System.getProperty("tdc.fixtures");
    assertTrue(dir != null && !dir.isBlank(), "system property tdc.fixtures is not set");
    Path fixture = Path.of(dir).resolve("cross-language/quick-vectors.json");
    JsonNode root = new ObjectMapper().readTree(Files.readString(fixture));

    assertEquals(Quick.BATCH_ROWS, root.get("batchRows").asInt());

    for (JsonNode c : root.get("addresses")) {
      List<String> expected = new ArrayList<>();
      c.get("expected").forEach(v -> expected.add(v.asText()));
      List<String> drawn =
          Quick.tdc()
              .seed(c.get("seed").asText())
              .locale(c.get("locale").asText())
              .many(c.get("address").asText(), c.get("count").asInt());
      assertEquals(expected, drawn, c.get("address").asText());
    }

    // The same draws spelled from the root of the API. Java takes the path as one string, so
    // this is what holds it to the address the member-by-member implementations arrive at.
    for (JsonNode c : root.get("paths")) {
      List<String> expected = new ArrayList<>();
      c.get("expected").forEach(v -> expected.add(v.asText()));
      List<String> drawn =
          Quick.tdc()
              .seed(c.get("seed").asText())
              .locale(c.get("locale").asText())
              .many(c.get("path").asText(), c.get("count").asInt());
      assertEquals(expected, drawn, c.get("path").asText());
    }

    for (JsonNode c : root.get("pathDiagnostics")) {
      String name = c.get("name").asText();
      TdcQuickException caught =
          assertThrows(
              TdcQuickException.class,
              () ->
                  Quick.tdc()
                      .seed(c.get("seed").asText())
                      .locale(c.get("locale").asText())
                      .get(c.get("path").asText()),
              name);
      for (JsonNode fragment : c.path("contains")) {
        assertTrue(caught.getMessage().contains(fragment.asText()), name + ": " + caught.getMessage());
      }
      for (JsonNode fragment : c.path("absent")) {
        assertFalse(caught.getMessage().contains(fragment.asText()), name + ": " + caught.getMessage());
      }
    }

    for (JsonNode c : root.get("generators")) {
      List<String> expected = new ArrayList<>();
      c.get("expected").forEach(v -> expected.add(v.asText()));
      java.util.Map<String, String> attrs = new java.util.LinkedHashMap<>();
      c.get("attrs").fields().forEachRemaining(e -> attrs.put(e.getKey(), e.getValue().asText()));
      List<String> drawn =
          Quick.tdc()
              .seed(c.get("seed").asText())
              .genMany(c.get("type").asText(), attrs, c.get("count").asInt());
      assertEquals(expected, drawn, c.get("type").asText());
    }

    // Written as numbers and booleans by those whose types allow it. Java asks for text, and the
    // same text has to draw the same.
    for (JsonNode c : root.get("written")) {
      List<String> expected = new ArrayList<>();
      c.get("expected").forEach(v -> expected.add(v.asText()));
      Map<String, String> attrs = new LinkedHashMap<>();
      c.path("attrs").fields().forEachRemaining(e -> attrs.put(e.getKey(), e.getValue().asText()));
      if (c.has("value")) {
        attrs.put("value", c.get("value").asText());
      }
      List<String> drawn =
          Quick.tdc()
              .seed(c.get("seed").asText())
              .genMany(c.get("type").asText(), attrs, c.get("count").asInt());
      assertEquals(expected, drawn, c.toString());
    }

    for (JsonNode c : root.get("diagnostics")) {
      String name = c.get("name").asText();
      Map<String, String> params = new LinkedHashMap<>();
      c.path("attrs").fields().forEachRemaining(a -> params.put(a.getKey(), a.getValue().asText()));
      RuntimeException caught =
          assertThrows(
              RuntimeException.class,
              () ->
                  Quick.tdc()
                      .seed(c.get("seed").asText())
                      .locale(c.get("locale").asText())
                      .get(c.get("address").asText(), params),
              name);
      String message = caught.getMessage();

      if (c.get("verbatim").asBoolean()) {
        assertEquals(c.get("message").asText(), message, name);
        continue;
      }
      // Where the wording is free the fragments are the contract — and this is the
      // implementation it was made free for: Maven puts no `tdcv2` on the PATH, so the
      // sentence here also names the jar invocation and cannot match the reference word
      // for word. The fragments still hold, which is what "the same message" has to mean
      // across five implementations that cannot all say the same thing.
      for (JsonNode fragment : c.path("contains")) {
        assertTrue(message.contains(fragment.asText()), name + ": " + message);
      }
      for (JsonNode fragment : c.path("absent")) {
        assertFalse(message.contains(fragment.asText()), name + ": " + message);
      }
    }
  }

  @Test
  @DisplayName("an empty seed is no seed")
  void emptySeedIsNone() {
    assertNotEquals(
        Quick.seeded("").gen("number", "1..1000000000"),
        Quick.tdc().seed("").gen("number", "1..1000000000"));
  }

  @Test
  @DisplayName("threads that share one stream get every value once")
  void threadsShareAStream() {
    Quick tdc = Quick.tdc().seed("threads");
    List<Integer> got =
        IntStream.range(0, 20_000)
            .parallel()
            .map(i -> Integer.parseInt(tdc.gen("increment", "1")))
            .sorted()
            .boxed()
            .toList();
    assertEquals(IntStream.rangeClosed(1, 20_000).boxed().toList(), got);
  }
}
