# Changelog — `tdcv2` on crates.io

What changed for someone who installs this package (cargo add).

Engine-wide changes — anything that alters what a config produces — live in
[the repository's CHANGELOG](../CHANGELOG.md) and are true of all five
implementations at the same version number. This file carries what is specific to
this package: the crate, its library API and its binary.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

## [0.8.0] — 2026-12-29

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#080--2026-12-29).

## [0.7.0] — 2026-12-23

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#070--2026-12-23).

### Fixed

- **A country address written in full failed in the Quick API**
  ([#58](https://github.com/NickLiapin/tdcv2/issues/58)): `country.usa.geo.city` was reported
  as unknown and only `usa.geo.city` worked. Both forms work now, for `country.` and `lang.`,
  as in TypeScript, Python and C#.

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

- `Options::on_note` takes a `tdc::NoteHook`, which is told what the person running a config
  should know beside the data. Today that is one sentence: an automatic run whose `<uniq>` is
  too tight for engine 3's bounded repair is going to engine 1, whose memory grows with the row
  count. The library never prints it; `tdcv2` writes it to stderr as `tdcv2: note: …`.

### Fixed

- `tdcv2 config.tdc` without `-o` used to build the whole output before printing it, so a
  large run piped on (`| gzip`) needed memory in proportion to its size: 612 MB at two
  million short rows. It now streams like `-o` does, at about 4 MB whatever the count. A run
  that fails partway has already printed every complete row before the failing one.
- Engine 3 streams too. Before, a run routed to it held the whole output even with `-o`:
  97 MB at 300 000 rows, against 4 MB on engine 2.
- `--engine 3` writing Parquet refused a `<uniq>` group too tight for it with the advice
  meant for the streaming engine, to run without `mode="stream"`, a setting the config never
  had. It now says what a text run says: engine 3 was asked for by name, so it refuses.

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
- **Listing the pack files of a project with its own packs is linear.** It compared every path
  with every earlier one. `--jobs` is still accepted and ignored — this build runs on one
  thread — and the guides now say so.

## [0.4.0] — 2026-11-09

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#040--2026-11-09).

## [0.3.7] — 2026-11-04

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#037--2026-11-04).

## [0.3.6] — 2026-10-25

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#036--2026-10-25).

### Fixed

- **`rust-version` now says 1.82, the oldest Rust that builds the crate.** It said 1.74, but
  the code calls `Option::is_none_or`, which Rust 1.82 stabilised. On Rust 1.74–1.81 the build
  therefore stopped on "use of unstable library feature `is_none_or`" instead of cargo's plain
  "requires rustc 1.82". Checked by building with 1.82.0 (passes) and 1.81.0 (fails on that
  method alone). The README and the installation pages say 1.82 as well. Nothing changes on
  1.82 or newer.

## [0.3.5] — 2026-10-17

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#035--2026-10-17).

## [0.3.4] — 2026-10-16

### Fixed

- **`check` listed an `<env>`'s complaints in a different order from the other four.** A share
  too small for one row (`TDC251`) was reported before a malformed `inject=` (`TDC021`); the
  reference reports the attribute first. Nothing was wrong in either list, but the five promise
  the same report in the same order, and a tool reading it should not have to sort. The order is
  the reference's now, which is also where the new `TDC309` (no `seed=`) takes its place.

### Changed

- The engine changes shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#034--2026-10-16).

## [0.3.3] — 2026-09-29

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

- **Parquet reports too**, once per row group.

- **A Parquet run holds neither the run nor the file.** Two things were being kept whole,
  and both are gone.

  The run was materialised before anything was encoded — every column, plus the text
  output a Parquet export never writes. `RowSource` could not be the way in, which is why
  there is now a `Cells` trait beside it: `RowSource` hands out `&str` borrowed from the
  run, so anything implementing it has to hold the run, while `Cells` asks for one owned
  value at a time and the engine answers without holding anything.

  The encoded file was kept too. The writer collected its pages into a `Vec` and returned
  the lot, under a comment claiming peak memory was one row group — the seam was real but
  it bounded the batch being built, not the output. It now writes each page to a sink and
  drops it, keeping only the row-group index the footer is made of.

  Measured, same bytes throughout:

  |       rows |   file |      peak memory |
  | ---------: | -----: | ---------------: |
  |  5,000,000 |  31 MB |  1.31 GB → 56 MB |
  | 20,000,000 | 125 MB | 155 MB → 28.8 MB |
  | 60,000,000 | 375 MB |      — → 29.7 MB |

  The last row is the point: the file tripled and the memory did not move. `to_parquet()`
  still returns the whole file, because that is what it is for.

- **A Parquet file is no longer built twice.** The writer's callback cannot report a bad
  cell, so a failure was swallowed and the WHOLE run converted a second time afterwards
  purely to find out what it had been — on every run, not only the failing ones. The error
  is now held aside and raised directly. Same bytes, same message, one pass: measured 14 s
  to 12 s on five million rows.

- **`--progress`, and `Options::on_progress`.** The command line writes
  `<output>.progress` beside the output — a small JSON object, rewritten in place
  about once a second, naming the phase and how far along it is. The library takes
  the same channel as a hook: `on_progress: Some(ProgressHook(Rc::new(|phase, done, total| ...)))`.

  Nothing here needs a parallel case, unlike the other four: this build accepts `--jobs`
  and ignores it, so every run is the single-threaded one the channel already reports on
  from end to end.

- **One vocabulary for the finished run, in all five implementations.** The object a run
  hands back now answers to the same names everywhere, spelled each language's own way.
  Added `to_array()`, `iterate()`, `get_at(index)` and `seed_info()`.

  Nothing is renamed and nothing is deprecated: `rows()`, `row()` and `seed()` keep working exactly as before.
  This library is meant to be used BESIDE the generator, so a reader following an example
  written in another language should not have to translate the method names.

  Guarded by `fixtures/cross-language/api.json`, which all five test suites read. There was
  no guard on this surface before, which is why it drifted at all — each choice was
  reasonable in its own language and wrong for a reader crossing between them.

## [0.2.2] — 2026-08-15

### Changed

- Engine changes only, shared by all five implementations — see the
  [engine changelog](../CHANGELOG.md#022--2026-08-15).

## [0.2.1] — 2026-08-11

### Fixed

- **`tdcv2 check` no longer calls the service.** In this implementation `Tdc::from_file` IS
  the finished run — every column materialised — so checking a config holding a
  `<gen type="http">` made a real request, from a command whose own help says it validates
  "without generating anything". Measured against a dead port, the other four printed
  `is valid` while this one reported a connection failure; a check in CI must not reach a
  production service. It now takes a `Plan`, which reads and validates without building
  rows. A genuinely broken config still fails — verified with TDC066 on a malformed `src`.

### Added

- **HMAC-SHA256 without a dependency**, for the `secret=` request signature. Written over
  the SHA-256 this crate already carried for the pack client, because the crate takes no
  dependencies and the construction is twenty lines once a hash exists. Three tests pin it:
  the value the other four implementations produce for the same inputs, and RFC 4231 cases
  2 and 6 — the short-key and over-long-key branches.

## [0.1.4] — 2026-08-03

### Changed

- **The pack store is one flat tree, and it keeps books.** `tdcv2 pack add ru`
  used to unpack to `<store>/ru/packs/ru/…` and add a `dataPaths` entry naming
  that folder; ten languages and a hundred countries meant three near-duplicate
  levels and a hundred data roots. A bundle now lands at its address path and
  nothing above it — `<store>/ru/…`, `<store>/countries/russia/…` — and the store
  itself is registered once, however many bundles go into it.

  What a folder name used to say is now written down in
  `<store>/.tdcv2-installed.json`: the paths each bundle owns, its version and
  its digest. `pack remove` deletes exactly those paths and prunes what they
  leave empty, so removing `russia` takes `countries/russia` and leaves
  `countries/usa` alone; `pack list` marks `✓ installed` from the same file, so a
  tree somebody unpacked by hand is not "installed" — nothing records what it
  owns, so nothing could remove it cleanly either. A dotfile because the store is
  a scan root and the loader skips ignored names, not unknown extensions.

  **A store written by an earlier tdcv2 is moved for you.** The first
  `tdcv2 pack` of any kind after the upgrade migrates it in place, drops the
  per-bundle `dataPaths` entries, registers the store instead, and says on stderr
  exactly what it did. Everything is planned before anything moves: on any
  collision it refuses having moved nothing and names the paths. Files that were
  in a bundle's folder but outside its `packs/` tree belong to no address and are
  left where they are. `pack --help` still runs before all of this, so it works on
  a machine where `init` never did.

  On the library side this is the new `packs::store` module — the record, what a
  bundle owns, the unpack plan and the migration, all decided without the wire.
  `Registry::install` returns an `Installation` (how many files, which paths) in
  place of the pack root it used to return; `registry::installed` and
  `registry::count_files` are gone, replaced by `store::installed_bundle_ids`;
  and `Bundle` carries the registry's optional `version`, which today's index
  does not declare and the store writes down anyway.

### Added

- **The memory estimate the other four already had — TDC200 and TDC201.** A run
  the machine cannot hold now says so in a millisecond instead of saying it in
  minutes by thrashing: `tdcv2 big.tdc` prints the estimate beside the machine's
  RAM and exits 1 without generating a byte. The constants, the wording and the
  two thresholds are the shared ones, so all five agree on which runs are refused.

  Total RAM is read from `/proc/meminfo` or `sysctl hw.memsize` — the same
  ask-the-system shape the pack downloader and the terminal-size probe use, and
  no new dependency. Where neither answers, nothing is claimed: being unable to
  measure a machine is not evidence that a run will not fit.

- **`Tdc::plan`, and `Plan::preflight` on what it returns.** The other four build
  their rows on first use and can be asked what a run will cost after the object
  exists; here a `Tdc` IS the finished run, which is what lets `text()` and
  `rows()` return values rather than results. So the question is asked one step
  earlier. `Tdc::new` is `plan()?.build()` and behaves exactly as before.

- **A pack file that lands at no address is now named — TDC171.** A file carrying
  a `---` header whose path starts with no locale, country or `common`, and whose
  header does not say where it belongs, was dropped in silence; the author met it
  later as "unknown template path" about a file sitting in their own folder. Both
  halves are now reported. The scan stays lazy — it runs when a lookup has
  already missed, which is when the author is looking.

### Fixed

- **A config drawing from a pack that declares its own shares produced different
  bytes here than in the other four.** The router never opened a pack, so such a
  config went to the streaming engine — which resolves a row at a time, computes
  the quota over that one row, and hands every row to the largest share. On
  `zh-cn.geo.streetName` the reference gives 600/200/150/50 over a thousand rows
  and this gave 1000/0/0/0, silently. The engine had its own cruder version of
  the same question, a text search for `percent=`; both now call one function.

- **A pack body opening with `<mix>` lost it.** `parse_pack_body` read only
  `<sequence>` children, so `${{s}}` reached the output as eight literal
  characters. `materialize_local` also had no arm for an inline mix, which its
  own comment had anticipated.

- **TDC229 was missing** — `${{Ref}}` where `Ref` draws a whole pool member. A
  shared fixture already expected it and passed anyway, because the diagnostics
  harness bucketed anything this implementation did not emit into "not ported
  yet". That tolerance is gone; 159 of 159 diagnostics match the reference, and
  removing it revealed nothing else.

- **The render harness checked 113 of the 130 shared engine-2 cases.**
  `engines.json` marks 17 as refused, and the harness dropped them rather than
  checking this implementation refuses them too. It asserts them now.

## [0.1.3] — 2026-08-02

The first release to crates.io. Everything below is what changed in this
implementation on the way there; the engine itself has been at parity with the
TypeScript reference since before it, held there by the shared fixtures under
`fixtures/cross-language/`.

### Added

- **The quick API** — one call, one value, no config file, answered from the same
  data packs a config draws on. See the binding's README for the shape it takes
  here.

### Fixed

- **The crate now carries data.** It found packs by walking up from the build
  directory looking for `data/packs` — which works in a checkout and cannot work
  in `~/.cargo/registry`, where a published crate has nothing above it. Packaged
  as it was, `cargo install tdcv2` produced a binary that answered every
  `type="template"` with "no data packs found". Every test was green, because
  every test runs inside the repository.

  The starter set is compiled in with `include_str!` now — 489 files, and the
  crate is 0.5 MB. `scripts/verify-crate.mjs` packages it, unpacks it OUTSIDE
  the repository, builds it there and compares the output against the TypeScript
  reference; it is the only check that can see this class of bug.

- **Pack parameters now work.** A pack whose body declares
  `<sequence name="domain">` accepts `domain="…"` from the caller, and the
  engine replaces that sequence with the constant. This implementation refused
  the whole config with `TDC015`, so a `.tdc` file that ran under the
  TypeScript reference failed here.
