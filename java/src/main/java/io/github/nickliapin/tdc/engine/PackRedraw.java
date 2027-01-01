package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.compute.Compute;
import io.github.nickliapin.tdc.date.DateStep;
import io.github.nickliapin.tdc.engine.StreamModifiers.FinishedColumn;
import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.generators.DateOffset;
import io.github.nickliapin.tdc.generators.NumberGen;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.BodyWalk;
import io.github.nickliapin.tdc.packs.PackBody;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import io.github.nickliapin.tdc.sequence.Composed;
import io.github.nickliapin.tdc.sequence.DistinctRepair;
import io.github.nickliapin.tdc.sequence.DistinctRepair.Firmness;
import java.util.ArrayList;
import java.util.EnumMap;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Consumer;
import java.util.function.Function;
import java.util.function.Predicate;

/**
 * A cell of a generator pack drawn again, with the shares of the pack's body where they were dealt.
 *
 * <p>A pack may keep a share and draw a number beside it: a country of 70/20/10 and then five
 * digits. When a {@code <distinct>} or a {@code <uniq>} finds the text of such a cell taken, other
 * digits are as good and another country is not. So the body is built a second time off the SAME
 * seed: every list, every case and every length comes off the deck that dealt it the first time, and
 * only the generators that are loose on their rows draw off a stream of their own, named for the
 * redraw. The builder of the streaming engines answers a row at a time, so a redraw costs one row in
 * either engine.
 *
 * <p>Two kinds of the body's sequences stand firm. One that decides which rows another stands on —
 * an {@code if=}, the subject of a {@code <switch>}, a {@code parent=} — for a row that moved to
 * another branch would take a card its deck did not give it. And one whose value decides by itself
 * whether it goes missing, for another value may be answered otherwise.
 *
 * <p>The port of the reference's {@code sequence/pack-redraw.ts}.
 */
final class PackRedraw {

  /** Attempts a body with a {@code <valid>} is given before its shares are dealt again too. */
  private static final int VALID_ATTEMPTS = 50;

  private PackRedraw() {}

  /**
   * Which generators of a body are drawn again, and where.
   *
   * @param stream the redraw: a generator drawn again takes a stream of its own with this name in it
   * @param from only generators this loose, or looser, are drawn again
   * @param met told how loose each generator is that a cell was made by
   */
  record DrawnAgain(String stream, Firmness from, Consumer<Firmness> met) {}

  /**
   * The body of a pack that apportions a share over the whole column.
   *
   * @param sequences with the parameters of the caller put in
   * @param guard its {@code <valid>}, or null
   */
  record Body(
      List<Config.SequenceSpec> sequences,
      String output,
      String inject,
      TDCParser.OpenCloseElementContext guard) {}

  /** The body of a pack that keeps a share; null when {@code gen} is no such pack. */
  static Body bodyOf(Config.Gen gen, DistinctShares.Lists known) {
    if (!keepsShare(gen, known)) {
      return null;
    }
    String locale = gen.attr("local", known.config().locale());
    PackBody body = known.packs().load(gen.attr("value", ""), locale).body();
    if (body.single() == null) {
      return new Body(
          PackGenerator.pin(body.sequences(), gen.attrs()).specs(),
          body.output(),
          body.inject(),
          body.validate());
    }
    // A lone `<gen>` is the one-sequence body `value` with one unnamed part, keyed `value#p0` on
    // every engine.
    Config.SequenceSpec value =
        Config.SequenceSpec.composed(
            PackGenerator.SINGLE_NAME, null, List.of(Config.Item.ofGen(body.single())), null,
            false);
    return new Body(
        List.of(value), "${{" + PackGenerator.SINGLE_NAME + "}}", body.inject(), body.validate());
  }

  private static boolean keepsShare(Config.Gen gen, DistinctShares.Lists known) {
    return MemoryEngine.packNeedsWholeColumn(gen, known.packs(), known.config());
  }

  /** Is this a pack whose body is laid out over the column, a share of it on every cell? */
  static boolean laysOutBody(Config.Gen gen, DistinctShares.Lists known) {
    if (!keepsShare(gen, known)) {
      return false;
    }
    // Under `distinct="true"` a cell chooses its values and is dealt none.
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    return repeat == null || !repeat.distinct();
  }

