package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.expr.Evaluate;
import io.github.nickliapin.tdc.expr.MatchKey;
import io.github.nickliapin.tdc.prng.Seekable;
import io.github.nickliapin.tdc.sequence.Pool;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.function.Predicate;
import java.util.stream.IntStream;

/** Which member of a pool a reference hands each row, alone or in a group. */
final class PoolPicks {

  private PoolPicks() {}

  /** The members a row may draw from, and what the filter read there. */
  record Eligible(List<Integer> members, String detail) {}

  /** A reference to a pool, and what its {@code filter=} asks. */
  static final class Reference {
    private final String name;
    private final String pool;
    private final Pool.Table table;
    private final String filter;
    private final List<Integer> all;
    private final String[] equality;
    private final Map<String, List<Integer>> buckets;

    Reference(
        String name, String pool, Pool.Table table, String filter, Predicate<String> isColumn) {
      this.name = name;
      this.pool = pool;
      this.table = table;
      this.filter = filter;
      this.all = IntStream.range(0, table.count()).boxed().toList();
      this.equality =
          filter.isEmpty() ? null : Pool.parseEqualityFilter(filter, table, isColumn::test);
      this.buckets = equality == null ? null : Pool.bucketByField(table, equality[0]);
    }

    /**
     * The members {@code row} may draw from: all of them, or what the filter leaves.
     *
     * @param fellows the group's references on this row, null outside a group
     */
    Eligible eligible(Map<String, String[]> columns, int row, Fellows fellows) {
      if (filter.isEmpty()) {
        return new Eligible(all, "");
      }
      if (equality != null) {
        String wanted = fellows == null ? null : fellows.text(equality[1]);
        if (wanted == null) {
          String[] driver = columns.get(equality[1]);
          wanted = driver == null || driver[row] == null ? "" : driver[row];
        }
        return new Eligible(
            buckets.getOrDefault(MatchKey.of(wanted), List.of()),
            " (" + equality[1] + "=\"" + wanted + "\")");
      }
      List<Integer> found = new ArrayList<>();
      Map<String, String> read = new LinkedHashMap<>();
      for (int m : all) {
        if (Evaluate.asCondition(filter, new MemberScope(columns, fellows, table, m, row, read))) {
          found.add(m);
        }
      }
      return new Eligible(found, Pool.rowValuesDetail(read));
    }

    /** The same. Throws when there are none. */
    List<Integer> candidates(Map<String, String[]> columns, int row, Fellows fellows) {
      Eligible eligible = eligible(columns, row, fellows);
      if (eligible.members().isEmpty()) {
        throw new IllegalStateException(
            Pool.noCandidateMessage(pool, filter, row, eligible.detail()));
      }
      return eligible.members();
    }

    /** Draw one of {@code candidates} for {@code row}, on the reference's own stream. */
    int draw(String seed, List<Integer> candidates, int row) {
      return drawOn(Pool.refStream(name), seed, candidates, row);
    }

    /**
     * The same for a group's repair: a NEW stream named for the attempt, so a reference in no group
     * produces exactly what it always did. Both names are part of the cross-language contract.
     */
    int drawAgain(String seed, List<Integer> candidates, int row, String attempt) {
      return drawOn(Pool.refStream(name) + "#" + attempt, seed, candidates, row);
    }

    private static int drawOn(String stream, String seed, List<Integer> candidates, int row) {
      int slot = Seekable.nextInt(seed, stream, row, candidates.size());
      return slot < candidates.size() ? candidates.get(slot) : 0;
    }
  }

  /**
   * The fields of a group's references, on the row being picked.
   *
   * <p>{@code filter="dept == Lead.dept"} asks for the member {@code Lead} takes on this row, and
   * while the group is being settled no column says that yet.
   */
  static final class Fellows {
    private final List<Reference> refs;

    /** The members picked so far on the row, in the order of the references. */
    private List<Integer> picks = List.of();

    Fellows(List<Reference> refs) {
      this.refs = refs;
    }

    boolean has(String column) {
      return indexOf(column) >= 0;
    }

    /** Null for a name that is no field of a reference of the group. */
    String text(String column) {
      int m = indexOf(column);
      if (m < 0) {
        return null;
      }
      int member = memberOf(m);
      return member < 0 ? "" : refs.get(m).table.columns().get(fieldOf(column)).get(member);
    }

    List<String> items(String column) {
      int m = indexOf(column);
      if (m < 0 || !refs.get(m).table.lists().containsKey(fieldOf(column))) {
        return null;
      }
      int member = memberOf(m);
      return member < 0 ? List.of() : refs.get(m).table.items(fieldOf(column), member);
    }

