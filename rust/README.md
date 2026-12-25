# TDC — The Data Constructor

A synthetic test-data generator. The fields in a row agree with each other, shares are
exact, and every run gives the same file. Describe the rows in a short config, and get CSV,
JSON, SQL, HL7, Parquet, or any text format you define. TDC ships in five languages:
TypeScript, Python, Java, C#, and Rust. This crate is the Rust one, as a library and a
command line.

TDC is for test fixtures, demo databases, load tests, and training data: anywhere a row of
random values that contradict each other is worse than no data at all.

[Documentation](https://nickliapin.github.io/tdcv2/docs/intro) ·
[Source](https://github.com/NickLiapin/tdcv2) ·
[Changelog](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md)

## Install

```bash
cargo install tdcv2   # the tdcv2 command
cargo add tdcv2       # the library, in your own project
```

You need Rust 1.82 or newer, from [rustup.rs](https://rustup.rs). Nothing else: the crate
has no dependencies at all.

TDC is at 0.x. A new version can change the values a seed produces, and the
[changelog](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md) says when it does
and what to do about it.

## Three steps: start the way you would with Faker, go further when you need to

It is one engine and one set of data. What changes is how much you describe before you get
an answer. You can stop at the first step.

### 1. One value, no config, like Faker

Name an address, and get a string:

```rust
use tdcv2::quick::Quick;

let mut tdc = Quick::new();
tdc.get("person.lastName")?; // a different surname on every run

// …or pin a seed, and the same values come back every time:
let mut demo = Quick::seeded("demo");

demo.get("person.lastName")?; // "Harris"
demo.get("person.female.firstName")?; // "Crystal"
demo.get("usa.geo.city")?; // "Lincoln"
demo.get("commerce.department")?; // "Furniture"
demo.gen("number", &[("value", "18..80")])?; // "66"
demo.many("person.lastName", 3)?; // ["Hall", "Matthews", "Mathews"]
```

There is no config and no file to write: the data ships with the crate. A seed gives the
same values in all five languages, so a test that fails on generated data fails the same way
when you run it again.
[Quick API](https://nickliapin.github.io/tdcv2/docs/getting-started/quick-api) covers the
rest of this step.

### 2. A config, when fields must agree

Once two fields have to match, such as a name and a gender or a city and its country,
separate calls are not enough. Describe the whole row instead. `customers.tdc` looks like
XML but is TDC's own format:

```xml
<tdc>
  <env count="1000" seed="acme">
    <before><line><data>id,name,email,gender,plan</data></line></before>

    <sequence name="Id"><gen type="increment" value="1"/></sequence>
    <sequence name="Gender"><gen type="text" value="Female,Male" percent="60,40"/></sequence>
    <switch name="First" on="Gender">
      <case is="Female"><gen type="template" value="person.female.firstName"/></case>
      <case is="Male"><gen type="template" value="person.male.firstName"/></case>
    </switch>
    <sequence name="Last"><gen type="template" value="person.lastName"/></sequence>
    <sequence name="Plan"><gen type="text" value="free,pro" percent="80,20"/></sequence>
  </env>
  <block>
    <line>
      <data>${{Id}},${{First}} ${{Last}},</data>
      <data>${{First|lower}}.${{Last|lower}}@example.com,${{Gender}},${{Plan}}</data>
    </line>
  </block>
</tdc>
```

Each `<sequence>` is a column. `<switch>` picks a column's generator from another column's
value, so a female row draws from the list of female first names. `person.female.firstName`
is an address in the English data that ships with the crate. `<before>` writes the header
once, and `<block>` lays out every row: `${{First}}` inserts a column, and `${{First|lower}}`
inserts it in lower case.

```bash
tdcv2 customers.tdc -o customers.csv
```

```
id,name,email,gender,plan
1,Alexander Reed,alexander.reed@example.com,Male,pro
2,Kimberly Moss,kimberly.moss@example.com,Female,free
3,Albert Schmidt,albert.schmidt@example.com,Male,free
4,Max Ortega,max.ortega@example.com,Male,free
5,Emily Anderson,emily.anderson@example.com,Female,free
…
```

Every first name matches its row's gender, and every email is built from that row's name.
The shares are exact, not approximate:

```bash
cut -d, -f4 customers.csv | tail -n +2 | sort | uniq -c
```

```
 600 Female
 400 Male
```

Run it again tomorrow, on another machine, or with `pip install tdcv2` instead of Cargo.
With the same seed and the same TDC version, the file is the same, byte for byte. Replace
the `<block>` with one that writes `INSERT INTO customers …`, and the same rows come out as
SQL. [Output formats](https://nickliapin.github.io/tdcv2/docs/guides/output-formats) shows
JSON, SQL, and others.

### 3. The same config from code

A row comes back as its columns. The CSV line above is only how `<block>` lays them out, and
every value is text:

```rust
use tdcv2::Tdc;

let data = Tdc::from_file("customers.tdc")?;
let rows = data.to_array();

println!("{:?}", rows[0]);
// {"First": "Alexander", "Gender": "Male", "Id": "1", "Last": "Reed", "Plan": "pro"}

rows[0].get("First"); // Some("Alexander")
```

A row prints its columns in name order. `data.rows()` walks the rows without building a
list, `data.text()` returns the whole CSV as one string, and `data.write_file("customers.csv")?`
writes it to disk.

## Why TDC

- **Fields that agree.** A column can depend on another: a first name on the gender, a city
  on the country, a diagnosis on the age. Faker produces each field on its own, so keeping a
  row consistent is code you write yourself.
- **Exact shares.** `percent="60,40"` over 1,000 rows gives 600 and 400 on every run, and over
  20 rows it gives 12 and 8: every 10 rows hold exactly 6 and 4. Shares such as `37,63` are
  exact in every 100 rows and a row or two off inside them. Shares nest: a 30% split inside
  the male rows is exact in every 10 male rows.
- **The same file, every time.** The seed fixes every value. All five implementations
  produce identical bytes, and a shared test suite in
  [`fixtures/cross-language/`](https://github.com/NickLiapin/tdcv2/tree/main/fixtures/cross-language)
  checks it on every push. A file made in Rust matches one made in Java.
- **Reference data for real countries.** Names, addresses, and more in 95 languages. Phone
  numbers and holidays for 198 countries. In 112 of them, national IDs, tax numbers, or
  IBANs carry check digits computed by the official algorithm, so they pass validation.
- **Any output format.** You lay out the output yourself: a header, the rows, and a footer.
  The same rows can become CSV, JSON, SQL inserts, HL7 messages, or any text format you
  define. Parquet is built in.
- **Millions of rows in constant memory.** For most configs, the `tdcv2` command streams rows
  to disk, and memory does not grow with the row count. From code, a `Tdc` holds the finished
  run; [a plan](https://nickliapin.github.io/tdcv2/docs/bindings/rust#a-run-bigger-than-memory)
  writes a file without holding it. The Rust build runs on one thread: it accepts
  `--jobs`, so the same command works in all five, and ignores the number. The other four
  can spread a run across CPU cores.
  [Large outputs](https://nickliapin.github.io/tdcv2/docs/guides/large-outputs) has the
  measurements.

## In Rust

**Rows, not strings.** `row.get("Gender")` returns `Option<&str>`. A sequence that does not
apply to a row returns `None`, never `Some("")`: a column declared `parent="Gender.Male"` has
no value on a female row, and an empty string would claim it had one that happened to be
blank. `Tdc::new(Options { .. })` overrides the count, the seed, or the locale from code.

**The address is a string.** TypeScript and Python write `tdc.person.lastName()`; Rust
writes `get("person.lastName")`. A member per address would have to be generated, and could
cover only the packs compiled into the binary. Most packs are downloaded at run time, and
`get("ru.person.lastName")` works the moment the download finishes. `Quick::seeded` and
`.locale("ru")` each return a new value, so two tests can hold two seeds at once.

**No dependencies.** Not one crate. The parser is hand-written from the shared grammar, and
so are the random number generator and the Parquet writer, because each has to produce the
same bytes as the other four implementations. The one exception is HTTPS: `tdcv2 pack` and
`<gen type="http">` run `curl` as a child process. Generating data, reading local packs, and
every output format work without it.

**Data packs.** The `common`, `en`, and USA packs are compiled into the binary, so
`cargo install tdcv2` works with nothing downloaded. `tdcv2 init` writes a
`tdcv2.config.json` and three worked examples into `tdcv2-examples/`.
`tdcv2 pack add <language or country>`, such as `tdcv2 pack add germany`, downloads more
from the project's public pack registry. All five implementations share that registry and
that store, so a pack installed from here is one the others find. A folder on disk wins over
the compiled-in copy.

The [Rust page](https://nickliapin.github.io/tdcv2/docs/bindings/rust) covers the library
in full, and the [command-line reference](https://nickliapin.github.io/tdcv2/docs/reference/cli)
lists every flag.

## Draw the shape of your data

A spread is usually a number: plus or minus so much. In TDC, you can draw it. Draw two
borders, and the data falls between them:

```xml
<gen type="pattern"
     upper="0,85 25,75 50,64 75,77 100,87"
     lower="0,35 25,45 50,46 75,33 100,13"
     y_range="0..100"/>
```

[How the pattern generator reads a drawing](https://nickliapin.github.io/tdcv2/docs/generators/pattern).

## The other four

TDC also ships for TypeScript on [npm](https://www.npmjs.com/package/tdcv2), Python on
[PyPI](https://pypi.org/project/tdcv2/), Java on
[Maven Central](https://central.sonatype.com/artifact/io.github.nickliapin/tdcv2), and C# on
[NuGet](https://www.nuget.org/packages/Tdcv2.Cli).

## Building from source

From a checkout of [the repository](https://github.com/NickLiapin/tdcv2), in `rust/`:

```bash
cargo build --release
cargo run --release --bin tdcv2 -- customers.tdc
```

After the build, the command is also at `target/release/tdcv2`. In a checkout, the crate
reads its data packs from `data/packs` at the repository root, which all five
implementations share.

```bash
cargo test        # the shared fixtures plus the crate's own tests
cargo clippy      # lints
cargo fmt --check # formatting
```

From the repository root, `npm run parity` runs this suite together with the other four
implementations and reports which of the five disagree.
[CONTRIBUTING.md](https://github.com/NickLiapin/tdcv2/blob/main/CONTRIBUTING.md) describes
the rules every change follows.

## License

[MIT](https://github.com/NickLiapin/tdcv2/blob/main/LICENSE). Copyright (c) 2026 Nikolai
Liapin.
