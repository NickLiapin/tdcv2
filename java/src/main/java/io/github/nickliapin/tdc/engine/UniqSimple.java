package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.generators.FileGen;
import io.github.nickliapin.tdc.generators.RegexGen;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Random;
import io.github.nickliapin.tdc.prng.Seekable;
import java.math.BigInteger;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * {@code uniq="true"} on a SIMPLE sequence: every row gets a different value.
 *
 * <p>A compound's uniq rearranges what was already drawn — it can keep the per-value proportions
 * because a tuple has room to vary. A single column has no such room: proportions and uniqueness
 * contradict each other the moment any value's share exceeds one row. So here uniq changes the
 * DRAW itself: values are sampled WITHOUT REPLACEMENT. A weighted pool keeps its meaning —
 * frequent values are more likely to make the cut — but nothing appears twice.
 *
 * <p>Draw budget: exactly one PRNG draw per pick, whatever the pool. The reference is
 * {@code typescript/src/sequence/uniq-simple.ts}; the numbers here must match it byte for byte.
 */
public final class UniqSimple {

  private static final Pattern INT_RANGE =
      Pattern.compile("^S*(-?\\d+)S*\\.\\.S*(-?\\d+)S*$".replace("S", Whitespace.CLASS));

  private UniqSimple() {}

  /**
   * {@code count} pairwise-different values, or a refusal that names both numbers.
   *
   * <p>{@code stream} is the column the values are built for: an {@code advanced_regex} deals its
   * weighted choices row by row from decks keyed by it, exactly as the same column without {@code
   * uniq} would, so its shares are the plain column's. {@code null} deals them from {@code prng}.
   */
  static List<String> build(
      String name,
      Config.Gen gen,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      String locale,
      Path baseDir,
      int regexMaxLength,
      PerRow.Stream stream) {
    if ("number".equals(gen.type())) {
      return uniqueNumbers(name, gen, count, prng);
    }
    if ("regex".equals(gen.type())) {
      return uniqueRegex(name, gen, count, prng, regexMaxLength);
    }
    if ("advanced_regex".equals(gen.type())) {
      return uniqueAdvancedRegex(name, gen, count, prng, regexMaxLength, stream);
    }
    Pool pool = poolOf(name, gen, packs, locale, baseDir);
    if (pool.values.size() < count) {
      throw new IllegalStateException(
          "uniq: sequence \"" + name + "\" cannot produce " + count
              + " unique values — its source holds only " + pool.values.size()
              + " distinct values. Add more values, or lower the count.");
    }
    return sampleWithoutReplacement(pool, count, prng);
  }

  /** One draw per pick: a point in the remaining total weight, walked in pool order. */
  private static List<String> sampleWithoutReplacement(Pool pool, int count, Prng.Sfc32 prng) {
    double[] weights = pool.weights;
    double total = 0.0;
    for (double w : weights) {
      total += w;
    }
    boolean[] taken = new boolean[weights.length];
    List<String> out = new ArrayList<>(count);
    for (int k = 0; k < count; k++) {
      double target = prng.next() * total;
      double acc = 0.0;
      int picked = -1;
      for (int i = 0; i < weights.length; i++) {
        if (taken[i]) {
          continue;
        }
        acc += weights[i];
        if (target < acc) {
          picked = i;
          break;
        }
      }
      // Floating summation can leave the target a hair past the last value's edge; the last
      // remaining value is the only honest answer then.
      if (picked < 0) {
        for (int i = weights.length - 1; i >= 0; i--) {
          if (!taken[i]) {
            picked = i;
            break;
          }
        }
      }
      if (picked < 0) {
        break;
      }
      taken[picked] = true;
      total -= weights[picked];
      out.add(pool.values.get(picked));
    }
    return out;
  }

