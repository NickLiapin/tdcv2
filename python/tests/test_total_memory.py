"""How much RAM the machine has, and what a run does when nobody can say.

`os.sysconf` does not exist on Windows, so the answer there was zero, and zero was compared as if
it were an amount: every config was refused with TDC201, "exceeds this machine's RAM (0 B)".
"""

from __future__ import annotations

import importlib
from pathlib import Path

import pytest

from tdcv2.cli.main import main

# `tdcv2.tdc` the attribute is the quick API; the module of that name has to be asked for.
tdc_module = importlib.import_module("tdcv2.tdc")

CONFIG = (
    '<tdc><env count="3" seed="s"><sequence name="A"><gen type="text" value="x"/></sequence></env>'
    "<block><line><data>${{A}}</data></line></block></tdc>"
)


def test_this_machine_has_memory() -> None:
    assert tdc_module._total_memory() > 256 * 1024**2


def test_an_unknown_amount_refuses_nothing(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    monkeypatch.setattr(tdc_module, "_total_memory", lambda: 0)
    config = tmp_path / "a.tdc"
    config.write_text(CONFIG, encoding="utf-8")
    assert main([str(config)]) == 0
    printed = capsys.readouterr()
    assert (printed.out, printed.err) == ("x\nx\nx\n", "")
