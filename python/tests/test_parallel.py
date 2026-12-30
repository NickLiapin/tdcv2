"""Splitting a run across processes must not change a byte of it.

The whole feature rests on one claim — a row is a function of its own index — so the tests check
the claim rather than the speed: shards that cover the run exactly, pieces that concatenate into
what one process writes, and a fallback to one process wherever splitting would be unsafe.
"""

from __future__ import annotations

import importlib
import io
import json
import os
import shutil
import subprocess
import sys
from itertools import pairwise
from pathlib import Path

import pytest

from tdcv2 import TDC
from tdcv2.engine import parallel
from tdcv2.engine import stream as stream_engine
from tdcv2.engine.exact_uniq import UniqArrangement
from tdcv2.sequence.assertions import AssertionFailedError

NOW = 1776945600000
FIXTURES = Path(__file__).resolve().parents[2] / "fixtures" / "cross-language"
CLI_FIXTURE = FIXTURES / "cli.json"
BLOCK_PLAN_FIXTURE = FIXTURES / "block-plan.json"
SRC = Path(__file__).resolve().parents[1] / "src"

# Fixtures on every level, so a shard boundary has something to get wrong: an opening and closing
# line that belong to the run, and a delimiter that belongs between rows.
CONFIG = """<tdc>
  <env count="{count}" seed="bench" local="en" engine="2">
    <before><line><data>BEGIN</data></line></before>
    <after><line><data>END</data></line></after>
    <delimiter_block><line><data>--</data></line></delimiter_block>
    <sequence name="Id"><gen type="increment" value="1"/></sequence>
    <sequence name="Name"><gen type="template" value="person.male.firstName"/></sequence>
  </env>
  <block>
    <line><data>${{Id}},${{Name}}</data></line>
  </block>
</tdc>
"""


# An env-level <uniq> group: the shape whose arrangement has to travel from the parent to the
# shards. Tight enough that rows really do move — a group that never collides would prove nothing.
UNIQ_CONFIG = """<tdc>
  <env count="400" seed="pu" local="en">
    <uniq>
      <sequence name="A">
        <gen type="text" value="a,b,c,d,e,f,g,h,i,j,k,l,m,n,o,p,q,r,s,t"/>
      </sequence>
      <sequence name="B"><gen type="number" value="1..40"/></sequence>
    </uniq>
    <uniq>
      <sequence name="C">
        <gen type="text" value="a,b,c,d,e,f,g,h,i,j,k,l,m,n,o,p,q,r,s,t"/>
      </sequence>
      <sequence name="D">
        <gen type="text" value="A,B,C,D,E,F,G,H,I,J,K,L,M,N,O,P,Q,R,S,T,U,V,W,X,Y,Z,1,2,3,4"/>
      </sequence>
    </uniq>
  </env>
  <block>
    <line><data>${{A}}-${{B}}-${{C}}-${{D}}</data></line>
  </block>
</tdc>
"""


def write_config(directory: Path, count: int) -> Path:
    path = directory / "run.tdc"
    path.write_text(CONFIG.format(count=count), encoding="utf-8")
    return path


def spans(count: int, jobs: int, align: int = 1) -> list[tuple[int, int]]:
    """Every block of a split run in order, as the parent writes them."""
    plan = parallel.plan_blocks(count, jobs, align)
    return [parallel.block_span(plan, count, b) for b in range(plan.blocks)]


