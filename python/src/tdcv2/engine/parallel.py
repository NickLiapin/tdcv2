"""One run split across processes.

CPython executes one thread of bytecode at a time, so threads buy nothing here — the work is
arithmetic, not waiting. Processes do, and a TDC run happens to be the easy case for them: the
streaming engine keys every draw by ``seed|stream|index``, so row nine million is a function of its
own number and needs to know nothing about row eight million. A shard can therefore be computed
without any coordination at all, which is the whole reason the seekable generator exists.

Each worker builds its own run from the same config file and writes rows ``[start, stop)`` to its
own file; the parent concatenates them in order. That the pieces join into exactly the bytes one
process would have written is a property of ``StreamEngine.write_rows``, not of luck — the opening
and closing fixtures are tied to the shard that owns row zero and the shard that owns the last row.

Workers are launched as ``python -m tdcv2.engine._shard``, not through ``multiprocessing``. See
that module for why: ``spawn`` re-imports the caller's ``__main__``, which turns an unguarded
``write_file(..., workers="auto")`` into a fork bomb.

Only the streaming engine qualifies. The in-memory engine holds the whole run anyway, so splitting
it would multiply the memory rather than the throughput; the exact engine carries state across rows
that a shard cannot reconstruct on its own. Both fall back to a single process, which is a slower
answer and never a wrong one.

A run that fails reports the failure a single process would have reached: the first failure of the
EARLIEST shard that has one, never whichever shard happened to fail first. A shard renders its rows
in order, so that is the first failing row of the whole file — which is what lets a config with an
``<assert each="…">`` split at all. Every shard before the failing one must finish, since it may
fail earlier still; a shard after it can never change the answer, so it is told to stop (see
``FailureFlags``).
"""

from __future__ import annotations

import json
import mmap
import os
import shutil
import subprocess
import sys
import tempfile
import threading
from pathlib import Path

from ..output.atomic import open_atomically
from ..sequence.assertions import AssertionFailedError

# Below this, a process costs more to start than its rows cost to generate. A worker's own startup
# — interpreter, config parse, pack load — is a few tenths of a second.
MIN_ROWS_PER_WORKER = 50_000

# The exit status of a shard that stopped because an earlier shard had already failed. Its own
# rows can no longer reach the output, so it is not a failure of its own and is never reported.
SUPERSEDED_EXIT = 3


class FailureFlags:
    """Which shards have failed, shared by every shard of one run.

    One byte per shard in a small file that every shard maps into memory: a shard that fails sets
    its own byte, and a shard checks between rows whether any byte BEFORE its own is set — if one
    is, the run will report that shard, and nothing this one renders can reach the output.

    One writer per byte, so no compare-and-swap is needed: the earliest failed shard is simply the
    first byte set. A mapped file rather than ``multiprocessing`` shared memory because the shards
    are launched as a named module, not by ``multiprocessing`` (see ``_shard``), and a file in the
    run's own work directory needs no resource tracker and is removed with it.
    """

    def __init__(self, path: Path) -> None:
        self._file = open(path, "r+b")  # noqa: SIM115 — held for the mapping's lifetime
        self._map = mmap.mmap(self._file.fileno(), 0)

    @staticmethod
    def create(path: Path, shards: int) -> None:
        """A flag file for ``shards`` shards, none of which has failed."""
        path.write_bytes(bytes(max(1, shards)))

    def claim(self, index: int) -> None:
        """Record that shard ``index`` failed."""
        self._map[index] = 1

    def superseded_at(self, index: int) -> bool:
        """Whether a shard before ``index`` has failed, so shard ``index`` can no longer matter."""
        return index > 0 and self._map.find(b"\x01", 0, index) != -1

    def earliest(self) -> int | None:
        """The earliest shard that failed, or ``None`` while none has."""
        found = self._map.find(b"\x01")
        return None if found == -1 else found

    def close(self) -> None:
        self._map.close()
        self._file.close()


def error_file(part: Path) -> Path:
    """Where the shard writing ``part`` leaves the error it failed with."""
    return part.with_name(part.name + ".error")


def earliest_failure(returncodes: list[int | None]) -> int | None:
    """The shard whose failure the run reports, from every shard's exit status in shard order.

    The first that failed on its own account. A superseded shard exits non-zero too, but always
    behind the shard that superseded it, so the first non-zero status is never one of those; it is
    skipped by name all the same, so a status file gone wrong cannot promote one.
    """
    for index, code in enumerate(returncodes):
        if code not in (0, SUPERSEDED_EXIT):
            return index
    return None


def default_workers() -> int:
    """One process per core bar one, so the machine stays usable while a run is going."""
    return max(1, (os.cpu_count() or 2) - 1)


