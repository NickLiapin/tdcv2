<a name="top"></a>

**English** · [Русский](../ru/bindings/csharp.md#top) · [Español](../es/bindings/csharp.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/bindings/csharp)**

← Previous: [Java](./java.md#top) · **[Contents](../README.md#top)** · Next: [Rust](./rust.md#top) →

---

# C#

The .NET package reads the **same `.tdc` config** and, for the same seed, produces the
**same output** as the TypeScript, Python, Java and Rust implementations — byte for byte, on
all three engines and in Parquet.

Two packages: the library, and the command line as a `dotnet tool`.

## Getting it

> [!TIP]
> **On NuGet — version 0.8.0**
>
>
> ```bash
> dotnet add package Tdcv2
> ```
>
> The starter data packs are embedded in the assembly, so it works with nothing else
> installed. The command line is its own tool package — install it globally and `tdcv2` is
> on your PATH:
>
> ```bash
> dotnet tool install --global Tdcv2.Cli
> ```
>

## Using it

```csharp
using Tdcv2;

var data = new Tdc("users.tdc");
Console.WriteLine(data);

foreach (Tdc.Row row in data.Rows())
{
    Console.WriteLine(row["Gender"]);
}

data.WriteFile("users.csv");
```

## Rows, not strings

A row is the reason to use the library rather than the command line. A test that asserts
on `row["Gender"]` says what it means; the same test parsing CSV back out of a string
spends most of its lines on the parsing.

Text output and row output read the same generated values, so the two can never disagree.
The row view ignores `<block>` and the text wrappers entirely — those describe a file
format, and a row has no format.

```csharp
var data = new Tdc(new Tdc.Options
{
    ConfigFile = "users.tdc",
    Count = 100,        // overrides what <env> declared
    SeedValue = "test", // pins the run
});

Tdc.Row first = data[0];
Console.WriteLine(first["Address.city"]);  // a compound's field

// or the whole address at once
var address = (IReadOnlyDictionary<string, string>)first.Nested()["Address"];
Console.WriteLine(address["city"]);
```

A sequence that does not apply to a row returns `null`, never `""`. A column declared
`parent="Gender.Male"` has no value on a female row, and a blank would claim it had one
that happened to be empty.

## Options

|                                |                                                                        |
| ------------------------------ | ---------------------------------------------------------------------- |
| `ConfigFile` / `ConfigString`  | Exactly one of the two                                                 |
| `Count`, `SeedValue`, `Locale` | Override what `<env>` declared                                         |
| `NowMillis`                    | Pin the clock, so a test asserting on a date does not expire overnight |
| `PacksDir`, `DataPaths`        | Where packs and `@data/…` sources are found                            |
| `BaseDir`                      | The folder the config belongs to: a relative `src=` is read from it, and the project's `tdcv2.config.json` is looked for from it. Without it, the folder of the config file, or the working directory |
| `Engine` | `1`, `2` or `3` — asks for one engine. `2` throws on a config it cannot stream. `3` hands a config it cannot build to engine 1, and `EngineChoice.Downgraded` is then `true`; it throws only on a `<uniq>` group too tight to repair on disk |
| `Mode` | `"memory"` or `"disk"` — the same choice as [`--mode`](../reference/cli.md#top). `Engine` wins over it |
| `OnProgress` | A callback `(phase, done, total)`. A long run calls it hundreds of times, so keep it cheap |

`Diagnostics` carries anything the config was warned about but not refused for; errors
are thrown from the constructor, so whatever is left there is worth saying and not worth
stopping for. `SeedInfo` reports whether the seed was generated — an unseeded run is not
reproducible, which is almost never what was wanted.

## One value, without a config

`Quick.Tdc` draws a single value from the same data packs a config reads — no file,
no `<env>`, one call:

```csharp
using Tdcv2.Quick;

dynamic tdc = Quick.Tdc;

tdc.person.lastName();                              // Harris
tdc.country.usa.finance.aba_routing();              // 229939949, with its real check digit
tdc.person.lastName.many(5);                        // five of them
Quick.Seed("demo").locale("ru").person.lastName();  // pinned and in Russian
```

The last line reads the Russian pack, which you install first: `tdcv2 pack add ru`.

This is the one part of the library that is `dynamic`, and deliberately: an address
is a path through data rather than a fixed set of members, and a class per pack
folder would put a hundred thousand lines of nothing in the assembly. The cost is
that a misspelled address is caught when it runs, so the message it throws names
the nearest real address. [One value at a time](../getting-started/quick-api.md#top) is
the whole surface.

## The same names in every language

The object a run hands back answers to the same names in all five packages, spelled
each language's own way. [The table is here](same-names.md#top), and the test suites
check it rather than take it on trust.

## Requirements

.NET **6.0** or newer. See the [C# README](https://github.com/NickLiapin/tdcv2/tree/main/csharp)
for the places where .NET needed care the JVM did not — overflow, shifts, endianness, case
mapping and locale data — each of which would otherwise have changed the bytes.

---

← Previous: [Java](./java.md#top) · **[Contents](../README.md#top)** · Next: [Rust](./rust.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/bindings/csharp)**
