package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.distribution.JointDeal;
import io.github.nickliapin.tdc.distribution.Tally;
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
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Optional;
import java.util.Set;
import java.util.TreeMap;
import java.util.TreeSet;
import java.util.WeakHashMap;
import java.util.concurrent.ConcurrentHashMap;
import java.util.function.Function;
import java.util.function.IntFunction;
import java.util.function.IntPredicate;
import java.util.function.LongSupplier;
import java.util.function.Predicate;
import java.util.function.UnaryOperator;

/**
 * The shares of a {@code <distinct>}: which of its members are dealt from decks over the same rows,
 * so that the decks can be dealt together, and which cell of a row gives way when two hold one text.
 * The port of the reference's {@code sequence/distinct-shares.ts}.
 *
 * <p>A {@code <distinct>} compares the finished texts of a row. Left to a redraw alone it broke the
 * shares it met: the cell drawn again was a card no deck held. So the decks of a group are dealt
 * together first ({@link JointDeal}), and what still collides afterwards — a number beside a list, a
 * list on rows only the run can tell — is settled a row at a time ({@link
 * io.github.nickliapin.tdc.sequence.DistinctRepair}), the cell that holds no share giving way to the
 * one that does.
 *
 * <p>A member that stands on some of the rows — {@code parent="G.M"}, a {@code <case>}, {@code
 * if="G == 'M'"} — is dealt over those. Where {@code G} is a plain list, its deck tells which rows
 * they are before anything is built, and the members on every row are dealt around the ones that are
 * not.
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
   * @param standsOn which values of one other column its rows hold; null when it is not a column's
   *     to say
   */
  public record Source(
      String streamId,
      List<String> rows,
      long[] weights,
      IntFunction<String> textOf,
      LongSupplier crowd,
      boolean asked,
      StandsOn standsOn) {

    private Source on(StandsOn where) {
      return new Source(streamId, rows, weights, textOf, crowd, asked, where);
    }
  }

  /**
   * What is known of the columns that decide where a member stands.
   *
   * @param valuesOf the values of a plain list; null for any other column
   */
  public record Columns(Function<String, List<String>> valuesOf, Predicate<String> isColumn) {}

  /** The column, and the values of it on whose rows a member stands; null when no list says. */
  @FunctionalInterface
  public interface StandsOn {
    /** Where the member stands, as far as these columns tell. */
    IfBranchKey.Taken in(Columns columns);
  }

  /** A plain list: every row of the run prints exactly the value it was dealt. */
  public record PlainList(String streamId, List<String> values, long[] weights) {}

  /**
   * The decks of every {@code <distinct>} of this build, those of each group dealt together, by the
   * stream each belongs to.
   *
   * @param alone the columns that keep a deck of their own: a member of a {@code <uniq>} is dealt
   *     over the whole run
   * @param mostRows the most rows the build can ever have, {@link Long#MAX_VALUE} when a longer run
   *     may follow
   */
  static Map<String, Deck> jointDecks(
      Config config,
      Collection<String> alone,
      Function<Config.Gen, Listed> listed,
      long mostRows) {
    Set<String> moved = new HashSet<>(alone);
    config.envDistinctGroups().forEach(moved::addAll);
    Dealing dealing =
        new Dealing(config, plainLists(config.sequences(), moved::contains, listed), mostRows);
    Map<String, Config.SequenceSpec> byName = new HashMap<>();
    config.sequences().forEach(spec -> byName.put(spec.name(), spec));
    for (List<String> group : config.envDistinctGroups()) {
      List<Config.SequenceSpec> specs =
          group.stream().map(byName::get).filter(Objects::nonNull).toList();
      List<List<Source>> members =
          specs.stream()
              .map(
                  spec ->
                      alone.contains(spec.name())
                          ? List.<Source>of()
                          : sourcesOf(spec, config.inject(), listed))
              .toList();
      Set<String> read = readByFellows(specs, config.inject());
      dealing.deal(members, m -> read.contains(specs.get(m).name()));
    }
    for (Config.SequenceSpec spec : config.sequences()) {
      if (spec.distinctGroups() == null || alone.contains(spec.name())) {
        continue;
      }
      for (List<String> group : spec.distinctGroups()) {
        dealing.deal(
            group.stream().map(name -> sourcesOfField(spec, name, listed)).toList(), m -> false);
      }
    }
    return dealing.joint;
  }

  /** The groups of one build, dealt one after another. */
  private static final class Dealing {

    private final Map<String, Deck> joint = new HashMap<>();
    private final String seed;
    private final Function<String, PlainList> lists;
    private final Columns columns;
    private final long mostRows;

    Dealing(Config config, Function<String, PlainList> lists, long mostRows) {
      this.seed = config.seed();
      this.lists = lists;
      this.columns = new Columns(valuesIn(lists), isColumnOf(config.sequences()));
      this.mostRows = mostRows;
    }

    /**
     * Deal the decks of these members together.
     *
     * @param read the members another one of the group reads: it counts their rows by their decks
     */
    void deal(List<List<Source>> members, IntPredicate read) {
      List<Cell> placed = new ArrayList<>();
      for (int m = 0; m < members.size(); m++) {
        for (Source source : members.get(m)) {
          placed.add(new Cell(m, source, placeOf(source, lists, columns)));
        }
      }
      List<Cell> known = placed.stream().filter(Cell::known).toList();
      boolean across = known.stream().anyMatch(one -> known.stream().anyMatch(one::meetsApart));
      Map<List<String>, Map<Integer, List<Cell>>> byRows = new LinkedHashMap<>();
      for (Cell cell : placed) {
        // Members on different rows are dealt over the rows of the run, the rest over their own.
        List<String> over = across && cell.known() ? List.of() : cell.source().rows();
        byRows
            .computeIfAbsent(over, rows -> new TreeMap<>())
            .computeIfAbsent(cell.m(), m -> new ArrayList<>())
            .add(cell);
      }
      for (Map.Entry<List<String>, Map<Integer, List<Cell>>> group : byRows.entrySet()) {
        List<List<Cell>> sides = List.copyOf(group.getValue().values());
        if (sides.size() > 1) {
          dealSides(sides, group.getKey().isEmpty(), read);
        }
      }
    }

    private void dealSides(List<List<Cell>> sides, boolean overTheRun, IntPredicate read) {
      List<List<JointDeal.Member>> members = new ArrayList<>();
      for (List<Cell> side : sides) {
        List<JointDeal.Member> decks = new ArrayList<>();
        for (Cell cell : side) {
          Source source = cell.source();
          Deck held = joint.get(source.streamId());
          decks.add(
              new JointDeal.Member(
                  held != null ? held : deckOf(source.weights(), source.streamId()),
                  source.textOf(),
                  source.crowd().getAsLong(),
                  overTheRun && cell.place() != null ? standing(cell.place()) : null,
                  // Dealt with another group already, or counted by its deck's windows.
                  held != null || (cell.place() != null && read.test(cell.m()))));
        }
        members.add(decks);
      }
      List<List<Deck>> dealt = JointDeal.dealTogether(members, mostRows);
      for (int k = 0; k < sides.size(); k++) {
        for (int d = 0; d < sides.get(k).size(); d++) {
          joint.putIfAbsent(sides.get(k).get(d).source().streamId(), dealt.get(k).get(d));
        }
      }
    }

    private Deck deckOf(long[] weights, String streamId) {
      return Deck.of(weights, Permute.key(seed, streamId));
    }

    /** The rows of a place, counted by the deck of the list. */
    private JointDeal.Standing standing(Place place) {
      PlainList list = place.list();
      Deck deck = deckOf(list.weights(), list.streamId());
      int[] laneOf =
          list.values().stream()
              .mapToInt(value -> place.values().contains(value) ? 0 : Tally.NONE)
              .toArray();
      Tally rows = Tally.of(deck, 1, laneOf);
      return new JointDeal.Standing(
          rows::before, held -> rows.rowOf(0, held), deck.window());
    }
  }

  /** A source of member {@code m} of a group, and where it stands. */
  private record Cell(int m, Source source, Place place) {

    /** Is it told before the run which rows it stands on? */
    boolean known() {
      return source.rows().isEmpty() || place != null;
    }

    /** Do two sources of different members meet on a row though they stand on different ones? */
    boolean meetsApart(Cell other) {
      if (m == other.m || source.rows().equals(other.source.rows())) {
        return false;
      }
      return place == null
          || other.place == null
          || !place.list().streamId().equals(other.place.list().streamId())
          || !Collections.disjoint(place.values(), other.place.values());
    }
  }

  /** What may stand on a plain list: what names it, where its values are, and their shares. */
  private static final Set<String> PLAIN_ATTRS =
      Set.of(
          "type", "name", "value", "percent", "local", "src", "column", "header", "delimiter",
          "weight");

  /**
   * The plain lists of a build by the name a {@code parent=}, an {@code on=} or a condition gives
   * them, null for any other column.
   *
   * @param moved the columns whose finished cells are not the ones their decks dealt
   */
  public static Function<String, PlainList> plainLists(
      List<Config.SequenceSpec> specs,
      Predicate<String> moved,
      Function<Config.Gen, Listed> listed) {
    Map<String, Optional<PlainList>> known = new HashMap<>();
    return column ->
        known
            .computeIfAbsent(
                column,
                name ->
                    Optional.ofNullable(plainGen(specs, moved, name))
                        .map(listed)
                        .map(list -> new PlainList(name, list.values(), list.weights())))
            .orElse(null);
  }

  /** The values of a plain list by its name, null for any other column. */
  public static Function<String, List<String>> valuesIn(Function<String, PlainList> lists) {
    return column -> {
      PlainList list = lists.apply(column);
      return list == null ? null : list.values();
    };
  }

  /** The generator of a column that prints on every row what it was dealt; null for any other. */
  public static Config.Gen plainGen(
      List<Config.SequenceSpec> specs, Predicate<String> moved, String column) {
    int dot = column.indexOf('.');
    String name = dot < 0 ? column : column.substring(0, dot);
    Config.SequenceSpec spec =
        specs.stream().filter(one -> one.name().equals(name)).findFirst().orElse(null);
    if (spec == null || spec.parent() != null || spec.uniq() || moved.test(name)) {
      return null;
    }
    if (dot >= 0 && spec.distinctGroups() != null && !spec.distinctGroups().isEmpty()) {
      return null;
    }
    Config.Gen gen =
        dot < 0
            ? spec.gen()
            : Composed.fields(spec).stream()
                .filter(field -> field.name().equals(column.substring(dot + 1)))
                .map(Config.Field::gen)
                .findFirst()
                .orElse(null);
    return gen != null && PLAIN_ATTRS.containsAll(gen.attrs().keySet()) ? gen : null;
  }

  /** Is this the name of a column of the build, or of a field in one? */
  public static Predicate<String> isColumnOf(List<Config.SequenceSpec> specs) {
    Set<String> names = new HashSet<>();
    specs.forEach(spec -> names.add(spec.name()));
    return name -> {
      int dot = name.indexOf('.');
      return names.contains(dot < 0 ? name : name.substring(0, dot));
    };
  }

  /** Where a member stands: on the rows of these values of a plain list. */
  public record Place(PlainList list, Set<String> values) {}

  /** The place of a source; null for one on every row, and where no plain list says. */
  public static Place placeOf(
      Source source, Function<String, PlainList> lists, Columns columns) {
    IfBranchKey.Taken on = source.standsOn() == null ? null : source.standsOn().in(columns);
    PlainList list = on == null ? null : lists.apply(on.on());
    return list == null ? null : new Place(list, on.values());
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
      return standing(ofGen(spec.gen(), name, rows, listed), underParent(parent));
    }
    if (spec.isMix()) {
      return standing(ofMix(spec.mix(), name + "#switch", rows, inject), underParent(parent));
    }
    if (spec.isConditional() && spec.branches().size() == 1) {
      Config.Branch branch = spec.branches().get(0);
      String stream = name + "#if0";
      if (branch.ifExpr() == null) {
        return standing(ofGen(branch.gen(), stream, rows, listed), underParent(parent));
      }
      List<String> over = List.of(parent, "if", trimmed(branch.ifExpr()));
      return standing(
          ofGen(branch.gen(), stream, over, listed),
          alone(
              parent,
              columns ->
                  IfBranchKey.valuesTaken(
                      List.of(branch), 0, columns.valuesOf(), columns.isColumn())));
    }
    if (!spec.isSwitch()) {
      return List.of();
    }
    Config.Switch sw = spec.switchSpec();
    SwitchBranches branches = new SwitchBranches(sw);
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
        out.addAll(
            standing(
                ofCase(entry.value(), name + "#sw" + k, over, inject, listed),
                alone(parent, inBranch(sw, branches, k))));
      }
    }
    if (sw.fallback() != null) {
      List<String> over = rowsOfBranch(parent, "not", sw.on(), taken);
      out.addAll(
          standing(
              ofCase(sw.fallback(), name + "#swdef", over, inject, listed),
              alone(parent, inBranch(sw, branches, sw.entries().size()))));
    }
    return out;
  }

  private static List<Source> standing(List<Source> sources, StandsOn where) {
    return sources.stream().map(source -> source.on(where)).toList();
  }

  /** Under a {@code parent=} as well, two columns say where a member stands. */
  private static StandsOn alone(String parent, StandsOn where) {
    return parent.isEmpty() ? where : null;
  }

  /** The rows of {@code parent="G.M"}. */
  private static StandsOn underParent(String parent) {
    int dot = parent.indexOf('.');
    if (dot < 0) {
      return null;
    }
    IfBranchKey.Taken on =
        new IfBranchKey.Taken(parent.substring(0, dot), Set.of(parent.substring(dot + 1)));
    return columns -> columns.valuesOf().apply(on.on()) == null ? null : on;
  }

  /** The rows a {@code <switch>} gives to its branch {@code k}. */
  private static StandsOn inBranch(Config.Switch sw, SwitchBranches branches, int k) {
    return columns -> {
      List<String> values = columns.valuesOf().apply(sw.on());
      if (values == null) {
        return null;
      }
      Set<String> own = new LinkedHashSet<>(values);
      own.removeIf(value -> branches.of(value) != k);
      return new IfBranchKey.Taken(sw.on(), own);
    };
  }

  private static List<String> rowsOfBranch(String parent, String how, String on, Set<String> keys) {
    List<String> rows = new ArrayList<>(List.of(parent, how, on));
    rows.addAll(keys);
    return rows;
  }

  private static String trimmed(String text) {
    return text == null ? "" : Whitespace.trim(text);
  }

  /** A case whose whole value is one generator, one mix, or plain text. */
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
    String text = literalOf(body, inject);
    return text == null
        ? List.of()
        : List.of(
            new Source(streamId, rows, Deck.equalWeights(1), card -> text, () -> 10, false, null));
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
            gen.attrs().containsKey("percent"),
            null));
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
            mix.percent() != null,
            null));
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

  /** May the cells of one member be drawn again without moving a share? */
  interface Free {

    /**
     * May the cell of one row?
     *
     * @param pick the case its mix dealt the row; null when none did
     * @param subject reads a column on the row
     */
    boolean at(Integer pick, UnaryOperator<String> subject);
  }

  /**
   * May each cell of this member be drawn again without moving a share? For a {@code <uniq>}, which
   * can trade the values of the others.
   *
   * <p>Stricter than {@link Firmness#DRAWN}. A {@code <distinct>} has to change the cell of a row
   * whatever is in it, and a list of more than a hundred plain values prints each of them equally
   * often all the same.
   */
  static Free freeToRedraw(Config.SequenceSpec spec, boolean read, Lists lists) {
    if (read) {
      return (pick, subject) -> false;
    }
    if (spec.isMix()) {
      List<Boolean> cases =
          spec.mix().cases().stream().map(body -> isFree(freeBody(body, lists))).toList();
      return (pick, subject) -> pick != null && cases.get(pick);
    }
    if (spec.isSwitch()) {
      SwitchBranches branches = new SwitchBranches(spec.switchSpec());
      List<Boolean> each =
          branches.all().stream().map(branch -> isFree(freeBody(branch.body(), lists))).toList();
      return (pick, subject) -> {
        int branch = branches.of(subject.apply(spec.switchSpec().on()));
        // A row no branch takes has no value to draw again.
        return branch != SwitchBranches.NONE && each.get(branch);
      };
    }
    // Beside something else in a cell a number is not held to the length its row was dealt.
    boolean glued = spec.items() != null;
    List<Boolean> parts = new ArrayList<>();
    ownGens(spec)
        .forEach(gen -> parts.add(glued ? freeInside(gen, lists) : freeGen(gen, lists)));
    boolean free = isFree(allFree(parts));
    return (pick, subject) -> free;
  }

  static boolean isFree(Boolean part) {
    return Boolean.TRUE.equals(part);
  }

  /** {@link #freeToRedraw} of one generator; null when it prints one text whatever is drawn. */
  static Boolean freeGen(Config.Gen gen, Lists lists) {
    if (BoundColumns.belongsToItsRow(gen)) {
      return false;
    }
    Listed listed = lists.apply(gen);
    if (listed != null) {
      return severalTexts(listed) ? false : null;
    }
    return firmnessOf(gen, lists) == Firmness.DRAWN;
  }

  private static Boolean freeInside(Config.Gen gen, Lists lists) {
    return lengthsOf(gen) == null ? freeGen(gen, lists) : Boolean.FALSE;
  }

  private static Boolean freeBody(Config.Case body, Lists lists) {
    List<Boolean> parts = new ArrayList<>();
    for (Config.CasePart part : body.parts()) {
      if (part.gen() != null) {
        parts.add(freeInside(part.gen(), lists));
      } else if (part.mix() != null) {
        // Which case it takes is a share.
        parts.add(false);
      } else if (part.switchSpec() != null) {
        for (SwitchBranches.Branch inner : new SwitchBranches(part.switchSpec()).all()) {
          parts.add(freeBody(inner.body(), lists));
        }
      }
    }
    return allFree(parts);
  }

  private static Boolean allFree(List<Boolean> parts) {
    if (parts.contains(Boolean.FALSE)) {
      return false;
    }
    return parts.contains(Boolean.TRUE) ? true : null;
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
