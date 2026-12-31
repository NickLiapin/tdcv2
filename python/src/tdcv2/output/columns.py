"""The typed columns a ``<block>`` declares, and the types they carry.

A ``<data>`` with a ``name`` is a column; one without is decorative text and columnar output
ignores it. Which ``<line>`` it sits on does not matter — the columns are every named ``<data>`` in
document order. That keeps the text block and the schema the same construct, so a config gains
typed output without learning a second way to describe itself.

A column's type is resolved in one order, and the order is the point: an explicit ``type=`` wins;
failing that, the generator feeding the column is asked; failing that, it is text. Nothing is ever
guessed from the rendered VALUES, because that is exactly how ``007`` turns into ``7``.
"""

from __future__ import annotations

from dataclasses import dataclass

from ..generators import accumulate, counter, imperfections, number
from ..lib.text import trim
from ..model.config import Gen, Mix, SequenceSpec
from . import column_type
from .blank_cells import BlankCells
from .column_source import flag_owner, resolve, spec_named, writes_flag
from .column_type import ColumnType


@dataclass(frozen=True, slots=True)
class Declared:
    """One declared column: its name, the text it renders from, and its type if it declared one."""

    name: str
    template: str
    type: ColumnType | None


def infer(template: str, inject: str, specs: list[SequenceSpec], blanks: BlankCells) -> ColumnType:
    """The type of a ``<data>`` column that declared none.

    Asked of the generator that feeds it, and text when that does not say: we never guess from
    values, and a string never corrupts data. The column is nullable when the config can leave its
    cell empty — such a row is a NULL, not a reason to stop, because nobody declared the column
    required.

    A generator that repeats, and a field of a per-row pool, put several values in one cell: that is
    a LIST of whatever a single value would have been, its elements text when they cannot be told. A
    list has no NULL of its own, an empty cell being an empty list; its ELEMENTS are nullable where
    one of them can be empty.
    """
    sole = sole_reference(template, inject)
    source = None if sole is None else resolve(sole, specs, blanks.pools)
    if source is None:
        return _scalar("string", blanks.template(template, specs))
    kind = source.made or _kind_of(source.name, source.specs) or "string"
    repeats = separator_of(source.name, source.specs) is not None or holds_flag_list(
        source.name, source.specs
    )
    if source.list:
        # A member that holds a list of its own is one element here, its values joined.
        return _list_of("string" if repeats else kind, blanks.value(source))
    if repeats:
        return _list_of(kind, blanks.element(source))
    return _scalar(kind, blanks.template(template, specs))


def _scalar(kind: str, nullable: bool) -> ColumnType:
    return column_type.parse(f"{kind}|null" if nullable else kind)


def _list_of(element: str, nullable: bool) -> ColumnType:
    return column_type.parse_output(f"[]{element}|null" if nullable else f"[]{element}")


def sole_reference(template: str, inject: str) -> str | None:
    """The single sequence a template refers to, when it is exactly one substitution.

    Composite text has no single source type: ``${{First}} ${{Last}}`` is a sentence, not a number
    that happens to be spelled with a space in it.
    """
    marker = inject.find("%")
    if marker < 0:
        return None
    prefix = inject[:marker]
    suffix = inject[marker + 1 :]
    text = trim(template)
    if not text.startswith(prefix) or not text.endswith(suffix):
        return None
    inner = text[len(prefix) : len(text) - len(suffix)]
    # A second marker means more than one substitution, or literal text between them.
    if not inner or prefix in inner or "|" in inner:
        return None
    return trim(inner)


def _kind_of(name: str, specs: list[SequenceSpec], keep_zeros: bool = True) -> str | None:
    """A column's type from the generator that feeds it, or nothing when it cannot be told.

    The reliable middle step: a column that came from ``type="number"`` with no decimals is an
    int64, which is knowledge rather than inference. Everything uncertain returns nothing and
    becomes text. Whether the column can be blank is :class:`BlankCells`' question, not this one's.

    ``keep_zeros`` is off for a sum: ``007`` is text in a column of its own, and still the number 7
    when it is added up.
    """
    spec = spec_named(name, specs)
    if spec is None:
        # A ground-truth flag column is minted by a gen's anomaly_flag or a <mix flag=>, and is
        # never declared as a <sequence> of its own.
        return _flag_kind(name, specs)
    if spec.mix is not None:
        return _mix_kind(spec.mix, specs, keep_zeros)
    if spec.branches is not None:
        return _agreed([branch.gen for branch in spec.branches], specs, keep_zeros)
    return None if spec.gen is None else _gen_kind(spec.gen, specs, keep_zeros)


