package io.github.nickliapin.tdc.engine;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/**
 * How a split run is cut into blocks.
 *
 * <p>{@code fixtures/cross-language/block-plan.json} is computed by the reference, and every
 * implementation that splits a run has to cut it the same way. The cut never changes the bytes,
 * but it decides how much a run holds while it waits for a slow block, so a measurement taken on
 * one implementation is only true of the others while the rule is the same.
 */
class BlockPlanTest {

  private static final ObjectMapper JSON = new ObjectMapper();

  /** Every block of a run in order, as the coordinator writes them. */
  private static List<int[]> spans(int count, int jobs, int align) {
    Parallel.BlockPlan plan = Parallel.planBlocks(count, jobs, align);
    List<int[]> out = new ArrayList<>();
    for (int b = 0; b < plan.blocks(); b++) {
      out.add(Parallel.blockSpan(plan, count, b));
    }
    return out;
  }

  @Test
  @DisplayName("cuts every run in block-plan.json exactly as the reference does")
  void sharedVectors() throws IOException {
    String dir = System.getProperty("tdc.fixtures");
    assertTrue(dir != null && !dir.isBlank(), "system property tdc.fixtures is not set");
    JsonNode fixture =
        JSON.readTree(Files.readString(Path.of(dir, "cross-language", "block-plan.json")));
    JsonNode vectors = fixture.get("vectors");
    assertTrue(vectors.size() > 10, "the fixture lost its vectors");
    for (JsonNode v : vectors) {
      Parallel.BlockPlan plan =
          Parallel.planBlocks(v.get("count").asInt(), v.get("jobs").asInt(), v.get("align").asInt());
      assertEquals(
          new Parallel.BlockPlan(v.get("size").asInt(), v.get("blocks").asInt()),
          plan,
          v.toString());
    }
  }

  @Test
  @DisplayName("covers every row once, in order")
  void coversEveryRow() {
    int[][] runs = {{100, 4}, {10, 3}, {7, 7}, {1_000_003, 12}, {10_000_000, 8}};
    for (int[] run : runs) {
      int next = 0;
      for (int[] span : spans(run[0], run[1], 1)) {
        assertEquals(next, span[0]);
        assertTrue(span[1] > span[0], "an empty block in the middle of a run");
        next = span[1];
      }
      assertEquals(run[0], next);
    }
  }

  @Test
  @DisplayName("puts every seam on a batch boundary when asked to, so no batch is fetched twice")
  void seamsOnBatches() {
    int[][] runs = {{100, 3, 10}, {95, 2, 10}, {25, 8, 10}, {5_000_000, 8, 4_096}};
    for (int[] run : runs) {
      Parallel.BlockPlan plan = Parallel.planBlocks(run[0], run[1], run[2]);
      assertEquals(0, plan.size() % run[2]);
      for (int[] span : spans(run[0], run[1], run[2])) {
        assertEquals(0, span[0] % run[2]);
      }
    }
  }

  @Test
  @DisplayName("count=0 is one empty block, so the header and footer still print")
  void emptyRun() {
    List<int[]> spans = spans(0, 4, 1);
    assertEquals(1, spans.size());
    assertEquals(0, spans.get(0)[0]);
    assertEquals(0, spans.get(0)[1]);
  }
}
