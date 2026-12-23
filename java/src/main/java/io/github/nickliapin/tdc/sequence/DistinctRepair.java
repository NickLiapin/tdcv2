package io.github.nickliapin.tdc.sequence;

import io.github.nickliapin.tdc.format.Mask;
import io.github.nickliapin.tdc.format.Transforms;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import java.util.function.IntFunction;
import java.util.function.Predicate;

/**
 * The one loop behind every {@code <distinct>}: settle a cell against what its row already holds.
 *
 * <p>Four places repair a row — the fields of a compound and the members of an env-level group,
 * each on the in-memory and on the streaming engines — and a list under {@code distinct="true"}
 * repairs its elements the same way. They read different streams and refuse in different words; the
 * rule is here, once.
 *
 * <p>The rule about blanks is the part worth stating. <b>A blank is not a value</b>, so two of them
 * on a row do not collide, wherever they came from: {@code parent=}, a {@code <switch>} with no
 * match, {@code missing=}. And {@code missing=} keeps its share only if a redraw cannot move it:
 * the cell that collided held a value, so a redraw that {@code missing=} blanked is no answer and
 * the next attempt is asked. Counted as a collision instead, two members blank on 60% of rows came
 * out blank on 60% and 28%, and a pair blank on the same condition stopped the run.
 */
public final class DistinctRepair {

  /** Redraws that gave a value, all of them taken, before a {@code <distinct>} cell is given up. */
  private static final int FUSE = 1000;

  /**
   * Redraws of any kind. Only {@code missing=} close to 1 comes near it: an attempt it blanked says
   * nothing about whether the source has another value, so those are not counted against the fuse.
   */
  private static final int ATTEMPTS = 100_000;

  private DistinctRepair() {}

  /**
   * What {@code missing=} prints in a cell these generators fill on their own — its token, after
   * {@code mask=} and {@code case=} had their turn at it.
   */
  public static Predicate<String> missingTextOf(List<Config.Gen> gens) {
    Set<String> texts = new HashSet<>();
    for (Config.Gen gen : gens) {
      Imperfections.Missing missing = Imperfections.parseMissing(gen.attrs());
      if (missing == null || missing.probability() <= 0) {
        continue;
      }
      String text = missing.token();
      String mask = gen.attrs().get("mask");
      if (mask != null) {
        text = Mask.apply(mask, text);
      }
      String kase = gen.attrs().get("case");
      if (kase != null && Transforms.isCaseTransform(kase)) {
        text = Transforms.applyCase(kase, text);
      }
      texts.add(text);
    }
    return texts::contains;
  }

  /** The generators that can fill a whole cell of this member of a group, whatever its shape. */
  public static List<Config.Gen> cellGens(Config.SequenceSpec spec) {
    List<Config.Gen> gens = new ArrayList<>();
    add(gens, spec.gen());
    if (spec.items() != null) {
      add(gens, ListItems.soleItem(spec.items()));
    }
    if (spec.branches() != null) {
      spec.branches().forEach(branch -> add(gens, branch.gen()));
    }
    ofMix(spec.mix(), gens);
    ofSwitch(spec.switchSpec(), gens);
    return gens;
  }

  private static void add(List<Config.Gen> gens, Config.Gen gen) {
    if (gen != null) {
      gens.add(gen);
    }
  }

  private static void ofMix(Config.Mix mix, List<Config.Gen> gens) {
    if (mix != null) {
      mix.cases().forEach(body -> ofCase(body, gens));
    }
  }

  private static void ofSwitch(Config.Switch sw, List<Config.Gen> gens) {
    if (sw != null) {
      sw.entries().forEach(entry -> ofCase(entry.value(), gens));
      ofCase(sw.fallback(), gens);
    }
  }

  private static void ofCase(Config.Case body, List<Config.Gen> gens) {
    if (body == null) {
      return;
    }
    for (Config.CasePart part : body.parts()) {
      if (ListItems.isSolePart(body, part)) {
        add(gens, part.gen());
        ofMix(part.mix(), gens);
        ofSwitch(part.switchSpec(), gens);
        return;
      }
    }
  }

  /**
   * The cell as its row keeps it: {@code value}, or the first redraw nothing in {@code seen} holds.
   *
   * @param seen takes what was settled
   * @param redraw is told the attempt, 1 and up, which names the stream it draws on
   */
  public static String settle(
      Set<String> seen,
      String value,
      Predicate<String> missed,
      IntFunction<String> redraw,
      IntFunction<RuntimeException> refuse) {
    if (value.isEmpty() || missed.test(value)) {
      return value;
    }
    String settled =
        seen.contains(value)
            ? redrawFresh(seen::contains, missed, FUSE, redraw, refuse).value()
            : value;
    if (!settled.isEmpty()) {
      seen.add(settled);
    }
    return settled;
  }

  /** A value that stood, and the attempt that drew it. */
  public record Fresh(String value, int attempt) {}

  /**
   * The first redraw that {@code missing=} left alone and {@code taken} does not know, with its
   * attempt.
   */
  public static Fresh redrawFresh(
      Predicate<String> taken,
      Predicate<String> missed,
      int fuse,
      IntFunction<String> redraw,
      IntFunction<RuntimeException> refuse) {
    int tried = 0;
    for (int attempt = 1; attempt <= ATTEMPTS; attempt++) {
      String value = redraw.apply(attempt);
      if (missed.test(value)) {
        continue;
      }
      if (!taken.test(value)) {
        return new Fresh(value, attempt);
      }
      tried++;
      if (tried == fuse) {
        throw refuse.apply(fuse);
      }
    }
    throw refuse.apply(ATTEMPTS);
  }
}
