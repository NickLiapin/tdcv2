package io.github.nickliapin.tdc.model;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.prng.Prng;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.function.Function;

/**
 * The parts of a config the engine works from.
 *
 * <p>A deliberately small model: only what the golden fixtures exercise. Growing it one
 * verified fixture at a time is the point — a wider model with nothing checking it would just
 * be a guess about the reference implementation's behaviour.
 */
public final class Config {

  /** What a value is TURNED INTO after it is drawn: spiked, blanked, re-spelled. */
  private static final Set<String> VALUE_MODIFIERS =
      Set.of("anomaly", "anomaly_factor", "missing", "missing_as", "missing_when", "mask", "case");

  /** A single {@code <gen>}: its type plus every attribute, unparsed. */
  public static final class Gen {
    private final String type;
    private final Map<String, String> attrs;
    private final List<HeldElement> held;
    private volatile Gen bare;

    public Gen(String type, Map<String, String> attrs) {
      this(type, attrs, null);
    }

    public Gen(String type, Map<String, String> attrs, List<HeldElement> held) {
      this.type = type;
      this.attrs = attrs;
      this.held = held;
    }

    public String type() {
      return type;
    }

    public Map<String, String> attrs() {
      return attrs;
    }

    /**
     * What each element of the cell was dealt, when the cell is drawn again: the new draw keeps it.
     * Null in a config, where every generator deals for itself.
     */
    public List<HeldElement> held() {
      return held;
    }

    public String attr(String name, String fallback) {
      return attrs.getOrDefault(name, fallback);
    }

    /** The same gen, its value left as it is drawn: nothing spikes, blanks or spells it. */
    public Gen bare() {
      Gen found = bare;
      if (found == null) {
        Map<String, String> own = new LinkedHashMap<>(attrs);
        own.keySet().removeAll(VALUE_MODIFIERS);
        found = own.size() == attrs.size() ? this : new Gen(type, own, held);
        bare = found;
      }
      return found;
    }

    @Override
    public boolean equals(Object other) {
      return other instanceof Gen gen
          && type.equals(gen.type)
          && attrs.equals(gen.attrs)
          && Objects.equals(held, gen.held);
    }

    @Override
    public int hashCode() {
      return Objects.hash(type, attrs, held);
    }
  }

  /**
   * What one element of a cell was dealt by a share of its generator.
   *
   * @param gen the number, held to the length group the element was dealt; or null
   * @param walk the way of a pattern along the branches the element was dealt; or null
   * @param body the cell of a pack that keeps a share, drawn again on the stream given with the
   *     share in place; it answers null when the pack turns down whatever the share allows; or null
   * @param fate whether {@code anomaly=} spiked the element and {@code missing=} blanked it; or null
   * @param key the same for elements that were dealt the same
   */
  public record HeldElement(
      Gen gen, ElementWalk walk, Function<String, DrawnText> body, Fate fate, String key) {

    /** An element with nothing but a fate. */
    public static HeldElement of(Fate fate) {
      return new HeldElement(null, null, null, fate, fate.key());
    }

    /** The same element with its fate beside what it was dealt. */
    public HeldElement with(Fate own) {
      return new HeldElement(gen, walk, body, own, key + "|" + own.key());
    }
  }

  /**
   * What {@code anomaly=} and {@code missing=} dealt to one value.
   *
   * @param eligible did {@code missing_when="_value > 5"} pick the value? Noted where the condition
   *     asks about the value itself: another one drawn in its place has to be answered the same, or
   *     the share would be a share of other rows. Null anywhere else
   */
  public record Fate(boolean spiked, boolean blank, Boolean eligible) {

    public Fate(boolean spiked, boolean blank) {
      this(spiked, blank, null);
    }

    private String key() {
      return spiked + "," + blank + "," + eligible;
    }
  }

  /**
   * A text drawn for one cell.
   *
   * @param date the milliseconds of the date it was printed from, or null when it is none
   */
  public record DrawnText(String value, Long date) {}

  /**
   * Writes one element of a pattern with weighted choices: the first draw is dealt its branches,
   * and every later one keeps them.
   */
  public interface ElementWalk {