def shards(count: int, workers: int, align: int = 1) -> list[tuple[int, int]]:
    """Contiguous, gapless row ranges covering ``[0, count)``.

    The remainder goes to the earliest shards one row at a time rather than all onto the last, so
    no worker is a whole batch behind the others at the end.

    With ``align`` above 1 every seam falls on a multiple of it (the last shard ends at
    ``count``), balanced in whole units of ``align`` rows. An http column cut into batches of that
    size then has no batch shared by two shards, so the service is asked for each batch once.
    """
    if workers < 1:
        raise ValueError("workers must be at least 1")
    unit = max(1, align)
    units = -(-count // unit)
    base, extra = divmod(units, workers)
    out: list[tuple[int, int]] = []
    start = 0
    for i in range(workers):
        stop = min(count, (start // unit + base + (1 if i < extra else 0)) * unit)
        if stop > start:
            out.append((start, stop))
        start = stop
    return out


class ShardError(RuntimeError):
    """A worker failed, with whatever it said before it did."""


def _failure_of(index: int, recorded: Path, stderr: str) -> Exception:
    """The error to raise for shard ``index``, the one the run reports.

    A per-row assertion comes back as itself, word for word: its message names the row, and that
    row and that text are exactly what a single process reports. Anything else stays a
    ``ShardError`` naming the shard. A shard that died before it could say why — killed, out of
    memory — is described by the last line it printed.
    """
    try:
        said = json.loads(recorded.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        said = None
    if isinstance(said, dict) and said.get("assertion"):
        return AssertionFailedError(str(said.get("message", "")))
    if isinstance(said, dict) and "message" in said:
        detail = str(said["message"])
    else:
        detail = (stderr.strip().splitlines() or ["?"])[-1]
    return ShardError(f"parallel run failed — shard {index}: {detail}")


def _watch(counters, count: int, on_progress, stop: threading.Event) -> None:
    """Add up what the shards have written, until told the run is over.

    Each shard keeps one number in one file; this reads them all four times a second and reports
    the sum. A file that is missing or half-parsed counts as zero for that round rather than
    stopping the watch: it means a shard has not written yet, which is not an error, and the next
    round will see it.
    """
    while not stop.wait(0.25):
        done = 0
        for counter in counters:
            try:
                done += int(counter.read_text(encoding="utf-8"))
            except (OSError, ValueError):
                continue
        on_progress("render", done, count)


def _plain(value: object) -> object:
    """A `TDC` option as JSON. Only paths need help; everything else already is."""
    if isinstance(value, Path):
        return str(value)
    if isinstance(value, list):
        return [_plain(item) for item in value]
    return value


def write_file(
    config_file: str | Path,
    target: str | Path,
    options: dict,
    workers: int,
    count: int,
    on_progress=None,
    uniq_plan: dict | None = None,
    align: int = 1,
) -> None:
    """Write ``target`` from ``config_file`` using ``workers`` processes.

    ``options`` is forwarded to ``TDC`` verbatim in every worker, so the shards agree about the
    seed, the clock and the engine. Anything a worker cannot be told this way — a config passed as
    a string rather than a file, say — is why the caller checks before getting here.
    """
    target = Path(target)
    work_dir = Path(tempfile.mkdtemp(prefix="tdc-parallel-"))
    try:
        ranges = shards(count, workers, align)
        flags_file = work_dir / "failed"
        FailureFlags.create(flags_file, len(ranges))
        job_file = work_dir / "job.json"
        job_file.write_text(
            json.dumps(
                {
                    "config_file": str(Path(config_file).resolve()),
                    "options": {k: _plain(v) for k, v in options.items()},
                    "failure_flags": str(flags_file),
                    # Worked out once by the parent. A worker that repeated it would make
                    # splitting the file slower than not splitting it — and the JSON is small,
                    # because only the rows that actually moved are in it.
                    "uniq_plan": {
                        label: {str(row): values for row, values in moved.items()}
                        for label, moved in (uniq_plan or {}).items()
                    },
                }
            ),
            encoding="utf-8",
        )

        # The library may be on the path only because the caller put it there, so pass our own
        # location down rather than assuming an installed package.
        env = dict(os.environ)
        root = str(Path(__file__).resolve().parents[2])
        env["PYTHONPATH"] = root + os.pathsep + env.get("PYTHONPATH", "")

        parts = [work_dir / f"part-{i:05d}" for i in range(len(ranges))]
        counters = (
            [work_dir / f"progress-{i:05d}" for i in range(len(parts))] if on_progress else []
        )
        running = [
            subprocess.Popen(
                [
                    sys.executable,
                    "-m",
                    "tdcv2.engine._shard",
                    str(job_file),
                    str(i),
                    str(start),
                    str(stop),
                    str(part),
                    *([str(counters[i])] if counters else []),
                ],
                env=env,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
            )
            for i, ((start, stop), part) in enumerate(zip(ranges, parts, strict=True))
        ]

        # A watcher, not a wait. The reading below has to stay exactly as it was — a shard's stderr
        # pipe fills at 64 KB and a parent that polls instead of draining would deadlock the moment
        # one of them said too much. So the counting happens beside it, on its own thread, and the
        # failure handling never learns that anyone is watching.
        watching = threading.Event()
        watcher = None
        if counters:
            watcher = threading.Thread(
                target=_watch, args=(counters, count, on_progress, watching), daemon=True
            )
            watcher.start()

        # Every shard is waited for, in order, whatever the others did: a shard before the failing
        # one may fail earlier still, and the ones after it stop by themselves once told.
        try:
            said = []
            for process in running:
                _, errors = process.communicate()
                said.append(errors or "")
        finally:
            watching.set()
            if watcher is not None:
                watcher.join(timeout=2)
        failed = earliest_failure([process.returncode for process in running])
        if failed is not None:
            raise _failure_of(failed, error_file(parts[failed]), said[failed])
        if any(process.returncode != 0 for process in running):
            # Only superseded shards, with nothing that superseded them: cannot happen, but a short
            # file must never be called done.
            raise ShardError("parallel run failed — a shard stopped without a failure to report")

        # Renamed over the destination only once every piece is in (see ``output/atomic.py``).
        with open_atomically(target, "wb") as out:
            for part in parts:
                with part.open("rb") as piece:
                    shutil.copyfileobj(piece, out, length=1 << 20)
    finally:
        shutil.rmtree(work_dir, ignore_errors=True)
