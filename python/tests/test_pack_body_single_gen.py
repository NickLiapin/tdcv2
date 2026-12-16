"""A pack whose whole body is one share-declaring ``<gen>`` prints its values under any inject=.

Such a body has no sequence of its own, so every engine builds it as one unnamed part of a
sequence named ``value`` and reads it back through the output ``${{value}}``. That output is
written in the default markers, so it has to be read with them: read with the config's own
``inject=``, the streaming engines found no marker in it and printed the literal ``${{value}}``
on every row while the in-memory engine printed the values.

It cannot be a shared case: it needs a pack of its own on disk.
"""

from __future__ import annotations

from collections import Counter
from pathlib import Path

import pytest

from tdcv2 import TDC

_PACK = "\n".join(
    [
        "---",
        "address: common.demo.single",
        "generator: tdc",
        "---",
        '<gen type="text" value="AAA,BBB" percent="70,30"/>',
    ]
)


@pytest.fixture(scope="module")
def root(tmp_path_factory: pytest.TempPathFactory) -> Path:
    folder = tmp_path_factory.mktemp("tdc-single-gen-body")
    (folder / "common" / "demo").mkdir(parents=True)
    (folder / "common" / "demo" / "single.tdc").write_text(_PACK, encoding="utf-8")
    return folder


def _render(root: Path, engine: str) -> list[str]:
    config = (
        f'<tdc><env count="100" seed="single" local="en" inject="{{{{%}}}}" {engine}>'
        '<sequence name="V"><gen type="template" value="common.demo.single"/></sequence>'
        "</env><block><line><data>{{V}}</data></line></block></tdc>"
    )
    text = TDC(config_string=config, data_paths=[root]).to_string()
    return [line for line in text.split("\n") if line]


def test_every_engine_prints_the_values_under_its_own_inject(root: Path) -> None:
    memory = _render(root, 'mode="memory"')
    assert Counter(memory) == {"AAA": 70, "BBB": 30}
    assert _render(root, 'mode="stream"') == memory
    assert _render(root, 'engine="3"') == memory
