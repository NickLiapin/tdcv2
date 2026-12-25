# TDC — The Data Constructor

A synthetic test-data generator. The fields in a row agree with each other, shares are exact,
and every run gives the same file. Describe the rows in a short config, and get CSV, JSON,
SQL, HL7, Parquet, or any text format you define. TDC is for test fixtures, demo databases,
load tests, and training data: anywhere a row of random values that contradict each other is
worse than no data at all.

This is the Java library and command line. It is one of five implementations of the same
engine, and for the same config and seed, all five write the same bytes.

[Documentation](https://nickliapin.github.io/tdcv2/docs/intro) ·
[Source](https://github.com/NickLiapin/tdcv2) ·
[Changelog](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md)

## Install

You need Java 17 or newer.

Gradle, in `build.gradle.kts`:

```kotlin
implementation("io.github.nickliapin:tdcv2:<version>")
```

Maven, in `pom.xml`:

```xml
<dependency>
  <groupId>io.github.nickliapin</groupId>
  <artifactId>tdcv2</artifactId>
  <version><!-- the newest dated version, see below --></version>
</dependency>
```

For `<version>`, take the newest heading with a date in the
[Java changelog](https://github.com/NickLiapin/tdcv2/blob/main/java/CHANGELOG.md). Maven
Central limits how many releases it accepts from a project each month, so this jar can be a
version behind the other four packages. The
[installation page](https://nickliapin.github.io/tdcv2/docs/getting-started/installation)
prints the number that resolves in every coordinate it shows.

For the command line, take the self-contained jar with the `cli` classifier. It needs nothing
but a JDK:

```bash
curl -LO https://repo1.maven.org/maven2/io/github/nickliapin/tdcv2/<version>/tdcv2-<version>-cli.jar
java -jar tdcv2-<version>-cli.jar --help
```

Maven has no equivalent of npm's `bin`, so adding the library to a project does not put a
command on the PATH. With an alias, the commands read the same as in the other four
implementations:

```bash
alias tdcv2='java -jar /absolute/path/to/tdcv2-<version>-cli.jar'
```

`tdcv2 init` writes a project config, `tdcv2.config.json`, and three worked examples into
`tdcv2-examples/`.

## Three steps: start the way you would with Faker, go further when you need to

It is one engine and one set of data. What changes is how much you describe before you get
an answer. You can stop at the first step.

### 1. One value, no config, like Faker

Call an address, and get a string:

```java
import io.github.nickliapin.tdc.quick.Quick;

Quick tdc = Quick.tdc();

tdc.get("person.lastName"); // a different surname on every run

// …or pin a seed, and the same values come back every time:
Quick demo = Quick.seeded("demo");

demo.get("person.lastName"); // "Harris"
demo.get("person.female.firstName"); // "Crystal"
demo.get("usa.geo.city"); // "Lincoln"
demo.get("commerce.department"); // "Furniture"
demo.gen("number", "18..80"); // "66"
demo.many("person.lastName", 3); // [Hall, Matthews, Mathews]
```

There is no config and no file to write: the starter data ships inside the jar. A seed gives
the same values in all five languages, so a test that fails on generated data fails the same
way when you run it again. [Quick API](https://nickliapin.github.io/tdcv2/docs/getting-started/quick-api)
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
java -jar tdcv2-<version>-cli.jar customers.tdc -o customers.csv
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

Run it again tomorrow, on another machine, or with `pip install tdcv2` instead of the jar.
With the same seed and the same TDC version, the file is the same, byte for byte. Replace the
`<block>` with one that writes `INSERT INTO customers …`, and the same rows come out as SQL.
[Output formats](https://nickliapin.github.io/tdcv2/docs/guides/output-formats) shows JSON,
SQL, and others.

### 3. The same config from code

A row comes back as its columns. The CSV line above is only how `<block>` lays them out, and
every value is text:

```java
import io.github.nickliapin.tdc.TDC;
import java.util.List;

List<TDC.Row> rows = new TDC("customers.tdc").toArray();

rows.get(0); // {Id=1, Gender=Male, First=Alexander, Last=Reed, Plan=pro}
rows.get(0).get("First"); // "Alexander"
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
  and memory does not grow with the row count. The work is spread across CPU cores.
  [Large outputs](https://nickliapin.github.io/tdcv2/docs/guides/large-outputs) has the
  measurements.

## In Java

**An address is a string.** In TypeScript, Python, and C#, an address is a chain of members,
such as `tdc.person.lastName()`. In Java, you pass it to `get`. A method per address would
have to be generated in advance, so it could only cover the packs inside the jar. Most packs
are downloaded at run time, and `get("ru.person.lastName")` works as soon as the Russian pack
is installed. A bare address such as `person.lastName` is read against the active locale.
`seed()` and `locale()` return a new `Quick`, so two tests can hold two seeds at once.

**Rows one at a time, files of any size.** `iterate()` gives the rows without building a list.
`writeFile` writes each row as it is produced, so for most configs a run larger than memory
still fits. A file name that ends in `.parquet` writes Parquet, which needs at least one named
column in the `<block>`. A worker count spreads a large run over threads, and the count never
changes the bytes:

```java
import io.github.nickliapin.tdc.TDC;
import java.nio.file.Path;

var data = new TDC("customers.tdc");

for (TDC.Row row : data.iterate()) {
    System.out.println(row.get("Gender")); // Male, Female, Male, …
}

data.writeFile(Path.of("customers.csv")); // one thread
data.writeFile(Path.of("customers.csv"), 0); // 0 = decide from the machine
```

**Data packs.** The jar carries a starter set: `common`, `en`, and the USA country pack.
Everything else comes from the shared pack registry, through `tdcv2 pack add germany` on the
command line or `DataPacks.install(projectDir, "ru", "france")` in code. All five
implementations read the same registry, the same `tdcv2.config.json`, and the same pack store,
so a pack installed from Java is one the others find. `tdcv2 pack --registry` also takes a
`file:` address, for an offline mirror or a folder on a share.

The [Java page](https://nickliapin.github.io/tdcv2/docs/bindings/java) of the documentation has
the rest of the API.

## Draw the shape of your data

A spread is usually a number: plus or minus so much. In TDC, you can draw it. Draw two
borders, and the data falls between them:

```xml
<gen type="pattern"
     upper="0,85 25,75 50,64 75,77 100,87"
     lower="0,35 25,45 50,46 75,33 100,13"
     y_range="0..100"/>
```

Where the corridor narrows, the values crowd together, and where it widens, so does the
spread. [How the pattern generator reads a drawing](https://nickliapin.github.io/tdcv2/docs/generators/pattern).

## Other implementations

The same engine is also published for TypeScript ([npm](https://www.npmjs.com/package/tdcv2)), Python
([PyPI](https://pypi.org/project/tdcv2/)), C# ([NuGet](https://www.nuget.org/packages/Tdcv2.Cli)),
and Rust ([crates.io](https://crates.io/crates/tdcv2)).

## Building from source

From a checkout, in this folder:

```bash
./gradlew cliJar
java -jar build/libs/tdcv2-<version>-cli.jar customers.tdc
./gradlew test
```

`<version>` is the one in `build.gradle.kts`. The build compiles through a Gradle toolchain
pinned to Java 17, so Gradle needs to find a JDK 17 on the machine. The Gradle wrapper
downloads Gradle itself, so nothing else needs a global install. The parser is generated from
the shared grammar in `../grammar/`, and the tests read the shared fixtures in `../fixtures/`
and the data packs in `../data/packs/`. The one runtime dependency is the ANTLR runtime.

## License

[MIT](https://github.com/NickLiapin/tdcv2/blob/main/LICENSE). Copyright (c) 2026 Nikolai Liapin.
