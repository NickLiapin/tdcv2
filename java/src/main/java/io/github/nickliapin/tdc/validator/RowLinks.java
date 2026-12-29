package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.generators.FileGen;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * The ways a {@code row=} link stops linking anything: a mixed {@code order=}, members reading
 * different files, and members reading one file two ways.
 *
 * <p>{@code row="k"} exists to keep a record together: every generator carrying the key reads the
 * SAME line of the CSV, so {@code first_name} and {@code last_name} belong to one person. The
 * members are free to stand in different sequences and in the cases of a {@code <mix>} or a {@code
 * <switch>}, so all of this is asked once the whole {@code <env>} has been walked. The order used
 * to be asked of one sequence at a time, and the same link written over two of them passed.
 */
final class RowLinks {

  private RowLinks() {}

  /**
   * A {@code <gen>} carrying a {@code row=}, and the table its rows are.
   *
   * @param table a {@code <pool>} by name, or null for the run's own rows. A pool numbers its
   *     members apart from the run's rows, so one key in both is two links.
   */
  record Member(String table, TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String key() {
      return text("row");
    }

    String text(String name) {
      return Whitespace.trim(attrs.getOrDefault(name, ""));
    }
  }

  /** One complaint, and the attribute of {@code gen} it is about. */
  record Problem(
      String code,
      String message,
      String hint,
      TDCParser.SelfClosingElementContext gen,
      String attr) {}

  private record Link(String table, String key) {}

  static List<Problem> check(List<Member> members) {
    // A link is a key with more than one member, in the order the keys are met.
    Map<Link, List<Member>> links = new LinkedHashMap<>();
    for (Member member : members) {
      links
          .computeIfAbsent(new Link(member.table(), member.key()), k -> new ArrayList<>())
          .add(member);
    }
    links.values().removeIf(group -> group.size() < 2);
    List<Problem> found = new ArrayList<>();
    links.values().forEach(group -> order(group, found));
    links.values().forEach(group -> source(group, found));
    return found;
  }

  /**
   * {@code order="sequential"} on SOME members of a link.
   *
   * <p>It picks a line too — by the row's position. Two rules choosing the same line, and only one
   * can win: measured on the files guide's own users.csv, John was paired with Johnson when John is
   * Smith. Narrow on purpose: when EVERY member is sequential they agree and the records hold.
   */
  private static void order(List<Member> group, List<Problem> found) {
    List<Member> walking =
        group.stream().filter(m -> "sequential".equals(m.text("order"))).toList();
    if (walking.isEmpty() || walking.size() == group.size()) {
      return;
    }
    found.add(
        new Problem(
            "TDC282",
            "order=\"sequential\" on part of the row=\"" + group.get(0).key() + "\" link: "
                + walking.size() + " of " + group.size() + " members walk the file in order and "
                + (group.size() - walking.size())
                + " pick a line per record, so they stop reading the same line",
            "row= exists to keep the fields of one record together. Either give every member of the "
                + "link order=\"sequential\", so they walk in step, or drop it from this one.",
            walking.get(0).gen(),
            "order"));
  }

  /**
   * Members of one link that read DIFFERENT files, or one file two ways.
   *
   * <p>One line of one file is what a link is, so two files under one key is not a request the
   * engine can grant — and the two engines did not agree on how to fail it. The in-memory engine
   * threw {@code row link "k" cannot mix different file sources}: no code, no line, no file. The
   * streaming engine granted it, pairing the two files by proportion, which for a 3-row file and a
   * 2-row file gave ann/10, ann/10, ann/10, cal/20 — a join nobody asked for, printed as data. Two
   * members legitimately read different columns of one file; that is what makes it a record.
   */
  private static void source(List<Member> group, List<Problem> found) {
    Member first = group.get(0);
    for (Member member : group.subList(1, group.size())) {
      if (member.text("src").equals(first.text("src"))) {
        reading(first, member, found);
      } else if (member.attrs().containsKey("src")) {
        found.add(
            new Problem(
                "TDC298",
                "row=\"" + member.key() + "\" links two different files: this one reads \""
                    + member.text("src") + "\" and another member reads \"" + first.text("src")
                    + "\"",
                "A link is one LINE of one file, so there is no line that belongs to both. Point "
                    + "every member of the link at the same src=, or give this one its own row= "
                    + "key.",
                member.gen(),
                "src"));
      }
    }
  }

  /**
   * Members of one link that read ONE file two ways.
   *
   * <p>{@code column="first_name"} always skips the heading line, and {@code column="2"} counts it
   * as data unless {@code header="true"} says otherwise — so line 3 of one is line 4 of the other,
   * and James was printed beside Smith of the next record. Two delimiters cut the same line into
   * different cells. What is compared is what the run will do, not the attributes: a named column
   * agrees with a numbered one that has {@code header="true"}, and {@code delimiter="comma"} with
   * no delimiter at all.
   */
  private static void reading(Member first, Member member, List<Problem> found) {
    FileGen.CsvReading one = FileGen.csvReading(first.attrs());
    FileGen.CsvReading other = FileGen.csvReading(member.attrs());
    if (one == null || other == null) {
      return;
    }
    String intro = "row=\"" + member.key() + "\" reads one file two ways: ";
    if (one.skipHeader() != other.skipHeader()) {
      String here = other.skipHeader() ? "skips" : "reads";
      String there = other.skipHeader() ? "reads" : "skips";
      found.add(
          new Problem(
              "TDC298",
              intro + "this member " + here + " the first line and another member " + there + " it",
              "A link is one LINE of one file, and these two count the lines differently, so a "
                  + "record would be made of two. A column named by its heading always skips the "
                  + "first line; give every numbered one in the link header=\"true\", or number "
                  + "them all.",
              member.gen(),
              member.attrs().containsKey("header") ? "header" : "row"));
    }
    if (one.delimiter() != other.delimiter()) {
      found.add(
          new Problem(
              "TDC298",
              intro + "this member splits a line at \"" + shown(other.delimiter())
                  + "\" and another member at \"" + shown(one.delimiter()) + "\"",
              "A link is one LINE of one file, cut into cells one way. Give every member of the "
                  + "link the same delimiter=.",
              member.gen(),
              member.attrs().containsKey("delimiter") ? "delimiter" : "row"));
    }
  }

  /** A tab is printed the way {@code delimiter=} writes it. */
  private static String shown(char delimiter) {
    return delimiter == '\t' ? "\\t" : String.valueOf(delimiter);
  }
}
