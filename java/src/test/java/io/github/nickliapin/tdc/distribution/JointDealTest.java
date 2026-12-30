package io.github.nickliapin.tdc.distribution;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import io.github.nickliapin.tdc.prng.Permute;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.function.IntFunction;
import java.util.function.IntUnaryOperator;
import java.util.stream.Collectors;
import java.util.stream.IntStream;
import java.util.stream.Stream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Nested;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;
import org.junit.jupiter.params.provider.MethodSource;

/** Several decks dealt together: what a {@code <distinct>} keeps of the shares, and what it costs. */
class JointDealTest {

  private record Listed(List<String> texts, long[] weights) {}

  private static Listed listed(String values, String percent) {
    List<String> texts = List.of(values.split(","));
    return new Listed(texts, Deck.percentWeights(percent, texts.size()));
  }

  /** A list like one of names: every weight is light, and their sum is {@code total}. */
  private static Listed names(int n, long total) {
    long rest = total - (long) n * (n + 1) / 2;
    List<String> texts = IntStream.range(0, n).mapToObj(i -> "n" + i).toList();
    long[] weights =
        IntStream.range(0, n).mapToLong(i -> n - i + rest / n + (i < rest % n ? 1 : 0)).toArray();
    return new Listed(texts, weights);
  }

  private static final Listed HALF = listed("a,b,c", "50,30,20");
  private static final Listed THIRDS = listed("a,b,c", "33,33,34");

  private static List<Deck> alone(List<Listed> lists) {
    return IntStream.range(0, lists.size())
        .mapToObj(m -> Deck.of(lists.get(m).weights(), Permute.key("joint", "M" + m)))
        .toList();
  }

  /** The decks of the lists dealt together; every card whose text is asked lands in {@code asked}. */
  private static List<Deck> decksOf(List<Listed> lists, List<Integer> asked) {
    List<Deck> alone = alone(lists);
    List<List<JointDeal.Member>> members = new ArrayList<>();
    for (int m = 0; m < lists.size(); m++) {
      Listed held = lists.get(m);
      IntFunction<String> textOf =
          card -> {
            asked.add(card);
            return held.texts().get(card);
          };
      long crowd = JointDeal.crowdOf(Deck.shape(held.weights()), held.texts()::get);
      members.add(List.of(new JointDeal.Member(alone.get(m), textOf, crowd)));
    }
    return JointDeal.dealTogether(members, Long.MAX_VALUE).stream().flatMap(List::stream).toList();
  }

  private static List<List<String>> deal(List<Listed> lists, int count) {
    List<Deck> decks = decksOf(lists, new ArrayList<>());
    return IntStream.range(0, count)
        .mapToObj(
            row ->
                IntStream.range(0, lists.size())
                    .mapToObj(m -> lists.get(m).texts().get(decks.get(m).categoryAt(row)))
                    .toList())
        .toList();
  }

  private static long repeats(List<List<String>> rows) {
    return rows.stream().filter(row -> new HashSet<>(row).size() < row.size()).count();
  }

  private static Map<String, Integer> counted(Stream<String> texts) {
    Map<String, Integer> out = new HashMap<>();
    texts.forEach(text -> out.merge(text, 1, Integer::sum));
    return out;
  }

  @Test
  @DisplayName("both shares are kept and nothing repeats, from the first ten rows on")
  void keepsBothShares() {
    List<List<String>> rows = deal(List.of(HALF, HALF), 1000);
    assertEquals(0, repeats(rows));
    for (int m = 0; m < 2; m++) {
      int member = m;
      assertEquals(
          Map.of("a", 500, "b", 300, "c", 200), counted(rows.stream().map(r -> r.get(member))));
      assertEquals(
          Map.of("a", 5, "b", 3, "c", 2),
          counted(rows.subList(0, 10).stream().map(r -> r.get(member))));
    }
  }

  @Test
  @DisplayName("the rows that have no arrangement are left, and no more of them")
  void leavesWhatHasNoArrangement() {
    List<List<String>> rows = deal(List.of(listed("a,b", "60,40"), HALF), 1000);
    assertEquals(100, repeats(rows));
    assertEquals(Map.of("a", 600, "b", 400), counted(rows.stream().map(r -> r.get(0))));
    assertEquals(Map.of("a", 500, "b", 300, "c", 200), counted(rows.stream().map(r -> r.get(1))));
  }

  static List<List<Listed>> lightLists() {
    return List.of(
        List.of(names(200, 30_000), names(200, 30_000)),
        List.of(names(200, 30_011), names(200, 30_011)),
        List.of(names(200, 30_011), HALF));
  }

  @ParameterizedTest
  @MethodSource("lightLists")
  @DisplayName("a row of names costs ten rows, and not the whole block")
  void worksOutTenRows(List<Listed> lists) {
    List<Integer> asked = new ArrayList<>();
    List<Deck> decks = decksOf(lists, asked);
    for (int row = 0; row < 10; row++) {
      for (Deck deck : decks) {
        deck.categoryAt(row);
      }
    }
    assertEquals(20, asked.size());
  }

