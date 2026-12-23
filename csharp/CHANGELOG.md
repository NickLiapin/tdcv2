# Changelog — `Tdcv2` on NuGet

What changed for someone who installs this package (dotnet add package).

Engine-wide changes — anything that alters what a config produces — live in
[the repository's CHANGELOG](../CHANGELOG.md) and are true of all five
implementations at the same version number. This file carries what is specific to
this package: the assembly and its library API.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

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

## [0.5.2] — 2026-12-05

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#052--2026-12-05).

### Added

- `Tdc.WriteTo(Stream)` and `Tdc.WriteTo(TextWriter)` write the output to a stream
  or writer you own, record by record on the streaming engines, so memory stays flat
  however large the run is. Until now the only ways out were `ToString()`, which holds
  the whole output, and `WriteFile`. The stream gets the same UTF-8 bytes `WriteFile`
  puts in a file. If a row fails partway, the rows before it have already been
  written and flushed, and never a part of the failing row.
- `Tdc.Options.OnNote` (an `Action<string>`) receives a sentence meant for the person
  running the config. Today it is said once, when engine 3 hands a `<uniq>` group too
  tight for its bounded repair to the in-memory engine, whose memory grows with the row
  count. The library never prints it itself; `tdcv2` puts it on stderr as
  `tdcv2: note: …`. `Engines.Run` and `DiskEngine.Rows` take the same callback as an
  optional `onNote` parameter.

### Fixed

- `tdcv2 config.tdc` without `-o` used to build the whole output before printing any of
  it, so a large run piped on (`| gzip`) needed memory in proportion to its size: 215 MB
  at two million short rows, and `OutOfMemoryException` under a 64 MB heap limit. It now
  streams like `-o` does (68 MB). A run that fails partway has already printed every
  complete row before the failing one. Unicode on stdout is now the same UTF-8 the file
  gets, whatever the console's locale.
- `tdcv2 big.tdc | head` stops as soon as the reader has gone. It printed the lines asked
  for and exited 0, but went on generating the rest of the run for nobody: .NET's console
  stream drops writes to a closed pipe without a word. A pipe is now written through its
  descriptor, which reports the closed pipe; a file still goes through the console's stream,
  so `>>` and a shell group sharing stdout keep working.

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

## [0.4.0] — 2026-11-09

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#040--2026-11-09).
- **A run with `http` split across workers asks for each batch once.** The seams between workers
  fall on batch boundaries and no worker reads ahead past its own rows. Without an explicit worker count, a config that calls a service runs on one thread: splitting it on its own would send the service several requests at once.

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

### Added

- **`IRowSource.Has(column)`** — whether a column belongs to the run, built-ins such as
  `_count` included; the per-row assertion check needs it to tell a column from a bare word. A
  default interface member, so a source implemented outside the library keeps compiling.

### Fixed

- **`tdcv2` printed a .NET stack trace instead of a refusal.** The command line caught a list of
  exception types, and every class declared outside it escaped as an unhandled exception — a
  stack trace and exit code 134 where the other four print one line and exit 1. Measured on a
  `formula` inside a `<case>` (which now simply works — see the
  [engine changelog](../CHANGELOG.md#033--2026-09-29)), a date offset measured from a number, a
  running total over text, and every runtime refusal of `<compute>` (`<to_number>`,
  `<encode>`). The command line now catches any error, as the reference does, and the engine's
  own refusals — `ComputeError` among them — are `InvalidOperationException`s. Pinned in
  `cli.json` with the exact one-line stderr.

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#033--2026-09-29).

## [0.3.2] — 2026-09-22

### Fixed

- **The tool installed and then refused to start.** `Tdcv2.Cli` targets `net6.0`, and a .NET
  executable rolls forward only within its own major version unless it says otherwise — so
  `dotnet tool install --global Tdcv2.Cli` succeeded and `tdcv2` answered "You must install or
  update .NET to run this application" on any machine without a 6.x runtime. `RollForward` is
  now `LatestMajor`. The `Tdcv2` library was never affected: a `net6.0` library is consumable
  by a newer app as it is.

## [0.3.1] — 2026-09-21

### Changed

- Engine and `tdcv2 pack` changes only, shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#031--2026-09-21).

## [0.3.0] — 2026-09-01

### Added

- **A `<uniq>` group splits across threads.** The coordinator works the arrangement out once
  and hands it to the workers instead of each repeating the hunt. 21.4 s to 17.5 s on three
  million rows, same bytes.

- **Parquet reports too**, once per row group.

- **`--progress` counts a parallel run whole.** Every worker task reports the rows of
  its own range into its own slot, and the coordinator sums them for the file's percent.

- **`--progress`, and `Options.OnProgress`.** The command line writes
  `<output>.progress` beside the output — a small JSON object, rewritten in place
  about once a second, naming the phase and how far along it is. The library takes
  the same channel as a delegate: `new Tdc.Options { OnProgress = (phase, done, total) => ... }`.

- **One vocabulary for the finished run, in all five implementations.** The object a run
  hands back now answers to the same names everywhere, spelled each language's own way.
  Added `ToArray()`, `Iterate()` and `GetAt(index)`.

  Nothing is renamed and nothing is deprecated: `Rows()` and the `this[int]` indexer keep working exactly as before.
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
  fixture names. Its catch filter also listed neither `RepairNeeded` nor the named refusal,
  so a uniq refusal on engine 2 passed silently as "not this engine's work" — and a fixture
  that fails to parse now throws `XunitException`, so widening the filter cannot turn a
  broken fixture into a silent pass.

## [0.2.2] — 2026-08-15

### Changed

- Engine changes only, shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#022--2026-08-15).

## [0.2.1] — 2026-08-11

### Fixed

- **`check --brief` now keeps its promise for warnings.** Same cause as the Java port: the
  successful-parse path — where warnings live, since errors throw earlier — called the
  overload that defaults `brief` to false, so a warning came out through the full renderer
  rather than as one line. `--brief` is what an editor panel reads.

### Added

- **`HttpGen.SignRequest` and `HttpGen.ResolveSecret`** are public, for a caller driving the
  http generator through the library rather than a config. A test pins the signature to the
  value the other four implementations produce.

## [0.1.4] — 2026-08-03

### Added

- **A pack file that lands at no address is now named — TDC171.** A file carrying
  a `---` header whose path starts with no locale, country or `common`, and whose
  header does not say where it belongs, was dropped in silence; the author met it
  later as "unknown template path" about a file sitting in their own folder. Both
  halves are now reported. The scan stays lazy — it runs when a lookup has
  already missed, which is when the author is looking — so an ordinary run pays
  nothing for it.

- **`Tdcv2.Cli`, a second package: the command line.** `dotnet tool install -g
Tdcv2.Cli` puts `tdcv2` on your PATH, the same command the npm, pip and cargo
  packages already carry.

  It has to be a separate package. NuGet has no equivalent of npm's `bin`, so a
  tool is a package kind of its own and cannot be an extra file inside `Tdcv2`.
  Both go out together, at one version, from one tag — a command line one release
  behind the library it drives would be a puzzle nobody should have to solve.

  The tool bundles the library's assembly rather than depending on it, so the
  starter data packs ride along inside. `scripts/verify-tool.mjs` installs the
  built package into a directory outside the repository and compares a run with
  the TypeScript reference, because that is the only way to see data that is
  missing from an artefact but present a few directories up.

- **The memory preflight, `TDC200` and `TDC201`.** `Tdc.Preflight()` estimates
  what a run will cost in RAM before generating anything: a warning when it is a
  large share of the machine, a refusal when it cannot plausibly fit. The command
  line prints it and exits 1 on the refusal, as the other four implementations do.
  A config that will not fit now says so in a millisecond instead of taking
  minutes to say so by thrashing.

- **`Tdc.WriteFile(path, workers)` — one run written by several threads.** Every
  draw is keyed by seed, stream and row index, so a shard is a range of rows and
  needs no coordination with any other. The worker count therefore never changes
  the bytes, only how long they take; zero means "decide from the machine". It
  applies to the streaming engine only, and everything else writes on one thread.
  `WriteFile(path)` on its own is unchanged: still one thread.

- **`Engine` and `Mode` on `Tdc.Options`.** Name an engine outright (1 in memory,
  2 streaming, 3 exact on disk) or state the constraint and let the router pick.
  Either beats what `<env>` declared.

### Changed

- **One folder for downloaded packs, not three levels of near-duplicate names.**
  `tdcv2 pack add ru russia` used to leave `data/ru/packs/ru/…` and
  `data/russia/packs/countries/russia/…`, and appended a `dataPaths` entry per
  bundle — a hundred packs meant a hundred entries. Both extra levels belonged to
  the tooling rather than to the data: `<store>/<id>/` existed so removal could
  delete one folder, and `packs/` came out of the archive. They are gone. Every
  bundle now unpacks into ONE tree at its address path — `data/ru/…`,
  `data/countries/russia/…` — and the store is registered once.

  What each bundle owns is written down in `<store>/.tdcv2-installed.json`
  instead of implied by a folder name, so `pack remove` deletes exactly the paths
  that bundle brought and leaves the country beside it alone. The new
  `Tdcv2.Packs.PackStore` holds that bookkeeping, and `PackRegistry.Install` now
  answers with the file count and the paths rather than a folder to register.

  A store from an earlier version is moved to the new shape in place, by the
  first `tdcv2 pack` command of any kind, which also replaces the per-bundle
  `dataPaths` entries with the store and says on stderr what it moved. Nothing
  has to be downloaded again. If a path in the new layout is already taken the
  move is refused whole, with the collisions named, rather than half-done.

### Fixed

- **`tdcv2 --version` printed 0.1.0.** The number was a constant in the source
  that no release ever bumped, so it agreed with itself and with nothing else. It
  now comes from the assembly, which cannot drift from the package.

- **`--engine`, `--mode`, `--disk` and `--jobs` were parsed and then discarded.**
  Every one of them is now honoured: a named engine overrides the router, a mode
  sets the routing constraint, and `--jobs` splits the write. All four outrank
  `<env>` — a flag typed on this run is a more recent statement of intent than a
  line in the file.

- **A config the router sent to the streaming engine could be refused outright.**
  A running total, an env-level `<distinct>` over a `<mix>`, a pool reference
  under a parent: nothing in their shape says the streaming engine cannot build
  them, so the router sent them there and the refusal reached the user. The other
  four implementations fall back to the in-memory engine and render them. This
  one now does too — but only when the ROUTER chose. `engine="2"`, `--engine 2`
  and the older `mode="stream"` still refuse, because forcing an engine is a
  request to be told when it cannot do the job, and answering from a different
  engine would hide exactly that.

  A parallel write that fails now reports why. Every worker builds the same
  config, so they fail identically, and "a worker failed" was hiding the one
  sentence that explains the run.

- **`-o out.parquet` wrote text into a file named `.parquet`.** The writer was
  reachable only by calling `ParquetOutput` directly. The extension is the switch
  now, as it is in the reference and in the Java and Python ports: a `.parquet`
  target (in any case) gets the typed binary form, byte for byte what the
  reference writes for the same config and seed. Parquet is written by one thread
  whatever `--jobs` asks, because the file is a single framed container with a
  footer rather than a concatenation of pieces.

- **A syntax error underlined whatever started at its position.** The carets are
  measured off the source line — a value runs to its closing quote, an element to
  its closing tag — which is right for a validator complaint and wrong for the
  parser's, which names a character and says nothing about what ends. An unclosed
  `<data pair="…">` was underlined through the whole element, where the reference
  marks the one character. Positions and codes are unchanged; only the width is.

## [0.1.3] — 2026-08-02

The first release to NuGet. Everything below is what changed in this
implementation on the way there; the engine itself has been at parity with the
TypeScript reference since before it, held there by the shared fixtures under
`fixtures/cross-language/`.

### Added

- **The quick API** — one call, one value, no config file, answered from the same
  data packs a config draws on. See the binding's README for the shape it takes
  here.

### Fixed

- **The package shipped without any data at all.** It looked for packs beside the
  assembly and then walked up for `data/packs` — which works in a checkout and
  cannot work in `~/.nuget/packages`, where an installed package has nothing above
  it. The .nupkg held 6 files and none of them data, so `dotnet add package Tdcv2`
  produced an assembly that threw `no data packs found` on the first
  `type="template"`. All 775 tests were green: every test runs inside the
  repository.

  The starter set is embedded in the assembly now — the same `common`, `en` and
  USA the other four carry, under the same `tdc/packs/…` resource names the jar
  uses. The package is 384 KB. A folder on disk still wins, so a downloaded pack
  shadows it.

  `scripts/verify-package.mjs` is the guard: it packs the project, installs it
  into a console app OUTSIDE the repository, runs three pack-backed columns and
  compares them with the TypeScript reference. No in-repo test can see this class
  of bug.

- **Pack parameters now work.** A pack whose body declares
  `<sequence name="domain">` accepts `domain="…"` from the caller, and the
  engine replaces that sequence with the constant. This implementation refused
  the whole config with `TDC015`, so a `.tdc` file that ran under the
  TypeScript reference failed here.
