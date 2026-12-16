<a name="top"></a>

[English](../../bindings/typescript.md#top) · **Русский** · [Español](../../es/bindings/typescript.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/bindings/typescript)**

← Назад: [Сравнение и истинность](../reference/comparison.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Python](./python.md#top) →

---

# TypeScript

Пакет для TypeScript — это эталонная реализация TDC. CLI хорош, когда нужен файл;
библиотека нужна, чтобы получить данные **прямо в коде** — как строку или как живые
JS-объекты — без запуска внешнего процесса и чтения файла.

```ts
import { TDC } from "tdcv2";
```

## Создание `TDC`

Конструктор принимает либо путь к DSL-файлу (`configFile`), либо строку с DSL
(`configString`). Runtime-параметры `seed`, `count`, `locale` и `now` можно
переопределить из кода — они бьют значения из `<env>`.

```ts
const tdc = new TDC({
  configString: `<tdc>
    <env count="4" seed="demo" local="ru">
      <sequence name="Gender"><gen type="text" value="Мужчина,Женщина"/></sequence>
      <sequence name="MaleName" parent="Gender.Мужчина"><gen type="template" value="person.male.firstName"/></sequence>
      <sequence name="FemaleName" parent="Gender.Женщина"><gen type="template" value="person.female.firstName"/></sequence>
      <before><line><data>Пол,Имя</data></line></before>
    </env>
    <block><line><data>\${{Gender}},\${{MaleName}}\${{FemaleName}}</data></line></block>
  </tdc>`,
});

console.log(tdc.toString());
```

Имя привязано к полу через `parent`: две последовательности, каждая под своей веткой, —
иначе имя разыгрывалось бы независимо и мужчине досталось бы женское имя. На каждой
строке заполнена ровно одна из них, поэтому в выводе они просто идут подряд.

`node example.js`

```
Пол,Имя
Женщина,Анастасия
Мужчина,Максим
Женщина,Любовь
Мужчина,Илья
```

Переопределение из кода — эти значения бьют `<env>`:

```ts
const tdc = new TDC({
  configFile: "./patients.tdc",
  seed: "test-seed",
  count: 100,
  locale: "ru",
});
```

Для внешних файловых источников задайте папки данных (и базовую директорию для
`configString`):

```ts
const tdc = new TDC({
  configFile: "./configs/users.tdc",
  dataPaths: ["./data", "./private-data"],
});
```

При `configFile` относительные пути `src` внутри `.tdc` считаются от папки этого
файла; при `configString` базовую директорию `baseDir` задавайте вручную.

Остальные опции конструктора встречаются реже, но существуют не меньше:

| Опция           | Что делает                                                                          |
| :-------------- | :----------------------------------------------------------------------------------- |
| `locale`        | **Переопределяет** `<env local=…>` — конфиг проигрывает                               |
| `defaultLocale` | Подставляется, только если `<env>` вообще не объявил локаль. Ключ `locale` из `tdcv2.config.json` попадает именно **сюда**, а не в переопределение |
| `mode`          | `"memory"` или `"disk"` — тот же выбор, что и [`--mode`](../reference/cli.md#top)         |
| `engine`        | `1`, `2` или `3` — форсирует один движок и падает вместо отката                        |
| `stream`        | Легаси-алиас для `engine: 2`                                                           |

На разделение `locale` / `defaultLocale` стоит посмотреть внимательнее: `"locale": "ru"`
в проектном конфиге **не** побеждает `local="en"` в файле конфига, и об этом ничего не
сообщается. Переопределяют только `locale` самого конструктора и `--locale` в CLI.

У `preflight(opts?)` есть своя опция — `output`: либо `"materialized"` (по умолчанию —
весь прогон держится целиком, как в `toArray()`), либо `"streaming"`.

## Терминальные методы

| Метод              | Что возвращает                        | Для чего                         |
| :----------------- | :------------------------------------ | :------------------------------- |
| `toString()`       | весь вывод одной строкой              | маленькие / средние результаты   |
| `writeFile(path)`  | пишет вывод в файл (частями)          | файл любой величины              |
| `toIterator()`     | генератор строк (по одной карточке)   | большой текст без общей строки   |
| `toStream()`       | Node.js `Readable`                    | `pipe` в файл / HTTP / архиватор |
| `toColumns()`      | колонки; числа как `Float64Array` (`double[]` в Java и C#, `Vec<f64>` в Rust, `array('d')` в Python) | числовые конвейеры, много прогонов |
| `toArray()`        | массив объектов-строк                 | маленькие объектные фикстуры     |
| `iterate()`        | генератор объектов-строк              | объектный вывод без массива      |
| `getAt(index)`     | одну объектную строку по индексу      | точечный доступ                  |
| `preflight(opts?)` | диагностику по памяти или `undefined` | проверка до большого запуска     |
| `seedInfo()`       | `{ seed, generated }`                 | узнать / залогировать сид        |
| `toStringAsync()`  | весь вывод, промисом                  | код, написанный под 0.3          |
| `writeFileAsync(path)` | пишет вывод, промисом             | код, написанный под 0.3          |
| `usesHttp()`       | `true`, если конфиг ходит по сети     | решить, делить ли прогон         |

`toString`/`writeFile`/`toIterator`/`toStream` — текстовый вывод через диск,
память O(числа полей). Замеры смотрите на странице
**[Большие объёмы](../guides/large-outputs.md#top)**.

Конфиг с [`<gen type="http">`](../generators/http.md#top) работает с любым из них. До 0.3
такой конфиг обязан был идти через асинхронную пару; с 0.4 каждый путь ждёт сервис пакет за
пакетом, а `toStringAsync()` / `writeFileAsync()` — это `toString()` / `writeFile()`,
завёрнутые в промис, и оставлены, чтобы старый код продолжал работать. Что сервис меняет —
это воспроизводимость: прогон, который ходит в сервис, повторяем ровно настолько, насколько
повторяем сам сервис. `usesHttp()` отвечает, ходит ли конфиг в сервис, ничего не запуская, —
CLI спрашивает его, прежде чем делить прогон на процессы.

## Объектный вывод

В тестах часто удобнее работать с живыми объектами, чем парсить CSV/JSON — можно
проверять `row.Gender` напрямую. Это дают `toArray()`, `iterate()` и `getAt(index)`.
Объектный вывод **игнорирует** `<block>` и текстовые обёртки — берёт только
материализованные `<sequence>`:

- простая sequence становится скалярным свойством;
- составная sequence становится **вложенным** объектом;
- sequence с фильтром по родителю даёт `undefined` в строках, где она не применима.

`getAt(index)` — это работа **одной строки**, и индекс не важен: на конфигурации в
200 000 строк `getAt(0)` и `getAt(199999)` возвращают примерно за 2 мс, тогда как
`toArray()` на том же запуске — около 210 мс. `iterate()` в сумме стоит столько же,
сколько `toArray()`, но массив не держит.

```ts
const tdc = new TDC({
  configString: `<tdc>
    <env count="4" seed="demo" local="ru">
      <sequence name="Gender"><gen type="text" value="Мужчина,Женщина"/></sequence>
      <sequence name="Person">
        <gen name="Code" type="regex" value="[0-9]{4}"/>
      </sequence>
      <sequence name="MaleName" parent="Gender.Мужчина"><gen type="template" value="person.male.firstName"/></sequence>
      <sequence name="FemaleName" parent="Gender.Женщина"><gen type="template" value="person.female.firstName"/></sequence>
    </env>
    <block><line><data>игнорируется</data></line></block>
  </tdc>`,
});

console.log(tdc.getAt(0)); // женская строка
console.log(tdc.getAt(1)); // мужская строка
```

`node objects.js`

```
{
  Gender: 'Женщина',
  Person: { Code: '7541' },
  MaleName: undefined,
  FemaleName: 'Анастасия'
}
{
  Gender: 'Мужчина',
  Person: { Code: '1506' },
  MaleName: 'Максим',
  FemaleName: undefined
}
```

`Person` — вложенный объект. `MaleName` и `FemaleName` присутствуют обе, но на каждой
строке заполнена ровно одна: вторая равна `undefined`, потому что её `parent` на этой
строке не совпал. Так в объектном выводе и выглядит фильтр по родителю.

> [!NOTE]
> **Те же значения, по одной строке**
>
> Объектные методы читают из того движка, в который конфиг направил роутер, — из того
> же, что и `toString()`. Значения совпадают, а `getAt(index)` стоит одной строки, а не
> всего прогона до неё: спросить девятимиллионную строку у конфига на десять миллионов —
> работа на одну строку.

## Одно значение без конфига

Пакет экспортирует ещё и `tdc` — он вытягивает одно значение из тех же пакетов данных,
которые читает конфиг: ни файла, ни `<env>`, один вызов.

```ts
import { tdc } from "tdcv2";

tdc.person.lastName(); // Jones
tdc.country.usa.docs.ssn(); // 699209702, с настоящими контрольными цифрами
tdc.person.lastName.many(5); // сразу пять
tdc.seed("demo").locale("ru").person.lastName(); // закреплено и по-русски
```

Каждый встроенный адрес — настоящее свойство типа, поэтому опечатка становится ошибкой
компиляции, а автодополнение работает без всяких плагинов. Вся поверхность — на странице
[По одному значению](../getting-started/quick-api.md#top).

## Паки, которые видит запуск

В npm-пакете встроены английские стартовые паки; те, что человек ставит командой
`tdcv2 pack add`, лежат в хранилище, которое называет `tdcv2.config.json`. `packRoots()`
возвращает все папки, из которых запуск читает паки, — встроенные, `dataPaths`
глобального конфига, проекта, в этом порядке, — а `new TDC()` строит свой список тем же
вызовом, так что разойтись они не могут:

```ts
import { packRoots, scanPacks } from "tdcv2";

const { registry } = scanPacks(packRoots({ configFile: "users.tdc" }));
registry.has("fr.person.lastName"); // true once `tdcv2 pack add fr` has run
```

С `configFile` проект ищется от папки этого файла, как при запуске; `cwd` задаёт другую
стартовую папку, `dataPaths` — папки, которые добавил бы `--data-path`.

Для инструмента, который пишет конфиги, пакет также отдаёт то, что принимает валидатор:
`EXPR_FUNCTIONS` (все функции выражений с числом аргументов), `COMPUTE_TAGS` и
`COMPUTE_ATTRIBUTES` (все теги `<compute>` и атрибуты, которые каждый читает).

## Одни и те же имена во всех языках

Объект готового прогона отзывается на одни и те же имена во всех пяти пакетах,
записанные по правилам каждого языка. [Таблица здесь](same-names.md#top), и наборы
тестов её проверяют, а не принимают на веру.

## Смотрите также

- **[CLI](../reference/cli.md#top)** — тот же движок из командной строки.
- **[Большие объёмы](../guides/large-outputs.md#top)** — потоковые методы и память.

---

← Назад: [Сравнение и истинность](../reference/comparison.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Python](./python.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/bindings/typescript)**
