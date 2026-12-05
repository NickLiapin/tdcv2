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
from pathlib import Path

import pytest

from tdcv2.packs import DataPacks
from tdcv2.parser import facade
from tdcv2.validator import validate

REPO = Path(__file__).resolve().parents[2]
DIAGNOSTICS = REPO / "fixtures" / "cross-language" / "diagnostics"
TEXT = json.loads(
    (REPO / "fixtures" / "cross-language" / "diagnostic-text.json").read_text(encoding="utf-8")
)["cases"]

# The bundled packs and no data folder, as the reference's harness supplies them: the
# repository's own tdcv2.config.json would add data/packs as a place a relative src= is
# looked for, and every "Tried:" hint would name one path the reference never tried.
_PACKS = DataPacks.bundled()


def _load() -> list[tuple[str, dict]]:
    out = []
    for path in sorted(DIAGNOSTICS.glob("*.json")):
        document = json.loads(path.read_text(encoding="utf-8"))
        for case in document["cases"]:
            out.append((f"{path.name}/{case['name']}", case))
    return out


ALL = _load()


def _words(case: dict) -> list[dict]:
    """What this implementation says about the case, shaped as the fixture records it."""
    parsed = facade.parse(case["config"])
    if not parsed.ok:
        return []
    data_path = case.get("dataPath")
    base_dir = DIAGNOSTICS / data_path if data_path else None
    out = []
    for d in validate(parsed.tree, base_dir, _PACKS):
        entry = {"code": d.code, "message": d.message}
        if d.hint:
            entry["hint"] = d.hint
        if d.suggestion:
            entry["suggestion"] = d.suggestion
        out.append(entry)
    return out


def _expected(key: str, case: dict) -> list[dict]:
    """The recorded words, with the path placeholders replaced by this machine's paths."""
    data_path = case.get("dataPath")
    data = str(DIAGNOSTICS / data_path) if data_path else None
    cwd = os.getcwd()

    def plain(text: str) -> str:
        if data is not None:
            text = text.replace("{data}", data)
        return text.replace("{cwd}", cwd)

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
