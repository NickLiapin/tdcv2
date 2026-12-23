"""A pool named where a column belongs.

``<pool name="Doctors" count="30">`` is a table the rows draw from. No row has a ``Doctors``, so an
expression that names it reads the word: ``count(Doctors)`` and ``count(Doctors.age)`` were one on
every row, and the condition around them always true or always false. A pool with a lifetime is
different — its fields are columns of the row — and answers through ``expr_reads.settle_record``.

Only where a word cannot be meant: a dotted name, or the subject of a function that reads a list.
``Role == Doctors`` may well be about the word.
"""

from __future__ import annotations

from collections.abc import Collection

from ..errors.diagnostic import Diagnostic
from ..expr.parse import Call, Node
from .expr_reads import Read, Site

#: The functions whose first argument is a list.
_LIST_READING_FUNCTIONS = ("at", "count", "join", "mean", "median", "stddev", "sum")

#: These range over a list given alone, and over loose values otherwise.
_LIST_OR_VALUES_FUNCTIONS = ("max", "min")


def list_subject(call: Call) -> Node | None:
    """The argument a function reads as a list, when it reads one."""
    if not call.args:
        return None
    alone = len(call.args) == 1 and call.name in _LIST_OR_VALUES_FUNCTIONS
    return call.args[0] if alone or call.name in _LIST_READING_FUNCTIONS else None


def table_read(read: Read, listed: bool, tables: Collection[str], site: Site) -> Diagnostic | None:
    """TDC215 for such a name, in the words a condition has for any name nobody declared."""
    if read.root not in tables or (read.text == read.root and not listed):
        return None
    return Diagnostic.error(
        "TDC215",
        f'"{read.text}" is not a declared sequence — the condition reads it as the literal text '
        f'"{read.text}"',
        f'"{read.root}" is a pool, a table the rows draw from. Draw a member in a <sequence> with '
        f'<gen type="pool" value="{read.root}"/>, and read a field of that sequence.',
        site.line,
        site.column,
    )
