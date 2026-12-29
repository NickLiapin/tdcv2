"""A share inside a group is exact on every hundred of the group's rows.

A child of ``parent=``, a case of a ``<mix>``, a branch of a ``<switch>``, an ``if=`` branch: each
is dealt from a deck of its own, exact on every full window of the rows it is dealt over. Those rows
are numbered in the order of the file, whatever picks them, so a hundred of them taken from the
file are one window of the deck. The claim is about EVERY hundred, so every hundred is looked at: an
average, or the first one, would let a shuffled numbering back in.

The port of the reference's ``test/sequence/group-rows.test.ts``, with the ``--jobs`` half of the
promise and the ``http`` half of the split refusal beside it.
"""

from __future__ import annotations

import io
from datetime import date, timedelta
from pathlib import Path

import pytest

from tdcv2 import TDC
from tdcv2.engine import parallel
from tdcv2.engine.http_groups import counts_rows_beside_http
from tdcv2.parser import config_builder, facade

COUNT = 6000
NOW = 1776945600000
SHARE = 'type="text" value="k,l,m" percent="33,33,34"'
T = f"<gen {SHARE}/>"
COUNTER = '<gen type="increment" value="1"/>'


def seq(name: str, body: str, parent: str = "") -> str:
    under = f' parent="{parent}"' if parent else ""
    return f'<sequence name="{name}"{under}>{body}</sequence>'


def text(values: str) -> str:
    return f'<gen type="text" value="{values}"/>'


G = seq("G", '<gen type="text" value="a,b,c" percent="37,41,22"/>')
N = seq("N", '<gen type="number" value="1..4"/>')
DASH = "<case><data>-</data></case>"


def switch(on: str, body: str) -> str:
    return f'<switch name="C" on="{on}">{body}</switch>'


#: Column C holds k, l and m on the rows of one group, and something else — or nothing — beside.
GROUPS = {
    "a parent= child": G + seq("C", T, "G.a"),
    "a child of a child": G + seq("P", text("x,y"), "G.a") + seq("C", T, "P.x"),
    "a bare parent": G + seq("P", text("x,y"), "G.a") + seq("C", T, "P"),
    "a parent that is a number": N + seq("C", T, "N.3"),
    "a parent with missing cells": seq(
        "G", '<gen type="text" value="a,b" missing="0.2" case="upper"/>'
    )
    + seq("C", T, "G.a"),
    "a value the parent lists twice": seq("G", text("a,a,b")) + seq("C", T, "G.a"),
    "a child of a <distinct> member": "<distinct>"
    + seq("A", text("x,y,z"))
    + seq("B", text("x,y,z"))
    + "</distinct>"
    + seq("C", T, "A.x"),
    "a <mix> case": f'<mix name="C" percent="60,40"><case>{T}</case>{DASH}</mix>',
    "a <mix> inside a <mix>": '<mix name="C" percent="60,40"><case><mix percent="70,30">'
    f"<case>{T}</case>{DASH}</mix></case>{DASH}</mix>",
    "a <case> with one key": G + switch("G", f'<case is="a">{T}</case>'),
    "a <case> with two keys": G + switch("G", f'<case is="a|c">{T}</case>'),
    "a <default>": G + switch("G", f'<case is="a"><data>-</data></case><default>{T}</default>'),
    "a <switch> on a number": N + switch("N", f'<case is="2">{T}</case>'),
    "a <switch> inside a <case>": G
    + N
    + switch("G", f'<case is="a|b"><switch on="N"><case is="1|2">{T}</case></switch></case>'),
    "an if= branch": G + seq("C", f"<gen if=\"G == 'a'\" {SHARE}/>"),
    "an if= branch reading two columns": G
    + N
    + seq("C", f"<gen if=\"G == 'a' || N > 2\" {SHARE}/>"),
    "the branch with no if=": G + seq("C", f'<gen if="G == \'a\'" type="text" value="-"/>{T}'),
}


def config(body: str, engine: int, count: int, line: str = "${{C}}") -> str:
    return (
        f'<tdc><env count="{count}" seed="rows" local="en" engine="{engine}">{body}</env>'
        f"<block><line><data>{line}</data></line></block></tdc>"
    )


