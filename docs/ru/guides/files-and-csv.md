<a name="top"></a>

[English](../../guides/files-and-csv.md#top) · **Русский** · [Español](../../es/guides/files-and-csv.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/guides/files-and-csv)**

← Назад: [Без повторов в строке (distinct)](./distinct.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Форматы вывода (CSV, JSON, SQL…)](./output-formats.md#top) →

---

# Файлы и CSV

Когда значения уже лежат в файле — справочник, который ведёт команда, выгрузка,
таблица, сохранённая как CSV — читайте их генератором
[`file`](../generators/file.md#top), а не вставляйте в конфиг вручную. Это
руководство проходит типичный сценарий работы с CSV от начала до конца: простой
список, одна колонка, правильный разделитель и сохранение записи целиком. Каждый
атрибут разобран во всех подробностях на странице
[Генератор file](../generators/file.md#top); здесь же в центре внимания сама задача.

> [!NOTE]
> Примеры вывода иллюстративны — точные значения случайны и могут отличаться от
> версии к версии ядра. Важна форма каждого шага и количество строк.

![](../../img/concepts/csv-row-link.svg)

*Один CSV, прочитанный дважды, по шесть строк.*

- **A** — исходный файл: четыре строки, три колонки
- **B** — без row= каждое поле выбирает свою строку, и запись собирается из кусков, которые никогда не были вместе (серые ячейки)
- **C** — с row= все три поля читают одну строку, поэтому каждая запись — настоящая строка файла

## Подготовка: папка с данными

Все примеры ниже читают из папки `data/` рядом с конфигом, которая передаётся при
запуске через `--data-path`. В ней лежат два файла — простой список и CSV.

`data/cities.txt` (одно значение на строку):

```text
Moscow
Kazan
Perm
Omsk
Tver
```

`data/users.csv` (строка-заголовок, затем записи):

```text
first_name,last_name,email,city
Anna,Orlova,anna.orlova@example.com,Moscow
Boris,Petrov,boris.petrov@example.com,Kazan
Vera,Sidorova,vera.sidorova@example.com,Perm
Grigori,Ivanov,grigori.ivanov@example.com,Omsk
```

Любой конфиг запускается одинаково:

```bash
tdcv2 example.tdc --data-path ./data
```

## Простой список — одна строка, одно значение

**Когда пригодится:** у вас есть плоский набор значений (города, названия
товаров, теги), который неудобно зашивать в `value="…"`. Направьте
[`src`](../generators/file.md#top) на файл и не указывайте
[`column`](../generators/file.md#top) — каждая непустая строка станет одним
значением:

```xml
<sequence name="City">
  <gen type="file" src="@data/cities.txt"/>
</sequence>
...
<data>${{City}}</data>
```

`tdcv2 example.tdc --data-path ./data`

```
Perm
Moscow
Omsk
Perm
Kazan
```

У каждой строки равная доля: пять строк выходят по 2 раза в каждых 10 строках вывода, в
перемешанном порядке. Поэтому и среди пяти строк одна может повториться (`Perm` выпал
дважды). Пустые строки пропускаются. Чтобы читать строго в порядке файла, добавьте
`order="sequential"` — тогда строки выдаются ровно в том порядке, в каком идут в
файле (см. [Маски и регистр](masks-and-case.md#top)).

## Колонка CSV — одно поле из таблицы

**Когда пригодится:** файл — это таблица, а вам нужно одно поле — например, только
адреса почты. Добавление [`column`](../generators/file.md#top) как раз и переключает
генератор из режима списка в режим CSV: строка-заголовок отбрасывается, а значения
берутся только из указанной колонки.

### По имени

Укажите колонку по имени из строки-заголовка:

```xml
<gen type="file" src="@data/users.csv" column="email"/>
```

`tdcv2 example.tdc --data-path ./data`

```
grigori.ivanov@example.com
grigori.ivanov@example.com
anna.orlova@example.com
vera.sidorova@example.com
anna.orlova@example.com
```

Заголовок (`first_name,last_name,email,city`) в вывод никогда не попадает — он
распознаётся как заголовок и используется только для поиска колонки.

### По номеру (с единицы)

Ту же колонку можно адресовать по позиции. `column="2"` — это **второй** столбец
(`last_name`); нумерация начинается с единицы, поэтому первый столбец — это
`column="1"`, а не `column="0"`. При адресации по номеру TDC не видит имён из
заголовка, поэтому добавьте [`header="true"`](../generators/file.md#top), чтобы
отбросить первую строку:

```xml
<gen type="file" src="@data/users.csv" column="2" header="true"/>
```

`tdcv2 example.tdc --data-path ./data`

```
Ivanov
Ivanov
Orlova
Sidorova
Orlova
```

Тот же файл с `column="3" header="true"` читает третий столбец, `email` — те же данные,
что и `column="email"`, просто адресованные по позиции, а не по имени. Без `header="true"`
среди значений окажется и само слово `email`.

### Частые ошибки

Колонка, которой нет, останавливает прогон, и сообщение называет её:

`tdcv2 example.tdc --data-path ./data`

```
column="0"  ->  error[TDC062]: file generator: CSV column "0" was not found in the header row
column="9"  ->  error[TDC062]: file generator: CSV column "9" is past the last column — the file has 4
```

- `column="0"` — не номер (нумерация с 1): он читается как буквальное имя `0`,
  которого нет в заголовке.
- Номер за пределами последней колонки (`column="9"` для файла из четырёх
  столбцов) не имеет ячеек для чтения.
- Если разделитель в файле не запятая, задайте его (см. ниже). Без него вся строка попадёт в
  одну ячейку. Имя колонки или любой номер больше 1 тогда падает, а `column="1"` **не**
  падает: он отдаёт строки целиком.

## Разделитель — запятые, точки с запятой, табы

**Когда пригодится:** выгрузка разделена не запятой. Таблицы часто сохраняются с
точкой с запятой или табом. Если разделитель не задан, TDC ищет запятые, не
находит их и считает всю строку одним полем. Задайте [`delimiter`](../generators/file.md#top) под ваш файл. Возьмём тех
же пользователей, сохранённых с точкой с запятой, `data/users_semicolon.csv`:

```text
first_name;last_name;email;city
Anna;Orlova;anna.orlova@example.com;Moscow
Boris;Petrov;boris.petrov@example.com;Kazan
Vera;Sidorova;vera.sidorova@example.com;Perm
Grigori;Ivanov;grigori.ivanov@example.com;Omsk
```

Без `delimiter` предполагается запятая, и колонка `email` не находится:

`tdcv2 example.tdc --data-path ./data`

```
error[TDC062]: file generator: CSV column "email" was not found in the header row
note: For CSV files, use a header name like column="email" or a 1-based index like column="2".
```

С `delimiter="semicolon"` (или `delimiter=";"`) ячейки режутся правильно:

```xml
<gen type="file" src="@data/users_semicolon.csv" column="email" delimiter="semicolon"/>
```

`tdcv2 example.tdc --data-path ./data`

```
grigori.ivanov@example.com
grigori.ivanov@example.com
anna.orlova@example.com
vera.sidorova@example.com
```

`delimiter` принимает один символ или имя-алиас — `comma` (по умолчанию),
`semicolon`, `pipe`, `tab`. Для файла с табами (TSV) `delimiter="tab"` и
`delimiter="\t"` эквивалентны. Полная таблица алиасов — на странице
[Генератор file](../generators/file.md#top).

## Сохранить запись целиком — ключ `row`

**Когда пригодится:** несколько полей должны браться из **одной и той же** строки
CSV. Этот шаг пропускают чаще всего. Независимые генераторы
[`file`](../generators/file.md#top) каждый выбирает свою строку, и запись
рассыпается: имя из одной строки, фамилия из другой, город из третьей.

**Без `row`** — три независимых генератора, и записи не сходятся (Вера с фамилией
Петров, Борис — не в своём городе):

```xml
<sequence name="User">
  <gen name="First" type="file" src="@data/users.csv" column="first_name"/>
  <gen name="Last"  type="file" src="@data/users.csv" column="last_name"/>
  <gen name="City"  type="file" src="@data/users.csv" column="city"/>
</sequence>
...
<data>${{User.First}} ${{User.Last}} — ${{User.City}}</data>
```

`tdcv2 example.tdc --data-path ./data`

```
Grigori Petrov — Perm
Anna Ivanov — Omsk
Boris Petrov — Perm
Boris Sidorova — Moscow
Grigori Ivanov — Kazan
```

**С общим `row="user"`** — каждый генератор с этим же ключом читает **одну и ту
же** выбранную строку, а разные колонки берут из неё разные ячейки. Записи
согласованы:

```xml
<sequence name="User">
  <gen name="First" type="file" src="@data/users.csv" column="first_name" row="user"/>
  <gen name="Last"  type="file" src="@data/users.csv" column="last_name"  row="user"/>
  <gen name="City"  type="file" src="@data/users.csv" column="city"       row="user"/>
</sequence>
```

`tdcv2 example.tdc --data-path ./data --seed s`

```
Grigori Ivanov — Omsk
Boris Petrov — Kazan
Anna Orlova — Moscow
Anna Orlova — Moscow
Vera Sidorova — Perm
```

Теперь `first_name`, `last_name` и `city` всегда берутся из одной строки CSV — поля не
могут разъехаться. Ключ — любая непустая строка (`row="user"`); генераторы связываются,
когда у них совпадают `row`, `src`, `delimiter` и режим заголовка. Это работает на
**любом** движке (по умолчанию — потоковый, поэтому память не растёт с числом строк).
Каждая строка файла получает равную долю, как в обычном списке: четыре строки
`users.csv` выпадают по 5 раз в каждых 20 строках.

### Взвешенные строки — тянем строку по частоте

**Когда пригодится:** связанная строка должна выпадать со своей реальной частотой, а не
так же часто, как любая другая, — товар с его настоящей частотой продаж, а его цена и
категория приходят вместе с ним. Добавьте [`weight="колонка"`](../generators/file.md#top)
на одно из полей группы — и строка выбирается взвешенным жребием по этой колонке, а
остальные поля по-прежнему читают из той же выбранной строки. Как и разбивка
[`percent`](../generators/text.md#top), квота точна в окне строк. При реальных частотах это
окно обычно длиннее запуска, но доли держатся и внутри него: количество расходится с
частотой на одну-две строки ([какой длины
окно](../generators/file.md#взвешенные-строки--row--weight)). Пусть `data/catalog.csv`
будет:

```text
name,category,price,sales
Pen,Office,1.10,500
Coffee,Drinks,4.50,1200
Backpack,Bags,45.00,80
```

```xml
<sequence name="Item">
  <gen name="Name"  type="file" src="@data/catalog.csv" column="name"     row="i" weight="sales"/>
  <gen name="Price" type="file" src="@data/catalog.csv" column="price"    row="i"/>
  <gen name="Cat"   type="file" src="@data/catalog.csv" column="category" row="i"/>
</sequence>
...
<data>${{Item.Name}} | ${{Item.Cat}} | ${{Item.Price}}</data>
```

`tdcv2 example.tdc --data-path ./data`

```
Coffee | Drinks | 4.50
Pen | Office | 1.10
Coffee | Drinks | 4.50
```

Coffee (продажи 1200) выпадает чаще всего, Backpack (продажи 80) — редко, и цена и
категория каждого товара всегда совпадают с его собственной строкой.

**Про движок.** Без `weight` связанная группа работает на любом движке. **С
`weight`** конфиг всегда считает движок в памяти: потоковый движок не может
взвесить выбор строки, не зная сначала общих итогов по файлу. При явном
`--engine 2` TDC честно об этом скажет, а не выдаст молча несвязные колонки. Полную
картину см. в [Согласованные и связанные данные](coherent-data.md#top).

### Ограничения (v1)

- `row` работает только внутри [`<sequence>`](../core-concepts/sequences.md#top). В
  блоке вывода генераторов нет, поэтому там вопрос не возникает.
- `row` требует [`column`](../generators/file.md#top) — это возможность для CSV, а не
  для простого текстового списка.
- Один ключ `row` связывает колонки **одного** файла. Тот же ключ на двух файлах получает
  отказ [`TDC298`](../reference/errors.md#top). Чтобы колонки держались вместе, сложите их в один
  файл.
- Задавайте всем колонкам одной связи одинаковые `delimiter` и `header`, иначе ячейки могут
  прийти из разных строк.

## Файл измерений — `read="quantile"`

Всё выше читает файл как **мешок значений**: выбрать одно, положить в ячейку. Для
считаемого это верно — город, статус, число заказов, — и `weight=` даже соблюдает
настоящие доли.

Для **измерения** это неверно. Тысяча записанных сумм, прочитанная как мешок, даёт
тысячу разных сумм при любом числе строк: миллион строк по-прежнему держит эту тысячу
значений и ничего между ними. Настоящие деньги устроены не так, и модель, обученная на
этом, выучит структуру, которой в данных не было.

`read="quantile"` читает тот же файл иначе — один раз отсортировав и обращаясь с ним как
с линейкой, на которую строка может попасть в любое место:

```xml
<sequence name="Amount"><gen type="file" src="amounts.txt" read="quantile"/></sequence>
```

Форма выборки возвращается, значения между наблюдениями появляются сами, а ответ
пишется с тем же числом знаков после запятой, что и файл. Добавьте `sample="exact"`,
чтобы не разыгрывать распределение, а вымести его ровно, — тогда прогон воспроизводит
выборку вообще без выборочного шума. И то и другое полностью разобрано на странице
[генератора file](../generators/file.md#readquantile--измеренная-выборка-как-распределение).

## Запись CSV обратно

Прочитать CSV — половина дела, **записать** его безопасно — вторая половина.
Значение с запятой или кавычкой сломало бы строку. Фильтр
[`csv`](masks-and-case.md#top) заключает поле по RFC 4180:

```xml
<data>${{Id}},${{Name | csv}},${{Category}}</data>
```

`tdcv2 example.tdc`

```
7,"Набор ножей, 3 шт",Кухня
2,"Кофе ""Арабика"" 250 г",Бакалея
```

Запятая внутри `Набор ножей, 3 шт` больше не разбивает строку, а внутренние кавычки
в `Кофе "Арабика" 250 г` удваиваются. Фильтры экранирования
[`csv`](masks-and-case.md#top) и [`sql`](masks-and-case.md#top), а также сборка целых
файлов CSV/JSON/SQL, разобраны в [Масках и регистре](masks-and-case.md#top) и в
[Форматах вывода](output-formats.md#top).

## Где ищутся файлы

`src="@data/…"` ищется в папках, переданных через `--data-path`; голый
`src="names.txt"` берётся рядом с конфигом; абсолютные пути тоже работают.
Файлы читаются как UTF-8, а неразрешённый путь или файл в другой кодировке останавливает рендер
с ошибкой, а не тихо выдаёт пустоту. Полная таблица разрешения путей — на странице
[Генератор file](../generators/file.md#top).

## Смотрите также

- **[Генератор file](../generators/file.md#top)** — каждый атрибут во всех
  подробностях.
- **[Согласованные и связанные данные](coherent-data.md#top)** — связывание
  зависимых полей и взвешенные строки.
- **[Маски и регистр](masks-and-case.md#top)** — фильтры экранирования `csv` / `sql`
  и `order="sequential"`.
- **[Форматы вывода](output-formats.md#top)** — сборка CSV/JSON/SQL вокруг ваших
  данных.

---

← Назад: [Без повторов в строке (distinct)](./distinct.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Форматы вывода (CSV, JSON, SQL…)](./output-formats.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/guides/files-and-csv)**
