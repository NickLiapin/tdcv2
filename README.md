<h1 align="center">TDC — The Data Constructor</h1>

<p align="center">
  <b>A synthetic test-data generator. The fields in a row agree with each other, shares are exact, and every run gives the same file.</b><br>
  Describe the rows in a short config, and get CSV, JSON, SQL, HL7, Parquet, or any text format you define.<br>
  TypeScript · Python · Java · C# · Rust
</p>

<p align="center"><b>English</b> · <a href="README.ru.md">Русский</a> · <a href="README.es.md">Español</a></p>

<p align="center">
  <a href="https://www.npmjs.com/package/tdcv2"><img alt="npm" src="https://img.shields.io/npm/v/tdcv2?label=npm"></a>
  <a href="https://www.npmjs.com/package/tdcv2"><img alt="npm downloads" src="https://img.shields.io/npm/dm/tdcv2"></a>
  <a href="https://pypi.org/project/tdcv2/"><img alt="PyPI" src="https://img.shields.io/pypi/v/tdcv2?label=pypi"></a>
  <a href="https://crates.io/crates/tdcv2"><img alt="crates.io" src="https://img.shields.io/crates/v/tdcv2"></a>
  <a href="https://www.nuget.org/packages/Tdcv2.Cli"><img alt="NuGet" src="https://img.shields.io/nuget/v/Tdcv2.Cli?label=nuget"></a>
  <a href="https://central.sonatype.com/artifact/io.github.nickliapin/tdcv2"><img alt="Maven Central" src="https://img.shields.io/maven-metadata/v?metadataUrl=https%3A%2F%2Frepo1.maven.org%2Fmaven2%2Fio%2Fgithub%2Fnickliapin%2Ftdcv2%2Fmaven-metadata.xml&label=maven-central"></a>
  <a href="https://github.com/NickLiapin/tdcv2/actions/workflows/five-ways.yml"><img alt="All five implementations agree" src="https://github.com/NickLiapin/tdcv2/actions/workflows/five-ways.yml/badge.svg"></a>
  <a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/license-MIT-blue"></a>
</p>

<p align="center">
  <a href="https://nickliapin.github.io/tdcv2/docs/intro"><b>Documentation</b></a> ·
  <a href="https://nickliapin.github.io/tdcv2/docs/getting-started/installation">Install</a> ·
  <a href="https://nickliapin.github.io/tdcv2/docs/getting-started/ways-to-use">Ways to use</a> ·
  <a href="https://nickliapin.github.io/tdcv2/docs/generators/overview">Generators</a>
</p>

TDC is for test fixtures, demo databases, load tests, and training data: anywhere a row of
random values that contradict each other is worse than no data at all.

## Three steps: start the way you would with Faker, go further when you need to

It is one engine and one set of data. What changes is how much you describe before you get
an answer. You can stop at the first step.

### 1. One value, no config, like Faker

Import the package, call an address, and get a string:

```typescript
import { tdc } from "tdcv2";

tdc.person.lastName(); // a different surname on every run

// …or pin a seed, and the same values come back every time:
const demo = tdc.seed("demo");

demo.person.lastName(); // 'Harris'
demo.person.female.firstName(); // 'Crystal'
demo.country.usa.geo.city(); // 'Lincoln'
demo.commerce.department(); // 'Furniture'
demo.gen.number("18..80"); // '66'
demo.person.lastName.many(3); // [ 'Hall', 'Matthews', 'Mathews' ]
```

The same from Python: `from tdcv2 import tdc`, then the same calls with the same results.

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
npx tdcv2 customers.tdc -o customers.csv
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

