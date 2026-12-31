"""Generate data from a ``.tdc`` config.

The entry point. Point it at a file or hand it the config as a string, then take the result as text
or as rows::

    data = TDC("users.tdc")
    print(data)

    for row in data:
        print(row["Gender"])

Rows are the reason to use the library rather than the command line. A test that asserts on
``row["Gender"]`` says what it means; the same test parsing CSV back out of a string spends most of
its lines on the parsing.

Text output and row output read the same generated values, so the two never disagree. Row output
ignores ``<block>`` and the wrappers entirely — those describe a file format, and a row has no
format.
"""

from __future__ import annotations

import math
import os
import random
import sys
import time
from array import array
from collections.abc import Iterable, Iterator
from dataclasses import dataclass
from pathlib import Path
from typing import TextIO

from . import engine
from .checked_options import (
    checked_count,
    checked_engine,
    checked_mode,
    checked_now,
    checked_seed,
)
from .engine import http_uniq, parallel, router
from .engine.http_groups import counts_rows_beside_http
from .errors import Diagnostic, TdcError, has_errors, summarize
from .generators import file as file_gen
from .generators import http_column
from .human_bytes import human_bytes
from .lib.numbers import plain_number
from .lib.one_at_a_time import OneAtATime
from .lib.text import pattern, plain_text, read_utf8, trim
from .model.config import Config
from .output import parquet_output
from .output.atomic import open_atomically
from .packs import DataPacks, project_config
from .parser import config_builder, facade
from .sequence import assertions
from .sequence.composed import uniq_needs_column
from .validator import NO_SEED_CODE, named_engine_refuses, validate

# A materialized cell, roughly: a short string plus the slot holding it.
BYTES_PER_CELL = 40

# A rendered record, roughly — enough to notice a run that will not fit.
BYTES_PER_RENDERED_CARD = 200

# How much text `write_to` gathers before one write: big enough that a run of millions of short
# rows is not millions of writes, small enough that holding it costs nothing worth measuring.
WRITE_BATCH_CHARS = 1 << 20


# Past half the memory the run is worth a word; past nine tenths it is worth stopping for.
def _absolute(path: Path) -> Path:
    """The path made absolute, with symlinks left alone.

    Absolute, not RESOLVED: `Path.resolve()` follows symlinks, and the refusal that names what
    it searched then printed a path the config never mentions — `/private/tmp/x.csv` for a file
    the author wrote as `/tmp/x.csv`. The reference makes the path absolute and stops there.
    """
    return Path(os.path.abspath(path))


def _path(given: str | os.PathLike[str] | None) -> Path | None:
    return None if given is None else Path(given)


def _paths(given: Iterable[str | os.PathLike[str]]) -> list[Path]:
    """The folders named; one written alone is a list of one, and not the letters of its name."""
    alone = isinstance(given, (str, os.PathLike))
    return [Path(each) for each in ([given] if alone else given)]


#: Every `src=` in a config, whichever quote it is written in.
_SRC = pattern(r"""\bsrc\s*=\s*(["'])((?:(?!\1).)*)\1""")

#: Why a parse failure is the only thing reported.
_PARSE_FAILED_HINT = (
    "The document did not parse, so the structural and semantic checks were skipped. "
    "Fix this first — anything they reported would be describing the torn tree, not "
    "your config."
)

WARN_RATIO = 0.5
ERROR_RATIO = 0.9

# What a split run may spend, the way the reference budgets its worker threads: every process
# parses the config's data files again, so memory grows with the process count, and the plan may
# take half the machine. One process before any data is ~55 MB, charged higher because a low guess
# is the dangerous direction; a byte of CSV parsed into strings and lists is charged the
# reference's measured 50.
BYTES_PER_WORKER_BASE = 100 * 1024 * 1024
PARSED_INFLATION = 50
SAFE_SHARE = 0.5


@dataclass(frozen=True, slots=True)
class SeedInfo:
    """The seed used, and whether the config supplied it."""

    seed: str
    generated: bool


