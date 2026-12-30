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
from tdcv2.distribution.joint_deal import JointMember, crowd_of, deal_together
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
    def member(deck: Deck, texts: list[str], weights) -> JointMember:
        def text_of(card: int) -> str:
            if asked is not None:
                asked.append(card)
            return texts[card]

        return JointMember(deck, text_of, crowd_of(deck_shape(weights), texts.__getitem__))

    return deal_together([member(d, *held) for d, held in zip(alone(lists), lists, strict=True)])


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
