"""The ``${{…}}`` written in a text, found in one pass."""

from __future__ import annotations

import time

from tdcv2.lib.references import references_in
from tdcv2.packs.dynamic_address import address_pieces


def _bodies(text: str) -> list[str]:
    return [r.body for r in references_in(text)]


def test_the_first_closing_brace_ends_a_reference():
    assert _bodies("a${{X}}b${{ Y | upper }}") == ["X", " Y | upper "]
    assert _bodies("${{a}b}}${{c}}") == ["c"]
    assert _bodies("${{a${{b}}") == ["a${{b"]
    assert _bodies("${{}}") == [""]
    assert _bodies("${{a} ${{b") == []
    assert _bodies("$${{é}}}") == ["é"]


def test_a_reference_knows_where_it_stands():
    assert references_in("ab${{X}}c") == [("X", 2, 8)]


def test_the_text_around_the_columns_of_an_address():
    assert address_pieces("person.${{Gender}}.firstName") == ["person.", ".firstName"]
    assert address_pieces("${{A}}${{B}}") == ["", "", ""]
    assert address_pieces("person.lastName") == ["person.lastName"]
    assert address_pieces("a.${{B") == ["a.${{B"]


def test_a_long_run_of_openings_is_read_once():
    """Reading on to the end of the text from every opening, this took minutes."""
    started = time.perf_counter()
    assert references_in("${{" * 200_000) == []
    assert references_in("${{a}" * 200_000) == []
    assert len(address_pieces("${{" * 200_000)) == 1
    assert time.perf_counter() - started < 5
