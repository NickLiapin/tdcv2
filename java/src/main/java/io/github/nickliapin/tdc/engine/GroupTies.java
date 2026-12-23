package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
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

  /** {@link #all} as a key of {@code registry}, or {@code null} when nothing binds the rows. */
  RowTies.Answer key(MemoryEngine.Siblings registry) {
    return all.key(registry, List.of());
  }

  /** One key for a member; {@code null} for one that goes anywhere. */
  List<RowTies.Answer> eachKey(MemoryEngine.Siblings registry) {
    List<RowTies.Answer> keys = new ArrayList<>();
    each.forEach(tie -> keys.add(tie.key(registry, List.of())));
    return keys;
  }
}
