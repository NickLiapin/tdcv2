<a name="top"></a>

**English** · [Русский](../ru/getting-started/ways-to-use.md#top) · [Español](../es/getting-started/ways-to-use.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/getting-started/ways-to-use)**

← Previous: [Installation](./installation.md#top) · **[Contents](../README.md#top)** · Next: [Quick API — one value at a time](./quick-api.md#top) →

---

# Ways to use TDC

TDC is a library first. Called from code, a run gives you rows as objects in your own
language, not a file. Writing a file is one of the things you can do with those rows.

Every example on this page reads the same config, `customers.tdc` from the
[introduction](../intro.md#top): 1,000 customers, each with a gender, a first name that
matches it, a last name, and a plan. For the same seed, all five languages get the same
rows from it.

<details>
<summary>customers.tdc</summary>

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

</details>

## One value, no config

When the fields do not have to agree with each other, you do not need a config. Ask for
one value:

#### TypeScript

```typescript
import { tdc } from "tdcv2";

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

[One value at a time](quick-api.md#top) lists everything you can ask for.

## From the command line

The command reads the config and writes the rows as text, laid out by the `<block>`:

```bash
npx tdcv2 customers.tdc                        # all 1,000 rows, to the screen
npx tdcv2 customers.tdc -o customers.csv       # to a file
npx tdcv2 customers.tdc --count 5 --seed demo  # a different size and seed, for this run only
npx tdcv2 customers.tdc | head -n 3            # into another program
```

`npx` is for the npm package. After `pip install`, `cargo install`, or
`dotnet tool install`, the command is plain `tdcv2`, and the Java one is
`java -jar tdcv2-0.7.0-cli.jar`. The options are the same in all five.
[Installation](installation.md#top) and the [CLI reference](../reference/cli.md#top) cover the
rest.

## From code: rows as objects

Load the config, and each row comes back as an object of your language, keyed by column
name. Every value is text. The `<block>` plays no part here: it describes the text output,
and a row has no layout.

#### TypeScript

```typescript
import { TDC } from "tdcv2";

const rows = new TDC({ configFile: "customers.tdc" }).toArray();

rows[0];       // { Id: '1', Gender: 'Male', First: 'Alexander', Last: 'Reed', Plan: 'pro' }
rows[0].First; // 'Alexander'
```

#### Python

```python
from tdcv2 import TDC

rows = list(TDC("customers.tdc"))

rows[0]           # {'Id': '1', 'Gender': 'Male', 'First': 'Alexander', 'Last': 'Reed', 'Plan': 'pro'}
rows[0]["First"]  # 'Alexander'
```

#### Java

```java
import io.github.nickliapin.tdc.TDC;
import java.util.List;

List<TDC.Row> rows = new TDC("customers.tdc").toArray();

rows.get(0);               // {Id=1, Gender=Male, First=Alexander, Last=Reed, Plan=pro}
rows.get(0).get("First");  // "Alexander"
```

#### C#

```csharp
using Tdcv2;

var rows = new Tdc("customers.tdc").ToArray();

Console.WriteLine(rows[0]);           // {Id=1, Gender=Male, First=Alexander, Last=Reed, Plan=pro}
Console.WriteLine(rows[0]["First"]);  // Alexander
```

#### Rust

```rust
use tdcv2::Tdc;

let data = Tdc::from_file("customers.tdc")?;
let rows = data.to_array();

rows[0].get("First");  // Some("Alexander")
```

A column that does not apply to a row, such as one declared with `parent=`, has no value
there: `undefined` in TypeScript, `None` in Python and Rust, and `null` in Java and C#.
It is never an empty string.

## The config inside your code

A config does not have to be a file. Pass its text instead, and the config stays next to
the code that reads it. A test written this way needs no file beside it.

#### TypeScript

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

Inside a JavaScript template literal, write `\${{` rather than `${{`. Otherwise
JavaScript reads `${…}` as its own placeholder.

#### Python

```python
from tdcv2 import TDC

config = """
<tdc>
  <env count="4" seed="demo">
    <sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
    <switch name="Name" on="Gender">
      <case is="Male"><gen type="template" value="person.male.firstName"/></case>
      <case is="Female"><gen type="template" value="person.female.firstName"/></case>
    </switch>
    <sequence name="Age"><gen type="number" value="18..65"/></sequence>
  </env>
  <block><line><data>${{Gender}},${{Name}},${{Age}}</data></line></block>
</tdc>
"""

TDC(config_string=config).to_array()
# [{'Gender': 'Male', 'Name': 'Adolfo', 'Age': '59'},
#  {'Gender': 'Male', 'Name': 'Timothy', 'Age': '18'},
#  {'Gender': 'Male', 'Name': 'William', 'Age': '53'},
#  {'Gender': 'Female', 'Name': 'Diana', 'Age': '24'}]
```

#### Java

```java
import io.github.nickliapin.tdc.TDC;

String config = """
    <tdc>
      <env count="4" seed="demo">
        <sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
        <switch name="Name" on="Gender">
          <case is="Male"><gen type="template" value="person.male.firstName"/></case>
          <case is="Female"><gen type="template" value="person.female.firstName"/></case>
        </switch>
        <sequence name="Age"><gen type="number" value="18..65"/></sequence>
      </env>
      <block><line><data>${{Gender}},${{Name}},${{Age}}</data></line></block>
    </tdc>
    """;

TDC.options().configString(config).build().toArray();
// [{Gender=Male, Name=Adolfo, Age=59}, {Gender=Male, Name=Timothy, Age=18},
//  {Gender=Male, Name=William, Age=53}, {Gender=Female, Name=Diana, Age=24}]
```

#### C#

```csharp
using Tdcv2;

var config = """
    <tdc>
      <env count="4" seed="demo">
        <sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
        <switch name="Name" on="Gender">
          <case is="Male"><gen type="template" value="person.male.firstName"/></case>
          <case is="Female"><gen type="template" value="person.female.firstName"/></case>
        </switch>
        <sequence name="Age"><gen type="number" value="18..65"/></sequence>
      </env>
      <block><line><data>${{Gender}},${{Name}},${{Age}}</data></line></block>
    </tdc>
    """;

new Tdc(new Tdc.Options { ConfigString = config }).ToArray();
// {Gender=Male, Name=Adolfo, Age=59}, {Gender=Male, Name=Timothy, Age=18},
// {Gender=Male, Name=William, Age=53}, {Gender=Female, Name=Diana, Age=24}
```

The `"""` raw string needs C# 11, the default from the .NET 7 SDK on.

#### Rust

```rust
use tdcv2::Tdc;

let config = r#"
<tdc>
  <env count="4" seed="demo">
    <sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
    <switch name="Name" on="Gender">
      <case is="Male"><gen type="template" value="person.male.firstName"/></case>
      <case is="Female"><gen type="template" value="person.female.firstName"/></case>
    </switch>
    <sequence name="Age"><gen type="number" value="18..65"/></sequence>
  </env>
  <block><line><data>${{Gender}},${{Name}},${{Age}}</data></line></block>
</tdc>"#;

let users = Tdc::from_string(config)?;
users.get_at(0).unwrap().get("Name");  // Some("Adolfo")
```

A relative `src=` in a config file is read from that file's folder. A config passed as
text has no folder, so give the run a base directory if the config reads files. Each
language's page names the option.

## Change the size and the seed from code

What you pass when you create the run wins over `<env>`. The same file can give 5 rows to
a unit test and a million to a load test.

#### TypeScript

```typescript
const data = new TDC({ configFile: "customers.tdc", count: 5, seed: "demo" });
```

#### Python

```python
data = TDC("customers.tdc", count=5, seed="demo")
```

#### Java

```java
TDC data = TDC.options().configFile("customers.tdc").count(5).seed("demo").build();
```

#### C#

```csharp
var data = new Tdc(new Tdc.Options { ConfigFile = "customers.tdc", Count = 5, SeedValue = "demo" });
```

#### Rust

```rust
use tdcv2::{Options, Tdc};

let data = Tdc::new(Options {
    config_file: Some("customers.tdc".into()),
    count: Some(5),
    seed: Some("demo".into()),
    ..Options::default()
})?;
```

A config with dates also takes the time the run treats as now. Set it in a test: without
it, the run reads the clock, and the same seed gives different dates tomorrow. The option
is `now` in TypeScript and Python, `now(…)` in Java, `NowMillis` in C#, and `now_millis`
in Rust.

## What you can do with a run

#### TypeScript

```typescript
const data = new TDC({ configFile: "customers.tdc" });

for (const row of data.iterate()) {
  // one row at a time, without holding all 1,000
}
data.getAt(41);                  // one row by its position: the customer with Id 42
data.count();                    // 1000
data.toString();                 // the whole output as text, laid out by the <block>
data.writeFile("customers.csv"); // the same text, written to a file
```

#### Python

```python
data = TDC("customers.tdc")

for row in data:
    ...                              # one row at a time, without holding all 1,000
data[41]                             # one row by its position: the customer with Id 42
len(data)                            # 1000
str(data)                            # the whole output as text, laid out by the <block>
data.write_file("customers.csv")     # the same text, written to a file
```

#### Java

```java
TDC data = new TDC("customers.tdc");

for (TDC.Row row : data.iterate()) {
  // one row at a time, without holding all 1,000
}
data.getAt(41);                           // one row by its position: the customer with Id 42
data.count();                             // 1000
data.toString();                          // the whole output as text, laid out by the <block>
data.writeFile(Path.of("customers.csv")); // the same text, written to a file
```

#### C#

```csharp
var data = new Tdc("customers.tdc");

foreach (Tdc.Row row in data.Rows())
{
    // one row at a time, without holding all 1,000
}
var row = data[41];               // one row by its position: the customer with Id 42
var count = data.Count;           // 1000
var text = data.ToString();       // the whole output as text, laid out by the <block>
data.WriteFile("customers.csv");  // the same text, written to a file
```

#### Rust

```rust
let data = Tdc::from_file("customers.tdc")?;

for row in data.rows() {
    // walks the rows; the finished run is already in memory
}
data.get_at(41);                     // one row by its position: the customer with Id 42
data.count();                        // 1000
data.to_string();                    // the whole output as text, laid out by the <block>
data.write_file("customers.csv")?;   // the same text, written to a file
```

These calls have the same names in all five languages, each spelled its own language's
way. [The same names everywhere](../bindings/same-names.md#top) has the full table, including
the run as columns rather than rows.

## In a test

A row goes straight into the code you are testing. In each tab below, every one of 20
customers becomes a test case of its own. `signUp` stands for your code.

#### TypeScript

```typescript
import { test } from "node:test";
import assert from "node:assert/strict";
import { TDC } from "tdcv2";

const customers = new TDC({ configFile: "customers.tdc", count: 20 }).toArray();

for (const customer of customers) {
  test(`signs up ${customer.First} ${customer.Last}`, () => {
    const account = signUp(customer);
    assert.equal(account.plan, customer.Plan);
  });
}
```

#### Python

```python
import pytest
from tdcv2 import TDC

@pytest.mark.parametrize("customer", TDC("customers.tdc", count=20).to_array())
def test_sign_up(customer):
    account = sign_up(customer)
    assert account.plan == customer["Plan"]
```

#### Java

```java
import static org.junit.jupiter.api.Assertions.assertEquals;

import io.github.nickliapin.tdc.TDC;
import java.util.List;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class SignUpTest {
  static List<TDC.Row> customers() {
    return TDC.options().configFile("customers.tdc").count(20).build().toArray();
  }

  @ParameterizedTest
  @MethodSource("customers")
  void signsUp(TDC.Row customer) {
    var account = signUp(customer);
    assertEquals(customer.get("Plan"), account.plan());
  }
}
```

#### C#

```csharp
using Tdcv2;
using Xunit;

public class SignUpTests
{
    public static IEnumerable<object[]> Customers() =>
        new Tdc(new Tdc.Options { ConfigFile = "customers.tdc", Count = 20 })
            .Rows()
            .Select(customer => new object[] { customer });

    [Theory]
    [MemberData(nameof(Customers))]
    public void SignsUp(Tdc.Row customer)
    {
        var account = SignUp(customer);
        Assert.Equal(customer["Plan"], account.Plan);
    }
}
```

.NET runs tests from the build folder, so mark `customers.tdc` in the project file to be
copied there: `<None Include="customers.tdc" CopyToOutputDirectory="PreserveNewest" />`.

#### Rust

```rust
use tdcv2::{Options, Tdc};

#[test]
fn every_customer_signs_up() {
    let data = Tdc::new(Options {
        config_file: Some("customers.tdc".into()),
        count: Some(20),
        ..Options::default()
    })
    .unwrap();

    for customer in data.rows() {
        let account = sign_up(&customer);
        assert_eq!(customer.get("Plan"), Some(account.plan.as_str()));
    }
}
```

Rust has no parameterized tests of its own, so one test walks all 20 rows.

## What's next

- **[Your first dataset](first-data.md#top)** walks through writing a config from scratch.
- **The page for your language** has every option:
  [TypeScript](../bindings/typescript.md#top), [Python](../bindings/python.md#top),
  [Java](../bindings/java.md#top), [C#](../bindings/csharp.md#top), and
  [Rust](../bindings/rust.md#top).

---

← Previous: [Installation](./installation.md#top) · **[Contents](../README.md#top)** · Next: [Quick API — one value at a time](./quick-api.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/getting-started/ways-to-use)**
