"""A pack body's ``_total`` and ``_last`` under a subset speak for the run.

A body that apportions a share is built over every population index its column reaches. Under a
subset — a ``parent=`` child, a switch case, a mix case, an ``if=`` branch — that span is neither
the run nor the subset, and the in-memory engine of the reference used to report it as
``_total`` (50 rows of a 6-row run) where the streaming engines, which build the body over the run,
reported 6. Every engine now prints the run's total, under every kind of subset.

The port of the reference's ``a body's _total and _last under a subset`` (data-pack generator
tests). It cannot be a shared case: it needs a pack of its own on disk.
"""

from __future__ import annotations

import re
from pathlib import Path

import pytest

from tdcv2 import TDC

_PACK = "\n".join(
    [
        "---",
        "address: common.demo.tick",
        "generator: tdc",
        "---",
        '<sequence name="s"><gen type="text" value="x,y" percent="50,50"/></sequence>',
        "<data>${{s}}${{_count}}/${{_total}}:${{_last}}</data>",
    ]
)

_G = '<sequence name="G"><gen type="text" value="a,b" percent="50,50"/></sequence>'
_TICK = '<gen type="template" value="common.demo.tick"/>'

SHAPES = {
    "a parent= child": f'{_G}<sequence name="T" parent="G.a">{_TICK}</sequence>',
    "a switch case": (
        f'{_G}<switch name="T" on="G"><case is="a">{_TICK}</case>'
        '<default><gen type="text" value="-"/></default></switch>'
    ),
    "a mix case": (
        f'{_G}<mix name="T" percent="30,70"><case>{_TICK}</case>'
        '<case><gen type="text" value="-"/></case></mix>'
    ),
    "an if= branch": (
        f'{_G}<sequence name="T"><gen if="G == \'a\'" type="template" '
        'value="common.demo.tick"/><gen type="text" value="-"/></sequence>'
    ),
    "the whole run": f'{_G}<sequence name="T">{_TICK}</sequence>',
}


@pytest.fixture(scope="module")
def root(tmp_path_factory: pytest.TempPathFactory) -> Path:
    folder = tmp_path_factory.mktemp("tdc-gen-builtins")
    (folder / "common" / "demo").mkdir(parents=True)
    (folder / "common" / "demo" / "tick.tdc").write_text(_PACK, encoding="utf-8")
    return folder


def _render(root: Path, body: str, mode: str) -> list[str]:
    config = (
        f'<tdc><env count="20" seed="d5" local="en" inject="${{{{%}}}}" {mode}>{body}</env>'
        "<block><line><data>${{T}}</data></line></block></tdc>"
    )
    text = TDC(config_string=config, data_paths=[root]).to_string()
    return [line for line in text.split("\n") if line]


@pytest.mark.parametrize("shape", list(SHAPES), ids=list(SHAPES))
def test_every_engine_prints_the_runs_total(root: Path, shape: str) -> None:
    body = SHAPES[shape]
    memory = _render(root, body, 'mode="memory"')
    assert _render(root, body, 'mode="stream"') == memory
    assert _render(root, body, 'engine="3"') == memory
    ticks = [v for v in memory if v != "-"]
    assert ticks
    for value in ticks:
        assert re.fullmatch(r"[xy]\d+/20:(true|false)", value), value