class Row:
    """One record: its sequences, addressable by the names the config gave them."""

    __slots__ = ("_source", "index")

    def __init__(self, source, index: int) -> None:
        self._source = source
        self.index = index

    def get(self, sequence: str) -> str | None:
        """The value of one sequence on this row.

        ``None`` when the sequence does not apply here — a column declared with
        ``parent="Gender.Male"`` has no value on a female row, and an empty string would claim it
        had one that happened to be blank.
        """
        return self._source.value(sequence, self.index)

    def __getitem__(self, sequence: str) -> str | None:
        return self.get(sequence)

    def to_dict(self) -> dict[str, str]:
        """Every sequence with a value here, in declaration order."""
        out = {}
        for name in self._source.sequence_names():
            value = self._source.value(name, self.index)
            if value is not None:
                out[name] = value
        return out

    def nested(self) -> dict[str, object]:
        """The same row with compound sequences nested.

        A compound is one thing with parts, so it reads as one entry holding a dict rather than as
        several sibling entries whose shared prefix the caller has to notice:
        ``row.nested()["Address"]`` gives the whole address, keyed by field.

        A sequence with a value of its own beside a named part keeps the name for the value, and
        the part stays under its full one: ``row.nested()["AgeGroup.scheme"]``.
        """
        names = set(self._source.sequence_names())
        out: dict[str, object] = {}
        groups: dict[str, dict[str, str]] = {}
        for key, value in self.to_dict().items():
            parent, dot, field = key.partition(".")
            if not dot or parent in names:
                out[key] = value
            else:
                out[parent] = group = groups.setdefault(parent, {})
                group[field] = value
        return out

    def __repr__(self) -> str:
        return repr(self.to_dict())


def _as_finite_numbers(text: list[str | None]) -> list[float] | None:
    """Every cell as a finite float, or ``None`` when even one of them is not.

    An empty text and no value at all are not numbers the column produced, and neither is
    ``1_000``, which ``float`` would read as a thousand.
    """
    out: list[float] = []
    for cell in text:
        number = math.nan if cell is None else plain_number(cell)
        if not math.isfinite(number):
            return None
        out.append(number)
    return out


