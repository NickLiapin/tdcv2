<a name="top"></a>

[English](../../getting-started/ways-to-use.md#top) · **Русский** · [Español](../../es/getting-started/ways-to-use.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/getting-started/ways-to-use)**

← Назад: [Установка](./installation.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Quick API — по одному значению](./quick-api.md#top) →

---

# Способы работы с TDC

TDC — это прежде всего библиотека. Из кода запуск отдаёт строки как объекты вашего
языка, а не файл. Записать файл — лишь одно из того, что можно сделать с этими строками.

Все примеры на этой странице читают один и тот же конфиг — `customers.tdc` из
[введения](../intro.md#top): 1000 клиентов, у каждого пол, подходящее к нему имя, фамилия и
тариф. При одном и том же сиде все пять языков получают из него одинаковые строки.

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

## Одно значение без конфига

Если поля не обязаны согласовываться друг с другом, конфиг не нужен. Попросите одно
значение:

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

Всё, что можно попросить, перечислено на странице [Quick API](quick-api.md#top).

## Из командной строки

Команда читает конфиг и пишет строки текстом, в раскладке `<block>`:

```bash
npx tdcv2 customers.tdc                        # все 1000 строк — на экран
npx tdcv2 customers.tdc -o customers.csv       # в файл
npx tdcv2 customers.tdc --count 5 --seed demo  # другой размер и сид, только для этого запуска
npx tdcv2 customers.tdc | head -n 3            # в другую программу
```

`npx` нужен для пакета из npm. После `pip install`, `cargo install` или
`dotnet tool install` команда называется просто `tdcv2`, а в Java это
`java -jar tdcv2-0.7.0-cli.jar`. Параметры во всех пяти одинаковые.
Остальное — на страницах [Установка](installation.md#top) и [CLI](../reference/cli.md#top).

## Из кода: строки как объекты

Загрузите конфиг, и каждая строка придёт объектом вашего языка с ключами по именам
колонок. Все значения — текст. `<block>` здесь ни при чём: он описывает текстовый вывод, а
у строки-объекта раскладки нет.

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

Колонка, которая к строке не относится (например, объявленная с `parent=`), не имеет
там значения: `undefined` в TypeScript, `None` в Python и Rust, `null` в Java и C#.
Пустой строкой она не бывает никогда.

## Конфиг прямо в коде

Конфиг не обязан быть файлом. Передайте вместо пути его текст, и конфиг будет лежать
рядом с кодом, который его читает. Тесту, написанному так, файл рядом не нужен.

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

В шаблонной строке JavaScript пишите `\${{`, а не `${{`. Иначе JavaScript прочитает
`${…}` как свою подстановку.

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

Сырая строка `"""` требует C# 11 — он включён по умолчанию начиная с .NET 7 SDK.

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

Относительный `src=` в файле конфига читается из папки этого файла. У конфига,
переданного текстом, папки нет, поэтому, если конфиг читает файлы, укажите запуску базовую
папку. Как называется этот параметр, сказано на странице вашего языка.

## Размер и сид из кода

То, что вы передаёте при создании запуска, важнее `<env>`. Один и тот же файл может
дать 5 строк юнит-тесту и миллион — нагрузочному.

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

Конфигу с датами можно передать и момент, который запуск считает «сейчас». Задавайте
его в тестах: без него запуск смотрит на часы, и завтра тот же сид даст другие даты.
Параметр называется `now` в TypeScript и Python, `now(…)` в Java, `NowMillis` в C# и
`now_millis` в Rust.

## Что можно сделать с запуском

#### TypeScript

```typescript
const data = new TDC({ configFile: "customers.tdc" });

for (const row of data.iterate()) {
  // по одной строке, не держа в памяти все 1000
}
data.getAt(41);                  // одна строка по позиции: клиент с Id 42
data.count();                    // 1000
data.toString();                 // весь вывод текстом, в раскладке <block>
data.writeFile("customers.csv"); // тот же текст, записанный в файл
```

#### Python

```python
data = TDC("customers.tdc")

for row in data:
    ...                              # по одной строке, не держа в памяти все 1000
data[41]                             # одна строка по позиции: клиент с Id 42
len(data)                            # 1000
str(data)                            # весь вывод текстом, в раскладке <block>
data.write_file("customers.csv")     # тот же текст, записанный в файл
```

#### Java

```java
TDC data = new TDC("customers.tdc");

for (TDC.Row row : data.iterate()) {
  // по одной строке, не держа в памяти все 1000
}
data.getAt(41);                           // одна строка по позиции: клиент с Id 42
data.count();                             // 1000
data.toString();                          // весь вывод текстом, в раскладке <block>
data.writeFile(Path.of("customers.csv")); // тот же текст, записанный в файл
```

#### C#

```csharp
var data = new Tdc("customers.tdc");

foreach (Tdc.Row row in data.Rows())
{
    // по одной строке, не держа в памяти все 1000
}
var row = data[41];               // одна строка по позиции: клиент с Id 42
var count = data.Count;           // 1000
var text = data.ToString();       // весь вывод текстом, в раскладке <block>
data.WriteFile("customers.csv");  // тот же текст, записанный в файл
```

#### Rust

```rust
let data = Tdc::from_file("customers.tdc")?;

for row in data.rows() {
    // обходит строки: готовый прогон уже в памяти
}
data.get_at(41);                     // одна строка по позиции: клиент с Id 42
data.count();                        // 1000
data.to_string();                    // весь вывод текстом, в раскладке <block>
data.write_file("customers.csv")?;   // тот же текст, записанный в файл
```

Эти вызовы называются одинаково во всех пяти языках, каждый в написании своего
языка. Полная таблица, включая запуск в виде колонок, а не строк, — на странице
[Одни и те же имена везде](../bindings/same-names.md#top).

## В тесте

Строка идёт прямо в код, который вы тестируете. В каждой вкладке ниже каждый из 20
клиентов становится отдельным тестом. `signUp` здесь — это ваш код.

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

.NET запускает тесты из папки сборки, поэтому отметьте в файле проекта, что
`customers.tdc` нужно туда копировать:
`<None Include="customers.tdc" CopyToOutputDirectory="PreserveNewest" />`.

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

В Rust нет своих параметризованных тестов, поэтому один тест проходит по всем 20 строкам.

## Что дальше

- **[Первый датасет](first-data.md#top)** — как написать конфиг с нуля, шаг за шагом.
- **Страница вашего языка** — там все параметры:
  [TypeScript](../bindings/typescript.md#top), [Python](../bindings/python.md#top),
  [Java](../bindings/java.md#top), [C#](../bindings/csharp.md#top) и
  [Rust](../bindings/rust.md#top).

---

← Назад: [Установка](./installation.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Quick API — по одному значению](./quick-api.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/getting-started/ways-to-use)**