  /** How firmly a cell of such a pack stands. */
  static Firmness firmnessOf(Config.Gen gen, DistinctShares.Lists known) {
    // Where the pack turns values down, a redraw may have to deal the shares again: the last resort.
    Body body = bodyOf(gen, known);
    return body != null && body.guard() != null ? Firmness.DEALT : loosestInBody(gen, known);
  }

  /**
   * How loose the loosest generator is that such a body draws again; {@code DEALT} when there is
   * none, or when the body holds what has no form a row at a time.
   */
  private static Firmness loosestInBody(Config.Gen gen, DistinctShares.Lists known) {
    Body body = laysOutBody(gen, known) ? bodyOf(gen, known) : null;
    if (body == null || !body.sequences().stream().allMatch(spec -> builtByRow(spec, known))) {
      return Firmness.DEALT;
    }
    Set<Config.SequenceSpec> firm = rowDeciders(body.sequences());
    Firmness loosest = Firmness.DEALT;
    for (Config.SequenceSpec spec : body.sequences()) {
      if (firm.contains(spec)) {
        continue;
      }
      for (Config.Gen one : BodyWalk.gensOf(spec)) {
        // A value that decides by itself whether it goes missing stands as it was drawn.
        if (BoundColumns.readsOwnValue(one.attrs().get("missing_when"))) {
          continue;
        }
        // A pack in the body that keeps a share of its own is as loose as what is loose in it.
        loosest =
            loosest.or(laysOutBody(one, known) ? loosestInBody(one, known) : loosenessOf(one, known));
      }
    }
    return loosest;
  }

  /**
   * How loose a generator of a body is; {@code FIXED} for one that the body's own builder looks
   * into.
   */
  static Firmness loosenessOf(Config.Gen gen, DistinctShares.Lists known) {
    if (laysOutBody(gen, known)) {
      return Firmness.FIXED;
    }
    return DateOffset.isOffset(gen) ? offsetLooseness(gen) : DistinctShares.firmnessOf(gen, known);
  }

  /** A date measured from another one draws its distance only when that is a range. */
  static Firmness offsetLooseness(Config.Gen gen) {
    DateStep.OffsetSpec offset = DateStep.parseOffset(gen.attrs().get("plus")).offset();
    return offset != null && offset.lo() != offset.hi() ? Firmness.DRAWN : Firmness.FIXED;
  }

  /** Can the builder of the streaming engines make this sequence? */
  private static boolean builtByRow(Config.SequenceSpec spec, DistinctShares.Lists known) {
    String locale = known.config().locale();
    return !Composed.uniqNeedsColumn(spec)
        && BodyWalk.gensOf(spec).stream()
            .noneMatch(gen -> StreamRefusals.rejectsAndApportions(gen, known.packs(), locale));
  }

  /**
   * The sequences of a body that decide which rows another one stands on, and those they read.
   */
  static Set<Config.SequenceSpec> rowDeciders(List<Config.SequenceSpec> specs) {
    List<String> texts = new ArrayList<>();
    for (Config.SequenceSpec spec : specs) {
      texts.add(spec.parent());
      if (spec.branches() != null) {
        spec.branches().forEach(branch -> texts.add(branch.ifExpr()));
      }
      BodyWalk.switchesOf(spec).forEach(body -> texts.add(body.on()));
      BodyWalk.gensOf(spec).forEach(gen -> texts.add(gen.attrs().get("missing_when")));
    }
    texts.removeIf(text -> text == null);
    return BodyReads.readBy(texts, specs);
  }

  /** Draws a cell of a pack's column again. */
  interface Redraw {

    /**
     * The cell at a place among the cells of the column, drawn on {@code stream}; null when the
     * {@code <valid>} of the pack turned down whatever the shares of the cell allow.
     */
    Config.DrawnText at(int place, String stream);
  }