def column(body: str, engine: int, count: int = COUNT, line: str = "${{C}}") -> list[str]:
    printed = TDC(config_string=config(body, engine, count, line)).to_string()
    return printed.split("\n")[:count]


def per_hundred(values: list[str]) -> set[str]:
    """How many k, l and m the full hundreds hold — one entry when every hundred agrees."""
    hundreds = [values[i : i + 100] for i in range(0, len(values) - 99, 100)]
    assert len(hundreds) > 4
    return {"/".join(str(hundred.count(v)) for v in "klm") for hundred in hundreds}


class TestEveryHundredRowsOfAGroupHoldTheShare:
    @pytest.mark.parametrize("body", GROUPS.values(), ids=GROUPS.keys())
    def test_on_every_engine(self, body: str) -> None:
        memory = column(body, 1)
        assert per_hundred([v for v in memory if v in ("k", "l", "m")]) == {"33/33/34"}
        # And the streaming engines print the same file.
        assert column(body, 2) == memory
        assert column(body, 3) == memory

    def test_the_values_of_a_repeat_of_varying_length(self) -> None:
        body = seq("C", f'<gen {SHARE} repeat="1..3" separator=","/>')
        memory = column(body, 1)
        assert per_hundred([v for row in memory for v in row.split(",")]) == {"33/33/34"}
        assert column(body, 2) == memory

    @pytest.mark.parametrize("engine", [1, 2])
    @pytest.mark.parametrize(
        "body",
        [
            pytest.param(G + seq("C", COUNTER, "G.a"), id="a child"),
            pytest.param(G + switch("G", f'<case is="a|c">{COUNTER}</case>'), id="a case"),
            pytest.param(
                G + N + seq("C", COUNTER.replace("/>", ' if="N > 2"/>')), id="an if= branch"
            ),
            pytest.param(
                f'<mix name="C" percent="60,40"><case>{COUNTER}</case>'
                "<case><data></data></case></mix>",
                id="a mix case",
            ),
        ],
    )
    def test_a_counter_in_a_group_counts_its_rows_down_the_file(
        self, body: str, engine: int
    ) -> None:
        numbers = [v for v in column(body, engine, 600) if v != ""]
        assert len(numbers) > 100
        assert numbers == [str(i + 1) for i in range(len(numbers))]


class TestASplitRunNumbersAGroupAsOneProcessDoes:
    """A worker starts in the middle of the file, and its group's rows are still counted from the
    first one: out of the deck where a plain list decides the group, by reading the rows above
    where a number does."""

    BODY = (
        G
        + N
        + seq("A", COUNTER, "G.a")
        + seq("B", COUNTER, "N.3")
        + switch("N", f'<case is="1|2">{T}</case><default>{COUNTER}</default>')
        + seq("D", f"<gen if=\"G == 'a' || N > 2\" {COUNTER[5:]}")
        + seq("E", '<gen type="text" value="p,q,r" repeat="1..3" separator="+"/>', "G.b")
    )

    def test_the_bytes_are_the_same(self, tmp_path: Path) -> None:
        source = tmp_path / "group.tdc"
        line = "|".join(f"${{{{{name}}}}}" for name in "GNABCDE")
        source.write_text(config(self.BODY, 2, 9_000, line), encoding="utf-8")
        single, split = tmp_path / "single.txt", tmp_path / "split.txt"

        TDC(source, now=NOW).write_file(single)
        parallel.write_file(source, split, {"now": NOW}, workers=3, count=9_000)
        assert split.read_bytes() == single.read_bytes()

        printed = io.StringIO()
        TDC(source, now=NOW).write_to(printed, workers=3)
        assert printed.getvalue() == single.read_text(encoding="utf-8")

    HTTP = '<sequence name="H"><gen type="http" src="http://127.0.0.1:1/x"/></sequence>'
    LIST = seq("G", text("M,F"))
    DRAW = text("x,y")

    def _counts(self, body: str) -> bool:
        parsed = facade.parse(config(body, 2, 10, "x"))
        assert parsed.ok, parsed.problems
        return counts_rows_beside_http(config_builder.build(parsed.tree).sequences)

    def test_a_plain_list_beside_an_http_column_still_splits(self) -> None:
        # A list's deck says how many of its rows came before; nothing is asked twice.
        assert not self._counts(self.HTTP + self.LIST + seq("C", self.DRAW, "G.M"))
        assert not self._counts(
            self.LIST + seq("C", '<gen if="G == \'M\'" type="text" value="x"/>')
        )

    @pytest.mark.parametrize(
        "body",
        [
            pytest.param(seq("C", DRAW, "H.a"), id="a parent"),
            pytest.param(switch("H", f'<case is="a">{DRAW}</case>'), id="a switch"),
            pytest.param(
                seq("C", f'<gen if="H == \'a\'" type="text" value="x"/>{DRAW}'), id="an if= branch"
            ),
            pytest.param(
                LIST
                + switch(
                    "G",
                    f'<case is="M"><switch on="H"><case is="a">{DRAW}</case></switch></case>',
                ),
                id="a nested switch",
            ),
        ],
    )
    def test_a_group_counted_beside_an_http_column_runs_in_one_process(
        self, body: str, tmp_path: Path
    ) -> None:
        assert self._counts(self.HTTP + body)
        source = tmp_path / "http.tdc"
        source.write_text(config(self.HTTP + body, 2, 10, "x"), encoding="utf-8")
        assert "asks a web service" in (TDC(source, now=NOW).split_refusal() or "")


