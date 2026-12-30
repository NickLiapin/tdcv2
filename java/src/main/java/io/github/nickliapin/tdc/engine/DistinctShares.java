package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.distribution.JointDeal;
import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.format.Transforms;
import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.generators.NumberGen;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.sequence.Composed;
import io.github.nickliapin.tdc.sequence.DistinctRepair.Firmness;
import io.github.nickliapin.tdc.sequence.ListItems;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeSet;
import java.util.WeakHashMap;
import java.util.concurrent.ConcurrentHashMap;
import java.util.function.Function;
import java.util.function.IntFunction;
import java.util.function.LongSupplier;
import java.util.function.UnaryOperator;

/**
 * The shares of a {@code <distinct>}: which of its members are dealt from decks over the same rows,
 * so that the decks can be dealt together, and which cell of a row gives way when two hold one text.
 * The port of the reference's {@code sequence/distinct-shares.ts}.
 *
 * <p>A {@code <distinct>} compares the finished texts of a row. Left to a redraw alone it broke the
 * shares it met: the cell drawn again was a card no deck held. So the decks of a group are dealt
 * together first ({@link JointDeal}), and what still collides afterwards — a number beside a list, a
 * list under another {@code parent=} — is settled a row at a time ({@link
 * io.github.nickliapin.tdc.sequence.DistinctRepair}), the cell that holds no share giving way to the
 * one that does.
 */
public final class DistinctShares {

  private DistinctShares() {}

  /** A value list and the integer weights of the deck it is dealt from. */
  public record Listed(List<String> values, long[] weights) {}

  /** The lists a run reads: the config's own, its packs' and its files'. */
  record Lists(DataPacks packs, Config config, Path baseDir)
      implements Function<Config.Gen, Listed> {

    @Override
    public Listed apply(Config.Gen gen) {
      return MemoryEngine.listedValues(gen, packs, config, baseDir);
    }
  }

  /**
   * A deck of one member: over which rows it is dealt, and what its cards print.
   *
   * @param rows two sources that say the same here are dealt over the same rows, numbered alike;
   *     empty is all of them
   * @param textOf null for a blank and for a value still to be drawn
   * @param crowd {@link JointDeal#crowdOf} the deck and its texts
   * @param asked the config writes the shares: {@code percent=}
   */
  public record Source(
      String streamId,
      List<String> rows,
      long[] weights,
      IntFunction<String> textOf,
      LongSupplier crowd,
      boolean asked) {}

  /**
   * The decks of every {@code <distinct>} of this build, those of each group dealt together, by the
   * stream each belongs to.
   *
   * @param alone the columns that keep a deck of their own: a member of a {@code <uniq>} is dealt
   *     over the whole run
   */
  static Map<String, Deck> jointDecks(
      Config config, Collection<String> alone, Function<Config.Gen, Listed> listed) {
    Map<String, Deck> joint = new HashMap<>();
    Map<String, Config.SequenceSpec> byName = new HashMap<>();
    config.sequences().forEach(spec -> byName.put(spec.name(), spec));
    for (List<String> group : config.envDistinctGroups()) {
      List<Source> sources = new ArrayList<>();
      for (String name : group) {
        if (byName.containsKey(name) && !alone.contains(name)) {
          sources.addAll(sourcesOf(byName.get(name), config.inject(), listed));
        }
      }
      deal(sources, config.seed(), joint);
    }
    for (Config.SequenceSpec spec : config.sequences()) {
      if (spec.distinctGroups() == null || alone.contains(spec.name())) {
        continue;
      }
      for (List<String> group : spec.distinctGroups()) {
        List<Source> sources = new ArrayList<>();
        group.forEach(name -> sources.addAll(sourcesOfField(spec, name, listed)));
        deal(sources, config.seed(), joint);
      }
    }
    return joint;
  }

  private static void deal(List<Source> sources, String seed, Map<String, Deck> joint) {
    Map<List<String>, List<Source>> byRows = new LinkedHashMap<>();
    for (Source source : sources) {
      if (!joint.containsKey(source.streamId())) { // else dealt with another group already
        byRows.computeIfAbsent(source.rows(), rows -> new ArrayList<>()).add(source);
      }
    }
    for (List<Source> held : byRows.values()) {
      if (held.size() < 2) {
        continue;
      }
      List<JointDeal.Member> members = new ArrayList<>();
      for (Source source : held) {
        Deck own = Deck.of(source.weights(), Permute.key(seed, source.streamId()));
        members.add(
            new JointDeal.Member(own, source.textOf(), source.crowd().getAsLong()));
      }
      List<Deck> dealt = JointDeal.dealTogether(members);
      for (int m = 0; m < held.size(); m++) {
        joint.put(held.get(m).streamId(), dealt.get(m));
      }
    }
  }

