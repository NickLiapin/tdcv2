"""A run is the head of every longer run.

Every exact share is dealt from a deck — a fixed window of cards, shuffled per window by a key,
never by the run's length — so a row's value cannot depend on ``count``. These tests render each
construct that lays a share out at a short count and at a longer one, on every engine the router
lets run it, and hold three things:

- the first rows of the long run ARE the short run, byte for byte;
- every engine that renders the construct renders the same bytes;
- over whole windows, each value appears exactly as often as its share says.

The counts end inside a window, which is where a layout over the run would show: the old quotas
and permutations both read the count. The port of the reference's ``deck-prefix.test.ts``.
"""

from __future__ import annotations

import json
from collections import Counter
from pathlib import Path

import pytest

from tdcv2 import TDC

REPO = Path(__file__).resolve().parents[2]
CASES = REPO / "fixtures" / "cross-language" / "cases"
DATA = CASES / "data"

SHORT = 150
LONG = 620
NOW = 1776945600000  # 2026-04-23T12:00:00Z


def render(config: str, count: int, engine: int) -> list[str]:
    text = TDC(
        config_string=config, count=count, engine=engine, now=NOW, data_paths=[DATA]
    ).to_string()
    lines = text.split("\n")
    if lines and lines[-1] == "":
        lines.pop()
    return lines


def tdc(locale: str, body: str, columns: list[str]) -> str:
    """A config with one ``<line>`` printing the named columns, ``|``-separated."""
    line = "|".join(f"${{{{{c}}}}}" for c in columns)
    return (
        f'<tdc><env seed="deck" local="{locale}">{body}</env>'
        f"<block><line><data>{line}</data></line></block></tdc>"
    )


def seq(name: str, inner: str, extra: str = "") -> str:
    return f'<sequence name="{name}"{extra}>{inner}</sequence>'


GENDER = seq("G", '<gen type="text" value="a,b,c" percent="50,30,20"/>')

