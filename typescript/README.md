# TDC — The Data Constructor

**A synthetic test-data generator. The fields in a row agree with each other, shares are exact,
and every run gives the same file.** Describe the rows in a short config, and get CSV, JSON, SQL,
HL7, Parquet, or any text format you define. One engine runs in five languages: TypeScript,
Python, Java, C#, and Rust. This is the TypeScript package, and it carries the `tdcv2` command.

TDC is for test fixtures, demo databases, load tests, and training data: anywhere a row of
random values that contradict each other is worse than no data at all.

[Documentation](https://nickliapin.github.io/tdcv2/docs/intro) ·
[Source](https://github.com/NickLiapin/tdcv2) ·
[Changelog](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md)

## Install

```bash
npm install -D tdcv2
```

Runtime: Node 22.22.2+ in the 22 line, 24.15+ in the 24 line, or 26+.

The `tdcv2` command comes with the package, and so does the English data: the `common`, `en`,
and USA packs. `npx tdcv2 init` writes a project config, `tdcv2.config.json`, and three worked
examples into `tdcv2-examples/`. `npx tdcv2 pack add <language or country>`, such as
`npx tdcv2 pack add germany`, downloads more from the project's public pack registry.
[Installation](https://nickliapin.github.io/tdcv2/docs/getting-started/installation) has the
exact steps, and the [command-line reference](https://nickliapin.github.io/tdcv2/docs/reference/cli)
lists every flag.

The package is `tdcv2` because `tdc` was already taken on npm and PyPI. The language is TDC,
and the package keeps the name `tdcv2` after 1.0.

TDC is at 0.x. A new version can change the values a seed produces, and the
[CHANGELOG](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md) says when it does and
what to do about it.

## Three steps: start the way you would with Faker, go further when you need to

It is one engine and one set of data. What changes is how much you describe before you get
an answer. You can stop at the first step.

### 1. One value, no config, like Faker

Import the package, call an address, and get a string:

```typescript
import { tdc } from 'tdcv2';

tdc.person.lastName(); // a different surname on every run

// …or pin a seed, and the same values come back every time:
const demo = tdc.seed('demo');

demo.person.lastName(); // 'Harris'
demo.person.female.firstName(); // 'Crystal'
demo.country.usa.geo.city(); // 'Lincoln'
demo.commerce.department(); // 'Furniture'
demo.gen.number('18..80'); // '66'
demo.person.lastName.many(3); // [ 'Hall', 'Matthews', 'Mathews' ]
```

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
every value is text.

```typescript
import { TDC } from 'tdcv2';

const rows = new TDC({ configFile: 'customers.tdc' }).toArray();
rows[0]; // { Id: '1', Gender: 'Male', First: 'Alexander', Last: 'Reed', Plan: 'pro' }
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

## In TypeScript and JavaScript

The package is an ES module. From CommonJS, load it with `const { TDC } = await import('tdcv2')`.

A `TDC` object gives you the rows in whichever form you need:

```typescript
import { createWriteStream } from 'node:fs';
import { TDC } from 'tdcv2';

const run = new TDC({ configFile: 'customers.tdc' });

run.writeFile('customers.csv'); // streamed to the file in chunks
run.toStream().pipe(createWriteStream('customers.csv')); // a Node.js Readable
run.toString(); // 'id,name,email,gender,plan\n1,Alexander Reed,alexander.reed@example.com,Male,pro\n…'

run.getAt(999); // { Id: '1000', Gender: 'Male', First: 'Landon', Last: 'Mercado', Plan: 'free' }
for (const row of run.iterate()) {
  // one row object at a time, with no array built
}
```

- For most configs `getAt(index)` does one row's work, whatever the index: row nine million of
  a ten-million-row run costs one row. With a `<uniq>` group or a running total, every call
  costs about as much as `toArray()`, so call `toArray()` or `iterate()` once instead.
- `configString` takes the config as a string instead of a file. `seed`, `count`, `locale`,
  and `dataPaths` in the constructor override what `<env>` says.
- `preflight()` returns a diagnostic when a config that runs in memory looks too large for the
  machine, and `undefined` otherwise. It does not count what your own `toArray()` or
  `toString()` holds on a streaming config.
- Every Quick API address is a typed property. A misspelling such as `tdc.person.lastNam()`
  fails to compile, and the editor offers the addresses as you type.
- The command line splits a big run across worker threads by itself, and the file is the same
  at any `--jobs`. Each worker has its own heap, so memory grows with the number of workers,
  not with the rows. `--jobs 1` keeps a run on one thread.
- `--data-path <dir>` adds a folder for configs that read `@data/...` sources.
  `npx tdcv2 check customers.tdc` validates a config without generating anything.
- `parse()` returns a config's tree and its diagnostics without throwing, and `parseStrict()`
  throws a `TdcParseError` that carries them.
- The package also installs `tdcv2-lsp`, a language server for `.tdc` files.
  [Editor support](https://nickliapin.github.io/tdcv2/docs/getting-started/editor-support)
  shows how to connect it.

[The library API](https://nickliapin.github.io/tdcv2/docs/bindings/typescript) lists every
method and option.

## Draw the shape of your data

A spread is usually a number. In TDC, you can draw it: give two borders, and the values fall
between them.

```xml
<gen type="pattern"
     upper="0,85 25,75 50,64 75,77 100,87"
     lower="0,35 25,45 50,46 75,33 100,13"
     y_range="0..100"/>
```

[How the pattern generator reads a drawing](https://nickliapin.github.io/tdcv2/docs/generators/pattern),
including a PNG or SVG in place of points.

## The other four implementations

The same engine gives the same output for the same seed in
[Python on PyPI](https://pypi.org/project/tdcv2/) ·
[Rust on crates.io](https://crates.io/crates/tdcv2) ·
[C# on NuGet](https://www.nuget.org/packages/Tdcv2.Cli) ·
[Java on Maven Central](https://central.sonatype.com/artifact/io.github.nickliapin/tdcv2).

## Building from source

This part is for a checkout of [the repository](https://github.com/NickLiapin/tdcv2). Install
the dependencies at the repository root, which holds the lockfile, then work in `typescript/`:

```bash
git clone https://github.com/NickLiapin/tdcv2.git
cd tdcv2
npm ci
cd typescript
npm test
```

The parser is generated from the grammar the five implementations share, so `npm test` and
`npm run build` regenerate it first. There is no separate step to remember.

| Script                  | What it does                                                              |
| ----------------------- | ------------------------------------------------------------------------- |
| `npm run build`         | Regenerate the parser, compile to `dist/`                                 |
| `npm test`              | Regenerate, then run the suite once                                       |
| `npm run test:watch`    | The suite, in watch mode                                                  |
| `npm run test:coverage` | The suite with a coverage report                                          |
| `npm run typecheck`     | Types only, no emit                                                       |
| `npm run lint`          | ESLint over source and tests (`lint:fix` to repair)                       |
| `npm run format`        | Prettier (`format:check` to check only)                                   |
| `npm run check`         | Formatting, lint, types, the suite, the shared fixtures, and doc examples |
| `npm run clean`         | Remove `dist`, coverage, and the generated parser                         |

`npm run check` is what CI runs for this package. To run the command line from the build:

```bash
node dist/cli/main.js ../fixtures/tdc_csv.xml --count 10 --seed demo
```

`node ../scripts/five-ways.mjs` runs the test suites of all five implementations, one after
another. It is the check that matters when the engine changes.

**Built on:** Node.js, TypeScript 5.6 in strict mode, ANTLR4 (`antlr-ng` to generate,
`antlr4ng` at runtime) over [`grammar/`](https://github.com/NickLiapin/tdcv2/tree/main/grammar),
Vitest, ESLint 9, and Prettier. The PRNG, the Parquet writer, the Snappy encoder, and the date
arithmetic are written here rather than pulled in, because no dependency's choice of rounding
or compression is allowed to change the bytes.

## License

[MIT](https://github.com/NickLiapin/tdcv2/blob/main/LICENSE). Copyright (c) 2026 Nikolai Liapin.
