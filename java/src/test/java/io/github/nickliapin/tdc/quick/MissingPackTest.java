package io.github.nickliapin.tdc.quick;

import static org.junit.jupiter.api.Assertions.assertEquals;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;
import org.junit.jupiter.api.Test;

/** Which pack the advice names, given the addresses there are: the cases all five read. */
class MissingPackTest {

  @Test
  void theAdviceNamesThePackThatHoldsTheLanguage() throws IOException {
    Path file = Path.of("..", "fixtures", "cross-language", "quick-vectors.json");
    JsonNode rule = new ObjectMapper().readTree(Files.readString(file)).get("missingPacks");
    List<String> known = new ArrayList<>();
    rule.get("known").forEach(address -> known.add(address.asText()));
    for (JsonNode c : rule.get("cases")) {
      String pack = c.get("pack").isNull() ? null : c.get("pack").asText();
      String locale = c.get("locale").asText();
      assertEquals(pack, Quick.uninstalledPack(c.get("address").asText(), locale, known), c.toString());
    }
  }
}
