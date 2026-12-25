<h1 align="center">TDC — The Data Constructor</h1>

<p align="center">
  <b>Генератор тестовых данных. Поля в строке согласованы между собой, доли точные, и каждый запуск даёт тот же файл.</b><br>
  Опишите строки в коротком конфиге и получите CSV, JSON, SQL, HL7, Parquet или любой свой текстовый формат.<br>
  TypeScript · Python · Java · C# · Rust
</p>

<p align="center"><a href="README.md">English</a> · <b>Русский</b> · <a href="README.es.md">Español</a></p>

<p align="center">
  <a href="https://www.npmjs.com/package/tdcv2"><img alt="npm" src="https://img.shields.io/npm/v/tdcv2?label=npm"></a>
  <a href="https://www.npmjs.com/package/tdcv2"><img alt="npm downloads" src="https://img.shields.io/npm/dm/tdcv2"></a>
  <a href="https://pypi.org/project/tdcv2/"><img alt="PyPI" src="https://img.shields.io/pypi/v/tdcv2?label=pypi"></a>
  <a href="https://crates.io/crates/tdcv2"><img alt="crates.io" src="https://img.shields.io/crates/v/tdcv2"></a>
  <a href="https://www.nuget.org/packages/Tdcv2.Cli"><img alt="NuGet" src="https://img.shields.io/nuget/v/Tdcv2.Cli?label=nuget"></a>
  <a href="https://central.sonatype.com/artifact/io.github.nickliapin/tdcv2"><img alt="Maven Central" src="https://img.shields.io/maven-metadata/v?metadataUrl=https%3A%2F%2Frepo1.maven.org%2Fmaven2%2Fio%2Fgithub%2Fnickliapin%2Ftdcv2%2Fmaven-metadata.xml&label=maven-central"></a>
  <a href="https://github.com/NickLiapin/tdcv2/actions/workflows/five-ways.yml"><img alt="Все пять реализаций согласны" src="https://github.com/NickLiapin/tdcv2/actions/workflows/five-ways.yml/badge.svg"></a>
  <a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/license-MIT-blue"></a>
</p>

<p align="center">
  <a href="https://nickliapin.github.io/tdcv2/ru/docs/intro"><b>Документация</b></a> ·
  <a href="https://nickliapin.github.io/tdcv2/ru/docs/getting-started/installation">Установка</a> ·
  <a href="https://nickliapin.github.io/tdcv2/ru/docs/getting-started/ways-to-use">Способы работы</a> ·
  <a href="https://nickliapin.github.io/tdcv2/ru/docs/generators/overview">Генераторы</a>
</p>

TDC нужен там, где строка из случайных значений, которые противоречат друг другу, хуже, чем
никаких данных: тестовые наборы, демо-базы, нагрузочные тесты, данные для обучения моделей.

## Три шага: начните как с Faker, дальше по мере надобности

Это один и тот же движок и одни и те же данные. Меняется только то, сколько вы описываете,
прежде чем получить ответ. Можно остановиться на первом шаге.

### 1. Одно значение — без конфига, как Faker

Подключили, вызвали адрес, получили строку:

```typescript
import { tdc } from "tdcv2";

tdc.person.lastName(); // каждый запуск — другая фамилия

// …или закрепите сид, и значения будут теми же всегда:
const demo = tdc.seed("demo");

demo.person.lastName(); // 'Harris'
demo.person.female.firstName(); // 'Crystal'
demo.country.usa.geo.city(); // 'Lincoln'
demo.commerce.department(); // 'Furniture'
demo.gen.number("18..80"); // '66'
demo.person.lastName.many(3); // [ 'Hall', 'Matthews', 'Mathews' ]
```

То же из Python: `from tdcv2 import tdc`, и дальше те же вызовы с тем же результатом.

