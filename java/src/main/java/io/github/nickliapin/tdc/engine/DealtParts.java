package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.sequence.DistinctRepair;
import io.github.nickliapin.tdc.sequence.DistinctRepair.Firmness;
import io.github.nickliapin.tdc.sequence.ListItems;
import java.util.ArrayList;
import java.util.Iterator;
import java.util.List;
import java.util.function.Function;
import java.util.function.Supplier;
import java.util.function.UnaryOperator;

/**
 * A cell of several parts, drawn again without moving a share.
 *
 * <p>A {@code <case>} may put a list beside a number: {@code a7}. When a {@code <distinct>} or a
 * {@code <uniq>} finds that text taken, any other number is as good, and any other word is not: the
 * word was dealt, and so were the case of a nested {@code <mix>}, the length of a number and the
 * place of a counter. So the loosest parts of the cell are drawn again ({@link Firmness} says how
 * loose), and the others print what they printed.
 *
 * <p>For that a column remembers, row by row, what its parts were dealt: a flat list in the order
 * the config writes them, one {@link Dealt} for each {@code <mix>} and each {@code <gen>} the row
 * came through. The streaming engines work it out when asked; the in-memory one notes it down while
 * it builds, and only for the members of a {@code <distinct>} or a {@code <uniq>} that have such a
 * cell. The port of the reference's {@code sequence/dealt-parts.ts}.
 */
final class DealtParts {

  private DealtParts() {}

  /**
   * What one part of a cell was dealt.
   *
   * @param pick the case of a mix, the length group of a number or the length of a list; null when
   *     none was dealt
   * @param text what a generator printed; empty for a mix
   * @param held what its elements were dealt, worked out when asked; null when nothing was
   */
  record Dealt(Integer pick, String text, Supplier<List<Config.HeldElement>> held) {

    Dealt(Integer pick, String text) {
      this(pick, text, null);
    }

    /** What a redraw of the part keeps. */
    DistinctShares.Stays stays() {
      return new DistinctShares.Stays(pick, held == null ? null : held.get());
    }
  }

  /**
   * One part of a cell on the way its row took through the cases.
   *
   * @param gen null for a part that is a text
   * @param dealt what the generator was dealt; null for a text
   * @param text the text as it is written, or what the generator printed
   * @param sole is the generator the whole of the value?
   */
  record Part(Config.Gen gen, Dealt dealt, String text, boolean sole) {

    /**
     * How loose the part is. Beside other parts, one that {@code missing=} left blank stays blank,
     * and one that decides by its own value whether it goes missing stays as it was: no text of the
     * whole cell would say that the share has moved.
     */
    Firmness firmness(Function<Config.Gen, Firmness> firmnessOf) {
      if (gen == null
          || (!sole
              && (DistinctRepair.missingTextOf(List.of(gen)).test(text)
                  || BoundColumns.readsOwnValue(gen.attrs().get("missing_when"))))) {
        return Firmness.FIXED;
      }
      return firmnessOf.apply(gen);
    }
  }

  /**
   * What a cell keeps when its loosest parts are drawn again: cells alike in it may print alike.
   *
   * @param parts the text of a part that stays, what one that is drawn again was dealt
   */
  record Kept(List<Integer> cases, List<Object> parts) {}

  /**
   * The parts of one cell.
   *
   * @param cases the case each {@code <mix>} on the way dealt the row: which one it is, is a share
   */
  record Cell(List<Part> parts, List<Integer> cases) {

    /** How loose the loosest generator of the cell is. */
    Firmness loosest(Function<Config.Gen, Firmness> firmnessOf) {
      Firmness most = Firmness.FIXED;
      for (Part part : parts) {
        most = most.or(part.firmness(firmnessOf));
      }
      return most;
    }

    Kept kept(Function<Config.Gen, Firmness> firmnessOf) {
      Firmness loose = loosest(firmnessOf);
      List<Object> stays = new ArrayList<>();
      for (Part part : parts) {
        boolean again = part.gen() != null && part.firmness(firmnessOf) == loose;
        stays.add(again ? part.dealt().stays().key() : part.text());
      }
      return new Kept(cases, stays);
    }
  }

  /** Does a cell of this member have parts to tell apart? */
  static boolean tellsParts(Config.SequenceSpec spec, DistinctShares.Lists known) {
    if (spec.isMix()) {
      return spec.mix().cases().stream().anyMatch(body -> bodyTellsParts(body, known));
    }
    return spec.isSwitch()
        && new SwitchBranches(spec.switchSpec())
            .all().stream().anyMatch(branch -> bodyTellsParts(branch.body(), known));
  }

  private static boolean bodyTellsParts(Config.Case body, DistinctShares.Lists known) {
    List<Config.CasePart> drawn = body.parts().stream().filter(part -> part.text() == null).toList();
    if (drawn.size() != 1) {
      return drawn.size() > 1;
    }
    Config.Gen gen = drawn.get(0).gen();
    return gen == null
        || DistinctShares.pickDeckOf(gen, "") != null
        || HeldElements.dealsTo(gen, known);
  }

  /** The parts of the cell a row was {@code dealt}; {@code subject} reads a column of that row. */
  static Cell partsOf(
      Config.SequenceSpec spec, List<Dealt> dealt, UnaryOperator<String> subject) {
    Cell cell = new Cell(new ArrayList<>(), new ArrayList<>());
    follow(
        new Config.CasePart(null, null, spec.mix(), spec.switchSpec()), true, dealt.iterator(),
        subject, cell);
    return cell;
  }

  private static void follow(
      Config.CasePart part,
      boolean sole,
      Iterator<Dealt> dealt,
      UnaryOperator<String> subject,
      Cell cell) {
    if (part.text() != null) {
      cell.parts().add(new Part(null, null, part.text(), false));
      return;
    }
    if (part.gen() != null) {
      Dealt made = dealt.next();
      cell.parts().add(new Part(part.gen(), made, made.text(), sole));
      return;
    }
    Config.Case body = null;
    if (part.mix() != null) {
      Integer pick = dealt.next().pick();
      cell.cases().add(pick);
      body = pick == null ? null : part.mix().cases().get(pick);
    } else {
      SwitchBranches branches = new SwitchBranches(part.switchSpec());
      int branch = branches.of(subject.apply(part.switchSpec().on()));
      body = branch == SwitchBranches.NONE ? null : branches.all().get(branch).body();
    }
    if (body == null) {
      return;
    }
    for (Config.CasePart one : body.parts()) {
      follow(one, sole && ListItems.isSolePart(body, one), dealt, subject, cell);
    }
  }
}
