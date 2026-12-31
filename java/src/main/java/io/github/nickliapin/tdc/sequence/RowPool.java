package io.github.nickliapin.tdc.sequence;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Seekable;
import java.math.BigInteger;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Function;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * {@code <pool per="row">} — a pool built again for every row, with that row's own number of
 * members.
 *
 * <p>An order and its lines, a patient and their visits, a customer and their addresses: a record
 * that owns a list of records, each with several fields. A run-wide pool already builds such a
 * record — a member reads another pool, computes a formula, walks a date — but builds ONE table
 * for the whole run. This builds one per row, from the same body and by the same machinery, so
 * nothing a member may hold has to be learned twice.
 *
 * <p>Row r's table is drawn from {@code <seed>#pool:<Name>#<r+1>} and nothing else: no state
 * carried from the row before. That is what keeps a row seekable — row 900,000,000 builds its
 * lines without the rows before it — and so what lets the streaming engines and {@code --jobs}
 * produce the bytes the in-memory engine does.
 *
 * <p>Kept apart from the engines so that the validator and both builders read {@code count=} with
 * the same function: three spellings, and anything else is not a count.
 */
public final class RowPool {

  /** The most members one row's pool may hold. Only that row's table is in memory at a time. */
  public static final int MAX_MEMBERS = 10_000;

  private static final Pattern WHOLE = Pattern.compile("[0-9]+");
  private static final Pattern RANGE = Pattern.compile("([0-9]+)\\.\\.([0-9]+)");
  private static final Pattern NAME = Pattern.compile("[A-Za-z_][A-Za-z0-9_]*");
  private static final Pattern NUMBER_RANGE =
      Pattern.compile("S*[0-9]+S*\\.\\.S*([0-9]+)S*".replace("S", Whitespace.CLASS));

  private RowPool() {}

  /** How many members one row's table holds, as {@code count=} says it. */
  public sealed interface Count permits Fixed, Range, Column {}

  /** {@code count="3"}: every row the same number. */
  public record Fixed(int n) implements Count {}

  /** {@code count="1..4"}: each row draws its own size, both ends included. */
  public record Range(int lo, int hi) implements Count {}

  /** {@code count="Size"}: the whole number the row holds in that column. */
  public record Column(String column) implements Count {}

  /** A row whose pool cannot be sized or filled — the run-time refusals this construct has. */
  public static final class Error extends IllegalStateException {

    private static final long serialVersionUID = 1L;

    public Error(String message) {
      super(message);
    }
  }

  /**
   * True when a {@code <pool>} says how long its table lasts — {@code per=} (a row, or a column's
   * value) or {@code renew=} (until the next row where a condition holds). Without either it is
   * built once.
   */
  public static boolean declaresLifetime(Map<String, String> attrs) {
    return attrs.containsKey("per") || attrs.containsKey("renew");
  }

  /**
   * Read {@code count=} as one of the three spellings, or {@code null} when it is none of them — a
   * fraction, a range that counts down, a size past {@link #MAX_MEMBERS}, or anything that is not a
   * number and not a name. Whether a name is a column declared above is the validator's question,
   * not this one's.
   *
   * <p>Zero is a size like any other — an order with no lines — so a per-row pool, unlike a
   * run-wide one, may be empty.
   */
  public static Count parseCount(String raw) {
    String text = raw == null ? "" : Whitespace.trim(raw);
    if (WHOLE.matcher(text).matches()) {
      Integer n = bounded(text);
      return n == null ? null : new Fixed(n);
    }
    Matcher range = RANGE.matcher(text);
    if (range.matches()) {
      Integer lo = bounded(range.group(1));
      Integer hi = bounded(range.group(2));
      return lo != null && hi != null && lo <= hi ? new Range(lo, hi) : null;
    }
    return NAME.matcher(text).matches() ? new Column(text) : null;
  }

  /** A run of digits as a whole number up to the limit; {@code null} past it, however long. */
  private static Integer bounded(String digits) {
    BigInteger n = new BigInteger(digits);
    return n.compareTo(BigInteger.valueOf(MAX_MEMBERS)) <= 0 ? n.intValue() : null;
  }

  /** The seed row {@code row} (counted from 0) draws its table from. Part of the cross-language contract. */
  public static String seed(String seed, String name, int row) {
    return seed + "#pool:" + name + "#" + (row + 1);
  }

  /**
   * The seed the table of a {@code per="Day"} pool's group is drawn from: the key's value as the
   * cell prints it. Part of the cross-language contract. A {@code renew=} group uses {@link #seed}
   * of the row it started on.
   */
  public static String groupSeed(String seed, String name, String value) {
    return seed + "#pool:" + name + "#=" + value;
  }

