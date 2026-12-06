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
 * workers raced to report theirs. The run now reports the failure of the earliest RANGE that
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
  @DisplayName("the earliest failed range wins, whichever worker claims last")
  void claimKeepsTheEarliest() {
    AtomicInteger flag = new AtomicInteger(4);
    assertFalse(Parallel.supersededAt(flag, 3), "nothing has failed yet");
    Parallel.claimFailure(flag, 2);
    assertEquals(2, flag.get());
    assertTrue(Parallel.supersededAt(flag, 3), "a range after the failing one stops");
    assertFalse(Parallel.supersededAt(flag, 2), "the failing range itself is not superseded");
    assertFalse(Parallel.supersededAt(flag, 1), "a range before it must finish");
    Parallel.claimFailure(flag, 3);
    assertEquals(2, flag.get(), "a later range cannot take the claim back");
    Parallel.claimFailure(flag, 1);
    assertEquals(1, flag.get(), "an earlier range lowers it");
  }

  @Test
  @DisplayName("a claim failing in several ranges names the earliest range's row, every time")
  void namesTheEarliestRange() throws IOException {
    // Four ranges of a hundred. Row 200 is the LAST row of the second range; rows 201 and 301 are
    // the FIRST rows of the third and fourth, so those two workers fail almost at once while the
    // second is still ninety-nine rows in. Reporting whichever failure arrives first names 201 or
    // 301; only ranking by range gives 200, the row one thread names.
    Config config = parse(ids(400, "Id != 200 && Id != 201 && Id != 301"));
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
        assertTrue(message.contains("assert failed on row 200: refused"), message);
        assertFalse(message.contains("row 201"), message);
        assertFalse(message.contains("row 301"), message);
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
  @DisplayName("ranges after the failing one stop instead of rendering for nobody")
  void laterRangesStop() throws IOException {
    // Four ranges of half a million rows, and the claim fails on the FIRST row of the second.
    // The first range must render to its end — it could still fail earlier in the file — but the
    // third and fourth can never change the answer: they must stop while the first is still
    // going, not render a million rows between them for nobody, and none may still be running
    // once the call has returned. Left to run, the four would report about 1.5 million rows by
    // the time the first range finished; stopped, a little over half a million.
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
          "the workers after the failing range kept going: " + reported.get() + " rows");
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