  /** The redraws of a pack's column; null for one with nothing to hold or nothing to draw. */
  static Redraw redrawsOfBody(Config.Gen gen, String seed, String streamId, PackGenerator.Run run) {
    DistinctShares.Lists known =
        new DistinctShares.Lists(run.packs(), run.config(), run.baseDir());
    Body body = loosestInBody(gen, known) == Firmness.DEALT ? null : bodyOf(gen, known);
    if (body == null) {
      return null;
    }
    PackGenerator.Run inner =
        run.with(
            PackGenerator.bodyConfig(
                run.config(), seed + "|" + streamId, body.inject(), body.sequences()));
    Map<String, BodyCells> cells = new HashMap<>();
    return (place, stream) -> {
      // The builds are shared by the threads of a run, and one cell is made at a time.
      synchronized (cells) {
        if (body.guard() == null) {
          return cells.computeIfAbsent(stream, id -> new BodyCells(body, inner, id)).at(place).cell();
        }
        for (int attempt = 1; attempt <= VALID_ATTEMPTS; attempt++) {
          Made made =
              cells
                  .computeIfAbsent(
                      stream + "|valid|" + attempt, id -> new BodyCells(body, inner, id))
                  .at(place);
          if (Compute.evaluatePredicate(body.guard(), made.engine().fieldsOf(place))) {
            return made.cell();
          }
        }
        return null;
      }
    };
  }

  /** A cell drawn again, and the build of the body it was made from. */
  private record Made(Config.DrawnText cell, StreamEngine engine) {}

  /**
   * One redraw of a body. The loosest generators the cell was made by are drawn again, and the rest
   * stand: where a number is beside a list of names, each name as frequent as the next, the names
   * stay. Which generators a cell is made by is known once it was made, so a cell without a number
   * is made twice.
   *
   * <p>What {@code missing=} left blank goes last of all, as {@code DEALT}: only a cell with nothing
   * else to draw has its blanks filled.
   */
  private static final class BodyCells {

    private final Body body;
    private final PackGenerator.Run run;
    private final String stream;
    /** The column whose date the cell prints, or null. */
    private final String dated;
    private final Map<Firmness, StreamEngine> builds = new EnumMap<>(Firmness.class);
    private Firmness loosest = Firmness.FIXED;
    private int lastPlace = -1;
    private Made last;

    BodyCells(Body body, PackGenerator.Run run, String stream) {
      this.body = body;
      this.run = run;
      this.stream = stream;
      this.dated = Interpolate.soleReference(body.output(), body.inject());
    }

    Made at(int place) {
      if (place != lastPlace) {
        loosest = Firmness.FIXED;
        last = made(Firmness.DRAWN, place);
        Firmness found = loosest;
        if (found != Firmness.DRAWN && found != Firmness.FIXED) {
          last = made(found, place);
        }
        lastPlace = place;
      }
      return last;
    }

    private Made made(Firmness from, int place) {
      StreamEngine engine =
          builds.computeIfAbsent(
              from,
              least ->
                  StreamEngine.ofBody(
                      run,
                      new DrawnAgain(stream, least, met -> loosest = loosest.or(met)),
                      true));
      String value = Interpolate.apply(body.output(), body.inject(), engine.lookup(place));
      Long date = dated == null ? null : engine.instantAt(dated, place);
      return new Made(new Config.DrawnText(value, date), engine);
    }
  }

  /**
   * A column of a body with {@code missing=}, its values drawn again. No cell becomes blank, and one
   * that is stays so while the cell of the pack has anything else to draw.
   *
   * @param was the column as it was drawn first
   * @param redrawn finishes the values drawn again with the modifiers of the generator it is given
   */
  static FinishedColumn blanksLast(
      Config.Gen gen,
      FinishedColumn was,
      DrawnAgain again,
      Function<Config.Gen, FinishedColumn> redrawn) {
    FinishedColumn drawn = redrawn.apply(gen);
    // The blanks of a list belong to its elements, and stay where they were dealt.
    if (Repeat.parse(gen.attrs()) != null) {
      return drawn;
    }
    Predicate<String> missed = DistinctRepair.missingTextOf(List.of(gen));
    FinishedColumn filled =
        redrawn.apply(
            new Config.Gen(gen.type(), NumberGen.withoutMissing(gen.attrs()), gen.held()));
    return StreamModifiers.printing(
        drawn,
        row -> {
          String text = was.column().valueAt(row);
          if (text == null || !missed.test(text)) {
            return drawn;
          }
          // Left blank by a condition, it is blank whatever is drawn.
          if (gen.attrs().containsKey("missing_when")) {
            return was;
          }
          again.met().accept(Firmness.DEALT);
          return again.from().compareTo(Firmness.DEALT) > 0 ? was : filled;
        });
  }
}
