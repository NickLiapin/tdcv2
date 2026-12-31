"""Which columns can be empty on some row — asked of the config, before a row exists.

A typed column is required or nullable, and that is written in the file's header, so it cannot wait
for the first blank to turn up. A blank travels: it starts where a value goes missing, a
``parent=`` leaves a row out or a list holds an empty item, and passes through every column computed
from that one — a formula, a running total, a date measured from it, a branch of a ``<mix>``. Each
construct's rule below is the one its engine follows.

A column that only MAY be blank as far as the config can tell counts as one that can.
"""

from __future__ import annotations

from ..compute import can_be_blank as compute_blanks
from ..date.calendar import parse_column_offset
from ..expr import can_be_blank as expr_blanks
from ..format.interpolate import can_print_nothing
from ..format.transforms import gen_formatter
from ..generators import advanced_regex, imperfections, number, regex, repeat
from ..lib.text import trim
from ..model.config import Case, Gen, Mix, PoolSpec, RowPoolSpec, SequenceSpec, Switch
from ..sequence.list_items import spec_holds_list
from ..stats.dist_params import expression_params
from .column_source import (
    ColumnSource,
    SourceStep,
    flag_owner,
    resolve,
    spec_named,
    writes_flag,
)

Specs = list[SequenceSpec]


class BlankCells:
    def __init__(self, pools: list[PoolSpec], inject: str) -> None:
        self.pools = pools
        self._inject = inject
        #: What is being asked about now: a column that reads itself (``prev``) adds no blank of
        #: its own.
        self._asking: set[int] = set()

    def template(self, text: str, specs: Specs) -> bool:
        """Can a ``<data>`` text print nothing at all on some row?"""
        return can_print_nothing(text, self._inject, lambda name: self.column(name, specs))

    def column(self, name: str, specs: Specs) -> bool:
        """Can ``${{name}}`` be empty on some row?"""
        source = resolve(name, specs, self.pools)
        if source is None:
            return False
        return any(self._without_record(step) for step in source.via) or self.value(source)

    def value(self, source: ColumnSource) -> bool:
        """The same with the way there taken as open: can ONE element of a pool's list be?"""
        if source.made is not None:
            return False
        spec = source.spec
        if spec is not None:
            return self._sequence(spec, source.specs)
        owner = flag_owner(source.name, source.specs)
        return owner is not None and _flag(source.name, owner)

    def element(self, source: ColumnSource) -> bool:
        """Can one element of the list a ``repeat=`` makes be empty?"""
        spec = source.spec
        return spec is not None and spec.gen is not None and self._drawn(spec.gen, source.specs)

    def _without_record(self, step: SourceStep) -> bool:
        """Can this row have no record here: outside ``parent=``, or a pool with no members?"""
        if step.spec.parent is not None:
            return True
        return step.pool is not None and self._no_members(step.pool, step.specs)

    def _no_members(self, pool: RowPoolSpec, specs: Specs) -> bool:
        # `per="Day"` on a row whose Day is blank is no group at all.
        lifetime = pool.lifetime
        if lifetime is not None and lifetime.kind == "per" and self.column(lifetime.column, specs):
            return True
        count = pool.count
        if count is None:
            return True
        if count.kind == "fixed":
            return count.n < 1
        if count.kind == "range":
            return count.lo < 1
        return self.column(count.column, specs) or not _at_least_one(count.column, specs)

    def _sequence(self, spec: SequenceSpec, specs: Specs) -> bool:
        key = id(spec if spec.gen is None else spec.gen)
        if key in self._asking:
            return False
        self._asking.add(key)
        blank = spec.parent is not None or self._body(spec, specs)
        self._asking.discard(key)
        return blank

    def _body(self, spec: SequenceSpec, specs: Specs) -> bool:
        if spec.gen is not None:
            return self._gen(spec.gen, specs)
        if spec.branches is not None:
            return all(branch.if_expr is not None for branch in spec.branches) or any(
                self._gen(branch.gen, specs) for branch in spec.branches
            )
        if spec.mix is not None:
            return self._mix(spec.mix, specs)
        if spec.switch_spec is not None:
            return self._switch(spec.switch_spec, specs)
        if spec.compute is not None:
            return compute_blanks.can_be_blank(spec.compute, lambda name: self.column(name, specs))
        # Parts written one after another are empty only when every one of them is.
        return spec.items is not None and all(
            item.field is not None
            or item.constant_name is not None
            or (self._gen(item.gen, specs) if item.gen is not None else item.text == "")
            for item in spec.items
        )

    def _mix(self, mix: Mix, specs: Specs) -> bool:
        return any(self._case(case, specs) for case in mix.cases)

    def _case(self, case: Case, specs: Specs) -> bool:
        for part in case.parts:
            if part.gen is not None:
                blank = self._gen(part.gen, specs)
            elif part.mix is not None:
                blank = self._mix(part.mix, specs)
            elif part.switch is not None:
                blank = self._switch(part.switch, specs)
            else:
                blank = self.template(part.text or "", specs)
            if not blank:
                return False
        return True

    def _switch(self, switch: Switch, specs: Specs) -> bool:
        if switch.fallback is not None:
            unmatched = self._case(switch.fallback, specs)
        else:
            unmatched = not _answers_everything(switch, specs) or self.column(switch.on, specs)
        return unmatched or any(self._case(entry.value, specs) for entry in switch.entries)

    def _gen(self, gen: Gen, specs: Specs) -> bool:
        spec = repeat.parse(gen.attrs)
        return (spec is not None and spec.min == 0) or self._drawn(gen, specs)

    def _drawn(self, gen: Gen, specs: Specs) -> bool:
        """One value of a generator, after ``missing=``, ``mask=`` and ``case=`` had their say."""
        missing = imperfections.parse_missing(gen.attrs)
        if missing is not None and missing.probability > 0 and missing.token == "":
            return True
        # The shortest value there is, one character: does the mask leave anything of it?
        formatted = gen_formatter(gen.attrs.get("mask"), gen.attrs.get("case"))
        if formatted is not None and formatted("x") == "":
            return True
        return self._generated(gen, specs)

    def _generated(self, gen: Gen, specs: Specs) -> bool:
        attrs = gen.attrs
        columns = expr_blanks.Columns(
            lambda name: self.column(name, specs), lambda name: self._holds_list(name, specs)
        )

        def reads(name: str | None) -> bool:
            return self.column(trim(name or ""), specs)

        kind = gen.type
        if kind == "text":
            return any(not trim(item) for item in attrs.get("value", "").split(","))
        if kind == "regex":
            return regex.can_be_empty(attrs.get("value", ""))
        if kind == "advanced_regex":
            return advanced_regex.can_be_empty(attrs.get("value", ""))
        if kind == "formula":
            return expr_blanks.can_be_blank(attrs.get("expr", ""), columns)
        if kind == "number":
            # A distribution whose parameter reads an empty cell has nothing to draw from.
            return bool(trim(attrs.get("distribution", ""))) and any(
                expr_blanks.reads_blank(attrs[name], columns) for name in expression_params(attrs)
            )
        if kind == "running":
            return reads(attrs.get("of"))
        if kind == "stat":
            # A statistic of no values at all is no value; a count of them is 0.
            return trim(attrs.get("op", "")) != "count" and reads(attrs.get("of"))
        if kind == "date":
            plus = parse_column_offset(attrs.get("plus"))
            return reads(attrs.get("of")) or (plus is not None and reads(plus.column))
        if kind == "file":
            # `row=` reads whatever the CSV line has there; a plain read refuses a blank cell.
            return bool(trim(attrs.get("row", "")))
        # For http, the service decides what a line holds.
        return kind == "http"

    def _holds_list(self, name: str, specs: Specs) -> bool:
        source = resolve(name, specs, self.pools)
        if source is None:
            return False
        return source.list or (source.spec is not None and spec_holds_list(source.spec))


