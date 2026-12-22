"""Which rows each branch of a ``<switch>`` or an ``if=`` sequence takes, for the streaming engines.

A branch's rows are counted from the subject's deck when one plain list decides them, and from the
first row of the run when anything else does. The numbers are the same either way — see
``stream_domain.py`` — so this module only picks the cheaper road.
"""

from __future__ import annotations

from collections.abc import Callable, Mapping, Sequence
from dataclasses import replace

from ..model.config import Branch, Switch
from .if_branch_key import BranchValues, if_branch_values
from .stream_domain import Domain, ParentCapable, Partition, counted_partition
from .switch_branches import branch_bodies, branch_of


def switch_partition(
    sw: Switch,
    cell_at: Callable[[str, int], str],
    parents: Mapping[str, ParentCapable],
    count: int,
    whole_run: bool,
) -> Partition:
    """The rows of a top-level ``<switch>``, by branch. ``cell_at`` is a column's printed cell."""
    branch = branch_of(sw)
    parts = len(branch_bodies(sw))
    subject = parents.get(sw.on)
    if subject is not None and subject.plain:
        rows = subject.split(branch, parts)
        # Dealt whole-run when the column over them takes part in a uniq.
        return Partition(rows.part_at, lambda part: replace(rows.domain(part), whole_run=whole_run))
    on = sw.on
    return counted_partition(lambda i: branch(cell_at(on, i)), parts, count, whole_run)


def nested_switch_partition(
    sw: Switch, over: Domain, cell_at: Callable[[str, int], str], count: int
) -> Partition:
    """The rows of a ``<switch>`` written inside a ``<case>``: the case's own, split by its
    subject."""
    branch = branch_of(sw)
    has = over.has
    on = sw.on
    return counted_partition(
        lambda i: branch(cell_at(on, i)) if has(i) else -1,
        len(branch_bodies(sw)),
        count,
        over.whole_run,
    )


def conditional_partition(
    branches: Sequence[Branch],
    keep: Callable[[int], bool] | None,
    holds: Callable[[str, int], bool],
    is_column: Callable[[str], bool],
    parents: Mapping[str, ParentCapable],
    count: int,
    whole_run: bool,
) -> tuple[Callable[[int], int], Callable[[int], Domain]]:
    """The branch each row of an ``if=`` sequence takes, and the rows of each branch.

    ``holds`` asks a condition about a row; ``keep`` is the sequence's ``parent=``.
    """

    def winner_at(i: int) -> int:
        if keep is not None and not keep(i):
            return -1
        for k, branch in enumerate(branches):
            if branch.if_expr is None or holds(branch.if_expr, i):
                return k
        return -1

    counted = counted_partition(winner_at, len(branches), count, whole_run)

    def plain_values(name: str) -> Sequence[str] | None:
        subject = parents.get(name)
        return subject.values if subject is not None and subject.plain else None

    # The branches a plain list decides, from the first one on: one list for all of them, so one
    # reading of its deck numbers the rows of every one.
    decided: list[BranchValues] = []
    if keep is None:
        for k in range(len(branches)):
            taken = if_branch_values(branches, k, plain_values, is_column)
            if taken is None:
                break
            decided.append(taken)
    if not decided:
        return counted.part_at, counted.domain
    branch_of_value = {value: k for k, taken in enumerate(decided) for value in taken.values}
    dealt = parents[decided[0].on].split(lambda value: branch_of_value.get(value, -1), len(decided))

    def domain_of_branch(k: int) -> Domain:
        if k >= len(decided):
            return counted.domain(k)
        return replace(dealt.domain(k), whole_run=whole_run)

    # A list that decides every branch has answered every condition already. Inside a uniq the
    # conditions are asked about the finished cells, which the group may have moved.
    settled = len(decided) == len(branches) and not whole_run
    return (dealt if settled else counted).part_at, domain_of_branch