    String draw(Prng.Sfc32 prng);

    /** The branches the element was dealt. */
    String path();
  }

  /**
   * One piece of a {@code <case>} body: literal text, a generator, or a nested mix.
   *
   * <p>A case concatenates its pieces, which is what lets a branch read as {@code A-} followed
   * by a pattern rather than as a separate prefix column.
   */
  /**
   * One piece of a {@code <case>} body: literal text, a generator, a nested mix, or a nested
   * switch.
   *
   * <p>A nested {@code <switch>} contributes a value only — it has no {@code name}, so nothing
   * can interpolate it — and it looks its subject up over the rows of the branch it sits in.
   */
  public record CasePart(String text, Gen gen, Mix mix, Switch switchSpec) {}

  /**
   * One branch of a {@code <mix>} or {@code <switch>}.
   *
   * @param anomaly {@code <case anomaly="true">} — a label only. It injects nothing; the
   *     branch's own generator produces the outlier, and the flag column marks who chose it.
   */
  public record Case(List<CasePart> parts, boolean anomaly) {}

  /**
   * {@code <mix name="X" percent="80,20">} — several ways to build one value, apportioned
   * exactly.
   *
   * <p>Different from a conditional sequence: a conditional asks about another column, a mix
   * asks for a share of the run. It is how a column gets a rare shape — 2% malformed addresses,
   * 5% legacy-format ids — in a stated proportion rather than an approximate one.
   *
   * @param flag the name of a companion column marking the rows that took an anomalous case.
   */
  public record Mix(String percent, String flag, List<Case> cases) {}

  /** One {@code <switch>} entry: keys, and how to build the value when one of them matches. */
  public record SwitchEntry(List<String> keys, Case value) {}

  /**
   * {@code <switch name="X" on="Subject">} — a lookup table.
   *
   * <p>A pure function of the subject's value, so unlike everything else here it consumes no
   * randomness of its own beyond what its cases' generators use. Currency from country, tax rate
   * from region: the pairing is a fact, not a choice.
   */
  public record Switch(String on, List<SwitchEntry> entries, Case fallback) {}

  /** One field of a compound sequence: a {@code <gen name="X">} inside a {@code <sequence>}. */
  public record Field(String name, Gen gen) {}

  /**
   * One item of a composed sequence's body, in source order.
   *
   * <p>A named {@code <gen>} or {@code <data>} is a field; an unnamed one is part of the
   * sequence's own value. Exactly one of the three is set — and {@code constantName} beside
   * {@code text} makes a named {@code <data>}, the only field that costs no draw.
   */
  public record Item(Field field, Gen gen, String text, String constantName) {

    public static Item ofField(Field field) {
      return new Item(field, null, null, null);
    }

    public static Item ofGen(Gen gen) {
      return new Item(null, gen, null, null);
    }

    public static Item ofText(String text) {
      return new Item(null, null, text, null);
    }

    public static Item ofConstant(String name, String text) {
      return new Item(null, null, text, name);
    }
  }

  /** One branch of a conditional sequence; {@code ifExpr} is null on the fallback branch. */
  public record Branch(String ifExpr, Gen gen) {}

  /** A named {@code <data>} beside {@code <gen if>} branches: a field whose text never changes. */
  public record Constant(String name, String text) {}

