package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.sequence.Composed;
import io.github.nickliapin.tdc.sequence.DistinctRepair;
import io.github.nickliapin.tdc.sequence.DistinctRepair.Firmness;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Function;
import java.util.function.IntFunction;
import java.util.function.IntPredicate;
import java.util.function.IntUnaryOperator;
import java.util.function.Predicate;
import java.util.function.UnaryOperator;

/**
 * What a config-level {@code <distinct>} and a {@code <uniq>} need to know of a member to draw its
 * cell again.
 *
 * <p>Every engine and both kinds of group ask the same questions — may this cell be drawn again, on
 * which stream, held to which case — so they are answered here, once.
 */
final class GroupMembers {

  private GroupMembers() {}

  /** The cell of a row drawn again, on the stream {@code tag} names. */
  interface Redraw {

    /**
     * @param keep holds the cell to the case, or to the length group, the row was dealt, so that
     *     the redraw moves no share
     */
    SettledCells.Drawn at(int row, String tag, boolean keep);
  }

  /** One fresh value for a sequence of any shape, on one row and off the stream of this name. */
  interface Drawing {
    SettledCells.Drawn cell(Config.SequenceSpec spec, String stream, int row, Integer pick);
  }

  /**
   * One member of a group: its column, and how a cell of it is drawn again.
   *
   * @param at the column as it stood before the group; null on a row without a value
   * @param missed is this text what {@code missing=} leaves in its cell?
   * @param pickAt the case, or the length group, a row was dealt; null when it was dealt none
   * @param freeAt may a {@code <uniq>} draw this cell again?
   */
  record Member(
      String name,
      Config.SequenceSpec spec,
      IntFunction<String> at,
      Predicate<String> missed,
      IntFunction<Integer> pickAt,
      IntFunction<Firmness> firmnessAt,
      IntPredicate freeAt,
      Redraw redraw) {}

  /**
   * The members of {@code group} that have a column, in the order of the config.
   *
   * @param columnOf the columns a redraw reads, the members' own among them; null for a name that
   *     is no column
   */
  static List<Member> of(
      List<String> group,
      Map<String, Config.SequenceSpec> byName,
      Function<String, IntFunction<String>> columnOf,
      String inject,
      DistinctShares.Lists lists,
      Function<Config.SequenceSpec, IntFunction<Integer>> picksOf,
      Drawing drawing) {
    List<Config.SequenceSpec> fellows =
        group.stream().filter(byName::containsKey).map(byName::get).toList();
    Set<String> read = DistinctShares.readByFellows(fellows, inject);
    List<Member> members = new ArrayList<>();
    for (String name : group) {
      Config.SequenceSpec spec = byName.get(name);
      IntFunction<String> column = columnOf.apply(name);
      if (spec == null || column == null || !Composed.isScalar(spec)) {
        continue;
      }
      DistinctShares.Stands stands = DistinctShares.standsOf(spec, read.contains(name), lists);
      DistinctShares.Free free = DistinctShares.freeToRedraw(spec, read.contains(name), lists);
      IntFunction<UnaryOperator<String>> subjectsAt =
          row ->
              other -> {
                IntFunction<String> subject = columnOf.apply(other);
                return subject == null ? "" : textOf(subject.apply(row));
              };
      IntFunction<Integer> picks = picksOf.apply(spec);
      IntFunction<Integer> pickAt = row -> column.apply(row) == null ? null : picks.apply(row);
      members.add(
          new Member(
              name,
              spec,
              column,
              DistinctRepair.missingTextOf(DistinctRepair.cellGens(spec)),
              pickAt,
              row -> stands.at(pickAt.apply(row), subjectsAt.apply(row)),
              row -> free.at(pickAt.apply(row), subjectsAt.apply(row)),
              (row, tag, keep) ->
                  drawing.cell(spec, name + "#" + tag, row, keep ? pickAt.apply(row) : null)));
    }
    return members;
  }

  /**
   * One field of a record, on the rows the record has: how a cell of it is drawn again.
   *
   * @param free may a {@code uniq="true"} draw its cells again?
   * @param pickAt by the place among the record's rows, as in {@link #redraw}
   */
  record RecordField(
      String name,
      Predicate<String> missed,
      Firmness firmness,
      boolean free,
      IntFunction<Integer> pickAt,
      Redraw redraw,
      boolean flagged) {}

  /**
   * A cell with a flag column beside it stays: the flag says whether THIS draw was an anomaly.
   */
  static boolean hasFlag(Config.Gen gen) {
    return !Whitespace.trim(gen.attrs().getOrDefault("anomaly_flag", "")).isEmpty();
  }

  /** The cells of a {@code <uniq>} group; {@code rowOf} names the row of each place. */
  static UniqRedraw.Cells uniqCells(List<Member> members, IntUnaryOperator rowOf) {
    boolean[] flagged = new boolean[members.size()];
    for (int m = 0; m < flagged.length; m++) {
      flagged[m] =
          DistinctRepair.cellGens(members.get(m).spec()).stream().anyMatch(GroupMembers::hasFlag);
    }
    return new UniqRedraw.Cells() {
      @Override
      public String at(int m, int k) {
        return textOf(members.get(m).at().apply(rowOf.applyAsInt(k)));
      }

      @Override
      public boolean free(int m, int k) {
        String value = at(m, k);
        return !value.isEmpty()
            && !flagged[m]
            && !members.get(m).missed().test(value)
            && members.get(m).freeAt().test(rowOf.applyAsInt(k));
      }

      @Override
      public Integer pick(int m, int k) {
        return members.get(m).pickAt().apply(rowOf.applyAsInt(k));
      }

      @Override
      public SettledCells.Drawn redraw(int m, int k, int attempt) {
        Member member = members.get(m);
        return unlessBlank(
            member.redraw().at(rowOf.applyAsInt(k), "uq" + attempt, true), member.missed());
      }
    };
  }

  /**
   * The cells of a record under {@code uniq="true"}; {@code kept} marks the fields that belong to
   * their rows.
   */
  static UniqRedraw.Cells recordCells(
      List<RecordField> fields, List<List<String>> columns, List<Boolean> kept) {
    return new UniqRedraw.Cells() {
      @Override
      public String at(int m, int k) {
        return columns.get(m).get(k);
      }

      @Override
      public boolean free(int m, int k) {
        RecordField field = fields.get(m);
        String value = at(m, k);
        return field.free()
            && !field.flagged()
            && !kept.get(m)
            && !value.isEmpty()
            && !field.missed().test(value);
      }

      @Override
      public Integer pick(int m, int k) {
        return fields.get(m).pickAt().apply(k);
      }

      @Override
      public SettledCells.Drawn redraw(int m, int k, int attempt) {
        RecordField field = fields.get(m);
        return unlessBlank(field.redraw().at(k, "uq" + attempt, true), field.missed());
      }
    };
  }

  private static SettledCells.Drawn unlessBlank(
      SettledCells.Drawn cell, Predicate<String> missed) {
    return cell.value().isEmpty() || missed.test(cell.value()) ? null : cell;
  }

  private static String textOf(String value) {
    return value == null ? "" : value;
  }
}
