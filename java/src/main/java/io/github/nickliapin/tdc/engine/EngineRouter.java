package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.sequence.Composed;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import java.util.function.Predicate;

/**
 * Which engine runs a config.
 *
 * <p>A config does not name an engine — it states a constraint, and the router picks the fastest
 * engine that can honour it. {@code mode="memory"} means the whole run may be held at once;
 * {@code mode="disk"} means it may not, and the choice between the two streaming engines follows
 * from what the config actually asks for. Naming an engine outright with {@code engine="1|2|3"}
 * is available and skips all of this, which is what makes it useful for a benchmark and a poor
 * default for everything else.
 *
 * <p>The interesting decisions are the ones that route a disk-mode config back to memory. Each
 * marks something whose answer depends on the whole column — an interpolated pack address, an
 * exact share declared inside a pack, a weighted draw of a linked row. Answered a row at a time
 * they do not fail; they quietly produce data that is wrong in a way nobody notices, which is
 * the worst outcome available and the reason these checks exist.
 */
public final class EngineRouter {

  private EngineRouter() {}

  /**
   * The engine a run uses, and why — what {@code check} prints. {@code downgraded} is true when
   * engine 3 was asked for and engine 1 runs the config instead.
   */
  public record Choice(int engine, String why, boolean downgraded) {

    Choice(int engine, String why) {
      this(engine, why, false);
    }

    /** One line for {@code check}: the engine, its name, and the reason. */
    public String describe() {
      String named = "engine " + engine + " (" + label(engine) + ")";
      return downgraded ? "runs on " + named + ", not engine 3: " + why : "runs on " + named + ": " + why;
    }
  }

  /** Whether {@code <env>} names an engine, by number or by {@code mode="stream"}. */
  public static boolean forced(Config config) {
    return trimToNull(config.engine()) != null || "stream".equals(trimToNull(config.mode()));
  }

  /** How each engine is named next to its number. */
  public static String label(int engine) {
    return switch (engine) {
      case 1 -> "in memory";
      case 2 -> "streaming";
      default -> "exact, on disk";
    };
  }

  /** The engine a config runs on: 1 in memory, 2 streaming, 3 exact on disk. */
  public static int resolve(Config config, DataPacks packs) {
    return explain(config, packs).engine();
  }

  /**
   * The engine a config runs on, and the reason in words.
   *
   * <p>Engine 3 asked for by name runs a config the disk route sends to engine 1 on engine 1, and
   * says so. It always did that, silently, at the last moment — the lazy build refused and the
   * in-memory engine took over — which left nothing for {@code check} to report and, past the row
   * count where a run splits itself into threads, handed each worker a refusal it could not take
   * over from: this implementation exited 1 there. Deciding it here, before the run, is the same
   * answer every implementation gives.
   */
  public static Choice explain(Config config, DataPacks packs) {
    String forced = trimToNull(config.engine());
    // engine= wins over mode= — except when the two contradict each other.
    //
    // mode="sequential" is not a preference about speed, it is a promise that row N is computed
    // after row N-1, which only engine 1 keeps. Letting engine="2" quietly override it produced
    // the worst possible message: the run failing with "add mode=sequential" against a config
    // that already said it. Naming both attributes is the whole fix.
    if ("sequential".equals(trimToNull(config.mode())) && forced != null && !"1".equals(forced)) {
      throw new IllegalArgumentException(
          "engine=\""
              + forced
              + "\" contradicts mode=\"sequential\": rows must be computed in order, and only "
              + "engine 1 does that. Drop one of the two.");
    }
    if (forced != null) {
      if (!"1".equals(forced) && !"2".equals(forced) && !"3".equals(forced)) {
        throw new IllegalArgumentException(
            "invalid engine \""
                + forced
                + "\" — expected \"1\" (in-memory), \"2\" (streaming), or \"3\" (exact-on-disk)");
      }
      if ("3".equals(forced)) {
        Choice disk = diskRoute(config, packs);
        if (disk.engine() == 1) {
          return new Choice(1, disk.why(), true);
        }
      }
      return new Choice(Integer.parseInt(forced), "engine=\"" + forced + "\" on <env>");
    }
    String mode = trimToNull(config.mode());
    if ("memory".equals(mode)) {
      return new Choice(1, "mode=\"memory\" on <env>");
    }
    // "stream" is the old name for asking for Engine 2 outright, from before mode described the
    // constraint rather than the engine. Kept working; the router is not consulted.
    if ("stream".equals(mode)) {
      return new Choice(2, "mode=\"stream\" on <env>");
    }
    // "sequential" computes rows strictly in order, which is what prev() needs and what the
    // streaming engines cannot promise: engine 2 resolves ANY row in O(1) without touching the
    // one before it, and that is its whole design. So the mode forces engine 1, which
    // materialises in order. The cost is engine 1's — the run is held in memory — and it is
    // paid only by a config that asked for it.
    if ("sequential".equals(mode)) {
      return new Choice(1, "mode=\"sequential\" on <env>");
    }
    if (mode != null && !"disk".equals(mode)) {
      throw new IllegalArgumentException(
          "invalid mode \"" + mode + "\" — expected \"memory\", \"disk\" or \"sequential\"");
    }
    return diskRoute(config, packs);
  }

