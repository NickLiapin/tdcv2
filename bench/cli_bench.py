"""Time the five PUBLISHED command lines on one machine, the same way.

The sibling harness (``bench.py``) times the library, single-threaded, which answers "do the
five implementations cost about the same to run". This one answers a different question, the one
a reader of the documentation actually has: *I installed tdcv2 — how long will my run take, and
how much memory will it want?* So it drives the command line each registry hands out, not the
checkout.

Fairness rules, all deliberate:

* The binaries come from the REGISTRIES, installed by this script into its own work directory.
  From this repository it reads the benchmark configs and the version number, nothing else,
  which is what makes the numbers reproducible by a stranger.
* The same config file, byte for byte, with only ``count`` and ``engine`` substituted. The engine
  is chosen IN THE CONFIG rather than on the command line, so every implementation is asked in
  the one way all five certainly understand.
* ``--now`` pinned, so a date generator cannot drift between runs, and ``--jobs 1`` where it is
  accepted: TypeScript is the only one that spreads a run across workers, and timing that
  against four single-threaded implementations would measure a feature rather than an engine.
* Wall clock and peak RSS both from ``/usr/bin/time``, so no implementation gets to measure
  itself with its own timer.
* Every output is hashed, and the hashes must agree across all five for a given tier. A speed
  number for a run that produced different data is worthless, so a mismatch fails the row rather
  than being reported.

    python3 cli_bench.py --tier small
    python3 cli_bench.py --tier all --repeats 3
    python3 cli_bench.py --only npm,pypi --version 0.6.0
    python3 cli_bench.py --only crates.io --command "crates.io=/path/to/tdcv2"

The first run installs, which for Rust means compiling and takes minutes; later runs find the
installs in the work directory. A registry whose toolchain is not on this machine is skipped, and
the run says so.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
import urllib.request
from collections.abc import Callable
from dataclasses import asdict, dataclass
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
#: Installs, generated configs and output. The default is this machine's own temporary folder.
DEFAULT_WORK = Path(tempfile.gettempdir()) / "tdc-cli-bench"

#: The clock every run reads, so `date` cannot drift between them.
NOW = "2026-01-15T12:00:00"

TIERS = {"small": 10_000, "medium": 200_000, "large": 2_000_000}

#: Which engines each config is worth asking, and why the sets differ.
#:
#: `customers` is an ordinary config: engine 1 holds whole columns in memory, engine 2 resolves a
#: row at a time. Engine 3 is absent because it would do exactly what engine 2 does here and the
#: router would send it back — a row measuring a redirect is not a measurement.
#:
#: `uniq` asks for combinations that repeat nowhere in the run, which is the constraint engine 3
#: exists for. Engine 2 is absent because it REFUSES this config outright — a whole-column
#: rearrangement is not answerable one row at a time — and that refusal is a documented behaviour
#: rather than a gap.
ENGINE_SETS = {"customers": (1, 2), "uniq": (1, 3)}


@dataclass(frozen=True)
class Registry:
    """One place `tdcv2` is published, and how to get it from there."""

    #: The program that has to be on PATH to install from it and, for some, to run it.
    needs: str
    #: What to run for version V installed under DIR, as (DIR, V) -> command.
    command: Callable[[Path, str], list[str]]
    #: The steps that put version V under DIR.
    install: Callable[[Path, str], list[list[str]]]


def jar(home: Path, version: str) -> Path:
    return home / f"tdcv2-{version}-cli.jar"


def bin_in(home: Path, version: str) -> list[str]:
    return [str(home / "bin" / "tdcv2")]


MAVEN = "https://repo1.maven.org/maven2/io/github/nickliapin/tdcv2"

#: How each published command line is installed and invoked. The argument shape is the only thing
#: that differs between them once they are there, which is itself worth showing.
REGISTRIES = {
    "npm": Registry(
        needs="npm",
        command=lambda home, _: [str(home / "node_modules" / ".bin" / "tdcv2")],
        install=lambda home, v: [["npm", "install", "--prefix", str(home), f"tdcv2@{v}"]],
    ),
    "pypi": Registry(
        needs=sys.executable,
        command=bin_in,
        install=lambda home, v: [
            [sys.executable, "-m", "venv", str(home)],
            [str(home / "bin" / "python"), "-m", "pip", "install", "--quiet", f"tdcv2=={v}"],
        ],
    ),
    "crates.io": Registry(
        needs="cargo",
        command=bin_in,
        install=lambda home, v: [
            ["cargo", "install", "tdcv2", "--version", v, "--root", str(home)],
        ],
    ),
    "nuget": Registry(
        needs="dotnet",
        command=lambda home, _: [str(home / "tdcv2")],
        install=lambda home, v: [
            ["dotnet", "tool", "install", "Tdcv2.Cli", "--version", v, "--tool-path", str(home)],
        ],
    ),
    # A jar is one file and Maven has no "install a command": it is downloaded.
    "maven": Registry(
        needs="java",
        command=lambda home, v: ["java", "-jar", str(jar(home, v))],
        install=lambda home, v: [["download", f"{MAVEN}/{v}/{jar(home, v).name}", str(jar(home, v))]],
    ),
}

#: `--jobs` exists in every help text, but only TypeScript acts on it. Passing it everywhere keeps
#: the command lines identical; pinning it to 1 is what makes the comparison a comparison.
COMMON_FLAGS = ["--now", NOW, "--jobs", "1"]


@dataclass(frozen=True)
class Row:
    config: str
    implementation: str
    tier: str
    rows: int
    engine: int
    seconds: float
    peak_rss_mb: float
    output_bytes: int
    digest: str
    #: Why this row has no numbers, when it has none. A run that dies for want of memory is the
    #: most interesting result on the page, so it is recorded rather than allowed to end the tier.
    failed: str = ""


def checkout_version() -> str:
    """The version this repository is at — published by the time anybody clones it."""
    return json.loads((REPO / "typescript" / "package.json").read_text())["version"]


def do(step: list[str]) -> None:
    """One install step. `download` is this script's own; everything else is a command."""
    print("  $", shlex.join(step), flush=True)
    if step[0] == "download":
        _, url, target = step
        # Through a second name, so a download that was cut short is never taken for the jar.
        partial = Path(f"{target}.part")
        with urllib.request.urlopen(url) as body, partial.open("wb") as f:
            shutil.copyfileobj(body, f)
        partial.rename(target)
        return
    subprocess.run(step, check=True)