  /**
   * One declared column.
   *
   * <p>Three shapes, and exactly one of the three is set:
   *
   * <ul>
   *   <li>{@code gen} — a single value per row.
   *   <li>{@code fields} — a compound: several named values that belong together, each
   *       registered under {@code Name.Field}. A generated address is one thing, not four
   *       unrelated columns that happen to sit next to each other.
   *   <li>{@code branches} — a conditional: the first branch whose condition holds produces the
   *       value, so a column can depend on another column's value.
   * </ul>
   *
   * @param parent {@code null}, {@code "Name"} or {@code "Name.value"} — the rows this column
   *     applies to. Declaration order matters: a child may only name a parent declared before
   *     it.
   */
  public record SequenceSpec(
      String name,
      String parent,
      Gen gen,
      List<Field> fields,
      /**
       * A body read as ONE ordered list: unnamed items concatenate into the sequence's own value,
       * named ones are fields beside it.
       *
       * <p>One list rather than two, because a sequence's gens draw in declaration order and that
       * order is part of the cross-language contract. Splitting the body into "fields" and "parts"
       * would make the draw order something to remember instead of something the shape guarantees.
       */
      List<Item> items,
      List<Branch> branches,
      Object compute,
      Mix mix,
      Switch switchSpec,
      List<List<String>> distinctGroups,
      boolean uniq,
      /**
       * {@code <pool per="row">} standing at this place among the sequences: built again for every
       * row, after the columns above it and before the ones below. Set alone — a per-row pool has
       * no value of its own; the row reads it by its fields.
       */
      RowPoolSpec rowPool,
      /**
       * Named {@code <data>} beside the {@code <gen if>} branches: constant fields of a
       * conditional sequence, read as {@code Name.field}. The same text on every row, whichever
       * branch fired or none, and no draw. Only alongside {@code branches}; null otherwise.
       */
      List<Constant> constants) {

    /** Every shape but a conditional's constant fields. */
    public SequenceSpec(
        String name,
        String parent,
        Gen gen,
        List<Field> fields,
        List<Item> items,
        List<Branch> branches,
        Object compute,
        Mix mix,
        Switch switchSpec,
        List<List<String>> distinctGroups,
        boolean uniq,
        RowPoolSpec rowPool) {
      this(
          name, parent, gen, fields, items, branches, compute, mix, switchSpec, distinctGroups, uniq,
          rowPool, null);
    }

    /** Every shape but a per-row pool. */
    public SequenceSpec(
        String name,
        String parent,
        Gen gen,
        List<Field> fields,
        List<Item> items,
        List<Branch> branches,
        Object compute,
        Mix mix,
        Switch switchSpec,
        List<List<String>> distinctGroups,
        boolean uniq) {
      this(
          name, parent, gen, fields, items, branches, compute, mix, switchSpec, distinctGroups, uniq,
          null);
    }

    /** A per-row pool, named after the pool. */
    public static SequenceSpec rowPool(RowPoolSpec pool) {
      return new SequenceSpec(
          pool.name(), null, null, null, null, null, null, null, null, null, false, pool);
    }

    public boolean isRowPool() {
      return rowPool != null;
    }

    public SequenceSpec(String name, String parent, Gen gen) {
      this(name, parent, gen, null, null, null, null, null, null, null, false);
    }

    public SequenceSpec(String name, String parent, Gen gen, List<Field> fields, List<Branch> branches) {
      this(name, parent, gen, fields, null, branches, null, null, null, null, false);
    }

    public SequenceSpec(
        String name, String parent, Gen gen, List<Field> fields, List<Branch> branches, Object compute) {
      this(name, parent, gen, fields, null, branches, compute, null, null, null, false);
    }

    /** A conditional body: the branches, and the constant fields written beside them. */
    public static SequenceSpec conditional(
        String name, String parent, List<Branch> branches, List<Constant> constants) {
      return new SequenceSpec(
          name, parent, null, null, null, branches, null, null, null, null, false, null,
          constants.isEmpty() ? null : constants);
    }

    /** A composed body: the items in source order. */
    public static SequenceSpec composed(
        String name, String parent, List<Item> items, List<List<String>> distinctGroups, boolean uniq) {
      return new SequenceSpec(name, parent, null, null, items, null, null, null, null, distinctGroups, uniq);
    }

    public boolean isComposed() {
      return items != null;
    }

    public boolean isMix() {
      return mix != null;
    }

    public boolean isSwitch() {
      return switchSpec != null;
    }

    /**
     * A sequence whose value is derived rather than drawn: a {@code <compute>} tree instead of a
     * {@code <gen>}. Held as {@code Object} so the model does not depend on the parser's
     * generated classes.
     */
    public boolean isComputed() {
      return compute != null;
    }

    public boolean isCompound() {
      return fields != null;
    }

    public boolean isConditional() {
      return branches != null;
    }
  }