class TestPlanBlocks:
    @pytest.mark.parametrize(
        ("count", "jobs"), [(100, 4), (10, 3), (7, 7), (1_000_003, 12), (10_000_000, 8)]
    )
    def test_covers_every_row_once_in_order(self, count: int, jobs: int) -> None:
        cut = spans(count, jobs)
        assert cut[0][0] == 0
        assert cut[-1][1] == count
        for (_, previous_stop), (start, _) in pairwise(cut):
            assert start == previous_stop
        assert all(stop > start for start, stop in cut)

    def test_cuts_a_large_run_into_small_blocks(self) -> None:
        # The point of the split: the first block is written while the others are still being
        # made, and no worker's share has to be held anywhere whole.
        plan = parallel.plan_blocks(10_000_000, 8)
        assert plan.size == parallel.STREAM_BLOCK_ROWS
        assert plan.blocks == 10_000_000 // parallel.STREAM_BLOCK_ROWS

    def test_gives_every_worker_several_blocks_of_a_small_run_too(self) -> None:
        # A small run takes the same path, so a test of a few hundred rows reaches the seams a
        # run of millions has.
        assert parallel.plan_blocks(900, 4).blocks >= 4 * 4

    @pytest.mark.parametrize(
        ("count", "jobs", "align"), [(100, 3, 10), (95, 2, 10), (25, 8, 10), (5_000_000, 8, 4096)]
    )
    def test_puts_every_seam_on_a_batch_boundary_when_asked_to(
        self, count: int, jobs: int, align: int
    ) -> None:
        # So every http batch lies in one block, and no batch is fetched by two workers.
        assert parallel.plan_blocks(count, jobs, align).size % align == 0
        assert all(start % align == 0 for start, _ in spans(count, jobs, align))

    def test_no_rows_is_one_empty_block_so_the_header_and_footer_still_print(self) -> None:
        assert spans(0, 4) == [(0, 0)]

    def test_cuts_every_run_in_the_shared_fixture_as_the_other_implementations_do(self) -> None:
        vectors = json.loads(BLOCK_PLAN_FIXTURE.read_text(encoding="utf-8"))["vectors"]
        assert len(vectors) > 10
        for v in vectors:
            plan = parallel.plan_blocks(v["count"], v["jobs"], v["align"])
            assert (plan.size, plan.blocks) == (v["size"], v["blocks"]), v


class TestWriteRows:
    @pytest.mark.parametrize("splits", [[(0, 20)], [(0, 1), (1, 20)], [(0, 7), (7, 13), (13, 20)]])
    def test_pieces_join_into_the_whole(self, tmp_path: Path, splits) -> None:
        run = TDC(write_config(tmp_path, 20), now=NOW)._run()

        whole: list[str] = []
        run.write_to(whole.append)

        pieces: list[str] = []
        for start, stop in splits:
            run.write_rows(pieces.append, start, stop)

        assert "".join(pieces) == "".join(whole)

    def test_only_the_first_shard_opens_and_only_the_last_closes(self, tmp_path: Path) -> None:
        run = TDC(write_config(tmp_path, 20), now=NOW)._run()

        middle: list[str] = []
        run.write_rows(middle.append, 5, 10)
        text = "".join(middle)

        assert "BEGIN" not in text
        assert "END" not in text