#: name -> (config, memory_only). A memory-only construct is one the streaming engine must
#: refuse; engine 3 builds such a column in memory itself, and is held to the same bytes.
CONSTRUCTS: dict[str, tuple[str, bool]] = {
    "text percent": (
        tdc("en", seq("T", '<gen type="text" value="x,y,z" percent="50,30,20"/>'), ["T"]),
        False,
    ),
    "text percent with an inferred share": (
        tdc("en", seq("T", '<gen type="text" value="x,y,z" percent="12.5,"/>'), ["T"]),
        False,
    ),
    "plain text list": (
        tdc("en", seq("T", '<gen type="text" value="p,q,r,s,t,u,v"/>'), ["T"]),
        False,
    ),
    "weighted pack": (
        tdc("en", seq("N", '<gen type="template" value="person.lastName"/>'), ["N"]),
        False,
    ),
    "plain pack list": (
        tdc("en", seq("A", '<gen type="template" value="medical.allergy"/>'), ["A"]),
        False,
    ),
    "plain file list": (
        tdc("en", seq("F", '<gen type="file" src="five-fruits.txt"/>'), ["F"]),
        False,
    ),
    "file weight=": (
        tdc(
            "en",
            seq("C", '<gen type="file" src="weighted-cities.csv" column="city" weight="pop"/>'),
            ["C"],
        ),
        False,
    ),
    "file weight= with row=": (
        tdc(
            "en",
            seq(
                "C",
                '<gen type="file" src="weighted-cities.csv" column="city" weight="pop" row="r"/>',
            )
            + seq("S", '<gen type="file" src="weighted-cities.csv" column="state" row="r"/>'),
            ["C", "S"],
        ),
        True,
    ),
    "pack generator body with shares": (
        tdc("hu", seq("N", '<gen type="template" value="hu.person.male.fullName"/>'), ["N"]),
        False,
    ),
    "number length percent": (
        tdc("en", seq("V", '<gen type="number" length="2,10-12" percent="85,15"/>'), ["V"]),
        False,
    ),
    "advanced_regex weighted choice": (
        tdc(
            "en",
            seq("P", '<gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{3}"/>')
            + seq("Q", '<gen type="advanced_regex" value="(?%{60:(?%{50:aa;50:ab});40:b}){2}"/>'),
            ["P", "Q"],
        ),
        True,
    ),
    "repeat lengths over listed values": (
        tdc(
            "en",
            seq(
                "R",
                '<gen type="text" value="x,y,z" percent="50,30,20" repeat="1..3" '
                'lengths="50,30,20" separator=";"/>',
            ),
            ["R"],
        ),
        False,
    ),
    "repeat lengths over drawn values": (
        tdc("en", seq("R", '<gen type="number" value="1..9" repeat="0..3" separator=";"/>'), ["R"]),
        False,
    ),
    "fixed repeat over a plain pack": (
        tdc(
            "en",
            seq("R", '<gen type="template" value="medical.allergy" repeat="2" separator=";"/>'),
            ["R"],
        ),
        False,
    ),
    "mix percent and nested mix": (
        tdc(
            "en",
            '<mix name="M" percent="30,70"><case><data>A</data></case><case><data>B</data>'
            '<mix percent="25,75"><case><data>X</data></case><case>'
            '<gen type="text" value="p,q" percent="40,60"/></case></mix></case></mix>',
            ["M"],
        ),
        False,
    ),
    "switch on a single key": (
        tdc(
            "en",
            GENDER
            + '<switch name="S" on="G"><case is="a"><gen type="text" value="u,v" percent="40,60"/>'
            '</case><case is="b"><mix percent="20,80"><case><data>m</data></case>'
            "<case><data>n</data></case></mix></case></switch>",
            ["G", "S"],
        ),
        False,
    ),
    "switch multi-key and default without a share": (
        tdc(
            "en",
            GENDER
            + '<switch name="S" on="G"><case is="a|b"><gen type="text" value="u,v,w"/></case>'
            '<default><gen type="text" value="k,l"/></default></switch>',
            ["G", "S"],
        ),
        False,
    ),
    "switch multi-key and default with a share": (
        tdc(
            "en",
            GENDER + '<switch name="S" on="G"><case is="a|b"><gen type="text" value="u,v" '
            'percent="30,70"/></case><default><mix percent="10,90"><case><data>m</data></case>'
            "<case><data>n</data></case></mix></default></switch>",
            ["G", "S"],
        ),
        False,
    ),
    "if= branches": (
        tdc(
            "en",
            GENDER
            + seq(
                "I",
                '<gen type="text" value="m,n" percent="20,80" if="G == a"/>'
                '<gen type="text" value="o,p,q"/>',
            ),
            ["G", "I"],
        ),
        False,
    ),
    "parent= children": (
        tdc(
            "en",
            GENDER
            + seq("C", '<gen type="text" value="k,l" percent="25,75"/>', ' parent="G.a"')
            + seq("K", '<gen type="increment" value="1"/>', ' parent="G.b"')
            + seq("D", '<gen type="text" value="d,e"/>', ' parent="C.l"'),
            ["G", "C", "K", "D"],
        ),
        False,
    ),
    'quantile sample="exact"': (
        tdc(
            "en",
            seq("Q", '<gen type="file" src="sample-repeats.txt" read="quantile" sample="exact"/>'),
            ["Q"],
        ),
        False,
    ),
}


@pytest.mark.parametrize("name", list(CONSTRUCTS), ids=list(CONSTRUCTS))
def test_a_run_is_the_head_of_every_longer_run(name: str) -> None:
    config, memory_only = CONSTRUCTS[name]
    rendered: dict[int, tuple[list[str], list[str]]] = {}
    refused: list[int] = []
    for engine in (1, 2, 3):
        try:
            rendered[engine] = (render(config, SHORT, engine), render(config, LONG, engine))
        except Exception:
            refused.append(engine)
    # The in-memory engine builds everything; a streaming one may refuse only what the construct
    # says it must.
    assert 1 in rendered, f"{name}: the in-memory engine refused it"
    assert refused == ([2] if memory_only else []), f"{name}: refused by {refused}"

    first_long = rendered[1][1]
    for engine, (short, long) in rendered.items():
        assert len(short) == SHORT, f"engine {engine}: the short run"
        assert long[:SHORT] == short, f"engine {engine}: the long run's head"
        assert long == first_long, f"engine {engine} against engine 1"


# EXCLUDED from the prefix property: every column that takes part in a uniq — a field of a
# compound `uniq="true"`, a member of an env-level `<uniq>` group or of a `<uniq>` inside a
# `<pool>`, and therefore anything built over the rows such a column picks. uniq rearranges rows by
# looking at the whole run for tuples that repeat, so it can never be the head of a longer run,
# and its columns keep the layout that makes a small group feasible: one deck dealt over the whole
# population, each share exact over the run. What still holds for them is pinned below.