  /**
   * How many members row {@code row} gets.
   *
   * <p>A range draws from the pool's own stream, keyed by the row, so the size of row 7 does not
   * depend on how many rows were sized before it. A column is read as it stands on that row: a
   * blank cell — {@code missing=}, a parent that skipped the row — is no members, and anything that
   * is not a whole number from 0 to the limit is refused with the row named, because guessing a
   * size would print a list nobody asked for.
   */
  public static int size(
      String name, Count count, String seed, int row, Function<String, String> cell) {
    if (count == null) {
      return 0; // the validator refused it (TDC318): every row then has none
    }
    if (count instanceof Fixed fixed) {
      return fixed.n();
    }
    if (count instanceof Range range) {
      return range.lo()
          + Seekable.nextInt(
              Pool.poolSeed(seed, name), "pool-size", row, range.hi() - range.lo() + 1);
    }
    String column = ((Column) count).column();
    String raw = cell.apply(column);
    String text = raw == null ? "" : Whitespace.trim(raw);
    if (text.isEmpty()) {
      return 0;
    }
    if (WHOLE.matcher(text).matches()) {
      Integer n = bounded(text);
      if (n != null) {
        return n;
      }
    }
    throw new Error(
        "pool \""
            + name
            + "\" on row "
            + (row + 1)
            + ": \""
            + text
            + "\" in column \""
            + column
            + "\" is not a whole number from 0 to "
            + MAX_MEMBERS
            + ".");
  }

  /**
   * The fields a per-row pool publishes, in declaration order, worked out from its body rather
   * than from a built table — a row with no members has no table to ask.
   *
   * <p>The same rule the validator declares them by: a member's own name, a compound member's
   * {@code name.field}s, and for a member drawn from a run-wide pool that pool's fields under its
   * name.
   */
  public static List<String> fields(Config.RowPoolSpec spec, Map<String, Pool.Table> pools) {
    List<String> fields = new ArrayList<>();
    for (Config.SequenceSpec member : spec.sequences()) {
      if (member.gen() != null && "pool".equals(member.gen().type())) {
        Pool.Table table = pools.get(Whitespace.trim(member.gen().attr("value", "")));
        if (table != null) {
          for (String field : table.fields()) {
            fields.add(member.name() + "." + field);
          }
        }
        continue;
      }
      fields.add(member.name());
      if (member.fields() != null) {
        for (Config.Field field : member.fields()) {
          fields.add(member.name() + "." + field.name());
        }
      }
      if (member.items() != null) {
        for (Config.Item item : member.items()) {
          if (item.field() != null) {
            fields.add(member.name() + "." + item.field().name());
          }
        }
      }
    }
    return fields;
  }

  /** The fields that can hold a list on ONE member, by the names {@link #fields} gives them. */
  public static Set<String> listFields(Config.RowPoolSpec spec, Map<String, Pool.Table> pools) {
    Set<String> lists = new HashSet<>();
    for (Config.SequenceSpec member : spec.sequences()) {
      if (member.gen() != null && "pool".equals(member.gen().type())) {
        Pool.Table table = pools.get(Whitespace.trim(member.gen().attr("value", "")));
        if (table != null) {
          for (String field : table.lists().keySet()) {
            lists.add(member.name() + "." + field);
          }
        }
        continue;
      }
      if (ListItems.specHoldsList(member)) {
        lists.add(member.name());
      }
      for (Config.Field field : Composed.fields(member)) {
        if (ListItems.separator(field.gen()) != null) {
          lists.add(member.name() + "." + field.name());
        }
      }
    }
    return lists;
  }

  /**
   * The most members a row can get: the fixed count, the top of the range, or — sized by a column
   * — the top of that column's number range when its generator says one, and the limit otherwise.
   * It spaces out {@code _item_id} and says how many rows a {@code <distinct>} of the pool is dealt
   * over at once, so an overestimate costs gaps in the keys and more work a row.
   */
  public static int maxMembers(Config.RowPoolSpec spec, List<Config.SequenceSpec> specs) {
    Count count = parseCount(spec.count());
    if (count == null) {
      return 0;
    }
    if (count instanceof Fixed fixed) {
      return fixed.n();
    }
    if (count instanceof Range range) {
      return range.hi();
    }
    String column = ((Column) count).column();
    Config.Gen sizer = null;
    for (Config.SequenceSpec s : specs) {
      if (column.equals(s.name())) {
        sizer = s.gen();
        break;
      }
    }
    String value = sizer != null && "number".equals(sizer.type()) ? sizer.attr("value", "") : "";
    Matcher top = NUMBER_RANGE.matcher(value);
    if (!top.matches()) {
      return MAX_MEMBERS;
    }
    BigInteger hi = new BigInteger(top.group(1));
    return hi.min(BigInteger.valueOf(MAX_MEMBERS)).intValue();
  }
}
