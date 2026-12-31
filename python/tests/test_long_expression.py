"""An expression has no length limit: its terms stand side by side, one after another.

Each walk over them is a loop. A walk that called itself for every term ended the run in a
``RecursionError``, and a thousand of them were enough.
"""

from __future__ import annotations

import pytest

from tdcv2 import TDC

TERMS = 20_000
SHAPES = {
    "sum": ("X" + "+1-1" * (TERMS // 2), "1\n2\n3\n"),
    "alternatives": ("X==0||" * TERMS + "X==2", "false\ntrue\nfalse\n"),
    "ladder": ("is_empty(X)?0:" * TERMS + "X==2", "false\ntrue\nfalse\n"),
}


@pytest.mark.parametrize("shape", SHAPES)
def test_twenty_thousand_terms_are_worked_out(shape: str) -> None:
    expression, expected = SHAPES[shape]
    config = (
        '<tdc><env count="3" seed="s">'
        '<sequence name="X"><gen type="increment" value="1"/></sequence>'
        f'<sequence name="A"><gen type="formula" expr="{expression}"/></sequence>'
        "</env><block><line><data>${{A}}</data></line></block></tdc>"
    )
    assert TDC(config_string=config).to_string() == expected