class TDC:
    """A configured run. Everything is decided here; the values are produced on first use."""

    __slots__ = (
        "_base_dir",
        "_building",
        "_config",
        "_config_file",
        "_diagnostics",
        "_now_millis",
        "_on_note",
        "_on_progress",
        "_options",
        "_packs",
        "_read_once",
        "_rendered",
        "_seed_generated",
        "_source",
        "_uniq_plan",
    )

    def __init__(
        self,
        config_file: str | Path | None = None,
        *,
        config_string: str | None = None,
        count: int | None = None,
        seed: str | None = None,
        locale: str | None = None,
        now: float | None = None,
        packs_dir: str | os.PathLike[str] | None = None,
        data_paths: Iterable[str | os.PathLike[str]] | None = None,
        base_dir: str | os.PathLike[str] | None = None,
        engine: int | None = None,
        mode: str | None = None,
        on_progress=None,
        uniq_plan=None,
        on_note=None,
        read_once: bool = False,
    ) -> None:
        """Exactly one of ``config_file`` and ``config_string``; the rest override ``<env>``.

        ``now`` is the instant "now" means, in milliseconds since the epoch — worth setting in a
        test, because a config with a date generator reads the clock and the same seed would
        otherwise produce different data tomorrow.

        ``base_dir`` is the folder the config belongs to, the config file's own by default: a
        relative ``src=`` is read from it, and the project's ``tdcv2.config.json`` is looked for
        from it.

        ``engine`` runs on one named engine (1 in memory, 2 streaming, 3 exact on disk), overriding
        everything the config says. NAMING an engine means it refuses rather than quietly running
        another — including engine 3 on a ``<uniq>`` too tight for its bounded repair, which used
        to fall back to the in-memory engine without a word, so a benchmark of engine 3 was a
        benchmark of engine 1. ``mode="disk"`` says what the run may COST instead, and a config
        that says that may still be handed to another engine. Naming one is what makes this useful
        for a benchmark and wrong for ordinary use.

        ``mode`` is ``"memory"`` or ``"disk"`` — what the run may cost, in place of the config's own
        ``mode=`` and ``engine=``. An ``engine`` named beside it wins.

        ``on_progress(phase, done, total)`` is called as the run advances, so a caller with a long
        run can say more than "working". Phases: ``uniq-scan`` (every row's tuple hashed),
        ``uniq-sort`` (piles sorted), ``uniq-repair`` (the tuples that repeat checked and
        rearranged — usually the longest of the four on a large run), ``render`` (rows written).
        It is called often — about two hundred times per phase — so it must be cheap; the command
        line throttles it to once a second before writing anything down.

        Within a phase the numbers only ever RISE, and a phase ends at its own total, so a bar
        drawn from them never jumps backwards and never stops short of full. ``uniq-repair`` is
        several steps of different kinds reported on one growing scale, so its total is what has
        been taken on so far rather than something known in advance.

        ``on_note(sentence)`` is called with something the person running the config should know
        that is neither data nor an error. Today there is one: a ``<uniq>`` group too tight for
        engine 3's bounded repair, on a run that did not name an engine, goes to the in-memory
        engine — whose memory grows with the row count, on a config ``check`` said runs on disk.
        Called at most once per run, when the run is built. The library never prints it; the
        command line writes it to standard error.

        ``read_once`` says that only one output will be taken from this object, as the command line
        takes one. The object then does not keep the answers of a web service for the next, and a
        run that asks one may be split across processes.
        """
        if (config_file is None) == (config_string is None):
            raise ValueError("TDC needs exactly one of config_file and config_string")
        count = checked_count(count)
        engine = checked_engine(engine)
        mode = checked_mode(mode)
        now = checked_now(now)
        seed = checked_seed(seed)

        path = Path(config_file) if config_file is not None else None
        packs_dir = _path(packs_dir)
        data_paths = None if data_paths is None else _paths(data_paths)
        base_dir = None if base_dir is None else _absolute(Path(base_dir))
        source = plain_text(config_string if config_string is not None else read_utf8(path))

        parsed = facade.parse(source)
        if not parsed.ok:
            # Raised as diagnostics rather than as prose so that a caller — the command line
            # above all — can render the offending line instead of only quoting the message.
            # The hint goes on the FIRST problem only: it explains why nothing ELSE was
            # reported, and repeating it under every line of a torn document would bury the
            # errors it is introducing. Without it a reader with one unclosed tag sees a single
            # complaint and takes it for the whole story — the validator never ran.
            syntax = [
                Diagnostic.error(
                    "TDC001",
                    p.message,
                    _PARSE_FAILED_HINT if i == 0 else "",
                    p.line,
                    p.column,
                )
                for i, p in enumerate(parsed.problems)
            ]
            raise TdcError(summarize(syntax), syntax, source)

        # With a config file, a relative src= is relative to that file. With a config string there
        # is no file to be relative to, so the caller says where — and if they do not, the working
        # directory is the only honest answer left.
        config_dir = (
            base_dir if base_dir is not None else (_absolute(path).parent if path else None)
        )

        # A pack directory named outright wins; otherwise the project's own tdcv2.config.json is
        # consulted, so a downloaded pack is found by whichever runtime reads the config next. The
        # project is the one of the folder the config belongs to, as its locale below is.
        self._packs = (
            DataPacks(packs_dir)
            if packs_dir is not None
            else DataPacks.for_project(config_dir or Path.cwd(), data_paths)
        )

        # Validated before building. A config the reference refuses must be refused here too, or
        # the two implementations disagree about which configs are legal — which is a portability
        # bug even when every value either of them produces is right.
        # `--count` decides how many rows there will be, so the warnings that are
        # arithmetic over the count have to be about that number and not <env>'s.
        #
        # The locale comes from outside too: `--locale`, or the project config's for a config that
        # names none. That is the same file the packs came from, so a project that installed `ru`
        # and wrote it down gets Russian without repeating itself in every .tdc.
        project_locale = project_config.load(
            config_dir if config_dir is not None else Path.cwd()
        ).locale
        problems = validate(parsed.tree, config_dir, self._packs, count, locale, project_locale)
        # A seed given from outside — `--seed`, or the `seed` argument — fixes the file after
        # all, so the config's missing one is no longer news.
        if seed:
            problems = [p for p in problems if p.code != NO_SEED_CODE]
        if has_errors(problems):
            raise TdcError(summarize(problems), problems, source)
        self._diagnostics = problems

        built = config_builder.build(parsed.tree, project_locale).override(count, seed, locale)
        self._config = built.with_engine_selection(engine, mode)

        # Nothing named a seed, so one is invented — and USED, which is the whole point. Leaving
        # it empty would make every seedless run produce the same bytes while `seed_info` reported
        # a random seed of "", advice that reproduces nothing. Randomness here is the reference's
        # behaviour: a seedless run is a different sample each time, and the seed reported beside
        # it is how you get that sample back.
        #
        # The local `seed` is reassigned on purpose: `self._options` below carries it to the
        # worker processes, and workers each inventing their own would write a file whose halves
        # came from different runs.
        self._seed_generated = self._config.seed == ""
        if self._seed_generated:
            seed = str(random.random())
            self._config = self._config.override(seed=seed)

        # The clock read once, here, rather than per value: a run that straddled midnight would
        # otherwise put two different dates in one file from one "today".
        self._now_millis = int(time.time() * 1000 if now is None else now)
        self._base_dir = config_dir
        self._on_progress = on_progress
        self._on_note = on_note
        self._uniq_plan = uniq_plan
        self._read_once = read_once
        self._rendered = None
        self._building = OneAtATime()
        self._source = source

        # Enough to rebuild this exact run in another process — see `write_file(workers=…)`. The
        # clock is stored resolved: workers that each read `time.time()` could straddle midnight
        # and put two different "today"s in one file.
        self._config_file = path
        self._options = {
            "count": count,
            "seed": seed,
            "locale": locale,
            "now": self._now_millis,
            "packs_dir": packs_dir,
            "data_paths": data_paths,
            "base_dir": base_dir,
            "engine": engine,
            "mode": mode,
            # A worker writes its blocks and ends.
            "read_once": True,
        }

    # ── output ──────────────────────────────────────────────────────────────────────────────

    def __str__(self) -> str:
        """The whole output as one string."""
        return self._run().text()

    def write_file(self, target: str | Path, workers: int | str | None = None) -> None:
        """The output written to a file, replacing whatever is there.

        On a streaming engine the records go to the file as they are produced, so this is the one
        call that can write a run larger than the machine's memory. Asking for the same run as a
        string first would defeat that, so it does not.

        ``workers`` splits the run across that many processes — ``"auto"`` for one per core bar
        one. The output is byte for byte what a single process writes; a row is a function of its
        own index, so the workers need no coordination and none of them can influence another.
        Anything that cannot be split safely quietly runs on one process instead: the in-memory and
        exact engines, a config given as a string rather than a file, Parquet output, and runs too
        short for the process startup to earn its cost. So does a ``<uniq>`` too tight for engine
        3's repair, which the in-memory engine has to build, once.
        So does a config that calls a web service, whose answers this object asks for once and
        keeps; ``parallel=`` on the generator is how many requests may be out together.
        """
        path = Path(target)
        # A .parquet name asks for the typed binary form. The extension is the whole switch —
        # there is no flag to remember and no second call to make.
        if path.suffix.lower() == ".parquet":
            with open_atomically(path, "wb") as out:
                parquet_output.write(self._config, self._run(), out.write, self._on_progress)
            return

        split = self._split(workers)
        if split is not None:
            parallel.write_file(*self._split_arguments(path, *split))
            return

        # Beside the destination and renamed over it at the end (see ``output/atomic.py``): a run
        # that stops partway leaves the previous file exactly as it was.
        with open_atomically(path, "w", encoding="utf-8") as out:
            self._run().write_to(out.write)

    def _split(self, workers: int | str | None) -> tuple[int, dict] | None:
        """How many processes split this run and the uniq arrangement they share, or ``None`` to
        run it here, in one process.

        The arrangement is worked out ONCE, here, before a single process exists. Empty for the
        configs with no env-level group, which is most of them, and then this costs nothing.
        """
        count = self._worker_count(workers)
        if count <= 1:
            return None
        plan: dict = {}
        if self._config.env_uniq_groups:
            from .engine import stream as stream_engine
            from .engine.exact_uniq import RepairNeededError

            exact = self.engine() == 3
            try:
                stream_engine.plan_uniq(
                    self._config,
                    self._packs,
                    self._now_millis,
                    self._base_dir,
                    exact,
                    self._on_progress,
                    lambda label, moved: plan.__setitem__(label, moved),
                )
            except RepairNeededError as e:
                # Engine 3 falls back here exactly as it does on one process. This used to
                # escape as the run's error instead, worded for engine 2 ("run without
                # mode=stream") on a run that never asked for it — only past the row count
                # where a run splits itself, so a bigger file failed where a smaller one ran.
                if not exact:
                    raise  # engine 2 has no fallback: its refusal is the answer
                self._fall_back_here(e)
                return None
        return count, plan

    def _split_arguments(self, destination, count: int, plan: dict) -> tuple:
        """What ``parallel.write_file`` and ``parallel.write_to`` take, after the destination."""
        assert self._config_file is not None  # _worker_count returns 1 without a file
        return (
            self._config_file,
            destination,
            self._options,
            count,
            self.count,
            self._on_progress,
            plan,
            # Seams on http batch boundaries, so no batch is fetched by two workers.
            math.lcm(1, *http_column.batches_in(self._config)),
        )

    def _fall_back_here(self, error: Exception) -> None:
        """A run the planning pass found too tight for engine 3's repair, built by this process.

        The in-memory engine has to build the table, and it must build it ONCE. Handing the blocks
        to workers would have each of them find the same tightness and build the whole table
        again. The planning pass's refusal is reused rather than repeated: the analysis that found
        it is the expensive half of a uniq run, so running the ordinary build from the top would
        do it twice. The refusals and the note are the ordinary build's, from the one function
        both go through.
        """
        with self._building:
            if self._rendered is None:
                self._rendered = engine.disk.fall_back(
                    error,
                    self._config,
                    self._packs,
                    self._now_millis,
                    self._base_dir,
                    self._on_progress,
                    engine.engine_was_named(self._config),
                    self._on_note,
                )

    def write_to(self, out: TextIO, workers: int | str | None = None) -> None:
        """The output written to an open text stream — ``sys.stdout``, an ``io.StringIO``.

        On a streaming engine the records go out as they are made, a batch of about a megabyte at
        a time, so the run's memory stays flat however much it writes: ``tdcv2 big.tdc | gzip``
        used to hold the whole output as one string on the way to the pipe, measured at 2.3 GB
        for a run ``-o`` wrote in 57 MB.

        ``workers`` splits the run across processes exactly as it does for ``write_file``, and
        the stream gets the same text in the same order: the workers make it a block at a time and
        this process writes the blocks in turn as they come, so a reader on a pipe has the first
        rows while the rest are being made.

        A row that fails partway into the run leaves every row before it written and flushed, and
        never part of itself: a reader on the other end of a pipe already has those rows, and a
        stream cannot be un-written anyway. The in-memory engine builds every row before the
        first is handed over, so there a failure comes before anything is written. Which engine
        runs — including a fallback from a streaming engine that refuses the config — is settled
        before the first byte, for the same reason.

        The stream is flushed, not closed. Parquet is binary and has no place on a text stream;
        ``write_file`` with a ``.parquet`` name is where it lives.
        """
        write = out.write
        split = self._split(workers)
        if split is not None:
            try:
                parallel.write_to(*self._split_arguments(write, *split))
            finally:
                # The blocks before a failure belong on the stream before the failure is
                # reported, as they do for one process.
                flush = getattr(out, "flush", None)
                if flush is not None:
                    flush()
            return

        # Built before the first write: this is where an engine refuses and another takes over,
        # and a stream that already holds rows from the first cannot take that back.
        result = self._run()
        pending: list[str] = []
        size = 0
        try:
            for record in result.records():
                pending.append(record)
                size += len(record)
                # One write per batch rather than per record: a write a row is most of the cost
                # of a large run that is not being written to a file.
                if size >= WRITE_BATCH_CHARS:
                    # Emptied BEFORE the write, so a write that fails — a closed pipe — is not
                    # tried a second time on the way out below.
                    batch = "".join(pending)
                    pending.clear()
                    size = 0
                    write(batch)
        finally:
            # On the way out either way: the rows made before a failure belong on the stream
            # before the failure is reported, and pending only ever holds whole records.
            if pending:
                batch = "".join(pending)
                pending.clear()
                write(batch)
            flush = getattr(out, "flush", None)
            if flush is not None:
                flush()

    def _worker_count(self, workers: int | str | None) -> int:
        """How many processes to actually use, which is one whenever splitting is not safe."""
        if workers is None:
            return 1
        if workers == "auto":
            # A process costs more to start than a short run costs to generate, so the automatic
            # choice splits only a long run. A number the user typed is taken as it is.
            if self.count < parallel.AUTO_JOBS_MIN_ROWS:
                return 1
            asked = parallel.default_workers()
        elif isinstance(workers, int):
            asked = workers
        else:
            raise ValueError(f'workers must be an int or "auto", not {workers!r}')

        if asked <= 1 or self._config_file is None or self.split_refusal() is not None:
            return 1
        # Each worker asks the service for its own rows, and this process would have to ask again
        # for whatever is read next: other answers than the ones just written, from a service that
        # does not answer alike twice.
        if not self._read_once and http_column.batches_in(self._config):
            return 1
        # An `each=` assertion does NOT keep a run on one process. The row its failure names is a
        # statement about the whole run, and the split run keeps it: blocks are written in order
        # and the run stops at the first block that failed, on the row one process names (see
        # `engine/parallel.py`).
        return self.fit_workers_to_memory(asked)

    def split_refusal(self) -> str | None:
        """Why no number of processes can split this run, or ``None`` when it can be split.

        The command line says so when a number was typed: a run that was asked to use eight
        processes and used one looks slow for no reason the reader can see.

        An env-level ``<uniq>`` group is not among the reasons: the parent works the arrangement
        out once and hands it to the workers. Neither is ``uniq="true"`` on a counter, which has
        nothing to arrange.
        """
        # Engine 1 holds the whole run and has nothing to split.
        if self.engine() == 1:
            return (
                "--jobs needs an engine that resolves each row on its own; this config uses the "
                "in-memory engine"
            )
        if any(uniq_needs_column(spec) for spec in self._config.sequences):
            return (
                '--jobs can\'t split this config: the config has uniq="true" on a sequence, '
                "which rearranges the generators inside one compound column — a worker resolving "
                "a row on its own cannot reproduce that"
            )
        if http_uniq.sequences(self._config):
            return (
                '--jobs can\'t split this config: the config has uniq="true" on a '
                'type="http" sequence, and only a thread that sees every answer of the '
                "service can tell a repeat"
            )
        # A worker numbers the rows of a group from the first row of the file.
        if counts_rows_beside_http(self._config.sequences):
            return (
                "--jobs can't split this config: the config asks a web service and picks rows by "
                "something other than a plain list, so a worker would ask the service again for "
                "every row above its own"
            )
        return None

    def fit_workers_to_memory(self, asked: int) -> int:
        """``asked`` processes, fewer if the data files they would each parse do not fit.

        Never zero: one process always runs, because slow beats refused. The command line says so
        when it cut a number the user typed; an automatic count is cut in silence.
        """
        total = _total_memory()
        if asked <= 1 or total <= 0:
            return max(1, asked)
        per_worker = BYTES_PER_WORKER_BASE + self._data_file_bytes() * PARSED_INFLATION
        return max(1, min(asked, int(total * SAFE_SHARE) // per_worker))

    def _data_file_bytes(self) -> int:
        """On-disk size of every ``src=`` file the config names — what each process parses again."""
        total = 0
        for _, src in _SRC.findall(self._source or ""):
            if not trim(src):
                continue
            try:
                found = file_gen.resolve(src, self._base_dir, self._packs.data_roots)
                total += found.stat().st_size
            except (ValueError, OSError):
                # Missing or unreadable: the validator reports it properly, and this must never be
                # the thing that fails a run.
                continue
        return total

    def to_list(self) -> list[Row]:
        """Every record, as rows."""
        result = self._run()
        for i in range(self.count):
            self._check_row(result, i)
        return [Row(result, i) for i in range(self.count)]

    def to_array(self) -> list[Row]:
        """Every record, as rows — the name the other four implementations use.

        The same thing ``to_list`` returns. One vocabulary across five languages is worth more
        here than each one's local habit, because this library exists to be used BESIDE the
        generator: a reader following an example written in another language should not have to
        translate the method names. ``to_list`` keeps working and is not deprecated.
        """
        return self.to_list()

    def to_string(self) -> str:
        """The whole output as one string.

        ``str(tdc)`` does the same and is the Pythonic spelling; this one exists so the name is
        the same in all five. Neither is preferred over the other.
        """
        return str(self)

    def get_at(self, index: int) -> Row:
        """One record by its position, without materialising the rest."""
        if index < 0 or index >= self.count:
            raise IndexError(f"row {index} is outside a run of {self.count}")
        result = self._run()
        self._check_row(result, index)
        return Row(result, index)

    def iterate(self):
        """Every record, one at a time.

        A generator rather than a list: a run too large to hold is exactly the case this is for.
        """
        result = self._run()
        for i in range(self.count):
            self._check_row(result, i)
            yield Row(result, i)

    def to_columns(self) -> dict[str, array[float] | list[str | None]]:
        """The run as COLUMNS rather than rows, with numbers as numbers.

        A column comes back as ``array("d", ...)`` — the standard library's array of doubles —
        only when EVERY cell in it is a finite number, and as a plain list otherwise. The type
        therefore says which, and a caller reading a numeric column never has to check for a
        label hiding in it.

        All-or-nothing on purpose: an array of doubles cannot hold "no value", and filling the
        gaps with NaN would put a number nobody generated where a ``parent=`` filter deliberately
        left nothing.

        Not a way to skip the number-to-string conversion: sequences hold their values as text,
        so this parses them. It is for the ergonomics, and for not building the whole file as one
        string first. A caller wanting numpy can hand the array straight to ``numpy.frombuffer``
        or ``numpy.array`` — no copy of ours stands in the way.
        """
        result = self._run()
        for i in range(self.count):
            self._check_row(result, i)
        out: dict[str, array[float] | list[str | None]] = {}
        for name in result.sequence_names():
            text = [result.value(name, i) for i in range(self.count)]
            numbers = _as_finite_numbers(text)
            out[name] = array("d", numbers) if numbers is not None else text
        return out

    def __iter__(self) -> Iterator[Row]:
        """The records one at a time, without building the list."""
        result = self._run()
        for i in range(self.count):
            self._check_row(result, i)
            yield Row(result, i)

    def __getitem__(self, index: int) -> Row:
        """One record by position."""
        result = self._run()
        if index < 0 or index >= self.count:
            raise IndexError(f"row {index} is outside a run of {self.count}")
        self._check_row(result, index)
        return Row(result, index)

    def __len__(self) -> int:
        return self.count

    # ── what the run is ─────────────────────────────────────────────────────────────────────

    @property
    def count(self) -> int:
        """The number of records this run produces."""
        return self._config.count

    @property
    def source(self) -> str:
        """The config text this run was built from.

        Exposed because a diagnostic names a line, and showing that line is what makes the
        complaint act on rather than look up.
        """
        return self._source

    @property
    def diagnostics(self) -> list[Diagnostic]:
        """Anything the config was warned about but not refused for.

        Errors are raised from the constructor, so whatever is left here is worth saying and not
        worth stopping for.
        """
        return self._diagnostics

    @property
    def config(self) -> Config:
        """The parsed config, for an output format that needs the schema as well as the values."""
        return self._config

    def seed_info(self) -> SeedInfo:
        """The seed in effect.

        ``generated`` is true when the config named no seed, in which case one was invented and
        this is the only record of it — worth logging, since re-running without it produces a
        different sample.
        """
        return SeedInfo(self._config.seed, self._seed_generated)

    def engine(self) -> int:
        """Which engine this config runs on: 1 in memory, 2 streaming, 3 exact on disk.

        Worth exposing because it explains the run's memory profile, and because a config that
        asked for disk mode and got engine 1 back is being told something useful — it uses a
        feature that has to see the whole column.
        """
        return router.resolve(self._config, self._packs)

    def engine_refusal(self) -> Diagnostic | None:
        """TDC342: the config names the streaming engine, which cannot build one of its columns.

        ``check`` named engine 2 for such a config and called it valid, and the run then stopped
        with the builder's refusal. The columns are BUILT here to answer, not looked up in a list: a
        list would have to be kept in step with every refusal of the builder, and each one missing
        from it is a config called valid that does not run. Building costs what it costs the run,
        which for this engine is nothing that grows with the rows.
        """
        if not router.is_forced(self._config) or self.engine() != 2:
            return None
        try:
            engine.stream.build_only(self._config, self._packs, self._now_millis, self._base_dir)
        except engine.stream.UnsupportedError as refusal:
            return named_engine_refuses(facade.parse(self._source).tree, str(refusal))
        return None

    def engine_choice(self) -> router.EngineChoice:
        """The engine this config runs on and why, in words — what ``check`` prints.

        ``downgraded`` says engine 3 was asked for and engine 1 runs the config instead.
        """
        return router.explain(self._config, self._packs)

    def uses_http(self) -> bool:
        """Whether this config calls a service — which makes the run non-reproducible.

        Anywhere counts: a sequence, a field, a part, an ``if=`` branch, a ``<mix>`` or
        ``<switch>`` case. It used to look at sequences and fields only, so a service called from
        a case went unnoticed.
        """
        return bool(http_column.batches_in(self._config))

    def preflight(self, materialized: bool = True) -> Diagnostic | None:
        """What this run is likely to cost in memory, or nothing when the answer is "not much".

        Worth asking before a large run rather than after: a config that will not fit says so in a
        millisecond here, and takes minutes to say so by thrashing. The estimate is deliberately
        crude — a cell is assumed to cost about forty bytes and a rendered record about two hundred
        — because the decision it informs is "is this the right order of magnitude", not "how many
        bytes exactly".

        ``materialized`` is whether the whole output will be held as one string, as ``str()`` does.
        A run written straight to a file, or to a stream with ``write_to``, does not pay that.
        """
        # A streaming engine holds one row, not the run, so its cost does not grow with count.
        streaming = self.engine() != 1
        slots = 4  # _count, _first, _last, _total
        for spec in self._config.sequences:
            slots += len(spec.fields) if spec.is_compound and spec.fields else 1
        cells = slots if streaming else self._config.count * slots
        estimated = cells * BYTES_PER_CELL
        if not streaming and materialized:
            estimated += self._config.count * BYTES_PER_RENDERED_CARD

        total = _total_memory()
        if total <= 0:
            return None  # Unknown, which is not the same as none at all.
        ratio = estimated / total
        if ratio < WARN_RATIO:
            return None

        estimated_text = human_bytes(estimated)
        total_text = human_bytes(total)
        if ratio >= ERROR_RATIO:
            return Diagnostic.error(
                "TDC201",
                f"estimated memory need (~{estimated_text}) exceeds this machine's RAM "
                f"({total_text}) — run will likely thrash or crash",
                "Reduce count, split the generation into smaller batches, or switch to disk mode "
                '(mode="disk") which is bounded-memory.',
                1,
                0,
            )
        return Diagnostic.warning(
            "TDC200",
            f"estimated memory need (~{estimated_text}) is a large share of this machine's RAM "
            f"({total_text}) — may lean on swap and slow down",
            'This will still run; for very large datasets mode="disk" keeps memory flat '
            "regardless of count.",
            1,
            0,
        )

    # ── the run itself ──────────────────────────────────────────────────────────────────────

    def rows(self):
        """The built run, for an output format that walks it directly."""
        return self._run()

    def _check_row(self, result, index: int) -> None:
        """An ``<assert each=>`` holds for every row a reader is handed, or the reader refuses.

        The text output always kept this promise; the row and column readers did not. ``that=`` is
        checked while the run is built, so it stopped every reader, but ``each=`` was checked only
        in the loop that writes text -- so ``to_array``, ``to_columns``, ``iterate`` and ``get_at``
        handed back the rows that failed it without a word. What each reader checks is what it
        hands back: every row for the whole-run readers, each row just before it is yielded, and
        for ``get_at`` the row it returns.
        """
        if any(spec.each for spec in self._config.asserts):
            assertions.check_row(
                self._config.asserts,
                result.value,
                lambda name: name in result.columns,
                index,
                lambda row: lambda name: result.items(name, row),
            )

    def _run(self):
        """Generated once and kept: asking for text and then for rows must not run it twice, and
        neither must two threads that ask at once."""
        if self._rendered is None:
            with self._building:
                if self._rendered is None:
                    self._rendered = self._build()
        return self._rendered

    def _build(self):
        # Routing, and recovering from a streaming refusal, live in `engine` — one place, so the
        # facade and the shared-case harness cannot come to different answers about one config.
        return engine.build(
            self._config,
            self._packs,
            self._now_millis,
            self._base_dir,
            self._on_progress,
            self._uniq_plan,
            self._on_note,
            read_again=not self._read_once,
        )


def _total_memory() -> int:
    """This machine's RAM, or zero when the platform will not say."""
    if sys.platform == "win32":
        return _total_memory_windows()
    try:
        return os.sysconf("SC_PAGE_SIZE") * os.sysconf("SC_PHYS_PAGES")
    except (ValueError, OSError, AttributeError):
        return 0


def _total_memory_windows() -> int:
    """The same question in the words Windows understands: it has no ``os.sysconf``."""
    import ctypes

    class MemoryStatusEx(ctypes.Structure):
        _fields_ = [
            ("dwLength", ctypes.c_ulong),
            ("dwMemoryLoad", ctypes.c_ulong),
            ("ullTotalPhys", ctypes.c_ulonglong),
            ("ullAvailPhys", ctypes.c_ulonglong),
            ("ullTotalPageFile", ctypes.c_ulonglong),
            ("ullAvailPageFile", ctypes.c_ulonglong),
            ("ullTotalVirtual", ctypes.c_ulonglong),
            ("ullAvailVirtual", ctypes.c_ulonglong),
            ("ullAvailExtendedVirtual", ctypes.c_ulonglong),
        ]

    status = MemoryStatusEx()
    status.dwLength = ctypes.sizeof(MemoryStatusEx)
    try:
        answered = ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status))
    except (AttributeError, OSError):
        return 0
    return int(status.ullTotalPhys) if answered else 0