  /** Unique integers from a plain {@code a..b} range: draw normally, redraw on a repeat. */
  private static List<String> uniqueNumbers(
      String name, Config.Gen gen, int count, Prng.Sfc32 prng) {
    long[] bounds = plainIntRange(gen);
    if (bounds == null) {
      throw new IllegalStateException(
          "uniq: sequence \"" + name + "\" — " + unsupportedReason(gen));
    }
    long lo = bounds[0];
    long hi = bounds[1];
    BigInteger size = BigInteger.valueOf(hi).subtract(BigInteger.valueOf(lo)).add(BigInteger.ONE);
    if (size.compareTo(BigInteger.valueOf(count)) < 0) {
      throw new IllegalStateException(
          "uniq: sequence \"" + name + "\" cannot produce " + count
              + " unique values — the range " + lo + ".." + hi + " holds only " + size
              + " integers. Widen the range, or lower the count.");
    }
    Set<Long> seen = new HashSet<>();
    List<String> out = new ArrayList<>(count);
    while (out.size() < count) {
      long n = lo + Random.offset(prng, size).longValue();
      if (!seen.add(n)) {
        continue;
      }
      out.add(String.valueOf(n));
    }
    return out;
  }

  /**
   * Unique strings from a {@code type="regex"} pattern: redraw on a repeat, as the range above does.
   *
   * <p>What uniqueness needs from a source is its size, so a count it cannot meet is refused
   * before drawing — and a finite pattern knows its size ({@link RegexGen#spaceSize}). Each value
   * is one walk of the pattern from the unique stream, a repeat costs one more walk, and a run of
   * repeats longer than {@link #stallLimit} is refused rather than looped on.
   */
  private static List<String> uniqueRegex(
      String name, Config.Gen gen, int count, Prng.Sfc32 prng, int regexMaxLength) {
    String pattern = gen.attrs().getOrDefault("value", "");
    long space = RegexGen.spaceSize(pattern, RegexGen.limitOf(gen.attrs(), regexMaxLength));
    if (space < count) {
      throw new IllegalStateException(
          "uniq: sequence \"" + name + "\" cannot produce " + count
              + " unique values — the pattern \"" + pattern + "\" makes at most " + space
              + " different strings. Widen the pattern, or lower the count.");
    }
    java.util.function.Function<Prng.Sfc32, String> draw =
        RegexGen.drawer(gen.attrs(), regexMaxLength);
    Set<String> seen = new HashSet<>();
    List<String> out = new ArrayList<>(count);
    long repeats = 0;
    while (out.size() < count) {
      String value = draw.apply(prng);
      if (!seen.add(value)) {
        repeats += 1;
        if (repeats > stallLimit(space, out.size())) {
          throw new IllegalStateException(
              "uniq: sequence \"" + name + "\" — after " + out.size()
                  + " unique values the pattern \"" + pattern
                  + "\" produced only ones already drawn, " + repeats + " in a row. Its space"
                  + " of at most " + space + " strings is nearly used up, or fewer of them differ"
                  + " than its shape suggests. Widen the pattern, or lower the count.");
        }
        continue;
      }
      repeats = 0;
      out.add(value);
    }
    return out;
  }

