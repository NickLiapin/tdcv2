"""The signed 64-bit domain every whole number in TDC lives in.

Python's own integers have no end, so the end has to be written down: a range, a counter or a sum
that leaves it is refused here at the same number as in the languages whose integers stop there.
"""

from __future__ import annotations

INT64_MIN = -(2**63)
INT64_MAX = 2**63 - 1


def is_int64(value: int) -> bool:
    return INT64_MIN <= value <= INT64_MAX
