"""One shard of a parallel run, as its own process.

Run as ``python -m tdcv2.engine._shard <job.json> <index> <start> <stop> <target>``. It exists as a
module rather than as a function handed to ``multiprocessing`` because of what ``spawn`` does to
get a worker going: it re-imports the parent's ``__main__``. For a caller whose script says

    TDC("users.tdc").write_file("out.csv", workers="auto")

at module level — which is how anyone would first write it — that re-import runs the same line
again in every worker, and each of those spawns its own. The usual answer is to tell users to guard
their script with ``if __name__ == "__main__":``, but a library that fork-bombs the machine when
they forget has chosen the wrong default. Launching a named module instead means nothing of the
caller's is ever re-executed.

``index`` is this shard's place among the shards, which decides whose failure the run reports:
the earliest shard's. A shard that fails says so in the run's shared flags at once, and a shard
that finds an earlier one has failed stops between two rows (see ``parallel.FailureFlags``).
"""

from __future__ import annotations

import contextlib
import json
import sys
from pathlib import Path


def main(argv: list[str]) -> int:
    if len(argv) not in (5, 6):
        print(
            "usage: _shard <job.json> <index> <start> <stop> <target> [progress-file]",
            file=sys.stderr,
        )
        return 2

    job = json.loads(Path(argv[0]).read_text(encoding="utf-8"))
    index, start, stop, target = int(argv[1]), int(argv[2]), int(argv[3]), argv[4]
    progress_file = Path(argv[5]) if len(argv) == 6 else None

    from .parallel import SUPERSEDED_EXIT, FailureFlags, error_file

    flags = FailureFlags(Path(job["failure_flags"]))
    try:
        if not _render(job, start, stop, target, progress_file, flags, index):
            return SUPERSEDED_EXIT
        return 0
    except Exception as error:
        # A row failed — its own assertion, or anything else. Said in the shared flags first, so
        # the shards after this one stop rendering rows nobody will read, then written down for
        # the parent, which reports it if no earlier shard failed too. Raised again so the
        # traceback reaches stderr as it always did.
        flags.claim(index)
        _record(error, error_file(Path(target)))
        raise
    finally:
        flags.close()


def _render(job, start: int, stop: int, target: str, progress_file, flags, index: int) -> bool:
    """Rows ``[start, stop)`` written to ``target``; false when an earlier shard failed first."""
    options = dict(job["options"])
    for key in ("packs_dir", "base_dir"):
        if options.get(key) is not None:
            options[key] = Path(options[key])
    if options.get("data_paths") is not None:
        options["data_paths"] = [Path(p) for p in options["data_paths"]]

    from ..tdc import TDC

    # How a shard tells the parent where it has got to. A worker is its own PROCESS here, so a
    # callback cannot reach across; what can is a file the parent already knows the name of. It
    # holds one number — the rows THIS shard has written — and the parent adds them up. Replaced
    # atomically, so a parent reading mid-write gets the previous count rather than half a number.
    def report(phase: str, done: int, total: int) -> None:
        if phase != "render" or progress_file is None:
            return
        tmp = progress_file.with_name(progress_file.name + ".tmp")
        tmp.write_text(str(done), encoding="utf-8")
        tmp.replace(progress_file)

    # Back into row numbers: JSON keys are strings, and the engine addresses rows by int.
    uniq_plan = {
        label: {int(row): values for row, values in moved.items()}
        for label, moved in job.get("uniq_plan", {}).items()
    }

    run = TDC(
        job["config_file"],
        on_progress=report if progress_file is not None else None,
        uniq_plan=uniq_plan or None,
        **options,
    )._run()
    with open(target, "w", encoding="utf-8") as out:
        # Record by record, which is row by row: the same pieces `write_rows` emits, with a look
        # at the flags between two of them. An earlier shard that failed is the one the run
        # reports, so nothing from here on can reach the output.
        for record in run.records(start, stop):
            out.write(record)
            if flags.superseded_at(index):
                return False
    return True


def _record(error: Exception, path: Path) -> None:
    """The error, written where the parent looks for it. Never the thing that fails the shard."""
    from ..sequence.assertions import AssertionFailedError

    said = {
        "assertion": isinstance(error, AssertionFailedError),
        "message": str(error)
        if isinstance(error, AssertionFailedError)
        else f"{type(error).__name__}: {error}",
    }
    # Unwritable: the parent falls back to the last line on stderr.
    with contextlib.suppress(OSError):
        path.write_text(json.dumps(said), encoding="utf-8")


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
