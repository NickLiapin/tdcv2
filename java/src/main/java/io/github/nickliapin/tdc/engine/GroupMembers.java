package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.sequence.Composed;
import io.github.nickliapin.tdc.sequence.DistinctRepair;
import io.github.nickliapin.tdc.sequence.DistinctRepair.Firmness;
import io.github.nickliapin.tdc.sequence.DistinctRepair.Keep;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.function.Function;
import java.util.function.IntFunction;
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
     * @param keep how much of what the row was dealt the redraw leaves as it is
     */
    SettledCells.Drawn at(int row, String tag, Keep keep);
  }

  /** What draws a cell again, on one row and off the stream of this name. */
  interface Drawing {

    /** One fresh value for a sequence of any shape. */
    SettledCells.Drawn cell(
        Config.SequenceSpec spec, String stream, int row, DistinctShares.Stays stays);

    /** A cell with the parts that {@code holds} names as they were, and the others anew. */
    SettledCells.Drawn parts(
        DealtParts.Cell cell, Predicate<DealtParts.Part> holds, String stream, int row);

    /** What the parts of a column's cells were dealt; null for a column that does not say. */
    IntFunction<List<DealtParts.Dealt>> dealtOf(String name);
  }

  /**
   * One member of a group: its column, and how a cell of it is drawn again.
   *
   * @param at the column as it stood before the group; null on a row without a value
   * @param missed is this text what {@code missing=} leaves in its cell?
   * @param keepsAt the most a redraw of the cell can keep
   * @param keptAt what the cell keeps when a {@code <uniq>} draws it again: cells alike in it have
   *     the same choice
   */
  record Member(
      String name,
      Config.SequenceSpec spec,
      IntFunction<String> at,
      Predicate<String> missed,
      IntFunction<Firmness> firmnessAt,
      IntFunction<Keep> keepsAt,
      IntFunction<Object> keptAt,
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
      Function<Config.SequenceSpec, DistinctShares.DealtRows> dealtTo,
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
      DistinctShares.DealtRows dealt = dealtTo.apply(spec);
      IntFunction<UnaryOperator<String>> subjectsAt =
          row ->
              other -> {
                IntFunction<String> subject = columnOf.apply(other);
                return subject == null ? "" : textOf(subject.apply(row));
              };
      Cells cells =
          new Cells(
              spec,
              read.contains(name),
              new DistinctShares.DealtRows(
                  row -> column.apply(row) == null ? null : dealt.pickAt().apply(row),
                  dealt.heldAt() == null
                      ? null
                      : row -> column.apply(row) == null ? null : dealt.heldAt().apply(row)),
              subjectsAt,
              lists,
              drawing);
      members.add(
          new Member(
              name,
              spec,
              column,
              DistinctRepair.missingTextOf(DistinctRepair.cellGens(spec)),
              cells::firmnessAt,
              cells::keepsAt,
              cells::keptAt,
              cells::redraw));
    }
    return members;
  }

  /** What one member of a group answers about each of its cells. */
  private static final class Cells {

    private final Config.SequenceSpec spec;
    private final boolean read;
    private final DistinctShares.DealtRows dealt;
    private final IntFunction<UnaryOperator<String>> subjectsAt;
    private final DistinctShares.Stands stands;
    private final Map<Config.Gen, Firmness> firmness = new ConcurrentHashMap<>();
    private final Function<Config.Gen, Firmness> firmnessOf;
    private final Drawing drawing;
    private final IntFunction<List<DealtParts.Dealt>> dealtAt;
    /** The parts of the last cell asked for: a cell is drawn again many times. */
    private volatile LastCell last = new LastCell(-1, null);

    private record LastCell(int row, DealtParts.Cell cell) {}

    Cells(
        Config.SequenceSpec spec,
        boolean read,
        DistinctShares.DealtRows dealt,
        IntFunction<UnaryOperator<String>> subjectsAt,
        DistinctShares.Lists lists,
        Drawing drawing) {
      this.spec = spec;
      this.read = read;
      this.dealt = dealt;
      this.subjectsAt = subjectsAt;
      this.stands = DistinctShares.standsOf(spec, read, lists);
      this.firmnessOf =
          gen -> firmness.computeIfAbsent(gen, one -> DistinctShares.firmnessOf(one, lists));
      this.drawing = drawing;
      this.dealtAt = DealtParts.tellsParts(spec, lists) ? drawing.dealtOf(spec.name()) : null;
    }

    /** The parts of the cell of this row; null when it has none to tell apart. */
    private DealtParts.Cell cellAt(int row) {
      LastCell seen = last;
      if (seen.row() != row) {
        List<DealtParts.Dealt> parts = dealtAt == null ? null : dealtAt.apply(row);
        seen =
            new LastCell(
                row,
                parts == null ? null : DealtParts.partsOf(spec, parts, subjectsAt.apply(row)));
        last = seen;
      }
      return seen.cell();
    }

    Firmness firmnessAt(int row) {
      DealtParts.Cell cell = cellAt(row);
      if (cell == null || read) {
        return stands.at(dealt.pickAt().apply(row), subjectsAt.apply(row));
      }
      // Which case a mix deals is a share, whatever stands in the case.
      return cell.loosest(firmnessOf).or(cell.cases().isEmpty() ? Firmness.FIXED : Firmness.DEALT);
    }

    Keep keepsAt(int row) {
      DealtParts.Cell cell = cellAt(row);
      if (cell != null) {
        return cell.loosest(firmnessOf) == Firmness.FIXED ? Keep.NOTHING : Keep.DEALT;
      }
      Integer pick = dealt.pickAt().apply(row);
      boolean literal =
          pick != null
              && spec.isMix()
              && spec.mix().cases().get(pick).parts().stream().allMatch(part -> part.gen() == null);
      return literal || !dealt.any(row) ? Keep.NOTHING : Keep.PICK;
    }

    Object keptAt(int row) {
      DealtParts.Cell cell = cellAt(row);
      return cell == null ? dealt.at(row).key() : cell.kept(firmnessOf);
    }

    SettledCells.Drawn redraw(int row, String tag, Keep keep) {
      String stream = spec.name() + "#" + tag;
      DealtParts.Cell cell = keep == Keep.DEALT ? cellAt(row) : null;
      if (cell != null) {
        Firmness loose = cell.loosest(firmnessOf);
        return drawing.parts(cell, part -> part.firmness(firmnessOf) != loose, stream, row);
      }
      return drawing.cell(
          spec, stream, row,
          keep == Keep.NOTHING ? DistinctShares.Stays.NOTHING : dealt.at(row));
    }
  }

  /**
   * One field of a record, on the rows the record has: how a cell of it is drawn again.
   *
   * @param dealt by the place among the record's rows, as in {@link #redraw}
   */
  record RecordField(
      String name,
      Predicate<String> missed,
      Firmness firmness,
      DistinctShares.DealtRows dealt,
      Redraw redraw,
      boolean flagged) {

    /** The most a redraw of the {@code k}-th cell can keep. */
    Keep keepsAt(int k) {
      return dealt.any(k) ? Keep.PICK : Keep.NOTHING;
    }
  }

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
            && members.get(m).firmnessAt().apply(rowOf.applyAsInt(k)) == Firmness.DRAWN;
      }

      @Override
      public Object kept(int m, int k) {
        return members.get(m).keptAt().apply(rowOf.applyAsInt(k));
      }

      @Override
      public SettledCells.Drawn redraw(int m, int k, int attempt) {
        Member member = members.get(m);
        return unlessBlank(
            member.redraw().at(rowOf.applyAsInt(k), "uq" + attempt, Keep.DEALT), member.missed());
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
        return field.firmness() == Firmness.DRAWN
            && !field.flagged()
            && !kept.get(m)
            && !value.isEmpty()
            && !field.missed().test(value);
      }

      @Override
      public Object kept(int m, int k) {
        return fields.get(m).dealt().at(k).key();
      }

      @Override
      public SettledCells.Drawn redraw(int m, int k, int attempt) {
        RecordField field = fields.get(m);
        return unlessBlank(field.redraw().at(k, "uq" + attempt, Keep.PICK), field.missed());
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
