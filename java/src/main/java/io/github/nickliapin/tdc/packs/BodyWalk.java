package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.regex.Pattern;
import java.util.stream.Stream;

/**
 * What a pack generator's body holds: every {@code <gen>} and {@code <mix>} in it, wherever it is
 * written, every text it interpolates, and every name such a text may use.
 *
 * <p>A {@code <gen type="template">} inside a {@code <case>} draws from the very same list as one at
 * the top of a sequence, and a {@code percent=} there keeps a share all the same. Each rule that
 * used to walk the body for itself missed a different shape, so there is one walk and every rule
 * reads it.
 */
public final class BodyWalk {

  /**
   * The attributes of a {@code <gen>} that never name a column. Any other may: {@code
   * missing_when=}, {@code of=}, {@code plus=}, and every parameter of a distribution, which takes an
   * expression.
   */
  private static final Set<String> OWN = Set.of("type", "name", "value", "comment");

  private BodyWalk() {}

  /**
   * Every {@code <gen>}: a sequence's own, a field, a joined part, an {@code if=} branch, one in a
   * case.
   */
  public static List<Config.Gen> gensOf(Config.SequenceSpec spec) {
    List<Config.Gen> gens = new ArrayList<>();
    if (spec.gen() != null) {
      gens.add(spec.gen());
    }
    for (Config.Field field : orEmpty(spec.fields())) {
      gens.add(field.gen());
    }
    for (Config.Item item : orEmpty(spec.items())) {
      if (item.gen() != null) {
        gens.add(item.gen());
      } else if (item.field() != null) {
        gens.add(item.field().gen());
      }
    }
    for (Config.Branch branch : orEmpty(spec.branches())) {
      gens.add(branch.gen());
    }
    partsOf(spec).map(Config.CasePart::gen).filter(Objects::nonNull).forEach(gens::add);
    return gens;
  }

  /** Every {@code <mix>}: the sequence itself, and one inside a case. */
  static Stream<Config.Mix> mixesOf(Config.SequenceSpec spec) {
    return Stream.concat(Stream.ofNullable(spec.mix()), partsOf(spec).map(Config.CasePart::mix))
        .filter(Objects::nonNull);
  }

  /** Every {@code <switch>}: the sequence itself, and one inside a case. */
  public static Stream<Config.Switch> switchesOf(Config.SequenceSpec spec) {
    return Stream.concat(
            Stream.ofNullable(spec.switchSpec()), partsOf(spec).map(Config.CasePart::switchSpec))
        .filter(Objects::nonNull);
  }

  /** Every {@code <data>} text written in a case, which interpolates as the output does. */
  public static Stream<String> caseTextsOf(Config.SequenceSpec spec) {
    return partsOf(spec).map(Config.CasePart::text).filter(Objects::nonNull);
  }

  /**
   * Every name a {@code <compute>} or a {@code <valid>} tree asks for with {@code <field
   * name="…">}.
   */
  public static List<String> fieldNamesIn(TDCParser.OpenCloseElementContext node) {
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

  /** Every text of a sequence that names columns as an expression does, without a marker. */
  public static List<String> columnTextsOf(Config.SequenceSpec spec) {
    List<String> texts = new ArrayList<>();
    texts.add(spec.parent());
    if (spec.compute() instanceof TDCParser.OpenCloseElementContext tree) {
      texts.addAll(fieldNamesIn(tree));
    }
    orEmpty(spec.branches()).forEach(branch -> texts.add(branch.ifExpr()));
    switchesOf(spec).forEach(body -> texts.add(body.on()));
    for (Config.Gen gen : gensOf(spec)) {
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
  public static boolean mentions(String text, String name) {
    return !name.isEmpty()
        && Pattern.compile("(?<![\\p{L}\\p{N}_])" + Pattern.quote(name) + "(?![\\p{L}\\p{N}_])")
            .matcher(text)
            .find();
  }

  /**
   * The names an interpolation may use, and the fields of the sequences that are only fields.
   *
   * @param known every name a text may print
   * @param valueless a compound sequence has no value of its own: {@code ${{Person}}} names it and
   *     prints nothing
   */
  record Names(Set<String> known, Map<String, List<String>> valueless) {}

  static Names namesOf(List<Config.SequenceSpec> specs) {
    Set<String> known = new HashSet<>();
    Map<String, List<String>> valueless = new LinkedHashMap<>();
    for (Config.SequenceSpec spec : specs) {
      List<String> fields = new ArrayList<>();
      orEmpty(spec.fields()).forEach(field -> fields.add(field.name()));
      boolean joined = false;
      for (Config.Item item : orEmpty(spec.items())) {
        if (item.field() != null) {
          fields.add(item.field().name());
        } else if (item.constantName() != null) {
          fields.add(item.constantName());
        } else {
          // A part with no name: it is joined into the sequence's own value.
          joined = true;
        }
      }
      orEmpty(spec.constants()).forEach(constant -> fields.add(constant.name()));
      fields.forEach(field -> known.add(spec.name() + "." + field));
      if (spec.fields() != null || (spec.items() != null && !joined)) {
        valueless.put(spec.name(), fields);
      } else {
        known.add(spec.name());
      }
      // A column of its own, saying which rows were made anomalous.
      Stream.concat(
              gensOf(spec).stream().map(gen -> gen.attrs().get("anomaly_flag")),
              mixesOf(spec).map(Config.Mix::flag))
          .filter(flag -> flag != null && !Whitespace.trim(flag).isEmpty())
          .forEach(flag -> known.add(Whitespace.trim(flag)));
    }
    return new Names(known, valueless);
  }

  private static <T> List<T> orEmpty(List<T> list) {
    return list == null ? List.of() : list;
  }

  /** Every part of every case of the sequence, at any depth. */
  private static Stream<Config.CasePart> partsOf(Config.SequenceSpec spec) {
    return Stream.concat(partsOf(spec.mix()), partsOf(spec.switchSpec()));
  }

  private static Stream<Config.CasePart> partsOf(Config.Mix mix) {
    return mix == null ? Stream.empty() : mix.cases().stream().flatMap(BodyWalk::partsOf);
  }

  private static Stream<Config.CasePart> partsOf(Config.Switch body) {
    return body == null
        ? Stream.empty()
        : Stream.concat(
                body.entries().stream().map(Config.SwitchEntry::value),
                Stream.ofNullable(body.fallback()))
            .flatMap(BodyWalk::partsOf);
  }

  private static Stream<Config.CasePart> partsOf(Config.Case body) {
    return body.parts().stream()
        .flatMap(
            part ->
                Stream.concat(
                    Stream.of(part),
                    Stream.concat(partsOf(part.mix()), partsOf(part.switchSpec()))));
  }
}
