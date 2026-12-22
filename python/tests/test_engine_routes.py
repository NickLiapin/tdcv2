"""The engine the router names is the engine that builds the config.

A streaming engine that meets a shape it cannot build hands the run to the in-memory one, so on
one process nobody sees that the router was wrong: ``check`` prints an engine that never ran, and
the memory grows with the row count. A run split into parts has no such way out, because its
workers are given the engine by name.

So the way out is watched here, and it must never be taken: not by any shared case, and not by a
generator the streaming engines cannot build, wherever in a sequence it is written.
"""

from __future__ import annotations

from collections.abc import Iterator
from pathlib import Path

import pytest
from test_cases import ALL, CASES, now_millis, packs_beside

from tdcv2 import engine
from tdcv2.engine import memory, router, stream
from tdcv2.model import Config
from tdcv2.parser import config_builder, facade


def config_of(source: str) -> Config:
    return config_builder.build(facade.parse(source).tree)


FILES = sorted({name.partition("/")[0] for name, _ in ALL})


@pytest.fixture
def refusals(monkeypatch: pytest.MonkeyPatch) -> Iterator[list[str]]:
    """Every refusal of the streaming builder, whoever catches it.

    A uniq too tight for the disk repair is not one: only the values can tell, so no router could
    have known.
    """
    seen: list[str] = []
    real = stream.StreamEngine.__init__

    def watched(self, *args, **kwargs) -> None:
        try:
            real(self, *args, **kwargs)
        except stream.UnsupportedError as error:
            seen.append(str(error))
            raise

    monkeypatch.setattr(stream.StreamEngine, "__init__", watched)
    yield seen


@pytest.mark.parametrize("file", FILES)
def test_no_shared_case_is_handed_to_another_engine_than_the_one_named(
    file: str, refusals: list[str]
) -> None:
    for name, case in ALL:
        if name.partition("/")[0] != file:
            continue
        # `mode="memory"` names an engine for the case's own answer; without it the router is
        # asked.
        config = config_of(case["config"].replace(' mode="memory"', ""))
        data_path = case.get("dataPath")
        base_dir = CASES / data_path if data_path else None
        config = config.override(case.get("count"))
        engine.build(config, packs_beside(data_path), now_millis(case), base_dir)
        assert refusals == [], name


GENERATORS = {
    "a weighted row of a file": (
        '<gen {0} type="file" src="{1}/c.csv" column="city" weight="w" row="r"/>'
    ),
    "a weighted choice": '<gen {0} type="advanced_regex" value="(?%{{70:RU;30:US}})"/>',
    "a pack that keeps a share and rejects values": (
        '<gen {0} type="template" value="common.demo.share_and_valid"/>'
    ),
}
PLACES = {
    "a column of its own": ("", '<sequence name="A">@</sequence>'),
    "beside a literal": ("", '<sequence name="A"><data>x</data>@</sequence>'),
    "a field": (
        'name="f"',
        '<sequence name="A">@<gen name="h" type="text" value="1,2"/></sequence>',
    ),
    "a field beside a literal": ('name="f"', '<sequence name="A">@<data>x</data></sequence>'),
    "a branch": (
        'if="K == a"',
        '<sequence name="A">@<gen type="text" value="z"/></sequence>',
    ),
    "a case of a mix": (
        "",
        '<mix name="A" percent="50,50"><case>@</case><case><data>z</data></case></mix>',
    ),
    "a case of a switch": (
        "",
        '<switch name="A" on="K"><case is="a">@</case><default><data>z</data></default></switch>',
    ),
}


@pytest.mark.parametrize("where", PLACES)
@pytest.mark.parametrize("what", GENERATORS)
def test_a_generator_no_streaming_engine_builds_runs_in_memory(
    what: str, where: str, tmp_path: Path, refusals: list[str]
) -> None:
    (tmp_path / "c.csv").write_text("city,w\nRome,5\nOslo,3\nLima,2\n", encoding="utf-8")
    attrs, place = PLACES[where]
    body = place.replace("@", GENERATORS[what].format(attrs, tmp_path))
    printed = "A.f" if where.startswith("a field") else "A"

    def asking(mode: str) -> Config:
        return config_of(
            f'<tdc><env count="6" seed="s" local="en" mode="{mode}"><sequence name="K">'
            f'<gen type="text" value="a,b"/></sequence>{body}</env>'
            f"<block><line><data>${{{{{printed}}}}}</data></line></block></tdc>"
        )

    packs = packs_beside("data")
    assert router.resolve(asking("disk"), packs) == 1
    assert engine.render(asking("disk"), packs, 0) == engine.render(asking("memory"), packs, 0)
    assert refusals == []


def test_a_run_held_in_memory_gives_its_rows_by_range() -> None:
    # A worker asks whatever run it built for the rows of its own block, so the two kinds of
    # engine answer the same question: the opening and the closing go with the first and the last
    # row, and the delimiter looks at the length of the whole run.
    config = config_of(
        '<tdc><env count="7" seed="s"><before><line><data>[</data></line></before>'
        "<after><line><data>]</data></line></after>"
        "<delimiter_block><line><data>,</data></line></delimiter_block>"
        '<sequence name="N"><gen type="number" value="1..99"/></sequence></env>'
        "<block><line><data>${{N}}</data></line></block></tdc>"
    )
    held = memory.build(config, packs_beside(None), 0)
    streamed = stream.rows(config, packs_beside(None), 0)
    for start, stop in [(0, 3), (3, 4), (4, 7), (0, 7), (3, 3)]:
        assert "".join(held.records(start, stop)) == "".join(streamed.records(start, stop))
    assert "".join([*held.records(0, 3), *held.records(3)]) == held.text()
