package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.engine.StreamDomain.Domain;
import io.github.nickliapin.tdc.engine.StreamDomain.ParentCapable;
import io.github.nickliapin.tdc.engine.StreamDomain.Partition;
import io.github.nickliapin.tdc.model.Config;
import java.util.List;
import java.util.Map;
import java.util.function.IntFunction;
import java.util.function.IntPredicate;

/**
 * Which rows each branch of a {@code <switch>} or an {@code if=} sequence takes, for the streaming
 * engines. The port of the reference's {@code sequence/stream-partitions.ts}.
 *
 * <p>A branch's rows are counted from the subject's deck when one plain list decides them, and
 * from the first row of the run when anything else does. The numbers are the same either way — see
 * {@link StreamDomain} — so this class only picks the cheaper road.
 */
final class StreamPartitions {

  private StreamPartitions() {}

  /** The rows of a top-level {@code <switch>}, by branch. */
  static Partition ofSwitch(
      SwitchBranches branches,
      ParentCapable subject,
      IntFunction<String> subjectAt,
      int count,
      boolean wholeRun) {
    int parts = branches.all().size();
    if (subject != null && subject.plain()) {
      Partition rows = subject.split(branches::of, parts);
      return new Partition() {
        @Override
        public int partAt(int row) {
          return rows.partAt(row);
        }

        @Override
        public Domain domain(int part) {
          return StreamDomain.dealtAs(rows.domain(part), wholeRun);
        }
      };
    }
    return StreamDomain.countedPartition(
        row -> branches.of(orEmpty(subjectAt.apply(row))), parts, count, wholeRun);
  }

  /** The rows of a {@code <switch>} written inside a {@code <case>}: the case's own, split. */
  static Partition ofNestedSwitch(
      SwitchBranches branches, IntFunction<String> subjectAt, Domain over, int count) {
    return StreamDomain.countedPartition(
        row ->
            over.has(row) ? branches.of(orEmpty(subjectAt.apply(row))) : StreamDomain.NONE,
        branches.all().size(),
        count,
        over.wholeRun());
  }

  /** Whether an {@code if=} condition holds on a row. */
  @FunctionalInterface
  interface Holds {
    boolean test(String condition, int row);
  }

  /** The branch each row of an {@code if=} sequence takes, and the rows of each branch. */
  static final class Conditional {
    private final List<Config.Branch> branches;
    private final IntPredicate keep;
    private final Map<String, StreamEngine.Column> registry;
    private final Map<String, ParentCapable> parents;
    private final boolean wholeRun;
    private final Partition rows;

    /**
     * @param keep whether a row belongs to the sequence's parent, or {@code null} without one
     */
    Conditional(
        List<Config.Branch> branches,
        IntPredicate keep,
        Holds holds,
        Map<String, StreamEngine.Column> registry,
        Map<String, ParentCapable> parents,
        int count,
        boolean wholeRun) {
      this.branches = branches;
      this.keep = keep;
      this.registry = registry;
      this.parents = parents;
      this.wholeRun = wholeRun;
      this.rows =
          StreamDomain.countedPartition(
              row -> {
                if (keep != null && !keep.test(row)) {
                  return StreamDomain.NONE;
                }
                for (int k = 0; k < branches.size(); k++) {
                  String condition = branches.get(k).ifExpr();
                  if (condition == null || holds.test(condition, row)) {
                    return k;
                  }
                }
                return StreamDomain.NONE;
              },
              branches.size(),
              count,
              wholeRun);
    }

    /** The branch row {@code row} takes, or {@link StreamDomain#NONE} when none matches. */
    int winnerAt(int row) {
      return rows.partAt(row);
    }

    Domain domainOfBranch(int k) {
      IfBranchKey.Taken taken =
          keep != null
              ? null
              : IfBranchKey.valuesTaken(
                  branches,
                  k,
                  name -> {
                    ParentCapable listed = parents.get(name);
                    return listed != null && listed.plain() ? listed.values() : null;
                  },
                  registry::containsKey);
      if (taken == null) {
        return rows.domain(k);
      }
      return StreamDomain.dealtAs(
          parents
              .get(taken.on())
              .split(value -> taken.values().contains(value) ? 0 : StreamDomain.NONE, 1)
              .domain(0),
          wholeRun);
    }
  }

  private static String orEmpty(String value) {
    return value == null ? "" : value;
  }
}
