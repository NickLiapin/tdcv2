"""``fixtures/cross-language/http-batches.json``, run against a real local service.

The other four implementations run the same file; between them they hold the batch contract —
what each request carries, where each answer lands, and what a column reading an answer sees — to
one behaviour.
"""

from __future__ import annotations

import itertools
import json
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import pytest

from tdcv2 import engine
from tdcv2.packs import DataPacks
from tdcv2.parser import config_builder, facade
from tdcv2.validator.validate import validate

REPO = Path(__file__).resolve().parents[2]
FIXTURE = json.loads(
    (REPO / "fixtures" / "cross-language" / "http-batches.json").read_text(encoding="utf-8")
)
_PACKS = DataPacks.for_project(REPO)
_FRESH = itertools.count(1)


def _answer(service: str, served: int, offset: int, inputs: list[str], count: int):
    """What the fixture's service answers: (status, lines, echo the offset?)."""
    if service == "fail-second" and served > 1:
        return 500, [], True
    if service in ("upper", "upper-no-echo"):
        return 200, [f"H{line}" for line in inputs], service == "upper"
    if service in ("echo", "echo-nl", "echo-windows"):
        # A last line of nothing is a line break after the one before it.
        return 200, inputs if service == "echo" else [*inputs, ""], True
    if service == "row-repeat":
        return 200, [f"r{1 if offset + i == 3 else offset + i}" for i in range(count)], True
    if service == "fresh":
        # Never the same answer twice: a batch asked for again shows in the data.
        return 200, [f"a{next(_FRESH)}" for _ in range(count)], True
    if service == "fresh-long":
        return 200, [f"a{next(_FRESH)}" + "ю" * 300_000 for _ in range(count)], True
    if service == "row-no-echo":
        return 200, [f"r{i}" for i in range(count)], False
    # row, and fail-second's first answer
    return 200, [f"r{offset + i}" for i in range(count)], True


def _payload(service: str, lines: list[str]) -> bytes:
    if service == "echo-windows":
        return ("\ufeff" + "\r\n".join(lines)).encode("utf-8")
    if service == "not-utf8":
        return b"\n".join(b"\xc4\xc0" for _ in lines)
    return "\n".join(lines).encode("utf-8")


class _Service:
    def __init__(self, name: str) -> None:
        self.seen: list[dict] = []
        self.seeds: list[str] = []
        lock = threading.Lock()
        outer = self

        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):  # the name is BaseHTTPRequestHandler's, not a choice
                length = int(self.headers.get("Content-Length") or 0)
                body = self.rfile.read(length).decode("utf-8")
                count = int(self.headers.get("X-TDC-Count") or 0)
                offset = int(self.headers.get("X-TDC-Offset") or 0)
                total = self.headers.get("X-TDC-Total")
                declared = self.headers.get("X-TDC-Input")
                inputs = (
                    []
                    if declared is None or declared == "0"
                    else ([""] if body == "" else body.split("\n"))
                )
                with lock:
                    outer.seeds.append(self.headers.get("X-TDC-Seed") or "")
                    outer.seen.append(
                        {
                            "count": count,
                            "offset": offset,
                            "total": None if total is None else int(total),
                            "input": None if declared is None else int(declared),
                        }
                    )
                    served = len(outer.seen)
                status, lines, echo = _answer(name, served, offset, inputs, count)
                payload = _payload(name, lines)
                self.send_response(status)
                self.send_header("Content-Type", "text/plain")
                self.send_header("Content-Length", str(len(payload)))
                if echo:
                    self.send_header("X-TDC-Offset", str(offset))
                self.end_headers()
                self.wfile.write(payload)

            def log_message(self, *args):
                pass  # a quiet suite

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    @property
    def url(self) -> str:
        return f"http://127.0.0.1:{self.server.server_port}/gen"

    def close(self) -> None:
        self.server.shutdown()
        self.server.server_close()


def test_every_service_the_fixture_names_is_run_here():
    assert set(FIXTURE["services"]) == {
        "upper",
        "row",
        "row-no-echo",
        "upper-no-echo",
        "echo",
        "echo-nl",
        "echo-windows",
        "fail-second",
        "not-utf8",
        "row-repeat",
    }


