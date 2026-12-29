"""Whether a write failed because nobody reads the other end any more."""

from __future__ import annotations

import errno
import sys


def reader_left(error: OSError) -> bool:
    """True when ``error`` is a write into a pipe whose reader has closed it.

    ``tdcv2 big.tdc | head`` ends this way every time. Python has ``BrokenPipeError`` for it, and
    on Windows raises a plain ``OSError`` with ``EINVAL`` instead. A file name Windows does not
    allow is ``EINVAL`` as well; that one names the file.
    """
    if isinstance(error, BrokenPipeError):
        return True
    return sys.platform == "win32" and error.errno == errno.EINVAL and error.filename is None
