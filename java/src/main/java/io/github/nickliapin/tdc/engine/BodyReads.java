package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.BodyWalk;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Collections;
import java.util.Deque;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.regex.Pattern;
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

  /**
   * The attributes of a {@code <gen>} that never name another column. Any other may: {@code
   * missing_when=}, {@code of=}, {@code plus=}, and every parameter of a distribution, which takes an
   * expression.
   */
  private static final Set<String> OWN = Set.of("type", "name", "value");

  private BodyReads() {}

  /**
   * Every name a {@code <compute>} or a {@code <valid>} tree asks for with {@code <field
   * name="…">}.
   */
  static List<String> fieldNamesIn(TDCParser.OpenCloseElementContext node) {
    List<String> names = new ArrayList<>();
    for (TDCParser.ElementContext child : node.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      TDCParser.SelfClosingElementContext closed = child.selfClosingElement();
      if (open == null && closed == null) {
        continue;
      }
      if ("field".equals(open != null ? open.name.getText() : closed.name.getText())) {
        String name =
            ConfigBuilder.attributes(open != null ? open.attr() : closed.attr()).get("name");
        if (name != null) {
          names.add(name);
        }
      }
      if (open != null) {
        names.addAll(fieldNamesIn(open));
      }
    }
    return names;
  }

  /** Every text of a sequence that may name another one. */
  private static List<String> readingTexts(Config.SequenceSpec spec) {
    List<String> texts = new ArrayList<>();
    texts.add(spec.parent());
    if (spec.compute() instanceof TDCParser.OpenCloseElementContext tree) {
      texts.addAll(fieldNamesIn(tree));
    }
    if (spec.branches() != null) {
      spec.branches().forEach(branch -> texts.add(branch.ifExpr()));
    }
    BodyWalk.switchesOf(spec).forEach(body -> texts.add(body.on()));
    BodyWalk.caseTextsOf(spec).forEach(texts::add);
    for (Config.Gen gen : BodyWalk.gensOf(spec)) {
      for (Map.Entry<String, String> attr : gen.attrs().entrySet()) {
        if (!OWN.contains(attr.getKey())) {
          texts.add(attr.getValue());
        }
      }
    }
    texts.removeIf(Objects::isNull);
    return texts;
  }

  /** Is {@code name} written in {@code text} as a word of its own? */
  private static boolean mentions(String text, String name) {
    return !name.isEmpty()
        && Pattern.compile("(?<![\\p{L}\\p{N}_])" + Pattern.quote(name) + "(?![\\p{L}\\p{N}_])")
            .matcher(text)
            .find();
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
        .anyMatch(name -> texts.stream().anyMatch(text -> mentions(text, name)));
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
