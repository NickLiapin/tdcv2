"""A lock that a run carries: one thread at a time works a row out.

The columns of a streaming run remember the last row they were asked about, in a dozen places: the
number of a row in its group, the elements of its list, the pool built for it. A second thread on
another row would find half of its own row there and half of the first one's. Python runs one thread
at a time anyway, so waiting for the row in hand costs nothing that threads could have won.
"""

from __future__ import annotations

import threading
from types import TracebackType


class OneAtATime:
    """``with`` it, one thread at a time; the thread that holds it may ask again."""

    __slots__ = ("_lock",)

    def __init__(self) -> None:
        self._lock = threading.RLock()

    def __enter__(self) -> None:
        self._lock.acquire()

    def __exit__(
        self,
        kind: type[BaseException] | None,
        error: BaseException | None,
        trace: TracebackType | None,
    ) -> None:
        self._lock.release()

    def __deepcopy__(self, _memo: dict[int, object]) -> OneAtATime:
        """The same lock: a copied run still reads through the columns of the first."""
        return self

    def __reduce__(self) -> tuple[type[OneAtATime], tuple[()]]:
        """A lock of its own in another process; ``threading`` refuses to pickle one."""
        return OneAtATime, ()
