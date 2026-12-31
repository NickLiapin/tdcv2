package io.github.nickliapin.tdc.generators;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.lib.Numbers;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Random;
import io.github.nickliapin.tdc.unicode.Alphabets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.IdentityHashMap;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Function;
import java.util.function.Supplier;

/**
 * {@code <gen type="advanced_regex" .../>} — the same finite subset, plus exact shares.
 *
 * <pre>{@code (?%{70:RU;20:US;10:DE})}</pre>
 *
 * <p>Seventy per cent of the column reads {@code RU}, exactly — not "seventy per cent on
 * average". Branches are themselves full patterns, so a weighted choice can hold a weighted
 * choice.
 *
 * <p>It lives beside the plain {@code regex} generator rather than inside it, because an exact
 * share is only meaningful over a whole column. That forces a different way of generating:
 * every row is built <b>together</b>, level by level, with rows bucketed by the branch they were
 * assigned. The plain generator builds one value at a time and never has to know how many rows
 * there are.
 *
 * <p>A consequence worth stating: the two dialects consume the generator in different orders, so
 * the same pattern produces different data under {@code regex} and {@code advanced_regex}. That
 * is not a defect to be reconciled — it follows from what an exact share requires.
 */
public final class AdvancedRegexGen {

  /** Inside a weighted branch these end it, on top of the usual {@code )} and {@code |}. */
  private static final Set<String> BRANCH_STOP = Set.of(";", "}");

  public sealed interface Node {}

  record Empty() implements Node {}

  record Literal(String value) implements Node {}

  record Chars(List<String> chars) implements Node {}

  record Sequence(List<Node> parts) implements Node {}

  record Alternation(List<Node> choices) implements Node {}

  record Repeat(Node node, int min, int max) implements Node {}

  record Capture(int index, Node node, long maxLength) implements Node {}

  record Backref(int index) implements Node {}

  record Branch(double percent, Node node) {}

  /**
   * {@code weights} are the branches' shares as a deck's integer weights, worked out once per node
   * at parse time — a deck's shape is cached by its weights array, and a choice dealt in many
   * buckets or rows must not work it out again for each.
   */
  public record Weighted(List<Branch> choices, long[] weights) implements Node {}

  /**
   * One branch of {@code (?if{…})}.
   *
   * <p>{@code test} is null for the {@code *} branch, which always matches; otherwise it is the
   * capture index to read and the text it must equal.
   */
  record CondBranch(CondTest test, Node node) {}

  record CondTest(int capture, String value) {}

  /**
   * {@code (?if{sex=male:MR;sex=female:MS})} — pick a branch from what an EARLIER named group
   * produced on this row.
   *
   * <p>The one construct here that reads rather than draws. Everything else decides a row from
   * randomness alone, which is why a pattern could describe an address or an identifier but never
   * a title that agrees with a sex chosen two characters earlier.
   *
   * <p>Branches are tried in the order written and the first match wins, so a {@code *} is an
   * "otherwise" wherever it stands — and a row matching NO branch produces nothing at all, which
   * is what {@code *} exists to prevent.
   */
  record Conditional(List<CondBranch> branches) implements Node {}

  /** One row under construction: what it has so far, and what its groups captured. */
  private static final class RowState {
    final StringBuilder out = new StringBuilder();
    final Map<Integer, String> captures = new HashMap<>();

    /**
     * Every weighted branch this row was dealt, in the order it met them — kept only when a unique
     * column asks, so it can redraw the row along the SAME branches. {@code null} otherwise.
     */
    final List<Dealt> dealt;

    RowState() {
      this(null);
    }

    RowState(List<Dealt> dealt) {
      this.dealt = dealt;
    }
  }

  /**
   * One weighted decision a row was dealt. The node is compared by IDENTITY: nodes are records, so
   * two weighted choices written the same way are {@code equals}, and a row dealt the first would
   * be read as having been dealt the second.
   */
  private record Dealt(Weighted node, int branch) {}

  private AdvancedRegexGen() {}

  /**
   * Deals the branch of a weighted choice to the next row that reaches it. A column built row by
   * row hands one in, keeping a deck per choice; without one, each bucket of rows is dealt from a
   * deck of its own, keyed by a draw.
   */
  public interface Dealer {
    int deal(Weighted node);
  }

  public static List<String> generate(
      Map<String, String> attrs, int count, int documentMaxLength, Prng.Sfc32 prng) {
    int limit =
        attrs.get("regex_max_length") != null
            ? RegexGen.parseMaxLength(attrs.get("regex_max_length"))
            : documentMaxLength;
    Node root = compiled(attrs.getOrDefault("value", ""), limit);

    List<RowState> rows = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      rows.add(new RowState());
    }
    generateInto(root, rows, prng, null);

