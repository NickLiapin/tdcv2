package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertTrue;
import static org.junit.jupiter.api.Assertions.fail;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import com.fasterxml.jackson.databind.node.ArrayNode;
import com.fasterxml.jackson.databind.node.ObjectNode;
import io.github.nickliapin.tdc.errors.Diagnostic;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.parser.TdcParserFacade;
import io.github.nickliapin.tdc.validator.Validator;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;
import java.util.stream.Stream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/**
 * The shared diagnostic cases, word for word: what each diagnostic SAYS.
 *
 * <p>{@link CrossLanguageDiagnosticsTest} holds the severity, the code and the position. This
 * holds the rest — the message, the hint and the did-you-mean — against
 * {@code diagnostic-text.json}, in report order, with an absent field absent.
 *
 * <p>The words were once left out of the contract so that wording could improve freely. The
 * implementations then drifted apart one sentence at a time — a hint listing other names, a
 * suggestion missing, the same list sorted two ways — and no test noticed.
 *
 * <p>A config that does not parse has no entry to compare: each parser runtime words a syntax
 * error its own way, so only its position is shared, and that is the other test's job.
 *
 * <p>Every case is checked before anything fails, so one run lists every sentence that differs
 * rather than the first.
 */
class CrossLanguageDiagnosticTextTest {

  private static final ObjectMapper JSON = new ObjectMapper();

  private static Path fixtures() {
    String fixtures = System.getProperty("tdc.fixtures");
    assertTrue(fixtures != null && !fixtures.isBlank(), "system property tdc.fixtures is not set");
    return Path.of(fixtures).resolve("cross-language");
  }

  @Test
  @DisplayName("every shared diagnostic case is worded as the reference words it")
  void matchesTheReferenceWording() throws IOException {
    Path dir = fixtures().resolve("diagnostics");
    JsonNode text = JSON.readTree(Files.readString(fixtures().resolve("diagnostic-text.json")));
    JsonNode wording = text.get("cases");
    assertTrue(wording != null && wording.isObject(), "diagnostic-text.json has no cases");

    // The reference writes the working directory as {cwd}; this is the one the run started in.
    String cwd = Path.of("").toAbsolutePath().toString();

    List<String> mismatches = new ArrayList<>();
    int total = 0;
    List<Path> files;
    try (Stream<Path> listed = Files.list(dir)) {
      files = listed.filter(f -> f.toString().endsWith(".json")).sorted().toList();
    }
    for (Path file : files) {
      JsonNode doc = JSON.readTree(Files.readString(file));
      for (JsonNode node : doc.get("cases")) {
        total++;
        String key = file.getFileName() + "/" + node.get("name").asText();
        Path baseDir =
            node.hasNonNull("dataPath") ? dir.resolve(node.get("dataPath").asText()) : null;

        JsonNode recorded = wording.get(key);
        if (recorded == null) {
          mismatches.add(key + "\n    no entry in diagnostic-text.json");
          continue;
        }
        ArrayNode want = substitute(recorded, baseDir, cwd);
        ArrayNode got = describe(node.get("config").asText(), baseDir);
        if (!want.equals(got)) {
          mismatches.add(
              key
                  + "\n    expected: "
                  + JSON.writeValueAsString(want)
                  + "\n    actual:   "
                  + JSON.writeValueAsString(got));
        }
      }
    }
    assertTrue(total > 0, "no diagnostic cases found in " + dir);

    if (!mismatches.isEmpty()) {
      fail(
          mismatches.size()
              + " of "
              + total
              + " cases word their diagnostics differently from the reference:\n\n"
              + String.join("\n\n", mismatches)
              + "\n\n"
              + mismatches.size()
              + " of "
              + total
              + " cases differ");
    }
  }

  /** What this implementation says for one config, in the fixture's shape. */
  private static ArrayNode describe(String config, Path baseDir) {
    ArrayNode out = JSON.createArrayNode();
    TdcParserFacade.Result parsed = TdcParserFacade.parse(config);
    if (!parsed.ok()) {
      // Parser wording is the runtime's own; the reference records nothing for it.
      return out;
    }
    for (Diagnostic d : Validator.validate(parsed.tree(), baseDir, DataPacks.bundled())) {
      ObjectNode entry = out.addObject();
      entry.put("code", d.code());
      entry.put("message", slashes(d.message()));
      if (d.hint() != null && !d.hint().isEmpty()) {
        entry.put("hint", slashes(d.hint()));
      }
      if (d.suggestion() != null && !d.suggestion().isEmpty()) {
        entry.put("suggestion", d.suggestion());
      }
    }
    return out;
  }

  /** A path in the words, written on Windows as the other systems write it. */
  private static String slashes(String text) {
    return java.io.File.separatorChar == '\\' ? text.replace('\\', '/') : text;
  }

  /** The recorded entries with {data} and {cwd} replaced by this run's own paths. */
  private static ArrayNode substitute(JsonNode recorded, Path baseDir, String cwd) {
    ArrayNode out = JSON.createArrayNode();
    for (JsonNode item : recorded) {
      ObjectNode entry = out.addObject();
      item.properties()
          .forEach(
              field -> {
                String value = field.getValue().asText();
                if (baseDir != null) {
                  value = value.replace("{data}", baseDir.toString());
                }
                entry.put(field.getKey(), slashes(value.replace("{cwd}", cwd)));
              });
    }
    return out;
  }
}