  /** {@code mode="disk"}, the default: the fastest engine the config allows, and why. */
  private static Choice diskRoute(Config config, DataPacks packs) {
    // No mode at all means disk: a config says how big its run is, not how to hold it, and the
    // engine that can stream is the right default for a generator whose whole point is volume.

    // A compound FIELD whose template address names a field. A whole column of that shape
    // streams — each row resolves its own address and draws keyed by the row — but a field of a
    // compound is built with its record, on the in-memory engine's path.
    String dynamic = dynamicTemplateOwner(config);
    if (dynamic != null) {
      return new Choice(1, "\"" + dynamic + "\" picks its pack per row");
    }
    // weight= with row= draws a linked record to an exact quota, which needs the global total.
    String weightedRow = genAnywhere(config, EngineRouter::linksWeightedRow);
    if (weightedRow != null) {
      return new Choice(
          1, "\"" + weightedRow + "\" draws a weighted row of a file (weight= with row=)");
    }
    // A pack generator that declares its own shares used to be routed here, and for a real
    // reason: resolved a row at a time the quota was computed over a single row and every row went
    // to the largest share. The streaming builder plans such a body over the COLUMN now, so the
    // reason is gone — and keeping the rule after the refusal went was worse than nothing, because
    // the config still landed on the engine that holds the whole table. Measured on a 5,000,000-row
    // `hu.person.male.fullName` column: the in-memory engine wanted 2 GB and died under a 512 MB
    // cap, while the streaming path finished the same run inside 512 MB.
    //
    // One shape still belongs here: a body that has such a share AND carries its own `<valid>`. It
    // used to be left to the streaming builder's refusal, which came at the first row, after every
    // fallback had been passed: the run stopped on a config the in-memory engine renders.
    String rejecting = genAnywhere(config, gen -> rejectsAndApportions(gen, config, packs));
    if (rejecting != null) {
      return new Choice(
          1, "\"" + rejecting + "\" uses a pack that keeps a share and rejects values (<valid>)");
    }
    // uniq on a simple sequence draws WITHOUT REPLACEMENT — the pool and the
    // taken-set span the whole column, which only the in-memory engine holds.
    String uniq = memoryUniq(config);
    if (uniq != null) {
      return new Choice(1, uniq);
    }
    String pooled = pooledUniqGroup(config);
    if (pooled != null) {
      return new Choice(1, pooled);
    }
    // A `type="http"` column streams: the session fetches it batch by batch as the rows are
    // written, so it stays out of this list — the column is never held whole.
    // A column derived from other rows — a running total, a statistic — is refused by name by
    // the streaming builder. Deciding it here keeps that refusal from reaching a parallel worker,
    // which has nothing to fall back to. A date offset reads only its own row, and streams.
    String running = genOwner(config, gen -> "running".equals(gen.type()));
    if (running != null) {
      return new Choice(1, "\"" + running + "\" adds up the rows before it");
    }
    String stat = genOwner(config, gen -> "stat".equals(gen.type()));
    if (stat != null) {
      return new Choice(1, "\"" + stat + "\" is computed over every row");
    }
    // A weighted choice inside an advanced_regex is a quota over the rows that REACH it, and which
    // rows those are is known only as the pattern is walked. No engine builds that a row at a
    // time. It used to be routed to engine 3, whose lazy build refused it and handed the run to the
    // in-memory engine every time: `check` named an engine that never ran, and under --jobs the
    // refusal reached workers that had nowhere to fall back to (#67).
    String weightedChoice = genAnywhere(config, EngineRouter::hasWeightedChoice);
    if (weightedChoice != null) {
      return new Choice(1, "\"" + weightedChoice + "\" has a weighted choice in advanced_regex");
    }
    String exact = exactReason(config);
    return exact != null
        ? new Choice(3, exact)
        : new Choice(2, "every column can be built one row at a time");
  }

