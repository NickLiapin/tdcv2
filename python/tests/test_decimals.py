"""Arithmetic on the numbers as they are written, against answers worked out on fractions."""

from __future__ import annotations

import json
import math
from pathlib import Path

import pytest

from tdcv2.lib import decimals, numbers

FIXTURE = json.loads(
    (
        Path(__file__).resolve().parents[2] / "fixtures/cross-language/decimal-vectors.json"
    ).read_text(encoding="utf-8")
)

OPERATIONS = {
    "+": decimals.plus,
    "-": decimals.minus,
    "*": decimals.times,
    "/": decimals.divided_by,
    "%": decimals.remainder,
    "pow": decimals.power,
}


@pytest.mark.parametrize("op", OPERATIONS)
def test_an_operator_gives_the_double_nearest_to_the_exact_answer(op: str) -> None:
    vectors = [v for v in FIXTURE["arithmetic"] if v["op"] == op]
    assert len(vectors) > 5
    for v in vectors:
        got = OPERATIONS[op](float(v["a"]), float(v["b"]))
        assert got.hex() == float(v["value"]).hex(), v


def test_what_is_rounded_is_the_number_that_is_printed() -> None:
    for v in FIXTURE["rounding"]:
        assert numbers.to_fixed(float(v["number"]), v["decimals"]) == v["text"], v


def test_what_is_no_number_is_left_to_the_double() -> None:
    assert math.isnan(decimals.plus(math.nan, 1.0))
    assert decimals.times(math.inf, 2.0) == math.inf
    assert decimals.divided_by(1.0, 0.0) == math.inf
    assert math.isnan(decimals.divided_by(0.0, 0.0))
