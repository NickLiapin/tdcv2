package io.github.nickliapin.tdc.sequence;

import io.github.nickliapin.tdc.format.Transforms;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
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
  public static final int FUSE = 1000;

  /** Redraws a drawn cell is given before the others are asked to make room for it. */
  private static final int FIRST_TRIES = 100;

  /**
   * Redraws for each text seen that bring no other one, before a cell that can keep less gives up.
   * Two words and no third are plain after a hundred; a thousand on every such row would take
   * minutes.
   */
  private static final int PATIENCE = 50;

  /**
   * Redraws of any kind. Only {@code missing=} close to 1 comes near it: an attempt it blanked says
   * nothing about whether the source has another value, so those are not counted against the fuse.
   */
  public static final int ATTEMPTS = 100_000;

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
      texts.add(
          Transforms.formatCell(gen.attrs().get("mask"), gen.attrs().get("case"), missing.token()));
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

  /** A cell drawn again: its text, and whatever the engine keeps beside it. */
  public interface HasValue {
    String value();
  }

  /**
   * How firmly a cell stands where another one of its row holds the same text. The least firm is
   * drawn again first.
   */
  public enum Firmness {
    /** It belongs to its row, a fellow member answers to it, or it has nothing else to be. */
    FIXED,
    /** It is a card of a deck, and its share would move. */
    DEALT,
    /** One of many plain values, each as frequent as the next: a redraw moves two counts by one. */
    EVEN,
    /**
     * It holds no share, and any other draw is as good: the one kind of cell a {@code <uniq>} draws
     * again.
     */
    DRAWN;

    /** The less firm of the two. */
    public Firmness or(Firmness other) {
      return compareTo(other) >= 0 ? this : other;
    }
  }

  /** What a cell drawn again keeps of what its row was dealt. */
  public enum Keep {
    NOTHING,
    /** The case its mix dealt the row, or the length, of a number or of a list. */
    PICK,
    /** Every part of it but the loosest. */
    DEALT;

    private Keep less() {
      return this == DEALT ? PICK : NOTHING;
    }
  }

  /** Draws a cell again. */
  public interface Redraw<T extends HasValue> {

    /**
     * @param attempt 1 and up, names the stream it draws on
     */
    T draw(int attempt, Keep keep);
  }

  /**
   * One member's cell on one row of a {@code <distinct>}.
   *
   * @param keeps the most a redraw of it can keep and still print another text
   */
  public record RowCell<T extends HasValue>(
      String value,
      Firmness firmness,
      Predicate<String> missed,
      Keep keeps,
      Redraw<T> redraw,
      IntFunction<RuntimeException> refuse) {}

  /** Do two of these texts repeat? A blank repeats nothing. */
  public static boolean repeatsOnRow(List<String> values) {
    Set<String> held = new HashSet<>();
    for (String value : values) {
      if (value != null && !value.isEmpty() && !held.add(value)) {
        return true;
      }
    }
    return false;
  }

  /**
   * Settle a row: what each cell was drawn as again, null for one that keeps its value.
   *
   * <p>The firmest cell is settled first and the others make way, in the order they are declared. A
   * cell that finds nothing else to be — one value in its source, a case of plain text — is then
   * settled before all the others that can move, and they make way for it. Only when that has been
   * tried too may a redraw keep less of what the row was dealt, a step at a time, and only when it
   * keeps nothing is the row refused.
   */
  public static <T extends HasValue> List<T> settleRow(List<RowCell<T>> cells) {
    List<Integer> order = new ArrayList<>();
    for (int m = 0; m < cells.size(); m++) {
      order.add(m);
    }
    order.sort(Comparator.comparing(m -> cells.get(m).firmness()));
    Set<Integer> first = new HashSet<>();
    List<Keep> keeps = new ArrayList<>(cells.stream().map(RowCell::keeps).toList());
    while (true) {
      Pass<T> pass = settleInOrder(cells, order, first, keeps);
      if (pass.stuck() < 0) {
        return pass.drawn();
      }
      Integer stuck = pass.stuck();
      RowCell<T> cell = cells.get(stuck);
      if (first.add(stuck)) {
        order.remove(stuck);
        int fixed = 0;
        while (cell.firmness() != Firmness.FIXED
            && fixed < order.size()
            && cells.get(order.get(fixed)).firmness() == Firmness.FIXED) {
          fixed++;
        }
        order.add(fixed, stuck);
      } else if (keeps.get(stuck) != Keep.NOTHING) {
        keeps.set(stuck, keeps.get(stuck).less());
      } else {
        throw cell.refuse().apply(pass.tries());
      }
    }
  }

  /**
   * One pass over a row: what was drawn, and the cell that found nothing in so many redraws, or -1.
   */
  private record Pass<T>(List<T> drawn, int stuck, int tries) {}

  private static <T extends HasValue> Pass<T> settleInOrder(
      List<RowCell<T>> cells, List<Integer> order, Set<Integer> first, List<Keep> keeps) {
    List<T> drawn = new ArrayList<>(Collections.nCopies(cells.size(), null));
    Set<String> seen = new HashSet<>();
    for (int m : order) {
      RowCell<T> cell = cells.get(m);
      String value = cell.value();
      if (value.isEmpty() || cell.missed().test(value)) {
        continue;
      }
      if (seen.contains(value)) {
        Keep keep = keeps.get(m);
        // A share can sit on a value one draw in a hundred gives, and a drawn cell has no such.
        int fuse = cell.firmness() == Firmness.DEALT || first.contains(m) ? FUSE : FIRST_TRIES;
        Fresh<T> fresh =
            redrawFresh(
                seen::contains,
                cell.missed(),
                fuse,
                attempt -> cell.redraw().draw(attempt, keep),
                keep == Keep.NOTHING ? 0 : PATIENCE);
        if (fresh.drawn() == null) {
          return new Pass<>(drawn, m, fresh.attempt());
        }
        drawn.set(m, fresh.drawn());
        value = fresh.drawn().value();
      }
      if (!value.isEmpty()) {
        seen.add(value);
      }
    }
    return new Pass<>(drawn, -1, 0);
  }

  /**
   * What stood, and the attempt that drew it.
   *
   * @param drawn null when nothing stood; {@code attempt} is then how many were tried
   */
  public record Fresh<T>(T drawn, int attempt) {}

  /**
   * The first redraw that {@code missing=} left alone and {@code taken} does not know, with its
   * attempt; none when {@code fuse} redraws that gave a value were all taken.
   */
  public static <T extends HasValue> Fresh<T> redrawFresh(
      Predicate<String> taken, Predicate<String> missed, int fuse, IntFunction<T> redraw) {
    return redrawFresh(taken, missed, fuse, redraw, 0);
  }

  /**
   * As above, but it also gives up when {@code patience} redraws for each text they gave brought no
   * other; 0 for never.
   */
  private static <T extends HasValue> Fresh<T> redrawFresh(
      Predicate<String> taken,
      Predicate<String> missed,
      int fuse,
      IntFunction<T> redraw,
      int patience) {
    Set<String> seen = new HashSet<>();
    int since = 0;
    int tried = 0;
    for (int attempt = 1; attempt <= ATTEMPTS; attempt++) {
      T drawn = redraw.apply(attempt);
      if (missed.test(drawn.value())) {
        continue;
      }
      if (!taken.test(drawn.value())) {
        return new Fresh<>(drawn, attempt);
      }
      tried++;
      if (tried == fuse) {
        return new Fresh<>(null, fuse);
      }
      if (patience == 0) {
        continue;
      }
      since = seen.add(drawn.value()) ? 0 : since + 1;
      if (since == patience * seen.size()) {
        return new Fresh<>(null, attempt);
      }
    }
    return new Fresh<>(null, ATTEMPTS);
  }
}
