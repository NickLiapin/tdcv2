"""A parsed pack body is reused only for the SAME body.

The in-memory engine parses a pack generator's body once and keeps it. Keyed by the address as
written, ``person.male.fullName`` under ``hu`` and the same address under ``es`` shared one entry,
so whichever locale a process loaded first answered for both: Spanish names came back Hungarian,
and only when something else had run before. The answer must not depend on what the process did
earlier, so it is compared with a fresh process.
"""

from __future__ import annotations

import subprocess
import sys

from tdcv2 import TDC


def _config(locale: str) -> str:
    return (
        f'<tdc><env count="5" seed="cache" local="{locale}" mode="memory"><sequence name="N">'
        '<gen type="template" value="person.male.fullName"/></sequence></env>'
        "<block><line><data>${{N}}</data></line></block></tdc>"
    )


def test_a_relative_address_reads_its_own_locales_body_after_another_was_loaded() -> None:
    fresh = subprocess.run(
        [
            sys.executable,
            "-c",
            "import sys; from tdcv2 import TDC; "
            "sys.stdout.write(TDC(config_string=sys.argv[1]).to_string())",
            _config("es"),
        ],
        capture_output=True,
        text=True,
        check=True,
    ).stdout

    TDC(config_string=_config("hu")).to_string()
    assert TDC(config_string=_config("es")).to_string() == fresh