NUM = '<gen type="number" value="1..3"/>'


def hole(when: str) -> str:
    return f'<gen type="number" value="1..3" missing="0.5" missing_when="{when}"/>'


def distinct(*members: str) -> str:
    return f"<distinct>{''.join(members)}</distinct>"


def fields(a: str, b: str, rest: str = "") -> str:
    named = a.replace("<gen", '<gen name="a"') + b.replace("<gen", '<gen name="b"')
    return seq("C", distinct(named) + rest)


class TestADistinctRepairsTheSameRowTheSameWayOnEveryEngine:
    """Two members of one ``<distinct>`` may read each other, and then they read what was DRAWN. A
    repaired cell is worked out from every member of its row, so a member that read a repaired
    one would wait for itself.
    """

    @pytest.mark.parametrize(
        "body",
        [
            pytest.param(
                distinct(seq("A", NUM), seq("C", NUM, "A.2")),
                id="a member under a value of another",
            ),
            pytest.param(
                distinct(seq("A", T), seq("C", T, "A")), id="a member under a bare parent"
            ),
            pytest.param(
                distinct(seq("A", NUM), seq("C", hole("A > 1"))),
                id="a member whose missing_when= asks about another",
            ),
            pytest.param(
                distinct(
                    seq("A", NUM),
                    seq("B", NUM),
                    seq(
                        "C", '<gen type="number" value="1..4" missing="0.5" missing_when="B > 1"/>'
                    ),
                ),
                id="a member whose missing_when= asks about one that was repaired",
            ),
            pytest.param(
                N + distinct(seq("A", NUM), seq("C", hole("N > 2"))),
                id="a member whose missing_when= asks about a column above",
            ),
            pytest.param(
                distinct(seq("A", NUM), seq("B", NUM)) + seq("C", NUM, "A.2"),
                id="a child below the group",
            ),
            pytest.param(
                distinct(seq("A", NUM), seq("B", NUM))
                + seq("C", '<gen type="formula" expr="_count * 2"/>', "B.2"),
                id="a formula below the group",
            ),
            pytest.param(
                distinct(seq("A", NUM), seq("B", NUM))
                + seq("C", '<gen if="_count > 9" type="increment" value="1"/>', "B.2"),
                id="branches below the group",
            ),
            pytest.param(
                distinct(seq("A", NUM), seq("B", NUM))
                + seq("X", '<gen type="date" range="2024-01-01..2024-01-09"/>')
                + seq("C", '<gen type="date" of="X" plus="1d"/>', "B.2"),
                id="a date offset below the group",
            ),
        ],
    )
    def test_across_sequences(self, body: str) -> None:
        memory = column(body, 1, 300)
        assert len(set(memory)) > 1
        assert column(body, 2, 300) == memory
        assert column(body, 3, 300) == memory

    def test_a_rare_value_takes_hundreds_of_redraws(self) -> None:
        rare = '<gen type="text" value="x,y" percent="99,1"/>'
        body = distinct(seq("A", rare), seq("C", rare))
        memory = column(body, 1, 300)
        assert set(memory) == {"x", "y"}
        assert column(body, 2, 300) == memory

    def test_a_drawn_curve_is_redrawn_at_its_own_row(self) -> None:
        band = (
            '<gen type="pattern" upper="0,20 50,40 100,20" lower="0,5 50,10 100,5"'
            ' y_range="0..10"/>'
        )
        body = distinct(seq("A", band), seq("C", band))
        memory = column(body, 1, 300)
        assert column(body, 2, 300) == memory
        assert column(body, 3, 300) == memory

    @pytest.mark.parametrize("engine", [1, 2])
    def test_an_impossible_one_is_refused_after_a_thousand(self, engine: int) -> None:
        same = text("x,x")
        with pytest.raises(Exception, match="after 1000 attempts"):
            column(distinct(seq("A", same), seq("C", same)), engine, 10)

    @pytest.mark.parametrize(
        "body",
        [
            pytest.param(fields(NUM, NUM), id="plain fields"),
            pytest.param(
                fields(NUM, NUM, "<data>x</data>" + text("k,l")),
                id="fields beside the parts of a value",
            ),
            pytest.param(N + fields(NUM, hole("N > 2")), id="a field with holes"),
        ],
    )
    def test_inside_a_sequence(self, body: str) -> None:
        line = "${{C.a}}/${{C.b}}"
        memory = column(body, 1, 300, line)
        assert [pair for pair in memory if pair.split("/")[0] == pair.split("/")[1]] == []
        assert column(body, 2, 300, line) == memory
        assert column(body, 3, 300, line) == memory