class TestParallelWriteFile:
    def test_output_is_identical_to_one_process(self, tmp_path: Path) -> None:
        config = write_config(tmp_path, 500)
        single, split = tmp_path / "single.csv", tmp_path / "split.csv"

        TDC(config, now=NOW).write_file(single)
        # Called directly rather than through `workers=`: 500 rows is far below the size at which
        # the facade thinks processes are worth starting, and the bytes are the point here.
        parallel.write_file(config, split, {"now": NOW}, workers=4, count=500)

        assert split.read_bytes() == single.read_bytes()

    def test_a_uniq_group_splits_and_the_bytes_do_not_change(self, tmp_path: Path) -> None:
        """The arrangement is worked out once by the parent and OBEYED by every shard.

        Two directions, because only the pair says anything. With the right arrangement the split
        run must be byte-identical to the single one; with a deliberately wrong arrangement it
        must NOT be — a shard that quietly worked the answer out for itself would pass the first
        check and fail this one, and that is exactly the bug worth catching. Repeating the hunt in
        every process is correct and slow, which is the failure that hides.
        """
        config = tmp_path / "uniq.tdc"
        config.write_text(UNIQ_CONFIG, encoding="utf-8")
        single, split, wrong = (tmp_path / n for n in ("one.csv", "many.csv", "wrong.csv"))

        TDC(config, now=NOW).write_file(single)

        plan: dict = {}
        data = TDC(config, now=NOW)
        stream_engine.plan_uniq(
            data._config,
            data._packs,
            NOW,
            None,
            data.engine() == 3,
            None,
            plan.__setitem__,
        )
        assert plan["A × B"].drawn, "a repeated number is drawn again"
        assert plan["C × D"].moved, "values of two lists trade rows"

        parallel.write_file(config, split, {"now": NOW}, workers=4, count=400, uniq_plan=plan)
        assert split.read_bytes() == single.read_bytes()

        # The same run told something false: no row was drawn again, and the first one moved to a
        # tuple the honest analysis cannot have produced.
        forged = {**plan, "A × B": UniqArrangement({}, {0: ["zzz", "1"]})}
        parallel.write_file(config, wrong, {"now": NOW}, workers=4, count=400, uniq_plan=forged)
        assert wrong.read_bytes() != single.read_bytes(), (
            "the shards ignored the arrangement they were handed"
        )

    def test_a_worker_starting_inside_a_renew_group_finds_where_it_began(
        self, tmp_path: Path
    ) -> None:
        """A pool renewed by a condition is found by walking back to the row its group began on.

        One process walks forward and never walks back, so the shared case run on standard output
        cannot tell a missing walk-back from a working one. Here every shard is a process of its
        own — four, as in the shared case, then one per row — and each must find its group's
        first row to print the bytes the reference pinned.
        """
        cli = json.loads(CLI_FIXTURE.read_text(encoding="utf-8"))
        case = next(c for c in cli["cases"] if c["name"].startswith("a pool renewed by a"))
        config = tmp_path / "shelf.tdc"
        config.write_text(cli["configs"]["renewAcrossJobs"], encoding="utf-8")
        split = tmp_path / "split.txt"

        parallel.write_file(config, split, {"now": NOW}, workers=4, count=20)
        assert split.read_text(encoding="utf-8") == case["wrote"]["out.txt"]

        # A fresh run per row, as a worker has: rows 2-8, 10-18 and 20 all start mid-group.
        pieces: list[str] = []
        for row in range(20):
            TDC(config, now=NOW)._run().write_rows(pieces.append, row, row + 1)
        assert "".join(pieces) == case["wrote"]["out.txt"]


def _cli(args: list[str], temp: Path) -> subprocess.Popen:
    """The command line as its own process, with its temp directory pointed at ``temp``."""
    env = dict(os.environ)
    env["TMPDIR"] = str(temp)
    env["PYTHONPATH"] = str(SRC) + os.pathsep + env.get("PYTHONPATH", "")
    return subprocess.Popen(
        [sys.executable, "-m", "tdcv2.cli", *args],
        env=env,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )


def _children(pid: int) -> list[str]:
    """The processes ``pid`` has started and not yet reaped."""
    found = subprocess.run(
        ["pgrep", "-P", str(pid)], capture_output=True, text=True, check=False
    ).stdout
    return found.split()


