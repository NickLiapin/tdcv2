"""Reject-and-retry for a pack's ``<valid>`` guard.

Some identifiers have combinations that were never issued — a region code that does not exist, a
date inside a national ID that never happened. A pack states the rule as a predicate and the engine
draws again until it passes.

What is drawn again is chosen so that a share the pack declares survives. A guard on a check digit
has nothing to say about a 60/40 split written beside it, and drawing the split again for the
rejected rows took it off its hundred: 597 rows of 1000 where 600 were asked for. So a sequence the
guard does not read is left alone; of those it reads, the ones that declare no share go first; and
only when those cannot answer the guard are the shares dealt again, over the rejected rows as a
column of their own. ``C`` of a 60/30/10 list that the guard never accepts then leaves its rows to
``A`` and ``B`` at two to one, which is their share of what passes.

Every shape a body may hold is drawn again the way it was drawn: by the same builder.
"""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import replace
from typing import TYPE_CHECKING, Any

from ..compute import evaluate_predicate
from ..compute import evaluate_row as compute_row
from ..model.config import SequenceSpec
from ..packs import body_walk, pack_body
from . import body_reads, memory, pack_generator

if TYPE_CHECKING:
    from .memory import _Run
    from .pack_generator import Build, Pinned

#: How many redraws a guard gets before the pack is called impossible.
_FUSE = 100

#: Attempts that leave a declared share where it is, before the shares are dealt again too.
_KEEP_SHARES_FOR = 50

_Columns = dict[str, "list[str | None]"]
_Lists = dict[str, "Callable[[int], list[str]]"]


def enforce(
    guard: Any,
    pinned: Pinned,
    columns: _Columns,
    lists: _Lists,
    build: Build,
    count: int,
    run: _Run,
) -> None:
    """Draw again, for every row whose predicate is false, what the predicate reads.

    Each attempt has a stream of its own, so the result is a function of the seed and the row. A
    sequence the caller pinned with a parameter is never drawn again.
    """

    def holds(row: int) -> bool:
        return evaluate_predicate(guard, memory._row_lookup(columns, row))

    rejected = [row for row in range(count) if not holds(row)]
    if rejected:
        redraw = _Redraw(pinned.specs, columns, lists, build, count, run)
        redraw.until(holds, rejected, guard, pinned)


def _nothing_to_redraw(pinned: Pinned) -> memory.EngineError:
    """A guard whose every input is pinned has had its answer from the start, and a hundred attempts
    would be a hundred no-ops ending in an error that named neither the parameter nor the value."""
    named = ", ".join(f'{name}="{value}"' for name, value in pinned.values.items())
    return memory.EngineError(
        f"pack generator <valid> rejects the value built from {named or 'the pinned parameters'}, "
        "and every sequence the guard reads is pinned, so there is nothing left to redraw. Pass a "
        "value the pack accepts, or drop the parameter and let the pack draw its own."
    )