  static List<List<Listed>> partsOfAnySize() {
    return List.of(
        List.of(THIRDS, THIRDS),
        List.of(names(90, 5_011), names(90, 5_011)),
        List.of(names(120, 7_919), names(120, 7_919), names(120, 7_919)),
        List.of(names(90, 5_011), names(120, 7_919), THIRDS));
  }

  @ParameterizedTest
  @MethodSource("partsOfAnySize")
  @DisplayName("parts of any size repeat nothing and keep every window")
  void keepsEveryWindow(List<Listed> lists) {
    int count = 9_000;
    List<List<String>> rows = deal(lists, count);
    assertEquals(0, repeats(rows));
    List<Deck> alone = alone(lists);
    for (int m = 0; m < lists.size(); m++) {
      int member = m;
      Deck deck = alone.get(m);
      List<String> texts = lists.get(m).texts();
      for (int start = 0; start + deck.window() <= count; start += deck.window()) {
        int end = start + deck.window();
        assertEquals(
            counted(IntStream.range(start, end).mapToObj(r -> texts.get(deck.categoryAt(r)))),
            counted(rows.subList(start, end).stream().map(r -> r.get(member))));
      }
    }
  }

  static List<Listed> crowded() {
    return List.of(
        HALF,
        THIRDS,
        listed("a,b,a", "41,42,17"),
        new Listed(List.of("a", "b", "c", "a"), new long[] {50, 61, 7, 5}),
        new Listed(List.of("a", "b", "c", "a"), new long[] {500, 611, 72, 59}));
  }

  @ParameterizedTest
  @MethodSource("crowded")
  @DisplayName("no ten rows pass the crowd of a deck")
  void crowdIsABound(Listed held) {
    long crowd = JointDeal.crowdOf(Deck.shape(held.weights()), held.texts()::get);
    for (int seed = 0; seed < 20; seed++) {
      Deck deck = Deck.of(held.weights(), Permute.key("crowd", String.valueOf(seed)));
      IntUnaryOperator card = deck::categoryAt;
      for (int ten = 0; ten < deck.window(); ten += 10) {
        Map<String, Integer> on =
            counted(
                IntStream.range(ten, Math.min(ten + 10, deck.window()))
                    .map(card)
                    .mapToObj(held.texts()::get));
        int most = on.values().stream().mapToInt(Integer::intValue).max().orElse(0);
        assertTrue(most <= crowd, Arrays.toString(held.weights()) + " " + on);
      }
    }
  }

  /** Decks on some of the rows: those where K is M, or F. */
  @Nested
  @DisplayName("decks on some of the rows")
  class OnSomeOfTheRows {

    private final Listed deciding = listed("M,F", "40,60");
    private final Deck decidingDeck = named(deciding, "K");

    private static Deck named(Listed list, String name) {
      return Deck.of(list.weights(), Permute.key("joint", name));
    }

    /** A list of a member, and the value of K on whose rows it stands; null for every row. */
    private record Part(String on, Listed list) {}

    private JointDeal.Standing where(String value) {
      int[] laneOf =
          deciding.texts().stream().mapToInt(one -> one.equals(value) ? 0 : Tally.NONE).toArray();
      Tally rows = Tally.of(decidingDeck, 1, laneOf);
      return new JointDeal.Standing(
          rows::before, held -> rows.rowOf(0, held), decidingDeck.window());
    }

    private static JointDeal.Member member(
        Listed list, String name, JointDeal.Standing stands, boolean still) {
      IntFunction<String> textOf = list.texts()::get;
      long crowd = JointDeal.crowdOf(Deck.shape(list.weights()), textOf);
      return new JointDeal.Member(named(list, name), textOf, crowd, stands, still);
    }

    private List<List<Deck>> seated(List<List<Part>> sides) {
      List<List<JointDeal.Member>> members = new ArrayList<>();
      for (int m = 0; m < sides.size(); m++) {
        List<JointDeal.Member> decks = new ArrayList<>();
        for (Part part : sides.get(m)) {
          JointDeal.Standing stands = part.on() == null ? null : where(part.on());
          decks.add(member(part.list(), m + "#" + decks.size(), stands, false));
        }
        members.add(decks);
      }
      return JointDeal.dealTogether(members, Long.MAX_VALUE);
    }

    /** The text of every member on every row; blank where it has none. */
    private List<List<String>> rowsOf(List<List<Part>> sides, int count) {
      List<List<Deck>> decks = seated(sides);
      Map<String, JointDeal.Standing> places = Map.of("M", where("M"), "F", where("F"));
      List<List<String>> rows = new ArrayList<>();
      for (int row = 0; row < count; row++) {
        List<String> texts = new ArrayList<>();
        for (int m = 0; m < sides.size(); m++) {
          String text = "";
          for (int d = 0; d < sides.get(m).size(); d++) {
            Part part = sides.get(m).get(d);
            long place =
                part.on() == null ? row : places.get(part.on()).placeOf().applyAsLong(row);
            if (place >= 0) {
              text = part.list().texts().get(decks.get(m).get(d).categoryAt(place));
            }
          }
          texts.add(text);
        }
        rows.add(texts);
      }
      return rows;
    }