class TestStreamedSplit:
    @pytest.mark.skipif(shutil.which("pgrep") is None, reason="needs pgrep to see the workers")
    def test_the_first_rows_arrive_while_the_temp_directory_is_still_empty(
        self, tmp_path: Path
    ) -> None:
        """A split run used to write every worker's share to a temp file and copy the files out
        at the end: the whole output on disk, and nothing on standard output at all, since a run
        that printed there was not split. Now the rows reach the pipe while the workers are still
        making them, and nothing reaches the disk."""
        # 200,000 rows: below 50,000 a worker each, --jobs 4 runs fewer processes than asked.
        config = write_config(tmp_path, 200_000)
        temp = tmp_path / "tmp"
        temp.mkdir()

        child = _cli([str(config), "--jobs", "4"], temp)
        assert child.stdout is not None and child.stderr is not None
        first = child.stdout.read(1)
        on_disk = sorted(os.listdir(temp))
        workers = _children(child.pid)
        rest = child.stdout.read()
        said = child.stderr.read().decode("utf-8")
        assert child.wait() == 0, said
        child.stdout.close()
        child.stderr.close()

        assert on_disk == []
        assert len(workers) >= 2, "the run was not split"
        assert said == ""
        single, _ = _cli([str(config), "--jobs", "1"], temp).communicate()
        assert first + rest == single
        assert single.count(b"\n") == 200_000 * 2 + 1  # rows, delimiters, BEGIN and END

    @pytest.mark.parametrize("workers", [2, 4, 7])
    def test_a_stream_gets_the_bytes_one_process_writes(
        self, tmp_path: Path, monkeypatch: pytest.MonkeyPatch, workers: int
    ) -> None:
        config = write_config(tmp_path, 500)
        one, many = io.StringIO(), io.StringIO()
        TDC(config, now=NOW).write_to(one)
        TDC(config, now=NOW).write_to(many, workers=workers)
        assert many.getvalue() == one.getvalue()

    def test_on_a_stream_the_rows_before_the_failing_one_are_written_first(
        self, tmp_path: Path, monkeypatch: pytest.MonkeyPatch
    ) -> None:
        """A single process has printed every whole row before the one that failed, and a reader
        on the pipe already has them; a split run prints the same rows and fails the same way.
        Row 20,000 is the last row of a block and 20,001 the first of the next, which fails as
        soon as its worker starts — the run still names 20,000."""
        config = tmp_path / "ids.tdc"
        config.write_text(
            ASSERT_CONFIG.format(
                count=40_000,
                claim="Id != 20000 && Id != 20001 && Id != 30001",
                says="three rows are refused",
            ),
            encoding="utf-8",
        )
        one = io.StringIO()
        with pytest.raises(AssertionFailedError) as single:
            TDC(config, now=NOW).write_to(one)
        assert one.getvalue() == "".join(f"{i}\n" for i in range(1, 20_000))

        for workers in (2, 4, 7):
            many = io.StringIO()
            with pytest.raises(AssertionFailedError) as split:
                TDC(config, now=NOW).write_to(many, workers=workers)
            assert str(split.value) == str(single.value)
            assert many.getvalue() == one.getvalue()


class TestWorkerCount:
    def test_none_means_one_process(self, tmp_path: Path) -> None:
        assert TDC(write_config(tmp_path, 10_000_000), now=NOW)._worker_count(None) == 1

    def test_auto_splits_a_long_streaming_run(self, tmp_path: Path) -> None:
        data = TDC(write_config(tmp_path, 10_000_000), now=NOW)
        assert data._worker_count("auto") == parallel.default_workers()

    def test_a_short_run_stays_on_one_process(self, tmp_path: Path) -> None:
        assert TDC(write_config(tmp_path, 100), now=NOW)._worker_count("auto") == 1

    def test_auto_splits_from_the_same_row_count_as_the_reference(self, tmp_path: Path) -> None:
        # The other four start splitting at 100,000 rows; one row fewer stays on one process.
        auto = parallel.default_workers()
        assert TDC(write_config(tmp_path, 99_999), now=NOW)._worker_count("auto") == 1
        assert TDC(write_config(tmp_path, 100_000), now=NOW)._worker_count("auto") == auto

    def test_a_number_the_user_typed_is_honoured_however_short_the_run(
        self, tmp_path: Path
    ) -> None:
        # As in the reference: the row-count floor is for the automatic choice only. A user who
        # writes --jobs 4 on 500 rows gets four processes, slow or not.
        assert TDC(write_config(tmp_path, 500), now=NOW)._worker_count(4) == 4

    def test_the_in_memory_engine_stays_on_one_process(self, tmp_path: Path) -> None:
        path = tmp_path / "mem.tdc"
        path.write_text(CONFIG.format(count=10_000_000).replace('engine="2"', 'engine="1"'))
        assert TDC(path, now=NOW)._worker_count("auto") == 1

    def test_a_config_given_as_a_string_stays_on_one_process(self) -> None:
        # There is no file for a worker to read, and re-parsing the string in each of them would
        # need the caller's base directory too.
        data = TDC(config_string=CONFIG.format(count=10_000_000), now=NOW)
        assert data._worker_count("auto") == 1

    def test_rejects_a_workers_value_that_is_neither(self, tmp_path: Path) -> None:
        with pytest.raises(ValueError, match="int"):
            TDC(write_config(tmp_path, 100), now=NOW)._worker_count("many")

    def test_a_per_row_assertion_no_longer_keeps_a_run_on_one_process(self, tmp_path: Path) -> None:
        # Until 0.5.3 any `each=` returned one here: the row a failure names is a statement about
        # the whole run, and workers raced to report theirs. The split run now reports the
        # earliest range's failure (below), so the claim no longer costs the cores.
        path = tmp_path / "each.tdc"
        path.write_text(
            ASSERT_CONFIG.format(count=10_000_000, claim="Id > 0", says="ids are positive"),
            encoding="utf-8",
        )
        assert TDC(path, now=NOW)._worker_count(4) > 1


