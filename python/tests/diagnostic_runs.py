"""The shared diagnostic cases, each validated once per session.

Two tests read every case — ``test_diagnostics`` for the codes and positions, and
``test_diagnostic_text`` for the words — and both ask the same question of the same config. They
used to ask it twice, each with its own copy of the bundled packs, so every case was parsed and
validated twice and the pack index was built twice. The answer is the same either way; this keeps
one, and each test compares the part it is about.
"""

from __future__ import annotations

import json
from functools import cache
from pathlib import Path

from tdcv2.packs import DataPacks
from tdcv2.parser import facade
from tdcv2.validator import validate

REPO = Path(__file__).resolve().parents[2]
DIAGNOSTICS = REPO / "fixtures" / "cross-language" / "diagnostics"

# The bundled packs and no data folder, as the reference's harness supplies them: the
# repository's own tdcv2.config.json would add data/packs as a place a relative src= is
# looked for, and every "Tried:" hint would name one path the reference never tried.
PACKS = DataPacks.bundled()


def cases() -> list[tuple[Path, dict]]:
    """Every case, with the file it is recorded in, in the order the files are read."""
    out = []
    for path in sorted(DIAGNOSTICS.glob("*.json")):
        document = json.loads(path.read_text(encoding="utf-8"))
        out.extend((path, case) for case in document["cases"])
    return out


@cache
def diagnose(config: str, data_path: str | None) -> tuple[tuple, tuple]:
    """``(parse problems, diagnostics)`` for one config — the first empty unless it does not parse.

    A parse error stops the run: there is no tree to validate, and the parser's own complaint is
    the only honest thing to report. A case may need a real file on disk — TDC062 is about a CSV
    column that is not in the header — and ``dataPath`` names a folder beside the fixtures for it.
    """
    parsed = facade.parse(config)
    if not parsed.ok:
        return tuple(parsed.problems), ()
    base_dir = DIAGNOSTICS / data_path if data_path else None
    return (), tuple(validate(parsed.tree, base_dir, PACKS))