  /**
   * Unique strings from an {@code advanced_regex} pattern, with every weighted share kept exact.
   *
   * <p>The column is dealt as it would be without {@code uniq}; a value that repeats is redrawn
   * along the branches its row was dealt. Three refusals, in the order a reader meets them: the
   * whole pattern too small, one share too small (named by its percentage, before any redraw,
   * wherever the shares can be counted apart), and a run of repeats too long. See the TypeScript
   * reference, {@code uniqueAdvancedRegexValues}, for the why.
   */
  private static List<String> uniqueAdvancedRegex(
      String name,
      Config.Gen gen,
      int count,
      Prng.Sfc32 prng,
      int regexMaxLength,
      PerRow.Stream stream) {
    String pattern = gen.attrs().getOrDefault("value", "");
    boolean keyed = stream != null && !(stream.oneRow() && count == 1);
    AdvancedRegexGen.Planned column =
        AdvancedRegexGen.plan(
            gen.attrs(),
            count,
            regexMaxLength,
            prng,
            keyed ? stream.seed() : null,
            keyed ? stream.id() : null,
            keyed ? i -> Seekable.generator(stream.seed(), stream.id(), stream.rowAt(i)) : null);
    if (column.totalSpace < count) {
      throw new IllegalStateException(
          "uniq: sequence \"" + name + "\" cannot produce " + count
              + " unique values — the pattern \"" + pattern + "\" makes at most "
              + column.totalSpace + " different strings. Widen the pattern, or lower the count.");
    }

    Map<String, Integer> rowsIn = new java.util.LinkedHashMap<>();
    for (String key : column.pathKeys) {
      rowsIn.merge(key, 1, Integer::sum);
    }
    for (Map.Entry<String, Integer> share : rowsIn.entrySet()) {
      Long space = column.pathSpace(share.getKey());
      String path = column.describePath(share.getKey());
      if (space != null && !path.isEmpty() && space < share.getValue()) {
        throw new IllegalStateException(
            "uniq: sequence \"" + name + "\" — the " + path + " share of the pattern \""
                + pattern + "\" is " + share.getValue() + " rows, and it can make at most "
                + space + " different strings. Give that branch a smaller share, widen it, or "
                + "lower the count.");
      }
    }

    List<String> values = new ArrayList<>(column.values);
    Set<String> seen = new HashSet<>();
    Map<String, Long> takenIn = new HashMap<>();
    List<Integer> redo = new ArrayList<>();
    for (int row = 0; row < values.size(); row++) {
      if (!seen.add(values.get(row))) {
        redo.add(row);
        continue;
      }
      takenIn.merge(column.pathKeys.get(row), 1L, Long::sum);
    }

    for (int row : redo) {
      String key = column.pathKeys.get(row);
      Long pathSpace = column.pathSpace(key);
      long space = pathSpace != null ? pathSpace : column.totalSpace;
      String path = column.describePath(key);
      long repeats = 0;
      while (true) {
        String candidate = column.redraw(row, prng);
        if (candidate != null && seen.add(candidate)) {
          values.set(row, candidate);
          takenIn.merge(key, 1L, Long::sum);
          break;
        }
        repeats += 1;
        if (repeats > stallLimit(space, takenIn.getOrDefault(key, 0L))) {
          String whose = path.isEmpty() ? "the pattern" : "the " + path + " share of the pattern";
          throw new IllegalStateException(
              "uniq: sequence \"" + name + "\" — after " + seen.size() + " unique values "
                  + whose + " \"" + pattern + "\" produced only ones already drawn, " + repeats
                  + " in a row. Its space of at most " + space + " strings is nearly used up,"
                  + " or fewer of them differ than its shape suggests. Widen the pattern, or"
                  + " lower the count.");
        }
      }
    }
    return values;
  }

  /**
   * Repeats in a row tolerated: at least 100 000, and twenty times the wait for a fresh value.
   * Integer ceiling division, so five languages stop on the same draw.
   */
  static long stallLimit(long space, long produced) {
    long remaining = Math.max(1, space - produced);
    long wait = (space + remaining - 1) / remaining;
    return Math.max(100_000L, 20 * wait);
  }

  /**
   * Why this gen cannot take the without-replacement path, or {@code null} when it can.
   *
   * <p>The validator asks this before the run and the run refuses on the same answer, so {@code
   * check} and a run cannot disagree about which draws can be unique. A template is judged later,
   * by its pack: whether the address names a list is a question for the registry.
   */
  public static String unsupported(Config.Gen gen) {
    boolean supported =
        switch (gen.type()) {
          case "increment", "decrement", "regex", "advanced_regex", "template" -> true;
          case "number" -> plainIntRange(gen) != null;
          case "text" -> Whitespace.trim(gen.attr("percent", "")).isEmpty();
          case "file" -> Whitespace.trim(gen.attr("row", "")).isEmpty();
          default -> false;
        };
    return supported ? null : unsupportedReason(gen);
  }

  /** A builtin template that computes a date rather than listing values. */
  public static boolean isGeneratorTemplate(String path) {
    return "person.b_day".equals(path) || "date.range".equals(path);
  }

