"""The parts of a config the engines work from.

A deliberately small model: what the shared fixtures exercise, and no more. Growing it one
verified fixture at a time is the point — a wider model with nothing checking it would just be a
guess about what the reference does.
"""

from __future__ import annotations

from collections.abc import Callable, Hashable, Sequence
from dataclasses import dataclass, field, replace
from typing import Any, Protocol

from ..lib.text import trim
from ..prng.prng import Sfc32

#: What a value is TURNED INTO after it is drawn: spiked, blanked, re-spelled.
_VALUE_MODIFIERS = frozenset(
    {"anomaly", "anomaly_factor", "missing", "missing_as", "missing_when", "mask", "case"}
)


@dataclass(frozen=True, slots=True)
class Gen:
    """A single ``<gen>``: its type plus every attribute, unparsed."""

    type: str
    attrs: dict[str, str]
    #: What each element of the cell was dealt, when the cell is drawn again: the new draw keeps
    #: it. Absent in a config, where every generator deals for itself (``engine/held_elements.py``).
    held: Sequence[HeldElement] | None = None
    #: See :meth:`bare`.
    _bare: Gen | None = field(default=None, init=False, repr=False, compare=False)

    def attr(self, name: str, fallback: str = "") -> str:
        return self.attrs.get(name, fallback)

    def bare(self) -> Gen:
        """The same gen, its value left as it is drawn: nothing spikes, blanks or spells it. One
        object for one gen: what a run keeps for a generator, such as the answers of an http column,
        it keeps by the object."""
        if self._bare is None:
            attrs = {k: v for k, v in self.attrs.items() if k not in _VALUE_MODIFIERS}
            object.__setattr__(self, "_bare", replace(self, attrs=attrs))
        assert self._bare is not None
        return self._bare


class ElementWalk(Protocol):
    """Writes one element of a pattern with weighted choices: the first draw is dealt its branches,
    and every later one keeps them (``engine/repeat_shares.py``)."""

    def draw(self, prng: Sfc32) -> str: ...

    def path(self) -> Hashable:
        """The branches the element was dealt."""
        ...


@dataclass(frozen=True, slots=True)
class Fate:
    """What ``anomaly=`` and ``missing=`` dealt to one value."""

    spiked: bool
    blank: bool
    #: Did ``missing_when="_value > 5"`` pick the value? Noted where the condition asks about the
    #: value itself: another one drawn in its place has to be answered the same, or the share would
    #: be a share of other rows.
    eligible: bool | None = None


@dataclass(frozen=True, slots=True)
class DrawnText:
    """A text drawn for one cell, and the date it was printed from."""

    value: str
    #: Its milliseconds, or ``None`` when it was printed from no date.
    instant: int | None


@dataclass(frozen=True, slots=True)
class HeldElement:
    """What one element of a cell was dealt by a share of its generator."""

    #: The same for elements that were dealt the same.
    key: Hashable
    #: The number, held to the length group the element was dealt.
    gen: Gen | None = None
    #: The way of a pattern along the branches the element was dealt.
    walk: ElementWalk | None = None
    #: The cell of a pack that keeps a share, drawn again on the stream given with the share in
    #: place; ``None`` when the pack turns down whatever the share allows
    #: (``engine/pack_redraw.py``).
    body: Callable[[str], DrawnText | None] | None = None
    #: Whether ``anomaly=`` spiked the element and ``missing=`` blanked it.
    fate: Fate | None = None


@dataclass(frozen=True, slots=True)
class CasePart:
    """One piece of a ``<case>`` body: literal text, a generator, a nested mix or a nested switch.

    A case concatenates its pieces, which is what lets a branch read as ``A-`` followed by a
    pattern rather than as a separate prefix column.

    A nested ``<switch>`` contributes a value only — it has no ``name``, so nothing can
    interpolate it — and it looks its subject up over the rows of the branch it sits in.
    """

    text: str | None = None
    gen: Gen | None = None
    mix: Mix | None = None
    switch: Switch | None = None


@dataclass(frozen=True, slots=True)
class Case:
    """One branch of a ``<mix>`` or ``<switch>``.

    ``anomaly`` is a label only. It injects nothing; the branch's own generator produces the
    outlier, and the flag column marks who chose it.
    """

    parts: list[CasePart]
    anomaly: bool = False


@dataclass(frozen=True, slots=True)
class Mix:
    """``<mix name="X" percent="80,20">`` — several ways to build one value, apportioned exactly.

    Different from a conditional sequence: a conditional asks about another column, a mix asks
    for a share of the run. It is how a column gets a rare shape — 2% malformed addresses, 5%
    legacy-format ids — in a stated proportion rather than an approximate one.
    """

    percent: str | None
    flag: str | None
    cases: list[Case]


