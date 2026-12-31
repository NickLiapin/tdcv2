"""Writing a run's output so a failed run leaves the destination as it found it.

The output is written to ``<path>.partial`` beside the destination and renamed over it only once
the run has finished; a run that fails, or is stopped, removes the partial file and never touches
the destination. Two runs that write one destination at once have a partial file each — the second
takes ``<path>.2.partial`` — so neither can put its rows into the other's. The rename is within one
directory, so within one filesystem, and therefore atomic: a reader sees the old file or the new
one, never half of either.

Measured before this module, on all five implementations: a run that failed with ``-o out.csv``
truncated an existing ``out.csv`` to nothing — the previous, successful run's output gone — and one
of the five deleted it outright.

A symbolic link is resolved first and its TARGET written, so the link stays a link. A destination
that exists and is not a regular file (``-o /dev/stdout``, a named pipe) cannot be replaced by a
rename, so it is written directly — and so is one whose directory refuses a file beside it
(``/dev/stdout`` redirected to a file resolves to ``/dev/fd/1``). Both are written exactly as they
were before this module.
"""

from __future__ import annotations

import os
import stat
from collections.abc import Iterator
from contextlib import contextmanager, suppress
from itertools import count
from pathlib import Path
from typing import IO, Any

from ..scratch import hold, in_one_step, release


def partial_path(path: Path, n: int = 1) -> Path:
    """The partial file beside a destination: the ``n``th, when earlier ones are other runs'."""
    return path.with_name(path.name + (".partial" if n == 1 else f".{n}.partial"))


def _destination(path: Path) -> tuple[Path, bool]:
    """Where the bytes really go — the file behind a link — and whether a rename can replace it."""
    if not path.exists():
        return path, True
    real = Path(os.path.realpath(path))
    return real, real.is_file()


def _open_partial(target: Path, mode: str, kwargs: dict[str, Any]) -> tuple[Path, IO[Any]] | None:
    """A partial file of this run's own, or ``None`` when none can be made beside ``target``."""
    for n in count(1):
        path = partial_path(target, n)
        try:
            with in_one_step():
                # Made here or not at all: a file already there is another run's.
                out = path.open(mode.replace("w", "x"), **kwargs)
                hold(path)
        except FileExistsError:
            continue
        except OSError:
            return None
        _keep_permissions(target, path)
        return path, out
    return None  # pragma: no cover - `count` has no end


def _keep_permissions(target: Path, partial: Path) -> None:
    """A file written again stays as closed, or as open, as it was. Windows keeps none here."""
    if os.name != "posix":
        return
    # Nothing there yet, or a filesystem without permissions: none to keep.
    with suppress(OSError):
        os.chmod(partial, stat.S_IMODE(target.stat().st_mode) & 0o777)


@contextmanager
def open_atomically(path: str | Path, mode: str, **kwargs: Any) -> Iterator[IO[Any]]:
    """``open(path, mode)`` whose destination changes only if the ``with`` body completes.

    Lines end in ``\\n`` on every system: Python's own default writes ``\\r\\n`` on Windows, and
    the file would not be the one the same config gives anywhere else.
    """
    if "b" not in mode:
        kwargs.setdefault("newline", "\n")
    target, replaceable = _destination(Path(path))
    partial = _open_partial(target, mode, kwargs) if replaceable else None
    if partial is None:
        # In place, by the name it was given — exactly as before this module.
        with Path(path).open(mode, **kwargs) as out:
            yield out
        return
    temp, stream = partial
    try:
        with stream as out:
            yield out
        with in_one_step():
            # First, or the name would be free for another run while this one still meant to remove
            # it.
            release(temp)
            os.replace(temp, target)
    except BaseException:
        temp.unlink(missing_ok=True)
        release(temp)
        raise
