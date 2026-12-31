package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.BodyWalk;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Collections;
import java.util.Deque;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Set;
import java.util.stream.Stream;

/**
 * Which sequences of a pack body a rule reads, and which sequences those read in turn.
 *
 * <p>A {@code <valid>} guard that turns a row down can only be answered by drawing again something it
 * reads. Everything else in the body has to stay as it was laid out: a share spread over a hundred
 * rows is exact because of where each value stands, and a value drawn again on its own lands wherever
 * chance puts it.
 */
final class BodyReads {

  private BodyReads() {}

  /** Every text of a sequence that may name another one. */
  private static List<String> readingTexts(Config.SequenceSpec spec) {
    return Stream.concat(BodyWalk.columnTextsOf(spec).stream(), BodyWalk.caseTextsOf(spec)).toList();
  }

  /** The names a sequence is read by: its own, and the flag columns written inside it. */
  private static List<String> namesOf(Config.SequenceSpec spec) {
    List<String> names = new ArrayList<>();
    names.add(spec.name());
    Stream.concat(
            BodyWalk.gensOf(spec).stream().map(gen -> gen.attrs().get("anomaly_flag")),
            Stream.ofNullable(spec.mix()).map(Config.Mix::flag))
        .filter(flag -> flag != null && !Whitespace.trim(flag).isEmpty())
        .forEach(flag -> names.add(Whitespace.trim(flag)));
    return names;
  }

  /** Is this column one the sequence builds: its value, a field, a flag, what it drew? */
  static boolean ownsColumn(Config.SequenceSpec spec, String column) {
    return column.equals(DrawnValues.nameOf(spec.name()))
        || namesOf(spec).stream()
            .anyMatch(name -> column.equals(name) || column.startsWith(name + "."));
  }

  private static boolean readsAny(Collection<String> texts, Config.SequenceSpec spec) {
    return namesOf(spec).stream()
        .anyMatch(name -> texts.stream().anyMatch(text -> BodyWalk.mentions(text, name)));
  }

  /** The sequences the texts read, and those they read, however many steps away. */
  static Set<Config.SequenceSpec> readBy(List<String> texts, List<Config.SequenceSpec> specs) {
    Set<Config.SequenceSpec> read = Collections.newSetFromMap(new IdentityHashMap<>());
    Deque<List<String>> pending = new ArrayDeque<>();
    pending.add(texts);
    while (!pending.isEmpty()) {
      List<String> from = pending.remove();
      for (Config.SequenceSpec spec : specs) {
        if (!read.contains(spec) && readsAny(from, spec)) {
          read.add(spec);
          pending.add(readingTexts(spec));
        }
      }
    }
    return read;
  }

  /**
   * The sequences that read any of the sources, however many steps away: one of them may be there.
   */
  static Set<Config.SequenceSpec> readersOf(
      List<Config.SequenceSpec> sources, List<Config.SequenceSpec> specs) {
    Set<Config.SequenceSpec> reached = Collections.newSetFromMap(new IdentityHashMap<>());
    reached.addAll(sources);
    Set<Config.SequenceSpec> readers = Collections.newSetFromMap(new IdentityHashMap<>());
    // One pass is enough: a sequence reads only what is declared above it.
    for (Config.SequenceSpec spec : specs) {
      List<String> texts = readingTexts(spec);
      if (reached.stream().anyMatch(source -> readsAny(texts, source))) {
        reached.add(spec);
        readers.add(spec);
      }
    }
    return readers;
  }
}