  /** The deck of one field of a compound sequence. */
  public static List<Source> sourcesOfField(
      Config.SequenceSpec spec, String field, Function<Config.Gen, Listed> listed) {
    for (Config.Field own : Composed.fields(spec)) {
      if (own.name().equals(field)) {
        return ofGen(own.gen(), spec.name() + "." + field, List.of(), listed);
      }
    }
    return List.of();
  }

  /** The decks of a member that makes one value a row, by the streams the engines deal them on. */
  public static List<Source> sourcesOf(
      Config.SequenceSpec spec, String inject, Function<Config.Gen, Listed> listed) {
    if (spec.uniq()) {
      return List.of();
    }
    String name = spec.name();
    String parent = trimmed(spec.parent());
    List<String> rows = parent.isEmpty() ? List.of() : List.of(parent);
    if (spec.gen() != null) {
      return ofGen(spec.gen(), name, rows, listed);
    }
    if (spec.isMix()) {
      return ofMix(spec.mix(), name + "#switch", rows, inject);
    }
    if (spec.isConditional() && spec.branches().size() == 1) {
      Config.Branch branch = spec.branches().get(0);
      List<String> over =
          branch.ifExpr() == null ? rows : List.of(parent, "if", trimmed(branch.ifExpr()));
      return ofGen(branch.gen(), name + "#if0", over, listed);
    }
    if (!spec.isSwitch()) {
      return List.of();
    }
    Config.Switch sw = spec.switchSpec();
    Set<String> taken = new TreeSet<>();
    List<Source> out = new ArrayList<>();
    for (int k = 0; k < sw.entries().size(); k++) {
      Config.SwitchEntry entry = sw.entries().get(k);
      // The rows an entry takes are those of its keys that no entry above it took.
      Set<String> own = new TreeSet<>(entry.keys());
      own.removeAll(taken);
      taken.addAll(own);
      if (!own.isEmpty()) {
        List<String> over = rowsOfBranch(parent, "is", sw.on(), own);
        out.addAll(ofCase(entry.value(), name + "#sw" + k, over, inject, listed));
      }
    }
    if (sw.fallback() != null) {
      List<String> over = rowsOfBranch(parent, "not", sw.on(), taken);
      out.addAll(ofCase(sw.fallback(), name + "#swdef", over, inject, listed));
    }
    return out;
  }

  private static List<String> rowsOfBranch(String parent, String how, String on, Set<String> keys) {
    List<String> rows = new ArrayList<>(List.of(parent, how, on));
    rows.addAll(keys);
    return rows;
  }

  private static String trimmed(String text) {
    return text == null ? "" : Whitespace.trim(text);
  }

  /** A case whose whole value is one generator or one mix. */
  private static List<Source> ofCase(
      Config.Case body,
      String streamId,
      List<String> rows,
      String inject,
      Function<Config.Gen, Listed> listed) {
    for (int p = 0; p < body.parts().size(); p++) {
      Config.CasePart part = body.parts().get(p);
      if (!ListItems.isSolePart(body, part)) {
        continue;
      }
      if (part.gen() != null) {
        return ofGen(part.gen(), streamId + "#p" + p, rows, listed);
      }
      if (part.mix() != null) {
        return ofMix(part.mix(), streamId + "#p" + p, rows, inject);
      }
    }
    return List.of();
  }

  private static List<Source> ofGen(
      Config.Gen gen, String streamId, List<String> rows, Function<Config.Gen, Listed> listed) {
    // A list in a cell is dealt by its elements, not by the row.
    if (repeats(gen)) {
      return List.of();
    }
    Listed list = sharedList(gen, listed);
    if (list == null) {
      return List.of();
    }
    String mask = gen.attrs().get("mask");
    String caseName = gen.attrs().get("case");
    IntFunction<String> textOf =
        card -> {
          String text = Transforms.formatCell(mask, caseName, list.values().get(card));
          return text.isEmpty() ? null : text;
        };
    LongSupplier crowd = () -> JointDeal.crowdOf(Deck.shape(list.weights()), textOf);
    // A short plain list has the weights of every other plain list of its length.
    boolean read = !"text".equals(gen.type()) && list.weights().length > 100;
    return List.of(
        new Source(
            streamId,
            rows,
            list.weights(),
            textOf,
            read ? () -> crowdOfPack(list.weights(), mask + "\1" + caseName, crowd) : crowd,
            gen.attrs().containsKey("percent")));
  }

