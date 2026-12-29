# TDC — The Data Constructor

**A synthetic test-data generator. The fields in a row agree with each other, shares are
exact, and every run gives the same file.** Describe the rows in a short config, and get CSV,
JSON, SQL, HL7, Parquet, or any text format you define. TDC is for test fixtures, demo
databases, load tests, and training data: anywhere a row of random values that contradict
each other is worse than no data at all.

[Documentation](https://nickliapin.github.io/tdcv2/docs/intro) ·
[Source](https://github.com/NickLiapin/tdcv2) ·
[Changelog](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md)

## Install

This README is shown for two NuGet packages. They are one engine, split in two because a
NuGet package cannot carry both a library and a command:

| Package     | What it is                                   | Install                            |
| :---------- | :------------------------------------------- | :--------------------------------- |
| `Tdcv2`     | the library, for your code and tests         | `dotnet add package Tdcv2`         |
| `Tdcv2.Cli` | the `tdcv2` command line, as a `dotnet tool` | `dotnet tool install -g Tdcv2.Cli` |

Both need .NET 6 or newer. The tool also starts on a machine that has only a newer runtime,
such as .NET 8. The two packages always carry the same version number, and the same version
on NuGet and on npm produces the same bytes for the same config and seed.

The English data is embedded in the library, so both packages work with nothing else
installed. `tdcv2 init` writes a project config, `tdcv2.config.json`, and three worked
examples into `tdcv2-examples/`. `tdcv2 pack add <language or country>`, such as `tdcv2 pack add germany`,
downloads more from the project's public pack registry.

TDC is at 0.x. A new version can change the values a seed produces, and the
[changelog](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md) says when it does
and what to do about it.

## Three steps: start the way you would with Faker, go further when you need to

It is one engine and one set of data. What changes is how much you describe before you get
an answer. You can stop at the first step.

### 1. One value, no config, like Faker

Reference the `Tdcv2` package, call an address, and get a string:

```csharp
using Tdcv2.Quick;

dynamic tdc = Quick.Tdc;
tdc.person.lastName(); // a different surname on every run

// …or pin a seed, and the same values come back every time:
dynamic demo = Quick.Seed("demo");

demo.person.lastName(); // "Harris"
demo.person.female.firstName(); // "Crystal"
demo.country.usa.geo.city(); // "Lincoln"
demo.commerce.department(); // "Furniture"
demo.gen.number("18..80"); // "66"
demo.person.lastName.many(3); // a List<string>: "Hall", "Matthews", "Mathews"
```

There is no config and no file to write: the data ships with the package. A seed gives the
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

Run it again tomorrow, on another machine, or with the npm or Python package instead of the
.NET tool. With the same seed and the same TDC version, the file is the same, byte for byte.
Replace the `<block>` with one that writes `INSERT INTO customers …`, and the same rows come
out as SQL. [Output formats](https://nickliapin.github.io/tdcv2/docs/guides/output-formats)
shows JSON, SQL, and others.

### 3. The same config from code

A row comes back as its columns. The CSV line above is only how `<block>` lays them out, and
every value is text:

```csharp
using Tdcv2;

var rows = new Tdc("customers.tdc").ToArray();

Console.WriteLine(rows[0]); // {Id=1, Gender=Male, First=Alexander, Last=Reed, Plan=pro}
string? first = rows[0]["First"]; // "Alexander"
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

## In .NET

**Rows, not strings.** A row is the reason to use the library rather than the command line.
A test that asserts on `row["Gender"]` says what it means. The same test parsing CSV back
out of a string spends most of its lines on the parsing.

```csharp
var data = new Tdc(new Tdc.Options
{
    ConfigFile = "customers.tdc",
    Count = 100,        // overrides what <env> declared
    SeedValue = "test", // pins the run
});

foreach (Tdc.Row row in data.Rows())
{
    Console.WriteLine(row["Gender"]);
}

data.WriteFile("customers.csv");
```

A sequence that does not apply to a row returns `null`, never `""`. A column declared
`parent="Gender.Male"` has no value on a female row, and a blank would claim it had one that
happened to be empty. `NowMillis` pins the clock, so a test that asserts on a date does not
expire overnight.

**The Quick API is `dynamic`.** An address is a path through data, not a fixed set of
members, so it is the one `dynamic` part of the library. A misspelled address fails when it
runs, and the message names the nearest real one:

```
unknown address "person.lastNam" (locale "en"). Did you mean "en.person.lastName"?
```

**Packs are shared.** The library reads the same `tdcv2.config.json` as the command line,
searched from the config file's folder. A pack that any of the five implementations
installed is found here too. The `PacksDir` option, or the `TDCV2_PACKS` environment
variable, points it at a pack folder of your own.

**The command line** has the same commands as in the other four implementations:

| Command                                      | What it does                                                 |
| :------------------------------------------- | :----------------------------------------------------------- |
| `tdcv2 <file.tdc>`                           | Generate. `-o`, `--seed`, `--count`, `--locale`, `--jobs`, … |
| `tdcv2 init`                                 | Write a `tdcv2.config.json` and three examples               |
| `tdcv2 pack list \| add <id> \| remove <id>` | Data packs, from the shared registry                         |
| `tdcv2 check <file.tdc>`                     | Validate without generating; exit code 1 on an error         |
| `tdcv2 format [-w] <file.tdc>`               | Pretty-print a config; `-w` rewrites it in place             |

The [C# page](https://nickliapin.github.io/tdcv2/docs/bindings/csharp) describes the
library's options, and the
[command-line reference](https://nickliapin.github.io/tdcv2/docs/reference/cli) lists every
flag.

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

## Other implementations

The same engine, the same configs, and the same bytes:
[TypeScript on npm](https://www.npmjs.com/package/tdcv2) ·
[Python on PyPI](https://pypi.org/project/tdcv2/) ·
[Java on Maven Central](https://central.sonatype.com/artifact/io.github.nickliapin/tdcv2) ·
[Rust on crates.io](https://crates.io/crates/tdcv2).

## Building from source

From a checkout of [the repository](https://github.com/NickLiapin/tdcv2), in `csharp/`:

```bash
dotnet run --project Tdcv2.Cli.Tool -- customers.tdc
```

Run the tests with `dotnet test`. The parser is generated from the shared `grammar/*.g4`, and
the first build does it. The generator runs on [Node.js](https://nodejs.org), so a checkout
needs that beside the .NET SDK; the published package does not. After a change to `grammar/`,
run `node scripts/generate-parsers.mjs --only csharp` from the repository root. A checkout reads the data from the repository's own `data/packs`, the copy
all five implementations read.

The output must match the TypeScript reference byte for byte, so the PRNG, the Snappy
encoder, the Parquet writer, the date arithmetic, and the month names are written here
rather than taken from a library. Five places needed care that Java did not:

- **Overflow.** Every mixing constant in the PRNG, the permutation, and the Snappy matcher
  is a signed 32-bit pattern inside `unchecked`. A literal above `int.MaxValue` is a `uint`
  in C#, and the multiply would silently become 64-bit arithmetic.
- **Shifts.** A logical shift is `(int)((uint)x >> n)`, because `>>>` does not exist before
  C# 11. A signed shift gives a different permutation, and the same seed lands on different
  rows.
- **Endianness.** `BitConverter` follows the machine, so the Parquet writer reverses each
  value on a big-endian host.
- **Case mapping.** `ToUpperInvariant` maps one character to one character and leaves `ß`
  as `ß`, where JavaScript, Java, and Python write `SS`. The multi-character table is
  embedded.
- **Locale data.** `CultureInfo` reads month names from ICU or the host OS, so the tables
  are in the source instead. The same seed must print the same month name on every machine.

[CONTRIBUTING.md](https://github.com/NickLiapin/tdcv2/blob/main/CONTRIBUTING.md) describes
the repository layout and how the five implementations stay in step.

## License

[MIT](https://github.com/NickLiapin/tdcv2/blob/main/LICENSE). Copyright (c) 2026 Nikolai
Liapin.