# Every engine reads the same batches: the in-memory one a column at a time, the two streaming
# ones a row at a time. None is the router's choice.
_ENGINES = [None, "1", "2", "3"]


@pytest.mark.parametrize("engine_id", _ENGINES, ids=lambda e: f"engine-{e or 'auto'}")
@pytest.mark.parametrize("case", FIXTURE["cases"], ids=lambda c: c["name"])
def test_a_shared_http_case(case: dict, engine_id: str | None) -> None:
    service = _Service(case["service"])
    try:
        text = case["config"].replace("{{SRC}}", service.url)
        parsed = facade.parse(text)
        assert parsed.ok, [str(p) for p in parsed.problems]
        refusals = [d for d in validate(parsed.tree, packs=_PACKS) if d.severity.name == "ERROR"]
        assert not refusals, [d.signature() for d in refusals]
        config = config_builder.build(parsed.tree)
        if engine_id is not None:
            config = config.with_engine_selection(engine_id, None)
        if "error" in case:
            with pytest.raises(Exception) as caught:
                engine.render(config, _PACKS, 0, None)
            assert case["error"].replace("{{SRC}}", service.url) in str(caught.value)
        else:
            assert engine.render(config, _PACKS, 0, None) == case["output"]
        if "requests" in case:
            assert sorted(service.seen, key=lambda r: r["offset"]) == case["requests"]
        if "seeds" in case:
            assert sorted(service.seeds) == case["seeds"]
    finally:
        service.close()


def test_every_http_generator_is_found_wherever_it_sits() -> None:
    """The batch sizes a parallel split must fall on, from a switch case and a field alike."""
    from tdcv2.generators import http_column

    text = (
        '<tdc><env count="3" seed="s">'
        '<sequence name="K"><gen type="text" value="x,y"/></sequence>'
        '<switch name="S" on="K"><case is="x"><gen type="http" src="http://127.0.0.1:9/" '
        'batch="4"/></case><default><gen type="text" value="-"/></default></switch>'
        '<sequence name="F"><gen name="a" type="http" src="http://127.0.0.1:9/" batch="6"/>'
        '<gen name="b" type="text" value="z"/></sequence>'
        '<sequence name="P"><gen type="http" src="http://127.0.0.1:9/"/></sequence>'
        "</env><block><line><data>${{S}}</data></line></block></tdc>"
    )
    config = config_builder.build(facade.parse(text).tree)
    assert sorted(http_column.batches_in(config)) == [4, 6, 10_000]


def test_a_worker_reads_ahead_no_further_than_its_own_rows() -> None:
    """A shard writes a range; the batch after its last row belongs to the next shard."""
    from tdcv2 import TDC

    for start, stop, want in ((0, 20, [0, 10]), (20, 40, [20, 30])):
        service = _Service("row")
        try:
            text = (
                '<tdc><env count="40" seed="s">'
                f'<sequence name="Out"><gen type="http" src="{service.url}" batch="10"/></sequence>'
                "</env><block><line><data>${{Out}}</data></line></block></tdc>"
            )
            written: list[str] = []
            TDC(config_string=text, packs_dir=REPO / "data" / "packs")._run().write_rows(
                written.append, start, stop
            )
            assert "".join(written).split("\n")[0] == f"r{start}"
            # A request sent ahead travels on its own thread; give one the time to arrive,
            # since what is checked is that none does.
            time.sleep(0.5)
            assert sorted(r["offset"] for r in service.seen) == want
        finally:
            service.close()


