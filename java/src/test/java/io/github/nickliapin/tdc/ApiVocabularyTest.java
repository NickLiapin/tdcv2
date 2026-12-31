package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNotNull;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.function.BiConsumer;
import org.junit.jupiter.api.DynamicTest;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.TestFactory;
import org.junit.jupiter.api.io.TempDir;

/**
 * The object a finished run hands back answers to the SAME names in all five implementations.
 *
 * <p>There was no guard on this surface and it drifted: Python had no {@code to_string}, Java no
 * {@code toArray}, C# neither {@code GetAt} nor {@code Iterate}, Rust neither {@code to_array} nor
 * {@code get_at}. Each was reasonable in its own language and wrong for a reader crossing between
 * them — which is the only way this library is ever read, because it exists to be used beside the
 * generator.
 *
 * <p>The fixture is the vocabulary; this test asks Java to answer to it.
 */
final class ApiVocabularyTest {

  private static final Path FIXTURE =
      Path.of("..", "fixtures", "cross-language", "api.json").toAbsolutePath().normalize();

  @TestFactory
  List<DynamicTest> theSharedNameExists() {
    JsonNode doc;
    try {
      doc = new ObjectMapper().readTree(Files.readString(FIXTURE));
    } catch (IOException e) {
      throw new UncheckedIOException(e);
    }

    JsonNode members = doc.get("members");
    // A fixture that says nothing would let every name below pass by saying nothing.
    assertTrue(members.size() > 5, "the vocabulary is not empty");

    List<DynamicTest> tests = new ArrayList<>();
    for (JsonNode member : members) {
      String name = member.get("java").asText();
      String concept = member.get("concept").asText();
      tests.add(
          DynamicTest.dynamicTest(
              name + " — " + concept,
              () -> {
                boolean found = false;
                for (var method : TDC.class.getMethods()) {
                  if (method.getName().equals(name)) {
                    found = true;
                    break;
                  }
                }
                assertTrue(found, "TDC has no method named " + name);
              }));
    }
    return tests;
  }

  /** Each reader, read to the end — an iterator that is never drained checks nothing. */
  private static final Map<String, BiConsumer<TDC, Integer>> READERS =
      Map.of(
          "the whole run as text", (tdc, index) -> tdc.toString(),
          "every record, materialised", (tdc, index) -> tdc.toArray(),
          "every record, one at a time", (tdc, index) -> tdc.iterate().forEach(row -> {}),
          "one record by position", (tdc, index) -> tdc.getAt(index),
          "the run as columns rather than rows", (tdc, index) -> tdc.toColumns());

  @TestFactory
  List<DynamicTest> aFailingEachAssertionStopsEveryReader() throws IOException {
    JsonNode rule = new ObjectMapper().readTree(Files.readString(FIXTURE)).get("everyReaderKeepsEachAssert");
    String config = rule.get("config").asText();
    String message = rule.get("message").asText();
    List<DynamicTest> tests = new ArrayList<>();
    for (JsonNode reader : rule.get("readers")) {
      String concept = reader.get("concept").asText();
      int index = reader.has("index") ? reader.get("index").asInt() : 0;
      tests.add(
          DynamicTest.dynamicTest(
              concept,
              () -> {
                BiConsumer<TDC, Integer> read = READERS.get(concept);
                assertNotNull(read, "no reader mapped for " + concept);
                TDC tdc = TDC.options().configString(config).build();
                RuntimeException thrown =
                    assertThrows(RuntimeException.class, () -> read.accept(tdc, index));
                assertTrue(
                    thrown.getMessage().contains(message),
                    "expected \"" + message + "\", got: " + thrown.getMessage());
              }));
    }
    return tests;
  }

  @Test
  void anExceptionNamesTheFirstError() throws IOException {
    JsonNode rule =
        new ObjectMapper().readTree(Files.readString(FIXTURE)).get("anExceptionNamesTheFirstError");
    String config = rule.get("config").asText();
    String message =
        assertThrows(
                RuntimeException.class,
                () -> TDC.options().configString(config).build().toString())
            .getMessage();
    assertTrue(message.contains(rule.get("message").asText()), message);
    assertFalse(message.contains(rule.get("notInTheMessage").asText()), message);
  }

  @TestFactory
  List<DynamicTest> everyColumnReachesEveryReader() throws IOException {
    JsonNode rule =
        new ObjectMapper().readTree(Files.readString(FIXTURE)).get("everyColumnReachesEveryReader");
    Map<String, List<Object>> columns = columnsIn(rule);
    List<Map<String, String>> rows = new ArrayList<>();
    for (JsonNode row : rule.get("rows")) {
      Map<String, String> cells = new HashMap<>();
      for (Map.Entry<String, JsonNode> cell : row.properties()) {
        cells.put(cell.getKey(), cell.getValue().asText());
      }
      rows.add(cells);
    }

    List<DynamicTest> tests = new ArrayList<>();
    for (JsonNode config : rule.get("configs")) {
      tests.add(
          DynamicTest.dynamicTest(
              "config " + (tests.size() + 1),
              () -> {
                TDC tdc = TDC.options().configString(config.asText()).build();
                assertEquals(columns, columnsOf(tdc));
                assertEquals(rows, tdc.toArray().stream().map(TDC.Row::toMap).toList());
                List<Map<String, String>> walked = new ArrayList<>();
                tdc.iterate().forEach(row -> walked.add(row.toMap()));
                assertEquals(rows, walked);
                for (int i = 0; i < rows.size(); i++) {
                  assertEquals(rows.get(i), tdc.getAt(i).toMap());
                }
              }));
    }
    return tests;
  }

