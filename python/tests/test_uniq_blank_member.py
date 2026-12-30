"""Rows of a ``<uniq>`` group that share a blank are not compared pair by pair.

A member skipped by its ``parent=`` is blank on all of them, so only one column varies and a trade
moves whole records. Every repeated row used to be tried against every other: 20,000 rows took
twenty seconds, and each doubling took four times longer.
"""

from __future__ import annotations

from tdcv2.engine.uniq_pool import arrange_each_block


class _Counting:
    def __init__(self) -> None:
        self.asked = 0

    def has(self, _key: str) -> bool:
        self.asked += 1
        return False


def test_a_search_that_cannot_help_is_skipped() -> None:
    size = 2000
    columns = [[""] * size, [str(i % 1800) for i in range(size)]]
    taken = _Counting()
    assert arrange_each_block(columns, list(range(size)), None, taken, None) is None
    assert taken.asked <= size