# ── a split run that fails reports what one process reports ─────────────────────────────────

ASSERT_CONFIG = """<tdc>
  <env count="{count}" seed="cli" engine="2">
    <sequence name="Id"><gen type="increment" value="1"/></sequence>
    <assert each="{claim}" says="{says}"/>
  </env>
  <block><line><data>${{{{Id}}}}</data></line></block>
</tdc>
"""


class TestEarliestBlockFails:
    def test_names_the_earliest_blocks_row_every_time(self, tmp_path: Path) -> None:
        """The claim fails on row 20,000 — the LAST row of its block — and on the FIRST rows of
        two later blocks. Those fail as soon as their workers reach them, while the earlier block
        still has rows to go, so reporting whichever failure arrives first names 20,001 or
        30,001. Writing blocks in order names 20,000, the row one process names, on every run."""
        config = tmp_path / "ids.tdc"
        config.write_text(
            ASSERT_CONFIG.format(
                count=40_000,
                claim="Id != 20000 && Id != 20001 && Id != 30001",
                says="three rows are refused",
            ),
            encoding="utf-8",
        )
        with pytest.raises(AssertionFailedError) as single:
            TDC(config, now=NOW).write_file(tmp_path / "one.txt")
        assert "assert failed on row 20000: three rows are refused" in str(single.value)

        target = tmp_path / "out.txt"
        target.write_text("previous\n", encoding="utf-8")
        for _ in range(5):
            with pytest.raises(AssertionFailedError) as split:
                parallel.write_file(config, target, {"now": NOW}, workers=4, count=40_000)
            assert str(split.value) == str(single.value)
            # The file a failed run was going to replace keeps what it held.
            assert target.read_text(encoding="utf-8") == "previous\n"


# ── one worker, in this process ─────────────────────────────────────────────────────────────


def _serve(tmp_path: Path, claim: str, notices, offset: int = 1) -> tuple[int, list]:
    """Worker ``offset`` of three over 1,000 rows in blocks of 100, and the frames it sent."""
    from tdcv2.engine import _shard

    config = tmp_path / "ids.tdc"
    config.write_text(
        ASSERT_CONFIG.format(count=1000, claim=claim, says="a row is refused"), encoding="utf-8"
    )
    job = {"config_file": str(config), "options": {"now": NOW}}
    sent = io.BytesIO()
    code = _shard.serve(job, 1000, 100, 10, 3, offset, sent, notices)
    sent.seek(0)
    frames = []
    while (frame := parallel.read_frame(sent)) is not None:
        frames.append(frame)
    return code, frames