    List<String> out = new ArrayList<>(count);
    for (RowState row : rows) {
      out.add(row.out.toString());
    }
    return out;
  }

  /**
   * An {@code advanced_regex} column walked one row at a time in row order — the way a named
   * column is built on every engine.
   *
   * <p>Every draw a row makes comes from {@code rowDraw} (its own seekable stream), and every
   * weighted choice keeps a deck of its own, keyed {@code <streamId>#arx<k>} with {@code k} the
   * choice's place in the pattern, and deals its next card to the next row that REACHES it. Which
   * rows reach a choice nested under another, or under a repeat, is decided by the rows before
   * them — never by the rows after — so a longer run deals the same branches to the same rows.
   */
  public static List<String> generateDealt(
      Map<String, String> attrs,
      int count,
      int documentMaxLength,
      String seed,
      String streamId,
      java.util.function.IntFunction<Prng.Sfc32> rowDraw) {
    int limit =
        attrs.get("regex_max_length") != null
            ? RegexGen.parseMaxLength(attrs.get("regex_max_length"))
            : documentMaxLength;
    Node root = compiled(attrs.getOrDefault("value", ""), limit);
    List<RowState> rows = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      rows.add(new RowState());
    }
    dealRows(root, rows, seed, streamId, rowDraw);
    List<String> out = new ArrayList<>(count);
    for (RowState row : rows) {
      out.add(row.out.toString());
    }
    return out;
  }

  /** Fills {@code rows} one at a time, each choice dealing from its own keyed deck. */
  private static void dealRows(
      Node root,
      List<RowState> rows,
      String seed,
      String streamId,
      java.util.function.IntFunction<Prng.Sfc32> rowDraw) {
    Dealer dealer = choiceDealer(root, seed, streamId);
    for (int i = 0; i < rows.size(); i++) {
      generateInto(root, List.of(rows.get(i)), rowDraw.apply(i), dealer);
    }
  }

  /**
   * Deals every weighted choice of a pattern from a deck of its own, keyed {@code
   * <streamId>#arx<k>} with {@code k} the choice's place in the pattern: its next card goes to
   * whoever reaches it next.
   */
  private static Dealer choiceDealer(Node root, String seed, String streamId) {
    Map<Weighted, Integer> ids = new IdentityHashMap<>();
    numberWeighted(root, ids);
    Map<Weighted, Deck> decks = new IdentityHashMap<>();
    Map<Weighted, long[]> reached = new IdentityHashMap<>();
    return node -> {
      Deck deck =
          decks.computeIfAbsent(
              node,
              n ->
                  Deck.of(
                      n.weights(),
                      io.github.nickliapin.tdc.prng.Permute.key(
                          seed, streamId + "#arx" + ids.getOrDefault(n, 0))));
      long[] at = reached.computeIfAbsent(node, n -> new long[1]);
      return deck.categoryAt(at[0]++);
    };
  }

  /** Walks tried for one redraw before it answers with the value it was asked to replace. */
  private static final int WALKS_PER_REDRAW = 64;

  /**
   * One walk per element of a pattern that holds a weighted choice, handed out in the
   * order of the file so that the decks deal in it. Null for a pattern with none.
   *
   * <p>Asked a second time — {@code distinct="true"} turned the value down — a walk keeps the
   * branches the element was dealt and draws the rest afresh, as a {@code uniq="true"} column does,
   * so no share moves. A draw that leads past another choice than the element met is thrown away;
   * when none stays on the branches, the first value comes back and is turned down again.
   */
  public static Supplier<Config.ElementWalk> elementWalks(
      Map<String, String> attrs, int documentMaxLength, String seed, String streamId) {
    String pattern = attrs.getOrDefault("value", "");
    if (!hasWeightedChoice(pattern)) {
      return null;
    }
    Node root = compile(pattern, RegexGen.limitOf(attrs, documentMaxLength));
    Dealer dealer = choiceDealer(root, seed, streamId);
    Map<Weighted, Integer> ids = new IdentityHashMap<>();
    numberWeighted(root, ids);
    return () -> {
      RowState first = new RowState(new ArrayList<>());
      return new Config.ElementWalk() {
        private boolean walked;

        @Override
        public String draw(Prng.Sfc32 prng) {
          if (walked) {
            for (int walk = 0; walk < WALKS_PER_REDRAW; walk++) {
              String again = walkAlong(root, first.dealt, prng);
              if (again != null) {
                return again;
              }
            }
          } else {
            generateInto(root, List.of(first), prng, dealer);
            walked = true;
          }
          return first.out.toString();
        }

        @Override
        public String path() {
          StringBuilder path = new StringBuilder();
          for (Dealt dealt : first.dealt) {
            path.append(ids.get(dealt.node())).append('.').append(dealt.branch()).append('/');
          }
          return path.toString();
        }
      };
    };
  }

  /** Does the pattern draw anything beside its weighted choices? */
  public static boolean drawsFreely(String pattern) {
    try {
      return drawsFreely(compiled(pattern, Integer.MAX_VALUE));
    } catch (RuntimeException e) {
      return false;
    }
  }

  private static boolean drawsFreely(Node node) {
    if (node instanceof Chars c) {
      return c.chars().stream().distinct().count() > 1;
    }
    if (node instanceof Alternation a) {
      return a.choices().size() > 1 || a.choices().stream().anyMatch(AdvancedRegexGen::drawsFreely);
    }
    if (node instanceof Repeat r) {
      return r.max() > r.min() || (r.max() > 0 && drawsFreely(r.node()));
    }
    if (node instanceof Sequence s) {
      return s.parts().stream().anyMatch(AdvancedRegexGen::drawsFreely);
    }
    if (node instanceof Capture c) {
      return drawsFreely(c.node());
    }
    if (node instanceof Weighted w) {
      return w.choices().stream().anyMatch(b -> drawsFreely(b.node()));
    }
    if (node instanceof Conditional c) {
      return c.branches().stream().anyMatch(b -> drawsFreely(b.node()));
    }
    return false;
  }

  /** Can the pattern make an empty text? See {@link RegexGen#canBeEmpty}. */
  public static boolean canBeEmpty(String pattern) {
    return canBeEmpty(compiled(pattern, Integer.MAX_VALUE));
  }

  private static boolean canBeEmpty(Node node) {
    if (node instanceof Literal l) {
      return l.value().isEmpty();
    }
    if (node instanceof Sequence s) {
      return s.parts().stream().allMatch(AdvancedRegexGen::canBeEmpty);
    }
    if (node instanceof Alternation a) {
      return a.choices().stream().anyMatch(AdvancedRegexGen::canBeEmpty);
    }
    if (node instanceof Capture c) {
      return canBeEmpty(c.node());
    }
    if (node instanceof Weighted w) {
      return w.choices().stream().anyMatch(b -> b.percent() > 0 && canBeEmpty(b.node()));
    }
    if (node instanceof Conditional c) {
      // A row no branch answers for gets nothing, which is what a `*` branch prevents.
      return c.branches().stream().allMatch(b -> b.test() != null)
          || c.branches().stream().anyMatch(b -> canBeEmpty(b.node()));
    }
    if (node instanceof Repeat r) {
      return r.min() == 0 || canBeEmpty(r.node());
    }
    return node instanceof Empty || node instanceof Backref;
  }

  // Keyed the way RegexGen keys its own parse: limit, colon, pattern. Only for drawing; a planned
  // column compiles its own tree, because it tells weighted choices apart by identity.
  private static final io.github.nickliapin.tdc.lib.TextMemo<Node> COMPILED =
      new io.github.nickliapin.tdc.lib.TextMemo<>(
          key -> {
            int colon = key.indexOf(':');
            return compile(key.substring(colon + 1), Integer.parseInt(key.substring(0, colon)));
          });

  private static Node compiled(String pattern, int regexMaxLength) {
    return COMPILED.get(regexMaxLength + ":" + pattern);
  }

  public static Node compile(String pattern, int regexMaxLength) {
    Parser parser = new Parser(pattern);
    Node root = parser.parse();
    long maxLength = maxLength(root, parser.captureMaxLengths);
    if (maxLength > regexMaxLength) {
      throw new IllegalArgumentException(
          "advanced_regex can produce "
              + maxLength
              + " characters, which exceeds regex_max_length="
              + regexMaxLength);
    }
    return root;
  }

  /** Whether a pattern uses a weighted choice — the thing that needs a whole column at once. */
  public static boolean hasWeightedChoice(String pattern) {
    try {
      Parser parser = new Parser(pattern);
      parser.parse();
      return parser.weightedChoiceCount > 0;
    } catch (RuntimeException e) {
      // A malformed pattern is not this question's business; the real parse error surfaces when
      // the generator runs.
      return false;
    }
  }

  // ── generating, a level at a time across every row ───────────────────────────────────────

  private static void generateInto(
      Node node, List<RowState> rows, Prng.Sfc32 prng, Dealer deal) {
    if (rows.isEmpty()) {
      return;
    }
    if (node instanceof Empty) {
      return;
    }
    if (node instanceof Literal l) {
      for (RowState row : rows) {
        row.out.append(l.value());
      }
      return;
    }
    if (node instanceof Chars c) {
      for (RowState row : rows) {
        row.out.append(Random.pick(prng, c.chars()));
      }
      return;
    }
    if (node instanceof Sequence s) {
      for (Node part : s.parts()) {
        generateInto(part, rows, prng, deal);
      }
      return;
    }
    if (node instanceof Alternation a) {
      // Assign every row a branch first, then run each branch once over its own rows.
      List<List<RowState>> buckets = buckets(a.choices().size());
      for (RowState row : rows) {
        buckets.get(Random.nextInt(prng, 0, a.choices().size())).add(row);
      }
      for (int i = 0; i < a.choices().size(); i++) {
        if (!buckets.get(i).isEmpty()) {
          generateInto(a.choices().get(i), buckets.get(i), prng, deal);
        }
      }
      return;
    }
    if (node instanceof Repeat r) {
      int[] counts = new int[rows.size()];
      for (int i = 0; i < rows.size(); i++) {
        counts[i] = Random.nextInt(prng, r.min(), r.max() + 1);
      }
      // One pass per repetition, over the rows still repeating — so every row's first
      // repetition is drawn before any row's second.
      for (int step = 0; step < r.max(); step++) {
        List<RowState> active = new ArrayList<>();
        for (int i = 0; i < rows.size(); i++) {
          if (counts[i] > step) {
            active.add(rows.get(i));
          }
        }
        generateInto(r.node(), active, prng, deal);
      }
      return;
    }
    if (node instanceof Capture c) {
      int[] starts = new int[rows.size()];
      for (int i = 0; i < rows.size(); i++) {
        starts[i] = rows.get(i).out.length();
      }
      generateInto(c.node(), rows, prng, deal);
      for (int i = 0; i < rows.size(); i++) {
        rows.get(i).captures.put(c.index(), rows.get(i).out.substring(starts[i]));
      }
      return;
    }
    if (node instanceof Backref b) {
      for (RowState row : rows) {
        row.out.append(row.captures.getOrDefault(b.index(), ""));
      }
      return;
    }
    if (node instanceof Weighted w) {
      // Deal each row a branch, then build the branches in the order they were written. Shares
      // are a deck's: exact in every full window of rows that reach the choice, and the same for a
      // row whatever comes after it. Handed a dealer, the column is being built row by row and
      // the dealer keeps the deck; without one, this bucket is dealt from a deck keyed by a draw,
      // card i to the i-th row in it. An sfc32 draw is a 32-bit integer over 2^32, so the key is
      // that integer exactly.
      Deck deck =
          deal != null
              ? null
              : Deck.of(w.weights(), (int) (long) Math.floor(prng.next() * 4294967296.0));
      List<List<RowState>> buckets = buckets(w.choices().size());
      for (int i = 0; i < rows.size(); i++) {
        int index = deck != null ? deck.categoryAt(i) : deal.deal(w);
        buckets.get(index).add(rows.get(i));
        if (rows.get(i).dealt != null) {
          rows.get(i).dealt.add(new Dealt(w, index));
        }
      }
      for (int i = 0; i < w.choices().size(); i++) {
        if (!buckets.get(i).isEmpty()) {
          generateInto(w.choices().get(i).node(), buckets.get(i), prng, deal);
        }
      }
      return;
    }
    if (node instanceof Conditional c) {
      // Each row to the FIRST branch it passes, then the branches in the order written. Rows
      // that pass no branch are left untouched — nothing is appended — which is the only honest
      // answer when the pattern says nothing about the value the row actually holds.
      List<List<RowState>> buckets = buckets(c.branches().size());
      for (RowState row : rows) {
        for (int i = 0; i < c.branches().size(); i++) {
          CondTest test = c.branches().get(i).test();
          if (test == null
              || test.value().equals(row.captures.getOrDefault(test.capture(), ""))) {
            buckets.get(i).add(row);
            break;
          }
        }
      }
      for (int i = 0; i < c.branches().size(); i++) {
        if (!buckets.get(i).isEmpty()) {
          generateInto(c.branches().get(i).node(), buckets.get(i), prng, deal);
        }
      }
      return;
    }
    throw new IllegalStateException("advanced_regex: unhandled node " + node);
  }

  // ── uniq="true" over a pattern ─────────────────────────────────────────────────────────────

  /**
   * The most different strings a pattern can make — counted as {@link RegexGen#spaceSize} counts,
   * with a weighted choice adding its branches and a conditional adding its branches plus the
   * empty string a row that matches none contributes (unless a {@code *} branch leaves no such
   * row).
   */
  public static long spaceSize(String pattern, int regexMaxLength) {
    return space(compile(pattern, regexMaxLength), null);
  }

  /**
   * Deal a column exactly as the plain column would be dealt, remembering each row's weighted
   * branches. With a {@code seed} and {@code streamId} the rows are walked one at a time as {@link
   * #generateDealt} walks them; without, as one bucket from {@code prng}.
   */
  public static Planned plan(
      Map<String, String> attrs,
      int count,
      int documentMaxLength,
      Prng.Sfc32 prng,
      String seed,
      String streamId,
      java.util.function.IntFunction<Prng.Sfc32> rowDraw) {
    int limit = RegexGen.limitOf(attrs, documentMaxLength);
    Node root = compile(attrs.getOrDefault("value", ""), limit);
    List<RowState> rows = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      rows.add(new RowState(new ArrayList<>()));
    }
    if (seed != null && streamId != null) {
      dealRows(root, rows, seed, streamId, rowDraw);
    } else {
      generateInto(root, rows, prng, null);
    }
    return new Planned(root, rows);
  }

  /**
   * A column dealt exactly as {@link #generate} deals it, able to redraw one row without moving a
   * single exact share. See the TypeScript reference, {@code PlannedAdvancedColumn}, for the why.
   */
  public static final class Planned {
    private final Node root;
    private final List<RowState> rows;
    private final boolean spine;
    private final Map<String, List<Dealt>> first = new LinkedHashMap<>();
    private final Map<String, Long> spaces = new HashMap<>();

    /** The column as dealt — the same values {@link #generate} deals. */
    public final List<String> values;

    public final long totalSpace;

    /** One key per row; rows with the same key were dealt the same branches. */
    public final List<String> pathKeys;

    Planned(Node root, List<RowState> rows) {
      this.root = root;
      this.rows = rows;
      this.values = new ArrayList<>(rows.size());
      for (RowState row : rows) {
        values.add(row.out.toString());
      }
      this.totalSpace = space(root, null);
      Map<Weighted, Integer> ids = new IdentityHashMap<>();
      numberWeighted(root, ids);
      this.spine = onSpine(root, false);
      this.pathKeys = new ArrayList<>(rows.size());
      for (RowState row : rows) {
        StringBuilder key = new StringBuilder();
        if (spine) {
          for (Dealt d : row.dealt) {
            if (key.length() > 0) {
              key.append('/');
            }
            key.append(ids.get(d.node())).append('.').append(d.branch());
          }
        }
        String k = key.toString();
        pathKeys.add(k);
        first.putIfAbsent(k, row.dealt);
      }
    }

    /** The strings a path can make, or {@code null} when the shares cannot be counted apart. */
    public Long pathSpace(String key) {
      if (!spine) {
        return null;
      }
      return spaces.computeIfAbsent(
          key,
          k -> {
            Map<Weighted, Integer> along = new IdentityHashMap<>();
            for (Dealt d : first.getOrDefault(k, List.of())) {
              along.put(d.node(), d.branch());
            }
            return space(root, along);
          });
    }

    /** {@code 70% (branch 1 of 2)}, joined by {@code →}, for a refusal. */
    public String describePath(String key) {
      // Empty where the shares are not counted apart: every row is then in one group, and naming
      // the branches its first row happened to take would describe a share nobody is held to.
      if (!spine) {
        return "";
      }
      List<String> parts = new ArrayList<>();
      for (Dealt d : first.getOrDefault(key, List.of())) {
        parts.add(
            Numbers.toText(d.node().choices().get(d.branch()).percent())
                + "% (branch " + (d.branch() + 1) + " of " + d.node().choices().size() + ")");
      }
      return String.join(" → ", parts);
    }

    /** One more value for {@code row} along its dealt branches, or {@code null} if it strayed. */
    public String redraw(int row, Prng.Sfc32 prng) {
      return walkAlong(root, rows.get(row).dealt, prng);
    }
  }

  /**
   * One more value along the branches in {@code dealt}, or {@code null} when a draw led the walk
   * off them.
   */
  private static String walkAlong(Node root, List<Dealt> dealt, Prng.Sfc32 prng) {
    RowState fresh = new RowState();
    int[] cursor = {0};
    if (!drawAlong(root, fresh, dealt, cursor, prng)) {
      return null;
    }
    return cursor[0] == dealt.size() ? fresh.out.toString() : null;
  }

  /**
   * One row walked as {@link #generateInto} walks a bucket of one — except that a weighted choice
   * takes the branch the row was dealt. {@code false} as soon as it meets a weighted choice the
   * row did not meet at this point the first time.
   */
  private static boolean drawAlong(
      Node node, RowState row, List<Dealt> dealt, int[] cursor, Prng.Sfc32 prng) {
    if (node instanceof Empty) {
      return true;
    }
    if (node instanceof Literal l) {
      row.out.append(l.value());
      return true;
    }
    if (node instanceof Chars c) {
      row.out.append(Random.pick(prng, c.chars()));
      return true;
    }
    if (node instanceof Sequence s) {
      for (Node part : s.parts()) {
        if (!drawAlong(part, row, dealt, cursor, prng)) {
          return false;
        }
      }
      return true;
    }
    if (node instanceof Alternation a) {
      Node choice = a.choices().get(Random.nextInt(prng, 0, a.choices().size()));
      return drawAlong(choice, row, dealt, cursor, prng);
    }
    if (node instanceof Repeat r) {
      int times = Random.nextInt(prng, r.min(), r.max() + 1);
      for (int step = 0; step < times; step++) {
        if (!drawAlong(r.node(), row, dealt, cursor, prng)) {
          return false;
        }
      }
      return true;
    }
    if (node instanceof Capture c) {
      int start = row.out.length();
      if (!drawAlong(c.node(), row, dealt, cursor, prng)) {
        return false;
      }
      row.captures.put(c.index(), row.out.substring(start));
      return true;
    }
    if (node instanceof Backref b) {
      row.out.append(row.captures.getOrDefault(b.index(), ""));
      return true;
    }
    if (node instanceof Weighted w) {
      int at = cursor[0];
      if (at >= dealt.size() || dealt.get(at).node() != w) {
        return false;
      }
      cursor[0] = at + 1;
      return drawAlong(w.choices().get(dealt.get(at).branch()).node(), row, dealt, cursor, prng);
    }
    if (node instanceof Conditional c) {
      for (CondBranch branch : c.branches()) {
        CondTest test = branch.test();
        if (test == null || test.value().equals(row.captures.getOrDefault(test.capture(), ""))) {
          return drawAlong(branch.node(), row, dealt, cursor, prng);
        }
      }
      return true;
    }
    throw new IllegalStateException("advanced_regex: unhandled node " + node);
  }

  private static void numberWeighted(Node node, Map<Weighted, Integer> ids) {
    if (node instanceof Sequence s) {
      for (Node part : s.parts()) {
        numberWeighted(part, ids);
      }
    } else if (node instanceof Alternation a) {
      for (Node choice : a.choices()) {
        numberWeighted(choice, ids);
      }
    } else if (node instanceof Repeat r) {
      numberWeighted(r.node(), ids);
    } else if (node instanceof Capture c) {
      numberWeighted(c.node(), ids);
    } else if (node instanceof Weighted w) {
      ids.put(w, ids.size());
      for (Branch b : w.choices()) {
        numberWeighted(b.node(), ids);
      }
    } else if (node instanceof Conditional c) {
      for (CondBranch b : c.branches()) {
        numberWeighted(b.node(), ids);
      }
    }
  }

  /** Every weighted choice passed exactly once by each row reaching its parent. */
  private static boolean onSpine(Node node, boolean underDraw) {
    if (node instanceof Weighted w) {
      if (underDraw) {
        return false;
      }
      for (Branch b : w.choices()) {
        if (!onSpine(b.node(), false)) {
          return false;
        }
      }
      return true;
    }
    if (node instanceof Sequence s) {
      for (Node part : s.parts()) {
        if (!onSpine(part, underDraw)) {
          return false;
        }
      }
      return true;
    }
    if (node instanceof Capture c) {
      return onSpine(c.node(), underDraw);
    }
    if (node instanceof Alternation a) {
      for (Node choice : a.choices()) {
        if (!onSpine(choice, true)) {
          return false;
        }
      }
      return true;
    }
    if (node instanceof Repeat r) {
      return onSpine(r.node(), true);
    }
    if (node instanceof Conditional c) {
      for (CondBranch b : c.branches()) {
        if (!onSpine(b.node(), true)) {
          return false;
        }
      }
      return true;
    }
    return true;
  }

  private static long times(long a, long b) {
    if (a == 0 || b == 0) {
      return 0;
    }
    return a > RegexGen.SPACE_CAP / b ? RegexGen.SPACE_CAP : Math.min(a * b, RegexGen.SPACE_CAP);
  }

  private static long plus(long a, long b) {
    return Math.min(a + b, RegexGen.SPACE_CAP);
  }

  /** Strings {@code node} can make — along {@code along}'s branches where it names a weighted choice. */
  private static long space(Node node, Map<Weighted, Integer> along) {
    if (node instanceof Empty || node instanceof Literal || node instanceof Backref) {
      return 1;
    }
    if (node instanceof Chars c) {
      return new java.util.HashSet<>(c.chars()).size();
    }
    if (node instanceof Sequence s) {
      long total = 1;
      for (Node part : s.parts()) {
        total = times(total, space(part, along));
      }
      return total;
    }
    if (node instanceof Alternation a) {
      long total = 0;
      for (Node choice : a.choices()) {
        total = plus(total, space(choice, along));
      }
      return total;
    }
    if (node instanceof Capture c) {
      return space(c.node(), along);
    }
    if (node instanceof Repeat r) {
      long inner = space(r.node(), along);
      long term = 1;
      for (int i = 0; i < r.min(); i++) {
        term = times(term, inner);
      }
      long total = 0;
      for (int i = r.min(); i <= r.max(); i++) {
        total = plus(total, term);
        term = times(term, inner);
      }
      return total;
    }
    if (node instanceof Weighted w) {
      if (along != null && along.containsKey(w)) {
        return space(w.choices().get(along.get(w)).node(), along);
      }
      long total = 0;
      for (Branch b : w.choices()) {
        total = plus(total, space(b.node(), along));
      }
      return total;
    }
    if (node instanceof Conditional c) {
      long total = 0;
      boolean catchAll = false;
      for (CondBranch b : c.branches()) {
        total = plus(total, space(b.node(), along));
        catchAll |= b.test() == null;
      }
      // A row that matches no branch appends nothing: one more outcome, unless `*` catches it.
      return catchAll ? total : plus(total, 1);
    }
    throw new IllegalStateException("advanced_regex: unhandled node " + node);
  }

  private static List<List<RowState>> buckets(int size) {
    List<List<RowState>> out = new ArrayList<>(size);
    for (int i = 0; i < size; i++) {
      out.add(new ArrayList<>());
    }
    return out;
  }

  private static long maxLength(Node node, Map<Integer, Long> captureMaxLengths) {
    if (node instanceof Empty) {
      return 0;
    }
    if (node instanceof Literal || node instanceof Chars) {
      return 1;
    }
    if (node instanceof Sequence s) {
      long total = 0;
      for (Node part : s.parts()) {
        total = guard(total + maxLength(part, captureMaxLengths));
      }
      return total;
    }
    if (node instanceof Alternation a) {
      long best = 0;
      for (Node choice : a.choices()) {
        best = Math.max(best, maxLength(choice, captureMaxLengths));
      }
      return best;
    }
    if (node instanceof Repeat r) {
      return guard(maxLength(r.node(), captureMaxLengths) * r.max());
    }
    if (node instanceof Capture c) {
      return c.maxLength();
    }
    if (node instanceof Backref b) {
      return captureMaxLengths.getOrDefault(b.index(), 0L);
    }
    if (node instanceof Weighted w) {
      long best = 0;
      for (Branch branch : w.choices()) {
        best = Math.max(best, maxLength(branch.node(), captureMaxLengths));
      }
      return best;
    }
    if (node instanceof Conditional c) {
      // The longest branch: a row takes exactly one of them, so the widest the conditional can
      // be is the widest branch — never their sum.
      long best = 0;
      for (CondBranch branch : c.branches()) {
        best = Math.max(best, maxLength(branch.node(), captureMaxLengths));
      }
      return best;
    }
    throw new IllegalStateException("advanced_regex: unhandled node " + node);
  }

  private static long guard(long value) {
    if (value < 0 || value > Integer.MAX_VALUE) {
      throw new IllegalArgumentException("advanced_regex: maximum length is too large");
    }
    return value;
  }

  // ── parsing ──────────────────────────────────────────────────────────────────────────────

  static final class Parser {
    /**
     * The pattern by character, not by UTF-16 unit: 😀 is one of them, to a class and a quantifier.
     */
    private final List<String> chars;
    private int pos;
    private int openGroups;
    private int captureCount;
    private int closedCaptureCount;
    int weightedChoiceCount;
    final Map<Integer, Long> captureMaxLengths = new HashMap<>();
    /**
     * {@code (?<name>…)} → its capture index, filled as each named group CLOSES.
     *
     * <p>Closing rather than opening, so {@code (?<a>(?if{a=x:y}))} cannot read the group it is
     * inside: at that point the group has produced nothing, and the condition would compare
     * against the empty string on every row.
     */
    private final Map<String, Integer> groupNames = new HashMap<>();

    /**
     * Every name written down, closed or not. The map above only learns a name when its group
     * closes, so checking THAT for a repeat misses the nested spelling — {@code (?<a>(?<a>x))} —
     * where the inner group closes first and the outer then overwrites it. Which of the two
     * {@code (?if{a=…})} reads would be decided by parse order, so both spellings are refused
     * here instead.
     */
    private final Set<String> declaredNames = new LinkedHashSet<>();

    Parser(String pattern) {
      this.chars = RegexEscape.characters(pattern);
    }

    Node parse() {
      Node node = alternation(Set.of());
      if (!atEnd()) {
        throw error("unexpected \"" + peek() + "\"");
      }
      return node;
    }

    private Node alternation(Set<String> stop) {
      List<Node> choices = new ArrayList<>();
      choices.add(sequence(stop));
      while ("|".equals(peek())) {
        pos++;
        choices.add(sequence(stop));
      }
      return choices.size() == 1 ? choices.get(0) : new Alternation(List.copyOf(choices));
    }

    private Node sequence(Set<String> stop) {
      List<Node> parts = new ArrayList<>();
      while (!atEnd()) {
        String ch = peek();
        if (")".equals(ch) || "|".equals(ch) || stop.contains(ch)) {
          break;
        }
        parts.add(repeatedAtom());
      }
      if (parts.isEmpty()) {
        return new Empty();
      }
      return parts.size() == 1 ? parts.get(0) : new Sequence(List.copyOf(parts));
    }

    private Node repeatedAtom() {
      Node atom = atom();
      String ch = peek();
      if (ch == null) {
        return atom;
      }
      switch (ch) {
        case "?":
          pos++;
          return finishRepeat(atom, 0, 1);
        case "*":
          throw error("unbounded \"*\" quantifier is not allowed; use \"{0,n}\"");
        case "+":
          throw error("unbounded \"+\" quantifier is not allowed; use \"{1,n}\"");
        case "{":
          return boundedRepeat(atom);
        default:
          return atom;
      }
    }

    private Node finishRepeat(Node node, int min, int max) {
      if (max < min) {
        throw error("invalid quantifier bounds {" + min + "," + max + "}");
      }
      String next = peek();
      if ("?".equals(next)) {
        throw error("lazy quantifiers are not supported");
      }
      if ("*".equals(next) || "+".equals(next) || "{".equals(next)) {
        throw error("stacked quantifiers are not supported");
      }
      return new Repeat(node, min, max);
    }

    private Node boundedRepeat(Node node) {
      expect("{");
      String minText = digits();
      if (minText.isEmpty()) {
        throw error("quantifier must start with a number");
      }
      int min = safeInt(minText);
      if ("}".equals(peek())) {
        pos++;
        return finishRepeat(node, min, min);
      }
      expect(",");
      String maxText = digits();
      if (maxText.isEmpty()) {
        throw error("unbounded \"{n,}\" quantifier is not allowed; use \"{n,m}\"");
      }
      int max = safeInt(maxText);
      expect("}");
      return finishRepeat(node, min, max);
    }

    private Node atom() {
      String ch = peek();
      if (ch == null) {
        return new Empty();
      }
      switch (ch) {
        case "(":
          if (openGroups == RegexGen.MAX_GROUP_NESTING) {
            throw error("groups nest deeper than " + RegexGen.MAX_GROUP_NESTING + " levels");
          }
          openGroups++;
          Node group = group();
          openGroups--;
          return group;
        case "[":
          return charClass();
        case "\\":
          return escape();
        case ".":
          pos++;
          return chars(RegexGen.PRINTABLE_ASCII);
        case "^":
        case "$":
          pos++;
          return new Empty();
        case "*":
        case "+":
        case "?":
        case "{":
          throw error("quantifier \"" + ch + "\" has no target");
        default:
          pos++;
          return new Literal(ch);
      }
    }

    private Node group() {
      expect("(");
      if ("?".equals(peek()) && startsHere("?%{")) {
        pos += 3;
        Node node = weightedChoice();
        expect(")");
        return node;
      }
      if ("?".equals(peek()) && startsHere("?if{")) {
        pos += 4;
        Node node = conditional();
        expect(")");
        return node;
      }

      boolean capturing = true;
      String name = null;
      if ("?".equals(peek())) {
        if (startsHere("?:")) {
          pos += 2;
          capturing = false;
        } else if (startsHere("?<") && !isLookbehind()) {
          pos += 2;
          name = groupName();
        } else {
          throw error(
              "this group is not supported — advanced_regex has (?:…), (?<name>…), (?%{…}) "
                  + "and (?if{…}). Lookaround and numbered conditionals decide what a pattern "
                  + "MATCHES, and nothing here is matching anything");
        }
      }

      int index = 0;
      if (capturing) {
        index = ++captureCount;
      }
      Node node = alternation(Set.of());
      expect(")");
      if (!capturing) {
        return node;
      }
      closedCaptureCount = Math.max(closedCaptureCount, index);
      long groupMax = maxLength(node, captureMaxLengths);
      captureMaxLengths.put(index, groupMax);
      if (name != null) {
        groupNames.put(name, index);
      }
      return new Capture(index, node, groupMax);
    }

    /** {@code (?<=…)} and {@code (?<!…)} are LOOKBEHIND, not a group called "=" or "!". */
    private boolean isLookbehind() {
      return startsHere("?<=") || startsHere("?<!");
    }

    /** The {@code name} of {@code (?<name>…)}, up to the closing {@code >}. */
    private String groupName() {
      int start = pos;
      while (!atEnd() && !">".equals(peek())) {
        pos++;
      }
      String name = textFrom(start);
      expect(">");
      if (name.isEmpty()) {
        throw error("a named group needs a name: (?<sex>…)");
      }
      if (!name.matches("[A-Za-z_][A-Za-z0-9_]*")) {
        throw error(
            "group name \"" + name + "\" must start with a letter or \"_\" and hold only "
                + "letters, digits and \"_\"");
      }
      // Two groups under one name would make `(?if{name=…})` a coin toss between them, decided
      // by whichever the parser happened to record last.
      if (declaredNames.contains(name)) {
        throw error("group name \"" + name + "\" is already used");
      }
      declaredNames.add(name);
      return name;
    }

    /**
     * {@code ?if{sex=male:MR;sex=female:MS}} — the {@code (?if{} is already consumed.
     *
     * <p>Each branch is a full pattern, so weighted choices and further conditionals nest inside
     * them exactly as they do inside a weighted branch.
     */
    private Node conditional() {
      List<CondBranch> branches = new ArrayList<>();
      while (!atEnd()) {
        skipSpaces();
        if ("}".equals(peek())) {
          throw error("conditional must contain at least one branch");
        }
        CondTest test = conditionalTest();
        Node node = alternation(BRANCH_STOP);
        branches.add(new CondBranch(test, node));

        String ch = peek();
        if (";".equals(ch)) {
          pos++;
          continue;
        }
        if ("}".equals(ch)) {
          pos++;
          return new Conditional(branches);
        }
        throw error("expected \";\" or \"}\" in conditional");
      }
      throw error("unterminated conditional");
    }

    /** {@code name=value} before a branch's {@code :}, or {@code *} for the branch that always matches. */
    private CondTest conditionalTest() {
      int start = pos;
      while (!atEnd() && !":".equals(peek()) && !"}".equals(peek())) {
        pos++;
      }
      String raw = textFrom(start);
      expect(":");
      if ("*".equals(raw)) {
        return null;
      }
      int split = raw.indexOf('=');
      if (split < 0) {
        throw error(
            "conditional branch \"" + raw + "\" must read a group: name=value, or \"*\" for "
                + "every other row");
      }
      String name = Whitespace.trim(raw.substring(0, split));
      Integer capture = groupNames.get(name);
      if (capture == null) {
        // Declared LATER is the same as not declared at all here: the pattern is generated left
        // to right, so a group further along has produced nothing to compare against and the
        // branch could never be taken.
        throw error(
            "conditional reads \"" + name + "\", which no (?<" + name + ">…) group before it "
                + "declares");
      }
      return new CondTest(capture, raw.substring(split + 1));
    }

    private Node weightedChoice() {
      List<Branch> choices = new ArrayList<>();
      while (!atEnd()) {
        skipSpaces();
        if ("}".equals(peek())) {
          throw error("weighted choice must contain at least one branch");
        }
        double percent = weight();
        skipSpaces();
        expect(":");
        Node node = alternation(BRANCH_STOP);
        choices.add(new Branch(percent, node));

        String ch = peek();
        if (";".equals(ch)) {
          pos++;
          continue;
        }
        if ("}".equals(ch)) {
          pos++;
          double sum = 0;
          for (Branch branch : choices) {
            sum += branch.percent();
          }
          if (Math.abs(sum - 100) > 0.0001) {
            // Through the shared number-to-text, not Java's own: `String.valueOf(70.0)` prints
            // the trailing `.0`, so the refusal said the pattern asks for `70.0` where it asks
            // for `70` — the number in a message about a number has to be the one that was
            // written.
            throw error(
                "weighted choice percentages sum to "
                    + io.github.nickliapin.tdc.lib.Numbers.toText(sum)
                    + ", expected 100");
          }
          weightedChoiceCount++;
          double[] percents = new double[choices.size()];
          for (int i = 0; i < percents.length; i++) {
            percents[i] = choices.get(i).percent();
          }
          return new Weighted(List.copyOf(choices), Deck.decimalWeights(percents));
        }
        throw error("expected \";\" or \"}\" in weighted choice");
      }
      throw error("unterminated weighted choice");
    }

    private double weight() {
      int start = pos;
      while (!atEnd() && (RegexGen.isDigit(peek()) || ".".equals(peek()))) {
        pos++;
      }
      String raw = textFrom(start);
      double value;
      try {
        value = Double.parseDouble(raw);
      } catch (NumberFormatException e) {
        throw error("invalid weighted choice percent \"" + raw + "\"");
      }
      if (raw.isEmpty() || !Double.isFinite(value) || value < 0) {
        throw error("invalid weighted choice percent \"" + raw + "\"");
      }
      return value;
    }

    private Node charClass() {
      expect("[");
      boolean negated = "^".equals(peek());
      if (negated) {
        pos++;
      }

      List<String> collected = new ArrayList<>();
      boolean sawAtom = false;
      while (!atEnd() && !"]".equals(peek())) {
        sawAtom = true;
        ClassAtom start = classAtom();
        if ("-".equals(peek()) && peekNext() != null && !"]".equals(peekNext())) {
          pos++;
          ClassAtom end = classAtom();
          if (start.single == null || end.single == null) {
            throw error("character class ranges must use single-character endpoints");
          }
          int lo = start.single.codePointAt(0);
          int hi = end.single.codePointAt(0);
          if (lo > hi) {
            throw error("invalid character range \"" + start.single + "-" + end.single + "\"");
          }
          collected.addAll(Alphabets.between(lo, hi));
        } else {
          collected.addAll(start.chars);
        }
      }

      expect("]");
      if (!sawAtom) {
        throw error("empty character classes are not supported");
      }

      Set<String> unique = new LinkedHashSet<>(collected);
      List<String> finalChars;
      if (negated) {
        finalChars = new ArrayList<>();
        for (String ch : RegexGen.PRINTABLE_ASCII) {
          if (!unique.contains(ch)) {
            finalChars.add(ch);
          }
        }
      } else {
        finalChars = new ArrayList<>(unique);
      }
      if (finalChars.isEmpty()) {
        throw error("character class has no available characters");
      }
      return chars(finalChars);
    }

    private record ClassAtom(List<String> chars, String single) {}

    private ClassAtom classAtom() {
      String ch = peek();
      if (ch == null) {
        throw error("unterminated character class");
      }
      if ("\\".equals(ch)) {
        return classEscape();
      }
      pos++;
      return new ClassAtom(List.of(ch), ch);
    }

    private ClassAtom classEscape() {
      expect("\\");
      String ch = escapedChar();
      switch (ch) {
        case "d":
          return new ClassAtom(RegexGen.DIGITS, null);
        case "D":
          return new ClassAtom(RegexGen.inverse(RegexGen.DIGITS), null);
        case "w":
          return new ClassAtom(RegexGen.WORD, null);
        case "W":
          return new ClassAtom(RegexGen.inverse(RegexGen.WORD), null);
        case "s":
          return new ClassAtom(RegexGen.SPACES, null);
        case "S":
          return new ClassAtom(RegexGen.inverse(RegexGen.SPACES), null);
        case "a":
          return new ClassAtom(namedAlphabet(), null);
        case "n":
        case "r":
          throw error("multiline escapes are not supported");
        case "t":
          return new ClassAtom(List.of("\t"), "\t");
        case "p":
        case "P":
          throw error("Unicode property classes are not supported");
        case "x":
        case "u":
          {
            String code = RegexEscape.hexEscape(ch, this::nextRaw, this::error);
            return new ClassAtom(List.of(code), code);
          }
        default:
          {
            String literal = RegexEscape.escapedLiteral(ch, this::error);
            return new ClassAtom(List.of(literal), literal);
          }
      }
    }

    private Node escape() {
      expect("\\");
      String ch = escapedChar();
      if (RegexGen.isDigit(ch)) {
        String indexText = ch + digits();
        int index = safeInt(indexText);
        if (index <= 0 || index > closedCaptureCount) {
          throw error(
              "backreference \"\\" + indexText + "\" points to a group that is not generated yet");
        }
        return new Backref(index);
      }
      switch (ch) {
        case "k":
          return namedBackref();
        case "d":
          return chars(RegexGen.DIGITS);
        case "D":
          return chars(RegexGen.inverse(RegexGen.DIGITS));
        case "w":
          return chars(RegexGen.WORD);
        case "W":
          return chars(RegexGen.inverse(RegexGen.WORD));
        case "s":
          return chars(RegexGen.SPACES);
        case "S":
          return chars(RegexGen.inverse(RegexGen.SPACES));
        case "a":
          return chars(namedAlphabet());
        case "n":
        case "r":
          throw error("multiline escapes are not supported");
        case "t":
          return new Literal("\t");
        case "p":
        case "P":
          throw error("Unicode property classes are not supported");
        case "x":
        case "u":
          return new Literal(RegexEscape.hexEscape(ch, this::nextRaw, this::error));
        default:
          return new Literal(RegexEscape.escapedLiteral(ch, this::error));
      }
    }

    /**
     * {@code \k<area>} — the {@code \k} is already consumed.
     *
     * <p>Missing until now, and missing SILENTLY: {@code \k} fell to the {@code default} arm,
     * which returns the letter as a literal, so {@code (?<a>[A-Z]{2})-\k<a>} produced
     * {@code RI-k<a>} while {@code type="regex"} produced {@code RI-RI} from the same pattern and
     * seed. A value that looks plausible, passes every format check and reaches the file is the
     * worst way for a generator to be wrong, and this was the only construct here that failed
     * that way — a numbered {@code \1} already worked, and every other unsupported construct is
     * refused by name.
     *
     * <p>The {@code default} arm is not at fault and is left alone: "an unknown escape is the
     * character itself" is a deliberate rule shared with {@code regex} ({@code \q} is {@code q}
     * in both). {@code \k} simply inherited it instead of reaching a branch of its own.
     *
     * <p>{@code groupNames} is keyed on the group CLOSING, so it already carries the rule this
     * needs: a name further along the pattern has produced nothing to repeat.
     */
    private Node namedBackref() {
      if (!"<".equals(peek())) {
        throw error("a named backreference is written \"\\k<area>\"");
      }
      pos++;
      int start = pos;
      while (!atEnd() && !">".equals(peek())) {
        pos++;
      }
      String name = textFrom(start);
      expect(">");
      Integer index = groupNames.get(name);
      if (index == null) {
        throw error(
            "named backreference \"\\k<"
                + name
                + ">\" points to a group that is not generated yet");
      }
      return new Backref(index);
    }

    private List<String> namedAlphabet() {
      // `\a` on its own is a letter with a backslash, and is refused as every other one is.
      if (!"{".equals(peek())) {
        RegexEscape.escapedLiteral("a", this::error);
      }
      expect("{");
      StringBuilder name = new StringBuilder();
      while (!atEnd() && !"}".equals(peek())) {
        name.append(peek());
        pos++;
      }
      expect("}");
      if (name.length() == 0) {
        throw error("alphabet escape \"\\a{...}\" requires a non-empty name");
      }
      if (!name.toString().matches("^[A-Za-z0-9._-]+$")) {
        throw error("invalid alphabet name \"" + name + "\"");
      }
      List<String> resolved = Alphabets.chars(name.toString());
      if (resolved == null) {
        throw error("unknown alphabet \"" + name + "\"");
      }
      return resolved;
    }

    /** One character of the pattern, consumed — null at the end. */
    private String nextRaw() {
      String ch = peek();
      if (ch != null) {
        pos++;
      }
      return ch;
    }

    private String escapedChar() {
      String ch = peek();
      if (ch == null) {
        throw error("dangling escape at end of pattern");
      }
      pos++;
      return ch;
    }

    private String digits() {
      StringBuilder out = new StringBuilder();
      while (!atEnd() && RegexGen.isDigit(peek())) {
        out.append(peek());
        pos++;
      }
      return out.toString();
    }

    private void skipSpaces() {
      while (" ".equals(peek()) || "\t".equals(peek())) {
        pos++;
      }
    }

    private void expect(String expected) {
      String actual = peek();
      if (!expected.equals(actual)) {
        throw error(
            "expected \""
                + expected
                + "\" but found \""
                + (actual == null ? "end of pattern" : actual)
                + "\"");
      }
      pos++;
    }

    private boolean startsHere(String text) {
      return RegexEscape.standsAt(chars, pos, text);
    }

    private String textFrom(int start) {
      return String.join("", chars.subList(start, pos));
    }

    private boolean atEnd() {
      return pos >= chars.size();
    }

    private String peek() {
      return atEnd() ? null : chars.get(pos);
    }

    private String peekNext() {
      return pos + 1 >= chars.size() ? null : chars.get(pos + 1);
    }

    private int safeInt(String text) {
      try {
        int value = Integer.parseInt(text);
        if (value < 0) {
          throw error("invalid quantifier number \"" + text + "\"");
        }
        return value;
      } catch (NumberFormatException e) {
        throw error("invalid quantifier number \"" + text + "\"");
      }
    }

    private IllegalArgumentException error(String message) {
      return new IllegalArgumentException("advanced_regex: " + message + " at offset " + pos);
    }
  }

  private static Node chars(List<String> values) {
    return new Chars(List.copyOf(new LinkedHashSet<>(values)));
  }
}
