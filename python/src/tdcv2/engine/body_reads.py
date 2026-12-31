"""Which sequences of a pack body a rule reads, and which sequences those read in turn.

A ``<valid>`` guard that turns a row down can only be answered by drawing again something it reads.
Everything else in the body has to stay as it was laid out: a share spread over a hundred rows is
exact because of where each value stands, and a value drawn again on its own lands wherever chance
puts it.
"""

from __future__ import annotations

from collections.abc import Iterable, Sequence

from ..model.config import SequenceSpec
from ..packs import body_walk
from .drawn_values import drawn_name


def _reading_texts(spec: SequenceSpec) -> list[str]:
    """Every text of a sequence that may name another one."""
    return [*body_walk.column_texts_of(spec), *body_walk.case_texts_of(spec)]


def _names_of(spec: SequenceSpec) -> list[str]:
    """The names a sequence is read by: its own, and the flag columns written inside it."""
    own = [spec.mix] if spec.mix is not None else []
    return [spec.name or "", *body_walk.flags_of(body_walk.gens_of(spec), iter(own))]


def owns_column(spec: SequenceSpec, column: str) -> bool:
    """Is this column one the sequence builds: its value, a field, a flag, what it drew?"""
    return column == drawn_name(spec.name or "") or any(
        column == name or column.startswith(f"{name}.") for name in _names_of(spec)
    )


def _reads_any(texts: Iterable[str], spec: SequenceSpec) -> bool:
    names = _names_of(spec)
    return any(body_walk.mentions(text, name) for text in texts for name in names)


def read_by(texts: Iterable[str], specs: Sequence[SequenceSpec]) -> list[SequenceSpec]:
    """The sequences the texts read, and those they read, however many steps away."""
    read: list[SequenceSpec] = []
    pending = [list(texts)]
    while pending:
        source = pending.pop()
        for spec in specs:
            if spec not in read and _reads_any(source, spec):
                read.append(spec)
                pending.append(_reading_texts(spec))
    return read


def readers_of(
    sources: Sequence[SequenceSpec], specs: Sequence[SequenceSpec]
) -> list[SequenceSpec]:
    """The sequences that read any of ``sources``, however many steps away: one of them may be
    there."""
    reached = list(sources)
    readers: list[SequenceSpec] = []
    # One pass is enough: a sequence reads only what is declared above it.
    for spec in specs:
        texts = _reading_texts(spec)
        if any(_reads_any(texts, source) for source in reached):
            reached.append(spec)
            readers.append(spec)
    return readers
