# Changelog — `tdcv2` on PyPI

What changed for someone who runs `pip install tdcv2`.

Engine-wide changes — anything that alters what a config produces — live in
[the repository's CHANGELOG](../CHANGELOG.md) and are true of all five
implementations at the same version number. This file carries what is specific to
the Python package: its API surface, its command line, its landing page.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

## [0.8.0] — 2026-12-29

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#080--2026-12-29).

### Fixed

- **On Windows every config was refused** with `error[TDC201]: estimated memory need … exceeds
this machine's RAM (0 B)`. The size of the memory is now asked the way Windows answers it, and
  where it stays unknown nothing is refused over it.
- **An install from a checkout could not run**
  ([#81](https://github.com/NickLiapin/tdcv2/issues/81)). `pip install -e .` finished without a
  word, and every command then stopped with `No module named 'tdcv2.parser.generated'`;
  `pip install .` failed on a missing `antlr4`. The install now generates the parser itself. The
  generator needs Node.js, and without it the install stops and says so. The published package
  carries the parser and never needed any of this.

## [0.7.0] — 2026-12-23

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#070--2026-12-23).

## [0.6.0] — 2026-12-16

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#060--2026-12-16).

## [0.5.3] — 2026-12-06

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#053--2026-12-06).
- `write_file(workers=…)` splits a config with an `<assert each="…">` across processes
  too. A failing row raises `AssertionFailedError` with the text a single process gives,
  naming the same row. Any other failure in a worker names only the earliest range that
  failed, not every one.

## [0.5.2] — 2026-12-05

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#052--2026-12-05).

### Added

- `TDC.write_to(stream)` writes the run to an open text stream (`sys.stdout`, an
  `io.StringIO`) as it is produced, in batches, so memory stays flat however long
  the run is.
- `TDC(..., on_note=callable)` receives a sentence meant for the person running the
  config. Today there is one: a `<uniq>` group too tight for engine 3's bounded
  repair, on a run that named no engine, goes to engine 1, whose memory grows with
  the row count. Called at most once per run; the library never prints it, and
  `tdcv2` writes it to stderr as `tdcv2: note: …`.

### Fixed

- A `<uniq>` group too tight for engine 3's repair, written with `-o` past the
  size where the run splits across processes (100,000 rows), failed with advice
  meant for engine 2 (`run without mode="stream"`). It now runs on engine 1 in one
  process, as the same config does below that size, and says so once. Under
  `--engine 3` it refuses in the same words as a run that does not split.

- `tdcv2 config.tdc` without `-o` used to build the whole output as one string
  before printing any of it, so a large run piped on (`| gzip`) needed memory in
  proportion to its size. It now streams like `-o` does. A run that fails partway
  has already printed every complete row before the failing one, as the other
  implementations do.

## [0.5.1] — 2026-12-03

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#051--2026-12-03).

## [0.5.0] — 2026-11-25

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#050--2026-11-25).

## [0.4.1] — 2026-11-19

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#041--2026-11-19).
- **The command line splits a large run across processes without `--jobs`.** One process per
  core bar one for a splittable run of 100,000 rows or more, cut to half the machine's memory;
  a config that calls a service stays on one process. The library's `write_file()` keeps its
  default of one process. 500,000 rows of two regex columns: 49 s → 7.5 s, same bytes.
- **Listing the pack files of a project with its own packs is linear.** It compared every path
  with every earlier one: five seconds of CPU with one `--data-path`.

## [0.4.0] — 2026-11-09

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#040--2026-11-09).
- **A run with `http` split across workers asks for each batch once.** The seams between workers
  fall on batch boundaries and no worker reads ahead past its own rows. Splitting stays opt-in: `workers=None` is one process.

### Fixed

- **`uses_http()` finds an `http` generator anywhere** — in a `<mix>` or `<switch>` case, an `if=`
  branch, a part. It looked at sequences and fields only, so a config calling a service from a
  case answered `false`.

## [0.3.7] — 2026-11-04

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#037--2026-11-04).

## [0.3.6] — 2026-10-25

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#036--2026-10-25).

## [0.3.5] — 2026-10-17

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#035--2026-10-17).

## [0.3.4] — 2026-10-16

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#034--2026-10-16).

## [0.3.3] — 2026-09-29

### Fixed

- **`tdcv2` printed a Python traceback instead of a one-line refusal.** A date offset measured
  from a column that is not a date, and a running total over text, raised errors declared outside
  the types the command line caught — some fifty lines of traceback where the other four print
  `tdcv2: …` on one line. Both error classes are `ValueError`s now, and the command line catches
  any error the way the reference does, so the next class declared in the wrong place cannot slip
  through the same way. Pinned in `cli.json` with the exact one-line stderr.

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#033--2026-09-29).

## [0.3.2] — 2026-09-22

### Changed

- Nothing for this package: the release fixes how the C# command line declares its
  runtime — see the [engine changelog](../CHANGELOG.md#032--2026-09-22).

## [0.3.1] — 2026-09-21

### Changed

- Engine and `tdcv2 pack` changes only, shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#031--2026-09-21).

## [0.3.0] — 2026-09-01

### Added

- **A `<uniq>` group splits across processes.** The parent works the arrangement out once
  and puts it in the job file; each shard applies it instead of repeating the hunt. 184 s to
  109 s on three million rows, same bytes.

- **Parquet reports too**, once per row group.

- **`--progress` counts a parallel run whole.** Workers are separate processes here, so
  each shard keeps its row count in one small file and the parent adds them up on a
  watcher thread — beside the pipe reading, never instead of it.

- **`--progress`, and `on_progress=` on `TDC`.** The command line writes
  `<output>.progress` beside the output — a small JSON object, rewritten in place
  about once a second, naming the phase and how far along it is. The library takes
  the same channel as a callback: `TDC(config, on_progress=lambda phase, done, total: ...)`.

- **One vocabulary for the finished run, in all five implementations.** The object a run
  hands back now answers to the same names everywhere, spelled each language's own way.
  Added `to_string()`, `to_array()`, `get_at(index)` and `iterate()`.

  Nothing is renamed and nothing is deprecated: `str(tdc)`, `to_list()` and `rows()` keep working exactly as before.
  This library is meant to be used BESIDE the generator, so a reader following an example
  written in another language should not have to translate the method names.

  Guarded by `fixtures/cross-language/api.json`, which all five test suites read. There was
  no guard on this surface before, which is why it drifted at all — each choice was
  reasonable in its own language and wrong for a reader crossing between them.

### Fixed

- **The engines test suite entered engine 3 through the wrong door.** The shared fixture
  `engines.json` records what an engine does when asked for BY NAME — for engine 3, refusing
  a `<uniq>` too tight for its bounded repair instead of quietly handing the run to the
  in-memory engine. The suite called the disk builder directly with `named` left at its
  default, so all 319 shared cases were exercising the fallback rather than the engine the
  fixture names, and the named refusal had no test at all. The harness now passes
  `named=True`, the way the fixture was generated.

## [0.2.2] — 2026-08-15

### Fixed

- **The published wheel could not be imported at all.** 0.1.7, 0.2.0 and 0.2.1 each
  shipped without the generated ANTLR parser, so `import tdcv2` raised
  `ModuleNotFoundError: No module named 'tdcv2.parser.generated'` — and without the
  starter data packs, so `type="template"` would have had nothing to draw from even had
  it imported. Both directories are produced by scripts and ignored by git; the publish
  job checked out clean and built immediately, carrying neither. The recipe now runs in
  the job, and `python/scripts/verify-wheel.mjs` proves it end to end from `git archive
HEAD` — build the wheel, install it into a fresh virtualenv, import it, generate from
  a pack address — so a wheel that cannot be used cannot be uploaded. It is part of
  `scripts/verify-artefacts.mjs`, which every release runs.

  If you installed 0.1.7, 0.2.0 or 0.2.1, upgrade. 0.1.4 was the last working release.

## [0.2.1] — 2026-08-11

Nothing changed in the PyPI package itself: no API was added, removed or renamed, the
command line takes the same arguments, and the wheel carries the same data. What this
version does change is what a config PRODUCES — `<gen type="pattern">` in particular —
and that is written up in [the repository's CHANGELOG](../CHANGELOG.md), where it is true
of all five implementations at once.

The line is here rather than absent because silence and "nothing to report" look the same
in a changelog, and only one of them is an answer.

## [0.1.4] — 2026-08-03

### Changed

- **One folder for downloaded packs, not three levels of near-duplicate names.**
  `tdcv2 pack add ru russia` used to leave `data/ru/packs/ru/…` and
  `data/russia/packs/countries/russia/…`, and appended a `dataPaths` entry per
  bundle — a hundred packs meant a hundred entries. Both extra levels belonged
  to the tooling rather than to the data: `<store>/<id>/` existed so removal
  could delete one folder, and `packs/` came out of the archive. They are gone.
  Every bundle now unpacks into ONE tree at its address path — `data/ru/…`,
  `data/countries/russia/…` — and the store is registered once. `DataPacks.install`
  writes the same single entry.

  What each bundle owns is written down in `<store>/.tdcv2-installed.json`
  instead of implied by a folder name, so `pack remove` deletes exactly the
  paths that bundle brought and leaves the country beside it alone.

  A store from an earlier version is moved to the new shape in place, by the
  first `tdcv2 pack` command of any kind, which also replaces the per-bundle
  `dataPaths` entries with the store and says on stderr what it moved. Nothing
  has to be downloaded again. If a path in the new layout is already taken the
  move is refused whole, with the collisions named, rather than half-done.

### Added

- **A pack file that lands at no address is now named — TDC171.** A file carrying
  a `---` header whose path starts with no locale, country or `common`, and whose
  header does not say where it belongs, was dropped in silence; the author met it
  later as "unknown template path" about a file sitting in their own folder. Both
  halves are now reported. The scan stays lazy — it runs when a lookup has
  already missed, which is when the author is looking — so an ordinary run pays
  nothing for it.

## [0.1.3] — 2026-08-02

### Added

- **The quick API** — `from tdcv2 import tdc`, then `tdc.person.lastName()`. One
  call, one value, no config file. It existed only in the TypeScript
  implementation, so the npm landing page showed a way of working this package
  could not do.

  ```python
  from tdcv2 import tdc

  tdc.person.male.firstName()      # Robert
  tdc.country.usa.docs.ssn()       # 699209702 — with its real check digits
  tdc.person.lastName.many(5)      # five of them
  tdc.gen.number("18..80")         # '66'
  ```

  The segments are camelCase because they are the names the data already has, not
  names this library chose: a dot in the code is a dot in the address, the same
  address a config writes. The same seed gives the same value here and in the
  other four implementations, and a shared fixture holds it there.

- **`DataPacks.addresses()`** — every address the packs can answer to.

### Fixed

- **Pack parameters now work.** A pack whose body declares
  `<sequence name="domain">` accepts `domain="…"` from the caller, and the engine
  replaces that sequence with the constant. This package refused the whole config
  with `TDC015`, so a `.tdc` file that ran under the TypeScript implementation
  failed here.

## [0.1.2] — 2026-08-02

First release to PyPI. The engine, all three of its engines and the router, the
CLI (`generate`, `init`, `pack`, `check`, `format`), the library API, Parquet
output and multiprocess runs, with a starter set of data packs and the rest
downloadable from the shared registry.

### Fixed

- **`tdcv2 --version` reported a hand-written constant** that agreed with nothing
  but itself, so bumping `pyproject.toml` would have left the command reporting
  the old number in silence. It reads the installed distribution's metadata now.

### Changed

- **The README is a landing page rather than a checkout guide.** PyPI renders it
  as the project's front page, and it opened with `node
scripts/generate-parsers.mjs` and an editable install — instructions for
  someone who cloned the repository, shown to someone who just ran
  `pip install`. Its relative links to `../docs/` would have 404'd there as well.
- **Package metadata written for discovery**: description, 25 keywords, trove
  classifiers, and project URLs for the documentation, the source and the
  changelog.
