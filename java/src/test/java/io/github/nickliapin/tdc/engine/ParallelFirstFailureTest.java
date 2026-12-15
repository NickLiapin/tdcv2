package io.github.nickliapin.tdc.engine;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.TdcParserFacade;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/**
 * A config with {@code <assert each="…">} splits across workers, and a failure names the row a
 * single thread names.
 *
 * <p>Until 0.5.3 such a config refused to split: the message names the FIRST failing row, and
 * workers raced to report theirs. The run now reports the failure of the earliest BLOCK that
 * failed, which is exactly the row one thread stops on — and that is what makes the split safe.
 * The shared CLI fixture can only prove the reference splits (it is the one that says when it
 * cannot), so the split itself is pinned here.
 */
class ParallelFirstFailureTest {

  private static final long NOW = 1_776_945_600_000L;

  private static Config parse(String source) {
    return ConfigBuilder.build(TdcParserFacade.parse(source).tree());
  }

  private static String ids(int count, String claim) {
    return "<tdc><env count=\""
        + count
        + "\" seed=\"ff\"><sequence name=\"Id\"><gen type=\"increment\" value=\"1\"/></sequence>"
        + "<assert each=\""
        + claim
        + "\" says=\"refused\"/></env><block><line><data>${{Id}}</data></line></block></tdc>";
  }

  @Test
  @DisplayName("an each= assertion no longer keeps a run on one thread")
  void eachSplits() {
    Config config = parse(ids(400, "Id > 0"));
    assertFalse(config.asserts().isEmpty(), "the config must carry its assertion");
    assertTrue(Parallel.canSplit(config, DataPacks.bundled()));
    assertEquals(4, Parallel.resolveWorkers(4, Parallel.canSplit(config, DataPacks.bundled()), 400));
  }

  @Test
  @DisplayName("the earliest failed block wins, whichever worker claims last")
  void claimKeepsTheEarliest() {
    AtomicInteger flag = new AtomicInteger(4);
    assertFalse(Parallel.supersededAt(flag, 3), "nothing has failed yet");
    Parallel.claimFailure(flag, 2);
    assertEquals(2, flag.get());
    assertTrue(Parallel.supersededAt(flag, 3), "a block after the failing one stops");
    assertFalse(Parallel.supersededAt(flag, 2), "the failing block itself is not superseded");
    assertFalse(Parallel.supersededAt(flag, 1), "a block before it must finish");
    Parallel.claimFailure(flag, 3);
    assertEquals(2, flag.get(), "a later block cannot take the claim back");
    Parallel.claimFailure(flag, 1);
    assertEquals(1, flag.get(), "an earlier block lowers it");
  }

  @Test
  @DisplayName("a claim failing in several blocks names the earliest block's row, every time")
  void namesTheEarliestRange() throws IOException {
    // Four workers over 400 rows cut the run into blocks of 13 (block-plan.json), dealt in turn.
    // Row 208 is the LAST row of block 15 (worker 3); rows 209 and 222 are the FIRST rows of
    // blocks 16 and 17 (workers 0 and 1), so those two fail almost at once while worker 3 is still
    // twelve rows in. Reporting whichever failure arrives first names 209 or 222; only ranking by
    // block gives 208, the row one thread names.
    assertEquals(new Parallel.BlockPlan(13, 31), Parallel.planBlocks(400, 4, 1));
    Config config = parse(ids(400, "Id != 208 && Id != 209 && Id != 222"));
    Path dir = Files.createTempDirectory("tdc-first-failure-");
    try {
      Path target = dir.resolve("out.txt");
      Files.writeString(target, "previous\n");
      for (int attempt = 0; attempt < 5; attempt++) {
        RuntimeException failure =
            assertThrows(
                RuntimeException.class,
                () ->
                    Parallel.writeFile(
                        config, DataPacks::bundled, NOW, null, target, 4, 400, null, false));
        String message = failure.getMessage();
        assertTrue(message.contains("assert failed on row 208: refused"), message);
        assertFalse(message.contains("row 209"), message);
        assertFalse(message.contains("row 222"), message);
        assertEquals("previous\n", Files.readString(target), "a failed run replaced the file");
      }
      try (java.util.stream.Stream<Path> left = Files.list(dir)) {
        assertEquals(1, left.count(), "a failed run left a temp file beside the destination");
      }
    } finally {
      deleteTree(dir);
    }
  }

  @Test
  @DisplayName("blocks after the failing one stop instead of rendering for nobody")
  void laterRangesStop() throws IOException {
    // Two million rows, and the claim fails on row 500,001, the first row of block 500. Every
    // block before it must be rendered — one could still fail earlier in the file — but no block
    // after it can change the answer: the workers must stop there, not render the other million
    // and a half rows for nobody, and none may still be running once the call has returned.
    // Stopped, the four report a little over half a million rows between them.
    int count = 2_000_000;
    Config config = parse(ids(count, "Id != 500001"));
    AtomicLong reported = new AtomicLong();
    AtomicLong reports = new AtomicLong();
    Progress progress =
        (phase, done, total) -> {
          reports.incrementAndGet();
          reported.accumulateAndGet(done, Math::max);
        };
    Path dir = Files.createTempDirectory("tdc-first-failure-");
    try {
      RuntimeException failure =
          assertThrows(
              RuntimeException.class,
              () ->
                  Parallel.writeFile(
                      config,
                      DataPacks::bundled,
                      NOW,
                      null,
                      dir.resolve("out.txt"),
                      4,
                      count,
                      progress,
                      false));
      assertTrue(failure.getMessage().contains("assert failed on row 500001: refused"),
          failure.getMessage());
      long atReturn = reports.get();
      assertTrue(reported.get() < count / 2,
          "the workers after the failing block kept going: " + reported.get() + " rows");
      Thread.sleep(200);
      assertEquals(atReturn, reports.get(), "a worker was still running after the call returned");
    } catch (InterruptedException e) {
      Thread.currentThread().interrupt();
    } finally {
      deleteTree(dir);
    }
  }

  private static void deleteTree(Path root) throws IOException {
    try (java.util.stream.Stream<Path> walk = Files.walk(root)) {
      walk.sorted(java.util.Comparator.reverseOrder())
          .forEach(
              p -> {
                try {
                  Files.deleteIfExists(p);
                } catch (IOException ignored) {
                  // A temp file left behind does not make a passing test a failing one.
                }
              });
    }
  }
}
