"""Several decks dealt together: what a ``<distinct>`` keeps of the shares, and what it costs."""

from __future__ import annotations

from collections import Counter

import pytest

from tdcv2.distribution.deck import (
    Deck,
    category_at,
    deck_of,
    deck_shape,
    equal_weights,
    percent_weights,
)
from tdcv2.distribution.joint_deal import JointDeck, Standing, crowd_of, deal_together
from tdcv2.distribution.tally import deck_tally
from tdcv2.prng import permute

Listed = tuple[list[str], "tuple[int, ...] | list[int]"]


def listed(values: str, percent: str | None = None) -> Listed:
    texts = values.split(",")
    if percent is None:
        return texts, equal_weights(len(texts))
    return texts, percent_weights(percent, len(texts))


def names(n: int, total: int) -> Listed:
    """A list like one of names: every weight is light, and their sum is ``total``."""
    weights = [n - i for i in range(n)]
    rest = total - sum(weights)
    return (
        [f"n{i}" for i in range(n)],
        [w + rest // n + (1 if i < rest % n else 0) for i, w in enumerate(weights)],
    )


def alone(lists: list[Listed]) -> list[Deck]:
    return [deck_of(weights, permute.key("joint", f"M{m}")) for m, (_, weights) in enumerate(lists)]


def decks_of(lists: list[Listed], asked: list[int] | None = None) -> list[Deck]:
    def member(deck: Deck, texts: list[str], weights) -> JointDeck:
        def text_of(card: int) -> str:
            if asked is not None:
                asked.append(card)
            return texts[card]

        return JointDeck(deck, text_of, crowd_of(deck_shape(weights), texts.__getitem__))

    decks = zip(alone(lists), lists, strict=True)
    return [deck for (deck,) in deal_together([[member(d, *held)] for d, held in decks])]


def deal(lists: list[Listed], count: int) -> list[list[str]]:
    decks = decks_of(lists)
    return [
        [lists[m][0][category_at(deck, row)] for m, deck in enumerate(decks)]
        for row in range(count)
    ]


def repeats(rows: list[list[str]]) -> int:
    return sum(len(set(row)) < len(row) for row in rows)


HALF = listed("a,b,c", "50,30,20")
THIRDS = listed("a,b,c", "33,33,34")


def test_both_shares_are_kept_and_nothing_repeats_from_the_first_ten_rows_on():
    rows = deal([HALF, HALF], 1000)
    assert repeats(rows) == 0
    for m in (0, 1):
        assert Counter(row[m] for row in rows) == {"a": 500, "b": 300, "c": 200}
        assert Counter(row[m] for row in rows[:10]) == {"a": 5, "b": 3, "c": 2}


def test_the_rows_that_have_no_arrangement_are_left_and_no_more_of_them():
    rows = deal([listed("a,b", "60,40"), HALF], 1000)
    assert repeats(rows) == 100
    assert Counter(row[0] for row in rows) == {"a": 600, "b": 400}
    assert Counter(row[1] for row in rows) == {"a": 500, "b": 300, "c": 200}


@pytest.mark.parametrize(
    "lists",
    [
        [names(200, 30_000), names(200, 30_000)],
        [names(200, 30_011), names(200, 30_011)],
        [names(200, 30_011), HALF],
    ],
)
def test_a_row_of_names_costs_ten_rows_and_not_the_whole_block(lists):
    asked: list[int] = []
    decks = decks_of(lists, asked)
    for row in range(10):
        for deck in decks:
            category_at(deck, row)
    assert len(asked) == 20


@pytest.mark.parametrize(
    "lists",
    [
        [THIRDS, THIRDS],
        [names(90, 5_011), names(90, 5_011)],
        [names(120, 7_919), names(120, 7_919), names(120, 7_919)],
        [names(90, 5_011), names(120, 7_919), THIRDS],
    ],
)
def test_parts_of_any_size_repeat_nothing_and_keep_every_window(lists):
    count = 9_000
    rows = deal(lists, count)
    assert repeats(rows) == 0
    for m, deck in enumerate(alone(lists)):
        texts = lists[m][0]
        for start in range(0, count - deck.W + 1, deck.W):
            window = range(start, start + deck.W)
            assert Counter(rows[row][m] for row in window) == Counter(
                texts[category_at(deck, row)] for row in window
            )


@pytest.mark.parametrize(
    "held",
    [
        HALF,
        THIRDS,
        listed("a,b,a", "41,42,17"),
        (["a", "b", "c", "a"], [50, 61, 7, 5]),
        (["a", "b", "c", "a"], [500, 611, 72, 59]),
    ],
)
def test_no_ten_rows_pass_the_crowd_of_a_deck(held):
    texts, weights = held
    crowd = crowd_of(deck_shape(weights), texts.__getitem__)
    for seed in range(20):
        deck = deck_of(weights, permute.key("crowd", str(seed)))
        for ten in range(0, deck.W, 10):
            on = Counter(texts[category_at(deck, r)] for r in range(ten, min(ten + 10, deck.W)))
            assert max(on.values()) <= crowd


# Decks on some of the rows: those where K is M, or F.

K_TEXTS, K_WEIGHTS = listed("M,F", "40,60")
K_DECK = deck_of(K_WEIGHTS, permute.key("joint", "K"))


def where(value: str) -> Standing:
    rows = deck_tally(K_DECK, 1, [0 if text == value else -1 for text in K_TEXTS])
    return Standing(rows.before, lambda place: rows.row_of(0, place), K_DECK.W)


def deck_from(one: Listed, name: str, stands: Standing | None = None) -> JointDeck:
    texts, weights = one
    return JointDeck(
        deck_of(weights, permute.key("joint", name)),
        texts.__getitem__,
        crowd_of(deck_shape(weights), texts.__getitem__),
        stands,
    )


def rows_of(members: list, count: int) -> tuple[list[list[str | None]], list[list[Deck]]]:
    """The rows of members that are a list each, or the lists one has where K is M and where it is
    F; None where it has none. And their decks."""
    sides = [
        [(one, where(value)) for value, one in side.items()]
        if isinstance(side, dict)
        else [(side, None)]
        for side in members
    ]
    decks = deal_together(
        [
            [deck_from(one, f"{m}#{d}", stands) for d, (one, stands) in enumerate(side)]
            for m, side in enumerate(sides)
        ]
    )

    def text(m: int, row: int) -> str | None:
        for (one, stands), deck in zip(sides[m], decks[m], strict=True):
            place = row if stands is None else stands.place_of(row)
            if place is not None:
                return one[0][category_at(deck, place)]
        return None

    return [[text(m, row) for m in range(len(sides))] for row in range(count)], decks


def clashes(rows: list[list[str | None]]) -> int:
    return repeats([[text for text in row if text is not None] for row in rows])


def test_decks_on_some_of_the_rows_keep_their_shares_and_so_does_the_one_on_every_row():
    rows, _ = rows_of([HALF, {"M": HALF, "F": listed("c,d", "50,50")}], 1000)
    assert clashes(rows) == 0
    assert Counter(row[0] for row in rows) == {"a": 500, "b": 300, "c": 200}
    at = {
        value: Counter(
            row[1] for i, row in enumerate(rows) if K_TEXTS[category_at(K_DECK, i)] == value
        )
        for value in K_TEXTS
    }
    assert at == {"M": {"a": 200, "b": 120, "c": 80}, "F": {"c": 300, "d": 300}}


def test_a_text_that_fills_their_rows_is_taken_off_the_deck_on_every_row():
    # c stands on 60 + 40 percent of the M rows, so the first deck prints none there.
    rows, _ = rows_of(
        [
            listed("c,a,b", "40,40,20"),
            {"M": listed("c,b", "60,40")},
            {"M": listed("a,b,c,d", "10,10,40,40"), "F": listed("d,b,a,c", "40,30,20,10")},
        ],
        1000,
    )
    assert clashes(rows) == 0
    assert Counter(row[0] for row in rows) == {"a": 400, "b": 200, "c": 400}
    assert Counter(row[1] for row in rows) == {None: 600, "b": 160, "c": 240}
    assert Counter(row[2] for row in rows) == {"a": 160, "b": 220, "c": 220, "d": 400}


def test_decks_on_some_of_the_rows_are_read_the_same_whichever_place_is_asked_for_first():
    members = [HALF, {"M": HALF, "F": listed("c,d", "50,50")}]
    decks = [deck for side in rows_of(members, 0)[1] for deck in side]
    again = [deck for side in rows_of(members, 0)[1] for deck in side]
    for deck, other in zip(decks, again, strict=True):
        in_order = [category_at(deck, place) for place in range(2500)]
        for k in range(0, 2500, 13):
            place = k * 1601 % 2500
            assert category_at(other, place) == in_order[place]


def test_decks_another_column_counts_keep_the_cards_they_were_dealt():
    own = deck_from(HALF, "B", where("M"))
    _, (still,) = deal_together([[deck_from(HALF, "A")], [own._replace(still=True)]])
    for place in range(800):
        assert category_at(still, place) == category_at(own.deck, place)


def test_the_looking_stops_where_no_arrangement_exists():
    # Every M row holds a and b already, and the first deck has nothing else to print.
    asked: list[int] = []

    def counted() -> Standing:
        own = where("M")

        def place_of(idx: int) -> int | None:
            asked.append(idx)
            return own.place_of(idx)

        return own._replace(place_of=place_of)

    even = listed("a,b", "50,50")
    (first,), *_ = deal_together(
        [
            [deck_from(even, "A")],
            [deck_from(even, "B", counted())],
            [deck_from(listed("b,a", "50,50"), "C", counted())],
        ]
    )
    dealt = [category_at(first, row) for row in range(1000)]
    assert dealt.count(0) == 500
    assert len(asked) == 2000


def test_a_deck_with_few_rows_to_read_is_worked_out_ten_or_a_hundred_at_a_time():
    asked: list[int] = []
    own = where("M")

    def place_of(idx: int) -> int | None:
        asked.append(idx)
        return own.place_of(idx)

    counted = own._replace(place_of=place_of)
    for most, rows in ((3, 10), (12, 100), (101, 1000)):
        asked.clear()
        (first,), _ = deal_together([[deck_from(HALF, "A")], [deck_from(HALF, "B", counted)]], most)
        category_at(first, 0)
        assert len(asked) == rows