WIDE = '<gen type="number" value="1..999999999"/>'
FEW = '<gen type="number" value="1..4"/>'
# A blank is a value of the record, so something else has to tell those rows apart.
Z = seq("Z", WIDE)


def uniq(*members: str) -> str:
    return f"<uniq>{''.join(members)}</uniq>"


class TestAMemberOfAUniqReadsTheOthersAsTheyWereDrawn:
    @pytest.mark.parametrize(
        "body",
        [
            pytest.param(
                uniq(seq("A", FEW), seq("C", WIDE, "A.2"), Z), id="under a value of another"
            ),
            pytest.param(
                uniq(seq("A", FEW), seq("B", WIDE, "A.2"), seq("C", WIDE, "B"), Z),
                id="under a bare parent",
            ),
            pytest.param(
                uniq(
                    seq("A", '<gen type="number" value="1..4" missing="0.5"/>'),
                    seq("C", WIDE, "A.2"),
                    Z,
                ),
                id="under a member with holes",
            ),
            pytest.param(
                uniq(seq("A", FEW), seq("B", WIDE, "A.1"), seq("D", WIDE, "A.2"), Z)
                + seq("C", '<gen type="increment" value="1"/>', "D"),
                id="a counter below, on a member that is empty where its own parent is",
            ),
        ],
    )
    def test_across_sequences(self, body: str) -> None:
        memory = column(body, 1, 300)
        assert len(set(memory)) > 2
        assert "" in memory
        assert column(body, 3, 300) == memory


def test_a_repeating_branch_flags_each_of_its_values() -> None:
    body = G + seq(
        "C",
        '<gen if="G == \'a\'" type="number" value="1..9" repeat="2" separator=";"'
        ' anomaly="0.3" anomaly_flag="F"/><gen type="number" value="10..19"/>',
    )
    line = "${{G}} ${{C}} ${{F}}"
    memory = column(body, 1, 300, line)
    for row in memory:
        group, value, flag = row.split(" ")
        assert flag.count(";") == value.count(";")
        assert group == "a" or flag == "false"
    assert any("true" in row for row in memory)
    assert column(body, 2, 300, line) == memory
    assert column(body, 3, 300, line) == memory


@pytest.mark.parametrize("engine", [1, 2, 3])
def test_a_distribution_parameter_that_reads_an_empty_cell_leaves_the_cell_empty(
    engine: int,
) -> None:
    """The column named by ``lambda=`` is known on every row; it only holds nothing on some."""
    body = (
        G
        + seq("M", NUM, "G.a")
        + seq("C", '<gen type="number" distribution="poisson" lambda="M"/>')
    )
    rows = [row.split(" ") for row in column(body, engine, 60, "${{M}} ${{C}}")]
    assert {parameter == "" for parameter, _ in rows} == {True, False}
    assert all((parameter == "") == (value == "") for parameter, value in rows)


