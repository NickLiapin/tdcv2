<a name="top"></a>

**English** · [Русский](./ru/intro.md#top) · [Español](./es/intro.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/intro)**

**[Contents](./README.md#top)** · Next: [Installation](./getting-started/installation.md#top) →

---

# TDC — The Data Constructor

**A synthetic test-data generator. The fields in a row agree with each other, shares are
exact, and every run gives the same file.** Describe the rows in a short config, and get CSV,
JSON, SQL, HL7, Parquet, or any text format you define. One config gives the same result in
TypeScript, Python, Java, C#, and Rust.

TDC is for test fixtures, demo databases, load tests, and training data: anywhere a row of
random values that contradict each other is worse than no data at all.

> [!IMPORTANT]
> **This documentation**
>
> Covers TDC **0.7.0**, last updated **24 December 2026** — the date of the newest
> change to any page, not the date this site was built.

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
when you run it again. [Quick API](getting-started/quick-api.md#top) covers the rest of this
step.

### 2. A config, when fields must agree

Once two fields have to match, such as a name and a gender or a city and its country,
separate calls are not enough. Describe the whole row instead:

```xml title="customers.tdc"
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
once, and `<block>` lays out every row: `${{First}}` inserts a column, and
`${{First|lower}}` inserts it in lower case.

`tdcv2 customers.tdc (the first 5 of 1,000 rows)`

```
id,name,email,gender,plan
1,Alexander Reed,alexander.reed@example.com,Male,pro
2,Kimberly Moss,kimberly.moss@example.com,Female,free
3,Albert Schmidt,albert.schmidt@example.com,Male,free
4,Max Ortega,max.ortega@example.com,Male,free
5,Emily Anderson,emily.anderson@example.com,Female,free
```

Every first name matches its row's gender, and every email is built from that row's name.
The shares are exact, not approximate. Write the run to a file with
`npx tdcv2 customers.tdc -o customers.csv` and count:

```bash
cut -d, -f4 customers.csv | tail -n +2 | sort | uniq -c
```

```
 600 Female
 400 Male
```

`percent="60,40"` over 1,000 rows gives 600 and 400 on every run: TDC deals exactly 6 and
4 in every 10 rows instead of relying on independent random draws. Replace
the `<block>`, and the same rows come out as [CSV, JSON, SQL, or another
format](guides/output-formats.md#top).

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
reads `${…}` as its own placeholder. [Ways to use TDC](getting-started/ways-to-use.md#top) shows this and every other way
in all five languages: the command line, rows as objects, size and seed from code, and
tests.

## Dependencies can be nested

Say half of the men have a car, and three quarters of the women. Add two sequences to
`customers.tdc`; the rest of the config does not change:

```xml
<sequence name="MaleCar" parent="Gender.Male"><gen type="text" value="yes,no" percent="50,50"/></sequence>
<sequence name="FemaleCar" parent="Gender.Female"><gen type="text" value="yes,no" percent="75,25"/></sequence>
```

A child sequence produces a value only on the rows of its parent's branch, so the two side by
side, `${{MaleCar}}${{FemaleCar}}`, give one answer per row. With that answer as a sixth
column, count by gender and car:

```bash
cut -d, -f4,6 customers.csv | tail -n +2 | sort | uniq -c
```

```
 150 Female,no
 450 Female,yes
 200 Male,no
 200 Male,yes
```

Each percentage applies inside its parent group: 200 of the 400 men and 450 of the 600 women,
exactly. The other columns do not change by a single byte. Dependencies can be [nested to any
depth](guides/hierarchical-dependencies.md#top) your data model requires.

## Example outputs are illustrative

TDC produces deterministic output for a given seed and core version. Because the engine is
still evolving, the names and numbers produced by the current version may differ from
those shown here.

The important part is the behavior — in this example, the exact 60/40 allocation — not a
byte-for-byte match with the output shown above.

## The problem with independent fields

When fields are generated independently, every value can be valid in isolation while the
record they form is invalid as a whole. In practice, this creates several kinds of
problems:

- A generated patient is female and 34 years old but is assigned 'benign prostatic
  hyperplasia' — a diagnosis that conflicts with the demographic data in the same record.
  The resulting failure looks like an application bug until someone inspects the fixture.
- A seeded generator creates a million orders by pairing cities and countries at random.
  The address validator rejects a third of them, so the load test measures the error path
  instead of the feature.
- A test fails in CI. When you rerun it, the generator produces different data and the
  test passes. There is no way to tell whether the bug has actually been fixed.

Independently generated fields have no shared context.

![](./img/intro/flat-vs-linked.svg)

*The same three sources, wired two different ways.*

- **A** — three sources, each holding values from every group
- **B** — the records that result: every field was drawn on its own, so nothing in a row matches
- **C** — one source starts the record
- **D** — every later field is drawn from what the earlier one picked, so the row agrees with itself

## How TDC solves the problem

A sequence can reference a parent branch. It then draws only from the data available in
the branch selected for the current row.

Once a row is assigned `Female`, TDC does not draw from male-only lists and filter the
results afterward. Those lists are never reachable from the selected branch.

![](./img/intro/dependency-tree.svg)

*The numbers are the sizes of the English medical lists.*

- **A** — one record being built
- **B** — the branch it lands in
- **C** — the list only that branch reaches: 36 conditions specific to women, 30 to men
- **D** — the list both branches share: 180 conditions anyone can have
- **E** — the edge that cannot exist, because a record never leaves its branch

Everything else in this documentation builds on this mechanism.

## This is not XML

Read the next example before this sentence and you will assume you are looking at XML.
You are not. **TDC is its own format.** It borrows the shape of angle-bracket tags
because that shape reads well for nested, named things — and the resemblance ends
there. No XML parser reads a `.tdc` file, and no XML rule applies to one.

What people expect from XML and do **not** get here:

| XML has                             | TDC                                                                                 |
| :---------------------------------- | :---------------------------------------------------------------------------------- |
| entities — `&lt;` becomes `<`       | **nothing is expanded.** `&lt;` is four characters. Write `<`                       |
| namespaces, `xmlns:`                | no such concept                                                                     |
| a DTD or an XSD to validate against | the engine validates, against its own rules                                         |
| `<![CDATA[…]]>`                     | not a thing; `<data>` already holds raw text                                        |
| `<?xml …?>`                         | tolerated and ignored                                                               |
| `<!DOCTYPE …>`                      | a parse error                                                                       |
| attribute values are just text      | attribute values are **TDC expressions** — `if="Age >= 18"` is parsed and evaluated |

The `<` and `>` you write inside `<data>` are plain characters and stay plain, which is
exactly what lets a config emit JSON, SQL or HTML without fighting an escaping layer.

> [!NOTE]
> **Why the examples say `xml`**
>
>
> The code blocks on this site are tagged `xml` so your browser colors the tags and
> attributes — a syntax highlighter's best guess, not a statement about the format.
>
> In your own editor you get the real thing: a TDC grammar and a language server with live
> error checking, completion and navigation. See
> [Editor support](getting-started/editor-support.md#top).
>

## What TDC does

- **Deterministic allocation.** [`percent="60,40"`](reference/attributes.md#top) deals
  exactly 6 and 4 in every 10 rows instead of relying on independent random draws, and
  a short run is the beginning of a long one.

- **[Hierarchical dependencies](guides/hierarchical-dependencies.md#top).** A field can
  depend on its parent's value, with dependencies nested to any required depth.

- **[Coherent related fields](guides/coherent-data.md#top).** Related values — such as a
  product name, price, and category — can be drawn from the same source row.

- **[A cast that exists before the rows do](pools/overview.md#top).** A `<pool>` builds a
  small world once — clinics, then doctors who each work at one of them — and every row
  draws a whole member of it, so this doctor is at that clinic in every row that mentions
  them. `filter=` then holds one row together: this patient's nurse works where this
  patient's doctor does.

- **[Unique values](constructs/unique-values.md#top).** Values can be generated without
  duplicates within a column.

- **[External data sources](guides/files-and-csv.md#top).** Individual values or complete
  linked rows can be read from your own data sources.

- **[A column that follows another one](generators/formula.md#top).** A weight that follows
  a height, a total that follows a price and a quantity, a rate driven by the traffic
  beside it. `<gen type="formula" expr="…">` computes a column from the others in its row,
  and a [distribution parameter](guides/statistical-distributions.md#a-parameter-can-follow-another-column)
  can be an expression too. Independent columns are what a model cannot learn anything
  from; these move together.

- **[The shape of a real sample](generators/file.md#readquantile--a-measured-sample-as-a-distribution).**
  `read="quantile"` treats your file of measurements as a distribution rather than a bag
  of values, so a thousand recorded amounts stretch to a million rows without becoming a
  comb of a thousand repeats. `sample="exact"` reproduces the sample with no sampling
  noise at all.

- **[Flexible output formats](guides/output-formats.md#top).** Generate CSV, JSON, SQL,
  YAML, or a custom format of your own.

- **[Large datasets](guides/large-outputs.md#top).** Stream millions of rows without holding
  the entire dataset in memory.

- **[Locale and country packs](data-packs/overview.md#top).** Names, addresses, medical records,
  and documents in 95 languages, and phone numbers and holidays for
  198 countries. In 117 of them, national IDs, tax
  numbers, or IBANs carry check digits computed by the official algorithm.

## Where TDC is used

- **Test automation.** Generate internally consistent fixtures, and include the seed in a
  bug report to reproduce the exact dataset in which a test failed. TDC is available both
  as a [library](bindings/typescript.md#top) and as a [command-line tool](reference/cli.md#top),
  so tests can consume generated rows directly instead of relying on fixture files that
  must be kept in sync:

```typescript
import { test, expect } from "@playwright/test";
import { TDC } from "tdcv2";

const users = new TDC({ configFile: "users.tdc" }).toArray();

for (const user of users) {
  test(`sign up ${String(user.Name)}`, async ({ page }) => {
    await page.goto("/signup");
    await page.fill("#name", String(user.Name));
    await page.fill("#age", String(user.Age));
    await page.click("#submit");
    await expect(page.getByText("Welcome")).toBeVisible();
  });
}
```

- **Load and performance testing.** Output is streamed rather than held entirely in
  memory, so large datasets do not need to fit in RAM.

- **Development.** Create demo environments, sandboxes, and seed scripts with coherent
  data that can be reproduced exactly.

- **Research and data work.** Build synthetic datasets with controlled proportions without
  relying on production data.

## When not to use TDC

- **You need a synthetic copy of a production database.** TDC invents plausible data; it
  does not learn the joint distribution of your production tables. That is a different
  problem.

- **You need to de-identify production data.** TDC generates new records; it does not mask
  or transform existing production data.

- **You need a fixed five-row fixture.** For a dataset of only a few static records,
  writing the data directly in JSON is usually simpler.

- **You need to generate load.** TDC produces test data; tools such as k6, JMeter, and
  Locust generate and send requests.

## Availability

All five are published. Equal version numbers mean the same engine: the
five are held to one contract by a shared fixture suite, so one version from any
registry produces the same bytes for the same config and seed.

| Implementation                            | Registry      | Install                      | Version              |
| :---------------------------------------- | :------------ | :--------------------------- | :------------------- |
| **[TypeScript](bindings/typescript.md#top)** | npm           | `npm i tdcv2`                | 0.7.0      |
| **[Python](bindings/python.md#top)**         | PyPI          | `pip install tdcv2`          | 0.7.0      |
| **[Rust](bindings/rust.md#top)**             | crates.io     | `cargo add tdcv2`            | 0.7.0      |
| **[C#](bindings/csharp.md#top)**             | NuGet         | `dotnet add package Tdcv2`   | 0.7.0      |
| **[Java](bindings/java.md#top)**             | Maven Central | `io.github.nickliapin:tdcv2` | 0.7.0 |

Every published package carries a starter set of data packs, so it works with
nothing else installed; the other 95 languages and
198 country packs are
[a download away](data-packs/installing-packs.md#top).

## TDC and `tdcv2` — two names

**TDC** is the language. It is what a `.tdc` file contains, what the `TDC001`-style
codes in error messages refer to, and what this documentation teaches.

**`tdcv2`** is the package and the command that run it — `npm install tdcv2`,
`pip install tdcv2`, `npx tdcv2 …`. The name carries a `v2` for a dull reason:
`tdc` was already taken on npm and PyPI by unrelated packages. It is not the
version of the language, and it does not move when the version does — `tdcv2`
will still be the package name at 1.0.

## Where to start

- **[Installation](getting-started/installation.md#top)** — requirements, and how to run a config.
- **[Your first dataset](getting-started/first-data.md#top)** — a short walkthrough.
- **[Ways to use TDC](getting-started/ways-to-use.md#top)** — from the command line, or from
  code in any of the five languages, with the config in a file or in a string.

> [!NOTE]
> These docs describe what is implemented in the current version. Anything still in
> development is marked where it appears.

---

**[Contents](./README.md#top)** · Next: [Installation](./getting-started/installation.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/intro)**