Ни конфига, ни файлов. Данные приезжают вместе с пакетом. Сид даёт те же значения в любом из
пяти языков, поэтому упавший тест на сгенерированных данных перезапускается и падает так же. [Quick API](https://nickliapin.github.io/tdcv2/ru/docs/getting-started/quick-api)
— всё остальное про этот шаг.

### 2. Конфиг — когда поля должны быть согласованы

Как только два поля должны совпадать (имя с полом, город со страной), отдельных вызовов
становится мало. Тогда вы описываете строку целиком. `customers.tdc` похож на XML, но это
собственный формат TDC:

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

Каждый `<sequence>` — это колонка. `<switch>` выбирает генератор колонки по значению другой
колонки, поэтому женская строка берёт имя из списка женских имён. `person.female.firstName` —
адрес в английских данных, которые идут с пакетом. `<before>` пишет заголовок один раз, а
`<block>` раскладывает каждую строку: `${{First}}` вставляет колонку, `${{First|lower}}` —
её же строчными буквами.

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

Каждое имя совпадает с полом своей строки, каждая почта собрана из имени этой строки. Доли
точные, а не примерные:

```bash
cut -d, -f4 customers.csv | tail -n +2 | sort | uniq -c
```

```
 600 Female
 400 Male
```

Запустите завтра, на другой машине или через `pip install tdcv2` вместо npm. С тем же сидом и
той же версией TDC файл будет тем же байт в байт. Замените `<block>` на такой, что пишет
`INSERT INTO customers …`, и те же строки выйдут как SQL.
[Форматы вывода](https://nickliapin.github.io/tdcv2/ru/docs/guides/output-formats) показывают
JSON, SQL и другие.

### 3. Тот же конфиг из кода

Строка приходит как набор колонок. CSV выше — только то, как их разложил `<block>`. Все
значения — текст. Из Python:

```python
from tdcv2 import TDC

rows = list(TDC("customers.tdc"))
rows[0]  # {'Id': '1', 'Gender': 'Male', 'First': 'Alexander', 'Last': 'Reed', 'Plan': 'pro'}
```

Из TypeScript:

```typescript
import { TDC } from "tdcv2";

const rows = new TDC({ configFile: "customers.tdc" }).toArray();
rows[0]; // { Id: '1', Gender: 'Male', First: 'Alexander', Last: 'Reed', Plan: 'pro' }
```

<details>
<summary>То же на Java, C# и Rust</summary>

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

Конфиг можно держать и прямо в коде, строкой, без файла рядом:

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
`${…}` как свою подстановку. Этот и все остальные способы во всех пяти языках —
командная строка, строки как объекты, размер и сид из кода, тесты — на странице
[Способы работы с TDC](https://nickliapin.github.io/tdcv2/ru/docs/getting-started/ways-to-use).

## Почему TDC

- **Поля согласованы.** Колонка может зависеть от другой: имя от пола, город от страны,
  диагноз от возраста. Faker выдаёт каждое поле само по себе, и согласовывать строку
  приходится вашим кодом.
- **Точные доли.** `percent="60,40"` на 1 000 строк даёт 600 и 400 на каждом запуске, а на 20
  строках — 12 и 8: в каждых 10 строках ровно 6 и 4. Доли вроде `37,63` точны в каждой сотне, а
  внутри неё расходятся на строку-две. Доли вкладываются: 30% внутри мужских строк точны в
  каждых 10 мужских строках.
- **Каждый раз тот же файл.** Сид задаёт каждое значение. Все пять реализаций дают одинаковые
  байты, и общий набор тестов в `fixtures/cross-language/` проверяет это на каждом изменении.
  Файл, сделанный в Python, совпадает с файлом из Java.
- **Справочники настоящих стран.** Имена, адреса и многое другое на 95 языках. Телефоны и
  праздники для 198 стран. В 112 из них номера документов, налоговые номера или IBAN несут
  контрольные цифры, посчитанные по официальному алгоритму, и проходят проверку.
- **Любой формат вывода.** Вы сами раскладываете вывод: заголовок, строки, подвал. Те же
  строки становятся CSV, JSON, SQL-вставками, сообщениями HL7 или любым своим текстовым
  форматом. Parquet встроен.
- **Миллионы строк в постоянной памяти.** Для большинства конфигов движок пишет строки на диск
  потоком, и память не растёт с числом строк. Работа делится по ядрам процессора: пакет из npm
  делает миллион строк из шести колонок примерно за 2,4 секунды на 12 ядрах.
  [Большие файлы](https://nickliapin.github.io/tdcv2/ru/docs/guides/large-outputs) — замеры.

## Нарисуйте форму данных

Обычно разброс задают числом: плюс-минус столько-то. В TDC его можно нарисовать. Две
нарисованные границы — и данные ложатся между ними:

```xml
<gen type="pattern"
     upper="0,85 25,75 50,64 75,77 100,87"
     lower="0,35 25,45 50,46 75,33 100,13"
     y_range="0..100"/>
```

<p align="center"><img src=".github/assets/corridor.svg" alt="Триста строк внутри нарисованного коридора: где он сужается, точки плотнее, где расширяется, разброс шире" width="100%"></p>

Триста строк внутри нарисованного коридора. По горизонтали — номер строки. Где коридор уже,
там точки плотнее, где шире — там и разброс шире. Разброс не задан числом: он нарисован и
меняется по ходу выборки. Так делаются показания датчика, у которого среднее стоит на месте,
а разброс растёт по мере износа, — это просто коридор, расширяющийся к концу.

Вместо точек можно дать картинку: PNG или SVG с кривой или полосой.
[Как генератор читает рисунок](https://nickliapin.github.io/tdcv2/ru/docs/generators/pattern).

## Что ещё не придётся писать руками

- [**Строки проверяют сами себя.**](https://nickliapin.github.io/tdcv2/ru/docs/constructs/self-checking)
  `<assert each="Amount > 0" says="every amount is positive"/>` останавливает запуск на первой
  строке, нарушившей правило, и называет её.
- [**Пропуски нарочно.**](https://nickliapin.github.io/tdcv2/ru/docs/guides/missing-data)
  Пустые значения в части колонки — случайно или только там, где на это указывает другая
  колонка.
- [**Временные ряды.**](https://nickliapin.github.io/tdcv2/ru/docs/generators/timeseries) Тренд,
  несколько сезонов поверх него и шум, в котором каждое значение опирается на предыдущие.
- [**Настоящая выборка как распределение.**](https://nickliapin.github.io/tdcv2/ru/docs/generators/file)
  Тысяча записанных сумм превращается в миллион строк с тем же распределением, а не в ту же
  тысячу значений по кругу.
- [**Значения из вашего сервиса.**](https://nickliapin.github.io/tdcv2/ru/docs/generators/http)
  Колонка может обращаться к HTTP-сервису, пачками.

## Установка

| Каталог       | Команда                                                                             |
| :------------ | :---------------------------------------------------------------------------------- |
| npm           | `npm install -D tdcv2`, потом `npx tdcv2 …`                                         |
| PyPI          | `pip install tdcv2`                                                                 |
| crates.io     | `cargo install tdcv2`                                                               |
| NuGet         | `dotnet tool install -g Tdcv2.Cli`                                                  |
| Maven Central | библиотека `io.github.nickliapin:tdcv2`, командная строка `tdcv2-<version>-cli.jar` |

Нужно: Node 22.22.2+ в линейке 22, 24.15+ в линейке 24 или 26+, Python 3.10+, Rust 1.82+, .NET 6+, Java 17+.

`tdcv2 init` записывает настройки проекта, `tdcv2.config.json`, и три готовых примера в `tdcv2-examples/`. Английские
данные идут с каждым пакетом. `tdcv2 pack add <язык или страна>`, например
`tdcv2 pack add germany`, скачивает остальное из открытого каталога пакетов проекта.
[Установка](https://nickliapin.github.io/tdcv2/ru/docs/getting-started/installation) — точные
шаги для каждого языка программирования,
[справочник командной строки](https://nickliapin.github.io/tdcv2/ru/docs/reference/cli) — все
флаги.

Пакет называется `tdcv2`, потому что имя `tdc` в npm и PyPI уже занято. Язык называется TDC,
а пакет сохранит имя `tdcv2` и после 1.0.

TDC пока в версии 0.x. Новая версия может поменять значения, которые даёт сид, и
[CHANGELOG](CHANGELOG.md) говорит, когда это случилось и что делать.

## Почитать

- [Документация](https://nickliapin.github.io/tdcv2/ru/docs/intro) на русском,
  [английском](https://nickliapin.github.io/tdcv2/docs/intro) и
  [испанском](https://nickliapin.github.io/tdcv2/es/docs/intro). Те же страницы лежат в [`docs/`](docs/), чтобы читать на GitHub или без сети.
- [Ищем lateral movement нейросетью, обученной на синтетических данных](https://habr.com/ru/articles/1081092/)
  — модель сетевой безопасности, обученная на данных TDC, с замерами и неудачными прогонами.
  Есть и [на английском](https://habr.com/en/articles/1081090/).
- Серия из семи статей на Хабре:
  [связи между полями](https://habr.com/ru/articles/1069220/) ·
  [свободный формат вывода](https://habr.com/ru/articles/1072808/) ·
  [справочники](https://habr.com/ru/articles/1075068/) ·
  [форма данных рисунком](https://habr.com/ru/articles/1076248/) ·
  [генерация через RegExp](https://habr.com/ru/articles/1101688/) ·
  [синтетика с известным ответом](https://habr.com/ru/articles/1103580/) ·
  [генерация через свой сервис](https://habr.com/ru/articles/1112966/).

## Участие в разработке

[CONTRIBUTING.md](CONTRIBUTING.md) — устройство репозитория, как пять реализаций держатся
вместе и правила для любого изменения.

## Лицензия

[MIT](LICENSE). Copyright (c) 2026 Nikolai Liapin.