  /**
   * One {@code <data>} inside a line.
   *
   * @param ifExpr the {@code if} attribute, or {@code null}. A part whose condition is false
   *     contributes nothing — which is how a trailing comma is omitted on the last record.
   */
  /**
   * One {@code <data>} piece of a line.
   *
   * @param name {@code name="…"} — present when the piece is a COLUMN rather than decoration.
   *     Text output ignores it; a columnar format uses it as the column's name.
   * @param type {@code type="…"} — a declared column type, or {@code null} to let the generator
   *     feeding it decide.
   */
  public record DataPart(String text, String ifExpr, String name, String type) {

    public DataPart(String text, String ifExpr) {
      this(text, ifExpr, null, null);
    }
  }

  /**
   * One {@code <line>} of output: its {@code <data>} children, in order.
   *
   * @param ifExpr the {@code if} attribute, or {@code null}. A line whose condition is false is
   *     dropped whole — and it is dropped before the delimiters are placed, so the line above it
   *     does not keep a separator pointing at nothing.
   * @param items non-null for a {@code <group>}: the lines and groups it holds, printed together —
   *     once per element with {@code each}, or all or none by {@code if}. A group has no {@code
   *     <data>} parts of its own.
   */
  public record Line(List<DataPart> parts, String ifExpr, String each, List<Line> items) {

    public Line(List<DataPart> parts, String ifExpr, String each) {
      this(parts, ifExpr, each, null);
    }

    public Line(List<DataPart> parts, String ifExpr) {
      this(parts, ifExpr, null, null);
    }

    /** True for a {@code <group>}. */
    public boolean isGroup() {
      return items != null;
    }
  }

  /**
   * Text emitted around the repeating body.
   *
   * <p>Each is a list of lines, empty when the config does not declare that block. The three
   * scopes nest: the {@code *Block} pair wraps one record, the {@code *Line} pair wraps every
   * line inside it, and the two delimiters go only <em>between</em> records and between lines,
   * never after the last one. That last distinction is the whole reason a JSON config can be
   * written at all — it is what keeps a trailing comma off the final record.
   */
  public record Fixtures(
      List<Line> before,
      List<Line> after,
      List<Line> beforeBlock,
      List<Line> afterBlock,
      List<Line> delimiterBlock,
      List<Line> beforeLine,
      List<Line> afterLine,
      List<Line> delimiterLine) {}

  private final int count;
  private final String seed;
  private final String locale;
  private final String inject;
  private final int regexMaxLength;
  private final List<SequenceSpec> sequences;
  private final List<Line> block;
  private final Fixtures fixtures;
  private final String mode;
  private final String engine;
  private final List<List<String>> envUniqGroups;
  private final List<List<String>> envDistinctGroups;
  private final List<PoolSpec> pools;
  private final List<AssertSpec> asserts;

  /**
   * A {@code <pool>}: a small table computed once, before the rows.
   *
   * <p>A pool is a miniature {@code <env>} — its body holds the same {@code <sequence>},
   * {@code <mix>}, {@code <switch>}, {@code <uniq>} and {@code <distinct>}, and means the same
   * thing by them. So it carries the fields an {@code <env>} does, and the engine builds it with
   * the ordinary machinery, handed the member count where it usually gets the row count.
   */
  /**
   * One {@code <assert that="…" says="…"/>} as written.
   *
   * <p>A statement about the whole run, like {@code <uniq>} and {@code <distinct>}, which is why
   * it sits in {@code <env>} rather than beside a column.
   */
  /**
   * One {@code <assert that="…"/>} or {@code <assert each="…"/>} as written.
   *
   * <p>Exactly one of the two conditions is filled: {@code that} is read ONCE over whole-run
   * values, {@code each} on every row.
   */
  public record AssertSpec(String that, String says, String each) {}

  public record PoolSpec(
      String name,
      int count,
      List<SequenceSpec> sequences,
      List<List<String>> uniqGroups,
      List<List<String>> distinctGroups) {}

