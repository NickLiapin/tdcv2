"""Counting a group's rows in the order of the file (distribution/tally.py)."""

from __future__ import annotations

from collections.abc import Sequence

from tdcv2.distribution import deck, tally
from tdcv2.prng import permute

KEY = permute.key("tally-seed", "Column")


def _counted(d: deck.Deck, n: int, lane_of: Sequence[int]) -> list[int | None]:
    """The rank every row must get: how many earlier rows count in the same lane."""
    seen: dict[int, int] = {}
    out: list[int | None] = []
    for i in range(n):
        lane = lane_of[deck.category_at(d, i)]
        if lane < 0:
            out.append(None)
            continue
        out.append(seen.get(lane, 0))
        seen[lane] = seen.get(lane, 0) + 1
    return out


class TestADeckTalliedInRowOrder:
    DECK = deck.deck_of([37, 41, 22], KEY)
    EACH = (0, 1, 2)
    EXPECTED = _counted(DECK, 2500, EACH)

    def test_each_value_s_rows_are_numbered_0_1_2_in_the_order_of_the_rows(self) -> None:
        t = tally.deck_tally(self.DECK, 3, self.EACH)
        assert [t.before(i) for i in range(2500)] == self.EXPECTED

    def test_a_row_has_the_same_number_whichever_rows_were_asked_for_before_it(self) -> None:
        t = tally.deck_tally(self.DECK, 3, self.EACH)
        for k in range(2500):
            i = k * 1601 % 2500
            assert t.before(i) == self.EXPECTED[i]

    def test_several_values_count_as_one_lane_and_a_card_in_no_lane_is_left_out(self) -> None:
        lane_of = (0, -1, 0)
        t = tally.deck_tally(self.DECK, 1, lane_of)
        assert [t.before(i) for i in range(1000)] == _counted(self.DECK, 1000, lane_of)

    def test_a_number_is_given_to_the_rows_of_the_lane_asked_about_only(self) -> None:
        t = tally.deck_tally(self.DECK, 3, self.EACH)
        for k in range(2500):
            i = k * 1601 % 2500
            card = deck.category_at(self.DECK, i)
            assert t.card(i) == card
            assert [t.number(i, lane) for lane in range(3)] == [
                self.EXPECTED[i] if lane == card else None for lane in range(3)
            ]

    def test_it_finds_the_row_of_a_number(self) -> None:
        t = tally.deck_tally(self.DECK, 3, self.EACH)
        for i, rank in enumerate(self.EXPECTED):
            assert t.row_of(deck.category_at(self.DECK, i), rank or 0) == i

    def test_it_says_how_much_each_lane_holds_before_a_row(self) -> None:
        t = tally.deck_tally(self.DECK, 3, self.EACH)
        for n in (0, 1, 99, 100, 101, 250, 2500):
            want = [0, 0, 0]
            for i in range(n):
                want[deck.category_at(self.DECK, i)] += 1
            assert t.totals(n) == want

    def test_each_card_adds_a_step_of_its_own(self) -> None:
        steps = (1, 2, 3)
        t = tally.deck_tally(self.DECK, 1, (0, 0, 0), steps)
        total = 0
        for i in range(1000):
            assert t.before(i) == total
            total += steps[deck.category_at(self.DECK, i)]


class TestAWindowLongerThanOneStretchOfMemory:
    # 20,011 is prime, so its rows never line up with a power of two.
    DECK = deck.deck_of([7000, 13011], KEY)
    ROWS = 3 * 20011 + 500
    EXPECTED = _counted(DECK, ROWS, (0, 1))

    def test_every_row_is_numbered_reading_forward(self) -> None:
        assert self.DECK.W == 20011
        t = tally.deck_tally(self.DECK, 2, (0, 1))
        assert [t.before(i) for i in range(self.ROWS)] == self.EXPECTED

    def test_a_row_reached_by_a_jump_forward_or_back_has_the_same_number(self) -> None:
        t = tally.deck_tally(self.DECK, 2, (0, 1))
        for i in (45_000, 45_001, 3, 19_999, 60_100, 20_011, 20_010, 0, 59_000):
            assert t.before(i) == self.EXPECTED[i]

    def test_a_reader_that_looks_ahead_and_comes_back_is_answered(self) -> None:
        t = tally.deck_tally(self.DECK, 2, (0, 1))
        for i in range(0, 8700, 100):
            assert t.before(i + 300) == self.EXPECTED[i + 300]
            assert t.before(i) == self.EXPECTED[i]


class TestAColumnWithNoWindowOfItsOwn:
    def test_it_is_counted_from_the_first_row(self) -> None:
        asked: list[int] = []

        def cards_at(start: int, stop: int) -> list[int]:
            asked.extend(range(start, stop))
            return [i % 3 - 1 for i in range(start, stop)]

        t = tally.Tally(2, cards_at)
        assert t.before(0) is None
        assert t.before(10_000) == 3333
        assert t.before(9_999) is None
        assert t.before(9_998) == 3332
        assert t.totals(9_999) == [3333, 3333]
        # A row is worked out once however often its neighbours are asked for, and no row below
        # the ones asked for is read at all.
        assert len(asked) < 2 * 10_001
        assert max(asked) == 10_000

    def test_one_row_is_read_without_counting_anything(self) -> None:
        asked: list[int] = []

        def cards_at(start: int, stop: int) -> list[int]:
            asked.extend(range(start, stop))
            return [0] * (stop - start)

        t = tally.Tally(1, cards_at)
        assert t.card(5_000_000) == 0
        assert t.number(5_000_000, 1) is None
        assert asked == [5_000_000, 5_000_000]


def test_a_deck_dealt_once_over_the_whole_run_is_numbered_in_row_order_too() -> None:
    d = deck.deck_for_whole_run(777, [20, 80], "seed", "G")
    t = tally.deck_tally(d, 2, (0, 1))
    assert [t.before(i) for i in range(777)] == _counted(d, 777, (0, 1))
    assert t.totals(777) == list(d.q)
