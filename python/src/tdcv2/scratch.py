"""The files a run makes for itself, and their removal however the run ends.

A hunt for repeated records over a large run keeps its piles on disk, and ``-o`` is written beside
its destination first. Both are gone when the run finishes or fails: the code that made them removes
them. A run stopped from outside, by Ctrl-C or a ``kill``, never gets there, so everything of the
kind is written down here, and the command line (``removed_when_stopped``) removes it first and
stops then.

The folders go where the system keeps temporary files and never beside the config: a config may sit
in a folder that cannot be written to, and the rows must not depend on that.
"""

from __future__ import annotations

import os
import shutil
import signal
import tempfile
import threading
from collections.abc import Iterator
from contextlib import contextmanager, suppress
from pathlib import Path

_held: set[Path] = set()


def hold(path: Path) -> None:
    """``path`` goes with the run if it is stopped before ``release``."""
    _held.add(path)


def release(path: Path) -> None:
    """``path`` is gone, or is the run's output now: nothing is to be removed."""
    _held.discard(path)


class Folder:
    """A folder of the run's own among the system's temporary files, made when it is first asked
    for."""

    def __init__(self, prefix: str) -> None:
        self._prefix = prefix
        self._path: Path | None = None

    def path(self) -> Path:
        if self._path is None:
            self._path = _make(self._prefix)
            hold(self._path)
        return self._path

    def remove(self) -> None:
        if self._path is not None:
            shutil.rmtree(self._path, ignore_errors=True)
            release(self._path)
            self._path = None


def _make(prefix: str) -> Path:
    setting = "TEMP" if os.name == "nt" else "TMPDIR"
    root = os.environ.get(setting, "")
    try:
        root = tempfile.gettempdir()
        return Path(tempfile.mkdtemp(prefix=prefix, dir=root))
    except OSError:
        raise OSError(
            f'cannot write temporary files to "{root}" — set {setting} to a folder that can be '
            "written to"
        ) from None


@contextmanager
def removed_when_stopped() -> Iterator[None]:
    """While this is open, Ctrl-C, a ``kill`` and a closed terminal leave nothing of the run.

    For the command line: what a signal does belongs to the program, never to a library in it.
    """
    before = {}
    if threading.current_thread() is threading.main_thread():
        for name in ("SIGINT", "SIGTERM", "SIGHUP"):
            number = getattr(signal, name, None)
            # `nohup` and a shell's background jobs have a signal ignored, and it stays ignored.
            if number is not None and signal.getsignal(number) not in (signal.SIG_IGN, None):
                before[number] = signal.signal(number, _stopped)
    try:
        yield
    finally:
        for number, handler in before.items():
            signal.signal(number, handler)


def _stopped(number: int, _frame: object) -> None:
    for path in list(_held):
        if path.is_dir():
            shutil.rmtree(path, ignore_errors=True)
        else:
            with suppress(OSError):
                path.unlink()
    if os.name == "posix":
        # Ended by the signal itself, which is what a shell or a supervisor looks at.
        signal.signal(number, signal.SIG_DFL)
        os.kill(os.getpid(), number)
    os._exit(128 + number)