@dataclass(frozen=True, slots=True)
class SwitchEntry:
    """One ``<switch>`` entry: its keys, and how to build the value when one of them matches."""

    keys: list[str]
    value: Case


@dataclass(frozen=True, slots=True)
class Switch:
    """``<switch name="X" on="Subject">`` — a lookup table.

    A pure function of the subject's value, so unlike everything else here it consumes no
    randomness of its own beyond what its cases' generators use. Currency from country, tax rate
    from region: the pairing is a fact, not a choice.
    """

    on: str
    entries: list[SwitchEntry]
    fallback: Case | None = None


@dataclass(frozen=True, slots=True)
class Field:
    """One named field of a compound sequence."""

    name: str
    gen: Gen


@dataclass(frozen=True)
class Item:
    """One item of a composed sequence's body, in source order.

    A named ``<gen>`` or ``<data>`` is a field; an unnamed one is part of the
    sequence's own value. Exactly one of the three is set — and ``constant_name``
    beside ``text`` makes a named ``<data>``, the only field that costs no draw.
    """

    field: Field | None = None
    gen: Gen | None = None
    text: str | None = None
    constant_name: str | None = None


@dataclass(frozen=True, slots=True)
class Branch:
    """One branch of a conditional sequence: a condition and what to build when it holds."""

    if_expr: str | None
    gen: Gen


@dataclass(frozen=True, slots=True)
class ConstantField:
    """A named ``<data>`` beside ``<gen if>`` branches: a field whose text never changes."""

    name: str
    text: str


@dataclass(frozen=True, slots=True)
class SequenceSpec:
    """One declared column, in whichever of its several shapes."""

    name: str | None
    parent: str | None = None
    gen: Gen | None = None
    fields: list[Field] | None = None
    #: A body read as ONE ordered list: unnamed items concatenate into the
    #: sequence's own value, named ones are fields beside it.
    #:
    #: One list rather than two, because a sequence's gens draw in declaration
    #: order and that order is part of the cross-language contract. Splitting the
    #: body into "fields" and "parts" would make the draw order something to
    #: remember instead of something the shape guarantees.
    items: list[Item] | None = None
    branches: list[Branch] | None = None
    #: Named ``<data>`` beside the ``<gen if>`` branches: constant fields of a conditional
    #: sequence, read as ``Name.field``. The same text on every row, whichever branch fired or
    #: none, and no draw. Only alongside ``branches``.
    constants: list[ConstantField] | None = None
    compute: Any = None
    mix: Mix | None = None
    switch_spec: Switch | None = None
    distinct_groups: list[list[str]] | None = None
    uniq: bool = False
    #: ``<pool per="row">`` standing at this place among the sequences: built again for every
    #: row, after the columns above it and before the ones below — see ``engine/row_pool.py``.
    row_pool: RowPoolSpec | None = None

    @property
    def is_mix(self) -> bool:
        return self.mix is not None

    @property
    def is_switch(self) -> bool:
        return self.switch_spec is not None

    @property
    def is_computed(self) -> bool:
        return self.compute is not None

    @property
    def is_compound(self) -> bool:
        return self.fields is not None

    @property
    def is_composed(self) -> bool:
        return self.items is not None

    @property
    def is_conditional(self) -> bool:
        return self.branches is not None


@dataclass(frozen=True, slots=True)
class DataPart:
    """One ``<data>`` piece of a line.

    ``name`` is present when the piece is a COLUMN rather than decoration; text output ignores
    it, and a columnar format uses it. ``type`` is a declared column type, or nothing to let the
    generator feeding it decide.
    """

    text: str
    if_expr: str | None = None
    name: str | None = None
    type: str | None = None


@dataclass(frozen=True, slots=True)
class Line:
    """One ``<line>`` of output: its ``<data>`` children, in order.

    ``if_expr`` drops the line whole when false — and it is dropped before the delimiters are
    placed, so the line above it does not keep a separator pointing at nothing.
    """

    parts: list[DataPart]
    if_expr: str | None = None
    each: str | None = None


@dataclass(frozen=True, slots=True)
class Group:
    """``<group>``: several lines printed as one unit.

    With ``each`` the items print once per element of a list or record of a pool, with that element
    in scope for every one of them — a record of several lines, or a nested document: a department,
    its doctors, its closing bracket. Without it, ``if_expr`` keeps or drops all of them at once.
    ``items`` are lines and groups, in order.
    """

    items: list
    if_expr: str | None = None
    each: str | None = None