  /**
   * {@code <pool per="row">}: a pool body built again for every row, with that row's own number of
   * members.
   *
   * <p>The body is a run-wide pool's, read by the same walk, so nothing a member may hold has to
   * be learned twice. {@code count} stays as written — {@code 3}, {@code 1..4} or the name of a
   * column above the pool — because only a row can turn the last of those into a size.
   */
  public record RowPoolSpec(
      String name,
      String count,
      List<SequenceSpec> sequences,
      List<List<String>> uniqGroups,
      List<List<String>> distinctGroups,
      /**
       * How long one table lasts when a GROUP of rows shares it ({@code per="Day"}, {@code
       * renew=}); {@code null} for a table per row ({@code per="row"}). See GroupPools.
       */
      GroupLifetime lifetime) {

    /** The body as an ordinary pool of {@code members} members: what one row builds. */
    public PoolSpec withMembers(int members) {
      return new PoolSpec(name, members, sequences, uniqGroups, distinctGroups);
    }
  }

  /** How long a group pool's table lasts. */
  public sealed interface GroupLifetime {

    /** {@code per="Day"}: one table for every value of Day, shared by the rows that hold it. */
    record Per(String column) implements GroupLifetime {}

    /** {@code renew="…"}: a new table on row 1 and on every row where the condition holds. */
    record Renew(String expr) implements GroupLifetime {}
  }

  public Config(
      int count,
      String seed,
      String locale,
      String inject,
      int regexMaxLength,
      List<SequenceSpec> sequences,
      List<Line> block,
      Fixtures fixtures) {
    this(
        count, seed, locale, inject, regexMaxLength, sequences, block, fixtures, null, null,
        List.of(), List.of(), List.of());
  }

  public Config(
      int count,
      String seed,
      String locale,
      String inject,
      int regexMaxLength,
      List<SequenceSpec> sequences,
      List<Line> block,
      Fixtures fixtures,
      String mode,
      String engine,
      List<List<String>> envUniqGroups,
      List<List<String>> envDistinctGroups) {
    this(
        count, seed, locale, inject, regexMaxLength, sequences, block, fixtures, mode, engine,
        envUniqGroups, envDistinctGroups, List.of());
  }

  public Config(
      int count,
      String seed,
      String locale,
      String inject,
      int regexMaxLength,
      List<SequenceSpec> sequences,
      List<Line> block,
      Fixtures fixtures,
      String mode,
      String engine,
      List<List<String>> envUniqGroups,
      List<List<String>> envDistinctGroups,
      List<PoolSpec> pools) {
    this(
        count, seed, locale, inject, regexMaxLength, sequences, block, fixtures, mode, engine,
        envUniqGroups, envDistinctGroups, pools, List.of());
  }

  public Config(
      int count,
      String seed,
      String locale,
      String inject,
      int regexMaxLength,
      List<SequenceSpec> sequences,
      List<Line> block,
      Fixtures fixtures,
      String mode,
      String engine,
      List<List<String>> envUniqGroups,
      List<List<String>> envDistinctGroups,
      List<PoolSpec> pools,
      List<AssertSpec> asserts) {
    this.pools = List.copyOf(pools);
    this.asserts = List.copyOf(asserts);
    this.mode = mode;
    this.engine = engine;
    this.envUniqGroups = deepCopy(envUniqGroups);
    this.envDistinctGroups = deepCopy(envDistinctGroups);
    this.count = count;
    this.seed = seed;
    this.locale = locale;
    this.inject = inject;
    this.regexMaxLength = regexMaxLength;
    this.sequences = List.copyOf(sequences);
    this.block = List.copyOf(block);
    this.fixtures = fixtures;
  }

  /**
   * A copy with the runtime parameters replaced; a {@code null} argument keeps what {@code <env>}
   * declared.
   *
   * <p>Code wins over the file. A test that pins {@code seed} needs that value to hold even when
   * the config it borrowed carries a seed of its own — otherwise the override would be advice
   * rather than a setting.
   */
  public Config override(Integer newCount, String newSeed, String newLocale) {
    return new Config(
        newCount == null ? count : newCount,
        newSeed == null ? seed : newSeed,
        newLocale == null ? locale : newLocale,
        inject,
        regexMaxLength,
        sequences,
        block,
        fixtures,
        mode,
        engine,
        envUniqGroups,
        envDistinctGroups,
        pools,
        asserts);
  }

