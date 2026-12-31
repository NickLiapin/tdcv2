"""What the options of a run may be, and the words all five implementations refuse one with."""

from __future__ import annotations

import math
import operator

#: The most rows a run can be asked for: what a row count can be in all five implementations.
MAX_COUNT = 2_147_483_647


def checked_count(count) -> int | None:
    """A whole number of rows, a numpy one included, or a refusal that names the option."""
    if count is None:
        return None
    try:
        whole = -1 if isinstance(count, bool) else operator.index(count)
    except TypeError:
        whole = -1
    if whole < 0:
        raise ValueError(f'invalid count "{count}" — expected a non-negative integer')
    if whole > MAX_COUNT:
        raise ValueError(f'invalid count "{count}" — the most is {MAX_COUNT}')
    return whole


def checked_engine(engine) -> str | None:
    if engine is None:
        return None
    if str(engine) not in ("1", "2", "3"):
        raise ValueError(
            f'invalid engine "{engine}" — expected "1" (in-memory), "2" (streaming), or "3" '
            "(exact-on-disk)"
        )
    return str(engine)


def checked_mode(mode) -> str | None:
    """What the run may cost. The order of the rows is the config's to say, with ``mode=``."""
    if mode is not None and mode not in ("memory", "disk"):
        raise ValueError(f'invalid mode "{mode}" — expected "memory" or "disk"')
    return mode


def checked_now(now) -> float | None:
    if now is not None and not (isinstance(now, (int, float)) and math.isfinite(now)):
        raise ValueError(f'invalid now "{now}" — expected milliseconds since the epoch')
    return now


def checked_seed(seed) -> str | None:
    """The seed as text: ``5`` is the seed ``"5"``."""
    return str(seed) if isinstance(seed, int) else seed