    private int memberOf(int m) {
      return m < picks.size() ? picks.get(m) : -1;
    }

    private static String fieldOf(String column) {
      return column.substring(column.indexOf('.') + 1);
    }

    private int indexOf(String column) {
      int dot = column.indexOf('.');
      for (int m = 0; dot > 0 && m < refs.size(); m++) {
        Reference ref = refs.get(m);
        if (column.startsWith(ref.name)
            && dot == ref.name.length()
            && ref.table.columns().containsKey(fieldOf(column))) {
          return m;
        }
      }
      return -1;
    }
  }

  /**
   * The references of a config-level group, and the rows each of them has a member on: a {@code
   * parent=} narrows them.
   */
  record Group(List<Reference> refs, List<boolean[]> masks) {

    /** The members each reference takes, by its name; -1 on a row it has none. */
    private Map<String, int[]> none(int count) {
      Map<String, int[]> out = new LinkedHashMap<>();
      for (Reference ref : refs) {
        int[] column = new int[count];
        Arrays.fill(column, -1);
        out.put(ref.name, column);
      }
      return out;
    }

    /**
     * {@code <distinct>} around two or more references to the same pool.
     *
     * <p>A record has no value of its own to compare — {@code ${{Doctor}}} is not a string — so the
     * group keeps its promise by IDENTITY: no two of its references hand one row the same member.
     * Settled here, while the members are being picked, rather than on the finished columns: a
     * column declared after the group must read the repaired value, not the one about to collide.
     *
     * <p>A collision is not retried blindly. The candidate set is known, so the member is drawn
     * again from the candidates this row has not already given away.
     */
    Map<String, int[]> distinct(Map<String, String[]> columns, int count, String seed) {
      Map<String, int[]> out = none(count);
      Fellows fellows = new Fellows(refs);
      for (int row = 0; row < count; row++) {
        List<Integer> picks = new ArrayList<>();
        fellows.picks = picks;
        for (int r = 0; r < refs.size(); r++) {
          // A row this reference does not cover prints nothing, so it takes nothing: counting it
          // would let an absent column narrow a present one.
          if (!masks.get(r)[row]) {
            picks.add(-1);
            continue;
          }
          Reference ref = refs.get(r);
          List<Integer> candidates = ref.candidates(columns, row, fellows);
          int pick = ref.draw(seed, candidates, row);
          if (picks.contains(pick)) {
            List<Integer> free = candidates.stream().filter(m -> !picks.contains(m)).toList();
            if (free.isEmpty()) {
              throw new IllegalStateException(
                  "<distinct> across sequences: row "
                      + row
                      + " has no member left for \""
                      + ref.name
                      + "\" — the sequences in this group have taken every candidate the pool "
                      + "offers. A group of "
                      + refs.size()
                      + " references needs "
                      + refs.size()
                      + " members to choose from.");
            }
            pick = ref.drawAgain(seed, free, row, "ed1");
          }
          picks.add(pick);
          out.get(ref.name)[row] = pick;
        }
      }
      return out;
    }

    /**
     * {@code <uniq>} around two or more references to the same pool: no two ROWS take the same
     * combination of members. A row that repeats an earlier one is handed other members, see {@link
     * PoolUniq}, and the fields follow for free: a field is a pure function of the member.
     */
    Map<String, int[]> uniq(Map<String, String[]> columns, int count, String seed) {
      // As for scalars: only a row where every reference is absent has no combination, and an
      // absent one stays absent on its row.
      int[] rows =
          IntStream.range(0, count)
              .filter(row -> masks.stream().anyMatch(mask -> mask[row]))
              .toArray();
      PoolUniq settled = new PoolUniq(new Combinations(this, columns, seed, rows));
      if (settled.placed() < rows.length) {
        List<String> names = refs.stream().map(ref -> ref.name).toList();
        throw new IllegalStateException(
            MemoryEngine.uniqGroupMessage(
                String.join(" × ", names), rows.length, settled.placed()));
      }
      Map<String, int[]> out = none(count);
      for (int r = 0; r < refs.size(); r++) {
        int[] column = out.get(refs.get(r).name);
        for (int k = 0; k < rows.length; k++) {
          column[rows[k]] = settled.of(k).get(r);
        }
      }
      return out;
    }
  }

  /** What each row of a {@code <uniq>} group may have. */
  private static final class Combinations implements PoolUniq.Rows {
    private final Group group;
    private final Map<String, String[]> columns;
    private final String seed;
    private final int[] rows;
    private final Fellows fellows;

