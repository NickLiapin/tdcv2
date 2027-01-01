"""A pack body held to the rules of a config.

A body is read by the same engine as the ``<env>`` of a config, and a mistake in it costs the same:
``lenght="4"`` was dropped without a word, and ``value="9..x"`` stopped the run with a message that
did not say which file to open. So the body is checked as the config it would be.
"""

from __future__ import annotations

from typing import TYPE_CHECKING

from ..errors.diagnostic import Severity
from ..parser import facade
from .pack_entry import Entry

if TYPE_CHECKING:  # pragma: no cover - typing only
    from .data_packs import DataPacks

#: A body is not a whole config, and these say only that.
_NOT_ABOUT_A_BODY = frozenset(
    {"<data> is not allowed directly inside <env>", 'unknown child of <env>: "<valid>"'}
)

#: What a pack draws from is followed by ``pack_reach``, which names the chain of packs.
_ABOUT_ANOTHER_PACK = frozenset({"TDC071", "TDC170", "TDC217"})


def body_fault(packs: DataPacks, entry: Entry, locale: str) -> str | None:
    """The first thing a config with this body in it would be refused for."""
    # The validator asks the packs questions, and this is one of the answers.
    from ..validator.validate import validate

    body, text = entry.body, entry.generator
    if body is None or text is None:
        return None
    if body.single is not None:
        config = f'<env count="1"><sequence name="value">{text}</sequence></env>{_block("")}'
    else:
        config = f'<env count="1" inject={_quoted(body.inject)}>{text}</env>{_block(body.output)}'
    found = [
        d
        for d in validate(facade.parse(f"<tdc>{config}</tdc>").tree, packs=packs, locale=locale)
        if d.severity == Severity.ERROR
        and d.code not in _ABOUT_ANOTHER_PACK
        and d.message not in _NOT_ABOUT_A_BODY
    ]
    if not found:
        return None
    first = min(found, key=lambda d: (d.line, d.column))
    near = f": {first.suggestion}" if first.suggestion else ""
    return f'generator "{entry.address}" ({entry.file}): {first.message}{near}'


def _block(output: str) -> str:
    return f"<block><line><data>{output}</data></line></block>"


def _quoted(text: str) -> str:
    return f"'{text}'" if '"' in text else f'"{text}"'