Run it again tomorrow, on another machine, or with `pip install tdcv2` instead of npm. With
the same seed and the same TDC version, the file is the same, byte for byte. Replace the
`<block>` with one that writes `INSERT INTO customers …`, and the same rows come out as SQL.
[Output formats](https://nickliapin.github.io/tdcv2/docs/guides/output-formats) shows JSON,
SQL, and others.

### 3. The same config from code

A row comes back as its columns. The CSV line above is only how `<block>` lays them out, and
every value is text. From Python:

```python
from tdcv2 import TDC

rows = list(TDC("customers.tdc"))
rows[0]  # {'Id': '1', 'Gender': 'Male', 'First': 'Alexander', 'Last': 'Reed', 'Plan': 'pro'}
```

From TypeScript:

```typescript
import { TDC } from "tdcv2";

const rows = new TDC({ configFile: "customers.tdc" }).toArray();
rows[0]; // { Id: '1', Gender: 'Male', First: 'Alexander', Last: 'Reed', Plan: 'pro' }
```

<details>
<summary>The same in Java, C#, and Rust</summary>

```java
List<TDC.Row> rows = new TDC("customers.tdc").toArray();
rows.get(0); // {Id=1, Gender=Male, First=Alexander, Last=Reed, Plan=pro}
```

```csharp
var rows = new Tdc("customers.tdc").ToArray();
Console.WriteLine(rows[0]); // {Id=1, Gender=Male, First=Alexander, Last=Reed, Plan=pro}
```

```rust
let data = tdcv2::Tdc::from_file("customers.tdc")?;
data.get_at(0).unwrap().get("First"); // Some("Alexander")
```

</details>

The config can also sit inside your code as a string, with no file beside it:

```typescript
import { TDC } from "tdcv2";

const users = new TDC({
  configString: `
<tdc>
  <env count="4" seed="demo">
    <sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
    <switch name="Name" on="Gender">
      <case is="Male"><gen type="template" value="person.male.firstName"/></case>
      <case is="Female"><gen type="template" value="person.female.firstName"/></case>
    </switch>
    <sequence name="Age"><gen type="number" value="18..65"/></sequence>
  </env>
  <block><line><data>\${{Gender}},\${{Name}},\${{Age}}</data></line></block>
</tdc>`,
});

users.toArray();
// [ { Gender: 'Male',   Name: 'Adolfo',   Age: '59' },
//   { Gender: 'Male',   Name: 'Timothy',  Age: '18' },
//   { Gender: 'Male',   Name: 'William',  Age: '53' },
//   { Gender: 'Female', Name: 'Diana',    Age: '24' } ]
```

Inside a JavaScript template literal, write `\${{` rather than `${{`. Otherwise JavaScript
reads `${…}` as its own placeholder. [Ways to use TDC](https://nickliapin.github.io/tdcv2/docs/getting-started/ways-to-use) shows this and every other way
in all five languages: the command line, rows as objects, size and seed from code, and
tests.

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
  [`fixtures/cross-language/`](fixtures/cross-language/) checks it on every push. A file
  made in Python matches one made in Java.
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

## Draw the shape of your data

A spread is usually a number: plus or minus so much. In TDC, you can draw it. Draw two
borders, and the data falls between them:

```xml
<gen type="pattern"
     upper="0,85 25,75 50,64 75,77 100,87"
     lower="0,35 25,45 50,46 75,33 100,13"
     y_range="0..100"/>
```

<p align="center"><img src=".github/assets/corridor.svg" alt="Three hundred rows inside a drawn corridor: where it narrows the points crowd together, and where it widens they spread out" width="100%"></p>

Three hundred rows inside a drawn corridor, with the row number across. Where the corridor
narrows, the points crowd together, and where it widens, so does the spread. The spread is
not a number: it is drawn, and it changes along the run. A sensor whose mean holds steady
while its readings scatter more as a part wears out is just a corridor that widens toward
the end.

Instead of points, you can give a picture: a PNG or SVG with a curve or a band.
[How the pattern generator reads a drawing](https://nickliapin.github.io/tdcv2/docs/generators/pattern).

## Other things you would otherwise build by hand

- [**Rows that check themselves.**](https://nickliapin.github.io/tdcv2/docs/constructs/self-checking)
  `<assert each="Amount > 0" says="every amount is positive"/>` stops the run at the first
  row that breaks the rule and names the row.
- [**Missing values on purpose.**](https://nickliapin.github.io/tdcv2/docs/guides/missing-data)
  Blank out a share of a column at random, or only where another column says so.
- [**Time series.**](https://nickliapin.github.io/tdcv2/docs/generators/timeseries) A trend,
  several seasons stacked on it, and noise in which each value leans on the ones before it.
- [**A real sample as the distribution.**](https://nickliapin.github.io/tdcv2/docs/generators/file)
  A thousand recorded amounts become a million rows that follow the same distribution,
  rather than the same thousand values repeated.
- [**Values from your own service.**](https://nickliapin.github.io/tdcv2/docs/generators/http)
  A column can call an HTTP endpoint, in batches.

## Install

| Registry      | Command                                                                      |
| :------------ | :--------------------------------------------------------------------------- |
| npm           | `npm install -D tdcv2`, then `npx tdcv2 …`                                   |
| PyPI          | `pip install tdcv2`                                                          |
| crates.io     | `cargo install tdcv2`                                                        |
| NuGet         | `dotnet tool install -g Tdcv2.Cli`                                           |
| Maven Central | library `io.github.nickliapin:tdcv2`, command line `tdcv2-<version>-cli.jar` |

Runtimes: Node 22.22.2+ in the 22 line, 24.15+ in the 24 line, or 26+, Python 3.10+, Rust 1.82+, .NET 6+, Java 17+.

`tdcv2 init` writes a project config, `tdcv2.config.json`, and three worked examples into
`tdcv2-examples/`.
English data ships with every package. `tdcv2 pack add <language or country>`, such as
`tdcv2 pack add germany`, downloads more from the project's public pack registry.
[Installation](https://nickliapin.github.io/tdcv2/docs/getting-started/installation) has
the exact steps for each programming language, and the
[command-line reference](https://nickliapin.github.io/tdcv2/docs/reference/cli) lists
every flag.

The package is `tdcv2` because `tdc` was already taken on npm and PyPI. The language is TDC,
and the package keeps the name `tdcv2` after 1.0.

TDC is at 0.x. A new version can change the values a seed produces, and the
[CHANGELOG](CHANGELOG.md) says when it does and what to do about it.

## Read more

- [Documentation](https://nickliapin.github.io/tdcv2/docs/intro), in English,
  [Russian](https://nickliapin.github.io/tdcv2/ru/docs/intro), and
  [Spanish](https://nickliapin.github.io/tdcv2/es/docs/intro). The same pages are in
  [`docs/`](docs/) for reading on GitHub or offline.
- [Looking for lateral movement with a neural network trained on synthetic data](https://habr.com/en/articles/1081090/):
  a network-security model trained on TDC data, with the measurements and the runs that
  failed.
- A series of articles on Habr, in Russian for now:
  [fields that agree](https://habr.com/ru/articles/1069220/) ·
  [any output format](https://habr.com/ru/articles/1072808/) ·
  [reference data](https://habr.com/ru/articles/1075068/) ·
  [drawing the shape of data](https://habr.com/ru/articles/1076248/) ·
  [generating from a regex](https://habr.com/ru/articles/1101688/) ·
  [synthetic data with a known answer](https://habr.com/ru/articles/1103580/) ·
  [values from your own service](https://habr.com/ru/articles/1112966/).

## Contributing

[CONTRIBUTING.md](CONTRIBUTING.md) describes the repository layout, how the five
implementations stay in step, and the rules every change follows.

## License

[MIT](LICENSE). Copyright (c) 2026 Nikolai Liapin.