def commands(only: list[str], given: dict[str, list[str]], version: str, work: Path) -> dict[str, list[str]]:
    """The command line of each registry asked for, installed first where it is not there yet."""
    found: dict[str, list[str]] = {}
    for name in only:
        if name in given:
            found[name] = given[name]
            continue
        registry = REGISTRIES[name]
        if shutil.which(registry.needs) is None:
            print(f"{name}: skipped, `{registry.needs}` is not on this machine", flush=True)
            continue
        home = work / "installs" / f"{name}-{version}"
        done = home / ".installed"
        if not done.exists():
            print(f"{name}: installing {version} into {home}", flush=True)
            home.mkdir(parents=True, exist_ok=True)
            try:
                for step in registry.install(home, version):
                    do(step)
            except (subprocess.CalledProcessError, OSError) as e:
                raise SystemExit(f"{name}: tdcv2 {version} was not installed — {e}") from None
            done.touch()
        found[name] = registry.command(home, version)
    if not found:
        raise SystemExit("nothing to measure")
    return found


def config_for(name: str, rows: int, engine: int, work: Path) -> Path:
    body = (HERE / "configs" / f"{name}.tdc").read_text()
    body = body.replace("__COUNT__", str(rows)).replace("__ENGINE__", str(engine))
    path = work / f"{name}-{rows}-e{engine}.tdc"
    path.write_text(body, encoding="utf-8")
    return path


#: BSD `time` (macOS) and GNU `time` (Linux) say the same two things in different words.
#: Each entry: the flag, the wall clock, the peak RSS, and how many of its units make a megabyte.
BSD_TIME = ("-l", r"([\d.]+)\s+real", r"(\d+)\s+maximum resident set size", 1024 * 1024)
GNU_TIME = (
    "-v",
    r"Elapsed \(wall clock\) time .*: ([\d:.]+)",
    r"Maximum resident set size \(kbytes\): (\d+)",
    1024,
)


def seconds_of(clock: str) -> float:
    """`12.34`, or GNU's `1:02.34` and `1:02:03`."""
    total = 0.0
    for part in clock.split(":"):
        total = total * 60 + float(part)
    return total


def measure(command: list[str], config: Path, out: Path) -> tuple[float, float]:
    """Wall seconds and peak RSS in MB, both read from /usr/bin/time."""
    flag, wall_line, rss_line, per_mb = BSD_TIME if sys.platform == "darwin" else GNU_TIME
    proc = subprocess.run(
        ["/usr/bin/time", flag, *command, str(config), "-o", str(out), *COMMON_FLAGS],
        capture_output=True,
        text=True,
    )
    if proc.returncode != 0:
        raise RuntimeError(f"{command[0]} exited {proc.returncode}:\n{proc.stderr[-2000:]}")

    wall = re.search(wall_line, proc.stderr)
    rss = re.search(rss_line, proc.stderr)
    if not wall or not rss:
        raise RuntimeError(f"could not read the timing out of:\n{proc.stderr[-2000:]}")
    return seconds_of(wall.group(1)), int(rss.group(1)) / per_mb


