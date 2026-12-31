"""A run written as a typed binary file instead of as text.

The same preparation as the text renderer — one engine, one registry — so a config exported to
Parquet holds exactly the data it would have printed for that seed. Only the serialisation differs:
instead of formatting a record, each named ``<data>`` becomes a typed column.

Rows go out in row groups, each built, written and released before the next one starts, so memory
stays bounded however large the run is.
"""

from __future__ import annotations

import re
from collections.abc import Callable, Iterator
from dataclasses import dataclass

from ..format import interpolate
from ..generators import repeat as repeat_gen
from ..lib.text import trim
from ..model.config import Config
from ..sequence import assertions
from . import column_type
from . import columns as columns_lib
from .blank_cells import BlankCells
from .column_source import resolve
from .column_type import ColumnType
from .parquet import convert, map_levels, writer

# Rows per row group. Bounds peak memory and lets a reader skip whole groups. It is also the unit
# parallel generation would split on, because a group's bytes do not depend on where it sits.
ROW_GROUP_ROWS = 50_000


@dataclass(frozen=True, slots=True)
class _Plan:
    """Everything decided before a single row is rendered."""

    declared: list[columns_lib.Declared]
    columns: list[writer.Column]
    types: list[ColumnType]
    separators: list[str | None]
    #: The one name a column's template consists of, when it is one — so a list column whose
    #: source knows its elements (a per-row pool's field) is written from them, not re-split.
    soles: list[str | None]


def write(config: Config, rows, out: Callable[[bytes], None], on_progress=None) -> None:
    """The run written to a sink as a ``.parquet`` file."""
    plan = _plan(config)
    writer.write(plan.columns, _batches(plan, config, rows, on_progress), out)


def to_bytes(config: Config, rows) -> bytes:
    """The same, in memory — for a small output and for tests."""
    out = bytearray()
    write(config, rows, out.extend)
    return bytes(out)


def schema_of(config: Config) -> list[writer.Column]:
    """The resolved schema, for telling the user which types were chosen."""
    return _plan(config).columns


def _plan(config: Config) -> _Plan:
    declared: list[columns_lib.Declared] = []
    # A typed column never sits inside a <group> (TDC209), so only the block's own lines hold one.
    for line in config.block:
        for part in getattr(line, "parts", ()):
            name = None if part.name is None else trim(part.name)
            if not name:
                continue  # decorative text, not a column
            type_ = None
            if part.type is not None:
                try:
                    type_ = column_type.parse_output(part.type)
                except ValueError as e:
                    raise ValueError(f'column "{name}": {e}') from None
            declared.append(columns_lib.Declared(name, part.text, type_))

    if not declared:
        raise ValueError(
            'Parquet output needs at least one named column — add name="…" to a <data> in the '
            "<block>"
        )
    columns_lib.check_unique(declared)

    specs = config.sequences
    blanks = BlankCells(config.pools, config.inject)
    types: list[ColumnType] = []
    separators: list[str | None] = []
    built: list[writer.Column] = []
    for column in declared:
        # An explicit type= wins; otherwise the generator that feeds the column is asked.
        type_ = column.type or columns_lib.infer(column.template, config.inject, specs, blanks)
        types.append(type_)
        # A declared []T needs a separator too; a comma when the column was typed by hand rather
        # than derived from a repeating generator.
        if type_.is_repeated:
            sole = columns_lib.sole_reference(column.template, config.inject)
            source = None if sole is None else resolve(sole, specs, config.pools)
            separator = (
                None if source is None else columns_lib.separator_of(source.name, source.specs)
            )
            if type_.is_list and source and columns_lib.holds_flag_list(source.name, source.specs):
                separators.append(None)
            else:
                separators.append("," if separator is None else separator)
        else:
            separators.append(None)
        built.append(writer.Column(column.name, type_))
    soles = [columns_lib.sole_reference(column.template, config.inject) for column in declared]
    return _Plan(declared, built, types, separators, soles)


def _batches(
    plan: _Plan, config: Config, rows, on_progress=None
) -> Iterator[list[list[writer.Cell]]]:
    count = rows.count if isinstance(rows.count, int) else rows.count()
    items = getattr(rows, "items", None) or (lambda _name, _row: None)
    # The text path checks each row before writing it, and this path used to skip the check
    # altogether: `-o out.parquet` wrote every row that broke the config's own claim and exited
    # 0. Same check, same place, same first row named.
    per_row = any(spec.each for spec in config.asserts)
    columns = getattr(rows, "columns", None) or {}

    def known(name: str) -> bool:
        return name in columns

    start = 0
    while start < count:
        # Once per row group, which is fifty thousand rows: coarser than the text path's
        # half-percent, and it has to be — a row group is the unit this writer works in, and
        # there is no moment inside one where a partial group means anything.
        if on_progress is not None:
            on_progress("render", start, count)
        end = min(start + ROW_GROUP_ROWS, count)
        batch: list[list[writer.Cell]] = [[] for _ in plan.columns]

        for row in range(start, end):
            if per_row:
                assertions.check_row(
                    config.asserts, rows.value, known, row, lambda r: lambda name: items(name, r)
                )
            lookup = _lookup(rows, row)
            for i, column in enumerate(plan.declared):
                text = interpolate.apply(column.template, config.inject, lookup)
                type_ = plan.types[i]
                try:
                    if type_.is_list:
                        # A column that knows its elements hands them over whole, a comma inside
                        # one included.
                        sole = plan.soles[i]
                        held = None if sole is None else items(sole, row)
                        if held is not None:
                            elements = list(held)
                        else:
                            elements = _cut(text, plan.separators[i])
                        batch[i].append(writer.Cell(texts=elements))
                    elif type_.is_map:
                        value_type = type_.element
                        assert value_type is not None
                        pairs = map_levels.parse_cell(text, plan.separators[i], value_type.nullable)
                        batch[i].append(writer.Cell(pairs=pairs))
                    else:
                        batch[i].append(writer.Cell(value=convert.value(text, type_)))
                except ValueError as e:
                    raise ValueError(f'column "{column.name}", row {row + 1}: {e}') from None
        start = end
        yield batch


def _cut(text: str, separator: str | None) -> list[str]:
    """The elements of a printed list; an empty cell is an EMPTY LIST, not one holding a blank.

    A list of flags comes without a separator: it is joined by its value's, which may be nothing at
    all or a letter of ``true``, so it is cut into its own words.
    """
    return (
        re.findall("true|false", text) if separator is None else repeat_gen.split(text, separator)
    )


def _lookup(rows, row: int):
    names = set(rows.sequence_names())

    def lookup(name: str) -> str | None:
        value = rows.value(name, row)
        if value is None and name not in names:
            return None
        return "" if value is None else value

    return lookup
