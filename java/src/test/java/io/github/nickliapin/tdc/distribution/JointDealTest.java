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
import java.util.stream.IntStream;
import java.util.stream.Stream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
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
    List<JointDeal.Member> members = new ArrayList<>();
    for (int m = 0; m < lists.size(); m++) {
      Listed held = lists.get(m);
      IntFunction<String> textOf =
          card -> {
            asked.add(card);
            return held.texts().get(card);
          };
      long crowd = JointDeal.crowdOf(Deck.shape(held.weights()), held.texts()::get);
      members.add(new JointDeal.Member(alone.get(m), textOf, crowd));
    }
    return JointDeal.dealTogether(members);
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
}