@dataclass(frozen=True, slots=True)
class Fixtures:
    """Text emitted around the repeating body.

    Each is a list of lines, empty when the config does not declare that block. The three scopes
    nest: the ``*_block`` pair wraps one record, the ``*_line`` pair wraps every line inside it,
    and the two delimiters go only BETWEEN records and between lines, never after the last one.
    That last distinction is the whole reason a JSON config can be written at all — it is what
    keeps a trailing comma off the final record.
    """

    before: list[Line] = field(default_factory=list)
    after: list[Line] = field(default_factory=list)
    before_block: list[Line] = field(default_factory=list)
    after_block: list[Line] = field(default_factory=list)
    delimiter_block: list[Line] = field(default_factory=list)
    before_line: list[Line] = field(default_factory=list)
    after_line: list[Line] = field(default_factory=list)
    delimiter_line: list[Line] = field(default_factory=list)


@dataclass(frozen=True, slots=True)
class PoolSpec:
    """A ``<pool>``: how many members, and how each one is built.

    A pool is a miniature ``<env>`` — its body holds the same ``<sequence>``, ``<mix>``,
    ``<switch>``, ``<uniq>`` and ``<distinct>``, and means the same thing by them. So it carries
    the fields an ``<env>`` does, and the engine builds it with the ordinary machinery, handed
    the member count where it usually gets the row count.
    """

    name: str
    count: int
    sequences: list[SequenceSpec] = field(default_factory=list)
    uniq_groups: list[list[str]] = field(default_factory=list)
    distinct_groups: list[list[str]] = field(default_factory=list)


@dataclass(frozen=True, slots=True)
class GroupLifetime:
    """How long a group pool's table lasts: ``per`` a value of ``column``, or until the next row
    where ``expr`` holds (``renew``). See ``engine/group_pool.py``."""

    kind: str
    column: str = ""
    expr: str = ""


@dataclass(frozen=True, slots=True)
class RowPoolSpec:
    """A ``<pool per="row">``: a pool body exactly as a run-wide pool's, and a per-row count.

    ``count`` is what ``sequence.row_pool_count.parse_row_pool_count`` made of ``count=``, and
    ``None`` when the validator refused it (TDC318): every row then has no members rather than
    a guessed number of them. ``lifetime`` is set when one table is shared by a group of rows
    (``per="Day"``, ``renew=``), and ``None`` for a table per row.
    """

    name: str
    count: Any
    sequences: list[SequenceSpec] = field(default_factory=list)
    uniq_groups: list[list[str]] = field(default_factory=list)
    distinct_groups: list[list[str]] = field(default_factory=list)
    lifetime: GroupLifetime | None = None


@dataclass(frozen=True, slots=True)
class AssertSpec:
    """One ``<assert that="…"/>`` or ``<assert each="…"/>`` as written.

    A statement the whole run must satisfy, like ``<uniq>`` and ``<distinct>``, which is why it
    sits in ``<env>`` rather than beside a column. Exactly one of the two conditions is filled:
    ``that`` is read ONCE over whole-run values, ``each`` on every row.
    """

    that: str
    says: str
    each: str = ""


@dataclass(frozen=True, slots=True)
class Config:
    """Everything a run needs, parsed out of the document."""

    count: int
    seed: str
    locale: str
    inject: str
    regex_max_length: int
    sequences: list[SequenceSpec]
    block: list[Line]
    fixtures: Fixtures
    mode: str | None = None
    engine: str | None = None
    env_uniq_groups: list[list[str]] = field(default_factory=list)
    env_distinct_groups: list[list[str]] = field(default_factory=list)
    pools: list[PoolSpec] = field(default_factory=list)
    asserts: list[AssertSpec] = field(default_factory=list)

    def override(
        self, count: int | None = None, seed: str | None = None, locale: str | None = None
    ) -> Config:
        """A copy with the runtime parameters replaced; ``None`` keeps what ``<env>`` declared.

        Code wins over the file. A test that pins a seed needs that value to hold even when the
        config it borrowed carries a seed of its own — otherwise the override would be advice
        rather than a setting.
        """
        from dataclasses import replace

        return replace(
            self,
            count=self.count if count is None else count,
            seed=self.seed if seed is None else seed,
            locale=self.locale if locale is None else locale,
        )

    def with_engine_selection(self, engine: str | None, mode: str | None) -> Config:
        """A copy that runs on what the caller asked for: ``engine``, ``mode`` or neither.

        The two replace each other rather than layering, because they answer the same question at
        different levels of detail: naming an engine says which one, naming a mode says what the
        run may cost. Keeping the file's ``engine="2"`` alongside a caller's ``mode="disk"`` would
        let the file win over the command line, because the router reads the engine first.

        ``mode="sequential"`` stays, whatever the caller asks. It is not a cost but the order the
        rows are computed in, and a config whose ``prev()`` lost it was told to add the attribute
        it carries. Beside another engine the router names the two that contradict.
        """
        from dataclasses import replace

        in_order = trim(self.mode or "") == "sequential"
        if engine is not None:
            return replace(self, engine=engine, mode=self.mode if in_order else None)
        if mode is None or in_order:
            return self
        return replace(self, engine=None, mode=mode)
