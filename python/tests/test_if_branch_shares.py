"""A share inside an ``if=`` branch is a quota over THE ROWS THAT BRANCH TAKES (#74).

Every branch used to be dealt over the whole run, and the condition only picked which rows kept
their value. ``percent="70,20,10"`` was then exact over all the rows — the ones the condition
turned away included — and whatever subset the condition kept came out near the share, never on
it.

An ``if=`` branch follows the ``<switch>`` rule: its rows are counted in the order of the file and
the branch is dealt over them, whatever the condition reads and on every engine.

One seed proves nothing: the old behaviour landed on the right count by luck now and then. Each
test sweeps seeds and asks for the same count EVERY time. The port of the reference's
``if-branch-quota.test.ts`` and the #74 block of ``engine-routing.test.ts``.
"""

from __future__ import annotations

from collections import Counter

import pytest

from tdcv2 import TDC
from tdcv2.engine import router
from tdcv2.parser import config_builder, facade


def rows_of(config: str) -> list[str]:
    return [line for line in TDC(config_string=config).to_string().split("\n") if line]


def per_seed_rows(config, seeds: int = 20) -> list[list[str]]:
    return [rows_of(config(f"s{s}")) for s in range(seeds)]


def tallies(runs: list[list[str]], value: str) -> set[int]:
    """The distinct tallies of ``value`` across the seeds — exactness is a set of one."""
    return {rows.count(value) for rows in runs}


def engine_attr(engine: str | None) -> str:
    return "" if engine is None else f' engine="{engine}"'


def simple(seed: str, engine: str | None = None) -> str:
    """200 rows, a hundred of them Male; the Male branch spends 20% on SPECIAL."""
    return f"""<tdc>
  <env count="200" seed="{seed}" local="en"{engine_attr(engine)}>
    <sequence name="G"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
    <sequence name="D">
      <gen type="text" value="SPECIAL,ordinary" percent="20,80" if="G == 'Male'"/>
      <gen type="text" value="other" if="G == 'Female'"/>
    </sequence>
  </env>
  <block><line><data>${{{{G}}}},${{{{D}}}}</data></line></block>
</tdc>"""


class TestABranchKeyedOnOneValue:
    def test_is_a_quota_over_the_branch_not_over_the_run(self) -> None:
        assert tallies(per_seed_rows(simple), "Male,SPECIAL") == {20}

    def test_gives_the_same_rows_on_the_in_memory_and_the_streaming_engine(self) -> None:
        memory = per_seed_rows(lambda s: simple(s, "1"))
        assert memory == per_seed_rows(lambda s: simple(s, "2"))
        assert tallies(memory, "Male,SPECIAL") == {20}

    @pytest.mark.parametrize("cond", ["G.Male", "G == Male"])
    def test_reads_a_dotted_name_and_a_bare_word_as_a_quoted_value(self, cond: str) -> None:
        def config(seed: str, engine: str | None = None) -> str:
            return simple(seed, engine).replace("if=\"G == 'Male'\"", f'if="{cond}"')

        memory = per_seed_rows(lambda s: config(s, "1"), 5)
        assert memory == per_seed_rows(lambda s: config(s, "2"), 5)
        assert memory == per_seed_rows(lambda s: simple(s, "1"), 5)
        assert tallies(memory, "Male,SPECIAL") == {20}

    def test_deals_a_later_branch_over_its_own_value_too(self) -> None:
        # The second branch's rows are G == 'Female' minus whatever the first took, which is
        # nothing.
        def config(seed: str, engine: str | None = None) -> str:
            return f"""<tdc>
  <env count="200" seed="{seed}" local="en"{engine_attr(engine)}>
    <sequence name="G"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
    <sequence name="D">
      <gen type="text" value="m" if="G == 'Male'"/>
      <gen type="text" value="RARE,usual" percent="10,90" if="G === 'Female'"/>
    </sequence>
  </env>
  <block><line><data>${{{{G}}}},${{{{D}}}}</data></line></block>
</tdc>"""

        memory = per_seed_rows(lambda s: config(s, "1"))
        assert memory == per_seed_rows(lambda s: config(s, "2"))
        assert tallies(memory, "Female,RARE") == {10}

    def test_spends_an_unweighted_list_evenly_over_the_branch_on_both_engines(self) -> None:
        # As a single-key <case> does: the whole branch is the subset, not only a branch that
        # declares a percentage.
        def config(seed: str, engine: str) -> str:
            return f"""<tdc>
  <env count="200" seed="{seed}" local="en" engine="{engine}">
    <sequence name="G"><gen type="text" value="M,F" percent="50,50"/></sequence>
    <sequence name="N"><gen type="text" value="a,b,c,d" if="G == 'M'"/></sequence>
  </env>
  <block><line><data>${{{{G}}}}-${{{{N}}}}</data></line></block>
</tdc>"""

        memory = per_seed_rows(lambda s: config(s, "1"))
        assert memory == per_seed_rows(lambda s: config(s, "2"))
        for rows in memory:
            for v in "abcd":
                assert rows.count(f"M-{v}") == 25


