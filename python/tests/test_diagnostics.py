"""Every shared diagnostic case: the same config earns the same codes at the same positions.

Two implementations that disagree about which configs are acceptable are a portability bug even
when neither ever produced a wrong value, which is exactly what these fixtures are for. What each
diagnostic SAYS is held by ``test_diagnostic_text``, over the same cases.
"""

from __future__ import annotations

import pytest
from diagnostic_runs import cases, diagnose

ALL = [(f"{path.stem}/{case['name']}", case) for path, case in cases()]


@pytest.mark.parametrize("case", [c for _, c in ALL], ids=[name for name, _ in ALL])
def test_a_config_earns_the_diagnostics_the_reference_gives_it(case: dict) -> None:
    problems, diagnostics = diagnose(case["config"], case.get("dataPath"))
    if problems:
        # A parse error stops the run: there is no tree to validate, and the parser's own
        # complaint is the only honest thing to report.
        produced = [f"error PARSE {p.line}:{p.column}" for p in problems]
    else:
        produced = [d.signature() for d in diagnostics]
    assert produced == case["expected"], case["description"]
