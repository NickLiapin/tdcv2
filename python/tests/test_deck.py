"""The shared deck vectors, read the way every port reads them.

A deck is the one layout every exact share is dealt from — ``percent=``, weighted packs and files,
``<mix>``, repeat lengths, number length groups — so it is the one piece of arithmetic that has to
agree bit for bit before any config can. Every key, weight source, shape, rescale, deal and repeat
slot is recomputed here from what the file states and compared with what it pins.
"""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from tdcv2.distribution import deck, even_deal, tally
from tdcv2.generators import repeat as repeat_gen
from tdcv2.prng import permute

FIXTURES = Path(__file__).resolve().parents[2] / "fixtures" / "cross-language"
_MANIFEST = json.loads((FIXTURES / "manifest.json").read_text(encoding="utf-8"))
VECTORS = json.loads(
    (FIXTURES / _MANIFEST["vectorFiles"]["deck"]).read_text(encoding="utf-8"),
)


def _shape(weights: list[int]) -> dict:
    shape = deck.deck_shape(weights)
    return {"a": list(shape.a), "S": shape.S, "W": shape.W, "q": list(shape.q)}


def _ranks(dealt: deck.Deck) -> tally.Tally:
    """Every category a group of its own."""
    count = len(dealt.q)
    return tally.deck_tally(dealt, count, range(count))


def test_the_file_uses_schema_1_and_pins_every_section() -> None:
    assert VECTORS["schemaVersion"] == 1
    for section in ("windowKey", "permuteKey", "weights", "rescale", "deals", "tallies", "repeats"):
        assert VECTORS[section], section
    assert VECTORS["evenSlots"]
    assert VECTORS["wholeRun"]


@pytest.mark.parametrize("v", VECTORS["windowKey"], ids=lambda v: f"{v['key']}-{v['w']}")
def test_window_key(v: dict) -> None:
    assert deck.window_key(v["key"], v["w"]) == v["expected"]


@pytest.mark.parametrize("v", VECTORS["evenSlots"], ids=lambda v: f"{v['n']}-{v['key']}")
def test_a_window_is_dealt_evenly_place_by_place(v: dict) -> None:
    dealt = even_deal.even_deal(v["n"])
    assert [even_deal.even_slot(o, dealt, v["key"]) for o in v["places"]] == v["slots"]


@pytest.mark.parametrize("n", [10, 30, 40, 60, 70, 97, 100, 300, 1000, 1237, 12345, 160000])
def test_a_run_of_rows_reads_the_cards_single_rows_read(n: int) -> None:
    dealt = even_deal.even_deal(n)
    rows = min(n, 2500)
    key = even_deal.window_key(99, 2)
    single = [even_deal.even_slot(o, dealt, key) for o in range(rows)]
    assert len(set(single)) == rows
    for start, stop in ((0, rows), (rows // 3, rows // 2 + 1), (rows - 1, rows), (5, 5)):
        assert even_deal.even_run(start, stop, dealt, key) == single[start:stop]
    tail = range(max(0, n - 25), n)
    assert even_deal.even_run(tail[0], n, dealt, key) == [
        even_deal.even_slot(o, dealt, key) for o in tail
    ]
    # Asked for one after another, the rows come from a block worked out at the second question.
    assert [even_deal.even_slot_at(2 * n + o, dealt, 99) for o in range(rows)] == single


@pytest.mark.parametrize("v", VECTORS["permuteKey"], ids=lambda v: f"{v['seed']}|{v['stream']}")
def test_permute_key(v: dict) -> None:
    assert permute.key(v["seed"], v["stream"]) == v["expected"]


@pytest.mark.parametrize("v", VECTORS["weights"], ids=lambda v: json.dumps(v, sort_keys=True))
def test_a_weight_source_becomes_the_pinned_integers_and_shape(v: dict) -> None:
    source = v["source"]
    if source == "mask":
        weights = deck.mask_weights(v["mask"], v["valueCount"])
    elif source == "equal":
        weights = list(deck.equal_weights(v["valueCount"]))
    elif source == "decimal":
        weights = deck.decimal_weights(v["values"])
    else:
        weights = v["weights"]
    assert list(weights) == v["weights"]
    assert _shape(weights) == v["shape"]


@pytest.mark.parametrize("v", VECTORS["rescale"], ids=lambda v: json.dumps(v["weights"]))
def test_a_deck_heavier_than_2_30_seats_rescales_to_the_pinned_shape(v: dict) -> None:
    assert _shape(v["weights"]) == v["shape"]
    assert v["shape"]["S"] <= 2**30


@pytest.mark.parametrize("v", VECTORS["deals"], ids=lambda v: f"{v['seed']}|{v['stream']}")
def test_a_deck_deals_the_pinned_slot_category_and_rank(v: dict) -> None:
    key = permute.key(v["seed"], v["stream"])
    assert key == v["key"]
    dealt = deck.deck_of(v["weights"], key)
    assert v["W"] == dealt.W
    ranks = _ranks(dealt)
    for row in v["rows"]:
        assert deck.slot_at(dealt, row["idx"]) == row["slot"], row
        assert deck.category_at(dealt, row["idx"]) == row["category"], row
        # A row far down the file has no pinned rank: the ranks are counted from the first row.
        if "rank" in row:
            assert ranks.before(row["idx"]) == row["rank"], row


@pytest.mark.parametrize("v", VECTORS["tallies"], ids=lambda v: json.dumps(v["lanes"]))
def test_the_rows_of_a_group_are_counted_in_the_order_of_the_file(v: dict) -> None:
    dealt = deck.deck_of(v["weights"], permute.key(v["seed"], v["stream"]))
    counted = tally.deck_tally(dealt, max(v["lanes"]) + 1, v["lanes"])
    for row in v["rows"]:
        assert counted.before(row["idx"]) == row["before"], row
        assert list(counted.totals(row["idx"])) == row["totals"], row


@pytest.mark.parametrize("v", VECTORS["wholeRun"], ids=lambda v: f"{v['n']}-{v['stream']}")
def test_a_uniq_member_is_dealt_from_one_window_the_size_of_its_population(v: dict) -> None:
    dealt = deck.deck_for_whole_run(v["n"], v["weights"], v["seed"], v["stream"])
    assert dealt.key == v["key"]
    assert v["n"] == dealt.W
    assert list(dealt.q) == v["q"]
    assert sum(v["q"]) == v["n"]
    ranks = _ranks(dealt)
    for row in v["rows"]:
        assert deck.slot_at(dealt, row["idx"]) == row["slot"], row
        assert deck.category_at(dealt, row["idx"]) == row["category"], row
        assert ranks.before(row["idx"]) == row["rank"], row


@pytest.mark.parametrize("v", VECTORS["repeats"], ids=lambda v: json.dumps(v["repeat"]))
def test_repeat_slots_follow_the_lengths_deck(v: dict) -> None:
    spec = v["repeat"]
    lengths = spec.get("lengths")
    deal = repeat_gen.RepeatDeal(
        repeat_gen.Spec(
            spec["min"],
            spec["max"],
            ",",
            None if lengths is None else tuple(float(x) for x in lengths),
        ),
        v["seed"],
        v["stream"],
    )
    for row in v["rows"]:
        assert deal.at(row["p"]) == (row["keep"], row["start"]), row
        assert deal.keep_at(row["p"]) == row["keep"], row