def _group(count: int, mode: str, free: str = "a,b,c") -> list[str]:
    config = (
        f'<tdc><env count="{count}" seed="whole" local="en" {mode}><uniq>'
        + seq("G", '<gen type="text" value="M,F" percent="50,50"/>')
        + '<switch name="F" on="G"><case is="M"><gen type="text" value="m1,m2"/></case>'
        '<case is="F"><gen type="text" value="f1,f2"/></case></switch>'
        + seq("L", f'<gen type="text" value="{free}"/>')
        + "</uniq></env><block><line><data>${{G}}|${{F}}|${{L}}</data></line></block></tdc>"
    )
    return [line for line in TDC(config_string=config).to_string().split("\n") if line]


def test_a_uniq_member_fills_a_small_group_with_every_share_exact() -> None:
    rows = _group(12, "")
    assert len(set(rows)) == 12
    assert len([r for r in rows if r.startswith("M|")]) == 6
    for v in ("a", "b", "c"):
        assert len([r for r in rows if r.endswith(f"|{v}")]) == 4


def test_a_uniq_member_is_dealt_the_same_on_the_in_memory_and_the_streaming_engine() -> None:
    # The ARRANGEMENT may differ — the in-memory engine settles the group over the whole table,
    # the streaming one repairs only the rows that collide — but what each column was dealt may
    # not.
    memory = _group(20, 'mode="memory"', "a,b,c,d,e,f,g,h,i,j")
    streamed = _group(20, 'mode="stream"', "a,b,c,d,e,f,g,h,i,j")

    def tally(rows: list[str], c: int) -> list[str]:
        return sorted(r.split("|")[c] for r in rows)

    for c in (0, 2):
        assert tally(streamed, c) == tally(memory, c)

    # The switched member per subject: it may only move inside its own block.
    def switched(rows: list[str]) -> list[str]:
        return sorted("|".join(r.split("|")[:2]) for r in rows)

    assert switched(streamed) == switched(memory)
    assert len(set(streamed)) == 20


def test_a_uniq_member_is_not_the_head_of_a_longer_run() -> None:
    # Asserting the difference keeps this honest about what is excluded, rather than passing by
    # accident if the two ever agree.
    free = "a,b,c,d,e,f,g,h,i,j"
    assert _group(20, "", free)[:12] != _group(12, "", free)


def test_a_whole_number_percent_holds_at_every_hundred_rows() -> None:
    config = tdc("en", seq("T", '<gen type="text" value="x,y,z" percent="50,30,20"/>'), ["T"])
    for k in (1, 3, 7):
        assert Counter(render(config, 100 * k, 2)) == {"x": 50 * k, "y": 30 * k, "z": 20 * k}


def test_a_plain_list_of_three_holds_at_every_300_rows() -> None:
    config = tdc("en", seq("T", '<gen type="text" value="p,q,r"/>'), ["T"])
    assert Counter(render(config, 600, 1)) == {"p": 200, "q": 200, "r": 200}


def test_a_mix_and_a_child_under_a_parent_hold_their_shares_over_whole_windows() -> None:
    config = tdc(
        "en",
        '<mix name="M" percent="30,70"><case><data>A</data></case><case><data>B</data></case>'
        "</mix>"
        + GENDER
        + seq("C", '<gen type="text" value="k,l" percent="25,75"/>', ' parent="G.a"'),
        ["M", "C"],
    )
    # G is a 50/30/20 deck, so 400 rows hold 200 of `a` — four whole windows of C's deck.
    lines = render(config, 400, 1)
    assert Counter(line.split("|")[0] for line in lines) == {"A": 120, "B": 280}
    children = Counter(v for v in (line.split("|")[1] for line in lines) if v != "")
    assert children == {"k": 50, "l": 150}


def _shared_pairs() -> tuple[dict[str, list[str]], list[str]]:
    document = json.loads((CASES / "deck-prefix.json").read_text(encoding="utf-8"))
    by_name = {c["name"]: c["expected"] for c in document["cases"]}
    pairs = [n[: -len("-at-8")] for n in by_name if n.endswith("-at-8")]
    return by_name, pairs


def test_the_shared_prefix_cases_hold_a_short_and_a_long_run_of_every_construct() -> None:
    by_name, pairs = _shared_pairs()
    assert len(pairs) >= 10
    for name in pairs:
        assert f"{name}-at-30" in by_name, name


@pytest.mark.parametrize("name", _shared_pairs()[1])
def test_the_8_row_shared_case_is_the_head_of_the_30_row_one(name: str) -> None:
    by_name, _ = _shared_pairs()
    short = by_name[f"{name}-at-8"]
    long = by_name[f"{name}-at-30"]
    assert len(short) == 8
    assert len(long) == 30
    assert long[:8] == short
