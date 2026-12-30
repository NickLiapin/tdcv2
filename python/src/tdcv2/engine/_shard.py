"""One worker of a split run, as its own process.

Run as ``python -m tdcv2.engine._shard <count> <size> <blocks> <stride> <offset>``. It exists as a
module rather than as a function handed to ``multiprocessing`` because of what ``spawn`` does to
get a worker going: it re-imports the parent's ``__main__``. For a caller whose script says

    TDC("users.tdc").write_file("out.csv", workers="auto")

at module level — which is how anyone would first write it — that re-import runs the same line
again in every worker, and each of those spawns its own. The usual answer is to tell users to guard
their script with ``if __name__ == "__main__":``, but a library that fork-bombs the machine when
they forget has chosen the wrong default. Launching a named module instead means nothing of the
caller's is ever re-executed.

The run is cut into ``blocks`` blocks of ``size`` rows, and this worker renders every ``stride``-th
one starting at ``offset``. It builds the run ONCE and renders each of its blocks from that, sending
each down its standard output as a frame (see ``parallel.write_frame``) for the parent to write in
order. Nothing touches the disk.

Standard input carries the job — one line of JSON — and after it the parent's notices: the
earliest block known to have failed. A worker past that block stops between two rows, since the
run will report that failure and nothing this worker renders from there can reach the output. A
closed standard input means the parent is gone, and the worker stops too.
"""

from __future__ import annotations

import contextlib
import json
import os
import sys
import threading
from pathlib import Path
from typing import IO

from ..output.closed_pipe import reader_left

#: No block has failed — larger than any block index.
NOTHING_FAILED = sys.maxsize


class Control:
    """The worker's standard input, read straight from the descriptor.

    Not through ``sys.stdin.buffer``: the notices are read by a daemon thread that spends the whole
    run blocked in a read, and a buffered reader holds its lock while it waits. An interpreter
    shutting down with that lock held aborts ("could not acquire lock ... at interpreter
    shutdown"), so every worker would end with a fatal error instead of its exit status. A read on
    the bare descriptor holds no lock of Python's.
    """

    def __init__(self, fd: int) -> None:
        self._fd = fd
        self._held = b""

    def readline(self) -> bytes:
        """Up to and including the next newline; what follows it stays for ``read``."""
        while b"\n" not in self._held:
            chunk = os.read(self._fd, 65536)
            if not chunk:
                break
            self._held += chunk
        line, newline, self._held = self._held.partition(b"\n")
        return line + newline

    def read(self, size: int) -> bytes:
        """Exactly ``size`` bytes, or fewer when the pipe ends first."""
        while len(self._held) < size:
            chunk = os.read(self._fd, 65536)
            if not chunk:
                break
            self._held += chunk
        out, self._held = self._held[:size], self._held[size:]
        return out


class Notices:
    """The earliest failed block the parent has told this worker about.

    Read between two rows, so it is a plain attribute: a thread sets it, and an int assignment is
    atomic, so the renderer sees either the old value or the new one.
    """

    def __init__(self, earliest: int = NOTHING_FAILED) -> None:
        self.earliest = earliest

    def listen(self, control: Control) -> None:
        """Take notices off ``control`` on a thread of their own, for as long as it is open."""
        threading.Thread(target=self._listen, args=(control,), daemon=True).start()

    def _listen(self, control: Control) -> None:
        from .parallel import NOTICE

        while True:
            try:
                data = control.read(NOTICE.size)
            except OSError:
                data = b""
            if len(data) < NOTICE.size:
                # The parent has stopped listening — finished, failed or killed. Nothing more this
                # worker renders can reach anyone.
                self.earliest = -1
                return
            (block,) = NOTICE.unpack(data)
            self.earliest = min(self.earliest, block)


def main(argv: list[str]) -> int:
    if len(argv) != 5:
        print("usage: _shard <count> <size> <blocks> <stride> <offset>", file=sys.stderr)
        return 2
    count, size, blocks, stride, offset = (int(a) for a in argv)

    # The frames get standard output to themselves. Anything else that prints — a warning, a stray
    # print in a plugin — goes to standard error, which the parent drains; on standard output it
    # would tear a frame and the parent would read garbage as rows.
    frames = os.fdopen(os.dup(sys.stdout.fileno()), "wb")
    os.dup2(sys.stderr.fileno(), sys.stdout.fileno())

    control = Control(sys.stdin.fileno())
    line = control.readline()
    if not line:
        return 1  # the parent went away before saying what to do
    job = json.loads(line)
    notices = Notices()
    notices.listen(control)
    try:
        return serve(job, count, size, blocks, stride, offset, frames, notices)
    except OSError as e:
        if not reader_left(e):
            raise
        return 1  # the parent stopped reading: the run is over, and there is no one to tell
    finally:
        with contextlib.suppress(OSError):
            frames.close()


def serve(
    job: dict,
    count: int,
    size: int,
    blocks: int,
    stride: int,
    offset: int,
    frames: IO[bytes],
    notices: Notices,
) -> int:
    """Render blocks ``offset``, ``offset + stride``, … and send each one down ``frames``."""
    from .parallel import BlockPlan, block_span, write_frame

    plan = BlockPlan(size, blocks)
    rows = 0
    try:
        run = _build(job)
    except Exception as error:
        # Every worker builds the same run, so the one with block zero fails the same way and the
        # parent reports it with nothing written — what one process does when its build fails.
        write_frame(frames, offset, rows, "", _said(error))
        return 1
    # The blocks this worker owns go to its http columns, so they read ahead into this worker's
    # blocks and never into another's: a batch read twice is a request sent twice.
    http = getattr(run, "http", None)
    if http is not None:
        http.own_blocks(size, stride, offset)

    for block in range(offset, blocks, stride):
        if notices.earliest < block:
            return 0
        start, stop = block_span(plan, count, block)
        pieces: list[str] = []
        try:
            # Record by record, which is row by row, with a look at the notices between two of
            # them. Every record is whole and the failing row is never yielded, so what is
            # gathered when a row fails is exactly the rows a single process has written by then.
            for record in run.records(start, stop):
                pieces.append(record)
                if notices.earliest < block:
                    return 0
        except Exception as error:
            write_frame(frames, block, rows, "".join(pieces), _said(error))
            return 1
        rows += stop - start
        write_frame(frames, block, rows, "".join(pieces), None)
    return 0


def _build(job: dict):
    options = dict(job["options"])
    for key in ("packs_dir", "base_dir"):
        if options.get(key) is not None:
            options[key] = Path(options[key])
    if options.get("data_paths") is not None:
        options["data_paths"] = [Path(p) for p in options["data_paths"]]

    from ..tdc import TDC
    from .exact_uniq import UniqArrangement

    # Back into row numbers: JSON keys are strings, and the engine addresses rows by int.
    uniq_plan = {
        label: UniqArrangement(
            {int(row): attempt for row, attempt in settled["drawn"].items()},
            {int(row): values for row, values in settled["moved"].items()},
        )
        for label, settled in job.get("uniq_plan", {}).items()
    }
    return TDC(job["config_file"], uniq_plan=uniq_plan or None, **options)._run()


def _said(error: Exception) -> dict:
    """The error as the parent raises it again: its words, and whether it is an assertion."""
    from ..sequence.assertions import AssertionFailedError

    return {"assertion": isinstance(error, AssertionFailedError), "message": str(error)}


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