class _Redraw:
    """The columns of one body, and the rows of them drawn again."""

    def __init__(
        self,
        specs: list[SequenceSpec],
        columns: _Columns,
        lists: _Lists,
        build: Build,
        count: int,
        run: _Run,
    ) -> None:
        self._specs = specs
        self._columns = columns
        self._lists = lists
        self._build = build
        self._count = count
        self._run = run

    def until(
        self, holds: Callable[[int], bool], rejected: list[int], guard: Any, pinned: Pinned
    ) -> None:
        drawn = [spec for spec in self._specs if spec.name not in pinned.values]
        asked = body_reads.read_by(body_reads.field_names_in(guard), self._specs)
        read = [spec for spec in drawn if spec in asked]
        # What decides the answer: everything the guard reads but a value worked out from the rest,
        # and a parameter the caller pinned.
        deciding = [spec for spec in read if not spec.is_computed]
        if not deciding:
            raise _nothing_to_redraw(pinned)
        followers = body_reads.readers_of(deciding, self._specs)
        free = [s for s in deciding if s not in followers and not self._keeps_share(s)]
        moved = body_reads.readers_of(free, self._specs)

        for attempt in range(1, _FUSE + 1):
            if attempt <= _KEEP_SHARES_FOR and free:
                self._draw_again(free, rejected, attempt)
                self._follow([spec for spec in read if spec in moved], rejected)
            else:
                self._draw_again(deciding, rejected, attempt)
                self._follow([spec for spec in read if spec.is_computed], rejected)
            rejected = [row for row in rejected if not holds(row)]
            if not rejected:
                # And whatever else in the body reads a value that has changed.
                self._follow(
                    [spec for spec in drawn if spec in followers and spec not in asked],
                    list(range(self._count)),
                )
                return
        raise memory.EngineError(
            f"pack generator <valid> constraint could not be satisfied for row {rejected[0]} "
            f"after {_FUSE} attempts — the base cannot produce a valid value"
        )

    def _keeps_share(self, spec: SequenceSpec) -> bool:
        """Does this sequence keep a share: one it declares, or one of the weighted list it draws
        from?"""
        if pack_body.declares_a_share(spec):
            return True
        packs, run_locale = self._run.packs, self._run.config.locale
        for gen in body_walk.gens_of(spec):
            if gen.type != "template":
                continue
            path, locale = gen.attr("value"), gen.attrs.get("local") or run_locale
            entry = packs.find(packs.resolve(path, locale))
            if (entry is not None and entry.weighted) or packs.needs_whole_column(
                path, locale, run_locale
            ):
                return True
        return False

    def _draw_again(self, again: list[SequenceSpec], rows: list[int], attempt: int) -> None:
        """Draw ``again`` for ``rows``, as a column that holds nothing but those rows."""
        built = self._built(again, rows, f"{self._run.config.seed}|valid|{attempt}")
        self._copy(again, built, list(zip(range(len(rows)), rows, strict=True)))

    def _follow(self, behind: list[SequenceSpec], rows: list[int]) -> None:
        """Bring the sequences that read a redrawn value up to date, on ``rows``.

        A computed one is worked out again from its row. Any other is built as it was the first
        time, off the same seed, so a ``<mix>`` that prints the redrawn number keeps every row on
        the branch its share gave it.
        """
        for spec in behind:
            if spec.is_computed:
                name = spec.name or ""
                mask = memory._parent_mask(spec, self._columns, self._count)
                for row in rows:
                    lookup = memory._row_lookup(self._columns, row)
                    self._columns[name][row] = (
                        compute_row(name, spec.compute, row, lookup) if mask[row] else None
                    )
                continue
            built = self._built([spec], list(range(self._count)), self._run.config.seed)
            self._copy([spec], built, [(row, row) for row in rows])

    def _built(
        self, only: list[SequenceSpec], rows: list[int], seed: str
    ) -> tuple[_Columns, dict[str, list[int | None]], _Lists]:
        # Every column but those being built, cut down to the rows: what they may read.
        def kept(column: str) -> bool:
            return not any(body_reads.owns_column(spec, column) for spec in only)

        instants: dict[str, list[int | None]] = {}
        lists: _Lists = {}
        build = replace(
            self._build,
            instants=instants,
            above={
                name: [values[row] for row in rows]
                for name, values in self._columns.items()
                if kept(name)
            },
            above_instants={
                name: [values[row] for row in rows]
                for name, values in self._build.instants.items()
                if kept(name)
            },
            above_lists={
                name: lambda at, items=items: items(rows[at])
                for name, items in self._lists.items()
                if kept(name)
            },
        )
        config = self._run.config
        run = replace(
            self._run, config=pack_generator.body_config(config, seed, config.inject, only)
        )
        return memory.build_body(run, len(rows), build, lists), instants, lists

    def _copy(
        self,
        again: list[SequenceSpec],
        built: tuple[_Columns, dict[str, list[int | None]], _Lists],
        moves: list[tuple[int, int]],
    ) -> None:
        """Put what was built into the body's own columns: position ``from`` at ``row``."""
        columns, instants, lists = built
        for name, values in columns.items():
            target = self._columns.get(name)
            if target is None or not any(body_reads.owns_column(spec, name) for spec in again):
                continue
            kept, moved_instants = self._build.instants.get(name), instants.get(name)
            for source, row in moves:
                target[row] = values[source]
                if kept is not None:
                    kept[row] = None if moved_instants is None else moved_instants[source]
            # Another `if=` branch may join its list with another separator.
            if name in self._lists and name in lists:
                self._lists[name] = _moved(
                    self._lists[name], lists[name], {row: source for source, row in moves}
                )


def _moved(
    was: Callable[[int], list[str]], now: Callable[[int], list[str]], source_of: dict[int, int]
) -> Callable[[int], list[str]]:
    return lambda row: now(source_of[row]) if row in source_of else was(row)
