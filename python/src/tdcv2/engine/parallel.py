"""One run split across processes.

CPython executes one thread of bytecode at a time, so threads buy nothing here — the work is
arithmetic, not waiting. Processes do, and a TDC run happens to be the easy case for them: the
streaming engine keys every draw by ``seed|stream|index``, so row nine million is a function of its
own number and needs to know nothing about row eight million. A piece of the run can therefore be
computed without any coordination at all, which is the whole reason the seekable generator exists.

The run is cut into small blocks dealt in turn to the workers: worker k renders blocks k, k + N,
k + 2N, … and sends each one down its standard output as it finishes it. The parent reads them and
writes them to the destination IN ORDER as they arrive. That the blocks join into exactly the bytes
one process would have written is a property of ``StreamEngine.records``, not of luck — the opening
and closing fixtures go out only with the block that starts at row zero and the block that ends at
the last row.

Nothing goes to disk. The first block is written while the others are still being made, and a
worker never gets far ahead of the writer (see ``BLOCKS_AHEAD_PER_JOB``), so a run of any size
holds a few megabytes and the output can go straight into a pipe. It used to be N contiguous
ranges, each written by its worker to a temp file and copied out at the end: the whole output on
disk, nothing on standard output until the last worker finished — so a run that printed there was
never split at all — and the files left behind when the run was killed.

Workers are launched as ``python -m tdcv2.engine._shard``, not through ``multiprocessing``. See
that module for why: ``spawn`` re-imports the caller's ``__main__``, which turns an unguarded
``write_file(..., workers="auto")`` into a fork bomb.

Only the streaming engine qualifies. The in-memory engine holds the whole run anyway, so splitting
it would multiply the memory rather than the throughput; the exact engine carries state across rows
that a worker cannot reconstruct on its own. Both fall back to a single process, which is a slower
answer and never a wrong one.

A run that fails reports the failure a single process would have reached. A worker that hits a
failing row sends the whole rows of its block before that row and the error; the parent writes the
blocks before it, then those rows, then raises — exactly what one process has written when it
stops, and the same row and words. Blocks after it can never change the answer, so every worker is
told the earliest failed block and stops once it is past it. That is what lets a config with an
``<assert each="…">`` split at all.
"""

from __future__ import annotations

import json
import os
import struct
import subprocess
import sys
import threading
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path
from typing import IO

from ..output.atomic import open_atomically
from ..sequence.assertions import AssertionFailedError

# Below this many rows the automatic worker count is one: a worker's own startup — interpreter,
# config parse, pack load — is a few tenths of a second. The same floor as the other four; an
# explicit --jobs ignores it, as it does there.
AUTO_JOBS_MIN_ROWS = 100_000

# The most rows one block holds. Small enough that the few blocks per worker in flight stay a few
# megabytes even for long records (an HL7 message is ~3 KB a row), large enough that handing one
# over costs nothing next to rendering it.
STREAM_BLOCK_ROWS = 1_000

# How many blocks each worker gets, at least, when the run is short enough that full-size blocks
# would leave some workers with one or none.
BLOCKS_PER_JOB = 8

# How many blocks per worker may be finished and waiting for their turn. Enough that a worker whose
# block came out slow does not stall the others; few enough that what waits stays small.
BLOCKS_AHEAD_PER_JOB = 4

# One frame on a worker's standard output: block index, the worker's rows so far, the length of the
# error (zero when the block is whole), the length of the text. The error comes first, so a failure
# is known — and passed on to the other workers — before its text is read.
_HEADER = struct.Struct(">4q")

# One notice on a worker's standard input: the earliest block known to have failed.
NOTICE = struct.Struct(">q")


def default_workers() -> int:
    """One process per core bar one, so the machine stays usable while a run is going."""
    return max(1, (os.cpu_count() or 2) - 1)


@dataclass(frozen=True, slots=True)
class BlockPlan:
    """How a split run is cut: ``blocks`` blocks of ``size`` rows, the last possibly shorter."""

    size: int
    blocks: int


