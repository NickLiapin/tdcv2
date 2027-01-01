package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.format.Whitespace;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.function.Predicate;

/**
 * What a generator pack reaches: every pack its body draws from, and every pack behind those.
 *
 * <p>Two questions need that walk. Can the pack run at all — does each address exist, and does none
 * of them lead back to where the walk started? And does its value belong to a whole column — a share
 * is declared, or a weighted list is drawn, however many packs away?
 *
 * <p>Both depend on the run's LOCALE: a body that draws {@code person.lastName} draws another file
 * under {@code ru} than under {@code en}. The question that a guess got wrong before: twelve shipped
 * full-name packs printed "Nagy László" on every row, because a body that says {@code
 * value="hu.person.lastName"} does not say the list on the other end carries weights.
 */
final class PackReach {

  private final DataPacks packs;
  private final Map<String, Optional<String>> faults = new ConcurrentHashMap<>();
  private final Map<String, Optional<String>> bodies = new ConcurrentHashMap<>();
  private final Map<String, Boolean> reached = new ConcurrentHashMap<>();

  PackReach(DataPacks packs) {
    this.packs = packs;
  }

  /**
   * Why the pack at a whole address cannot be used, or {@code null}. An address with nothing behind
   * it is no fault of a pack.
   */
  String fault(String address, String locale) {
    String key = address + "|" + locale;
    Optional<String> known = faults.get(key);
    if (known == null) {
      DataPacks.Entry entry = packs.find(address);
      known = Optional.ofNullable(entry == null ? null : faultOf(entry, locale, List.of()));
      faults.put(key, known);
    }
    return known.orElse(null);
  }

  private String faultInBody(DataPacks.Entry entry, String locale) {
    String key = entry.address() + "|" + locale;
    Optional<String> known = bodies.get(key);
    if (known == null) {
      // Answered first: two packs that draw from each other ask about each other.
      bodies.put(key, Optional.empty());
      known = Optional.ofNullable(BodyCheck.fault(packs, entry, locale));
      bodies.put(key, known);
    }
    return known.orElse(null);
  }

  private String faultOf(DataPacks.Entry entry, String locale, List<String> path) {
    if (entry.unusable() != null) {
      return entry.unusable();
    }
    String own = faultInBody(entry, locale);
    if (own != null) {
      return own;
    }
    List<String> trail = new ArrayList<>(path);
    trail.add(entry.address());
    for (PackBody.Draw draw : drawsOf(entry)) {
      String inside = localeOf(draw, locale);
      String target = packs.resolve(draw.address(), inside);
      int back = trail.indexOf(target);
      if (back >= 0) {
        List<String> circle = new ArrayList<>(trail.subList(back, trail.size()));
        circle.add(target);
        return "generator reference cycle: " + String.join(" → ", circle);
      }
      DataPacks.Entry next = packs.find(target);
      if (next == null) {
        if (TemplatePaths.BUILTIN.contains(draw.address())) {
          continue;
        }
        return TemplatePaths.isKnown(draw.address(), packs)
            ? "generator \""
                + entry.address()
                + "\" references \""
                + draw.address()
                + "\", which has no data for locale \""
                + inside
                + "\""
            : "generator \""
                + entry.address()
                + "\" references unknown address \""
                + draw.address()
                + "\"";
      }
      String fault = faultOf(next, locale, trail);
      if (fault != null) {
        return fault;
      }
    }
    return null;
  }

  /**
   * Whether the pack at a whole address is a generator that keeps a share, its own or that of a
   * weighted list it draws.
   *
   * <p>A share is a plan for a COLUMN. Asked for one row, the plan covers a column of one and the
   * row goes to the largest share, every time and for every seed. A plain LIST answers no even when
   * it is weighted: whoever draws one lays its quota out already.
   */
  boolean needsWholeColumn(String address, String locale) {
    return fromGenerator(
        address, locale, "share", e -> e.weighted() || (e.body() != null && e.body().declaresShare()));
  }

  /**
   * Whether the pack at a whole address reaches a weighted choice in an advanced_regex, {@code
   * (?%{70:RU;30:US})}. Which rows reach the choice is known only as the pattern is walked, so no
   * engine but the in-memory one can keep its shares, in a pack as outside one.
   */
  boolean hasWeightedChoice(String address, String locale) {
    return fromGenerator(
        address, locale, "choice", e -> e.body() != null && e.body().weightedChoice());
  }

  private boolean fromGenerator(
      String address, String locale, String name, Predicate<DataPacks.Entry> sought) {
    DataPacks.Entry entry = packs.find(address);
    return entry != null
        && entry.body() != null
        && reaches(entry, locale, name, sought, new HashSet<>());
  }

  private boolean reaches(
      DataPacks.Entry entry,
      String locale,
      String name,
      Predicate<DataPacks.Entry> sought,
      Set<String> visiting) {
    if (sought.test(entry)) {
      return true;
    }
    String key = name + "|" + entry.address() + "|" + locale;
    Boolean known = reached.get(key);
    if (known != null) {
      return known;
    }
    // A circle is reported on its own, so here it only has to end.
    if (!visiting.add(key)) {
      return false;
    }
    boolean answer = false;
    for (PackBody.Draw draw : drawsOf(entry)) {
      DataPacks.Entry next = packs.find(packs.resolve(draw.address(), localeOf(draw, locale)));
      if (next != null && reaches(next, locale, name, sought, visiting)) {
        answer = true;
        break;
      }
    }
    visiting.remove(key);
    reached.put(key, answer);
    return answer;
  }

  private static List<PackBody.Draw> drawsOf(DataPacks.Entry entry) {
    return entry.body() == null ? List.of() : entry.body().draws();
  }

  /** The locale one draw is read in: its own {@code local=}, or the run's. */
  private static String localeOf(PackBody.Draw draw, String locale) {
    return draw.local() == null || Whitespace.trim(draw.local()).isEmpty() ? locale : Whitespace.trim(draw.local());
  }
}