  /**
   * The crowds of the lists read from packs and files, by the weights that came with each and by
   * what dresses its values: a pool built again on every row must not go through a thousand names
   * there. Weak, so a run's arrays leave with the run.
   */
  private static final Map<long[], Map<String, Long>> PACK_CROWDS =
      Collections.synchronizedMap(new WeakHashMap<>());

  private static long crowdOfPack(long[] weights, String dress, LongSupplier crowd) {
    return PACK_CROWDS
        .computeIfAbsent(weights, own -> new ConcurrentHashMap<>())
        .computeIfAbsent(dress, own -> crowd.getAsLong());
  }

  private static List<Source> ofMix(
      Config.Mix mix, String streamId, List<String> rows, String inject) {
    if (mix.cases().isEmpty()) {
      return List.of();
    }
    List<String> texts = new ArrayList<>();
    mix.cases().forEach(body -> texts.add(literalOf(body, inject)));
    long[] weights = Deck.percentWeights(mix.percent(), texts.size());
    return List.of(
        new Source(
            streamId,
            rows,
            weights,
            texts::get,
            () -> JointDeal.crowdOf(Deck.shape(weights), texts::get),
            mix.percent() != null));
  }

  /** What a case prints on every row; null when it prints nothing, draws or reads the row. */
  private static String literalOf(Config.Case body, String inject) {
    StringBuilder text = new StringBuilder();
    for (Config.CasePart part : body.parts()) {
      if (part.text() == null || !Interpolate.namesIn(part.text(), inject).isEmpty()) {
        return null;
      }
      text.append(part.text());
    }
    return text.isEmpty() ? null : text.toString();
  }

  private static boolean repeats(Config.Gen gen) {
    return !trimmed(gen.attrs().get("repeat")).isEmpty();
  }

  /**
   * The values and weights of a generator dealt from a deck that has shares to keep. A plain list of
   * more than a hundred values has none: it is shuffled, and any of its values is as good as
   * another.
   */
  private static Listed sharedList(Config.Gen gen, Function<Config.Gen, Listed> listed) {
    Listed list = listed.apply(gen);
    return list == null || Deck.shape(list.weights()).even() == null ? null : list;
  }

  /**
   * The members of a group that a fellow member reads: by {@code parent=}, {@code if=}, {@code on=},
   * an expression. The reader took its rows from the values these drew, so they are the last to be
   * drawn again.
   */
  static Set<String> readByFellows(List<Config.SequenceSpec> members, String inject) {
    Set<String> names = new HashSet<>();
    members.forEach(spec -> names.add(spec.name()));
    Set<String> read = new HashSet<>();
    for (Config.SequenceSpec spec : members) {
      RowTies ties = BoundColumns.of(spec, inject, names::contains, names::contains);
      Set<String> asked = new HashSet<>(ties.columns());
      asked.addAll(ties.tested());
      asked.remove(spec.name());
      read.addAll(asked);
    }
    return read;
  }

  /** How firmly the cells of one member stand. */
  interface Stands {

    /**
     * How firmly the cell of one row does.
     *
     * @param pick the case its mix dealt the row; null when none did
     * @param subject reads a column on the row
     */
    Firmness at(Integer pick, UnaryOperator<String> subject);
  }

  /** How firmly each cell of this member stands; {@code read} when a fellow member reads it. */
  static Stands standsOf(Config.SequenceSpec spec, boolean read, Lists lists) {
    if (read) {
      return (pick, subject) -> Firmness.FIXED;
    }
    if (spec.isMix()) {
      List<Firmness> cases = new ArrayList<>();
      spec.mix().cases().forEach(body -> cases.add(Firmness.DEALT.or(ofBody(body, lists))));
      return (pick, subject) -> pick == null ? Firmness.DEALT : cases.get(pick);
    }
    if (spec.isSwitch()) {
      SwitchBranches branches = new SwitchBranches(spec.switchSpec());
      List<Firmness> each =
          branches.all().stream().map(branch -> ofBody(branch.body(), lists)).toList();
      return (pick, subject) -> {
        int branch = branches.of(subject.apply(spec.switchSpec().on()));
        // A row no branch takes has no value to draw again.
        return branch == SwitchBranches.NONE ? Firmness.FIXED : each.get(branch);
      };
    }
    Firmness firmness = Firmness.FIXED;
    for (Config.Gen gen : ownGens(spec)) {
      firmness = firmness.or(firmnessOf(gen, lists));
    }
    Firmness all = firmness;
    return (pick, subject) -> all;
  }

