"""List columns, where the answer has no shared fixture to stand in.

What a list column holds on each row is pinned by the shared cases (``cases/list-columns.json``).
Here is what they do not reach: an ``each`` line over a list some branch makes, a list joined with
nothing, the row a moved cell's elements come from, a member of a ``<distinct>`` group whose
condition reads another member, and the lists the workers of a split run read.
"""

from __future__ import annotations

from pathlib import Path

import pytest

from tdcv2.engine import parallel
from tdcv2.sequence import settled_cells
from tdcv2.tdc import TDC

ENGINES = ["1", "2", "3"]


def run(env: str, block: str, count: int, engine: str) -> list[str]:
    config = (
        f'<tdc><env count="{count}" seed="s" local="en" engine="{engine}">{env}</env>'
        f"<block>{block}</block></tdc>"
    )
    return str(TDC(config_string=config)).splitlines()


@pytest.mark.parametrize("engine", ENGINES)
def test_an_each_line_walks_a_list_one_branch_makes(engine: str) -> None:
    # The last row takes the branch with no repeat=, so its one value is a list of one. The keys
    # leave room for two elements a row, which is the most any branch makes.
    env = (
        '<sequence name="T"><gen if="_count < 3" type="text" value="a,b,c" repeat="2"'
        ' separator=";"/><gen type="text" value="x"/></sequence>'
    )
    block = '<line each="T"><data>${{_count}} ${{T}} ${{_item}} ${{_item_id}}</data></line>'
    assert run(env, block, 3, engine) == ["1 b 1 1", "1 c 2 2", "2 c 1 3", "2 b 2 4", "3 x 1 5"]


@pytest.mark.parametrize("engine", ENGINES)
def test_a_list_joined_with_nothing_is_its_characters(engine: str) -> None:
    env = (
        '<sequence name="Code"><gen type="text" value="a,b,c" repeat="2..3" separator=""/>'
        '</sequence><sequence name="N"><gen type="formula" expr="count(Code)"/></sequence>'
    )
    block = '<line each="Code"><data>${{Code}} ${{N}} ${{_item}} of ${{_count}}</data></line>'
    lines = run(env, block, 12, engine)
    rows = [[line.split(" ") for line in lines if line.endswith(f" of {n}")] for n in range(1, 13)]
    assert {len(row) for row in rows} == {2, 3}
    for row in rows:
        assert all(cell in ("a", "b", "c") for cell, *_ in row)
        assert [(n, item) for _, n, item, *_ in row] == [
            (str(len(row)), str(i + 1)) for i in range(len(row))
        ]


def test_a_moved_cell_takes_the_elements_of_the_row_it_came_from() -> None:
    # Rows 0 and 2 print alike and hold different elements. Each is handed out once, and a row
    # whose text did not change keeps its own.
    before = ["a,b", "c", "a,b", "d,e,f"]
    elements = [["a", "b"], ["c"], ["a,b"], ["d", "e", "f"]]

    def after_moving(rows: list[int], after: list[str]) -> list[list[str]]:
        source = settled_cells.source_of(before.__getitem__, after.__getitem__, lambda: rows)
        return [elements[source(row)] for row in range(4)]

    assert after_moving([0, 3], ["d,e,f", "c", "a,b", "a,b"]) == [
        ["d", "e", "f"],
        ["c"],
        ["a,b"],
        ["a", "b"],
    ]
    assert after_moving([0, 1, 2, 3], ["c", "a,b", "a,b", "d,e,f"]) == [
        ["c"],
        ["a", "b"],
        ["a,b"],
        ["d", "e", "f"],
    ]
    assert after_moving([0, 1, 2, 3], ["a,b", "a,b", "c", "d,e,f"]) == [
        ["a", "b"],
        ["a,b"],
        ["c"],
        ["d", "e", "f"],
    ]


def test_a_split_run_reads_the_lists_one_process_reads(tmp_path: Path) -> None:
    # Each worker builds its own columns, and starts in the middle of the run.
    many = '<gen type="number" value="1..9" repeat="1..4"/>'
    config = tmp_path / "lists.tdc"
    config.write_text(
        '<tdc><env count="600" seed="split" local="en">'
        '<pool name="Shop" count="5"><sequence name="tag"><gen type="text" value="u,v,w"'
        ' repeat="0..3"/></sequence></pool>'
        '<sequence name="Kind"><gen type="text" value="x,y"/></sequence>'
        f'<mix name="M" percent="60,40"><case>{many}</case><case><data>7,7</data></case></mix>'
        f'<switch name="S" on="Kind"><case is="x">{many}</case><default><data>0</data></default>'
        "</switch>"
        '<sequence name="B"><gen if="Kind == x" type="number" value="1..9" repeat="2"/>'
        f"{many}</sequence>"
        '<sequence name="R" parent="Kind.x"><gen type="pool" value="Shop"/></sequence>'
        f'<distinct><sequence name="D">{many}</sequence><sequence name="E">{many}</sequence>'
        '</distinct><sequence name="N"><gen type="formula"'
        ' expr="count(M) + sum(S) + at(B, 0) + count(R.tag) + sum(D) - sum(E)"/></sequence></env>'
        "<block><line><data>${{M}}|${{S}}|${{B}}|${{R.tag}}|${{D}}|${{E}}|${{N}}</data></line>"
        "</block></tdc>",
        encoding="utf-8",
    )
    single, split = tmp_path / "single.txt", tmp_path / "split.txt"
    TDC(config).write_file(single)
    parallel.write_file(config, split, {}, workers=3, count=600)
    assert split.read_bytes() == single.read_bytes()
    assert single.read_bytes().count(b"\n") == 600


@pytest.mark.parametrize("engine", ENGINES)
def test_a_condition_reads_a_fellow_member_as_it_was_drawn(engine: str) -> None:
    # Y is settled from X and X from Y, so a condition that asked for the settled X would wait
    # for itself.
    env = (
        '<distinct><sequence name="X"><gen type="text" value="a,b"/></sequence>'
        '<sequence name="Y"><gen if="X == \'a\'" type="text" value="a,b"/></sequence></distinct>'
    )
    lines = run(env, "<line><data>${{X}}-${{Y}}</data></line>", 40, engine)
    assert set(lines) == {"a-b", "b-"}
