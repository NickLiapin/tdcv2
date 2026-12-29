# TDC — The Data Constructor

A synthetic test-data generator. The fields in a row agree with each other, shares are
exact, and every run gives the same file. Describe the rows in a short config, and get CSV,
JSON, SQL, HL7, Parquet, or any text format you define. TDC runs in TypeScript, Python,
Java, C#, and Rust. This package is the Python one: a library and a command line.

TDC is for test fixtures, demo databases, load tests, and training data: anywhere a row of
random values that contradict each other is worse than no data at all.

[Documentation](https://nickliapin.github.io/tdcv2/docs/intro) ·
[Source](https://github.com/NickLiapin/tdcv2) ·
[Changelog](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md)

## Install

```bash
pip install tdcv2
```

You need Python 3.10 or later. The package installs the library
(`from tdcv2 import TDC, tdc`) and the `tdcv2` command. No Node or other runtime is needed.

English data ships with the package. `tdcv2 pack add <language or country>`, such as
`tdcv2 pack add germany`, downloads more from the project's public pack registry.
`tdcv2 init` writes a project config, `tdcv2.config.json`, and three worked examples into
`tdcv2-examples/`.

The package is `tdcv2` because `tdc` was already taken on PyPI and npm. TDC is at 0.x. A new
version can change the values a seed produces, and the
[changelog](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md) says when it does and
what to do about it.

## Three steps: start the way you would with Faker, go further when you need to

It is one engine and one set of data. What changes is how much you describe before you get
an answer. You can stop at the first step.

### 1. One value, no config, like Faker

Import the package, call an address, and get a string:

```python
from tdcv2 import tdc

tdc.person.lastName()             # a different surname on every run

# ...or pin a seed, and the same values come back every time:
demo = tdc.seed("demo")

demo.person.lastName()            # 'Harris'
demo.person.female.firstName()    # 'Crystal'
demo.country.usa.geo.city()       # 'Lincoln'
demo.commerce.department()        # 'Furniture'
demo.gen.number("18..80")         # '66'
demo.person.lastName.many(3)      # ['Hall', 'Matthews', 'Mathews']
```

The segments are camelCase even in Python, because they are not Python names. An address
such as `person.female.firstName` is a key in the data, and you write it the same way in a
config, in the reference, and in all five languages.

There is no config and no file to write: the data ships with the package. A seed gives the
same values in all five languages, so a test that fails on generated data fails the same way
when you run it again. [Quick API](https://nickliapin.github.io/tdcv2/docs/getting-started/quick-api)
covers the rest of this step.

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
is an address in the English data that ships with the package. `<before>` writes the header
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

Run it again tomorrow, on another machine, or with the npm package instead of this one. With
the same seed and the same TDC version, the file is the same, byte for byte. Replace the
`<block>` with one that writes `INSERT INTO customers …`, and the same rows come out as SQL.
[Output formats](https://nickliapin.github.io/tdcv2/docs/guides/output-formats) shows JSON,
SQL, and others.

### 3. The same config from code

A row comes back as its columns. The CSV line above is only how `<block>` lays them out, and
every value is text:

```python
from tdcv2 import TDC

rows = list(TDC("customers.tdc"))
rows[0]  # {'Id': '1', 'Gender': 'Male', 'First': 'Alexander', 'Last': 'Reed', 'Plan': 'pro'}
```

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
  checks it on every push. A file made in Python matches one made in Java.
- **Reference data for real countries.** Names, addresses, and more in 95 languages. Phone
  numbers and holidays for 198 countries. In 112 of them, national IDs, tax numbers, or
  IBANs carry check digits computed by the official algorithm, so they pass validation.
- **Any output format.** You lay out the output yourself: a header, the rows, and a footer.
  The same rows can become CSV, JSON, SQL inserts, HL7 messages, or any text format you
  define. Parquet is built in.
- **Millions of rows in constant memory.** For most configs, the engine streams rows to disk,
  and memory does not grow with the row count. The work is spread across CPU cores: with the
  npm package, a million rows of six columns take about 2.4 seconds on a 12-core machine.
  [Large outputs](https://nickliapin.github.io/tdcv2/docs/guides/large-outputs) has the
  measurements.

## More from Python

`TDC` takes a path, or the config text as `config_string=`. The keyword arguments `count=`,
`seed=`, `locale=`, `now=`, and `engine=` override what `<env>` declares. `now=` is a time in
milliseconds since the epoch. Pin it in a test whose config has a date generator: without
it, the run reads the clock, and the same seed gives different dates tomorrow.

Iterate over a `TDC` object to get rows, call `str()` on it to get the whole output as text,
or call `write_file(path)`. Give `write_file` a path that ends in `.parquet`, and it writes a
typed Parquet file, with one column for each `<data name="…">` in the `<block>`.
[Typed output & Parquet](https://nickliapin.github.io/tdcv2/docs/guides/typed-output-parquet)
shows how to declare the columns.

A large run can be split across processes:

```python
from tdcv2 import TDC

data = TDC("customers.tdc", count=200_000, seed="nightly")
data.write_file("customers.csv", workers="auto")  # one process per core, bar one
```

The file is byte for byte what one process writes. You do not need an
`if __name__ == "__main__":` guard around the call: the workers start as a named module, not
through `multiprocessing`, so none of your code is imported again. Some runs stay on one
process: a config that runs in memory, `uniq="true"` on a compound sequence, a config passed
as `config_string=`, Parquet output, and a run too short to pay for starting the processes.

The `tdcv2` command has the same commands as the other four implementations: generate,
`init`, `pack`, `check`, and `format`. It splits a run of 100,000 rows or more across
processes on its own, to a file and to stdout alike, unless the config calls a service.
`--jobs <n>` sets the number of processes. The
[command-line reference](https://nickliapin.github.io/tdcv2/docs/reference/cli) lists every
flag.

`DataPacks.install(None, "germany")`, imported from `tdcv2.packs`, does what
`tdcv2 pack add germany` does. It downloads the pack, checks its digest, and registers it in
`tdcv2.config.json`. All five implementations read that file, so a pack installed from Python
is a pack the others find.

The only runtime dependency is `antlr4-python3-runtime`. The grammar is shared with the other
implementations, and the parse tree has to be the same tree. The PRNG, the Parquet writer with
its Snappy encoder, and the date arithmetic are written in the package, so no library's
rounding or compression can change the bytes.

[The Python binding](https://nickliapin.github.io/tdcv2/docs/bindings/python) has the full
API.

## Draw the shape of your data

A spread is usually a number: plus or minus so much. In TDC, you can draw it: draw two
borders, and the values fall between them, crowding where the corridor narrows and spreading
where it widens.

```xml
<gen type="pattern"
     upper="0,85 25,75 50,64 75,77 100,87"
     lower="0,35 25,45 50,46 75,33 100,13"
     y_range="0..100"/>
```

[How the pattern generator reads a drawing](https://nickliapin.github.io/tdcv2/docs/generators/pattern).

## Other implementations

The same config and seed give the same bytes in
[TypeScript on npm](https://www.npmjs.com/package/tdcv2),
[Java on Maven Central](https://central.sonatype.com/artifact/io.github.nickliapin/tdcv2),
[C# on NuGet](https://www.nuget.org/packages/Tdcv2.Cli), and
[Rust on crates.io](https://crates.io/crates/tdcv2).

## Building from source

From a checkout of [the repository](https://github.com/NickLiapin/tdcv2), in `python/`:

```bash
python3 -m venv .venv && .venv/bin/pip install -e ".[dev]"
.venv/bin/pytest
.venv/bin/ruff check src tests
```

The parser is generated from the shared grammar, and the install does it. The generator runs on
[Node.js](https://nodejs.org), so a checkout needs that too; the published package does not.
After a change to `grammar/`, run `node scripts/generate-parsers.mjs --only python` from the
repository root, or repeat the install.

`node scripts/five-ways.mjs --only python`, from the repository root, regenerates the parser
and runs both checks. CI runs that command.

## License

[MIT](https://github.com/NickLiapin/tdcv2/blob/main/LICENSE). Copyright (c) 2026 Nikolai
Liapin.