    /**
     * The columns each filter names. What it lets through depends on them, and on nothing else of
     * the row.
     */
    private final List<List<String>> named;

    Combinations(Group group, Map<String, String[]> columns, String seed, int[] rows) {
      this.group = group;
      this.columns = columns;
      this.seed = seed;
      this.rows = rows;
      this.fellows = new Fellows(group.refs());
      this.named =
          group.refs().stream()
              .map(ref -> columns.keySet().stream().filter(ref.filter::contains).toList())
              .toList();
    }

    @Override
    public int count() {
      return rows.length;
    }

    @Override
    public List<Integer> draw(int k, int attempt) {
      int row = rows[k];
      List<Integer> picks = new ArrayList<>(group.refs().size());
      fellows.picks = picks;
      for (int r = 0; r < group.refs().size(); r++) {
        if (!group.masks().get(r)[row]) {
          picks.add(-1);
          continue;
        }
        Reference ref = group.refs().get(r);
        if (attempt == 0) {
          picks.add(ref.draw(seed, ref.candidates(columns, row, fellows), row));
          continue;
        }
        List<Integer> among = ref.eligible(columns, row, fellows).members();
        if (among.isEmpty()) {
          return null;
        }
        picks.add(ref.drawAgain(seed, among, row, "uq" + attempt));
      }
      return List.copyOf(picks);
    }

    @Override
    public List<List<Integer>> every(int k) {
      int row = rows[k];
      List<List<Integer>> found = List.of(List.of());
      for (int r = 0; r < group.refs().size(); r++) {
        Reference ref = group.refs().get(r);
        boolean active = group.masks().get(r)[row];
        List<List<Integer>> longer = new ArrayList<>();
        for (List<Integer> picks : found) {
          fellows.picks = picks;
          List<Integer> among =
              active ? ref.eligible(columns, row, fellows).members() : List.of(-1);
          for (int one : among) {
            List<Integer> next = new ArrayList<>(picks);
            next.add(one);
            longer.add(List.copyOf(next));
          }
        }
        found = longer;
      }
      return found;
    }

    @Override
    public Object kind(int k) {
      int row = rows[k];
      List<Object> kind = new ArrayList<>();
      for (int r = 0; r < named.size(); r++) {
        boolean active = group.masks().get(r)[row];
        kind.add(active);
        for (String name : active ? named.get(r) : List.<String>of()) {
          kind.add(columns.get(name)[row]);
          kind.add(MemoryEngine.itemsAt(columns, name, row));
        }
      }
      return kind;
    }
  }

  /**
   * A candidate member's fields first, then the row's columns.
   *
   * <p>A qualified {@code Pool.field} always means the member's field. A name that is both a field
   * and a column is refused by the validator, so this never has to guess.
   */
  private record MemberScope(
      Map<String, String[]> columns,
      Fellows fellows,
      Pool.Table table,
      int member,
      int row,
      /** The ROW columns the filter read, and what they held — see Pool.rowValuesDetail. */
      Map<String, String> read)
      implements Evaluate.Scope {

    @Override
    public boolean has(String name) {
      return field(name) != null || isFellow(name) || columns.containsKey(name);
    }

    @Override
    public String value(String name) {
      String found = field(name);
      if (found != null) {
        return found;
      }
      String value = fellows == null ? null : fellows.text(name);
      if (value == null) {
        String[] column = columns.get(name);
        if (column == null) {
          return "";
        }
        value = column[row] == null ? "" : column[row];
      }
      read.put(name, value);
      return value;
    }

    /**
     * The same places, asked for the elements. The row's column is read as text too, so that the
     * refusal for "nobody matched" can say what it held.
     */
    @Override
    public List<String> list(String name) {
      String key = fieldKey(name);
      if (table.columns().containsKey(key)) {
        return table.items(key, member);
      }
      List<String> items =
          isFellow(name) ? fellows.items(name) : MemoryEngine.itemsAt(columns, name, row);
      if (items != null) {
        value(name);
      }
      return items;
    }

    private boolean isFellow(String name) {
      return fellows != null && fellows.has(name);
    }

    private String fieldKey(String name) {
      String prefix = table.name() + ".";
      return name.startsWith(prefix) ? name.substring(prefix.length()) : name;
    }

    private String field(String name) {
      List<String> column = table.columns().get(fieldKey(name));
      if (column == null) {
        return null;
      }
      return member < column.size() ? column.get(member) : "";
    }
  }
}