def digest(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()[:16]


def run(
    name: str, tier: str, repeats: int, command_lines: dict[str, list[str]], work: Path
) -> list[Row]:
    rows_wanted = TIERS[tier]
    results: list[Row] = []
    for engine in ENGINE_SETS[name]:
        config = config_for(name, rows_wanted, engine, work)
        for impl, command in command_lines.items():
            out = work / f"{name}-{impl}-{tier}-e{engine}.csv"
            best: tuple[float, float] | None = None
            failure = ""
            for _ in range(repeats):
                try:
                    seconds, rss = measure(command, config, out)
                except RuntimeError as e:
                    failure = str(e).splitlines()[0][:200]
                    break
                # The fastest of N: a slower run measured the machine's other work, not the engine.
                if best is None or seconds < best[0]:
                    best = (seconds, rss)

            if best is None:
                results.append(
                    Row(
                        name, impl, tier, rows_wanted, engine, 0.0, 0.0, 0, "",
                        failure or "no result",
                    )
                )
                print(f"  {impl:<10} e{engine}  FAILED — {results[-1].failed}", flush=True)
                continue

            results.append(
                Row(
                    config=name,
                    implementation=impl,
                    tier=tier,
                    rows=rows_wanted,
                    engine=engine,
                    seconds=round(best[0], 3),
                    peak_rss_mb=round(best[1], 1),
                    output_bytes=out.stat().st_size,
                    digest=digest(out),
                )
            )
            print(
                f"  {impl:<10} e{engine}  {best[0]:7.2f}s  {best[1]:8.1f} MB  {results[-1].digest}",
                flush=True,
            )
    return results


def check_agreement(results: list[Row]) -> None:
    """Every implementation must have produced the same bytes, or the timings mean nothing."""
    by_tier: dict[tuple[str, str, int], set[str]] = {}
    for r in results:
        if r.failed:
            continue
        by_tier.setdefault((r.config, r.tier, r.engine), set()).add(r.digest)
    for (config, tier, engine), digests in by_tier.items():
        if len(digests) != 1:
            raise SystemExit(
                f"{config} {tier} engine {engine}: implementations disagree — {sorted(digests)}"
            )
    print("\nevery implementation produced identical bytes, on every engine it ran")


def named_command(text: str) -> tuple[str, list[str]]:
    name, _, line = text.partition("=")
    if name not in REGISTRIES or not line:
        raise argparse.ArgumentTypeError(
            f'"{text}" — expected NAME=COMMAND, NAME being one of {", ".join(REGISTRIES)}'
        )
    return name, shlex.split(line)


def registry_list(text: str) -> list[str]:
    names = [n.strip() for n in text.split(",")]
    unknown = [n for n in names if n not in REGISTRIES]
    if unknown:
        raise argparse.ArgumentTypeError(
            f'"{unknown[0]}" is not one of {", ".join(REGISTRIES)}'
        )
    return names


def main() -> None:
    parser = argparse.ArgumentParser(description="Time the published tdcv2 command lines.")
    parser.add_argument("--tier", default="small", choices=[*TIERS, "all"])
    parser.add_argument("--config", default="customers", choices=[*ENGINE_SETS])
    parser.add_argument("--repeats", type=int, default=1, help="keep the fastest of N runs")
    parser.add_argument(
        "--only",
        type=registry_list,
        default=list(REGISTRIES),
        metavar="NAMES",
        help=f"which to time, comma-separated: {', '.join(REGISTRIES)} (default: all)",
    )
    parser.add_argument(
        "--version", default=None, help="the published version (default: this repository's)"
    )
    parser.add_argument(
        "--command",
        type=named_command,
        action="append",
        default=[],
        metavar="NAME=COMMAND",
        help="time this command instead of installing NAME; may be repeated",
    )
    parser.add_argument(
        "--work",
        type=Path,
        default=DEFAULT_WORK,
        help=f"where the installs and the output go (default: {DEFAULT_WORK})",
    )
    parser.add_argument(
        "--results",
        type=Path,
        default=HERE / "results",
        help="where the .json with the numbers goes (default: bench/results)",
    )
    args = parser.parse_args()

    if not Path("/usr/bin/time").exists():
        raise SystemExit("/usr/bin/time is not here; on Linux it is the package called `time`")
    work = args.work.resolve()
    work.mkdir(parents=True, exist_ok=True)
    args.results.mkdir(parents=True, exist_ok=True)
    version = args.version or checkout_version()
    command_lines = commands(args.only, dict(args.command), version, work)
    tiers = list(TIERS) if args.tier == "all" else [args.tier]

    results: list[Row] = []
    for tier in tiers:
        print(f"\n=== {args.config} {tier}: {TIERS[tier]:,} rows".replace(",", " "), flush=True)
        results.extend(run(args.config, tier, args.repeats, command_lines, work))

    check_agreement(results)
    out = args.results / f"cli-{args.config}-{'-'.join(tiers)}.json"
    out.write_text(json.dumps([asdict(r) for r in results], indent=2) + "\n")
    print(f"wrote {out}")


if __name__ == "__main__":
    main()