  private static List<Config.Gen> ownGens(Config.SequenceSpec spec) {
    List<Config.Gen> gens = new ArrayList<>();
    if (spec.gen() != null) {
      gens.add(spec.gen());
    }
    if (spec.branches() != null) {
      spec.branches().forEach(branch -> gens.add(branch.gen()));
    }
    if (spec.items() != null) {
      spec.items().stream().map(Config.Item::gen).filter(gen -> gen != null).forEach(gens::add);
    }
    return gens;
  }

  /** How firmly a cell made by this generator stands. */
  static Firmness firmnessOf(Config.Gen gen, Lists lists) {
    // An http answer is the service's word about its row.
    if (BoundColumns.belongsToItsRow(gen) || "http".equals(gen.type())) {
      return Firmness.FIXED;
    }
    Listed list = sharedList(gen, lists);
    if (list != null) {
      return severalTexts(list) ? Firmness.DEALT : Firmness.FIXED;
    }
    boolean keepsShare =
        "exact".equals(gen.attrs().get("sample"))
            || ("advanced_regex".equals(gen.type())
                && AdvancedRegexGen.hasWeightedChoice(gen.attr("value", "")))
            || MemoryEngine.packNeedsWholeColumn(gen, lists.packs(), lists.config());
    return keepsShare ? Firmness.DEALT : Firmness.DRAWN;
  }

  private static boolean severalTexts(Listed list) {
    String first = null;
    for (int card = 0; card < list.weights().length; card++) {
      String value = list.values().get(card);
      if (list.weights()[card] <= 0 || value.equals(first)) {
        continue;
      }
      if (first != null) {
        return true;
      }
      first = value;
    }
    return false;
  }

  private static Firmness ofBody(Config.Case body, Lists lists) {
    Firmness firmness = Firmness.FIXED;
    for (Config.CasePart part : body.parts()) {
      if (part.gen() != null) {
        firmness = firmness.or(firmnessOf(part.gen(), lists));
      } else if (part.mix() != null) {
        firmness = firmness.or(Firmness.DEALT);
        for (Config.Case inner : part.mix().cases()) {
          firmness = firmness.or(ofBody(inner, lists));
        }
      } else if (part.switchSpec() != null) {
        for (SwitchBranches.Branch inner : new SwitchBranches(part.switchSpec()).all()) {
          firmness = firmness.or(ofBody(inner.body(), lists));
        }
      }
    }
    return firmness;
  }

  /** The deck a member's cell was picked by before anything in it was drawn. */
  record PickDeck(String streamId, long[] weights) {}

  /** The deck that dealt this member its case, or its length group; null for any other shape. */
  static PickDeck pickDeckOf(Config.SequenceSpec spec) {
    if (spec.isMix()) {
      int cases = spec.mix().cases().size();
      return cases == 0
          ? null
          : new PickDeck(
              spec.name() + "#switch", Deck.percentWeights(spec.mix().percent(), cases));
    }
    if (spec.gen() != null) {
      return pickDeckOf(spec.gen(), spec.name());
    }
    if (spec.isConditional() && !spec.branches().isEmpty()) {
      return pickDeckOf(spec.branches().get(0).gen(), spec.name() + "#if0");
    }
    return null;
  }

  /** The deck that dealt a number its length group; null for any other generator. */
  static PickDeck pickDeckOf(Config.Gen gen, String streamId) {
    List<NumberGen.LengthChoice> lengths = lengthsOf(gen);
    return lengths == null
        ? null
        : new PickDeck(
            streamId + "#lenpct",
            Deck.percentWeights(gen.attrs().get("percent"), lengths.size()));
  }

  /** The picks of a column built in memory over {@code count} positions, by position. */
  static IntFunction<Integer> picksOf(PickDeck pick, int count, PerRow.Keys keys) {
    // On one row alone the column was dealt by a draw.
    if (pick == null || (keys.oneRow() && count == 1)) {
      return position -> null;
    }
    Deck dealt =
        PerRow.layoutDeck(
            keys.stream(pick.streamId(), null),
            count,
            pick.weights(),
            new PerRow.Draws(keys.seed(), pick.streamId()));
    return dealt::categoryAt;
  }

  /** The generator held to the length group its row was dealt. */
  static Config.Gen keepingPick(Config.Gen gen, Integer pick) {
    List<NumberGen.LengthChoice> lengths = pick == null ? null : lengthsOf(gen);
    return lengths == null
        ? gen
        : new Config.Gen(gen.type(), NumberGen.withLength(gen.attrs(), lengths.get(pick)));
  }

  private static List<NumberGen.LengthChoice> lengthsOf(Config.Gen gen) {
    return repeats(gen) || !"number".equals(gen.type())
        ? null
        : NumberGen.weightedLengthChoices(gen.attrs());
  }
}