COMPOUND = (
    '<sequence name="P"><gen name="g" type="text" value="M,F"/>'
    '<gen name="h" type="number" value="1..9"/></sequence>'
)


def compound(body: str, seed: str, engine: str | None = None) -> str:
    return f"""<tdc>
  <env count="200" seed="{seed}" local="en"{engine_attr(engine)}>{COMPOUND}{body}</env>
  <block><line><data>${{{{P.g}}}} ${{{{D}}}}</data></line></block>
</tdc>"""


class TestABranchKeyedOnACompoundsField:
    """200 rows: P.g is M on exactly 100, and the branch deals a,b,c,d over those hundred, 25
    each."""

    @pytest.mark.parametrize(
        "body",
        [
            pytest.param(
                '<sequence name="D"><gen type="text" value="a,b,c,d" if="P.g == \'M\'"/>'
                "</sequence>",
                id="an if= branch",
            ),
            pytest.param(
                '<switch name="D" on="P.g"><case is="M"><gen type="text" value="a,b,c,d"/>'
                "</case></switch>",
                id="a single-key case",
            ),
        ],
    )
    def test_is_exact_and_the_same_on_both_engines(self, body: str) -> None:
        memory = per_seed_rows(lambda s: compound(body, s, "1"), 5)
        assert per_seed_rows(lambda s: compound(body, s, "2"), 5) == memory
        for v in "abcd":
            assert tallies(memory, f"M {v}") == {25}

    def test_follows_the_field_distinct_rearranged_not_the_one_it_was_dealt(self) -> None:
        # After <distinct> the field's deck no longer says which row holds which value.
        body = (
            '<sequence name="Q"><distinct><gen name="g" type="text" value="X,Y"/>'
            '<gen name="h" type="text" value="X,Y"/></distinct></sequence>'
            '<switch name="D" on="Q.g"><case is="X"><gen type="text" value="a,b,c,d"/>'
            "</case></switch>"
        )

        def distinct(seed: str, engine: str) -> str:
            return compound(body, seed, engine).replace("${{P.g}}", "${{Q.g}}")

        assert per_seed_rows(lambda s: distinct(s, "1"), 5) == per_seed_rows(
            lambda s: distinct(s, "2"), 5
        )


def union(seed: str, engine: str | None = None) -> str:
    """Four values a quarter each; the branch takes two of them — a hundred rows of 200."""
    return f"""<tdc>
  <env count="200" seed="{seed}" local="en"{engine_attr(engine)}>
    <sequence name="X"><gen type="text" value="a,b,c,d"/></sequence>
    <sequence name="D">
      <gen type="text" value="SPECIAL,ordinary" percent="20,80" if="X == 'a' || X == 'b'"/>
    </sequence>
  </env>
  <block><line><data>${{{{D}}}}</data></line></block>
</tdc>"""


class TestAnyOtherBranch:
    def test_is_still_a_quota_over_the_branch(self) -> None:
        assert tallies(per_seed_rows(union), "SPECIAL") == {20}

    def test_prints_the_same_rows_on_the_in_memory_and_the_streaming_engine(self) -> None:
        memory = per_seed_rows(lambda s: union(s, "1"))
        assert memory == per_seed_rows(lambda s: union(s, "2"))

    def test_counts_the_fallback_branch_over_the_rows_it_takes(self) -> None:
        def config(seed: str) -> str:
            return f"""<tdc>
  <env count="200" seed="{seed}" local="en">
    <sequence name="G"><gen type="text" value="M,F" percent="50,50"/></sequence>
    <sequence name="D">
      <gen type="text" value="m" if="G == 'M'"/>
      <gen type="text" value="RARE,usual" percent="10,90"/>
    </sequence>
  </env>
  <block><line><data>${{{{G}}}},${{{{D}}}}</data></line></block>
</tdc>"""

        assert tallies(per_seed_rows(config), "F,RARE") == {10}


WEIGHTED = '<gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{2}"'


def weighted_tally(rows: list[str]) -> dict[str, int]:
    return dict(Counter(r[:2] for r in rows))