  @Test
  void aColumnIsNumbersByOneRuleInEveryLanguage() throws IOException {
    JsonNode rule =
        new ObjectMapper().readTree(Files.readString(FIXTURE)).get("whatAColumnCountsAsANumber");
    TDC tdc = TDC.options().configString(rule.get("config").asText()).build();
    assertEquals(columnsIn(rule), columnsOf(tdc));
  }

  private static Map<String, List<Object>> columnsIn(JsonNode rule) {
    Map<String, List<Object>> columns = new HashMap<>();
    for (Map.Entry<String, JsonNode> column : rule.get("columns").properties()) {
      List<Object> cells = new ArrayList<>();
      for (JsonNode cell : column.getValue()) {
        cells.add(cell.isNull() ? null : cell.isNumber() ? (Object) cell.asDouble() : cell.asText());
      }
      columns.put(column.getKey(), cells);
    }
    return columns;
  }

  private static Map<String, List<Object>> columnsOf(TDC tdc) {
    Map<String, List<Object>> read = new HashMap<>();
    for (Map.Entry<String, Object> column : tdc.toColumns().entrySet()) {
      read.put(column.getKey(), cellsOf(column.getValue()));
    }
    return read;
  }

  @TestFactory
  List<DynamicTest> aNestedRowLosesNothing() throws IOException {
    return nestedRows("aNestedRowLosesNothing");
  }

  @TestFactory
  List<DynamicTest> aCellWithoutAValueIsLeftOut() throws IOException {
    return nestedRows("aCellWithoutAValueIsLeftOut");
  }

  private static List<DynamicTest> nestedRows(String name) throws IOException {
    ObjectMapper json = new ObjectMapper();
    JsonNode rule = json.readTree(Files.readString(FIXTURE)).get(name);
    List<DynamicTest> tests = new ArrayList<>();
    for (JsonNode config : rule.get("configs")) {
      tests.add(
          DynamicTest.dynamicTest(
              "config " + (tests.size() + 1),
              () -> {
                TDC tdc = TDC.options().configString(config.asText()).build();
                List<Map<String, Object>> rows =
                    tdc.toArray().stream().map(TDC.Row::nested).toList();
                assertEquals(rule.get("rows"), json.valueToTree(rows));
              }));
    }
    return tests;
  }

  @TestFactory
  List<DynamicTest> columnsComeInTheOrderOfDeclaration() throws IOException {
    List<DynamicTest> tests = new ArrayList<>();
    for (JsonNode run : rule("columnsComeInTheOrderOfDeclaration").get("runs")) {
      List<String> expected = new ArrayList<>();
      run.get("columns").forEach(name -> expected.add(name.asText()));
      for (JsonNode engine : run.get("engines")) {
        tests.add(
            DynamicTest.dynamicTest(
                "engine " + engine + ", " + expected,
                () -> {
                  TDC.Options options = TDC.options().configString(run.get("config").asText());
                  TDC tdc = options.engine(engine.asInt()).build();
                  assertEquals(expected, List.copyOf(tdc.toColumns().keySet()));
                }));
      }
    }
    return tests;
  }

  @Test
  void theProjectIsTheOneOfBaseDir(@TempDir Path root) throws IOException {
    JsonNode rule = rule("theProjectIsTheOneOfBaseDir");
    Map<String, String> files = new HashMap<>();
    rule.get("files").fields().forEachRemaining(f -> files.put(f.getKey(), f.getValue().asText()));
    files.put(rule.get("configFile").asText(), rule.get("config").asText());
    for (Map.Entry<String, String> file : files.entrySet()) {
      Path path = root.resolve(file.getKey());
      Files.createDirectories(path.getParent());
      Files.writeString(path, file.getValue());
    }
    Path baseDir = root.resolve(rule.get("baseDir").asText());
    TDC.Options text = TDC.options().configString(rule.get("config").asText());
    TDC.Options file = TDC.options().configFile(root.resolve(rule.get("configFile").asText()));
    assertEquals(rule.get("expected").asText(), text.baseDir(baseDir).build().toString());
    assertEquals(rule.get("expected").asText(), file.baseDir(baseDir).build().toString());
  }

  @TestFactory
  List<DynamicTest> aBadOptionIsRefusedByName() throws IOException {
    JsonNode rule = rule("aBadOptionIsRefusedByName");
    List<DynamicTest> tests = new ArrayList<>();
    for (JsonNode refused : rule.get("refused")) {
      JsonNode value = refused.get("value");
      if (value.isNumber() && !value.canConvertToInt()) {
        continue;
      }
      TDC.Options options = TDC.options().configString(rule.get("config").asText());
      switch (refused.get("option").asText()) {
        case "count" -> options.count(value.asInt());
        case "engine" -> options.engine(value.asInt());
        default -> options.mode(value.asText());
      }
      tests.add(
          DynamicTest.dynamicTest(
              refused.get("option").asText() + " " + value,
              () -> {
                Exception thrown =
                    assertThrows(IllegalArgumentException.class, () -> options.build());
                assertEquals(refused.get("message").asText(), thrown.getMessage());
              }));
    }
    return tests;
  }

  private static JsonNode rule(String name) throws IOException {
    return new ObjectMapper().readTree(Files.readString(FIXTURE)).get(name);
  }

  /** A column as a list, whichever of its two shapes it came in: numbers or text. */
  private static List<Object> cellsOf(Object column) {
    List<Object> cells = new ArrayList<>();
    if (column instanceof double[] numbers) {
      for (double number : numbers) {
        cells.add(number);
      }
    } else {
      cells.addAll(Arrays.asList((Object[]) column));
    }
    return cells;
  }
}
