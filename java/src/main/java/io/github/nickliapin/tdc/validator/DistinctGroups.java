package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.engine.DistinctShares;
import io.github.nickliapin.tdc.engine.DistinctShares.Listed;
import io.github.nickliapin.tdc.engine.DistinctShares.Source;
import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Function;
import java.util.stream.Stream;

/**
 * TDC345: a {@code <distinct>} whose members cannot all keep the shares they write. The port of the
 * reference's {@code validator/distinct-shares.ts}.
 *
 * <p>Members that stand on the same rows are dealt together, and every {@code percent=} stays exact
 * as long as an arrangement exists. Two things take it away, and both are in the config before the
 * run. One text asked for on more than 100% of the rows between the members: on some row two of them
 * have to hold it. And members that share a text while one stands on every row and the other on some
 * of them, by {@code parent=}, {@code if=} or a {@code <switch>}: they are dealt apart, and where
 * they meet one is drawn again. The run still keeps the members different, so this is a warning.
 *
 * <p>Only the lists and cases the config writes are read. A file or a pack is left to the run.
 */
final class DistinctGroups {

  /** One member of a group: the name it is written under, and its decks. */
  private record Member(String name, List<Source> sources) {}

  /** One warning, and the {@code <distinct>} it is about. */
  record Problem(TDCParser.OpenCloseElementContext group, String message, String hint) {}

  private record Said(String message, String hint) {}

  private static final Set<String> COLUMNS = Set.of("sequence", "mix", "switch");

  private final String inject;
  private final List<Problem> found = new ArrayList<>();

  private DistinctGroups(String inject) {
    this.inject = inject;
  }

  /**
   * Every {@code <distinct>} of an {@code <env>} or a {@code <pool>}: around sequences, and inside
   * each of them.
   */
  static List<Problem> check(TDCParser.OpenCloseElementContext container, String inject) {
    DistinctGroups walk = new DistinctGroups(inject);
    walk.in(container);
    return walk.found;
  }

  private void in(TDCParser.OpenCloseElementContext container) {
    Map<String, Config.SequenceSpec> specs = new HashMap<>();
    ConfigBuilder.columnsOf(container).sequences().forEach(spec -> specs.put(spec.name(), spec));
    inside(container, specs);
  }

  private void inside(
      TDCParser.OpenCloseElementContext wrapper, Map<String, Config.SequenceSpec> specs) {
    for (TDCParser.OpenCloseElementContext open : openChildren(wrapper)) {
      String tag = open.name.getText();
      if ("pool".equals(tag)) {
        in(open);
      } else if ("distinct".equals(tag)) {
        report(
            open,
            members(open, COLUMNS, specs::get, spec -> name ->
                DistinctShares.sourcesOf(spec, inject, DistinctGroups::written)));
        inside(open, specs);
      } else if ("uniq".equals(tag)) {
        inside(open, specs);
      } else if ("sequence".equals(tag)) {
        Config.SequenceSpec spec = specs.get(nameOf(open.attr()));
        for (TDCParser.OpenCloseElementContext group : openChildren(open)) {
          if ("distinct".equals(group.name.getText())) {
            report(
                group,
                members(group, Set.of("gen"), name -> spec, own -> name ->
                    DistinctShares.sourcesOfField(own, name, DistinctGroups::written)));
          }
        }
      }
    }
  }

  /** The members written in a group, each with the decks of the sequence that holds it. */
  private static List<Member> members(
      TDCParser.OpenCloseElementContext group,
      Set<String> tags,
      Function<String, Config.SequenceSpec> specOf,
      Function<Config.SequenceSpec, Function<String, List<Source>>> sourcesOf) {
    List<Member> members = new ArrayList<>();
    for (String name : names(group, tags)) {
      Config.SequenceSpec spec = specOf.apply(name);
      members.add(
          new Member(name, spec == null ? List.of() : sourcesOf.apply(spec).apply(name)));
    }
    return members;
  }

  /** The values and the weights of a list the config writes. */
  private static Listed written(Config.Gen gen) {
    if (!"text".equals(gen.type()) || "sequential".equals(gen.attrs().get("order"))) {
      return null;
    }
    List<String> values =
        Stream.of(gen.attr("value", "").split(",", -1)).map(Whitespace::trim).toList();
    return new Listed(values, Deck.percentWeights(gen.attrs().get("percent"), values.size()));
  }

  private static List<TDCParser.OpenCloseElementContext> openChildren(
      TDCParser.OpenCloseElementContext element) {
    return element.content().element().stream()
        .map(TDCParser.ElementContext::openCloseElement)
        .filter(open -> open != null)
        .toList();
  }

