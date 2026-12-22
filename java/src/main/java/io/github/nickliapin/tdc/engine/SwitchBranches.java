package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * Which branch of a {@code <switch>} a row takes — one answer for every engine. The port of the
 * reference's {@code sequence/switch-branches.ts}.
 */
final class SwitchBranches {

  /** The branch of a value no key names, where there is no {@code <default>}. */
  static final int NONE = -1;

  /** One branch: what it prints, and the end of the stream id its draws are keyed by. */
  record Branch(Config.Case body, String id) {}

  private final Map<String, Integer> entryOf = new HashMap<>();
  private final List<Branch> branches = new ArrayList<>();
  private final int otherwise;

  SwitchBranches(Config.Switch sw) {
    for (int k = 0; k < sw.entries().size(); k++) {
      Config.SwitchEntry entry = sw.entries().get(k);
      for (String key : entry.keys()) {
        entryOf.putIfAbsent(key, k);
      }
      branches.add(new Branch(entry.value(), "#sw" + k));
    }
    if (sw.fallback() == null) {
      this.otherwise = NONE;
    } else {
      this.otherwise = branches.size();
      branches.add(new Branch(sw.fallback(), "#swdef"));
    }
  }

  /**
   * The branch a subject's value falls to: the first entry whose keys hold it, then {@code
   * <default>}, else {@link #NONE}.
   */
  int of(String value) {
    Integer entry = entryOf.get(value);
    return entry == null ? otherwise : entry;
  }

  /** Every branch, {@code <default>} being the last. */
  List<Branch> all() {
    return branches;
  }
}
