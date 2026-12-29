package io.github.nickliapin.tdc.sequence;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.BiConsumer;

/**
 * Over which rows a {@code row="K"} link counts its lines.
 *
 * <p>Every field of a link reads one line on one output row, so a link that reaches over the whole
 * run is counted over the run. A link whose fields all stand on the same group of rows — under one
 * {@code parent=}, or in one {@code <case>} or {@code if=} branch — is counted over that group, as
 * any other list there is: its lines come up equally often among the rows that read them. Counted
 * over the run it would read whichever cards fell on the group's rows, and the shares would drift.
 */
public final class RowLinkScope {

  /**
   * The mark of a link counted over its group. Kept among the attributes, under a name no config
   * can write, because a generator is rebuilt in places with only its attributes carried over.
   */
  private static final String BY_GROUP = "#by-group";

  private RowLinkScope() {}

  /** Is this linked generator's file line asked by the row's number in its group? */
  public static boolean countsByGroup(Map<String, String> attrs) {
    return attrs.containsKey(BY_GROUP);
  }

  /** Marks every link of one table — the run's columns, or a pool's — that stays in one group. */
  public static void markGroupLinks(List<Config.SequenceSpec> specs) {
    Map<String, Set<String>> scopes = new LinkedHashMap<>();
    Map<String, List<Config.Gen>> gens = new LinkedHashMap<>();
    for (Config.SequenceSpec spec : specs) {
      eachGen(
          spec,
          (gen, scope) -> {
            String key = "file".equals(gen.type()) ? Whitespace.trim(gen.attr("row", "")) : "";
            if (!key.isEmpty()) {
              scopes.computeIfAbsent(key, k -> new HashSet<>()).add(scope);
              gens.computeIfAbsent(key, k -> new ArrayList<>()).add(gen);
            }
          });
    }
    scopes.forEach(
        (key, seen) -> {
          boolean oneGroup = seen.size() == 1 && !seen.contains("");
          for (Config.Gen gen : gens.get(key)) {
            if (oneGroup) {
              gen.attrs().put(BY_GROUP, "true");
            } else {
              gen.attrs().remove(BY_GROUP);
            }
          }
        });
  }

  /**
   * Every generator of a sequence beside the name of the group of rows it stands on.
   *
   * <p>The columns of one {@code parent=} stand on the same rows whichever sequence they are in; a
   * branch's rows are its own.
   */
  private static void eachGen(Config.SequenceSpec spec, BiConsumer<Config.Gen, String> see) {
    String shared = spec.parent() == null ? "" : Whitespace.trim(spec.parent());
    String own = spec.name() + "/";
    if (spec.gen() != null) {
      see.accept(spec.gen(), shared);
    }
    for (Config.Field field : orEmpty(spec.fields())) {
      see.accept(field.gen(), shared);
    }
    for (Config.Item item : orEmpty(spec.items())) {
      if (item.gen() != null) {
        see.accept(item.gen(), shared);
      } else if (item.field() != null) {
        see.accept(item.field().gen(), shared);
      }
    }
    int b = 0;
    for (Config.Branch branch : orEmpty(spec.branches())) {
      see.accept(branch.gen(), own + "/" + b++);
    }
    inMix(spec.mix(), own, see);
    inSwitch(spec.switchSpec(), own, see);
  }

  private static void inMix(Config.Mix mix, String scope, BiConsumer<Config.Gen, String> see) {
    if (mix == null) {
      return;
    }
    for (int c = 0; c < mix.cases().size(); c++) {
      inCase(mix.cases().get(c), scope + "/" + c, see);
    }
  }

  private static void inSwitch(
      Config.Switch body, String scope, BiConsumer<Config.Gen, String> see) {
    if (body == null) {
      return;
    }
    for (int e = 0; e < body.entries().size(); e++) {
      inCase(body.entries().get(e).value(), scope + "/" + e, see);
    }
    if (body.fallback() != null) {
      inCase(body.fallback(), scope + "/-1", see);
    }
  }

  private static void inCase(Config.Case body, String scope, BiConsumer<Config.Gen, String> see) {
    for (int p = 0; p < body.parts().size(); p++) {
      Config.CasePart part = body.parts().get(p);
      if (part.gen() != null) {
        see.accept(part.gen(), scope);
      }
      inMix(part.mix(), scope + "/" + p, see);
      inSwitch(part.switchSpec(), scope + "/" + p, see);
    }
  }

  private static <T> List<T> orEmpty(List<T> list) {
    return list == null ? List.of() : list;
  }
}
