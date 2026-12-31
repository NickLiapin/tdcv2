"""``a + b + c`` and ``x ? 1 : y ? 2 : 3`` as lists of what is written, not as trees to climb down.

Both are flat to the eye and deep in the tree: the parser hangs every term under the next one, and
every ``? :`` under the one before. A walk that calls itself for each of them takes a stack frame
per term, and a sum of a thousand ends the run. So a walk goes along the chain in a loop and calls
itself only for what is really inside: a bracket, an argument, the middle of ``? :`` — and the
ceiling in ``parse`` limits how deep those go.
"""

from __future__ import annotations

from collections.abc import Iterator

from .parse import Array, Binary, Call, Computed, Conditional, Node, Unary


def chain_of(last: Binary) -> tuple[Node, list[Binary]]:
    """``a + b - c``: the first term, and the operators in the order they are worked out —
    ``a + b``, then ``… - c``. The right side of each is the term it brings in."""
    operators = [last]
    first = last.left
    while isinstance(first, Binary):
        operators.append(first)
        first = first.left
    operators.reverse()
    return first, operators


def arms_of(node: Conditional) -> tuple[list[Conditional], Node]:
    """``x ? 1 : y ? 2 : 3``: every ``? :`` in the order it is written, and what the last one
    answers otherwise."""
    arms = [node]
    otherwise = node.alternate
    while isinstance(otherwise, Conditional):
        arms.append(otherwise)
        otherwise = otherwise.alternate
    return arms, otherwise


def each_node(root: Node) -> Iterator[Node]:
    """Every node of an expression, in the order it is written."""
    left = [root]
    while left:
        node = left.pop()
        yield node
        left.extend(reversed(_parts_of(node)))


def _parts_of(node: Node) -> tuple[Node, ...]:
    if isinstance(node, Unary):
        return (node.operand,)
    if isinstance(node, Binary):
        return (node.left, node.right)
    if isinstance(node, Conditional):
        return (node.test, node.consequent, node.alternate)
    if isinstance(node, Call):
        return node.args
    if isinstance(node, Array):
        return node.items
    return (node.obj,) if isinstance(node, Computed) else ()
