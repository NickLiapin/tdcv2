"""Which sequences of a pack body a rule reads, and which sequences those read in turn.

A ``<valid>`` guard that turns a row down can only be answered by drawing again something it reads.
Everything else in the body has to stay as it was laid out: a share spread over a hundred rows is
exact because of where each value stands, and a value drawn again on its own lands wherever chance
puts it.
"""

from __future__ import annotations

import re
from collections.abc import Iterable, Iterator, Sequence
from typing import Any

from ..model.config import SequenceSpec
from ..packs import body_walk
from ..parser.config_builder import attributes
from .drawn_values import drawn_name

#: The attributes of a ``<gen>`` that never name another column. Any other may: ``missing_when=``,
#: ``of=``, ``plus=``, and every parameter of a distribution, which takes an expression.
_OWN = frozenset({"type", "name", "value"})


def field_names_in(node: Any) -> Iterator[str]:
    """Every name a ``<compute>`` or a ``<valid>`` tree asks for with ``<field name="…">``."""
    for child in node.content().element():
        opened, closed = child.openCloseElement(), child.selfClosingElement()
        element = opened or closed
        if element is None:
            continue
        if element.name.text == "field":
            name = attributes(element.attr()).get("name")
            if name is not None:
                yield name
        if opened is not None:
            yield from field_names_in(opened)


def _reading_texts(spec: SequenceSpec) -> list[str]:
    """Every text of a sequence that may name another one."""
    texts = [spec.parent, *(branch.if_expr for branch in spec.branches or ())]
    if spec.compute is not None:
        texts.extend(field_names_in(spec.compute))
    texts.extend(switch.on for switch in body_walk.switches_of(spec))
    texts.extend(body_walk.case_texts_of(spec))
    for gen in body_walk.gens_of(spec):
        texts.extend(value for key, value in gen.attrs.items() if key not in _OWN)
    return [text for text in texts if text is not None]


def _mentions(text: str, name: str) -> bool:
    """Is ``name`` written in ``text`` as a word of its own?"""
    return name != "" and re.search(rf"(?<!\w){re.escape(name)}(?!\w)", text) is not None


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
    return any(_mentions(text, name) for text in texts for name in names)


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