  /** Why this gen cannot take the without-replacement path, for the refusal. */
  static String unsupportedReason(Config.Gen gen) {
    if ("number".equals(gen.type())) {
      return "its values are not a plain integer range — uniq supports value=\"a..b\" "
          + "without decimals=, distribution=, include=, exclude= or first_zero=";
    }
    return "its values cannot be enumerated (type=\"" + gen.type() + "\") — uniq on a simple "
        + "sequence supports text lists, template packs, file columns, plain integer ranges, "
        + "regex and advanced_regex patterns";
  }

  private static long[] plainIntRange(Config.Gen gen) {
    for (String blocked :
        new String[] {"distribution", "decimals", "include", "exclude", "first_zero"}) {
      if (!Whitespace.trim(gen.attr(blocked, "")).isEmpty()) {
        return null;
      }
    }
    Matcher m = INT_RANGE.matcher(gen.attr("value", ""));
    if (!m.matches()) {
      return null;
    }
    try {
      long lo = Long.parseLong(m.group(1));
      long hi = Long.parseLong(m.group(2));
      return lo <= hi ? new long[] {lo, hi} : null;
    } catch (NumberFormatException e) {
      return null; // outside 64 bits: the validator's to report
    }
  }

  /** The distinct values a gen can produce, with weights; duplicate strings merge. */
  private static Pool poolOf(
      String name, Config.Gen gen, DataPacks packs, String locale, Path baseDir) {
    switch (gen.type()) {
      case "text" -> {
        if (Whitespace.trim(gen.attr("percent", "")).isEmpty()) {
          return mergeDuplicates(MemoryEngine.splitText(gen.attr("value", "")), null);
        }
      }
      case "template" -> {
        String path = gen.attr("value", "");
        if (isGeneratorTemplate(path)) {
          throw notAList(name, path);
        }
        // `local=` on the <gen> picks the pack here too -- a unique draw over a German
        // surname list must enumerate the German file, not the English one.
        String local = gen.attrs().get("local");
        DataPacks.Entry entry =
            packs.load(path, local == null || Whitespace.trim(local).isEmpty() ? locale : local);
        if (entry.isGenerator() || entry.values().isEmpty()) {
          throw notAList(name, path);
        }
        double[] weights = entry.weighted() ? entry.percents() : null;
        return mergeDuplicates(entry.values(), weights);
      }
      case "file" -> {
        if (Whitespace.trim(gen.attr("row", "")).isEmpty()) {
          FileGen.Weighted weighted = FileGen.loadWeighted(gen.attrs(), baseDir, packs.dataRoots());
          if (weighted != null) {
            return mergeDuplicates(weighted.values(), weighted.percents());
          }
          return mergeDuplicates(FileGen.load(gen.attrs(), baseDir, packs.dataRoots()), null);
        }
      }
      default -> {
        // Falls through to the refusal below.
      }
    }
    throw new IllegalStateException(
        "uniq: sequence \"" + name + "\" — " + unsupportedReason(gen));
  }

  private static IllegalStateException notAList(String name, String path) {
    return new IllegalStateException(
        "uniq: sequence \"" + name + "\" — template \"" + path + "\" does not resolve to a "
            + "value list, so its values cannot be enumerated for a unique draw");
  }

  /** Merge duplicate strings, summing weights (missing weights count as 1). */
  private static Pool mergeDuplicates(List<String> values, double[] weights) {
    Map<String, Integer> index = new HashMap<>();
    List<String> outValues = new ArrayList<>();
    List<Double> outWeights = new ArrayList<>();
    for (int i = 0; i < values.size(); i++) {
      String value = values.get(i);
      double weight = weights == null ? 1.0 : weights[i];
      Integer at = index.get(value);
      if (at == null) {
        index.put(value, outValues.size());
        outValues.add(value);
        outWeights.add(weight);
      } else {
        outWeights.set(at, outWeights.get(at) + weight);
      }
    }
    double[] flat = new double[outWeights.size()];
    for (int i = 0; i < flat.length; i++) {
      flat[i] = outWeights.get(i);
    }
    return new Pool(outValues, flat);
  }

  private record Pool(List<String> values, double[] weights) {}
}