def _gen_kind(gen: Gen, specs: list[SequenceSpec], keep_zeros: bool) -> str | None:
    """The rules for one generator, shared between a plain sequence and a mix's cases."""
    # Output formatting rewrites the text, so the value is no longer of its raw type.
    if gen.attrs.get("mask") is not None or gen.attrs.get("case") is not None:
        return None
    # ``missing_as="NULL"`` prints a WORD where the value went missing, so the column holds text —
    # calling it int64 killed the run on the first missing row.
    missing = imperfections.parse_missing(gen.attrs)
    if missing is not None and missing.probability > 0 and missing.token != "":
        return None

    if gen.type == "number" and keep_zeros and number.keeps_leading_zeros(gen.attrs):
        # ``0000..9999`` and ``length="6"`` ask for a width, and a number has none: ``0970`` would
        # be written as 970. The zeros are what the config asked for, so the column is text.
        return None
    # A pattern draws a NUMBER from a shape — ``y_range="1..30"`` is a range of numbers whatever
    # the curve looks like — so it types exactly like a timeseries.
    if gen.type in ("number", "timeseries", "pattern"):
        return "double" if _decimals(gen) > 0 else "int64"
    if gen.type in ("increment", "decrement"):
        # A counter is whole until the config says otherwise. ``value="9.99"`` or ``step="0.50"``
        # — the fractional steps the counters page teaches — make every cell fractional, and
        # calling that an int64 does not merely mislabel it: the Parquet writer refuses the first
        # row and the run dies, on a config that prints perfectly well as text.
        counts = counter.counter_of(gen.attrs, gen.type == "increment")
        return "double" if counts.decimals > 0 else "int64"
    if gen.type == "running":
        # A running total is the arithmetic of the column it reads, so its type is that column's
        # — recursively, since ``of=`` may name another derived one. ``decimals=`` on the running
        # gen itself makes it fractional whatever the source was.
        if _decimals(gen) > 0:
            return "double"
        return _numeric_kind(gen, specs, keep_zeros and accumulate.read(gen.attrs) != "sum")
    if gen.type == "stat":
        # A statistic's type follows the OPERATION, which is declared. Counting is whole by
        # definition; a mean, a median and a standard deviation are not, whatever they are
        # computed from; a sum, a minimum and a maximum keep the source column's type.
        if _decimals(gen) > 0:
            return "double"
        op = trim(gen.attrs.get("op") or "")
        if op == "count":
            return "int64"
        if op in ("mean", "median", "stddev"):
            return "double"
        if op in ("sum", "min", "max"):
            return _numeric_kind(gen, specs, keep_zeros and op != "sum")
        return None
    if gen.type == "formula":
        # A formula's type is knowable exactly when the config declared how many digits it wants,
        # and not otherwise: ``expr="A + 1"`` is a whole number, ``expr="A / 2"`` is not, and
        # ``expr="A > 5 ? over : under"`` is a WORD. So ``decimals=`` is the one honest signal.
        places = _declared_decimals(gen)
        if places is None:
            return None
        return "double" if places > 0 else "int64"
    if gen.type == "file":
        # A file is a bag of whatever the file holds, so an ordinary read stays text.
        # ``read="quantile"`` is the exception, and not by inspection of the values: the file MUST
        # be numeric or the run refuses, so the column is a number by construction.
        #
        # Which number is decided by the config alone, because this layer never opens the file.
        # ``decimals="0"`` is the one declaration that promises whole values; without it the
        # precision comes from the source and may be fractional, so the safe answer is a double.
        if trim(gen.attrs.get("read") or "") != "quantile":
            return None
        return "int64" if _declared_decimals(gen) == 0 else "double"
    if gen.type == "date":
        # The default rendering is locale-shaped (05/25/1996), not ISO, so a date column is only
        # safe to infer when the config asked for ISO. Otherwise it stays text, and the author can
        # still say type="date" if they mean it.
        return "date" if gen.attrs.get("format") == "YYYY-MM-DD" else None
    if gen.type == "template":
        return "uuid" if gen.attrs.get("value", "").endswith(".uuid") else None
    return None


