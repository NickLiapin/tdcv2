<a name="top"></a>

[English](../../generators/template.md#top) · **Русский** · [Español](../../es/generators/template.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/generators/template)**

← Назад: [number](./number.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Файл](./file.md#top) →

---

# Генератор `template`

**Используйте, когда** нужны реалистичные «настоящие» данные — имена, даты
рождения, страны — или технические идентификаторы — UUID, e-mail, IBAN,
налоговые номера, — которые не хочется выдумывать руками. `type="template"` берёт
значение из встроенного источника; атрибут [`value`](../reference/attributes.md#top) —
это **адрес через точку**, выбирающий конкретный источник, и многие шаблоны
учитывают [локаль](../core-concepts/configuration.md#top).

Неизвестный адрес — это `TDC071`: `tdcv2 check` сообщает о нём ещё до первой строки,
подчёркивая ошибочное значение и подсказывая ближайший существующий адрес.

> [!NOTE]
> **Вывод — иллюстративный**
>
> Значения на этой странице получены с фиксированным `seed`, поэтому они
> воспроизводимы, но точные строки могут отличаться между версиями ядра. Считайте их
> примерами _формы_, а не гарантией.

## Зачем это, а не обычный список

С [`text`](text.md#top) имена приходится **писать руками** — короткий список, который
повторяется и не локализован. `template` вместо этого достаёт значения из большого
встроенного пула, на нужном языке и без единой строки данных в конфиге. Примеры на этой
странице идут с `local="ru"`; русский пакет сначала поставьте: `tdcv2 pack add ru`.

```xml
<sequence name="Manual"><gen type="text" value="Иван,Пётр,Анна"/></sequence>
<sequence name="Tpl"><gen type="template" value="person.male.firstName"/></sequence>
```

`tdcv2 demo.tdc`

```
руками=Иван   шаблон=Олег
руками=Пётр   шаблон=Владимир
руками=Анна   шаблон=Андрей
руками=Иван   шаблон=Пётр
руками=Пётр   шаблон=Сергей
```

Ручной список крутит одни и те же три значения; шаблон достаёт из большого
встроенного пула.

## Целая запись о человеке

Несколько шаблонов вместе собирают согласованную запись: пол берётся первым, а имя
подтягивается под него через [`parent`](../core-concepts/sequences.md#top). Итоговая
строка собирается в блоке [`<data>`](../core-concepts/output-formatting.md#top):

```xml
<env count="6" seed="demo" local="ru">
  <sequence name="Gender"><gen type="template" value="person.gender"/></sequence>
  <sequence name="Man" parent="Gender.мужчина">
    <gen name="First" type="template" value="person.male.firstName"/>
    <gen name="Last"  type="template" value="person.lastName"/>
  </sequence>
  <sequence name="Woman" parent="Gender.женщина">
    <gen name="First" type="template" value="person.female.firstName"/>
    <gen name="Last"  type="template" value="person.lastName"/>
  </sequence>
  <sequence name="Bday">
    <gen type="template" value="person.b_day" youngest="18" oldest="70" format="DD.MM.YYYY"/>
  </sequence>
</env>
```

`tdcv2 person.tdc`

```
женщина: Наталья Степаненко, 19.08.1987
мужчина: Константин Тарасенко, 28.02.1990
женщина: Зоя Бондаренко, 02.12.1979
мужчина: Леонид Белых, 26.07.1960
женщина: Пелагея Коваленко, 07.08.1993
мужчина: Павел Коваленко, 28.07.1970
```

Мужским строкам достаются мужские имена, женским — женские, и всё это нигде не
написано руками. Дальше страница проходит по каждому семейству шаблонов с реальным
выводом.

## Персональные данные

| Адрес                     | Что выдаёт                               | Зависит от локали |
| :------------------------ | :--------------------------------------- | :---------------: |
| `person.male.firstName`   | Мужское имя                              |        да         |
| `person.female.firstName` | Женское имя                              |        да         |
| `person.lastName`         | Фамилия (см. заметку ниже)               |        да         |
| `person.male.diagnosis`   | Мужской диагноз + общие диагнозы         |        да         |
| `person.female.diagnosis` | Женский диагноз + общие диагнозы         |        да         |
| `person.gender`           | Случайный пол; ярлык берётся из локали   |        да         |
| `person.b_day`            | Дата рождения в заданном формате         |   только формат   |

Первые шесть есть в каждом языковом пакете реестра, их список — в
[каталоге](../data-packs/catalogue.md#top). **С программой поставляется только `en`.** Любой
другой язык сначала поставьте, например `tdcv2 pack add ru`
([Установка пакетов](../data-packs/installing-packs.md#top)). Локаль без установленного пакета
получает [TDC217](../reference/errors.md#top), который называет локали, где адрес есть.
Региональный вариант, например `en-gb`, читает пакет своего языка.

> [!NOTE]
> **Фамилии, которые меняются по родам**
>
> В большинстве языков `person.lastName` — один список на всех. Там, где фамилия меняется по
> родам, как в польском, чешском или литовском, в нём лежит мужская форма, а женская — в
> `person.female.lastName`.
>
> В русском (`ru`) и украинском (`uk`) иначе: `person.lastName` содержит только фамилии,
> одинаковые для мужчины и женщины. Те, что меняются, лежат в `person.male.lastName` и
> `person.female.lastName`.

### Имена — мужские и женские

Один и тот же генератор, по одному адресу на каждый пол:

```xml
<sequence name="M"><gen type="template" value="person.male.firstName"/></sequence>
<sequence name="F"><gen type="template" value="person.female.firstName"/></sequence>
```

`tdcv2 names.tdc (local=ru)`

```
муж=Дмитрий    жен=Анна
муж=Андрей     жен=Мария
муж=Максим     жен=Екатерина
муж=Олег       жен=Ольга
муж=Сергей     жен=Юлия
муж=Владимир   жен=Ирина
```

Два отдельных адреса нужны, когда пол строки уже задан (как в примере с
согласованной записью выше). Если же пол хочется выбрать случайно, сначала берут
один жребий по `person.gender` (см. раздел ниже).

### Фамилии и диагнозы

`person.lastName` и гендерные адреса `person.*.diagnosis` работают так же — выбираете
адрес, получаете значение из пула:

```xml
<sequence name="L"><gen type="template" value="person.lastName"/></sequence>
<sequence name="D"><gen type="template" value="person.male.diagnosis"/></sequence>
```

`tdcv2 patient.tdc (local=ru)`

```
фамилия=Кравчук      диагноз=Варикоцеле
фамилия=Розенберг    диагноз=Рак прямой кишки
фамилия=Осипенко     диагноз=Хронический панкреатит
фамилия=Восканян     диагноз=Хронический артрит
фамилия=Нестеренко   диагноз=Хронический гастрит
фамилия=Гриценко     диагноз=Простатит
```

Пулы диагнозов разделены по полу для правдоподобия — `person.female.diagnosis`
берёт из женского списка, смешанного с общими состояниями, — поэтому у них тот же
раздел `male` / `female`, что и у имён. Используйте их для синтетических медицинских
фикстур, где ярлык должен просто _выглядеть_ правдоподобно, а не быть клинически
точным.

### `person.gender` — ярлык, зависящий от локали

`person.gender` — это не фиксированная строка `Male` / `Female`, а ярлык из списка
текущей локали (примерно 50/50). Именно эти строки вы передаёте ключом в
[`parent`](../core-concepts/sequences.md#top), так что смена локали меняет и ключ, на
который вы сопоставляетесь:

```xml
<sequence name="Gender"><gen type="template" value="person.gender"/></sequence>
```

`tdcv2 gender.tdc (локализация: en и ru)`

```
local="en"     local="ru"
Male           мужчина
Male           мужчина
Female         женщина
Male           мужчина
Female         женщина
Male           мужчина
```

Под `local="en"` ключи — `Male` / `Female`; под `local="ru"` тот же жребий даёт
`мужчина` / `женщина`. В первом случае сопоставляйтесь через `parent="Gender.Male"`,
во втором — `parent="Gender.мужчина"`.

### Локализация — один адрес, два языка

Адрес не меняется — меняется только [`local`](../core-concepts/configuration.md#top) у
`<env>`. Вот `person.male.firstName` + `person.lastName`, отрендеренные один раз
по-английски и один раз по-русски, чтобы показать, как **один и тот же конфиг** даёт
локализованный вывод:

`tdcv2 names.tdc (локализация: en и ru)`

```
local="en"           local="ru"
Wesley Campos        Игорь Белых
Michael Thomas       Афанасий Костенко
Michael Peterson     Максим Крутых
John Young           Даниил Харченко
Paul Hamilton        Николай Седых
Lane Zhang           Вячеслав Ковальчук
```

Русская колонка — демонстрация локализации: суть в том, что один адрес ложится на тот
пакет данных, который выбирает локаль. Под `local="en"` по умолчанию берётся
английский.

## Местоположение

| Адрес              | Что выдаёт      | Зависит от локали |
| :----------------- | :-------------- | :---------------: |
| `location.country` | Название страны |        да         |

```xml
<sequence name="C"><gen type="template" value="location.country"/></sequence>
```

`tdcv2 country.tdc (local=en)`

```
Libya
Japan
Wallis and Futuna Islands
Colombia
Lesotho
Iceland
```

Список локализован: под `local="ru"` выходят русские названия (`Словения`, `Латвия`,
`Лаос`), под `local="es"` — испанские.

> [!NOTE]
> **Во всех локалях, у которых есть пакет**
>
> `location.country` есть в каждом языковом пакете реестра. Списки при этом разной длины: пакет
> называет те страны, для которых в его языке есть названия, поэтому в самом коротком их пара
> десятков, а в английском 237. У локали без установленного пакета списка нет: адрес выдаёт
> ошибку, а не молча переходит на английский.

Адреса `location.city` не существует. Города, регионы и почтовые индексы живут под
[`geo.*`](#geo--география-из-страновых-пакетов) — это следующий раздел, — потому что
приходят из **странового** пакета, а не из языкового.

### У восьми из этих стран в названии запятая

`Congo, Republic of (Brazzaville)`, `Korea, Republic of (South Korea)`,
`Micronesia, Federal States of` — восемь из 237 английских записей записаны так, как их
пишет список ISO: уточнение после запятой. Положите такую запись прямо в строку CSV — и
строка разъедется:

```xml
<line><data>${{Id}},${{Country}}</data></line>
```

`tdcv2 csv.tdc — во второй строке теперь три поля, а не два`

```
1,Mongolia
2,Korea, Republic of (South Korea)
3,India
```

Ответ у движка уже есть. Фильтр [`csv`](../core-concepts/output-formatting.md#top) берёт
значение в кавычки, причём **всегда**, а не когда сочтёт нужным: читатель вывода видит одно
правило, применённое ко всем строкам, вместо того чтобы гадать, какие значения оказались
особенными.

```xml
<line><data>${{Id}},${{Country|csv}}</data></line>
```

`tdcv2 csv.tdc — те же три строки, и вторая снова одно поле`

```
1,"Mongolia"
2,"Korea, Republic of (South Korea)"
3,"India"
```

Запятая может оказаться в любом значении из пакета — в названии компании, в улице, в
должности. `csv` — ответ для всех них, а колонка со странами просто первое место, где вы с
этим сталкиваетесь.

## `geo.*` — география из страновых пакетов

`location.*` — это голос **языкового** пакета: названия стран на языке читателя. В `geo.*`
лежит два вида данных. Часть адресов — из языкового пакета: список стран, взвешенный по числу
жителей, столицы и валюты. Остальные — из **странового** пакета: места внутри одной страны.

| Адрес                         | Откуда           | Что даёт                                       |
| :---------------------------- | :--------------- | :--------------------------------------------- |
| `geo.country`                 | языковой пакет   | Название страны, **взвешенное по населению**   |
| `geo.capitalByCountry.<Страна>` | языковой пакет | Столица этой страны |
| `geo.currencyByCountry.<Страна>` | языковой пакет | Название валюты этой страны |
| `geo.currencyCodeByCountry.<Страна>` | языковой пакет | Код ISO валюты этой страны |
| `geo.direction` | языковой пакет | `North`, `Southeast`, `West-Southwest`, … словами языка |
| `<страна>.geo.city`           | страновой пакет  | Город этой страны                              |
| `<страна>.geo.<единица>`      | страновой пакет  | Административная единица — **словом этой страны** |
| `<страна>.geo.<индекс>`       | страновой пакет  | Почтовый индекс, тоже словом этой страны       |
| `<страна>.geo.streetName`     | страновой пакет  | Название улицы                                 |

Три адреса `…ByCountry` заканчиваются названием страны, записанным так, как его пишет
`geo.country`: `geo.capitalByCountry.Argentina` даёт `Buenos Aires`. Чтобы столица следовала
за разыгранной страной, подставьте её последовательность:
`value="geo.capitalByCountry.${{Country}}"` ([Связанные данные](../guides/coherent-data.md#top)).
Такой адрес принимает все те же атрибуты, что и обычный.

Пять строк языкового пакета есть не в каждом языке: в `en` и `ru` есть, в `es` нет. Попросите
`geo.country` при `local="es"` — прогон остановится с TDC217 и назовёт локали, где эти данные
есть.

Страновой пакет сначала поставьте: `tdcv2 pack add russia`. С программой идёт только `usa`.
**Страновой пакет называет свои единицы так, как их называет эта страна**, поэтому последняя
часть адреса у разных стран разная:

| Лист | Примеры |
| :--- | :------ |
| `geo.city` | Почти каждый страновой пакет |
| `geo.postalCode`, `geo.zip`, `geo.postcode`, `geo.cep` | `germany.geo.postalCode`, `usa.geo.zip`, `united_kingdom.geo.postcode`, `brazil.geo.cep` |
| `geo.region` | `france.geo.region`, `italy.geo.region` |
| `geo.province` | `canada.geo.province`, `spain.geo.province` |
| `geo.state`, `geo.county` | `usa.geo.state`, `usa.geo.county` |
| `geo.district`, `geo.municipality` | `turkey.geo.district`, `norway.geo.municipality` |
| `geo.department`, `geo.canton`, `geo.prefecture` | `colombia.geo.department`, `switzerland.geo.canton`, `japan.geo.prefecture` |
| `geo.streetName`, `geo.streetNamed` | `usa.geo.streetName`, а `usa.geo.streetNamed` — только улицы с названиями, без номерных |

Поэтому `usa.geo.province` — не адрес: у США есть `usa.geo.state` и `usa.geo.zip`.

**Угадывать — это и есть предусмотренный способ узнать.** Напишите тот лист, которого
ждёте, и запустите `check` — диагностика перечислит то, что есть на самом деле:

`tdcv2 check geo.tdc`

```
error[TDC071]: unknown template path "usa.geo.province"
 --> geo.tdc:4:35
  |
4 |       <gen type="template" value="usa.geo.province"/>
  |                                   ^^^^^^^^^^^^^^^^
  |
note: Beside it: usa.geo.city, usa.geo.county, usa.geo.state, usa.geo.stateAbbr, usa.geo.streetName, usa.geo.streetNamed, … (1 more).

aborted: 1 error
```

Что несёт конкретная страна, смотрите в
[Пакетах данных](../data-packs/overview.md#top).

### `location.country` и `geo.country` — разные списки

Оба настоящие, и отвечают они на разные вопросы:

```xml
<sequence name="Flat"><gen type="template" value="location.country"/></sequence>
<sequence name="Weighted"><gen type="template" value="geo.country"/></sequence>
<sequence name="City"><gen type="template" value="usa.geo.city"/></sequence>
```

`tdcv2 geo.tdc (count=5, local=en)`

```
Burundi | Indonesia | Los Angeles
Singapore | China | New York
Congo, Republic of (Brazzaville) | India | Phoenix
Estonia | China | Chicago
Cyprus | United States | Houston
```

`location.country` выбирает **равномерно из 237** названий, поэтому Бурунди выпадает так же
часто, как Китай. Это то, что нужно, когда колонка означает «любая страна» — когда проверке
всё равно, какая именно.

`geo.country` выбирает из **36 стран, взвешенных по населению**, поэтому Китай и Индия
попадаются часто, а хвост — редко. Это то, что нужно, когда колонка должна выглядеть как
клиентская база. Равномерные страны в таблице клиентов — первейший признак того, что данные
сгенерированы.

Ни один из двух не «правильнее». Берите тот, чей вопрос совпадает с вашей колонкой.

## Даты

Оба шаблона дат используют те же токены формата (и зависящие от локали `L` / `LL`),
что и [генератор `date`](date.md#top).

### `person.b_day` — дата рождения

| Атрибут     | По умолчанию  | Описание                                       |
| :---------- | :------------ | :--------------------------------------------- |
| `oldest`    | `80`          | Максимальный возраст (лет)                     |
| `youngest`  | `10`          | Минимальный возраст (лет)                      |
| `format`    | `L`           | Формат вывода (TDC date-format)                |
| `local`     | из `<env>`    | Локаль для локализованных форматов (`L`, `LL`) |
| `precision` | `millisecond` | `day`, `second` или `millisecond`              |

Используйте, когда записи нужна дата рождения с ограничением по возрасту — окно
`youngest` / `oldest` держит всех внутри правдоподобного возрастного диапазона.

> [!NOTE]
> **Одна и та же дата рождения, два умолчания**
>
> `person.b_day` и [`<gen type="date" value="birth">`](date.md#день-рождения-через-valuebirth)
> считают одно и то же из одного возрастного окна — и умолчания у них разные: шаблон
> берёт **миллисекунду**, генератор дат — **день**. При формате без времени разницы не
> видно. Попросите время — и разница окажется всем значением:
>
> ```
> person.b_day                  1976-07-06 11:28:39.539
> <gen type="date" value="birth">  1999-01-21 00:00:00.000
> ```
>
> Пишите `precision="day"` на шаблоне, когда дата рождения должна быть датой и ничем
> больше. Это не только косметика: округление до дня может сдвинуть значение в соседнюю
> дату, поэтому две точности не всегда дают один и тот же день.

```xml
<gen type="template" value="person.b_day" youngest="18" oldest="65" format="YYYY-MM-DD"/>
```

`tdcv2 bday.tdc`

```
1997-07-03
1988-10-22
2000-09-12
1987-08-06
1972-10-18
1984-06-09
```

#### Локализованные названия месяцев через `LL`

Формат `LL` пишет месяц словом на языке локали — сама дата не меняется, меняется
только её написание:

`tdcv2 bday.tdc (format=LL, локализация: en и ru)`

```
local="en"            local="ru"
November 18, 1999     18 ноября 1999 г.
February 22, 1973     22 февраля 1973 г.
April 15, 1999        15 апреля 1999 г.
April 30, 1971        30 апреля 1971 г.
June 17, 1986         17 июня 1986 г.
September 17, 1988    17 сентября 1988 г.
```

### `date.range` — дата из диапазона

| Атрибут     | По умолчанию | Описание                                      |
| :---------- | :----------- | :-------------------------------------------- |
| `range`     | —            | **Обязательный.** `"YYYY.MM.DD - YYYY.MM.DD"` |
| `format`    | `L`          | Формат вывода                                 |
| `local`     | из `<env>`   | Локаль для локализованных форматов            |
| `precision` | `day`        | `day`, `second` или `millisecond`             |

`range` принимает только такое написание: две даты через **точки**, разделённые
дефисом. Написание `"2020-01-01..2020-12-31"`, которое использует `<gen type="date">`,
получает отказ [TDC073](../reference/errors.md#top), а не читается неправильно молча.

Используйте для любой даты, кроме дня рождения — дата заказа, регистрации, события —
везде, где нужен равномерный жребий между двумя явными границами.

```xml
<gen type="template" value="date.range" range="2020.01.01 - 2025.12.31" format="DD.MM.YYYY"/>
```

`tdcv2 event.tdc`

```
29.08.2024
20.07.2023
25.01.2025
25.05.2023
04.07.2021
29.12.2022
```

Та же локализация `LL` работает и здесь — поменяйте на `format="LL"`, и месяц
напечатается словом на активной локали (`December 8, 2023` под `en`,
`8 декабря 2023 г.` под `ru`).

#### Отметка времени вместо даты

По умолчанию жребий прилипает к **дню**, поэтому формат, запрашивающий время, каждую
строку печатает полночь. `precision="second"` разыгрывает и время суток:

```xml
<gen type="template" value="date.range" range="2020.01.01 - 2025.12.31"
     precision="second" format="YYYY-MM-DD HH:mm:ss"/>
```

`tdcv2 event.tdc (precision=second)`

```
2024-08-10 07:59:57
2021-01-22 23:48:52
2021-06-06 17:44:00
2025-12-17 04:31:37
```

Это зеркало примечания про `person.b_day` выше: день рождения по умолчанию —
**миллисекунда**, а диапазон — **день**, так что каждому нужна поправка в свою
сторону, если нужно поведение другого.

## Технические идентификаторы

Тот же `type="template"` строит и **алгоритмические идентификаторы** — UUID, e-mail,
IBAN, номера карт, налоговые и документные номера с контрольной суммой. Два правила
именования:

- **Глобальные** идентификаторы несут префикс `common.` — `common.id.uuid`,
  `common.finance.iban`, `common.payment.card.pan`, `common.phone.e164`.
- **Привязанные к стране** начинаются с названия страны — `russia.tax.inn_org`,
  `russia.docs.snils`, `brazil.tax.cpf`, `poland.docs.pesel`.

### Почему это не просто случайные цифры

У большинства «номеров-идентификаторов» есть **контрольная цифра**, посчитанная из
остального номера (Луна, mod-11, ISO 7064, …). Десять случайных цифр забракует первая
же проверка формата, так что тесты на них бесполезны. Эти шаблоны вычисляют контрольную
цифру, поэтому значение **проходит свою контрольную сумму**.

> [!CAUTION]
> **Корректный номер может оказаться чьим-то**
>
> Остальная часть номера случайна, поэтому сгенерированный SSN, CPF, PESEL, ИНН, IBAN или
> телефон **может принадлежать реальному человеку или компании**. Не звоните и не пишите на
> сгенерированные телефоны, не отправляйте деньги на сгенерированные счета и не передавайте
> сгенерированные идентификаторы в настоящие сервисы. Диапазоны, отведённые под примеры и
> тесты, используют лишь несколько адресов:
> [Адреса, которые никогда не дают настоящий номер](../reference/identifiers.md#адреса-которые-никогда-не-дают-настоящий-номер).

### Идентификаторы и интернет

```xml
<gen type="template" value="common.id.uuid"/>
<gen type="template" value="common.id.ulid"/>
<gen type="template" value="common.internet.email"/>
<gen type="template" value="common.internet.ipv4"/>
<gen type="template" value="common.system.semver"/>
```

`tdcv2 ids.tdc`

```
common.id.uuid          b04b0159-d6a6-441f-b3cb-8941d2742bd0
common.id.ulid          609Q13BKAVCMD292YSS7RQ1HK9
common.internet.email   uak1benwm6@fixture-odkd82.test
common.internet.ipv4    192.168.102.101
common.system.semver    7.0.7
```

E-mail и домены используют зарезервированные IANA домены верхнего уровня (`.test`,
`.invalid`, `.example`), а IP — частные диапазоны, поэтому они не ведут к настоящему ящику, сайту или узлу.
Также доступны: `common.id.nanoid`,
`common.id.object_id`, `common.internet.url`, `common.internet.mac`,
`common.internet.slug`, `common.internet.username`.

### Финансы и платежи

```xml
<gen type="template" value="common.finance.iban"/>
<gen type="template" value="common.finance.bic"/>
<gen type="template" value="common.payment.card.pan"/>
<gen type="template" value="russia.bank.account"/>
```

`tdcv2 finance.tdc`

```
common.finance.iban       DE68702701363846402097
common.finance.bic        SAHTDENW5OW
common.payment.card.pan   4242420270136385
russia.bank.account       40802810546402097727
```

IBAN несёт корректную контрольную сумму ISO 7064 mod-97, номер карты (PAN) — корректную
проверку Луна, а российский счёт — корректный межполевой ключ mod-10. PAN начинается с
`411111` или `424242`, но тестовой картой это его не делает: для тестового режима платёжного
сервиса берите те номера, которые публикует сам сервис.

### Товары и устройства

```xml
<gen type="template" value="common.book.isbn13"/>
<gen type="template" value="common.product.ean13"/>
<gen type="template" value="common.device.imei"/>
<gen type="template" value="common.vehicle.vin"/>
```

`tdcv2 products.tdc`

```
common.book.isbn13     9790270136387
common.product.ean13   7027013638467
common.device.imei     702701363846407
common.vehicle.vin     0AK1BDNX8L5640209
```

Также доступны: `common.book.isbn10`, `common.product.gtin14`, `common.product.upc_a`,
`common.periodical.issn`, `common.device.iccid`.

### Безопасность и хеши

```xml
<gen type="template" value="common.security.api_key"/>
<gen type="template" value="common.security.otp"/>
<gen type="template" value="common.security.sha256"/>
<gen type="template" value="common.git.sha"/>
```

`tdcv2 security.tdc`

```
common.security.api_key   tdc_i1Hk26NbKrPdP5H5xnmFlk3XbH5rBSI9
common.security.otp       702701
common.security.sha256    b04b01595d6a6141fcc3cb08941d2742bd0800d71700...
common.git.sha            b04b01595d6a6141fcc3cb08941d2742bd0800d7
```

Также доступны: `common.security.jwt`, `common.security.md5`, `common.security.sha1`,
`common.security.totp_secret`.

### Телефоны

`common.phone.e164` выбирает случайную страну; у каждой страны есть и свой адрес. Все выдают
форму E.164. Адреса США, Канады, Великобритании, Ирландии, Франции и Германии берут номера,
отведённые для вымысла, например от `555-0100` до `555-0199` после настоящего кода региона США. **Большинство
остальных собирает обычные мобильные номера, которые могут быть действующими**, — так
работает и `russia.phone` с форматом `+7 9XX`, — а `common.phone.e164` смешивает оба вида,
поэтому никогда не звоните и не пишите на них:

```xml
<gen type="template" value="russia.phone"/>
<gen type="template" value="common.phone.e164"/>
```

`tdcv2 phones.tdc`

```
russia.phone        +79702701363
russia.phone        +79682926087
common.phone.e164   +447700900829
common.phone.e164   +33639980532
```

### Национальные налоговые и документные номера

У каждой страны свои налоговые номера и номера документов. Одного российского набора
хватает для большинства нужд, и у всех четырёх номеров ниже есть контрольные цифры:

```xml
<gen type="template" value="russia.docs.snils"/>
<gen type="template" value="russia.tax.inn_org"/>
<gen type="template" value="russia.tax.inn_person"/>
<gen type="template" value="russia.tax.ogrn"/>
```

`tdcv2 ru-ids.tdc`

```
russia.docs.snils       70270136346
russia.tax.inn_org      7027136386
russia.tax.inn_person   702713638455
russia.tax.ogrn         1707038464021
```

Другие страны устроены так же — `usa.docs.ssn`, `brazil.tax.cpf`, `poland.docs.pesel`,
`germany.tax.vat`, `france.tax.siren`, — когда их пакет установлен:
`tdcv2 pack add brazil poland germany france`. Все адреса по странам перечислены в
[каталоге](../data-packs/catalogue.md#top).

```xml
<gen type="template" value="brazil.tax.cpf"/>
<gen type="template" value="poland.docs.pesel"/>
<gen type="template" value="germany.tax.vat"/>
<gen type="template" value="france.tax.siren"/>
```

`tdcv2 world-ids.tdc`

```
brazil.tax.cpf       64173916477
poland.docs.pesel    18302310570
germany.tax.vat      DE153363548
france.tax.siren     860356302
```

Четыре страны, четыре схемы, один тег: у CPF пара контрольных цифр по mod-11, у PESEL
внутри дата рождения и цифра по mod-10, у немецкого VAT свой mod-11, у SIREN проверка по
Луну. Все проходят проверку формата, и любой может принадлежать реальному человеку или
компании.

### Параметры

Многие идентификаторы принимают **параметры** — передавайте их обычными атрибутами на
[`<gen>`](../reference/tags.md#top). Любой параметр, который вы опустили, берётся
случайно; заданный — закрепляется во всех строках. Например, зафиксируем домен
e-mail:

```xml
<gen type="template" value="common.internet.email" domain="example.test"/>
```

`tdcv2 email.tdc`

```
u99o89qpeo@example.test
pk9p3g482c@example.test
vyjs5yc5n2@example.test
oau8cd92kv@example.test
g2z4nh4999@example.test
```

Страновые генераторы принимают свои параметры — код налоговой (`tax_office`), пол
(`sex`), префикс, — и контрольная цифра всегда пересчитывается, чтобы остаться
верной. Какие параметры принимает конкретный адрес, определяет стоящий за ним
[пакет данных](../data-packs/overview.md#top): каждая локальная `<sequence name="…">` в
пакете — это один параметр. Неверный параметр — понятная ошибка (`TDC072`), никогда не
тихая: TDC сообщает, что адрес на самом деле принимает. Если в адресе есть `${{…}}`, параметр
отклоняется, когда его не принимает ни один из пакетов, которые адрес может назвать.

> [!NOTE]
> **Только цифры**
>
> Американские номера выходят одними цифрами. Чтобы напечатать разделители, добавьте
> [маску](../guides/masks-and-case.md#top): `mask="xxx-xx-xxxx"` превращает `691768257` в
> `691-76-8257`.

### Как устроены контрольные цифры

Логика контрольной суммы не спрятана в скомпилированном коде — каждый пакет считает свою
контрольную цифру **декларативно** тегом [`<compute>`](../reference/compute.md#top),
прямо рядом с данными. Поменялись правила в стране — вы правите текстовый файл пакета, а
не движок. Как устроен пакет — см. [Пакеты данных](../data-packs/overview.md#top).

## Где хранятся данные шаблонов

В [пакетах данных](../data-packs/overview.md#top) — это обычные текстовые файлы, по одному на
адрес. С программой идут три пакета: `common`, `en` и `usa`. Любой другой язык и любая страна
ставятся одной командой:

```sh
tdcv2 pack add ru brazil
```

Можно написать и свой пакет. Список значений в текстовом файле становится отдельным адресом, и
генератор с контрольными цифрами тоже может жить в пакете: см.
[Свой пакет](../data-packs/writing-your-own.md#top).

## См. также

- **[Дата](date.md#top)** — токены формата, которые используют эти шаблоны дат.
- **[`<compute>`](../reference/compute.md#top)** — как определяются контрольные суммы.
- **[Справочник: генераторы](../reference/generators.md#top)** — полный каталог идентификаторов.
- **[Пакеты данных](../data-packs/overview.md#top)** — откуда берутся данные шаблонов и как добавить свои.

---

← Назад: [number](./number.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Файл](./file.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/generators/template)**
