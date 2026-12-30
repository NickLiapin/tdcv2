package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.engine.DistinctShares;
import io.github.nickliapin.tdc.engine.DistinctShares.Listed;
import io.github.nickliapin.tdc.engine.DistinctShares.Place;
import io.github.nickliapin.tdc.engine.DistinctShares.PlainList;
import io.github.nickliapin.tdc.engine.DistinctShares.Source;
import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Function;
import java.util.stream.Collectors;
import java.util.stream.Stream;

/**
 * TDC345: a {@code <distinct>} whose members cannot all keep the shares they write. The port of the
 * reference's {@code validator/distinct-shares.ts}.
 *
 * <p>Members are dealt together, and every {@code percent=} stays exact as long as an arrangement
 * exists. Two things take it away, and both are in the config before the run. A text asked for on
 * more rows than there are, on all of them or on those a {@code parent=}, an {@code if=} or a {@code
 * <case>} picks: on some row two members have to hold it, or one is left with nothing to print. And
 * a member on rows that no plain list tells: it is dealt on its own, and where it meets another one
 * is drawn again. The run still keeps the members different, so this is a warning.
 *
 * <p>Only the lists and cases the config writes are read. A file or a pack is left to the run.
 */
final class DistinctGroups {

  /** One member of a group: the name it is written under, and its decks. */
  private record Member(String name, List<Source> sources) {}

  /** One warning, and the {@code <distinct>} it is about. */
  record Problem(TDCParser.OpenCloseElementContext group, String message, String hint) {}

  private record Said(String message, String hint) {}

  /** Where a source stands: at a place, or on rows a pack or a file tells, or no list does. */
  private record Whereabouts(Place place, boolean unread) {}

