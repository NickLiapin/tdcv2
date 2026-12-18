"""A share inside an ``if=`` branch is a quota over THE ROWS THAT BRANCH TAKES (#74).

Every branch used to be dealt over the whole run, and the condition only picked which rows kept
their value. ``percent="70,20,10"`` was then exact over all the rows — the ones the condition
turned away included — and whatever subset the condition kept came out near the share, never on
it.

An ``if=`` branch now follows the ``<switch>`` rule:

- A branch keyed on ONE value of a plain list — ``if="G == 'Male'"``, and every branch before it a
  test of the same column — is the subset ``parent="G.Male"`` names. Both engines number it by the
  rank in G's deck, so it streams and the two agree row for row.
- Any other condition with a share in the branch is numbered in row order, which only the
  in-memory engine can do; the router sends the config there.

One seed proves nothing: the old behaviour landed on the right count by luck now and then. Each
test sweeps seeds and asks for the same count EVERY time. The port of the reference's
``if-branch-quota.test.ts`` and the #74 block of ``engine-routing.test.ts``.
"""

from __future__ import annotations

from collections import Counter

import pytest

from tdcv2 import TDC
from tdcv2.engine import router
from tdcv2.engine.stream import UnsupportedError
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
        # nothing — still one value's rows, still rankable.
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
    """A compound's field is dealt from its own deck, and both engines number a branch by it —
    the in-memory engine from the field's layout, the streaming engines from the field advertised
    as a parent. 200 rows: P.g is M on exactly 100, and the branch deals a,b,c,d over those hundred
    ranks, 25 each.
    """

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

    def test_is_not_numbered_by_a_field_distinct_rearranged_on_either_engine(self) -> None:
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


class TestABranchTheStreamingEnginesCannotNumber:
    def test_is_still_a_quota_over_the_branch(self) -> None:
        assert tallies(per_seed_rows(union), "SPECIAL") == {20}

    def test_is_refused_by_the_streaming_engine_rather_than_approximated(self) -> None:
        with pytest.raises(UnsupportedError, match="a percentage inside the if= branch"):
            rows_of(union("s0", "2"))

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

G = '<sequence name="G"><gen type="text" value="M,F" percent="50,50"/></sequence>'
SHARE = 'type="text" value="x,y" percent="20,80"'
DRAWN = '<gen type="number" value="1..1000"/>'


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


class TestRouting:
    def test_keyed_on_one_value_of_a_plain_list_streams(self) -> None:
        body = f'{G}<sequence name="D"><gen {SHARE} if="G == \'M\'"/></sequence>'
        assert engine_for(body) == 2

    @pytest.mark.parametrize("cond", ["G.M", "G == M", "G != 'F'", "'M' === G"])
    def test_the_spellings_the_docs_use_stream(self, cond: str) -> None:
        assert engine_for(f'{G}<sequence name="D"><gen {SHARE} if="{cond}"/></sequence>') == 2

    @pytest.mark.parametrize("cond", ["G == 'M' && H == 'M'", "abs(G) == 1", "G == H"])
    def test_a_second_column_or_a_function_goes_to_memory(self, cond: str) -> None:
        body = (
            f'{G}<sequence name="H"><gen type="text" value="M,F"/></sequence>'
            f'<sequence name="D"><gen {SHARE} if="{cond}"/></sequence>'
        )
        assert engine_for(body) == 1

    def test_a_later_branch_keyed_on_one_value_of_the_same_list_streams(self) -> None:
        body = (
            f'{G}<sequence name="D"><gen type="text" value="m" if="G == \'M\'"/>'
            f"<gen {SHARE} if=\"G === 'F'\"/></sequence>"
        )
        assert engine_for(body) == 2

    def test_any_other_condition_goes_to_memory(self) -> None:
        both = f"{G}<sequence name=\"D\"><gen {SHARE} if=\"G == 'M' || G == 'F'\"/></sequence>"
        assert engine_for(both) == 1
        drawn = (
            f'<sequence name="A">{DRAWN}</sequence>'
            f'<sequence name="D"><gen {SHARE} if="A > 5"/></sequence>'
        )
        assert engine_for(drawn) == 1

    def test_a_condition_that_fails_on_a_value_goes_to_memory_not_a_crash(self) -> None:
        # `X % 0` raises when asked about a value; the rows report it, the router must not.
        body = (
            '<sequence name="X"><gen type="text" value="1,2"/></sequence>'
            f'<sequence name="D"><gen {SHARE} if="X % 0 == 1"/></sequence>'
        )
        assert engine_for(body) == 1

    def test_the_fallback_branch_goes_to_memory(self) -> None:
        body = (
            f'{G}<sequence name="D"><gen type="text" value="m" if="G == \'M\'"/>'
            f"<gen {SHARE}/></sequence>"
        )
        assert engine_for(body) == 1

    def test_a_branch_with_no_share_streams_whatever_its_condition(self) -> None:
        body = (
            f'<sequence name="A">{DRAWN}</sequence>'
            '<sequence name="D"><gen type="text" value="x,y" if="A > 5"/></sequence>'
        )
        assert engine_for(body) == 2
