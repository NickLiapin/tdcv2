<a name="top"></a>

**English** · [Русский](../ru/bindings/rust.md#top) · [Español](../es/bindings/rust.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/bindings/rust)**

← Previous: [C#](./csharp.md#top) · **[Contents](../README.md#top)** · Next: [The same names everywhere](./same-names.md#top) →

---

# Rust

The crate reads the **same `.tdc` config** and, for the same seed, produces the **same
output** as the TypeScript, Python, Java and C# implementations — byte for byte, on all
three engines and in Parquet.

One crate, library and command line together.

## Getting it

> [!TIP]
> **On crates.io — version 0.8.0**
>
>
> ```bash
> cargo add tdcv2      # as a dependency
> cargo install tdcv2  # as a command
> ```
>
> The crate takes **no dependencies**, and the starter data packs are compiled into the
> binary, so an installed crate needs nothing else on disk. See
> [Installation](../getting-started/installation.md#top).

## Using it

```rust
use tdcv2::Tdc;

let data = Tdc::from_file("users.tdc")?;
println!("{data}");

for row in data.rows() {
    println!("{:?}", row.get("Gender"));
}

data.write_file("users.csv")?;
```

## Rows, not strings

A row is the reason to use the library rather than the command line. A test that asserts
on `row.get("Gender")` says what it means; the same test parsing CSV back out of a string
spends most of its lines on the parsing.

Text output and row output read the same generated values, so the two can never disagree.
The row view ignores `<block>` and the text wrappers entirely — those describe a file
format, and a row has no format.

```rust
use tdcv2::{Options, Tdc};

let data = Tdc::new(Options {
    config_file: Some("users.tdc".into()),
    count: Some(100),                 // overrides what <env> declared
    seed: Some("test".into()),        // pins the run
    ..Options::default()
})?;

let first = data.row(0).unwrap();
println!("{:?}", first.get("Address.city"));   // a compound's field
println!("{:?}", first.nested()["Address"]);   // or the whole address at once
```

A sequence that does not apply to a row returns `None`, never `Some("")`. A column
declared `parent="Gender.Male"` has no value on a female row, and a blank would claim it
had one that happened to be empty.

## Options

|                                 |                                                                        |
| ------------------------------- | ---------------------------------------------------------------------- |
| `config_file` / `config_string` | Exactly one of the two                                                 |
| `count`, `seed`, `locale`       | Override what `<env>` declared                                         |
| `engine`                        | Force engine 1, 2 or 3 instead of letting the config route             |
| `now_millis`                    | Pin the clock, so a test asserting on a date does not expire overnight |
| `packs_dir`, `data_paths`       | Where packs and `@data/…` sources are found                            |
| `base_dir`                      | The folder the config belongs to: a relative `src=` is read from it, and the project's `tdcv2.config.json` is looked for from it. Without it, the folder of the config file, or the working directory |

## A run bigger than memory

A `Tdc` is the finished run: `Tdc::new` and `Tdc::from_file` build every row and hold it in
memory, and `rows()` walks what is already there. To write a file without holding the run,
start from a plan:

```rust
use std::path::Path;
use tdcv2::{Options, Tdc};

let plan = Tdc::plan(Options {
    config_file: Some("users.tdc".into()),
    ..Options::default()
})?;

if let Some(warning) = plan.preflight(false) {
    eprintln!("{}", warning.message);
}
if !plan.write_streaming(Path::new("users.csv"))? {
    plan.build()?.write_file("users.csv")?;
}
```

`write_streaming` holds one row at a time. It returns `false` when the run cannot be streamed —
a Parquet file, or a config that runs in memory — and the last line then builds it. `preflight`
takes one argument, whether the whole output will be held as one string. Asked of the plan it
answers before anything is built; asked of a `Tdc`, after. The `tdcv2` command streams by itself.

## Refused configs and warnings

A refused config comes back as `TdcError::Refused`, which carries the diagnostics **and**
the source they point into — so a caller can render the offending line rather than only
quote the message. `diagnostics()` on a successful run carries what the config was warned
about but not refused for. `seed()` reports whether the seed was generated: an unseeded
run is not reproducible, which is almost never what was wanted.

## One value, without a config

`Quick` draws a single value from the same data packs a config reads — no file, no
`<env>`, one call:

```rust
use tdcv2::quick::Quick;

let mut tdc = Quick::new();

tdc.get("person.lastName")?;          // Harris
tdc.get("usa.finance.aba_routing")?;  // 229939949, with its real check digit
tdc.many("person.lastName", 5)?;      // five of them
Quick::seeded("demo").locale("ru").get("person.lastName")?;  // pinned and in Russian
```

The last line reads the Russian pack, which you install first: `tdcv2 pack add ru`.

The address is a string here, where TypeScript, Python and C# walk it as members.
The member shape needs one generated function per address, and a generated surface
could only cover the packs compiled into the binary — while most packs arrive at run
time, and `get("ru.person.lastName")` works the moment the download finishes. [One
value at a time](../getting-started/quick-api.md#top) is the whole surface.

## No dependencies

The crate depends on nothing. Its lexer and parser are written by hand against the shared
grammar; so are the PRNG, the DEFLATE decompressor, SHA-256, the Thrift and Snappy
encoders behind the Parquet writer, and the PNG decoder that reads a
[drawing](../generators/pattern.md#top) into a curve.

That is not minimalism for its own sake. Every one of those has to produce the same bytes
as the other four implementations, and a crate that fixed a rounding rule or a hash in a
minor release would break the guarantee this project is built on without changing a line
of TDC.

The one exception is HTTPS, which needs a TLS stack nobody should hand-write. `tdcv2 pack`
and [`<gen type="http">`](../generators/http.md#top) run **curl** as a child process. If it is
missing, `tdcv2 pack` says so and lists how to install it on each platform; a config with an
`http` generator stops and says that there is no curl on the PATH. Everything else — generating data, reading local packs, every output format — works
without it.

## The same names in every language

The object a run hands back answers to the same names in all five packages, spelled
each language's own way. [The table is here](same-names.md#top), and the test suites
check it rather than take it on trust.

## Requirements

Rust **1.82** or newer.

---

← Previous: [C#](./csharp.md#top) · **[Contents](../README.md#top)** · Next: [The same names everywhere](./same-names.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/bindings/rust)**