def _at_least_one(name: str, specs: Specs) -> bool:
    """Is the column a count that is never 0 — a ``number`` whose every value is above it?"""
    spec = spec_named(name, specs)
    gen = None if spec is None else spec.gen
    if gen is None or gen.type != "number" or gen.attrs.get("distribution") is not None:
        return False
    return number.every_value_above(gen.attrs, 0)


def _answers_everything(switch: Switch, specs: Specs) -> bool:
    """Has a ``<switch>`` with no ``<default>`` an entry for every value its subject takes?

    Known for a plain list; any other subject may hold a value nobody wrote down.
    """
    subject = spec_named(switch.on, specs)
    gen = None if subject is None else subject.gen
    if gen is None or gen.type != "text":
        return False
    if gen_formatter(gen.attrs.get("mask"), gen.attrs.get("case")) is not None:
        return False
    keys = {key for entry in switch.entries for key in entry.keys}
    return all(trim(item) in keys for item in gen.attrs.get("value", "").split(","))


def _flag(name: str, owner: SequenceSpec) -> bool:
    """A flag is written for every row its column has, one whose value went missing included."""
    if owner.parent is not None:
        return True
    gens = [owner.gen]
    if owner.branches is not None:
        if all(branch.if_expr is not None for branch in owner.branches):
            return True
        gens = [branch.gen for branch in owner.branches]
    # `repeat="0..2"` may make no element at all, and then there is nothing to label.
    spans = [repeat.parse(gen.attrs) for gen in gens if gen is not None and writes_flag(gen, name)]
    return any(span is not None and span.min == 0 for span in spans)
