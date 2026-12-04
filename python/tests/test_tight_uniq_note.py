"""A ``<uniq>`` too tight for engine 3's repair runs in memory, and the run says so — once.

``check`` names engine 3 for such a config, because whether the bounded repair can place every row
is known only once the run has tried. When it cannot, an automatic run goes to the in-memory
engine, whose memory grows with the row count. That used to happen without a word. The sentence
goes to ``on_note``; the library never prints it, and the command line writes it to stderr (the
shared case in ``cli.json`` holds those bytes).
"""

from __future__ import annotations

import io
from pathlib import Path

import pytest

from tdcv2 import TDC
from tdcv2.engine import disk, parallel

NOW = 1776945600000

# The shared case's config: the switch makes every row's block its gender, and inside those blocks
# eight rows have nowhere left to go.
TIGHT = (
    '<tdc><env count="25" seed="blocks" local="en"><uniq>'
    '<sequence name="G"><gen type="text" value="M,F" percent="50,50"/></sequence>'
    '<switch name="F" on="G"><case is="M"><gen type="text" value="m1,m2,m3"/></case>'
    '<case is="F"><gen type="text" value="f1,f2,f3"/></case></switch>'
    '<sequence name="L"><gen type="text" value="a,b,c,d,e"/></sequence>'
    "</uniq></env><block><line>"
    '<data name="G">${{G}}</data><data>|</data><data name="F">${{F}}</data>'
    '<data>|</data><data name="L">${{L}}</data>'
    "</line></block></tdc>"
)

NOTE = (
    'uniq "G × F × L" is too tight to repair without holding the whole table '
    "(8 row(s) couldn't be placed), so engine 1 (in memory) runs it and its memory grows with "
    "the row count"
)


def _tdc(notes: list[str], **options) -> TDC:
    return TDC(config_string=TIGHT, now=NOW, on_note=notes.append, **options)


def _config_file(tmp_path: Path) -> Path:
    path = tmp_path / "tight.tdc"
    path.write_text(TIGHT, encoding="utf-8")
    return path


def test_an_automatic_run_says_it_once_however_often_it_is_read() -> None:
    notes: list[str] = []
    data = _tdc(notes)
    text = str(data)
    assert data.to_list()
    assert data.get_at(0)
    assert str(data) == text
    assert notes == [NOTE]


@pytest.mark.parametrize("target", ["out.csv", "out.parquet"])
def test_a_file_says_it_once(tmp_path: Path, target: str) -> None:
    notes: list[str] = []
    _tdc(notes).write_file(tmp_path / target)
    assert notes == [NOTE]


def test_a_stream_says_it_once_and_the_bytes_are_the_run() -> None:
    notes: list[str] = []
    out = io.StringIO()
    _tdc(notes).write_to(out)
    assert notes == [NOTE]
    assert out.getvalue() == str(TDC(config_string=TIGHT, now=NOW))


def test_a_split_run_falls_back_once_in_this_process(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    """The planning pass finds the tightness; no worker is started to find it again.

    A worker would build the whole table for itself, so the fallback is taken here, once, from the
    refusal the planning pass already holds — and the file is what one process writes.
    """
    monkeypatch.setattr(parallel, "MIN_ROWS_PER_WORKER", 1)

    def no_workers(*_args, **_kwargs) -> None:
        raise AssertionError("a run too tight for the repair must not be split")

    monkeypatch.setattr(parallel, "write_file", no_workers)
    config = _config_file(tmp_path)
    notes: list[str] = []
    data = TDC(config, now=NOW, on_note=notes.append)
    assert data._worker_count(3) == 3, "the split has to be on offer for this to test anything"

    data.write_file(tmp_path / "split.csv", workers=3)

    assert notes == [NOTE]
    assert (tmp_path / "split.csv").read_text(encoding="utf-8") == str(TDC(config, now=NOW))


def test_naming_engine_3_refuses_and_notes_nothing(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(parallel, "MIN_ROWS_PER_WORKER", 1)
    notes: list[str] = []
    with pytest.raises(RuntimeError, match="engine 3 was asked for by name"):
        str(_tdc(notes, engine=3))
    # The split run's planning pass refuses in the same words, not the streaming engine's.
    data = TDC(_config_file(tmp_path), now=NOW, engine=3, on_note=notes.append)
    with pytest.raises(RuntimeError, match="engine 3 was asked for by name"):
        data.write_file(tmp_path / "out.csv", workers=3)
    assert not (tmp_path / "out.csv").exists()
    assert notes == []


def test_past_the_in_memory_cap_it_refuses_and_notes_nothing(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(disk, "IN_MEMORY_FALLBACK_MAX_ROWS", 10)
    notes: list[str] = []
    with pytest.raises(RuntimeError, match="the in-memory engine cannot take over"):
        str(_tdc(notes))
    assert notes == []


def test_a_uniq_the_repair_can_place_notes_nothing() -> None:
    notes: list[str] = []
    roomy = TIGHT.replace('count="25"', 'count="10"')
    str(TDC(config_string=roomy, now=NOW, on_note=notes.append))
    assert notes == []


def test_the_library_never_prints_it(capsys: pytest.CaptureFixture[str]) -> None:
    str(TDC(config_string=TIGHT, now=NOW))
    captured = capsys.readouterr()
    assert captured.out == ""
    assert captured.err == ""