  /** Every {@code <assert>} declared in {@code <env>}. */
  public List<AssertSpec> asserts() {
    return asserts;
  }

  /** Every {@code <pool>} declared in {@code <env>}. */
  public List<PoolSpec> pools() {
    return pools;
  }

  /**
   * {@code <env mode="memory"|"disk">} — how much of a run may be held at once, or {@code null}
   * when the config does not say.
   *
   * <p>Not a choice of engine: it states the constraint and lets the router pick the fastest
   * engine that can honour it. A config asking for disk mode and using something only the
   * in-memory engine can do still produces the right data.
   */
  public String mode() {
    return mode;
  }

  /** {@code <env engine="1"|"2"|"3">} — one engine by name, overriding the router. */
  public String engine() {
    return engine;
  }

  /**
   * A copy that runs on what the caller asked for — the library's {@code engine()} and {@code
   * mode()} options. Null and null leave the config's own choice standing.
   *
   * <p>The two replace each other rather than layering, because they answer the same question at
   * different levels of detail: naming an engine says which one, naming a mode says what the run
   * may cost. Keeping the file's {@code engine="2"} alongside a caller's {@code mode="disk"} would
   * let the file win over the command line, because the router reads the engine first.
   *
   * <p>{@code mode="sequential"} stays, whatever the caller asks. It is not a cost but the order
   * the rows are computed in, and a config whose {@code prev()} lost it was told to add the
   * attribute it carries. Beside another engine the router names the two that contradict.
   */
  public Config withEngineSelection(String newEngine, String newMode) {
    if (newEngine == null && (newMode == null || inOrder())) {
      return this;
    }
    return new Config(
        count, seed, locale, inject, regexMaxLength, sequences, block, fixtures,
        newEngine == null ? newMode : inOrder() ? mode : null, newEngine,
        envUniqGroups, envDistinctGroups, pools, asserts);
  }

  /** Whether rows are computed one after another, so {@code prev()} has a row to read. */
  public boolean inOrder() {
    return mode != null && "sequential".equals(Whitespace.trim(mode));
  }

  /** A copy whose sequences are {@code newSequences} — a pool's members read as their own env. */
  public Config withSequences(List<SequenceSpec> newSequences) {
    return new Config(
        count, seed, locale, inject, regexMaxLength, newSequences, block, fixtures, mode, engine,
        envUniqGroups, envDistinctGroups, pools, asserts);
  }

  /**
   * Env-level {@code <uniq>} groups: the TUPLE of the named sequences is unique across rows.
   *
   * <p>The across-rows twin of {@link #envDistinctGroups()}, and the across-sequences twin of
   * {@code uniq="true"} on one compound. Every (first name, last name) pair distinct, say.
   */
  public List<List<String>> envUniqGroups() {
    return envUniqGroups;
  }

  /**
   * Env-level {@code <distinct>} groups: the named sequences differ from each other on each row.
   *
   * <p>Birth city and current city, drawn from the same list and meant not to coincide.
   */
  public List<List<String>> envDistinctGroups() {
    return envDistinctGroups;
  }

  private static List<List<String>> deepCopy(List<List<String>> groups) {
    if (groups == null) {
      return List.of();
    }
    List<List<String>> out = new java.util.ArrayList<>(groups.size());
    for (List<String> group : groups) {
      out.add(List.copyOf(group));
    }
    return List.copyOf(out);
  }

  public int count() {
    return count;
  }

  public String seed() {
    return seed;
  }

  public String locale() {
    return locale;
  }

  /** The {@code ${{%}}}-style marker this document uses to name a sequence inside text. */
  public String inject() {
    return inject;
  }

  /** The longest string a {@code <gen type="regex">} in this document is allowed to produce. */
  public int regexMaxLength() {
    return regexMaxLength;
  }

  public List<SequenceSpec> sequences() {
    return sequences;
  }

  public List<Line> block() {
    return block;
  }

  public Fixtures fixtures() {
    return fixtures;
  }
}