  /** Tells where a source stands. */
  private interface PlaceOf extends Function<Source, Whereabouts> {}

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
    Config.PoolSpec columns = ConfigBuilder.columnsOf(container);
    Map<String, Config.SequenceSpec> specs = new HashMap<>();
    columns.sequences().forEach(spec -> specs.put(spec.name(), spec));
    inside(container, specs, placesOf(columns));
  }

  private static PlaceOf placesOf(Config.PoolSpec body) {
    Set<String> moved = new HashSet<>();
    body.distinctGroups().forEach(moved::addAll);
    body.uniqGroups().forEach(moved::addAll);
    Function<String, PlainList> lists =
        DistinctShares.plainLists(body.sequences(), moved::contains, DistinctGroups::written);
    Function<String, List<String>> values = DistinctShares.valuesIn(lists);
    return source -> {
      Set<String> unread = new HashSet<>();
      Function<String, List<String>> valuesOf =
          column -> {
            List<String> held = values.apply(column);
            Config.Gen gen =
                held != null
                    ? null
                    : DistinctShares.plainGen(body.sequences(), moved::contains, column);
            if (gen != null && Set.of("template", "file").contains(gen.type())) {
              unread.add(column);
            }
            return held;
          };
      Place place =
          DistinctShares.placeOf(
              source,
              lists,
              new DistinctShares.Columns(valuesOf, DistinctShares.isColumnOf(body.sequences())));
      return new Whereabouts(place, place == null && !unread.isEmpty());
    };
  }

  private void inside(
      TDCParser.OpenCloseElementContext wrapper,
      Map<String, Config.SequenceSpec> specs,
      PlaceOf placeOf) {
    for (TDCParser.OpenCloseElementContext open : openChildren(wrapper)) {
      String tag = open.name.getText();
      if ("pool".equals(tag)) {
        in(open);
      } else if ("distinct".equals(tag)) {
        report(
            open,
            members(open, COLUMNS, specs::get, spec -> name ->
                DistinctShares.sourcesOf(spec, inject, DistinctGroups::written)),
            placeOf);
        inside(open, specs, placeOf);
      } else if ("uniq".equals(tag)) {
        inside(open, specs, placeOf);
      } else if ("sequence".equals(tag)) {
        Config.SequenceSpec spec = specs.get(nameOf(open.attr()));
        for (TDCParser.OpenCloseElementContext group : openChildren(open)) {
          if ("distinct".equals(group.name.getText())) {
            report(
                group,
                members(group, Set.of("gen"), name -> spec, own -> name ->
                    DistinctShares.sourcesOfField(own, name, DistinctGroups::written)),
                placeOf);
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
  private void report(
      TDCParser.OpenCloseElementContext group, List<Member> members, PlaceOf placeOf) {
    Said said = overfull(members, placeOf);
    if (said == null) {
      said = crowdedOut(members, placeOf);
    }
    if (said == null) {
      said = dealtApart(members, placeOf);
    }
    if (said != null) {
      found.add(new Problem(group, said.message(), said.hint()));
    }
  }

  /** A source among the ones over the same rows, and the part of those rows it stands on. */
  private record Held(Source source, double part) {}

  /** The text the members ask for on more rows than there are, the most crowded of them. */
  private static Said overfull(List<Member> members, PlaceOf placeOf) {
    Map<List<String>, List<Held>> byRows = new LinkedHashMap<>();
    for (Member member : members) {
      for (Source source : member.sources()) {
        byRows
            .computeIfAbsent(source.rows(), rows -> new ArrayList<>())
            .add(new Held(source, 1));
        // Beside the members on every row it takes the part of the run it stands on.
        Place place = source.rows().isEmpty() ? null : placeOf.apply(source).place();
        if (place != null) {
          byRows
              .computeIfAbsent(List.of(), rows -> new ArrayList<>())
              .add(new Held(source, partOfRun(place)));
        }
      }
    }
    String worst = null;
    double most = 1;
    for (List<Held> held : byRows.values()) {
      if (held.size() < 2 || held.stream().noneMatch(one -> one.source().asked())) {
        continue;
      }
      Map<String, Double> shares = new LinkedHashMap<>();
      for (Held one : held) {
        textShares(one.source())
            .forEach((text, share) -> shares.merge(text, share * one.part(), Double::sum));
      }
      for (Map.Entry<String, Double> share : shares.entrySet()) {
        // A sum of fractions: a hair over one is one.
        if (share.getValue() > most + 1e-9) {
          worst = share.getKey();
          most = share.getValue();
        }
      }
    }
    return worst == null ? null : noRoomFor(worst, most, "");
  }

  /** Said of a text the members ask for on more than all of the rows; {@code where} names those. */
  private static Said noRoomFor(String text, double share, String where) {
    return new Said(
        where
            + "the members of this <distinct> ask for \""
            + text
            + "\" on "
            + percentOf(share)
            + "% of the rows between them, so their shares cannot all be kept",
        "Only one member of a row can hold a text, so its shares may add up to 100% at most. "
            + "Lower one of them, or take the text out of one member.");
  }

  /** A source that stands on the rows of a list, and the part of the run they are. */
  private record Placed(Source source, Place place, double part) {}

  /**
   * The same on the rows some members stand on: a text asked for on more of them than there are, or
   * a member on every row whose texts the others hold so often there that it runs out of them.
   */
  private static Said crowdedOut(List<Member> members, PlaceOf placeOf) {
    List<Placed> placed = new ArrayList<>();
    for (Member member : members) {
      for (Source source : member.sources()) {
        Place place = source.rows().isEmpty() ? null : placeOf.apply(source).place();
        if (place != null) {
          placed.add(new Placed(source, place, partOfRun(place)));
        }
      }
    }
    for (Placed one : placed) {
      Said said = one.part() == 0 ? null : crowdedOn(one, placed, members);
      if (said != null) {
        return said;
      }
    }
    return null;
  }

  private static Said crowdedOn(Placed rows, List<Placed> placed, List<Member> members) {
    // The least part of these rows on which the others hold each text.
    Map<String, Double> held = new LinkedHashMap<>();
    for (Placed other : placed) {
      if (isWithin(rows.place(), other.place())) {
        textShares(other.source())
            .forEach(
                (text, share) -> {
                  double least = Math.max(0, 1 - (1 - share) * other.part() / rows.part());
                  held.merge(text, least, Double::sum);
                });
      }
    }
    String values =
        rows.place().values().stream()
            .map(value -> "\"" + value + "\"")
            .collect(Collectors.joining(" or "));
    String where = "where \"" + rows.place().list().streamId() + "\" is " + values + ", ";
    for (Map.Entry<String, Double> text : held.entrySet()) {
      if (text.getValue() > 1 + 1e-9) {
        return noRoomFor(text.getKey(), text.getValue(), where);
      }
    }
    for (Member member : members) {
      if (member.sources().isEmpty() || !member.sources().get(0).rows().isEmpty()) {
        continue;
      }
      double room = 0;
      for (Map.Entry<String, Double> text : textShares(member.sources().get(0)).entrySet()) {
        double free = Math.max(0, 1 - held.getOrDefault(text.getKey(), 0.0));
        room += Math.min(free, text.getValue() / rows.part());
      }
      if (room <= 1 - 1e-9) {
        return new Said(
            where
                + "the other members of this <distinct> leave \""
                + member.name()
                + "\" enough texts for "
                + percentOf(room)
                + "% of the rows only, so a share moves",
            "Every row needs a text for each member that no other member holds there. Give \""
                + member.name()
                + "\" more texts, or lower the shares of the others on those rows.");
      }
    }
    return null;
  }

  /** Is every row of one place a row of the other? */
  private static boolean isWithin(Place one, Place other) {
    return one.list().streamId().equals(other.list().streamId())
        && other.values().containsAll(one.values());
  }

  private static String percentOf(double share) {
    BigDecimal percent = BigDecimal.valueOf(Math.floor(share * 10_000 + 0.5) / 100);
    return percent.signum() == 0 ? "0" : percent.stripTrailingZeros().toPlainString();
  }

  /** The part of the run's rows a place takes. */
  private static double partOfRun(Place place) {
    Deck.Shape shape = Deck.shape(place.list().weights());
    long taken = 0;
    for (int card = 0; card < shape.a().length; card++) {
      if (place.values().contains(place.list().values().get(card))) {
        taken += shape.a()[card];
      }
    }
    return (double) taken / shape.sum();
  }

  /** Two members that can print the same text, one of them on rows that no list tells. */
  private static Said dealtApart(List<Member> members, PlaceOf placeOf) {
    for (Member whole : members) {
      for (Member part : members) {
        String text = part == whole ? null : commonText(whole, part, placeOf);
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
                  + "\" stands on rows that only the run can tell: where they meet one is drawn "
                  + "again, so a share moves",
              "Members are dealt together when they stand on the same rows, or when a plain list "
                  + "of values says which rows those are. Give the two the same parent= or if=, or "
                  + "lists with no text in common.");
        }
      }
    }
    return null;
  }

  /** A text both members print, {@code part} on some of the rows, when either wrote shares. */
  private static String commonText(Member whole, Member part, PlaceOf placeOf) {
    for (Source wide : whole.sources()) {
      Set<String> texts = textShares(wide).keySet();
      for (Source narrow : part.sources()) {
        if (narrow.rows().isEmpty()
            || !(wide.asked() || narrow.asked())
            || wide.rows().equals(narrow.rows())) {
          continue;
        }
        Whereabouts where = placeOf.apply(narrow);
        if (where.place() != null || where.unread()) {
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