  /** The names of the elements of these tags written in this group. */
  private static List<String> names(
      TDCParser.OpenCloseElementContext group, Set<String> tags) {
    List<String> names = new ArrayList<>();
    for (TDCParser.ElementContext child : group.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      TDCParser.SelfClosingElementContext closed = child.selfClosingElement();
      if (open != null && tags.contains(open.name.getText())) {
        names.add(nameOf(open.attr()));
      } else if (closed != null && tags.contains(closed.name.getText())) {
        names.add(nameOf(closed.attr()));
      }
    }
    names.removeIf(String::isEmpty);
    return names;
  }

  private static String nameOf(List<TDCParser.AttrContext> attrs) {
    return ConfigBuilder.attributes(attrs).getOrDefault("name", "");
  }

  /** One warning a group: a text with no room, or else two members dealt apart. */
  private void report(TDCParser.OpenCloseElementContext group, List<Member> members) {
    Said said = overfull(members);
    if (said == null) {
      said = dealtApart(members);
    }
    if (said != null) {
      found.add(new Problem(group, said.message(), said.hint()));
    }
  }

  /** The text the members ask for on more rows than there are, the most crowded of them. */
  private static Said overfull(List<Member> members) {
    Map<List<String>, List<Source>> byRows = new LinkedHashMap<>();
    for (Member member : members) {
      for (Source source : member.sources()) {
        byRows.computeIfAbsent(source.rows(), rows -> new ArrayList<>()).add(source);
      }
    }
    String worst = null;
    double most = 1;
    for (List<Source> sources : byRows.values()) {
      if (sources.size() < 2 || sources.stream().noneMatch(Source::asked)) {
        continue;
      }
      Map<String, Double> shares = new LinkedHashMap<>();
      for (Source source : sources) {
        textShares(source).forEach((text, share) -> shares.merge(text, share, Double::sum));
      }
      for (Map.Entry<String, Double> share : shares.entrySet()) {
        // A sum of fractions: a hair over one is one.
        if (share.getValue() > most + 1e-9) {
          worst = share.getKey();
          most = share.getValue();
        }
      }
    }
    if (worst == null) {
      return null;
    }
    BigDecimal percent = BigDecimal.valueOf(Math.floor(most * 10_000 + 0.5) / 100);
    return new Said(
        "the members of this <distinct> ask for \""
            + worst
            + "\" on "
            + percent.stripTrailingZeros().toPlainString()
            + "% of the rows between them, so their shares cannot all be kept",
        "Only one member of a row can hold a text, so its shares may add up to 100% at most. "
            + "Lower one of them, or take the text out of one member.");
  }

  /** A member on every row and one on some of them that can print the same text. */
  private static Said dealtApart(List<Member> members) {
    for (Member whole : members) {
      for (Member part : members) {
        String text = part == whole ? null : commonText(whole, part);
        if (text != null) {
          return new Said(
              "\""
                  + whole.name()
                  + "\" and \""
                  + part.name()
                  + "\" can both print \""
                  + text
                  + "\", and \""
                  + part.name()
                  + "\" stands on some of the rows only: where they meet one is drawn again, so a "
                  + "share moves",
              "Members that stand on the same rows are dealt together and keep their shares. Give "
                  + "the two the same parent= or if=, or lists with no text in common.");
        }
      }
    }
    return null;
  }

  /**
   * A text of {@code whole}, dealt over every row, that {@code part} prints on some, when either
   * wrote shares.
   */
  private static String commonText(Member whole, Member part) {
    for (Source wide : whole.sources()) {
      if (!wide.rows().isEmpty()) {
        continue;
      }
      Set<String> texts = textShares(wide).keySet();
      for (Source narrow : part.sources()) {
        if (narrow.rows().isEmpty() || !(wide.asked() || narrow.asked())) {
          continue;
        }
        for (String text : textShares(narrow).keySet()) {
          if (texts.contains(text)) {
            return text;
          }
        }
      }
    }
    return null;
  }

  /** The part of its rows on which a deck prints each text, in the order of the list. */
  private static Map<String, Double> textShares(Source source) {
    Deck.Shape shape = Deck.shape(source.weights());
    Map<String, Double> shares = new LinkedHashMap<>();
    for (int card = 0; card < shape.a().length; card++) {
      String text = source.textOf().apply(card);
      if (shape.a()[card] > 0 && text != null) {
        shares.merge(text, (double) shape.a()[card] / shape.sum(), Double::sum);
      }
    }
    return shares;
  }
}