def plan_blocks(count: int, jobs: int, align: int = 1) -> BlockPlan:
    """Cut ``[0, count)`` into blocks for ``jobs`` workers.

    The block size is never above ``STREAM_BLOCK_ROWS``, and smaller on a short run so that every
    worker still gets several blocks — which is also what lets a test of a few hundred rows reach
    the seams a run of millions has. With ``align`` above 1 the size is a whole number of ``align``
    rows, so every seam falls on an http batch boundary and no batch is fetched by two workers.

    The rule is shared by every implementation that splits a run, and pinned by
    ``fixtures/cross-language/block-plan.json``.
    """
    unit = max(1, align)
    wanted = min(STREAM_BLOCK_ROWS, max(1, -(-count // (max(1, jobs) * BLOCKS_PER_JOB))))
    size = -(-wanted // unit) * unit
    return BlockPlan(size, max(1, -(-count // size)))


def block_span(plan: BlockPlan, count: int, block: int) -> tuple[int, int]:
    """Rows ``[start, stop)`` of one block."""
    return min(count, block * plan.size), min(count, (block + 1) * plan.size)


# ── the frames a worker sends ───────────────────────────────────────────────────────────────


@dataclass(slots=True)
class Frame:
    """One block as a worker sent it: whole, or the rows before the one that failed and why."""

    block: int
    rows: int
    error: dict | None
    text: bytes = b""


def write_frame(out: IO[bytes], block: int, rows: int, text: str, error: dict | None) -> None:
    """Send one block. ``text`` holds whole records only; ``error`` says why the block stopped.

    ``surrogatepass`` so that any string survives the trip and the destination's own encoder is
    the one that decides what it can write — exactly as it decides for a single process.
    """
    said = b"" if error is None else json.dumps(error).encode("utf-8")
    body = text.encode("utf-8", "surrogatepass")
    out.write(_HEADER.pack(block, rows, len(said), len(body)))
    out.write(said)
    out.write(body)
    out.flush()


def _read_exact(stream: IO[bytes], size: int) -> bytes | None:
    """Exactly ``size`` bytes, or ``None`` when the stream ends first."""
    data = stream.read(size) if size > 0 else b""
    return data if len(data) == size else None


def read_head(stream: IO[bytes]) -> tuple[Frame, int] | None:
    """The next frame's header and error, and the length of the text still to read."""
    head = _read_exact(stream, _HEADER.size)
    if head is None:
        return None
    block, rows, error_size, text_size = _HEADER.unpack(head)
    said = _read_exact(stream, error_size)
    if said is None:
        return None
    error = json.loads(said.decode("utf-8")) if error_size else None
    return Frame(block, rows, error), text_size


def read_frame(stream: IO[bytes]) -> Frame | None:
    """The next whole frame, or ``None`` when the worker has said everything it will."""
    head = read_head(stream)
    if head is None:
        return None
    frame, text_size = head
    text = _read_exact(stream, text_size)
    if text is None:
        return None
    frame.text = text
    return frame


class ShardError(RuntimeError):
    """A worker failed, with whatever it said before it did."""


def failure_of(error: dict) -> Exception:
    """The error a worker reported, as the parent raises it.

    In the words a single process uses: its message is what one process would have printed, and a
    per-row assertion comes back as itself, since its message names the row and that row is exactly
    the one a single process names.
    """
    message = str(error.get("message", ""))
    if error.get("assertion"):
        return AssertionFailedError(message)
    return ShardError(message)


def _plain(value: object) -> object:
    """A `TDC` option as JSON. Only paths need help; everything else already is."""
    if isinstance(value, Path):
        return str(value)
    if isinstance(value, list):
        return [_plain(item) for item in value]
    return value


# ── the parent ──────────────────────────────────────────────────────────────────────────────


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

    Beside the destination and renamed over it only once every block is in (see
    ``output/atomic.py``), with the same encoding and line endings a single process writes.
    """
    with open_atomically(Path(target), "w", encoding="utf-8") as out:
        write_to(config_file, out.write, options, workers, count, on_progress, uniq_plan, align)


def write_to(
    config_file: str | Path,
    write: Callable[[str], object],
    options: dict,
    workers: int,
    count: int,
    on_progress=None,
    uniq_plan: dict | None = None,
    align: int = 1,
) -> None:
    """Hand the run from ``config_file`` to ``write`` in order, made by ``workers`` processes.

    ``write`` gets text, block by block — the same text a single process hands its sink, so a text
    stream encodes it and ends its lines exactly as it would have. ``options`` is forwarded to
    ``TDC`` verbatim in every worker, so the workers agree about the seed, the clock and the
    engine. Anything a worker cannot be told this way — a config passed as a string rather than a
    file, say — is why the caller checks before getting here.
    """
    plan = plan_blocks(count, workers, align)
    jobs = max(1, min(workers, plan.blocks))
    job = json.dumps(
        {
            "config_file": str(Path(config_file).resolve()),
            "options": {k: _plain(v) for k, v in options.items()},
            # Worked out once by the parent. A worker that repeated it would make splitting the
            # file slower than not splitting it — and the JSON is small, because only the rows
            # that actually moved are in it.
            "uniq_plan": {
                label: {str(row): values for row, values in moved.items()}
                for label, moved in (uniq_plan or {}).items()
            },
        }
    ).encode("utf-8")

    # The library may be on the path only because the caller put it there, so pass our own
    # location down rather than assuming an installed package.
    env = dict(os.environ)
    root = str(Path(__file__).resolve().parents[2])
    env["PYTHONPATH"] = root + os.pathsep + env.get("PYTHONPATH", "")

    crew = _Crew(jobs, jobs * BLOCKS_AHEAD_PER_JOB)
    try:
        for k in range(jobs):
            argv = [sys.executable, "-m", "tdcv2.engine._shard", str(count), str(plan.size)]
            crew.start([*argv, str(plan.blocks), str(jobs), str(k)], env)
        # Sent once every worker is starting: a job larger than a pipe holds waits for its worker
        # to read it, and the others start up meanwhile instead of one after another.
        crew.send(job)

        reported = -1
        for block in range(plan.blocks):
            frame = None
            while frame is None:
                frame, gone, done = crew.wait_for(block)
                # Counted on arrival rather than on writing: a block that came out slow does not
                # hide the rows the other workers have finished behind it.
                if on_progress is not None and done > reported:
                    reported = done
                    on_progress("render", done, count)
                if frame is None and gone:
                    raise crew.vanished(block % jobs, f"before block {block}")
            # A pipe as often as not — a reader that closed it ends the run right here, and the
            # workers with it (see `finally`).
            if frame.text:
                write(frame.text.decode("utf-8", "surrogatepass"))
            if frame.error is not None:
                raise failure_of(frame.error)
            crew.written(block + 1)

        crew.finish()
        if on_progress is not None and reported != count:
            on_progress("render", count, count)
    finally:
        crew.stop()


class _Crew:
    """The workers of one split run, what they have sent, and how far the parent has written.

    Every worker has a reader thread that takes its frames off the pipe and a thread that drains
    its standard error — a pipe that fills at 64 KB, and a parent that waited on anything else while
    a chatty worker filled it would deadlock. A reader stops taking frames once its worker's next
    block is ``window`` blocks past what the parent has written; the worker then blocks on its full
    pipe, which is what bounds the memory of the run.
    """

    def __init__(self, jobs: int, window: int) -> None:
        self._jobs = jobs
        self._window = window
        self._lock = threading.Condition()
        self._processes: list[subprocess.Popen] = []
        self._readers: list[threading.Thread] = []
        self._drains: list[threading.Thread] = []
        self._said: list[bytearray] = []
        self._pending: dict[int, Frame] = {}
        self._gone = [False] * jobs
        self._rows = [0] * jobs
        self._arrivals = 0
        self._seen = 0
        self._written = 0
        self._stopped = False
        self._told: int | None = None
        self._telling = threading.Lock()

    def start(self, argv: list[str], env: dict) -> None:
        k = len(self._processes)
        process = subprocess.Popen(
            argv, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE
        )
        self._processes.append(process)
        said = bytearray()
        self._said.append(said)
        drain = threading.Thread(target=self._drain, args=(process.stderr, said), daemon=True)
        reader = threading.Thread(target=self._read, args=(k, process), daemon=True)
        drain.start()
        reader.start()
        self._drains.append(drain)
        self._readers.append(reader)

    def send(self, job: bytes) -> None:
        """The job, one line on every worker's standard input; notices follow on the same pipe."""
        for process in self._processes:
            try:
                assert process.stdin is not None
                process.stdin.write(job + b"\n")
                process.stdin.flush()
            except OSError:
                # It died starting up. Not raised from here: a closed pipe would read as the
                # reader of OUR output having gone away. Its reader sees the end, and the run
                # reports what the worker said when its first block is due.
                continue

    @staticmethod
    def _drain(stream: IO[bytes], said: bytearray) -> None:
        """Keep the last few kilobytes a worker wrote to standard error, for a worker that dies."""
        try:
            for chunk in iter(lambda: stream.read1(65536), b""):
                said.extend(chunk)
                del said[: max(0, len(said) - 8192)]
        except (OSError, ValueError):
            return

    def _read(self, k: int, process: subprocess.Popen) -> None:
        stream = process.stdout
        assert stream is not None
        try:
            while True:
                head = read_head(stream)
                if head is None:
                    return
                frame, text_size = head
                if frame.error is not None:
                    # Passed on before anything else: the workers past this block stop at once,
                    # instead of rendering rows nobody will read while the parent catches up.
                    self._tell(frame.block)
                if not self._room(frame.block):
                    return
                text = _read_exact(stream, text_size)
                if text is None:
                    return
                frame.text = text
                with self._lock:
                    self._pending[frame.block] = frame
                    self._rows[k] = frame.rows
                    self._arrivals += 1
                    self._lock.notify_all()
                if frame.error is not None:
                    return
        except (OSError, ValueError):
            return  # the pipe closed under us: the run is being stopped
        finally:
            with self._lock:
                self._gone[k] = True
                self._lock.notify_all()

    def _room(self, block: int) -> bool:
        """Wait until ``block`` is within the window past what is written; false once stopped."""
        with self._lock:
            while block >= self._written + self._window and not self._stopped:
                self._lock.wait()
            return not self._stopped

    def _tell(self, block: int) -> None:
        """Tell every worker that ``block`` failed, unless an earlier one already has."""
        with self._telling:
            if self._told is not None and self._told <= block:
                return
            self._told = block
            notice = NOTICE.pack(block)
            for process in self._processes:
                try:
                    assert process.stdin is not None
                    process.stdin.write(notice)
                    process.stdin.flush()
                except (OSError, ValueError):
                    continue  # finished or closed: it has nothing left to stop

    def wait_for(self, block: int) -> tuple[Frame | None, bool, int]:
        """Block ``block`` once it is in, or as soon as anything else has arrived.

        Returns the frame (or ``None``), whether the worker that owes it has stopped sending, and
        the rows every worker has finished so far.
        """
        owner = block % self._jobs
        with self._lock:
            while (
                block not in self._pending
                and not self._gone[owner]
                and self._arrivals == self._seen
            ):
                self._lock.wait()
            self._seen = self._arrivals
            return self._pending.pop(block, None), self._gone[owner], sum(self._rows)

    def written(self, blocks: int) -> None:
        with self._lock:
            self._written = blocks
            self._lock.notify_all()

    def vanished(self, k: int, when: str) -> ShardError:
        """The error for worker ``k``, which stopped without sending what it owed."""
        process = self._processes[k]
        try:
            code: int | None = process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            code = None
        self._drains[k].join(timeout=2)
        lines = bytes(self._said[k]).decode("utf-8", "replace").strip().splitlines()
        detail = lines[-1] if lines else f"exit code {code}"
        return ShardError(f"parallel run failed — worker {k} stopped {when}: {detail}")

    def finish(self) -> None:
        """Every block is written: let the workers go, and check that they ended cleanly."""
        for process in self._processes:
            try:
                assert process.stdin is not None
                process.stdin.close()
            except OSError:
                continue
        for k, process in enumerate(self._processes):
            if process.wait() != 0:
                raise self.vanished(k, "after its last block")

    def stop(self) -> None:
        """End the run, whichever way it went: nothing left running, nothing left open."""
        with self._lock:
            self._stopped = True
            self._lock.notify_all()
        for process in self._processes:
            # A finished worker is left alone; any other has nothing left that will be read.
            process.kill()
        for process in self._processes:
            process.wait()
        for thread in (*self._readers, *self._drains):
            thread.join(timeout=5)
        for process in self._processes:
            for stream in (process.stdin, process.stdout, process.stderr):
                if stream is not None:
                    try:
                        stream.close()
                    except OSError:
                        continue