class TestWorker:
    def test_renders_its_own_blocks_and_nothing_else(self, tmp_path: Path) -> None:
        from tdcv2.engine._shard import Notices

        code, frames = _serve(tmp_path, "Id > 0", Notices())
        assert code == 0
        assert [f.block for f in frames] == [1, 4, 7]
        assert [f.rows for f in frames] == [100, 200, 300]
        assert all(f.error is None for f in frames)
        assert frames[0].text.decode() == "".join(f"{i}\n" for i in range(101, 201))

    def test_a_failing_row_sends_the_whole_rows_before_it_and_why(self, tmp_path: Path) -> None:
        from tdcv2.engine._shard import Notices

        code, frames = _serve(tmp_path, "Id != 450", Notices())
        assert code == 1
        assert [f.block for f in frames] == [1, 4]
        failed = frames[-1]
        assert failed.text.decode() == "".join(f"{i}\n" for i in range(401, 450))
        assert failed.error is not None and failed.error["assertion"] is True
        assert "assert failed on row 450: a row is refused" in failed.error["message"]

    def test_stops_before_a_block_past_the_earliest_failure(self, tmp_path: Path) -> None:
        """A block after the failing one can never reach the output, so it is never rendered —
        and one before it is, since it may fail earlier still."""
        from tdcv2.engine._shard import Notices

        code, frames = _serve(tmp_path, "Id > 0", Notices(earliest=5))
        assert code == 0
        assert [f.block for f in frames] == [1, 4]

    def test_stops_between_two_rows_once_told(self, tmp_path: Path) -> None:
        """Told partway through a block, the worker stops after the row it was on and sends
        nothing for that block: none of it can reach the output."""
        from tdcv2.engine._shard import NOTHING_FAILED, Notices

        class ToldLater(Notices):
            def __init__(self) -> None:
                self.looked = 0

            @property
            def earliest(self) -> int:
                self.looked += 1
                return NOTHING_FAILED if self.looked <= 150 else 0

        told = ToldLater()
        code, frames = _serve(tmp_path, "Id > 0", told)
        assert code == 0
        # One look before each block and one after each row: the first block is whole, the
        # second stops after its 49th row.
        assert [f.block for f in frames] == [1]
        assert told.looked == 151

    def test_tells_the_parent_when_the_run_cannot_be_built(self, tmp_path: Path) -> None:
        from tdcv2.engine import _shard

        sent = io.BytesIO()
        missing = {"config_file": str(tmp_path / "missing.tdc"), "options": {}}
        assert _shard.serve(missing, 10, 5, 2, 2, 1, sent, _shard.Notices()) == 1
        sent.seek(0)
        frame = parallel.read_frame(sent)
        assert frame is not None and frame.block == 1 and frame.text == b""
        assert frame.error is not None and "missing.tdc" in frame.error["message"]

    def test_a_worker_that_dies_is_reported_with_its_last_words(self, tmp_path: Path) -> None:
        # No such engine, so every worker refuses — the parent must say so rather than write a
        # short file and call it done.
        config = write_config(tmp_path, 100)
        with pytest.raises(parallel.ShardError):
            parallel.write_file(
                config, tmp_path / "out.csv", {"now": NOW, "engine": 9}, workers=2, count=100
            )
        assert not (tmp_path / "out.csv").exists()


# ── what the command line asks for when --jobs is not given ─────────────────────────────────


def _config(tmp_path: Path, body: str, count: int = 200_000) -> TDC:
    path = tmp_path / "c.tdc"
    path.write_text(
        f'<tdc><env count="{count}" seed="s">{body}</env>'
        "<block><line><data>${{A}}</data></line></block></tdc>\n",
        encoding="utf-8",
    )
    return TDC(path)


def test_the_command_line_splits_a_large_run_without_being_told(tmp_path: Path) -> None:
    """It used to run one process unless given --jobs, while the other four took the cores — so
    the slowest of the five a row at a time was the only one that never split a run by itself:
    49 s against 7.5 s on 500,000 rows of two regex columns."""
    from tdcv2.cli.args import Options
    from tdcv2.cli.main import _workers

    data = _config(tmp_path, '<sequence name="A"><gen type="regex" value="[a-z]{8}"/></sequence>')
    assert _workers(Options(output="o.csv"), data) == "auto"
    assert _workers(Options(output="o.csv", jobs=3), data) == 3


