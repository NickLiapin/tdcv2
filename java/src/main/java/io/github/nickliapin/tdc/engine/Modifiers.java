package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.expr.Evaluate;
import io.github.nickliapin.tdc.format.Transforms;
import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.generators.DateOffset;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.sequence.DistinctRepair;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.function.LongPredicate;
import java.util.function.Supplier;
import java.util.function.UnaryOperator;

/**
 * What happens to a value after it is drawn: {@code anomaly=} spikes it, {@code missing=} blanks
 * it, {@code mask=} and {@code case=} spell it.
 *
 * <p>The two shares are exact, as every share of the language is. Which values are spiked and which
 * are blanked is dealt from decks ({@code #anom} and {@code #miss} of the column's stream), read at
 * the number of the value in its column: the row's number in its group, or the element's among the
 * elements of a list column. {@code missing_when=} picks the values that may go missing, and those
 * are numbered on their own, in the order of the file, so the share is a share of them.
 *
 * <p>One file for every engine. The in-memory one finishes a column it holds ({@link
 * #finishValues}), the streaming ones a row at a time ({@link StreamModifiers}), and both ask the
 * same decks. The port of the reference's {@code sequence/modifiers.ts}.
 *
 * @param anomaly null without {@code anomaly=}
 * @param missing null without a {@code missing=} above zero
 * @param format {@code mask=} and then {@code case=}; null without either
 */
