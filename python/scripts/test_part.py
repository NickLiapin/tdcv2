"""Run one part of the test suite: ``python scripts/test_part.py 2/4``.

The suite is one long process and Windows starts processes slowly, so the Windows check gives
each of its machines a part. The parts are whole files, dealt out in turn; together they are the
suite.
"""

from __future__ import annotations

import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def main() -> int:
    part, parts = (int(n) for n in sys.argv[1].split("/"))
    files = sorted(str(f.relative_to(ROOT)) for f in (ROOT / "tests").glob("test_*.py"))
    mine = files[part - 1 :: parts]
    if not mine:
        print(f"no test files for part {part} of {parts}", file=sys.stderr)
        return 2
    return subprocess.call([sys.executable, "-m", "pytest", "-q", "--tb=short", *mine], cwd=ROOT)


if __name__ == "__main__":
    sys.exit(main())