def test_a_config_that_calls_a_service_stays_one_process_unless_told(tmp_path: Path) -> None:
    from tdcv2.cli.args import Options
    from tdcv2.cli.main import _workers

    data = _config(
        tmp_path, '<sequence name="A"><gen type="http" src="http://127.0.0.1:9/"/></sequence>'
    )
    assert _workers(Options(output="o.csv"), data) == 1


def test_a_long_run_with_a_uniq_counter_splits_without_being_told(tmp_path: Path) -> None:
    counter = '<gen type="increment" value="1"/>'
    for body in (counter, f"<data>N-</data>{counter}"):
        data = _config(tmp_path, f'<sequence name="A" uniq="true">{body}</sequence>')
        assert data._worker_count("auto") == parallel.default_workers()


def test_a_long_run_with_uniq_answers_of_a_service_does_not(tmp_path: Path) -> None:
    data = _config(
        tmp_path,
        '<sequence name="A" uniq="true"><gen type="http" src="http://127.0.0.1:9/"/></sequence>',
    )
    assert data._worker_count("auto") == 1


def test_workers_are_cut_to_what_the_data_files_leave_room_for(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    """Every process parses the data files again. 4 MB of CSV is charged 200 MB a process; half
    of a 2 GB machine holds four of those, not eleven."""
    # By module path: the package's own `tdc` attribute is the quick API, not this module.
    tdc_module = importlib.import_module("tdcv2.tdc")

    (tmp_path / "big.csv").write_text("v\n" + "x" * (4 * 1024 * 1024) + "\n", encoding="utf-8")
    data = _config(tmp_path, '<sequence name="A"><gen type="file" src="big.csv"/></sequence>')
    monkeypatch.setattr(tdc_module, "_total_memory", lambda: 2 * 1024**3)
    assert data.fit_workers_to_memory(11) == 3
    monkeypatch.setattr(tdc_module, "_total_memory", lambda: 64 * 1024**3)
    assert data.fit_workers_to_memory(11) == 11


# ── the input column of an http batch is drawn once per row ─────────────────────────────────


def test_an_http_input_column_keeps_the_rows_its_batches_read_ahead() -> None:
    """A batch reads its in= column for batch= rows before the line gets there; the column used to
    draw each of those rows again when it did — 12 s against 7.5 s on 200,000 hashed rows."""
    from tdcv2.engine.stream import _remember_rows

    draws: dict[int, int] = {}

    def column(row: int) -> str:
        draws[row] = draws.get(row, 0) + 1
        return f"v{row}"

    kept = _remember_rows(column, 10 * 3)
    for batch in range(5):
        for row in range(batch * 10, batch * 10 + 10):
            kept(row)
        for row in range(batch * 10, batch * 10 + 10):
            assert kept(row) == f"v{row}"
    assert set(draws.values()) == {1}
    # A row never answers for another that shares its slot.
    small = _remember_rows(column, 4)
    assert small(101) == "v101" and small(105) == "v105" and small(101) == "v101"


def test_input_windows_finds_every_http_in_and_keeps_the_widest(tmp_path: Path) -> None:
    from tdcv2.generators import http_column

    path = tmp_path / "c.tdc"
    path.write_text(
        '<tdc><env count="3" seed="s">'
        '<sequence name="Pass"><gen type="regex" value="[a-z]{8}"/></sequence>'
        '<sequence name="Hash"><gen type="http" src="http://127.0.0.1:9/" in="Pass"/></sequence>'
        '<sequence name="Sig"><gen if="Pass == \'\'" type="http" src="http://127.0.0.1:9/" '
        'in="Pass" batch="500" parallel="4"/><gen type="text" value="x"/></sequence>'
        "</env><block><line><data>${{Pass}}</data></line></block></tdc>\n",
        encoding="utf-8",
    )
    config = TDC(path)._config
    # 10,000 × (1 + 2) against 500 × (4 + 2): the default batch wins.
    assert http_column.input_windows(config, 1_000_000) == {"Pass": 30_000}
    # A run shorter than that never holds more than its own rows.
    assert http_column.input_windows(config, 3) == {"Pass": 3}