@pytest.mark.parametrize("engine", [1, 2, 3])
def test_a_missing_when_asking_about_an_empty_cell_blanks_nothing(engine: int) -> None:
    """``M == 2`` asks whether M holds 2. A row where M holds nothing answers no."""
    body = (
        G
        + seq("M", NUM, "G.a")
        + seq("C", '<gen type="text" value="k,l" missing="1" missing_when="M == 2"/>')
    )
    for row in column(body, engine, 60, "${{M}} ${{C}}"):
        asked, value = row.split(" ")
        assert (value == "") == (asked == "2")


class TestAPoolMemberUnderParentOfARowColumnAsksWhatThatColumnDrew:
    K = seq("K", '<gen type="text" value="u,v" case="upper"/>')

    def _pool(self, lifetime: str, wanted: str = "K.u") -> str:
        member = seq("c", '<gen type="text" value="hit"/>', wanted)
        return f'<pool name="Q" count="1" {lifetime}>{member}</pool>'

    def _rows(self, body: str, engine: int) -> list[str]:
        return column(self.K + body, engine, 200, "${{K}}${{Q.c}}")

    @pytest.mark.parametrize("engine", [1, 2, 3])
    @pytest.mark.parametrize(
        "lifetime",
        [
            pytest.param('per="row"', id="a table for every row"),
            pytest.param("renew=\"K == 'U' || K == 'V'\"", id="a table for a run of rows"),
        ],
    )
    def test_the_drawn_value(self, lifetime: str, engine: int) -> None:
        assert set(self._rows(self._pool(lifetime), engine)) == {"Uhit", "V"}

    def test_whether_or_not_a_column_of_the_row_names_the_same_parent(self) -> None:
        pool = self._pool('per="row"')
        beside = seq("Z", '<gen type="text" value="z"/>', "K.u")
        assert self._rows(pool + beside, 2) == self._rows(pool, 2)

    @pytest.mark.parametrize("engine", [1, 2, 3])
    def test_a_table_shared_by_the_rows_of_one_k_knows_the_k_they_print(self, engine: int) -> None:
        assert set(self._rows(self._pool('per="K"'), engine)) == {"U", "V"}
        assert set(self._rows(self._pool('per="K"', "K.U"), engine)) == {"Uhit", "V"}


class TestADateBelowAGroupIsMeasuredFromTheCellTheGroupLeft:
    """The date a cell was printed from is kept beside it. A ``<distinct>`` redraws the cell and a
    ``<uniq>`` moves it, and an offset below has to follow the cell."""

    @staticmethod
    def _date(name: str, last: str) -> str:
        return seq(name, f'<gen type="date" range="2020-01-01..{last}" format="YYYY-MM-DD"/>')

    @pytest.mark.parametrize("engine", [1, 2, 3])
    @pytest.mark.parametrize("group", [distinct, uniq])
    def test_a_day_later(self, group, engine: int) -> None:
        body = group(self._date("A", "2020-12-28"), self._date("B", "2020-01-04"))
        if group is distinct:
            body = group(self._date("A", "2020-01-04"), self._date("B", "2020-01-04"))
        body += seq("C", '<gen type="date" of="B" plus="1d" format="YYYY-MM-DD"/>')
        for row in column(body, engine, 60, "${{B}} ${{C}}"):
            day, next_day = (date.fromisoformat(text) for text in row.split(" "))
            assert next_day - day == timedelta(days=1)

    @pytest.mark.parametrize("engine", [1, 3])
    def test_a_fellow_member_measures_from_the_date_as_it_was_drawn(self, engine: int) -> None:
        """Printed as 01/12/2020 the cell cannot be measured from, so a case that lost the date
        beside it would refuse the run."""
        case = '<case is="a"><gen type="date" of="A" plus="1..300d"/></case>'
        other = f"<default>{text('p,q,r,s,t,u,v,w,x,y,z')}</default>"
        body = G + uniq(
            seq("A", '<gen type="date" range="2020-01-01..2020-12-28"/>'), switch("G", case + other)
        )
        for row in column(body, engine, 60, "${{G}} ${{C}}"):
            key, value = row.split(" ")
            assert ("/" in value) == (key == "a")
