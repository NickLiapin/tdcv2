<a name="top"></a>

[English](../../getting-started/quick-api.md#top) · **Русский** · [Español](../../es/getting-started/quick-api.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/getting-started/quick-api)**

← Назад: [Способы работы с TDC](./ways-to-use.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Первый датасет](./first-data.md#top) →

---

# Quick API — по одному значению

Иногда датасет не нужен. Нужна фамилия — здесь, в этой строке теста; работа, которую
делает faker-библиотека. TDC отвечает на это из тех же пакетов данных, из которых
черпают конфиги, так что имя в юнит-тесте и имя в фикстуре на миллион строк приходят
из одного списка.

Это есть во всех пяти реализациях, и при одном сиде каждая выдаёт одно и то же
значение:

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

Это весь API. Всё, что ниже, — тот же вызов с чем-нибудь впереди.

Каждое значение на этой странице разыграно под сидом `demo`, так что его можно
повторить. Без сида каждый вызов свежий; сид появляется в разделе [Чтобы
повторялось](#чтобы-повторялось).

> [!NOTE]
> **Это ящик с россыпью значений**
>
> Каждый вызов независим. Ничто здесь не связывает одно значение с другим — ни `parent=`,
> ни `<switch>` по вытянутой колонке, ни `uniq`, ни `<compute>`. **Связная запись** — это
> конфиг, см. [Первый датасет](first-data.md#top). Берите этот API, когда
> значениям и правда незачем согласовываться между собой.

## Одно правило: точка есть точка

`person.male.firstName` в коде — это `person.male.firstName` в конфиге и в справочнике.
Второй словарь учить не придётся.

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

Сегменты пишутся так, как их пишут пакеты, включая camelCase, — и в Python, и в C#
ровно так же, как в TypeScript. Эти имена библиотека не выбирала; переименование под
каждый язык означало бы второй словарь, который придётся держать в согласии со
справочником, с конфигом и с четырьмя другими реализациями.

Адрес без префикса читается относительно **активной локали** — ровно как в конфиге.
В `en` выйдет `Price`; смените локаль на `ru`, и та же строка даст русскую фамилию. Любой
язык, кроме английского, — это пакет, который сначала ставят: `tdcv2 pack add ru`.

> [!NOTE]
> **Две записи одного адреса**
>
> TypeScript, Python и C# идут по адресу через члены объекта — `tdc.person.lastName()`, —
> потому что каждый из этих языков умеет отвечать за член, которого до обращения не
> существует. Java и Rust принимают адрес строкой.
>
> Это решение, а не пробел. Запись через члены требует по одному сгенерированному методу
> на адрес, а сгенерированная поверхность способна покрыть только те пакеты, что лежат
> внутри артефакта. Большинство пакетов скачивается во время работы, поэтому
> сгенерированного `tdc.lang().ru()` для пакета, установленного минуту назад, просто не
> будет, а `get("ru.person.lastName")` заработает сразу после загрузки.

## Назвать пакет прямо

Адрес может дотянуться дальше активной локали и назвать пакет. Java и Rust пишут такой
адрес как есть. TypeScript, Python и C# ставят перед ним `common`, `country` или `lang`:
внутри адреса эти три слова смысла не несут и существуют затем, чтобы список
автодополнения после `tdc.` оставался списком категорий, а не стеной из кодов пакетов.

| Куда ведёт                              | TypeScript, Python, C#          | Java, Rust             |
| :-------------------------------------- | :------------------------------ | :--------------------- |
| активная локаль                         | `tdc.person.lastName()`         | `"person.lastName"`    |
| общий пакет — одинаковый во всех языках | `tdc.common.id.uuid()`          | `"common.id.uuid"`     |
| пакет одной страны                      | `tdc.country.usa.docs.ssn()`    | `"usa.docs.ssn"`       |
| пакет одного языка                      | `tdc.lang.ru.person.lastName()` | `"ru.person.lastName"` |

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

У IBAN и у банковского номера `aba_routing` настоящие контрольные цифры, те же, что выдал
бы конфиг.

## Неустановленный адрес так и скажет

`common`, `en` и пакет США входят в каждую из пяти поставок. Всё остальное — на
расстоянии одной загрузки, и запрос до установки вернёт названную ошибку, а не пустоту:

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

Формулировка отличается только у Java, и только потому, что Maven ничего не кладёт в
`PATH`: совет запустить `tdcv2` был бы советом, который читателю на Java не набрать.
Сама командная строка во всех пяти одна и та же. См. [Установка
пакетов](../data-packs/installing-packs.md#top).

Опечатка в сегменте — это другая ошибка, и она так и говорит: на `person.lastNam`
приходит `unknown address "person.lastNam" (locale "en"). Did you mean
"en.person.lastName"?`

## Сразу несколько

Запросите `n` значений одним вызовом вместо цикла — это один розыгрыш `n` значений, а
не `n` розыгрышей по одному.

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

## Чтобы повторялось

По умолчанию каждый вызов свежий — то, что нужно в черновом скрипте. Закрепите сид, и
значения станут частью теста, а не переменной в нём. Закрепление сида к тому же
возвращает **новый** объект, а не меняет тот, у которого его вызвали, так что два теста
могут держать разные сиды одновременно. Строкам с `ru` ниже нужен русский пакет:
`tdcv2 pack add ru`.

#### TypeScript

```typescript
const t = tdc.seed('demo');
t.person.lastName(); // Harris — при каждом запуске

const ru = tdc.seed('fixtures').locale('ru');
const en = tdc.seed('fixtures').locale('en');
ru.person.lastName(); // Сегал
en.person.lastName(); // Thomas
```

#### Python

```python
t = tdc.seed("demo")
t.person.lastName()   # Harris — при каждом запуске

ru = tdc.seed("fixtures").locale("ru")
en = tdc.seed("fixtures").locale("en")
ru.person.lastName()  # Сегал
en.person.lastName()  # Thomas
```

#### Java

```java
Quick t = Quick.seeded("demo");
t.get("person.lastName");   // Harris — при каждом запуске

Quick ru = Quick.seeded("fixtures").locale("ru");
Quick en = Quick.seeded("fixtures").locale("en");
ru.get("person.lastName");  // Сегал
en.get("person.lastName");  // Thomas
```

#### C#

```csharp
dynamic t = Quick.Seed("demo");
t.person.lastName();   // Harris — при каждом запуске

dynamic ru = Quick.Seed("fixtures").locale("ru");
dynamic en = Quick.Seed("fixtures").locale("en");
ru.person.lastName();  // Сегал
en.person.lastName();  // Thomas
```

#### Rust

```rust
let mut t = Quick::seeded("demo");
t.get("person.lastName")?;   // Harris — при каждом запуске

let mut ru = Quick::seeded("fixtures").locale("ru");
let mut en = Quick::seeded("fixtures").locale("en");
ru.get("person.lastName")?;  // Сегал
en.get("person.lastName")?;  // Thomas
```

## Генераторы без пакета

Собственные генераторы движка тоже доступны — для значений, которые берутся из правила,
а не из списка. Они принимают атрибуты, а не адрес, поэтому живут под отдельным именем:
категории пакетов уже называются `date`, `text` и `word`, так что верхний уровень занят.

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

Строка — это сокращение для `value=`. Остальные атрибуты передаются по имени: объектом в
TypeScript, именованными аргументами в Python, `Map` в Java, `Dictionary` в C#, срезом пар
в Rust.

TypeScript, Python и C# принимают число и логическое значение как есть — и в атрибуте, и в
сиде. Оно становится тем текстом, который стоял бы в конфиге: `length: 5` — это `length="5"`, а
`tdc.seed(42)` даёт то же, что `tdc.seed('42')`. Java и Rust ждут текст.

Несколько значений сразу у генераторов запрашиваются так же, как у адресов:

#### TypeScript

```typescript
tdc.gen.date({ from: '2020-01-01', to: '2020-12-31', format: 'DD.MM.YYYY' }); // 11.10.2020
tdc.gen.number({ distribution: 'normal', mean: '170', sd: '10' }); // 172
tdc.gen.number.many(5, '1..9'); // [ '7', '6', '8', '6', '3' ]
tdc.gen.number('50'); // всегда '50' — одно число это значение, а не диапазон
tdc.gen.number('10,20,35'); // одно из трёх

tdc.country.usa.finance.aba_routing({ prefix: '12' }); // 122993998
```

#### Python

```python
tdc.gen.date(**{"from": "2020-01-01", "to": "2020-12-31", "format": "DD.MM.YYYY"})  # 11.10.2020
tdc.gen.number(distribution="normal", mean="170", sd="10")  # 172
tdc.gen.number.many(5, "1..9")  # ['7', '6', '8', '6', '3']
tdc.gen.number("50")  # всегда '50' — одно число это значение, а не диапазон
tdc.gen.number("10,20,35")  # одно из трёх

tdc.country.usa.finance.aba_routing(prefix="12")  # 122993998
```

#### Java

```java
tdc.gen("date", Map.of("from", "2020-01-01", "to", "2020-12-31", "format", "DD.MM.YYYY"));  // 11.10.2020
tdc.gen("number", Map.of("distribution", "normal", "mean", "170", "sd", "10"));  // 172
tdc.genMany("number", "1..9", 5);  // [7, 6, 8, 6, 3]
tdc.gen("number", "50");  // всегда '50' — одно число это значение, а не диапазон
tdc.gen("number", "10,20,35");  // одно из трёх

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
tdc.gen.number("50");  // всегда '50' — одно число это значение, а не диапазон
tdc.gen.number("10,20,35");  // одно из трёх

tdc.country.usa.finance.aba_routing(new Dictionary<string, string> { ["prefix"] = "12" });  // 122993998
```

#### Rust

```rust
tdc.gen("date", &[("from", "2020-01-01"), ("to", "2020-12-31"), ("format", "DD.MM.YYYY")])?;  // 11.10.2020
tdc.gen("number", &[("distribution", "normal"), ("mean", "170"), ("sd", "10")])?;  // 172
tdc.gen_many("number", &[("value", "1..9")], 5)?;  // ["7", "6", "8", "6", "3"]
tdc.gen("number", &[("value", "50")])?;  // всегда '50' — одно число это значение, а не диапазон
tdc.gen("number", &[("value", "10,20,35")])?;  // одно из трёх

tdc.get_with("usa.finance.aba_routing", &[("prefix", "12")])?;  // 122993998
```

Адрес принимает параметры так же — если пакет их объявляет: в последней строке `prefix` закрепляет две первые цифры, а остальное пакет подбирает сам и считает контрольную. Адрес, который не объявляет ни одного параметра, откажет по имени, а не молча его проигнорирует.

Все генераторы и их атрибуты — в [справочнике генераторов](../generators/number.md#top).

## Значения всегда строки

Включая числа и даты. Мир движка — это текст, именно поэтому один конфиг выдаёт и CSV,
и SQL, и JSON без переделки; а тип результата, меняющийся вместе с адресом, означал бы
разный контракт в каждой из пяти реализаций. Приводите на месте вызова, когда нужно
число:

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

## Когда нужен конфиг

Берите конфиг в тот момент, когда два значения обязаны согласоваться: город принадлежит
своей стране, сумма заказа сходится со строками, доля в 30% должна быть ровно 30%. Об
этом вся остальная документация, и начинается она с
[первого датасета](first-data.md#top).

## См. также

- **[TypeScript](../bindings/typescript.md#top)**, **[Python](../bindings/python.md#top)**, **[Java](../bindings/java.md#top)**, **[C#](../bindings/csharp.md#top)**, **[Rust](../bindings/rust.md#top)** — те же пять пакетов, для целых наборов данных.
- **[Пакеты данных](../data-packs/overview.md#top)** — что такое пакет и как устроены адреса.
- **[Установка пакетов](../data-packs/installing-packs.md#top)** — как добавить другие языки и страны.

---

← Назад: [Способы работы с TDC](./ways-to-use.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Первый датасет](./first-data.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/getting-started/quick-api)**
