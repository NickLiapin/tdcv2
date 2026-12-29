"""What pyproject.toml alone cannot express: the two things a build makes and git does not carry.

The parser is generated from the grammar all five implementations share. The starter packs are
DATA, and they live in this repository once, under ``data/packs``. Committing a second copy of
either would guarantee the two drift, so both are made at build time instead — the same thing the
Gradle build does for the jar.
"""

from __future__ import annotations

import runpy
import shutil
import subprocess
import sys
from pathlib import Path

from setuptools import setup
from setuptools.command.build_py import build_py

HERE = Path(__file__).resolve().parent
PARSER = HERE / "src" / "tdcv2" / "parser" / "generated" / "TDCParser.py"
GENERATOR = HERE.parent / "scripts" / "generate-parsers.mjs"


def generate_parser() -> None:
    """Make the parser in a checkout, or stop the install and say what is missing.

    An install without it finishes quietly and every command then dies on
    ``No module named 'tdcv2.parser.generated'`` — far from the cause, and naming a module that
    is nowhere in the repository.
    """
    if not GENERATOR.is_file():
        return  # A source distribution: no grammar above it, and the parser already inside.

    node = shutil.which("node")
    if node is None:
        if PARSER.is_file():
            return
        reason = "Node.js was not found."
    else:
        # A no-op unless the grammar is newer than the parser.
        command = [node, str(GENERATOR), "--only", "python"]
        if subprocess.run(command, cwd=HERE.parent, check=False).returncode == 0:
            return
        reason = "The generator failed; its own output is above."

    raise SystemExit(
        "\n"
        f"tdcv2 cannot be installed from this checkout yet. {reason}\n"
        "\n"
        "The parser is not in git: it is generated from grammar/, and the generator needs "
        "Node.js.\n"
        "Install Node.js and repeat the command, or run it yourself from the repository root:\n"
        "\n"
        "    node scripts/generate-parsers.mjs --only python\n"
        "\n"
        "The published package needs none of this: pip install tdcv2\n"
    )


class BuildWithPacks(build_py):
    def run(self) -> None:
        script = HERE / "scripts" / "bundle_packs.py"
        if script.is_file() and (HERE.parent / "data" / "packs").is_dir():
            sys.argv = [str(script)]
            try:
                runpy.run_path(str(script), run_name="__main__")
            except SystemExit as exit_code:
                if exit_code.code:
                    raise
        super().run()


# Before `setup`, not inside `build_py`: setuptools lists the packages once, at the start, and a
# folder that appears later is left out of the wheel.
generate_parser()
setup(cmdclass={"build_py": BuildWithPacks})
