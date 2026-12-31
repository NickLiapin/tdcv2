"""One ``TDC`` read by several threads hands every one of them the rows a single thread gets.

A streaming column keeps the last row it worked out, because the same row is asked about several
times in a row. Two threads on two rows used to see each other's: a wrong value, and no error.
"""

from __future__ import annotations

import copy
import pickle
import random
import sys
import threading
from collections.abc import Callable, Iterator

import pytest

from tdcv2 import TDC, tdc

ROWS = 300

# Counted by a condition no single deck decides, an element's own spike, a pool built for the row,
# two members kept apart: each keeps a row of its own between two questions about it.
CONFIG = """<tdc>
  <env seed="threads">
    <sequence name="N"><gen type="number" value="1..5"/></sequence>
    <sequence name="V" parent="N.3"><gen type="text" value="a,b,c" percent="50,30,20"/></sequence>
    <sequence name="T">
      <gen type="text" value="10,20,30" repeat="1..3" anomaly="0.4" anomaly_factor="10"
           anomaly_flag="Spike"/>
    </sequence>
    <pool name="Lines" per="row" count="1..3">
      <sequence name="Sum"><gen type="number" value="1..900"/></sequence>
    </pool>
    <sequence name="Total"><gen type="formula" expr="sum(Lines.Sum)"/></sequence>
    <distinct>
      <sequence name="A"><gen type="number" value="1..4"/></sequence>
      <sequence name="B"><gen type="number" value="1..4"/></sequence>
    </distinct>
  </env>
  <block>
    <line><data>${{N}} ${{V}} ${{T}} ${{Spike}} ${{Total}} ${{A}} ${{B}}</data></line>
  </block>
</tdc>"""


def _made(engine: int = 2) -> TDC:
    return TDC(config_string=CONFIG, count=ROWS, engine=engine)


def _text(run: TDC, _seed: int) -> object:
    return run.to_string()


def _rows(run: TDC, _seed: int) -> object:
    return [row.to_dict() for row in run]


def _any_row(run: TDC, seed: int) -> object:
    pick = random.Random(seed)
    return [run.get_at(i).to_dict() for i in (pick.randrange(ROWS) for _ in range(ROWS))]


@pytest.fixture
def impatient() -> Iterator[None]:
    """Threads that take turns as often as the interpreter lets them."""
    before = sys.getswitchinterval()
    sys.setswitchinterval(1e-6)
    yield
    sys.setswitchinterval(before)


@pytest.mark.usefixtures("impatient")
@pytest.mark.parametrize("engine", [2, 3])
@pytest.mark.parametrize("read", [_text, _rows, _any_row])
def test_every_thread_reads_the_rows_one_thread_reads(
    read: Callable[[TDC, int], object], engine: int
) -> None:
    wanted = [read(_made(engine), k) for k in range(6)]
    shared = _made(engine)
    got: list[object] = [None] * 6

    def work(k: int) -> None:
        got[k] = read(shared, k)

    threads = [threading.Thread(target=work, args=(k,)) for k in range(6)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    assert [k for k in range(6) if got[k] != wanted[k]] == []


@pytest.mark.usefixtures("impatient")
def test_several_threads_build_the_run_once() -> None:
    shared = _made()
    built: list[object] = []
    threads = [threading.Thread(target=lambda: built.append(shared.rows())) for _ in range(6)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    assert len({id(run) for run in built}) == 1


@pytest.mark.usefixtures("impatient")
def test_threads_that_share_a_quick_stream_get_every_value_once() -> None:
    quick = tdc.seed("threads")
    got: list[list[str]] = [[] for _ in range(4)]

    def work(k: int) -> None:
        got[k] = [quick.gen.increment("1") for _ in range(500)]

    threads = [threading.Thread(target=work, args=(k,)) for k in range(4)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    assert sorted(int(value) for values in got for value in values) == list(range(1, 2001))


def test_a_reader_may_stop_between_two_rows() -> None:
    """The lock is held for a row, never between two: a thread that reads the output of a run and
    asks the same run for a row would otherwise wait for itself."""
    run = _made()
    text = run.rows().records()
    next(text)
    seen: list[object] = []
    other = threading.Thread(target=lambda: seen.append(run.get_at(5).to_dict()), daemon=True)
    other.start()
    other.join(10)
    assert seen == [_made().get_at(5).to_dict()]


def test_a_run_is_copied_and_pickled_as_before() -> None:
    wanted = _made().to_string()
    assert pickle.loads(pickle.dumps(_made())).to_string() == wanted
    used = _made()
    used.to_string()
    assert copy.copy(used).to_string() == wanted
    assert copy.deepcopy(used).to_string() == wanted
