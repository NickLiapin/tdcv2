"""``tdc_math`` against the shared cross-language vectors, bit for bit.

The reference implementation checks that ``value`` is within 4 ulp of the true answer. What a port
has to show is that it returns the SAME double, at the arguments where a different order of
operations or a host libm would not: next to zeros and poles, and very far out.
"""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from tdcv2.math import tdc_math

VECTORS = json.loads(
    (Path(__file__).resolve().parents[2] / "fixtures/cross-language/math-vectors.json").read_text(
        encoding="utf-8"
    )
)["vectors"]


@pytest.mark.parametrize("name", sorted({v["fn"] for v in VECTORS}))
def test_every_function_gives_the_shared_double(name: str) -> None:
    function = getattr(tdc_math, name)
    for vector in VECTORS:
        if vector["fn"] == name:
            args = [float(a) for a in vector["args"]]
            assert function(*args).hex() == float(vector["value"]).hex(), f"{name}{tuple(args)}"