record Modifiers(
    Imperfections.Anomaly anomaly, Imperfections.Missing missing, UnaryOperator<String> format) {

  /** What a generator without any of them does: nothing. */
  static final Modifiers NONE = new Modifiers(null, null, null);

  /** The modifiers of a generator; null when it prints what it drew. */
  static Modifiers of(Config.Gen gen) {
    Map<String, String> attrs = gen.attrs();
    Imperfections.Anomaly anomaly = Imperfections.parseAnomaly(attrs);
    Imperfections.Missing missing = Imperfections.parseMissing(attrs);
    if (missing != null && missing.probability() <= 0) {
      missing = null;
    }
    String mask = attrs.get("mask");
    String caseName = attrs.get("case");
    boolean spelled = mask != null || (caseName != null && Transforms.isCaseTransform(caseName));
    if (anomaly == null && missing == null && !spelled) {
      return null;
    }
    return new Modifiers(
        anomaly, missing, spelled ? text -> Transforms.formatCell(mask, caseName, text) : null);
  }

  /** Does this generator deal a spike or a blank, so that a redraw has one to keep? */
  static boolean dealsFates(Config.Gen gen) {
    Modifiers own = of(gen);
    return own != null
        && (own.missing != null || (own.anomaly != null && own.anomaly.probability() > 0));
  }

  /** Does it change any value, and not only the spelling? */
  boolean deals() {
    return anomaly != null || missing != null;
  }

  /** The companion column {@code anomaly_flag=} names, when there is an {@code anomaly=} to label. */
  static String flagNameOf(Config.Gen gen) {
    String name = Whitespace.trim(gen.attr("anomaly_flag", ""));
    return name.isEmpty() || Imperfections.parseAnomaly(gen.attrs()) == null ? null : name;
  }

  /** Which values of a column are spiked and which are blanked, by their numbers. */
  record FateDecks(LongPredicate spiked, LongPredicate blank) {

    Config.Fate fate(long number) {
      return new Config.Fate(spiked.test(number), blank.test(number));
    }
  }

  /**
   * The decks of a column. {@code keyOf} is asked only when there is a share to deal: a build
   * without a key pays a draw for one.
   */
  FateDecks fateDecks(Supplier<PerRow.Draws> keyOf) {
    return new FateDecks(
        deal(anomaly == null ? 0 : anomaly.probability(), "#anom", keyOf),
        deal(missing == null ? 0 : missing.probability(), "#miss", keyOf));
  }

  private static LongPredicate deal(double p, String purpose, Supplier<PerRow.Draws> keyOf) {
    if (p <= 0) {
      return number -> false;
    }
    if (p >= 1) {
      return number -> true;
    }
    PerRow.Draws key = keyOf.get();
    Deck deck =
        Deck.of(
            Deck.decimalWeights(new double[] {p, 1 - p}),
            Permute.key(key.seed(), key.id() + purpose));
    return number -> deck.categoryAt(number) == 0;
  }

  /**
   * The value as the spike left it. A spike multiplies a number, and leaves any other text alone.
   */
  String afterSpike(String raw, boolean spiked) {
    return anomaly == null || !spiked ? raw : Imperfections.spike(raw, anomaly.factor());
  }

  /** What is printed of a value that was dealt {@code fate}. */
  String printed(String raw, Config.Fate fate) {
    String text =
        missing != null && fate.blank() ? missing.token() : afterSpike(raw, fate.spiked());
    return format == null ? text : format.apply(text);
  }

  /**
   * What {@code anomaly_flag=} says of a value: that the spike changed it, and that it is there to
   * be seen. A selected text, or a zero, stays what it was, and a label beside it would teach a
   * detector an outlier that is not one.
   */
  boolean isOutlier(String raw, Config.Fate fate) {
    return fate.spiked() && !fate.blank() && !afterSpike(raw, true).equals(raw);
  }

  /** Draws element {@code k} of a list again, on the sub-stream {@code suffix} names. */
  interface Again {
    String at(int k, String suffix);
  }

  /**
   * A list as it was drawn.
   *
   * @param again draws an element again, for {@code distinct="true"} over a generator that has no
   *     list to pick from; or null
   */
  record RawList(List<String> raws, Again again) {

    static final RawList EMPTY = new RawList(List.of());

    RawList(List<String> raws) {
      this(raws, null);
    }
  }

  /** The elements of a list as they are printed, and whether each is an outlier. */
  record FinishedList(List<String> texts, boolean[] outliers) {

    /**
     * A parallel list of true/false, never a running total — accumulating it would mean nothing —
     * so it joins with the separator alone.
     */
    String labels(String separator) {
      StringBuilder out = new StringBuilder();
      for (int k = 0; k < outliers.length; k++) {
        out.append(k == 0 ? "" : separator).append(outliers[k]);
      }
      return out.toString();
    }
  }

  /** An element drawn again. */
  private record Redrawn(String raw, String value) implements DistinctRepair.HasValue {}

  /**
   * A list whose first element is number {@code start} of its column. Under {@code distinct="true"}
   * it is the finished texts that differ; a blank is not a value and may repeat.
   */
  FinishedList finishList(
      Config.Gen gen, Repeat.Spec spec, RawList drawn, FateDecks decks, long start) {
    int size = drawn.raws().size();
    List<String> texts = new ArrayList<>(size);
    boolean[] outliers = new boolean[size];
    int values = 0;
    for (int k = 0; k < size; k++) {
      String raw = drawn.raws().get(k);
      Config.Fate held = gen.held() == null ? null : gen.held().get(k).fate();
      Config.Fate fate = held == null ? decks.fate(start + k) : held;
      String text = printed(raw, fate);
      if (spec.distinct() && drawn.again() != null && !fate.blank() && texts.contains(text)) {
        int at = k;
        Redrawn fresh =
            Repeat.freshElement(
                texts,
                values,
                gen,
                suffix -> {
                  String one = drawn.again().at(at, suffix);
                  return new Redrawn(one, printed(one, fate));
                });
        raw = fresh.raw();
        text = fresh.value();
      }
      if (!fate.blank()) {
        values++;
      }
      texts.add(text);
      outliers[k] = isOutlier(raw, fate);
    }
    return new FinishedList(texts, outliers);
  }

  /**
   * A column of single values, finished. A value left blank has no date and is no outlier.
   *
   * @param stream the column the build belongs to, or null
   * @param flags receives the label of each value; or null
   * @param instants the date behind each value, one for one; or null
   */
  List<String> finishValues(
      Config.Gen gen,
      List<String> raws,
      PerRow.Stream stream,
      MemoryEngine.Siblings siblings,
      Supplier<PerRow.Draws> keyOf,
      String[] flags,
      List<Long> instants) {
    List<String> out = new ArrayList<>(raws.size());
    if (!deals()) {
      for (String raw : raws) {
        out.add(format.apply(raw));
      }
      return out;
    }
    // A cell drawn again keeps what it was dealt.
    Config.Fate held =
        gen.held() == null || gen.held().isEmpty() ? null : gen.held().get(0).fate();
    FateDecks decks =
        held == null
            ? fateDecks(keyOf)
            : new FateDecks(number -> held.spiked(), number -> false);
    String when = missing == null ? null : missing.when();
    List<Boolean> noted =
        BoundColumns.readsOwnValue(when) && stream != null ? stream.noteEligible() : null;
    long number = 0;
    for (int i = 0; i < raws.size(); i++) {
      String raw = raws.get(i);
      boolean spiked = decks.spiked().test(i);
      boolean may =
          when == null
              || missingRowEligible(
                  when, siblings, stream == null ? i : stream.rowAt(i), afterSpike(raw, spiked));
      if (noted != null) {
        noted.add(may);
      }
      boolean blank = may && decks.blank().test(number);
      if (may) {
        number++;
      }
      // A value the condition answers otherwise about would change the share among those it picks.
      if (held != null && held.eligible() != null) {
        blank = may != held.eligible();
      }
      Config.Fate fate = new Config.Fate(spiked, blank);
      if (blank && instants != null && i < instants.size() && instants.get(i) != null) {
        instants.set(i, DateOffset.NO_DATE);
      }
      if (flags != null) {
        flags[i] = String.valueOf(isOutlier(raw, fate));
      }
      out.add(printed(raw, fate));
    }
    return out;
  }

  /**
   * Is this row eligible to go missing? {@code true} for every row when there is no condition.
   *
   * <p>The scope is deliberately the one {@code if=} gets, plus a single reserved name. {@code
   * _value} is what this generator produced for the row, which is what MNAR means: the chance of a
   * hole depends on what the hole would hide. Everything else resolves through the sibling reader —
   * the in-memory engine's finished columns, the streaming engine's lazy registry — so a condition
   * reaches another column exactly as far as the rest of the language does and no further.
   */
  static boolean missingRowEligible(
      String when, MemoryEngine.Siblings siblings, int row, String value) {
    if (when == null) {
      return true;
    }
    return Evaluate.asCondition(
        when,
        new Evaluate.Scope() {
          @Override
          public boolean has(String name) {
            return Imperfections.MISSING_VALUE_NAME.equals(name)
                || (siblings != null && siblings.has().test(name));
          }

          @Override
          public String value(String name) {
            if (Imperfections.MISSING_VALUE_NAME.equals(name)) {
              return value;
            }
            String found = siblings == null ? null : siblings.at().apply(name, row);
            return found == null ? "" : found;
          }

          @Override
          public List<String> list(String name) {
            return siblings == null || Imperfections.MISSING_VALUE_NAME.equals(name)
                ? null
                : siblings.items().apply(name, row);
          }
        });
  }
}
