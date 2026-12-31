"""A run's temporary files: where they go, and that they go away again.

A hunt for repeated records writes its piles on disk. They used to go beside the config, so a
config in a folder that cannot be written to stopped the run, and a run that failed or was stopped
left them there.
"""

from __future__ import annotations

import os
import signal
import subprocess
import sys
import tempfile
import time
from collections.abc import Callable, Iterator
from pathlib import Path

import pytest

from tdcv2.engine.exact_uniq import repair
from tdcv2.engine.external_sort import sort

PAIRS = """<tdc><env count="1000000" seed="b" local="en" mode="disk"><uniq>
  <sequence name="A"><gen type="number" value="1..60000"/></sequence>
  <sequence name="B"><gen type="number" value="1..60000"/></sequence>
</uniq></env><block><line><data>${{A}},${{B}}</data></line></block></tdc>"""


@pytest.fixture
def temp(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> Path:
    """The system's folder for temporary files, for the length of a test."""
    folder = tmp_path / "temp"
    folder.mkdir()
    monkeypatch.setattr(tempfile, "tempdir", str(folder))
    return folder


def test_a_hunt_that_fails_on_a_row_removes_its_piles(temp: Path) -> None:
    def broken(row: int) -> str:
        if row == 700:
            assert len(list(temp.iterdir())) == 1
            raise ValueError("row 700 has no value")
        return str(row)

    with pytest.raises(ValueError, match="row 700 has no value"):
        repair(["A"], [broken], 1000, '"g"', fingerprint_buckets=4)
    assert list(temp.iterdir()) == []


def test_a_sort_whose_records_stop_with_an_error_removes_its_runs(temp: Path) -> None:
    def records() -> Iterator[str]:
        for i in range(10):
            yield str(i)
        assert len(list(temp.iterdir())) == 1
        raise ValueError("no more")

    with pytest.raises(ValueError, match="no more"):
        list(sort(records(), chunk_size=3))
    assert list(temp.iterdir()) == []


def test_a_temporary_folder_that_cannot_be_written_to_is_named(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    absent = tmp_path / "absent"
    monkeypatch.setattr(tempfile, "tempdir", str(absent))
    with pytest.raises(OSError) as refused:
        repair(["A"], [str], 1000, '"g"', fingerprint_buckets=4)
    assert str(refused.value).startswith(f'cannot write temporary files to "{absent}" — set ')


@pytest.mark.skipif(os.name != "posix", reason="a stop by signal")
@pytest.mark.parametrize("stop", ["SIGINT", "SIGTERM", "SIGHUP"])
def test_a_stopped_run_leaves_nothing(tmp_path: Path, stop: str) -> None:
    if signal.getsignal(getattr(signal, stop)) == signal.SIG_IGN:
        pytest.skip("started in the background: the signal is ignored here, and in every child")
    temp, configs = tmp_path / "temp", tmp_path / "configs"
    temp.mkdir()
    configs.mkdir()
    config = configs / "pairs.tdc"
    config.write_text(PAIRS)
    configs.chmod(0o555)
    out = tmp_path / "out.csv"
    run = subprocess.Popen(
        [
            sys.executable,
            "-c",
            "from tdcv2.cli.main import cli; cli()",
            str(config),
            "-o",
            str(out),
        ],
        env={**os.environ, "TMPDIR": str(temp), "PYTHONPATH": os.pathsep.join(sys.path)},
        stderr=subprocess.PIPE,
    )
    try:
        _until(lambda: any(p.name.startswith("tdc-fp-") for p in temp.iterdir()))
        assert (tmp_path / "out.csv.partial").exists() or not out.exists()
        run.send_signal(getattr(signal, stop))
        _, said = run.communicate(timeout=30)
        assert run.returncode == -getattr(signal, stop)
        assert said == b""
        assert list(temp.iterdir()) == []
        assert sorted(p.name for p in tmp_path.iterdir()) == ["configs", "temp"]
        assert [p.name for p in configs.iterdir()] == ["pairs.tdc"]
    finally:
        run.kill()
        configs.chmod(0o755)


@pytest.mark.skipif(os.name != "posix", reason="a stop by signal")
@pytest.mark.parametrize("made", ["the folder", "the partial file"])
def test_a_stop_right_after_a_file_is_made_removes_it(tmp_path: Path, made: str) -> None:
    """The signal comes before the file can be written down as one to remove."""
    script = """
import signal, sys, tempfile
from pathlib import Path
from tdcv2.output.atomic import open_atomically
from tdcv2.scratch import Folder, removed_when_stopped

def then_stopped(make):
    def wrapped(*args, **kwargs):
        made = make(*args, **kwargs)
        signal.raise_signal(signal.SIGTERM)
        return made
    return wrapped

with removed_when_stopped():
    if sys.argv[1] == "the folder":
        tempfile.mkdtemp = then_stopped(tempfile.mkdtemp)
        Folder("tdc-fp-").path()
    else:
        Path.open = then_stopped(Path.open)
        with open_atomically(sys.argv[2], "w"):
            pass
print("not stopped")
"""
    run = subprocess.run(
        [sys.executable, "-c", script, made, str(tmp_path / "out.csv")],
        env={**os.environ, "TMPDIR": str(tmp_path), "PYTHONPATH": os.pathsep.join(sys.path)},
        capture_output=True,
        timeout=60,
    )
    assert (run.returncode, run.stdout) == (-signal.SIGTERM, b"")
    assert list(tmp_path.iterdir()) == []


def _until(holds: Callable[[], bool]) -> None:
    end = time.monotonic() + 60
    while not holds():
        assert time.monotonic() < end, "waited a minute for it"
        time.sleep(0.01)
