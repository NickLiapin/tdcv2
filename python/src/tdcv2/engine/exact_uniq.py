"""Exact percentages and uniqueness at the same time, past the size of memory.

The streaming engine can give unique combinations, but only uniform ones: its mixed-radix index
spreads rows evenly over the combination space by construction. It can give exact percentages too.
It cannot give both, because the arrangement that satisfies one is not free to satisfy the other.
The in-memory engine does both by holding the whole table and repairing collisions, which is
precisely what stops working at scale.

So: build each column with its exact quota the seekable way, then ask whether the tuples happen to
be distinct — a question a sort on disk can answer with bounded memory. Usually they are, because a
run of a million rows over a space of billions collides by birthday odds, which is to say rarely.
Then nothing more is needed and the whole run stays flat in memory.

When there ARE collisions there are few of them, so they can be repaired in RAM: gather the
colliding rows plus enough neighbours to give them somewhere to move, learn which tuples already
exist inside that small value space, and rearrange the pool to avoid them. Only the pool's rows
move, and only among the pool's own values, so every column's totals come out exactly as declared.
A pool too tight to solve hands the config back to the in-memory engine rather than shipping data
that is nearly unique.
"""

from __future__ import annotations

import os
import tempfile
from collections.abc import Callable, Hashable, Iterator, Mapping
from contextlib import suppress
from dataclasses import dataclass
from itertools import chain
from pathlib import Path
from typing import NamedTuple

from ..distribution import deck as deck_mod
from ..sequence import uniq as uniq_lib
from ..sequence.uniq_blocks import RowKey
from ..sequence.uniq_redraw import (
    Redraws,
    TakenRecords,
    UniqCells,
    redraw_repeats,
    redrawn_cell_at,
)
from . import external_sort, fingerprint
from .uniq_pool import (
    JOIN,
    ArrangePool,
    BlockOf,
    Membership,
    arrange_across_blocks,
    arrange_each_block,
)

#: The block of the rows that are not in the group at all: they give nothing and take nothing.
OUTSIDE_BLOCK = "\x00"

# Separates a key from its row index in a sortable record. NUL sorts below everything.
SEP = "\x00"

# Enough digits for any run: the index is padded so byte order is also numeric order.
INDEX_WIDTH = 16