def test_a_streamed_split_worker_asks_only_for_the_batches_in_its_own_blocks() -> None:
    """Under a streamed split a worker owns every other block, not one range.

    Worker 0 of 2, blocks of 20 rows: it writes rows 0-19 and 40-59. Reading ahead four batches
    from its first block must skip the block between, which is the other worker's, and may reach
    into its own next one; reading the block between would send those batches twice.
    """
    from tdcv2 import TDC

    service = _Service("row")
    try:
        text = (
            '<tdc><env count="60" seed="s"><sequence name="Out">'
            f'<gen type="http" src="{service.url}" batch="10" parallel="4"/></sequence>'
            "</env><block><line><data>${{Out}}</data></line></block></tdc>"
        )
        run = TDC(config_string=text, packs_dir=REPO / "data" / "packs")._run()
        run.http.own_blocks(20, 2, 0)

        first: list[str] = []
        run.write_rows(first.append, 0, 20)
        assert "".join(first).split() == [f"r{i}" for i in range(20)]
        # A request sent ahead travels on its own thread; give one the time to arrive, since
        # what is checked is that none does.
        time.sleep(0.5)
        assert sorted(r["offset"] for r in service.seen) == [0, 10, 40]

        second: list[str] = []
        run.write_rows(second.append, 40, 60)
        assert "".join(second).split() == [f"r{i}" for i in range(40, 60)]
        time.sleep(0.5)
        assert sorted(r["offset"] for r in service.seen) == [0, 10, 40, 50]
    finally:
        service.close()


@pytest.mark.parametrize("engine_id", [1, 2, 3])
def test_one_object_asks_the_service_once_whatever_is_read_from_it(tmp_path, engine_id) -> None:
    from tdcv2 import TDC

    service = _Service("fresh")
    try:
        # Ten batches a column: more than a column keeps in memory.
        http = f'type="http" src="{service.url}" batch="3"'
        config = tmp_path / "http.tdc"
        config.write_text(
            f'<tdc><env count="30" seed="s" engine="{engine_id}">'
            '<sequence name="N"><gen type="increment"/></sequence>'
            f'<sequence name="Id"><gen {http}/></sequence>'
            f'<sequence name="Hash"><gen {http} in="N" parallel="2"/></sequence>'
            f'<sequence name="Loud"><gen {http} case="upper" missing="0.4"/></sequence>'
            f'<sequence name="Pair"><gen name="a" type="text" value="x"/><gen name="b" {http}/>'
            "</sequence></env><block><line><data>${{Id}},${{Hash}},${{Loud}},${{Pair.b}}</data>"
            "</line></block></tdc>",
            encoding="utf-8",
        )
        tdc = TDC(config, packs_dir=REPO / "data" / "packs")

        def line(row) -> str:
            return ",".join(row.get(name) or "" for name in ("Id", "Hash", "Loud", "Pair.b"))

        text = str(tdc)
        lines = text.split("\n")[:-1]
        assert len(lines) == 30

        assert str(tdc) == text
        assert [line(row) for row in tdc.to_list()] == lines
        assert [line(row) for row in tdc] == lines
        assert line(tdc.get_at(17)) == lines[17]
        assert line(tdc.get_at(2)) == lines[2]
        assert tdc.to_columns()["Hash"] == [each.split(",")[1] for each in lines]
        out = tmp_path / "out.txt"
        tdc.write_file(out)
        assert out.read_text(encoding="utf-8") == text
        tdc.write_file(out, workers=2)
        assert out.read_text(encoding="utf-8") == text

        # Four columns of ten batches, each asked for once whatever was read.
        assert len(service.seen) == 40
    finally:
        service.close()


def test_answers_too_many_for_memory_are_kept_in_a_file() -> None:
    from tdcv2 import TDC

    service = _Service("fresh-long")
    try:
        # Six batches of 1.2 MB and more: the first ones stay in memory, the others go to disk.
        tdc = TDC(
            config_string='<tdc><env count="12" seed="s" mode="disk"><sequence name="Id">'
            f'<gen type="http" src="{service.url}" batch="2"/></sequence></env>'
            "<block><line><data>${{Id}}</data></line></block></tdc>",
            packs_dir=REPO / "data" / "packs",
        )
        text = str(tdc)
        # Compared as a truth value: a failure would print megabytes otherwise.
        assert (str(tdc) == text) is True
        assert ("".join(f"{row['Id']}\n" for row in tdc) == text) is True
        assert len(service.seen) == 6
    finally:
        service.close()