class TestAWeightedChoiceInsideABranch:
    def _rows(self, body: str) -> list[str]:
        return rows_of(
            f'<tdc><env count="1000" seed="h6" local="en">{body}</env>'
            "<block><line><data>${{P}}</data></line></block></tdc>"
        )

    def test_is_exact_over_an_if_branch(self) -> None:
        rows = self._rows(
            '<sequence name="X"><gen type="text" value="a,b"/></sequence>'
            f'<sequence name="P">{WEIGHTED} if="X == \'a\'"/></sequence>'
        )
        assert weighted_tally(rows) == {"RU": 350, "US": 100, "DE": 50}

    def test_is_exact_over_a_multi_key_case(self) -> None:
        rows = self._rows(
            '<sequence name="X"><gen type="text" value="a,b,c,d"/></sequence>'
            f'<switch name="P" on="X"><case is="a|b">{WEIGHTED}/></case></switch>'
        )
        assert weighted_tally(rows) == {"RU": 350, "US": 100, "DE": 50}

    def test_is_exact_over_default(self) -> None:
        rows = self._rows(
            '<sequence name="X"><gen type="text" value="a,b"/></sequence>'
            '<switch name="P" on="X"><case is="b"><data>-</data></case>'
            f"<default>{WEIGHTED}/></default></switch>"
        )
        assert weighted_tally(rows) == {"-": 500, "RU": 350, "US": 100, "DE": 50}


# ── which engine the router picks ───────────────────────────────────────────────────────────

G = '<sequence name="G"><gen type="text" value="M,F,X" percent="50,30,20"/></sequence>'
H = '<sequence name="H"><gen type="text" value="M,F"/></sequence>'
N = '<sequence name="N"><gen type="number" value="1..1000"/></sequence>'
SHARE = '<gen type="text" value="x,y" percent="20,80"/>'


def engine_for(env_body: str) -> int:
    """The engine ``mode="disk"`` (the default) resolves to for this ``<env>`` body."""
    source = (
        f'<tdc><env count="5" seed="s" local="en">{env_body}</env>'
        "<block><line><data>x</data></line></block></tdc>"
    )
    parsed = facade.parse(source)
    # A probe that did not parse would route nothing and pass by accident.
    assert parsed.ok, f"the probe config itself must parse: {parsed.problems}"
    return router.resolve(config_builder.build(parsed.tree))


def branch(condition: str) -> str:
    share = SHARE.replace("/>", f' if="{condition}"/>')
    return f'<sequence name="D">{share}</sequence>'


class TestRouting:
    """A branch is dealt over the rows it takes, counted in file order, whatever picks them."""

    @pytest.mark.parametrize(
        "condition",
        [
            "G == 'M'",
            "G.M",
            "G == M",
            "G != 'F'",
            "'M' === G",
            "G == 'M' || G == 'F'",
            "G == 'M' && H == 'M'",
            "abs(N) == 1",
            "G == H",
            "N > 5",
        ],
    )
    def test_an_if_branch_streams_whatever_its_condition(self, condition: str) -> None:
        assert engine_for(G + H + N + branch(condition)) == 2

    def test_a_condition_that_fails_on_a_value_does_not_crash_the_router(self) -> None:
        # `X % 0` raises when asked about a value; the rows report it, the router must not.
        body = '<sequence name="X"><gen type="text" value="1,2"/></sequence>'
        assert engine_for(body + branch("X % 0 == 1")) == 2

    @pytest.mark.parametrize(
        "body",
        [
            pytest.param(
                '<sequence name="D"><gen type="text" value="m" if="G == \'M\'"/>'
                f"{SHARE}</sequence>",
                id="the branch with no if=",
            ),
            pytest.param(
                f'<switch name="D" on="G"><case is="M|F">{SHARE}</case></switch>',
                id="a case with several keys",
            ),
            pytest.param(
                '<switch name="D" on="G"><case is="M"><data>m</data></case>'
                f"<default>{SHARE}</default></switch>",
                id="default",
            ),
            pytest.param(
                f'<switch name="D" on="N"><case is="3">{SHARE}</case></switch>',
                id="a switch on a number",
            ),
            pytest.param(
                '<switch name="D" on="G"><case is="M"><switch on="H"><case is="M">'
                f"{SHARE}</case></switch></case></switch>",
                id="a nested switch",
            ),
            pytest.param(
                f'<sequence name="D" parent="G.M">{SHARE}</sequence>', id="a value of the parent"
            ),
            pytest.param(f'<sequence name="D" parent="G">{SHARE}</sequence>', id="a bare parent"),
            pytest.param(f'<sequence name="D" parent="G.">{SHARE}</sequence>', id="a trailing dot"),
            pytest.param(
                f'<sequence name="D" parent="N.3">{SHARE}</sequence>',
                id="a number as the parent",
            ),
        ],
    )
    def test_every_other_group_of_rows_streams(self, body: str) -> None:
        assert engine_for(G + H + N + body) == 2
