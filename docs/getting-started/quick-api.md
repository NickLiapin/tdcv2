<a name="top"></a>

**English** · [Русский](../ru/getting-started/quick-api.md#top) · [Español](../es/getting-started/quick-api.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/getting-started/quick-api)**

← Previous: [Ways to use TDC](./ways-to-use.md#top) · **[Contents](../README.md#top)** · Next: [Your first dataset](./first-data.md#top) →

---

# Quick API — one value at a time

Sometimes you don't want a dataset. You want a surname, here, on this line of a
test — the job a faker library does. TDC answers that from the same data packs
its configs draw on, so the name in your unit test and the name in your million-row
fixture come from one list.

All five implementations have it, and the same seed gives the same value in each:

#### TypeScript

```typescript
import { tdc } from 'tdcv2';

tdc.person.lastName(); // Harris
```

#### Python

```python
from tdcv2 import tdc

tdc.person.lastName()  # Harris
```

#### Java

```java
import io.github.nickliapin.tdc.quick.Quick;

Quick tdc = Quick.tdc();

tdc.get("person.lastName");  // Harris
```

#### C#

```csharp
using Tdcv2.Quick;

dynamic tdc = Quick.Tdc;

tdc.person.lastName();  // Harris
```

#### Rust

```rust
use tdcv2::quick::Quick;

let mut tdc = Quick::new();

tdc.get("person.lastName")?;  // Harris
```

That is the whole API. Everything below is that one call with something in front
of it.

Every value shown on this page was drawn under the seed `demo`, so you can
reproduce it. Without a seed each call is fresh; [Making it
repeat](#making-it-repeat) is where the seed goes.

> [!NOTE]
> **This is the loose-values drawer**
>
> Every call is independent. Nothing here ties one value to another — no `parent=`,
> no `<switch>` on a drawn column, no `uniq`, no `<compute>`. A **coherent record**
> is a config; see [Your first dataset](first-data.md#top). Use
> this when the values genuinely don't need to agree with each other.

## One rule: a dot is a dot

`person.male.firstName` in your code is `person.male.firstName` in a config and in
the reference. There is no second vocabulary to learn.

#### TypeScript

```typescript
tdc.person.lastName(); // Harris
tdc.person.male.firstName(); // Arthur
tdc.person.female.firstName(); // Crystal
tdc.company.industry(); // Logistics
tdc.color.name(); // Rose
tdc.food.dish(); // Burrito
```

#### Python

```python
tdc.person.lastName()          # Harris
tdc.person.male.firstName()    # Arthur
tdc.person.female.firstName()  # Crystal
tdc.company.industry()         # Logistics
tdc.color.name()               # Rose
tdc.food.dish()                # Burrito
```

#### Java

```java
tdc.get("person.lastName");          // Harris
tdc.get("person.male.firstName");    // Arthur
tdc.get("person.female.firstName");  // Crystal
tdc.get("company.industry");         // Logistics
tdc.get("color.name");               // Rose
tdc.get("food.dish");                // Burrito
```

#### C#

```csharp
tdc.person.lastName();          // Harris
tdc.person.male.firstName();    // Arthur
tdc.person.female.firstName();  // Crystal
tdc.company.industry();         // Logistics
tdc.color.name();               // Rose
tdc.food.dish();                // Burrito
```

#### Rust

```rust
tdc.get("person.lastName")?;          // Harris
tdc.get("person.male.firstName")?;    // Arthur
tdc.get("person.female.firstName")?;  // Crystal
tdc.get("company.industry")?;         // Logistics
tdc.get("color.name")?;               // Rose
tdc.get("food.dish")?;                // Burrito
```

The segments are spelled the way the packs spell them, camelCase and all, in
Python and C# as much as in TypeScript. They are not names the library chose;
renaming them per language would be a second vocabulary to keep in step with the
reference, with a config, and with four other implementations.

A bare address is read against the **active locale**, exactly as in a config. In
`en` you get `Price`; switch the locale to `ru` and the same line gives you a Russian
surname. Every language but English is a pack you install first: `tdcv2 pack add ru`.

> [!NOTE]
> **Two spellings, one address**
>
> TypeScript, Python and C# walk the address as members — `tdc.person.lastName()` —
> because each of those languages can answer for a member that does not exist until
> it is asked for. Java and Rust take the address as a string instead.
>
> That is a decision, not a gap. The member shape needs one generated method per
> address, and a generated surface can only cover the packs inside the artifact.
> Most packs are downloaded at run time, so a generated `tdc.lang().ru()` would not
> exist for a pack that was installed a minute ago, while `get("ru.person.lastName")`
> works the moment the download finishes.

## Naming a pack outright

An address can reach past the active locale and name a pack. Java and Rust write
that address as it is. TypeScript, Python and C# put `common`, `country` or `lang`
in front of it — those three words carry no meaning inside an address, and they
are there so the completion list at `tdc.` stays a list of categories rather than
a wall of pack codes.

| Reaches                                      | TypeScript, Python, C#          | Java, Rust             |
| :------------------------------------------- | :------------------------------ | :--------------------- |
| the active locale                            | `tdc.person.lastName()`         | `"person.lastName"`    |
| the shared pack — the same in every language | `tdc.common.id.uuid()`          | `"common.id.uuid"`     |
| one country's pack                           | `tdc.country.usa.docs.ssn()`    | `"usa.docs.ssn"`       |
| one language's pack                          | `tdc.lang.ru.person.lastName()` | `"ru.person.lastName"` |

#### TypeScript

```typescript
tdc.common.id.uuid(); // 3ff6ff76-6ea7-4fad-8b99-3075a14cc7e9
tdc.common.internet.email(); // u99o89qpeo@alpha-qu8y3h.example
tdc.common.finance.iban(); // DE62299399441396459682
tdc.common.finance.currency(); // Norwegian Krone

tdc.country.usa.docs.ssn(); // 699209702
tdc.country.usa.finance.aba_routing(); // 229939949
```

#### Python

```python
tdc.common.id.uuid()                   # 3ff6ff76-6ea7-4fad-8b99-3075a14cc7e9
tdc.common.internet.email()            # u99o89qpeo@alpha-qu8y3h.example
tdc.common.finance.iban()              # DE62299399441396459682
tdc.common.finance.currency()          # Norwegian Krone

tdc.country.usa.docs.ssn()             # 699209702
tdc.country.usa.finance.aba_routing()  # 229939949
```

#### Java

```java
tdc.get("common.id.uuid");              // 3ff6ff76-6ea7-4fad-8b99-3075a14cc7e9
tdc.get("common.internet.email");       // u99o89qpeo@alpha-qu8y3h.example
tdc.get("common.finance.iban");         // DE62299399441396459682
tdc.get("common.finance.currency");     // Norwegian Krone

tdc.get("usa.docs.ssn");                // 699209702
tdc.get("usa.finance.aba_routing");     // 229939949
```

#### C#

```csharp
tdc.common.id.uuid();                   // 3ff6ff76-6ea7-4fad-8b99-3075a14cc7e9
tdc.common.internet.email();            // u99o89qpeo@alpha-qu8y3h.example
tdc.common.finance.iban();              // DE62299399441396459682
tdc.common.finance.currency();          // Norwegian Krone

tdc.country.usa.docs.ssn();             // 699209702
tdc.country.usa.finance.aba_routing();  // 229939949
```

#### Rust

```rust
tdc.get("common.id.uuid")?;             // 3ff6ff76-6ea7-4fad-8b99-3075a14cc7e9
tdc.get("common.internet.email")?;      // u99o89qpeo@alpha-qu8y3h.example
tdc.get("common.finance.iban")?;        // DE62299399441396459682
tdc.get("common.finance.currency")?;    // Norwegian Krone

tdc.get("usa.docs.ssn")?;               // 699209702
tdc.get("usa.finance.aba_routing")?;    // 229939949
```

The IBAN and the routing number carry real check digits, the same ones a config would
produce.

## An address that isn't installed says so

`common`, `en` and the USA pack ship inside all five artifacts. Anything else is a
download away, and asking for it before it is there gets you a named failure
rather than a blank:

#### TypeScript

```typescript
tdc.lang.ru.person.lastName();
// TdcQuickError: the "ru" pack is not installed, so "ru.person.lastName" cannot be
// drawn. Install it with `tdcv2 pack add ru` (run `tdcv2 init` once first, to say
// where packs go).
```

#### Python

```python
tdc.lang.ru.person.lastName()
# TdcQuickError: the "ru" pack is not installed, so "ru.person.lastName" cannot be
# drawn. Install it with `tdcv2 pack add ru` (run `tdcv2 init` once first, to say
# where packs go).
```

#### Java

```java
tdc.get("ru.person.lastName");
// TdcQuickException: the "ru" pack is not installed, so "ru.person.lastName" cannot
// be drawn. Install it with `java -jar tdcv2-cli.jar pack add ru` — or `tdcv2 pack
// add ru` if you have aliased the CLI jar — after `java -jar tdcv2-cli.jar init`
// once, to say where packs go.
```

#### C#

```csharp
tdc.lang.ru.person.lastName();
// TdcQuickException: the "ru" pack is not installed, so "ru.person.lastName" cannot
// be drawn. Install it with `tdcv2 pack add ru` (run `tdcv2 init` once first, to say
// where packs go).
```

#### Rust

```rust
tdc.get("ru.person.lastName");
// Err(QuickError): the "ru" pack is not installed, so "ru.person.lastName" cannot be
// drawn. Install it with `tdcv2 pack add ru` (run `tdcv2 init` once first, to say
// where packs go).
```

Only Java's wording differs, and only because Maven puts nothing on the `PATH`:
advice to run `tdcv2` would be advice a Java reader cannot type. The command line
itself is the same in all five. See [Installing
packs](../data-packs/installing-packs.md#top).

A misspelled segment is a different failure, and says so: `person.lastNam` comes
back as `unknown address "person.lastNam" (locale "en"). Did you mean
"en.person.lastName"?`

## Many at once

Ask for `n` values in one call instead of calling in a loop — it is one draw of
`n` values, not `n` draws of one.

#### TypeScript

```typescript
tdc.person.lastName.many(5);
// [ 'Harris', 'Hall', 'Matthews', 'Mathews', 'Snyder' ]
```

#### Python

```python
tdc.person.lastName.many(5)
# ['Harris', 'Hall', 'Matthews', 'Mathews', 'Snyder']
```

#### Java

```java
List<String> names = tdc.many("person.lastName", 5);
// [Harris, Hall, Matthews, Mathews, Snyder]
```

#### C#

```csharp
IReadOnlyList<string> names = tdc.person.lastName.many(5);
// Harris, Hall, Matthews, Mathews, Snyder
```

#### Rust

```rust
let names = tdc.many("person.lastName", 5)?;
// ["Harris", "Hall", "Matthews", "Mathews", "Snyder"]
```

## Making it repeat

By default every call is fresh — that is what you want in a scratch script. Pin a
seed and the values become part of the test rather than a variable in it. Pinning
a seed also returns a **new** object rather than changing the one you called it
on, so two tests can hold different seeds at the same time. The `ru` lines below need the
Russian pack: `tdcv2 pack add ru`.

#### TypeScript

```typescript
const t = tdc.seed('demo');
t.person.lastName(); // Harris, on every run

const ru = tdc.seed('fixtures').locale('ru');
const en = tdc.seed('fixtures').locale('en');
ru.person.lastName(); // Сегал
en.person.lastName(); // Thomas
```

#### Python

```python
t = tdc.seed("demo")
t.person.lastName()   # Harris, on every run

ru = tdc.seed("fixtures").locale("ru")
en = tdc.seed("fixtures").locale("en")
ru.person.lastName()  # Сегал
en.person.lastName()  # Thomas
```

#### Java

```java
Quick t = Quick.seeded("demo");
t.get("person.lastName");   // Harris, on every run

Quick ru = Quick.seeded("fixtures").locale("ru");
Quick en = Quick.seeded("fixtures").locale("en");
ru.get("person.lastName");  // Сегал
en.get("person.lastName");  // Thomas
```

#### C#

```csharp
dynamic t = Quick.Seed("demo");
t.person.lastName();   // Harris, on every run

dynamic ru = Quick.Seed("fixtures").locale("ru");
dynamic en = Quick.Seed("fixtures").locale("en");
ru.person.lastName();  // Сегал
en.person.lastName();  // Thomas
```

#### Rust

```rust
let mut t = Quick::seeded("demo");
t.get("person.lastName")?;   // Harris, on every run

let mut ru = Quick::seeded("fixtures").locale("ru");
let mut en = Quick::seeded("fixtures").locale("en");
ru.get("person.lastName")?;  // Сегал
en.get("person.lastName")?;  // Thomas
```

## Generators without a pack

The engine's own generators are reachable too, for the values that come from a
rule rather than from a list. They take attributes instead of an address, so they
live under one name of their own — pack categories are already called `date`,
`text` and `word`, which leaves the top level occupied.

#### TypeScript

```typescript
tdc.gen.number('18..80'); // 66
tdc.gen.regex('[A-Z]{2}-[0-9]{4}'); // FZ-3994
```

#### Python

```python
tdc.gen.number("18..80")             # 66
tdc.gen.regex("[A-Z]{2}-[0-9]{4}")   # FZ-3994
```

#### Java

```java
tdc.gen("number", "18..80");            // 66
tdc.gen("regex", "[A-Z]{2}-[0-9]{4}");  // FZ-3994
```

#### C#

```csharp
tdc.gen.number("18..80");            // 66
tdc.gen.regex("[A-Z]{2}-[0-9]{4}");  // FZ-3994
```

#### Rust

```rust
tdc.gen("number", &[("value", "18..80")])?;            // 66
tdc.gen("regex", &[("value", "[A-Z]{2}-[0-9]{4}")])?;  // FZ-3994
```

The string is shorthand for `value=`. Every other attribute is passed by name: an object in
TypeScript, keyword arguments in Python, a `Map` in Java, a `Dictionary` in C#, a slice of
pairs in Rust.

TypeScript, Python and C# also take a number or a boolean as it is, for an attribute and for the
seed. It becomes the text a config would hold, so `length: 5` is `length="5"`, and `tdc.seed(42)`
draws what `tdc.seed('42')` draws. Java and Rust ask for text.

Asking for several values at once works on generators as it does on addresses:

#### TypeScript

```typescript
tdc.gen.date({ from: '2020-01-01', to: '2020-12-31', format: 'DD.MM.YYYY' }); // 11.10.2020
tdc.gen.number({ distribution: 'normal', mean: '170', sd: '10' }); // 172
tdc.gen.number.many(5, '1..9'); // [ '7', '6', '8', '6', '3' ]
tdc.gen.number('50'); // always '50' — one number is a value, not a range
tdc.gen.number('10,20,35'); // one of the three

tdc.country.usa.finance.aba_routing({ prefix: '12' }); // 122993998
```

#### Python

```python
tdc.gen.date(**{"from": "2020-01-01", "to": "2020-12-31", "format": "DD.MM.YYYY"})  # 11.10.2020
tdc.gen.number(distribution="normal", mean="170", sd="10")  # 172
tdc.gen.number.many(5, "1..9")  # ['7', '6', '8', '6', '3']
tdc.gen.number("50")  # always '50' — one number is a value, not a range
tdc.gen.number("10,20,35")  # one of the three

tdc.country.usa.finance.aba_routing(prefix="12")  # 122993998
```

#### Java

```java
tdc.gen("date", Map.of("from", "2020-01-01", "to", "2020-12-31", "format", "DD.MM.YYYY"));  // 11.10.2020
tdc.gen("number", Map.of("distribution", "normal", "mean", "170", "sd", "10"));  // 172
tdc.genMany("number", "1..9", 5);  // [7, 6, 8, 6, 3]
tdc.gen("number", "50");  // always '50' — one number is a value, not a range
tdc.gen("number", "10,20,35");  // one of the three

tdc.get("usa.finance.aba_routing", Map.of("prefix", "12"));  // 122993998
```

#### C#

```csharp
tdc.gen.date(new Dictionary<string, string>
{
    ["from"] = "2020-01-01", ["to"] = "2020-12-31", ["format"] = "DD.MM.YYYY",
});  // 11.10.2020
tdc.gen.number(new Dictionary<string, string>
{
    ["distribution"] = "normal", ["mean"] = "170", ["sd"] = "10",
});  // 172
tdc.gen.number.many(5, "1..9");  // 7, 6, 8, 6, 3
tdc.gen.number("50");  // always '50' — one number is a value, not a range
tdc.gen.number("10,20,35");  // one of the three

tdc.country.usa.finance.aba_routing(new Dictionary<string, string> { ["prefix"] = "12" });  // 122993998
```

#### Rust

```rust
tdc.gen("date", &[("from", "2020-01-01"), ("to", "2020-12-31"), ("format", "DD.MM.YYYY")])?;  // 11.10.2020
tdc.gen("number", &[("distribution", "normal"), ("mean", "170"), ("sd", "10")])?;  // 172
tdc.gen_many("number", &[("value", "1..9")], 5)?;  // ["7", "6", "8", "6", "3"]
tdc.gen("number", &[("value", "50")])?;  // always '50' — one number is a value, not a range
tdc.gen("number", &[("value", "10,20,35")])?;  // one of the three

tdc.get_with("usa.finance.aba_routing", &[("prefix", "12")])?;  // 122993998
```

An address takes parameters the same way, where the pack declares any: in the last line, `prefix` pins the two leading digits and the pack draws the rest and computes the check digit. An address that declares none refuses an unknown one by name rather than ignoring it.

Every generator and its attributes are in [the generators
reference](../generators/number.md#top).

## Values are always strings

Including numbers and dates. The engine's world is text — that is what lets one
config produce CSV, SQL and JSON without changing — and a return type that varied
with the address would be a different contract in each of the five. Convert at the
call site when you need a number:

#### TypeScript

```typescript
const age = Number(tdc.gen.number('18..80'));
```

#### Python

```python
age = int(tdc.gen.number("18..80"))
```

#### Java

```java
int age = Integer.parseInt(tdc.gen("number", "18..80"));
```

#### C#

```csharp
int age = int.Parse(tdc.gen.number("18..80"));
```

#### Rust

```rust
let age: u32 = tdc.gen("number", &[("value", "18..80")])?.parse()?;
```

## When to use a config instead

Reach for a config the moment two values have to agree: a city that belongs to its
country, an order total that matches its lines, a 30% share that has to be exactly
30%. That is what the rest of this documentation is about, and it starts at [Your
first dataset](first-data.md#top).

## See also

- **[TypeScript](../bindings/typescript.md#top)**, **[Python](../bindings/python.md#top)**, **[Java](../bindings/java.md#top)**, **[C#](../bindings/csharp.md#top)**, **[Rust](../bindings/rust.md#top)** — the same five packages, for whole datasets.
- **[Data packs](../data-packs/overview.md#top)** — what a pack is and how addresses are organized.
- **[Installing packs](../data-packs/installing-packs.md#top)** — adding the other languages and countries.

---

← Previous: [Ways to use TDC](./ways-to-use.md#top) · **[Contents](../README.md#top)** · Next: [Your first dataset](./first-data.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/getting-started/quick-api)**
