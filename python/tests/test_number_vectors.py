"""How a number becomes text and is read back, and a counter at its edges."""

from __future__ import annotations

import json
import struct
from pathlib import Path

import pytest

from tdcv2.generators import counter
from tdcv2.lib import numbers
from tdcv2.prng import rand

FIXTURES = Path(__file__).resolve().parents[2] / "fixtures" / "cross-language"


def test_a_double_prints_as_the_reference_prints_it():
    vectors = json.loads((FIXTURES / "number-vectors.json").read_text(encoding="utf-8"))["vectors"]
    assert len(vectors) > 400
    for v in vectors:
        value = struct.unpack(">d", bytes.fromhex(v["bits"]))[0]
        assert (v["bits"], numbers.to_text(value)) == (v["bits"], v["text"])


def test_a_text_counts_as_the_number_the_reference_reads():
    reads = json.loads((FIXTURES / "number-vectors.json").read_text(encoding="utf-8"))["reads"]
    assert len(reads) > 80
    for r in reads:
        value = numbers.parse(r["text"])
        bits = "NaN" if value != value else struct.pack(">d", value).hex()
        assert (r["text"], bits) == (r["text"], r["bits"])


def test_a_range_wider_than_one_draw_reads_its_draws_as_one_integer():
    vectors = json.loads((FIXTURES / "range-vectors.json").read_text(encoding="utf-8"))["vectors"]
    assert len(vectors) > 100
    for v in vectors:
        size = int(v["size"])
        assert (size, rand.draws_needed(size)) == (size, len(v["draws"]))
        assert (size, rand.offset_of(size, v["draws"])) == (size, int(v["offset"]))


@pytest.mark.parametrize(
    ("value", "step", "up", "expected"),
    [
        ("0", "9223372036854775807", True, "9223372036854775807"),
        ("0", "-9223372036854775808", True, "-9223372036854775808"),
        ("-1", "9223372036854775807", False, "-9223372036854775808"),
    ],
)
def test_a_counter_reaches_the_ends_of_sixty_four_bits(value, step, up, expected):
    assert counter.value_at({"value": value, "step": step}, 1, up) == expected


def test_a_counter_past_the_end_is_refused_by_name():
    with pytest.raises(ValueError, match="a counter cannot reach 9223372036854775808: it is"):
        counter.value_at({"value": "0", "step": "-9223372036854775808"}, 1, False)


def test_doubles_add_left_to_right():
    # Python 3.12's own sum() answers 1.0 here, and the other languages do not.
    assert numbers.add_up([0.1] * 10) == 0.9999999999999999
