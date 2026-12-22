package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

/**
 * Can workers of a {@code --jobs} run share a config that calls a web service without asking
 * twice? The port of the reference's {@code sequence/http-groups.ts}.
 *
 * <p>A group's rows are numbered from the first row of the run ({@link StreamDomain}). Where a
 * plain list decides the group, a worker starting at row 50,000 knows how many came before from
 * the list's deck. Where anything else does — a condition, a subject that is a number or a
 * service's answer — it works the rows above out again. That costs time and nothing else, until
 * one of the columns it reads is a service's: then every worker would ask the service for every
 * batch above its own. Such a run stays on one thread.
 */
final class HttpGroups {

  private HttpGroups() {}

  /** Does a sequence count a group's rows from the first one, in a config with an http column? */
  static boolean countsRowsBesideHttp(List<Config.SequenceSpec> specs) {
    Set<String> lists = new HashSet<>();
    boolean asks = false;
    for (Config.SequenceSpec spec : specs) {
      if (isPlainList(spec)) {
        lists.add(spec.name());
      }
      asks = asks || gensOf(spec).stream().anyMatch(gen -> "http".equals(gen.type()));
    }
    return asks && specs.stream().anyMatch(spec -> countsRows(spec, lists));
  }

  private static boolean countsRows(Config.SequenceSpec spec, Set<String> lists) {
    DrawnValues.ParentRef parent = DrawnValues.ParentRef.of(spec);
    if (parent != null && !lists.contains(parent.name())) {
      return true;
    }
    if (spec.isConditional()
        && spec.branches().stream().anyMatch(branch -> branch.ifExpr() != null)) {
      return true;
    }
    if (spec.isSwitch() && !lists.contains(spec.switchSpec().on())) {
      return true;
    }
    for (Config.Case body : casesOf(spec)) {
      if (body.parts().stream().anyMatch(part -> part.switchSpec() != null)) {
        return true;
      }
    }
    return false;
  }

  /** One unfiltered list: the column whose deck says how many rows of a value came before. */
  private static boolean isPlainList(Config.SequenceSpec spec) {
    return spec.gen() != null
        && "text".equals(spec.gen().type())
        && DrawnValues.ParentRef.of(spec) == null;
  }

  /** Every {@code <case>} body of a sequence, nested ones included. */
  private static List<Config.Case> casesOf(Config.SequenceSpec spec) {
    List<Config.Case> out = new ArrayList<>();
    if (spec.isMix()) {
      spec.mix().cases().forEach(body -> collect(body, out));
    }
    if (spec.isSwitch()) {
      new SwitchBranches(spec.switchSpec()).all().forEach(branch -> collect(branch.body(), out));
    }
    return out;
  }

  private static void collect(Config.Case body, List<Config.Case> out) {
    out.add(body);
    for (Config.CasePart part : body.parts()) {
      if (part.mix() != null) {
        part.mix().cases().forEach(inner -> collect(inner, out));
      }
      if (part.switchSpec() != null) {
        new SwitchBranches(part.switchSpec()).all().forEach(inner -> collect(inner.body(), out));
      }
    }
  }

  /** Every generator of a sequence, wherever it is written. */
  private static List<Config.Gen> gensOf(Config.SequenceSpec spec) {
    List<Config.Gen> out = new ArrayList<>();
    if (spec.gen() != null) {
      out.add(spec.gen());
    }
    if (spec.fields() != null) {
      spec.fields().forEach(field -> out.add(field.gen()));
    }
    if (spec.items() != null) {
      for (Config.Item item : spec.items()) {
        if (item.field() != null) {
          out.add(item.field().gen());
        } else if (item.gen() != null) {
          out.add(item.gen());
        }
      }
    }
    if (spec.isConditional()) {
      spec.branches().forEach(branch -> out.add(branch.gen()));
    }
    for (Config.Case body : casesOf(spec)) {
      for (Config.CasePart part : body.parts()) {
        if (part.gen() != null) {
          out.add(part.gen());
        }
      }
    }
    return out;
  }
}
