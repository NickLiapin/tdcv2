"""What leaves the command line is UTF-8 whatever the system's own encoding is.

A Windows machine gives a redirected Python the encoding of its region, windows-1252 on most.
Nothing outside it could be printed: `tdcv2 people.tdc > people.csv` stopped at the first Cyrillic
letter, and `tdcv2 init` at the arrow in its own message. On a UTF-8 system none of that shows, so
each command runs in a process of its own with that encoding forced on it.
"""

from __future__ import annotations

import os
import subprocess
import sys
from pathlib import Path

import pytest

CONFIG = (
    '<tdc><env count="1" seed="s"><sequence name="A"><gen type="text" value="Жук"/></sequence>'
    "</env><block><line><data>${{A}} é 中</data></line></block></tdc>"
)


def run(folder: Path, *args: str) -> subprocess.CompletedProcess[bytes]:
    return subprocess.run(
        [sys.executable, "-c", "from tdcv2.cli.main import cli; cli()", *args],
        cwd=folder,
        env={**os.environ, "PYTHONIOENCODING": "cp1252", "PYTHONUTF8": "0"},
        capture_output=True,
        check=False,
    )


@pytest.fixture
def folder(tmp_path: Path) -> Path:
    (tmp_path / "a.tdc").write_text(CONFIG, encoding="utf-8")
    return tmp_path


def test_rows(folder: Path) -> None:
    result = run(folder, "a.tdc")
    assert (result.returncode, result.stdout) == (0, "Жук é 中\n".encode())


def test_init_says_where_the_packs_go(folder: Path) -> None:
    result = run(folder, "init", "--yes")
    assert result.returncode == 0
    assert "data packs → " in result.stdout.decode("utf-8")


def test_format_keeps_the_letters(folder: Path) -> None:
    result = run(folder, "format", "a.tdc")
    assert result.returncode == 0
    assert 'value="Жук"' in result.stdout.decode("utf-8")


def test_a_diagnostic_quotes_the_line(folder: Path) -> None:
    (folder / "bad.tdc").write_text(CONFIG.replace('"text"', '"нет"'), encoding="utf-8")
    result = run(folder, "check", "bad.tdc")
    assert result.returncode == 1
    assert "нет" in result.stderr.decode("utf-8")
