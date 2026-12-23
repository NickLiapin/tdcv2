"""The body of a pack generator, built for a column: one value per position.

A body is a small config, so its sequences go through the very builder a config's go through. It
used to have a builder of its own that knew four shapes of seven: a ``<switch>``, an ``if=`` or a
value joined of parts stopped the run with an error about nothing the author had written.

The streaming engine resolves a body's own sequences at the cell's number in its group, which is the
position here.
"""

from __future__ import annotations

from collections.abc import Callable, Mapping
from dataclasses import dataclass, field, replace
from typing import TYPE_CHECKING, NamedTuple

from ..format import interpolate
from ..model.config import Config, Gen, Item, SequenceSpec
from ..packs.pack_body import ENGINE_ATTRIBUTES
from ..prng.prng import Sfc32
from . import memory, pack_valid, per_row

if TYPE_CHECKING:
    from ..generators.date_offset import Instant
    from ..packs.data_packs import Entry
    from .memory import _Run

#: The name a lone ``<gen>`` gets when it has to be built as a column.
SINGLE_NAME = "value"


@dataclass(frozen=True, slots=True)
class Build:
    """What a body asks of the column builder that a run does not."""

    #: The generator the caller's column has reached. A run starts its own off the seed.
    prng: Sfc32
    #: The body is built for ONE row of the column that names it, so nothing in it is laid out over
    #: a column.
    one_row: bool
    #: Every sequence of the body, when only some of them are being built. A column keeps more than
    #: its text when another one reads more — the instant behind a date, the value before a mask —
    #: and that reader may not be among these.
    siblings: list[SequenceSpec]
    #: Where the build puts those instants, for whoever builds the rest.
    instants: dict[str, list[Instant]]
    #: The columns that stand already, over the same rows, the instants kept beside them, and the
    #: elements of those that are lists.
    above: dict[str, list[str | None]] = field(default_factory=dict)
    above_instants: dict[str, list[Instant]] = field(default_factory=dict)
    above_lists: dict[str, Callable[[int], list[str]]] = field(default_factory=dict)
    #: The columns somebody OUTSIDE the body measures a date from: the one it prints. They keep
    #: their instants, as the ones measured from inside do.
    measured: tuple[str, ...] = ()


def values(
    entry: Entry, caller: Gen, count: int, run: _Run, instants_out: list[Instant] | None = None
) -> list[str]:
    """One value of the pack per position.

    ``instants_out``, when given, receives the date behind each value of a body that prints one
    column and nothing else.
    """
    body = entry.body
    assert body is not None
    printed = None if instants_out is None else interpolate.sole_reference(body.output, body.inject)
    one_row = run.per_row and count == 1
    # What the body is seeded with. It gets a seed and a stream identity like every other sequence:
    # without them a weighted pack column MOVED when an unrelated sequence was added in front of it,
    # and the same pack in two columns drew alike. The ROW is part of it when the body is built for
    # one row, or every row would draw the same. `run.per_row` is in the test, not the count alone:
    # a column of one row is still a column, and the streaming engines never salt it.
    # A repeat element keyed by a DRAWN key hands that key down as the column's seed.
    column_seed = run.column_seed if run.column_seed is not None else run.config.seed
    seed = f"{column_seed}|{run.column_stream_id or run.stream_id or ''}"
    if one_row:
        seed += f"|{per_row.absolute_row(run, 0)}"

    if body.single is not None:
        inner = replace(
            run,
            config=body_config(run.config, seed, body.inject, []),
            stream_id=None,
            rows=None,
            column_stream_id=None,
            column_seed=None,
            whole_run=False,
        )
        if run.packs.needs_whole_column(
            caller.attr("value"), caller.attrs.get("local") or run.config.locale, run.config.locale
        ):
            # One that keeps a share over the whole column is the one-sequence body the streaming
            # engine builds from it: a sequence whose one unnamed part composes its value, so the
            # part is keyed `value#p0` as any first part is.
            stream = per_row.with_rows(inner, f"{SINGLE_NAME}#p0", list(range(count)))
            return memory._column_values(body.single, count, stream, None, instants_out)
        # Any other is built with no stream at all, so what it lays out is dealt under a key drawn
        # from the generator.
        return memory._generate(body.single, count, inner, instants_out)

    pinned = pin(body.sequences, caller.attrs)
    build = Build(
        run.prng, one_row, pinned.specs, {}, measured=() if printed is None else (printed,)
    )
    lists: dict[str, Callable[[int], list[str]]] = {}
    # A build of its own: no pools, no groups. What it interpolates is marked the way ITS file says,
    # never the way the config does.
    run = replace(run, config=body_config(run.config, seed, body.inject, pinned.specs))
    columns = memory.build_body(run, count, build, lists)
    if body.validate is not None:
        pack_valid.enforce(body.validate, pinned, columns, lists, build, count, run)
    if instants_out is not None and printed is not None:
        instants_out.extend(build.instants.get(printed, ()))
    return [
        interpolate.apply(body.output, body.inject, memory._row_lookup(columns, row))
        for row in range(count)
    ]


def body_config(run: Config, seed: str, inject: str, sequences: list[SequenceSpec]) -> Config:
    """The config of a body: its seed, its marker, its sequences — and the RUN's row count, which
    ``_total`` and ``_last`` answer with however few rows the body is built over. None of the run's
    groups and assertions: those name the run's columns."""
    return replace(
        run,
        seed=seed,
        inject=inject,
        sequences=sequences,
        pools=[],
        env_uniq_groups=[],
        env_distinct_groups=[],
        asserts=[],
    )


class Pinned(NamedTuple):
    """A body's sequences under the caller's parameters."""

    specs: list[SequenceSpec]
    #: The parameters that replaced something, by the name they replaced.
    values: dict[str, str]


def pin(specs: list[SequenceSpec], caller_attrs: Mapping[str, str]) -> Pinned:
    """A caller attribute named after a sequence of the pack replaces it with a constant: ``<gen
    type="template" value="common.internet.email" domain="example.test"/>``.

    The constant is a plain text, which draws nothing, so the rest of the body stays exactly where
    it would otherwise be.
    """
    given = {
        name: caller_attrs[name]
        for name in (spec.name or "" for spec in specs)
        if name in caller_attrs and name not in ENGINE_ATTRIBUTES
    }
    return Pinned(
        [
            SequenceSpec(spec.name, items=[Item(text=given[spec.name])])
            if spec.name in given
            else spec
            for spec in specs
        ],
        given,
    )