    private static long clashes(List<List<String>> rows) {
      return repeats(
          rows.stream().map(row -> row.stream().filter(text -> !text.isEmpty()).toList()).toList());
    }

    private static Map<String, Integer> of(List<List<String>> rows, int m) {
      return counted(rows.stream().map(row -> row.get(m)));
    }

    private final List<List<Part>> beside =
        List.of(
            List.of(new Part(null, HALF)),
            List.of(new Part("M", HALF), new Part("F", listed("c,d", "50,50"))));

    @Test
    @DisplayName("keep their shares, and so does the deck on every row beside them")
    void keepTheirShares() {
      List<List<String>> rows = rowsOf(beside, 1000);
      assertEquals(0, clashes(rows));
      assertEquals(Map.of("a", 500, "b", 300, "c", 200), of(rows, 0));
      Map<Boolean, List<List<String>>> byM =
          IntStream.range(0, 1000)
              .boxed()
              .collect(
                  Collectors.partitioningBy(
                      row -> decidingDeck.categoryAt(row) == 0,
                      Collectors.mapping(rows::get, Collectors.toList())));
      assertEquals(Map.of("a", 200, "b", 120, "c", 80), of(byM.get(true), 1));
      assertEquals(Map.of("c", 300, "d", 300), of(byM.get(false), 1));
    }

    @Test
    @DisplayName("get a text that fills their rows taken off the deck on every row")
    void makeRoom() {
      // c stands on 60 + 40 percent of the M rows, so the first deck prints none there.
      List<List<String>> rows =
          rowsOf(
              List.of(
                  List.of(new Part(null, listed("c,a,b", "40,40,20"))),
                  List.of(new Part("M", listed("c,b", "60,40"))),
                  List.of(
                      new Part("M", listed("a,b,c,d", "10,10,40,40")),
                      new Part("F", listed("d,b,a,c", "40,30,20,10")))),
              1000);
      assertEquals(0, clashes(rows));
      assertEquals(Map.of("a", 400, "b", 200, "c", 400), of(rows, 0));
      assertEquals(Map.of("", 600, "b", 160, "c", 240), of(rows, 1));
      assertEquals(Map.of("a", 160, "b", 220, "c", 220, "d", 400), of(rows, 2));
    }

    @Test
    @DisplayName("are read the same whichever place is asked for first")
    void readInAnyOrder() {
      List<Deck> decks = seated(beside).stream().flatMap(List::stream).toList();
      List<Deck> again = seated(beside).stream().flatMap(List::stream).toList();
      for (int d = 0; d < decks.size(); d++) {
        int[] inOrder = IntStream.range(0, 2500).map(decks.get(d)::categoryAt).toArray();
        for (int k = 0; k < 2500; k += 13) {
          int place = (int) (k * 1601L % 2500);
          assertEquals(inOrder[place], again.get(d).categoryAt(place));
        }
      }
    }

    @Test
    @DisplayName("keep the cards they were dealt where another column counts them")
    void stayStill() {
      Deck own = named(HALF, "B");
      List<List<Deck>> decks =
          JointDeal.dealTogether(
              List.of(
                  List.of(member(HALF, "A", null, false)),
                  List.of(member(HALF, "B", where("M"), true))),
              Long.MAX_VALUE);
      for (int place = 0; place < 800; place++) {
        assertEquals(own.categoryAt(place), decks.get(1).get(0).categoryAt(place));
      }
    }

    @Test
    @DisplayName("stop looking where no arrangement exists")
    void giveUp() {
      // Every M row holds a and b already, and the first deck has nothing else to print.
      List<List<String>> rows =
          rowsOf(
              List.of(
                  List.of(new Part(null, listed("a,b", "50,50"))),
                  List.of(new Part("M", listed("a,b", "50,50"))),
                  List.of(new Part("M", listed("b,a", "50,50")))),
              1000);
      assertEquals(Map.of("a", 500, "b", 500), of(rows, 0));
      assertEquals(400, clashes(rows));
    }

    @ParameterizedTest
    @CsvSource({"3, 10", "12, 100", "101, 1000"})
    @DisplayName("are worked out ten or a hundred rows at a time when no more are ever read")
    void fewRows(int most, int rows) {
      List<Long> asked = new ArrayList<>();
      JointDeal.Standing own = where("M");
      JointDeal.Standing counted =
          new JointDeal.Standing(
              idx -> {
                asked.add(idx);
                return own.placeOf().applyAsLong(idx);
              },
              own.rowOf(),
              own.window());
      List<List<Deck>> decks =
          JointDeal.dealTogether(
              List.of(
                  List.of(member(HALF, "A", null, false)),
                  List.of(member(HALF, "B", counted, false))),
              most);
      decks.get(0).get(0).categoryAt(0);
      assertEquals(rows, asked.size());
    }
  }
}
