"""What a run draws from, made out of one pack file: a list, a weighted list, or a generator.

Whatever is wrong with the file goes on the entry, as the sentence the config that asks for the
address is told, in the words the reference uses.
"""

from __future__ import annotations

import math
import os
from dataclasses import dataclass, field
from pathlib import Path

from ..distribution import deck
from ..generators import file as file_gen
from ..lib import numbers
from ..lib.text import trim
from . import header_fault, pack_body, pack_file
from .pack_body import PackBody
from .pack_file import PackFile
from .pack_layer import PackLayer, Placed


@dataclass(frozen=True, slots=True)
class Entry:
    """A loaded pack.

    ``percents`` are the shares of a weighted pack, kept for a weighted pick made one row at a time;
    ``None`` for any other. ``weights`` are the same shares as exact integers, parallel to
    ``values``: the line counts as written. A column is dealt from a deck of them, and a deck reads
    integers. ``generator`` is the text of a pack that ships a rule rather than a list, because
    listing every UUID is not a thing anyone can do.
    """

    values: list[str] = field(default_factory=list)
    percents: list[float] | None = None
    generator: str | None = None
    weights: list[int] | None = None
    #: The address the file answers to, whichever way it was asked for.
    address: str = ""
    #: The generator, read and checked; present exactly when ``generator`` is.
    body: PackBody | None = None
    #: The file of that generator, for the messages about it.
    file: str = ""
    #: Why the file cannot be used: an empty list, a body that does not parse, a weight that is not
    #: a count, two files at one address. Kept beside the address instead of raised at the scan,
    #: because it is a complaint about the config that asks for the pack. A broken file nobody uses
    #: stops nobody.
    unusable: str | None = None

    @property
    def weighted(self) -> bool:
        return self.percents is not None

    @property
    def is_generator(self) -> bool:
        return self.generator is not None


class _UnusableError(ValueError):
    """The sentence that goes on the entry."""


def read(layer: PackLayer, address: str, placed: Placed) -> Entry:
    try:
        return _read(layer, address, placed)
    except _UnusableError as fault:
        return Entry(address=address, unusable=str(fault))


def _read(layer: PackLayer, address: str, placed: Placed) -> Entry:
    if placed.unusable is not None:
        raise _UnusableError(placed.unusable)
    file = layer.locate(placed.file)
    pack = placed.read
    if pack is None:
        try:
            pack = pack_file.parse(layer.source.read_bytes(placed.file))
        except (OSError, ValueError):
            raise _UnusableError(f'cannot read data-pack file "{file}"') from None
        # Its address came from its path, unread. A header that names another one would have been
        # obeyed in a folder somebody fills by hand.
        declared = pack.header.get("address")
        if declared is not None and declared != address:
            raise _UnusableError(
                f'data-pack file "{file}" is found at "{address}" but its header says '
                f'"address: {declared}" — in an installed pack a file sits where its address says'
            )
    wrong = header_fault.header_fault(file, pack)
    if wrong is not None:
        raise _UnusableError(wrong)
    if "generator" in pack.header:
        return _generator(address, file, pack)
    if "file" in pack.header:
        entry = _external(address, file, pack)
    elif header_fault.weighted_flag(pack.header.get("weighted")):
        entry = _weighted(address, file, pack)
    else:
        entry = Entry(pack.values, address=address)
    if not entry.values:
        raise _UnusableError(f'data-pack address "{address}" ({file}) has no values')
    return entry


def _generator(address: str, file: str, pack: PackFile) -> Entry:
    named = f'generator "{address}" ({file})'
    text = "\n".join(pack.values)
    if not text:
        raise _UnusableError(f"{named} has an empty body")
    try:
        body = pack_body.read(text, pack.header.get("inject"))
    except pack_body.UnusableBodyError as fault:
        raise _UnusableError(f"{named}: {fault}") from None
    return Entry(generator=text, address=address, body=body, file=file)


def _external(address: str, file: str, pack: PackFile) -> Entry:
    """``file:`` — the values stand in a file of their own beside the pack, a list or one column of
    a table, with ``weight:`` naming the column of counts."""
    path = Path(os.path.abspath(Path(file).parent / pack.header["file"]))
    keys = ("column", "header", "delimiter")
    attrs = {key: pack.header[key] for key in keys if key in pack.header}
    try:
        weight = trim(pack.header.get("weight", ""))
        if not weight:
            return Entry(file_gen.values_of(path, attrs), address=address)
        weighted = file_gen.weighted_values_of(path, {**attrs, "weight": weight})
    except ValueError as fault:
        # What the reader itself says is worth passing on. What the operating system says is worded
        # by the platform, and adds nothing to "unreadable".
        said = "" if isinstance(fault, file_gen.UnreadableError) else f": {fault}"
        raise _UnusableError(
            f'data-pack file "{file}" references unreadable data file "{path}"{said}'
        ) from None
    return Entry(weighted.values, weighted.percents, None, weighted.weights, address)


def _weighted(address: str, file: str, pack: PackFile) -> Entry:
    """``weighted: true`` — each line is a value, a delimiter and a count.

    Cut at the LAST delimiter, so a value may hold one. An empty count is refused and not taken for
    a zero, which would delete the value without a word; a written 0 means "never drawn", and census
    files are full of them.
    """
    named = f'weighted pack "{address}" ({file})'
    given = pack.header.get("delimiter")
    try:
        delimiter = file_gen.parse_delimiter(given)
    except ValueError:
        raise _UnusableError(
            f'{named}: delimiter "{given}" must be one character or an alias '
            "(comma, semicolon, tab, pipe)"
        ) from None
    shown = "tab" if delimiter == "\t" else delimiter
    values: list[str] = []
    counts: list[float] = []
    for line in pack.values:
        left, found, right = line.rpartition(delimiter)
        if not found:
            raise _UnusableError(
                f'{named}: line "{line}" has no "{shown}count" — each line of a weighted pack is '
                f'"value{shown}count"'
            )
        value, raw = trim(left), trim(right)
        if not value:
            continue
        if not raw:
            raise _UnusableError(
                f'{named}: value "{value}" has an empty count — write 0 to exclude it, or give a '
                "number"
            )
        weight = numbers.plain_number(raw)
        if not math.isfinite(weight) or weight < 0:
            raise _UnusableError(
                f'{named}: count "{raw}" for "{value}" is not a non-negative number'
            )
        if weight > 0:
            values.append(value)
            counts.append(weight)
    if not values:
        raise _UnusableError(f"{named} has no values with a positive count")
    total = numbers.add_up(counts)
    # Written exactly as the reference computes it: another order of these operations changes the
    # last bits of the double, which moves a bound a weighted pick compares against. The deck deals
    # the counts AS WRITTEN: a percent is a rounded quotient, and its integer form would change the
    # window a pack's shares are exact in.
    percents = [(count / total) * 100 for count in counts]
    return Entry(values, percents, None, deck.decimal_weights(counts), address)