  /**
   * Whether disk mode needs the exact engine rather than the streaming one.
   *
   * <p>It does for one thing the streaming engine cannot answer a row at a time, which is any
   * uniqueness but a counter's. Everything else — exact percentages, switch, distinct,
   * parent-child — streams. A weighted choice inside a pattern is not here: engine 3 cannot build
   * it lazily either, so the disk route sends it to engine 1 before this is asked.
   */
  public static boolean needsExact(Config config) {
    return exactReason(config) != null;
  }

  /** Why disk mode needs the exact engine, in words; null when it does not. */
  private static String exactReason(Config config) {
    for (Config.SequenceSpec spec : config.sequences()) {
      if (Composed.uniqNeedsColumn(spec)) {
        return "uniq=\"true\" on \"" + spec.name() + "\"";
      }
    }
    // A group REARRANGES the columns it covers — every column keeps its multiset, so every
    // declared share survives — and that cannot be decided a row at a time. The streaming engine
    // could only offer a different answer, and two answers from one seed is the thing this whole
    // design exists to prevent.
    if (!config.envUniqGroups().isEmpty()) {
      List<String> names = new ArrayList<>();
      for (String name : config.envUniqGroups().get(0)) {
        names.add("\"" + name + "\"");
      }
      return "a <uniq> group over " + String.join(", ", names);
    }
    return null;
  }

  /** A weighted choice in an advanced_regex. */
  private static boolean hasWeightedChoice(Config.Gen gen) {
    return "advanced_regex".equals(gen.type())
        && AdvancedRegexGen.hasWeightedChoice(gen.attr("value", ""));
  }

  /** A {@code <gen type="file">} that combines {@code weight=} and {@code row=}. */
  private static boolean linksWeightedRow(Config.Gen gen) {
    return "file".equals(gen.type())
        && trimToNull(gen.attrs().get("weight")) != null
        && trimToNull(gen.attrs().get("row")) != null;
  }

  /**
   * A pack whose body both rejects values with a {@code <valid>} of its own and has a share to
   * keep. The share is planned over the whole column and a rejected row is drawn again after it,
   * and that order has no form a row at a time.
   */
  private static boolean rejectsAndApportions(Config.Gen gen, Config config, DataPacks packs) {
    if (!"template".equals(gen.type()) || packs == null) {
      return false;
    }
    String path = gen.attr("value", "");
    if (path.isEmpty() || isDynamic(path)) {
      return false;
    }
    String locale = gen.attr("local", config.locale());
    if (!packs.exists(path, locale) || !packs.needsWholeColumn(path, locale)) {
      return false;
    }
    String source = packs.load(path, locale).generator();
    // A body of one bare <gen> has nowhere to write a <valid>.
    return (source.contains("<sequence") || source.contains("<data"))
        && ConfigBuilder.parsePackBody(source).validate() != null;
  }

  /**
   * Any {@code uniq="true"} the exact engine cannot lay out, in words.
   *
   * <p>A single drawn value — alone or with literals glued to it — is taken from a pool without
   * replacement, and the pool and the taken-set span the whole column. A compound is laid out on
   * disk from its lists of values, so a field that is not a {@code text} list and a compound under
   * a {@code parent=} have nothing to lay out from. Both used to be named for the exact engine,
   * whose build refused them and handed the run to this one in silence — and past the row count
   * where a run splits itself into threads there was nothing to hand it to.
   */
  private static String memoryUniq(Config config) {
    for (Config.SequenceSpec spec : config.sequences()) {
      if (!Composed.uniqNeedsColumn(spec)) {
        continue;
      }
      String uniq = "uniq=\"true\" on \"" + spec.name() + "\"";
      List<Config.Field> fields = Composed.uniqFields(spec);
      if (fields.isEmpty()) {
        return uniq;
      }
      if (spec.parent() != null) {
        return uniq + ", which has a parent=";
      }
      for (Config.Field field : fields) {
        if (!"text".equals(field.gen().type())) {
          return uniq + ", whose field \"" + field.name() + "\" is not a text list";
        }
      }
    }
    return null;
  }

