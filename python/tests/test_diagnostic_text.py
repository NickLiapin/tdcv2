"""Every shared diagnostic case: the same config earns the same WORDS, in the same order.

``test_diagnostics`` holds the codes and the positions; this holds what each diagnostic says —
the message, the hint and the did-you-mean — word for word, against ``diagnostic-text.json``.
The words were once left out of the contract, and the implementations drifted apart one sentence
at a time: a hint listing other names, a suggestion missing, the same list sorted two ways.

A config that does not parse has no entry to compare: the parser runtime each language links
words a syntax error its own way, so only its position is shared.
"""

from __future__ import annotations

import json
import os
import sys

import pytest
from diagnostic_runs import DIAGNOSTICS, REPO, cases, diagnose

TEXT = json.loads(
    (REPO / "fixtures" / "cross-language" / "diagnostic-text.json").read_text(encoding="utf-8")
)["cases"]

ALL = [(f"{path.name}/{case['name']}", case) for path, case in cases()]


def _words(case: dict) -> list[dict]:
    """What this implementation says about the case, shaped as the fixture records it."""
    problems, diagnostics = diagnose(case["config"], case.get("dataPath"))
    if problems:
        return []
    out = []
    for d in diagnostics:
        entry = {"code": d.code, "message": d.message}
        if d.hint:
            entry["hint"] = d.hint
        if d.suggestion:
            entry["suggestion"] = d.suggestion
        out.append({k: _slashes(v) for k, v in entry.items()})
    return out


def _slashes(text: str) -> str:
    """A path in the words, written on Windows as the other systems write it."""
    return text.replace("\\", "/") if sys.platform == "win32" else text


def _expected(key: str, case: dict) -> list[dict]:
    """The recorded words, with the path placeholders replaced by this machine's paths."""
    data_path = case.get("dataPath")
    data = str(DIAGNOSTICS / data_path) if data_path else None
    cwd = os.getcwd()

    def plain(text: str) -> str:
        if data is not None:
            text = text.replace("{data}", data)
        return _slashes(text.replace("{cwd}", cwd))

    return [{k: plain(v) if k != "code" else v for k, v in d.items()} for d in TEXT[key]]


def test_every_case_has_recorded_words() -> None:
    keys = [key for key, _ in ALL]
    missing = [key for key in keys if key not in TEXT]
    stale = [key for key in TEXT if key not in set(keys)]
    assert not missing and not stale, f"missing: {missing}\nstale: {stale}"


@pytest.mark.parametrize("key,case", ALL, ids=[key for key, _ in ALL])
def test_a_config_earns_the_words_the_reference_gives_it(key: str, case: dict) -> None:
    expected = _expected(key, case)
    actual = _words(case)
    assert actual == expected, (
        f"{key}\n  expected: {json.dumps(expected, ensure_ascii=False)}\n"
        f"  actual:   {json.dumps(actual, ensure_ascii=False)}"
    )