def _mix_kind(mix: Mix, specs: list[SequenceSpec], keep_zeros: bool) -> str | None:
    """A ``<mix>`` column's type, when every branch agrees on one.

    Deliberately strict: each case must be exactly one generator, and all of them must derive to
    the same type. A mix of a number and a word is text, and any doubt falls back to text — the
    rule that keeps a leading zero from being optimised away.
    """
    gens = []
    for case in mix.cases:
        if len(case.parts) != 1 or case.parts[0].gen is None:
            return None
        gens.append(case.parts[0].gen)
    return _agreed(gens, specs, keep_zeros)


def _agreed(gens: list[Gen], specs: list[SequenceSpec], keep_zeros: bool) -> str | None:
    """The one type every gen derives to, or nothing when one cannot be typed or two disagree.

    A ``<mix>``'s cases and an ``if=`` sequence's branches are both "one of these gens per row",
    so both are typed by this rule. That one branch can be blank and another cannot is no
    disagreement: the column is nullable.
    """
    if any(_repeats(gen) for gen in gens):
        # A branch that repeats puts a list in the cell, and `3,1` is no number.
        return None
    kinds = {_gen_kind(gen, specs, keep_zeros) for gen in gens}
    return kinds.pop() if len(kinds) == 1 else None


def separator_of(name: str, specs: list[SequenceSpec]) -> str | None:
    """The separator of the generator feeding ``name``, or nothing when it does not repeat.

    A list column splits its rendered text on exactly this, so the text view and the typed view can
    never disagree about where one value ends and the next begins.
    """
    spec = spec_named(name, specs)
    gen = None if spec is None else spec.gen
    return gen.attrs.get("separator", ",") if gen is not None and _repeats(gen) else None


def holds_flag_list(name: str, specs: list[SequenceSpec]) -> bool:
    """Is ``name`` the ``anomaly_flag`` of a generator that repeats?

    Its cell holds a flag per element of the value beside it.
    """
    owner = None if spec_named(name, specs) is not None else flag_owner(name, specs)
    return owner is not None and owner.gen is not None and _repeats(owner.gen)


def _flag_kind(name: str, specs: list[SequenceSpec]) -> str | None:
    """A flag is true or false; one a branch writes per element is a list on some rows, so text."""
    owner = flag_owner(name, specs)
    if owner is None:
        return None
    branches = [branch.gen for branch in owner.branches or []]
    return None if any(writes_flag(gen, name) and _repeats(gen) for gen in branches) else "bool"


def _repeats(gen: Gen) -> bool:
    return bool(trim(gen.attrs.get("repeat", "")))


def check_unique(columns: list[Declared]) -> None:
    """A duplicate name refused before anything is written — two columns cannot share one."""
    seen: set[str] = set()
    for column in columns:
        if column.name in seen:
            raise ValueError(f'duplicate column name "{column.name}"')
        seen.add(column.name)


def _decimals(gen: Gen) -> int:
    try:
        return int(float(trim(gen.attrs.get("decimals", "0"))))
    except ValueError:
        return 0


def _declared_decimals(gen: Gen) -> int | None:
    """``decimals=`` as the config WROTE it — ``None`` when it said nothing at all.

    Different from :func:`_decimals`, which reads an absent attribute as zero. Two generators need
    the difference: a formula is typed only when the config declared one, and a quantile read is
    whole only when it declared zero.
    """
    raw = trim(gen.attrs.get("decimals") or "")
    if raw == "":
        return None
    try:
        return int(float(raw))
    except ValueError:
        return None


def _numeric_kind(gen: Gen, specs: list[SequenceSpec], keep_zeros: bool) -> str | None:
    """The type of a total or a statistic that keeps its source's own: a number, or not told."""
    source = trim(gen.attrs.get("of") or "")
    kind = _kind_of(source, specs, keep_zeros) if source else None
    return kind if kind in ("int64", "double") else None
