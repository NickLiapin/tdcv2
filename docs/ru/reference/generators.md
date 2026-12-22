<a name="top"></a>

[English](../../reference/generators.md#top) · **Русский** · [Español](../../es/reference/generators.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/reference/generators)**

← Назад: [Атрибуты](./attributes.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Compute-функции](./compute.md#top) →

---

# Справочник генераторов

Каждый `type` для [`<gen>`](../generators/overview.md#top). Каждая строка ведёт на свою полную страницу.

| `type`                                                  | Что производит                                                |
| :------------------------------------------------------ | :------------------------------------------------------------ |
| [`text`](../generators/text.md#top)                        | Значение из набора — равномерно или по точным `percent`       |
| [`number`](../generators/number.md#top)                    | Целое число в диапазоне или строку цифр фиксированной длины   |
| [`template`](../generators/template.md#top)                | Встроенные правдоподобные данные и технические идентификаторы |
| [`file`](../generators/file.md#top)                        | Значения из ваших файлов и CSV-колонок                        |
| [`date`](../generators/date.md#top)                        | Дату или дату-время в диапазоне и формате                     |
| [`symbol`](../generators/symbol.md#top)                    | Строку из набора символов или именованного алфавита           |
| [`regex`](../generators/regex.md#top)                      | Строку по конечному регулярному выражению                     |
| [`advanced_regex`](../generators/advanced-regex.md#top)    | Regex плюс взвешенный выбор между вариантами                  |
| [`increment` / `decrement`](../generators/counters.md#top) | Возрастающий и убывающий счётчики                             |
| [`timeseries`](../generators/timeseries.md#top)            | Временной ряд — тренд + сезонность + шум                      |
| [`pattern`](../generators/pattern.md#top)                  | Распределение по нарисованной кривой                          |
| [`http`](../generators/http.md#top)                        | Значение от вашего сервиса, по HTTP                           |
| [`pool`](../pools/overview.md#top)                         | Один целый член `<pool>` — запись, а не значение              |
| [`running`](../generators/running.md#top)                  | Итог, накопленный по колонке, а не разыгранный                |
| [`stat`](../generators/stat.md#top)                        | Одно число на весь прогон, в каждой строке                   |
| [`formula`](../generators/formula.md#top)                  | Колонка, вычисленная из других колонок своей строки          |

## Сквозные атрибуты

Работают почти на любом генераторе (см. [Маски и регистр](../guides/masks-and-case.md#top)):

- `case=` / `mask=` — регистр букв и маски отображения;
- `missing=` — оставить часть ячеек пустыми.

Четыре типа отвергают все три, а заодно и `anomaly=` ([TDC015](errors.md#top)):
[`formula`](../generators/formula.md#top), [`running`](../generators/running.md#top) и
[`stat`](../generators/stat.md#top) вычисляются в порядке объявления, до слоя форматирования,
а [`pool`](../pools/overview.md#top) отдаёт строке целую запись, а не собственное значение.
Так же поступает [`date`](../generators/date.md#top) с `of=`. Оформляйте такие значения там, где
они печатаются: там работает фильтр подстановки, `${{Weight|mask:x}}` или
`${{Doctor.name|upper}}`.

Этим двум нужно, чтобы генератор выдавал что-то, к чему их вообще можно применить, —
и дальше они расходятся: `order=`/`cycle=` в остальных случаях ОТВЕРГАЮТСЯ, а `anomaly=`
смотрит на значение, а не на генератор:

- `order=` / `cycle=` — порядок значений (по умолчанию случайный или `sequential`).
  Он что-то обходит, поэтому его читают ровно три генератора:
  [`text`](../generators/text.md#top), [`file`](../generators/file.md#top) и
  [`date`](../generators/date.md#top) — диапазон дат обходится по шагу. **На всех остальных
  типах он отвергается** ([TDC015](errors.md#top)), а не игнорируется:
  [`number`](../generators/number.md#top) берёт значение из диапазона, обходить ему нечего, —
  и то же верно для регулярного выражения, шаблона, символа, счётчика, рисунка, ряда и
  статистики.
- `anomaly=` — вытолкнуть часть значений за пределы диапазона, умножив их. Правило
  про **значение**, а не про генератор: умножается всё, что читается как число, в том
  числе числовая строка из [`text`](../generators/text.md#top),
  [`file`](../generators/file.md#top) или пака. Всё остальное — имя, город — проходит без
  изменений, потому что «ещё дальше» для него не существует. Записанный в конфиге список, в
  котором чисел нет вовсе, отвергается ([TDC243](errors.md#top)). Имена из файла, пака или
  регулярного выражения не проверяются: они проходят без изменений и без сообщения.
  См. [Аномалии и пропуски](../guides/anomalies.md#top).

См. также [Обзор генераторов](../generators/overview.md#top).

---

← Назад: [Атрибуты](./attributes.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Compute-функции](./compute.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/reference/generators)**