  /**
   * A {@code <uniq>} group over references to a pool. The group rearranges which member each row
   * takes, and every row's pick has to be known for that.
   */
  private static String pooledUniqGroup(Config config) {
    Set<String> references = new HashSet<>();
    for (Config.SequenceSpec spec : config.sequences()) {
      if (spec.gen() != null && "pool".equals(spec.gen().type())) {
        references.add(spec.name());
      }
    }
    for (List<String> group : config.envUniqGroups()) {
      for (String name : group) {
        if (references.contains(name)) {
          return "a <uniq> group over \"" + name + "\", which takes members of a pool";
        }
      }
    }
    return null;
  }

  /**
   * The first sequence holding a {@code <gen>} that passes, wherever in it the {@code <gen>} is
   * written: its own gen, a compound's fields and parts, an {@code if=} branch, and every case of a
   * {@code <mix>} or a {@code <switch>} at any depth.
   *
   * <p>Every place, because every place is built the same way — the lazy builder refuses the
   * generator wherever it meets it. Checking only the column's own gen and a compound's fields
   * left a weighted choice inside a {@code <mix>} case routed to engine 2, where it failed under
   * --jobs exactly as the top-level one did.
   */
  private static String genAnywhere(Config config, Predicate<Config.Gen> test) {
    for (Config.SequenceSpec spec : config.sequences()) {
      if (holds(spec, test)) {
        return spec.name();
      }
    }
    return null;
  }

  private static boolean holds(Config.SequenceSpec spec, Predicate<Config.Gen> test) {
    if (spec.gen() != null && test.test(spec.gen())) {
      return true;
    }
    for (Config.Field field : fieldsOf(spec)) {
      if (test.test(field.gen())) {
        return true;
      }
    }
    for (Config.Item item : spec.isComposed() ? spec.items() : List.<Config.Item>of()) {
      Config.Gen gen = item.field() != null ? item.field().gen() : item.gen();
      if (gen != null && test.test(gen)) {
        return true;
      }
    }
    for (Config.Branch branch :
        spec.isConditional() ? spec.branches() : List.<Config.Branch>of()) {
      if (test.test(branch.gen())) {
        return true;
      }
    }
    return (spec.isMix() && mixHolds(spec.mix(), test))
        || (spec.isSwitch() && switchHolds(spec.switchSpec(), test));
  }

  private static boolean mixHolds(Config.Mix mix, Predicate<Config.Gen> test) {
    return mix.cases().stream().anyMatch(body -> caseHolds(body, test));
  }

  private static boolean switchHolds(Config.Switch sw, Predicate<Config.Gen> test) {
    return sw.entries().stream().anyMatch(entry -> caseHolds(entry.value(), test))
        || (sw.fallback() != null && caseHolds(sw.fallback(), test));
  }

  private static boolean caseHolds(Config.Case body, Predicate<Config.Gen> test) {
    return body.parts().stream()
        .anyMatch(
            part ->
                (part.gen() != null && test.test(part.gen()))
                    || (part.mix() != null && mixHolds(part.mix(), test))
                    || (part.switchSpec() != null && switchHolds(part.switchSpec(), test)));
  }

  /** {@code common.vehicle.model.${{Brand}}} — an address that is not known until the row is. */
  private static boolean isDynamic(String value) {
    return value.contains("${{");
  }

  /** The first compound whose field is a template that interpolates a field, or null. */
  private static String dynamicTemplateOwner(Config config) {
    for (Config.SequenceSpec spec : config.sequences()) {
      for (Config.Field field : fieldsOf(spec)) {
        Config.Gen gen = field.gen();
        if (gen != null && "template".equals(gen.type()) && isDynamic(gen.attr("value", ""))) {
          return spec.name();
        }
      }
    }
    return null;
  }

  /** The first sequence holding a {@code <gen>} — simple or a compound's field — that passes. */
  private static String genOwner(Config config, Predicate<Config.Gen> test) {
    for (Config.SequenceSpec spec : config.sequences()) {
      if (spec.gen() != null && test.test(spec.gen())) {
        return spec.name();
      }
      for (Config.Field field : fieldsOf(spec)) {
        if (field.gen() != null && test.test(field.gen())) {
          return spec.name();
        }
      }
    }
    return null;
  }

  /** A compound's fields, or nothing — a simple sequence has none rather than an empty list. */
  private static List<Config.Field> fieldsOf(Config.SequenceSpec spec) {
    return spec.isCompound() ? spec.fields() : List.of();
  }

  private static String trimToNull(String value) {
    if (value == null) {
      return null;
    }
    String trimmed = value.trim();
    return trimmed.isEmpty() ? null : trimmed;
  }
}
