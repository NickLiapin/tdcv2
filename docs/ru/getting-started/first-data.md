<a name="top"></a>

[English](../../getting-started/first-data.md#top) · **Русский** · [Español](../../es/getting-started/first-data.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/getting-started/first-data)**

← Назад: [Quick API — по одному значению](./quick-api.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Поддержка в редакторе](./editor-support.md#top) →

---

# Первый датасет

Тестовые данные нужны постоянно — наполнить базу для демо, прогнать нагрузочный
тест, проверить экспорт в CSV, показать таблицу заказчику. Писать их руками
долго, а получаются они однобокими и неслучайными. Готовые fake-генераторы выдают
отдельные значения, но собрать из них **связный** набор — чтобы имя совпадало с
полом, а город со страной — это и есть самое трудное.

TDC переворачивает задачу: вы **описываете**, из чего состоит строка, а движок
собирает сколько угодно **правдоподобных** и **воспроизводимых** строк. Один и тот
же `seed` всегда даёт один и тот же результат — именно это и нужно как для тестов,
так и для примеров в документации. Формат вывода — обычный текст, CSV, JSON, SQL —
задаёте вы сами через шаблон строки.

Эта страница — трёхминутное «Hello, TDC». Вы напишете небольшой конфиг, запустите
его и увидите воспроизводимый вывод, а затем сделаете ещё один шаг к главной возможности
TDC — зависимым полям.

## Шаг 1 — Пишем самый простой конфиг

Создайте файл `demo.tdc`:

```xml
<tdc>
    <env count="3" seed="demo">
        <sequence name="Name">
            <gen type="text" value="Анна,Борис,Клара,Дмитрий,Елена"/>
        </sequence>
        <sequence name="Age">
            <gen type="number" value="18..65"/>
        </sequence>
    </env>

    <block>
        <line><data>${{Name}}, возраст ${{Age}}</data></line>
    </block>
</tdc>
```

Что делает каждая часть:

- [`<env>`](../core-concepts/configuration.md#top) с `count="3"` — сгенерировать **3**
  строки; `seed` фиксирует случайность, чтобы результат
  [повторялся](../core-concepts/determinism.md#top) от запуска к запуску.
- [`<sequence>`](../core-concepts/sequences.md#top) — **столбец** данных; внутренний
  [`<gen>`](../generators/overview.md#top) говорит, откуда брать значения (здесь —
  случайное имя из списка).
- [`type="text"`](../generators/text.md#top) — выбрать одно значение из списка через
  запятую.
- [`type="number"`](../generators/number.md#top) с `value="18..65"` — случайное число
  из диапазона.
- [`<block>`](../core-concepts/output-formatting.md#top) / `<line>` / `<data>` —
  **шаблон одной строки вывода**; `${{Name}}` подставляет значение этого столбца.

## Шаг 2 — Запускаем

Если установлен пакет из npm (см. [Установка](installation.md#top)):

```bash
npx tdcv2 demo.tdc
```

После `pip install tdcv2`, `cargo install tdcv2` или
`dotnet tool install --global Tdcv2.Cli` та же команда — просто `tdcv2 demo.tdc`. В Java
это `java -jar tdcv2-0.6.0-cli.jar demo.tdc`.

Дальше на сайте команда записана коротко: `tdcv2 demo.tdc`. С npm перед ней ставится
`npx`. Как получить те же строки из
своего кода, показано на странице [Способы работы с TDC](ways-to-use.md#top).

## Шаг 3 — Смотрим результат

Поскольку `seed="demo"` фиксирует случайность, вывод одинаков при каждом запуске:

`tdcv2 demo.tdc`

```
Елена, возраст 59
Дмитрий, возраст 18
Клара, возраст 53
```

> [!IMPORTANT]
> Конкретные имена и числа здесь приведены для иллюстрации — от версии ядра к версии
> они могут меняться. Суть в том, что один и тот же сид всегда воспроизводит один и
> тот же вывод для заданного ядра.

### Переопределение count и seed из командной строки

Количество строк и сид можно поменять, не трогая сам файл. Это удобно, когда
конфиг зафиксирован (например, лежит в репозитории), но для разового запуска нужен
другой объём или другой случайный набор:

```bash
npx tdcv2 demo.tdc --count 5 --seed alt
```

`tdcv2 demo.tdc --count 5 --seed alt`

```
Анна, возраст 20
Борис, возраст 48
Клара, возраст 65
Елена, возраст 22
Дмитрий, возраст 22
```

Новый сид даёт другой, но по-прежнему воспроизводимый набор: перезапустите с
`--seed alt` — и получите ровно те же пять строк снова. Полный список флагов — в
[справочнике CLI](../reference/cli.md#top).

## Шаг дальше — зависимые поля

Главная возможность TDC в том, что поля могут **зависеть** друг от друга. Здесь имя
берётся из мужского или женского списка в зависимости от пола (атрибут `parent`), а
`${{_count}}` — это номер строки:

```xml
<tdc>
    <env count="5" seed="team" local="ru">
        <sequence name="Gender">
            <gen type="text" value="Мужчина,Женщина" percent="50,50"/>
        </sequence>

        <sequence name="MaleName" parent="Gender.Мужчина">
            <gen type="template" value="person.male.firstName"/>
        </sequence>

        <sequence name="FemaleName" parent="Gender.Женщина">
            <gen type="template" value="person.female.firstName"/>
        </sequence>

        <sequence name="Age">
            <gen type="number" value="18..80"/>
        </sequence>
    </env>

    <block>
        <line><data>${{_count}}. ${{Gender}} — ${{MaleName}}${{FemaleName}}, возраст ${{Age}}</data></line>
    </block>
</tdc>
```

`tdcv2 people.tdc`

```
1. Мужчина — Игнат, возраст 74
2. Женщина — Марина, возраст 18
3. Женщина — Карина, возраст 52
4. Женщина — Александра, возраст 29
5. Мужчина — Алексей, возраст 28
```

Здесь два новых момента:

- [`percent="50,50"`](../generators/text.md#top) заставляет генератор
  [`text`](../generators/text.md#top) делить строки между `Мужчина` и `Женщина` ровно
  пополам — по 50 на каждые 100, а не выбирать наугад. Пять строк — выборка из этого
  деления: здесь три и две. Маленький прогон — это начало большого, поэтому
  `--count 1000` начнётся с тех же пяти строк.
- [`type="template"`](../generators/template.md#top) с `value="person.male.firstName"`
  берёт настоящее имя из встроенных данных `person.*` — с учётом активной локали,
  поэтому под `ru` это русские имена.

`MaleName` заполняется только у мужчин, а `FemaleName` — только у женщин, поэтому
`${{MaleName}}${{FemaleName}}` всегда даёт ровно одно имя, подходящее полу — два
поля никогда не «разъедутся». Это и есть ключевая идея, подробно разобранная в
разделе [Иерархические зависимости](../guides/hierarchical-dependencies.md#top).

## Использование TDC из вашего кода

Конфиг одинаков во всех языках; отличается только вызов из хост-языка.

#### TypeScript

```typescript
import { TDC } from "tdcv2";

const data = new TDC({ configFile: "demo.tdc" });
console.log(data.toString());
```

#### Python

```python
from tdcv2 import TDC

data = TDC(config_file="demo.tdc")
print(data.to_string())
```

#### Java

```java
var data = new TDC("demo.tdc");
System.out.println(data.toString());
```

#### C#

```csharp
var data = new Tdc("demo.tdc");
Console.WriteLine(data);
```

#### Rust

```rust
let data = tdcv2::Tdc::from_file("demo.tdc")?;
println!("{data}");
```

> [!NOTE]
> Все пять реализаций готовы и выдают одни и те же байты; эталон, по которому
> сверяются остальные, — TypeScript. У каждой своя страница:
> [TypeScript](../bindings/typescript.md#top), [Python](../bindings/python.md#top),
> [Java](../bindings/java.md#top), [C#](../bindings/csharp.md#top),
> [Rust](../bindings/rust.md#top).

## Что дальше

- **[Структура конфигурации](../core-concepts/configuration.md#top)** — `<tdc>`, `<env>` и как устроен конфиг.
- **[Иерархические зависимости](../guides/hierarchical-dependencies.md#top)** — главная возможность.
- **[Значения-шаблоны](../generators/template.md#top)** — `person.*`, `date.*`, `location.*` и остальные встроенные данные.
- **[Справочник CLI](../reference/cli.md#top)** — полная командная строка, теги, атрибуты и генераторы.

---

← Назад: [Quick API — по одному значению](./quick-api.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Поддержка в редакторе](./editor-support.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/getting-started/first-data)**