# The pool repair is quadratic; past this many collisions, the config is pathological.
def max_repair_rows_for(count: int) -> int:
    """How many colliding rows the bounded repair takes on, for a run of ``count``.

    A flat cap was written when the repair was quadratic in its pool. It is not any more, and
    collisions grow as the SQUARE of the run — so a flat cap doomed every sufficiently large run:
    97 million rows slid under 20,000 at 18,225, and 194 million tripped it at about 73,000. A
    thousandth of the rows keeps the repair pool in tens of megabytes at any size, and the floor
    keeps small runs as permissive as they were.
    """
    return max(20_000, count // 1000)


def max_redrawn_rows_for(count: int) -> int:
    """How many colliding rows may be drawn again, for a run of ``count``.

    A row drawn again (``uniq_redraw.py``) costs a few draws and one number to remember, against
    the nine rows held as tuples that a rearranged one needs.
    """
    return max(200_000, count // 50)


#: Rows past which the in-memory engine is NOT a fallback. Past this it cannot hold the table at
#: all, so falling back is not failing fast — it is failing after a long materialisation with
#: nothing written. Refusing with a sentence is the honest outcome.
IN_MEMORY_FALLBACK_MAX_ROWS = 20_000_000


class RepairNeededError(RuntimeError):
    """The exact construction collided and the bounded repair could not place every row.

    Two audiences, one sentence. A caller that CHOSE a bounded-memory engine for the user catches
    this and falls back to the in-memory engine, which has the whole table to work with. A caller
    the user forced into stream mode lets it through instead: holding the whole table is the one
    thing that user asked not to happen, so the text says what to change rather than claiming a
    fallback that did not occur.
    """

    def __init__(self, collisions: int, label: str, at_least: bool = False) -> None:
        """``at_least`` says the count is a floor, not a total.

        The scan that finds repeats stops as soon as it is past the cap, because nothing it could
        find afterwards changes the answer. What it gives up is the exact figure, and a number
        that is quietly 20,001 where the truth is 1,618,803 is worse than no number: it invites
        someone to widen a column by a little.
        """
        rows = f"more than {collisions} rows" if at_least else f"{collisions} row(s)"
        super().__init__(
            f"uniq {label} is too tight to repair without holding the whole table "
            f'({rows} couldn\'t be placed) — run without mode="stream" '
            "so the in-memory engine can arrange it."
        )


class UniqArrangement(NamedTuple):
    """How a uniq group was settled, as it travels between processes, by row. Only the rows that
    changed are in it."""

    #: The attempt that gave a row a new record (``uniq_redraw.py``).
    drawn: dict[int, int]
    #: The members' values of each row that moved.
    moved: dict[int, list[str]]


@dataclass(frozen=True, slots=True)
class Plan:
    """How an arrangement travels between the process that works it out and the ones that do not.

    Deciding which rows a uniq group moves where is a pass over every row to find the collisions
    and a second to learn which tuples are taken — the expensive half of a uniq run, and the same
    answer every time for a given config and seed. ``on_computed`` hands the result out;
    ``preset`` hands it back in, and a worker holding one skips the analysis entirely. That is what
    lets several processes render different row ranges of one uniq config instead of each
    repeating the whole hunt.

    The result is small — only the rows that actually moved — so it crosses a process boundary as
    JSON for nothing.
    """

    preset: UniqArrangement | None = None
    on_computed: Callable[[UniqArrangement], None] | None = None


@dataclass(frozen=True, slots=True)
class Field:
    """One uniq column: where it lands in the registry, its values, and its deck's weights."""

    id: str
    values: list[str]
    weights: list[int]


Resolver = Callable[[int], str]


def arrange(
    fields: list[Field],
    count: int,
    seed: str,
    label: str,
    tmp_dir: Path | None = None,
    on_progress=None,
    plan: Plan | None = None,
) -> dict[str, Resolver]:
    """The uniq columns, each dealt from a whole-run deck, and their tuples verified distinct.

    Whole-run, as every column of a uniq is dealt (see ``deck.deck_for_whole_run``): each share
    exact over the run, the same columns the in-memory engine builds.
    """
    decks = [deck_mod.deck_for_whole_run(count, f.weights, seed, f.id) for f in fields]
    counts = [list(d.q) for d in decks]

    upper = uniq_lib.upper_bound(counts)
    if count > upper:
        raise RuntimeError(
            f"uniq {label} is infeasible — its data supports at most {upper} distinct rows, but "
            f"{count} were requested. Widen a column's values or lower count."
        )

    resolvers: list[Resolver] = []
    for j, f in enumerate(fields):
        resolvers.append(
            lambda row, d=decks[j], values=f.values: values[deck_mod.category_at(d, row)]
        )

    # If any column uses each of its values at most once, the tuple is unique by that column
    # alone. Worth checking: it turns the whole verification pass into an inspection of a handful
    # of integers, and a serial-number column makes it true.
    for column_counts in counts:
        if all(c <= 1 for c in column_counts):
            # Nothing moves, and a worker waiting to be told must hear that rather than wait.
            if plan is not None and plan.on_computed is not None:
                plan.on_computed({})
            return _registry([f.id for f in fields], resolvers)

    return repair([f.id for f in fields], resolvers, count, label, tmp_dir, None, on_progress, plan)


def _registry(ids: list[str], resolvers: list[Resolver]) -> dict[str, Resolver]:
    return {name: resolvers[j] for j, name in enumerate(ids)}


class _RepairReport:
    """One rising scale for the whole ``uniq-repair`` phase.

    The repair is several steps with different units: candidate groups to check here, pool rows to
    prepare there, then a deal repeated per sweep. Reported straight, each step would restart the
    counter at zero, and a bar drawn from the phase would jump backwards every time one ended —
    which reads as a bug, not as progress.

    So the steps are added up. Each declares its size, the phase's total grows to hold it, and
    ``done`` only ever rises. The total is not known in advance and is not meant to be: it is what
    has been taken on so far.
    """

    def __init__(self, on_progress=None) -> None:
        self._on_progress = on_progress
        self._base = 0
        self._size = 0

    def _emit(self, done: int) -> None:
        if self._on_progress is not None:
            self._on_progress("uniq-repair", done, self._base + self._size)

    def step(self, size: int) -> None:
        """Take on a step of ``size`` units. Ends the previous one."""
        self._base += self._size
        self._size = size
        self._emit(self._base)

    def at(self, done: int) -> None:
        """``done`` units into the current step."""
        self._emit(self._base + done)

    def finish(self) -> None:
        """Close the phase full, so a watcher sees it end rather than stall."""
        self._emit(self._base + self._size)


def repair(
    ids: list[str],
    resolvers: list[Resolver],
    count: int,
    label: str,
    tmp_dir: Path | None = None,
    block_of: BlockOf | None = None,
    on_progress=None,
    plan: Plan | None = None,
    fingerprint_buckets: int = 0,
    each: list[RowKey | None] | None = None,
    cells: UniqCells | None = None,
) -> dict[str, Resolver]:
    """Verified, and whatever the construction left colliding repaired.

    The repair moves a small pool of rows and nothing else. That is what keeps the percentages
    exact: a value only ever changes hands between two rows of the pool, so every column ends the
    pass with the multiset it started with.

    ``block_of`` names which rows may trade values with each other. A ``<switch>`` member draws
    from a different list depending on another column, so a male row's first name is not a value a
    female row is allowed to hold; without this the repair would keep the tuple unique and stop the
    record making sense. Absent means one block holding everything, which is the ordinary case.
    With it, ``each`` says for every column what two rows of different blocks must agree on to trade
    it.

    ``cells`` are the cells of the columns, by row, when some may be drawn again; then only the
    others move.

    ``fingerprint_buckets`` names the pile count instead of working it out from ``count``. Zero
    means work it out, which is what every production caller passes. A test names it, because
    otherwise the fingerprint carrier is unreachable below a MILLION rows — and that left the whole
    on-disk duplicate hunt, the part engine 3 leans on for exactly the runs nobody can hold in
    memory, with no test at all in this port. The reference has carried the same knob for the same
    reason since the carrier was written.
    """
    # Told rather than worked out: the whole point of a plan. Nothing below this line runs.
    if plan is not None and plan.preset is not None:
        told = plan.preset
        return _apply_override(ids, _redrawn_resolvers(resolvers, cells, told.drawn), told.moved)

    # How the duplicates are hunted: by fingerprint on a large run, by tuple text on a small one.
    # The carrier is all that differs — the rows found are the same rows either way, because a
    # matching fingerprint is verified against the true tuples before it is believed.
    report = _RepairReport(on_progress)
    cap = max_repair_rows_for(count)
    drawn_cap = cap if cells is None else max_redrawn_rows_for(count)
    scan = _fingerprint_scan(
        resolvers, count, tmp_dir, drawn_cap, on_progress, report, fingerprint_buckets
    )

    repeated: list[int] = []
    if scan is not None:
        repeated = list(scan.excess)
    else:
        # The first row of every colliding group stays; the rest have to change.
        for group in _duplicate_groups(resolvers, count, tmp_dir):
            repeated.extend(group[1:])
    if not repeated:
        if scan is not None:
            scan.drop()
        if plan is not None and plan.on_computed is not None:
            plan.on_computed(UniqArrangement({}, {}))
        return _registry(ids, resolvers)
    if len(repeated) > drawn_cap:
        if scan is not None:
            scan.drop()
        # The fingerprint path stops counting once it is past the cap, so its figure is a floor.
        # Said as a floor; everywhere else it is exact.
        partial = scan is not None and scan.partial
        raise RepairNeededError(drawn_cap if partial else len(repeated), label, partial)
    repeated.sort()

    k = len(resolvers)
    drawn: dict[int, int] = {}
    excess = repeated
    if cells is not None:
        try:
            drawn, excess, tight = _redraw(resolvers, count, repeated, cells, scan)
        except BaseException:
            if scan is not None:
                scan.drop()
            raise
        if tight or len(excess) > cap:
            if scan is not None:
                scan.drop()
            raise RepairNeededError(len(excess), label)
    settled = _redrawn_resolvers(resolvers, cells, drawn)

    def done(override: dict[int, list[str]]) -> dict[str, Resolver]:
        report.finish()
        if scan is not None:
            scan.drop()
        if plan is not None and plan.on_computed is not None:
            plan.on_computed(UniqArrangement(drawn, override))
        return _apply_override(ids, settled, override)

    if not excess:
        return done({})

    # The colliding rows on their own often lack the variety to move — a lone duplicate can only
    # re-form the tuple it already has. So the pool takes in donor rows sampled across the run,
    # which gives the arrangement room without letting any value leave the pool.
    donor_target = min(count - len(excess), 8 * len(excess) + 24)
    in_pool = set(excess)
    if donor_target > 0 and block_of is None:
        stride = max(1, count // donor_target)
        for i in range(0, count, stride):
            if len(in_pool) - len(excess) >= donor_target:
                break
            in_pool.add(i)
    elif donor_target > 0:
        # Donors have to come from the row's OWN block, or they arrive holding values it is not
        # allowed to take. Wanted per block, in proportion to how many of its rows have to move.
        wanted: dict[Hashable, int] = {}
        for row in excess:
            block = block_of(row)
            wanted[block] = wanted.get(block, 0) + 8
        for block in wanted:
            wanted[block] += 24
        stride = max(1, count // max(1, donor_target))
        for i in range(0, count, stride):
            if i in in_pool:
                continue
            block = block_of(i)
            left = wanted.get(block, 0)
            if left <= 0:
                continue
            wanted[block] = left - 1
            in_pool.add(i)

    def settle(arrange: ArrangePool) -> dict[int, list[str]] | None:
        """The new values of the pool's rows, or ``None`` when no arrangement was found."""
        pool = sorted(in_pool)
        report.step(len(pool))
        pool_columns = [[settled[j](row) for row in pool] for j in range(k)]
        pool_space = [set(column) for column in pool_columns]

        # "Is this tuple taken?" — answered one of two ways.
        #
        # Large run: no structure at all. The sorted fingerprint piles on disk ARE the ledger, and a
        # query is a binary search. Small run: derive every row's tuple once more and hold the ones
        # inside the pool's value space in an exact set, exactly as before.
        ledger: fingerprint.Ledger | None = None
        forbidden: Membership
        if scan is not None:
            # A row drawn again left the record its fingerprint was taken of, and holds another.
            ledger = fingerprint.Ledger(scan.sorted_paths, in_pool.union(drawn))
            again = {_key_at(settled, row) for row in drawn if row not in in_pool}
            forbidden = _DrawnMembership(again, ledger)
        else:
            exact: set[str] = set()
            for i in range(count):
                if i in in_pool:
                    continue
                tuple_values = []
                in_space = True
                for j in range(k):
                    value = settled[j](i)
                    if value not in pool_space[j]:
                        in_space = False
                        break
                    tuple_values.append(value)
                if in_space:
                    exact.add(JOIN.join(tuple_values))
            forbidden = _ExactMembership(exact)
        try:
            arranged = arrange(pool_columns, pool, block_of, forbidden, report)
        finally:
            if ledger is not None:
                ledger.close()
        if arranged is None:
            return None
        return {row: [column[m] for column in arranged] for m, row in enumerate(pool)}

    try:
        override = settle(arrange_each_block)
        if override is None and block_of is not None and each is not None:
            # The rows of a block have nothing left to trade, and a column may ask less than the
            # block does: its value may come from any row of its class. Every row is looked at when
            # the even walk does not meet enough of them: the children of one parent value can be a
            # few rows of thousands.
            stride = max(1, count // max(1, donor_target))
            left = donor_target
            for i in chain.from_iterable(range(first, count, stride) for first in range(stride)):
                if left <= 0:
                    break
                if i in in_pool or block_of(i) == OUTSIDE_BLOCK:
                    continue
                in_pool.add(i)
                left -= 1
            override = settle(arrange_across_blocks(each))
        if override is None:
            raise RepairNeededError(len(excess), label)
    except BaseException:
        if scan is not None:
            scan.drop()
        raise
    return done(override)


def _redraw(
    resolvers: list[Resolver],
    count: int,
    repeated: list[int],
    cells: UniqCells,
    scan: _FingerprintScan | None,
) -> Redraws:
    """A row with a cell that may be drawn again needs no other row: its record is asked for until
    it is new, which is told by the records as they were drawn — the fingerprints on a large
    run."""
    ledger: fingerprint.Ledger | None = None

    def records() -> TakenRecords:
        nonlocal ledger
        if scan is None:
            return {_key_at(resolvers, i) for i in range(count)}.__contains__
        ledger = fingerprint.Ledger(scan.sorted_paths, set())
        return ledger.has

    try:
        return redraw_repeats(repeated, len(resolvers), cells, records)
    finally:
        if ledger is not None:
            ledger.close()


def _key_at(resolvers: list[Resolver], row: int) -> str:
    return JOIN.join(resolver(row) for resolver in resolvers)


def _redrawn_resolvers(
    resolvers: list[Resolver], cells: UniqCells | None, drawn: Mapping[int, int]
) -> list[Resolver]:
    """The columns with the free cells of some rows drawn again, each row on its attempt."""
    if cells is None or not drawn:
        return resolvers

    def redrawn(m: int, base: Resolver) -> Resolver:
        def resolve(row: int) -> str:
            again = redrawn_cell_at(cells, m, drawn, row)
            return base(row) if again is None else again.value

        return resolve

    return [redrawn(m, base) for m, base in enumerate(resolvers)]


def _apply_override(
    ids: list[str], resolvers: list[Resolver], override: dict[int, list[str]]
) -> dict[str, Resolver]:
    """Columns that answer from the override where there is one, and from the resolver elsewhere.

    Which is all a repaired uniq column IS.
    """
    out: dict[str, Resolver] = {}
    for j, name in enumerate(ids):
        base = resolvers[j]
        out[name] = lambda row, column=j, base=base: (
            override[row][column] if row in override else base(row)
        )
    return out


class _ExactMembership:
    """The small-run answer: every in-space tuple, held exactly."""

    def __init__(self, keys: set[str]) -> None:
        self._keys = keys

    def has(self, key: str) -> bool:
        return key in self._keys


class _DrawnMembership:
    """The large-run answer once some rows were drawn again: their new records, then the piles."""

    def __init__(self, again: set[str], ledger: fingerprint.Ledger) -> None:
        self._again = again
        self._ledger = ledger

    def has(self, key: str) -> bool:
        return key in self._again or self._ledger.has(key)


@dataclass
class _FingerprintScan:
    """What the fingerprint hunt produced: the sorted piles, their home, and the verified rows."""

    sorted_paths: list[Path]
    directory: Path
    excess: list[int]
    #: True when the verify stopped at the cap, so ``excess`` is a floor.
    partial: bool = False

    def drop(self) -> None:
        for path in self.sorted_paths:
            path.unlink(missing_ok=True)
        with suppress(OSError):
            self.directory.rmdir()


def _fingerprint_scan(
    resolvers: list[Resolver],
    count: int,
    tmp_dir: Path | None,
    stop_after: int,
    on_progress=None,
    report=None,
    buckets_named: int = 0,
) -> _FingerprintScan | None:
    """Hunt duplicates by fingerprint, or return None to leave the text path in charge.

    Every row's tuple is hashed into a 13-byte record routed straight to its pile; each pile is
    sorted as raw bytes; groups sharing a hash are CANDIDATES. Verification then recomputes the
    true tuples for those few rows, so a 64-bit collision costs one recomputation and never a
    false duplicate — the rows returned are exactly the ones the text sort would name.
    """
    buckets = buckets_named or fingerprint.bucket_count_for(count, os.cpu_count() or 1)
    if buckets < 2:
        return None

    directory = Path(tempfile.mkdtemp(prefix="tdc-fp-", dir=tmp_dir))
    raw_paths = fingerprint.write_piles(resolvers, 0, count, directory, "raw", buckets, on_progress)

    sorted_paths: list[Path] = []
    candidates: list[list[int]] = []
    for b in range(buckets):
        if on_progress is not None:
            on_progress("uniq-sort", b, buckets)
        out = directory / f"sorted-{b}"
        fingerprint.sort_files([raw_paths[b]], out, directory)
        raw_paths[b].unlink(missing_ok=True)
        sorted_paths.append(out)
        candidates.extend(fingerprint.candidate_groups(out))

    # Past the cap the caller refuses whatever the exact figure is, so the verify is told where
    # the answer stops mattering.
    excess = _verify(resolvers, candidates, report, stop_after)
    return _FingerprintScan(sorted_paths, directory, excess, len(excess) > stop_after)


def _verify(
    resolvers: list[Resolver],
    candidates: list[list[int]],
    report=None,
    stop_after: int | None = None,
) -> list[int]:
    """Keep only the rows whose tuples GENUINELY repeat, lowest row of each group spared.

    Reported, because this is part of where a large run goes quiet. Every candidate group is a
    set of rows sharing a 64-bit hash, and each costs a tuple recomputed per row to tell a real
    duplicate from a hash collision. Measured in the reference at 6,000,000 rows over
    900,000,000 possible pairs: 19,851 groups in a tenth of a second — the seconds are spent
    below, rearranging.
    """
    excess: list[int] = []
    if report is not None:
        report.step(len(candidates))
    report_every = max(1, len(candidates) // 200)
    for done, group in enumerate(candidates):
        if report is not None and done % report_every == 0:
            report.at(done)
        by_key: dict[str, list[int]] = {}
        for row in group:
            key = JOIN.join(resolver(row) for resolver in resolvers)
            by_key.setdefault(key, []).append(row)
        for rows in by_key.values():
            if len(rows) < 2:
                continue  # a hash collision, not a duplicate
            rows.sort()
            excess.extend(rows[1:])
        # Past the cap the run falls back to the in-memory engine whatever the exact figure is,
        # and finding it out costs a tuple recomputed per row for every remaining group. On a
        # config that misses the cap by two orders of magnitude — 1,618,803 rows against 20,000
        # — the reference measured 6.79 s to finish counting against 0.08 s to stop here.
        if stop_after is not None and len(excess) > stop_after:
            break
    excess.sort()
    return excess


def _duplicate_groups(
    resolvers: list[Resolver], count: int, tmp_dir: Path | None
) -> Iterator[list[int]]:
    """The groups of rows whose tuples are identical, in bounded memory.

    Sorting is what makes this affordable: equal keys end up adjacent, so the scan holds one group
    rather than a set of every tuple seen. The row index is padded to a fixed width and appended
    after a NUL, which makes plain byte order the same as ordering by key and then by row — no
    record has to be parsed to be compared.
    """

    def records() -> Iterator[str]:
        for row in range(count):
            key = JOIN.join(resolver(row) for resolver in resolvers)
            yield f"{key}{SEP}{row:0{INDEX_WIDTH}d}"

    current_key: str | None = None
    group: list[int] = []
    for record in external_sort.sort(records(), 0, tmp_dir):
        split = record.rfind(SEP)
        key = record[:split]
        index = int(record[split + 1 :])
        if key != current_key:
            if len(group) >= 2:
                yield group
            group = []
            current_key = key
        group.append(index)
    if len(group) >= 2:
        yield group
