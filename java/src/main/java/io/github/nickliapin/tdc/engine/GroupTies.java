package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.IntPredicate;
import java.util.function.Predicate;

/**
 * What the members of a {@code <uniq>} group answer to.
 *
 * @param all everything the rows of one block agree on
 * @param each for each member, what two rows have to agree on to trade its value
 * @param read the members another member reads: the blocks are cut by their values, so they keep to
 *     them
 */
record GroupTies(RowTies all, List<RowTies> each, Set<String> read) {

  static GroupTies of(
      List<String> members,
      Map<String, Config.SequenceSpec> byName,
      String inject,
      Predicate<String> isColumn) {
    List<RowTies> drawn = new ArrayList<>();
    for (String name : members) {
      drawn.add(BoundColumns.of(byName.get(name), inject, isColumn, members::contains));
    }
    RowTies asked = RowTies.merged(drawn);
    Set<String> read = new HashSet<>(asked.columns());
    read.addAll(asked.tested());
    read.retainAll(new HashSet<>(members));
    // A member that belongs to its row answers to itself.
    List<RowTies> ties = new ArrayList<>();
    for (int m = 0; m < members.size(); m++) {
      RowTies tie = drawn.get(m);
      ties.add(tie.own() ? tie.with(members.get(m)) : tie);
    }
    RowTies all = RowTies.merged(ties);
    List<RowTies> each = new ArrayList<>();
    for (int m = 0; m < members.size(); m++) {
      each.add(read.contains(members.get(m)) ? all : ties.get(m));
    }
    return new GroupTies(all, each, read);
  }

  /** The ties of {@code size} members that read nothing: only their blanks bind them. */
  static GroupTies free(int size) {
    List<RowTies> each = new ArrayList<>();
    for (int m = 0; m <= size; m++) {
      each.add(new RowTies(List.of(), List.of(), List.of(), false));
    }
    return new GroupTies(each.get(size), each.subList(0, size), Set.of());
  }

  /**
   * The keys of a group.
   *
   * @param all the one its blocks are cut by, or {@code null} when nothing binds the rows
   * @param each one for a member; {@code null} for one that goes anywhere
   */
  record Keys(RowTies.Answer all, List<RowTies.Answer> each) {}

  /**
   * The keys of this group, asked of {@code registry}.
   *
   * <p>A blank is a value of the record, so a row where one member is blank repeats like any other.
   * It is not a value to give away: {@code parent=}, {@code if=} or a {@code <switch>} left the cell
   * empty on that row and no other, so a member trades only among the rows it fills.
   *
   * @param filled whether each member has a value on a row; {@code null} for a member that has one
   *     on every row
   */
  Keys keys(MemoryEngine.Siblings registry, List<IntPredicate> filled) {
    List<List<RowTies.Answer>> own = new ArrayList<>();
    for (IntPredicate has : filled) {
      own.add(has == null ? List.of() : List.of((row, k) -> String.valueOf(has.test(row))));
    }
    RowTies.Answer whole = all.key(registry, own.stream().flatMap(List::stream).toList());
    List<RowTies.Answer> keys = new ArrayList<>();
    for (int m = 0; m < each.size(); m++) {
      // A member another one reads answers to all of it, the blanks of its fellows too.
      keys.add(each.get(m) == all ? whole : each.get(m).key(registry, own.get(m)));
    }
    return new Keys(whole, keys);
  }
}
