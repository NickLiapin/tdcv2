# Contributing to TDC

Thank you for your interest in TDC. This is a solo-maintained open-source project
currently in pre-release development (v1.0 in progress). External contributions
are welcome once v1.0 ships publicly.

Until then, this document captures the conventions that the maintainer (and
AI-assisted development) follows.

## Where to start

All prospective contributors — human or AI — should begin with the
[documentation](docs/), which covers every implemented feature, and with the
[CHANGELOG](CHANGELOG.md), which records what changed and why.

## Repository layout

```
tdcv2/
├── docs/                    The documentation, generated — read it here
│   ├── ru/, es/             The same pages in Russian and Spanish
│   └── img/                 Figures, shared by all three languages
├── webdoc/                  Its source: a Docusaurus site (en canonical, ru, es)
├── grammar/                 ANTLR4 grammar (TDCLexer.g4 + TDCParser.g4)
├── fixtures/                Regression test cases (+ cross-language/ vectors)
├── data/packs/              Locale-first data packs (word lists, locale data)
├── typescript/              TypeScript — the reference implementation
├── python/                  Python port  (library + CLI)
├── java/                    Java port    (library + CLI)
├── csharp/                  C# port      (library + CLI)
├── rust/                    Rust port    (library + CLI, no crate dependencies)
└── .github/                 CI workflows, and the images the README shows
```

`docs/` is generated from `webdoc/` and checked on every build, so the copy in the
repository and the site cannot drift apart. Edit `webdoc/`, then run
`npm --prefix webdoc run docs:export`.

**Starting from a fresh clone?** Each implementation's own README opens with a quick
start: what to install, how to build it, and one config to run:
[TypeScript](typescript/README.md) · [Python](python/README.md) ·
[Java](java/README.md) · [C#](csharp/README.md) · [Rust](rust/README.md).

To run the command line from a checkout, from the repository root (`npm ci` belongs there:
inside `typescript/` it fails, because the git hooks it installs live at the root):

```bash
npm ci
npm --workspace typescript run build
node typescript/dist/cli/main.js data/examples/01-starter.tdc -o out.csv
```

`data/examples/` holds the three configs `tdcv2 init` writes into a project. `init` itself
refuses at the repository root, which has a `tdcv2.config.json` of its own.

TypeScript is the reference. The other four are complete ports of it, held to it by
`fixtures/cross-language/`: shared cases, diagnostics with their exact wording, engine
comparisons, command-line behavior, and Parquet files pinned by SHA-256.

## Development principles

The full set of engineering standards is kept in the project's internal notes.
The non-negotiable highlights:

- **No source file exceeds 1000 lines.** Enforced by linters. Exceptions only
  for generated code and regression fixtures.
- **Every feature has tests.** Test-first or test-alongside. No tests → no merge.
- **Conventional Commits** for commit messages: `feat:`, `fix:`, `docs:`,
  `chore:`, `test:`, `refactor:`, `style:`, `perf:`.
- **TypeScript strict mode** for TS implementation; equivalent strictness for
  Python (mypy/pyright) and Java (Checkstyle + ErrorProne).
- **Bit-identical determinism** across language implementations. Same seed +
  same DSL file → same byte-for-byte output in TypeScript, Python, Java, C# and Rust.
- **Minimum external dependencies.** The TypeScript runtime dependencies are `antlr4ng`
  (parser runtime), `jsep` (expression parsing), `fflate` (zip, for data packs) and
  `@inquirer/prompts` (the `init` wizard). Everything else — PRNG, distributions, the
  Parquet writer, file I/O — uses the standard library. The Rust crate takes **no
  dependencies at all**: its lexer, parser, PNG decoder, DEFLATE, SHA-256, Thrift and
  Snappy are written out. A new dependency needs a documented justification in
  [`DEPENDENCIES.md`](DEPENDENCIES.md).
- **No direct commits to `main`.** All changes through pull requests, self-reviewed.
- **Update [CHANGELOG.md](CHANGELOG.md) and documentation** with each significant change.

## Cross-language coordination

TDC maintains five implementations from **one shared grammar**
(`grammar/TDCLexer.g4` + `grammar/TDCParser.g4`), parsed through ANTLR where the runtime
is available and by hand in Rust, which takes no dependencies. When modifying the DSL:

1. Grammar changes are applied to `grammar/` first.
2. Parsers for each language are regenerated from the updated grammar.
3. Engine-level changes are ported across all active implementations.
4. All regression fixtures must pass on all implementations.
5. Only then can the change land in `main`.

This discipline ensures that the project remains a single coherent tool
regardless of which language implementation the user consumes.

Step 4 has one command:

```bash
npm run parity
```

It runs every implementation's own suite in turn — TypeScript, Python, Rust, C#,
Java — and prints one line each. A toolchain you do not have installed is reported
as `MISSING` and fails the run rather than being skipped quietly, because "four of
five passed and the fifth never ran" is exactly the state this command exists to
catch. Pass `--allow-missing` when you knowingly lack one, or `--only rust,java`
to narrow it.

It is deliberately NOT part of `npm run check`: `check` is the everyday loop, and
a cold Cargo, Gradle and dotnet build turns seconds into minutes. CI runs the five
on every push instead (`.github/workflows/five-ways.yml`), so nothing regresses
between the times a person remembers to run it.

## Issue reporting

Until public release, issue tracking is internal. Post-release, please use
GitHub Issues with appropriate templates.

## Pull requests

Once contributions are opened:

- One focused change per PR.
- Descriptive title following Conventional Commits format.
- Description explaining **why** as well as **what**.
- Tests included.
- CHANGELOG entry added under `[Unreleased]`.
- All CI checks green.
- Documentation updated if user-visible behavior changed.

## Background

The project began as an idea in 2022, with a working prototype developed in 2022–2024 and
then paused. This repository is a full rewrite begun in April 2026, built on what the
prototype got right and wrong.

## License

By contributing, you agree that your contributions will be licensed under the
[MIT License](LICENSE).
