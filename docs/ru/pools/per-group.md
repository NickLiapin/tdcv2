<a name="top"></a>

[English](../../pools/per-group.md#top) · **Русский** · [Español](../../es/pools/per-group.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/pools/per-group)**

← Назад: [Пул для каждой строки](./per-row.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Обзор](../constructs/overview.md#top) →

---

# Пул для группы строк

[Пул на строку](per-row.md#top) принадлежит одной строке. Но бывают списки, которые принадлежат
группе строк: дежурные врачи в конкретный день, товар на полке до следующей поставки. Каждого
пациента в понедельник принимает один из понедельничных врачей, и каждая продажа до следующей
поставки идёт с одной и той же полки.

`per="Day"` и `renew=` строят для такой группы одну таблицу и отдают её каждой строке группы.
Строка берёт из неё члена так же, как из любого [пула](overview.md#top), а всю таблицу читает и
печатает так же, как таблицу пула на строку.

## Одна таблица на значение: `per="Day"`

```xml
<env count="6" seed="clinic" local="en">
  <pool name="Doctors" count="6">
    <sequence name="name"><gen type="template" value="person.lastName"/></sequence>
  </pool>
  <sequence name="Day"><gen type="text" value="Mon,Tue,Wed" order="sequential"/></sequence>
  <pool name="OnDuty" per="Day" count="2">
    <sequence name="doctor" uniq="true"><gen type="pool" value="Doctors"/></sequence>
  </pool>
  <sequence name="SeenBy"><gen type="pool" value="OnDuty"/></sequence>
</env>
<block>
  <line><data>${{_count}} ${{Day}}: on duty ${{OnDuty.doctor.name}}, seen by ${{SeenBy.doctor.name}}</data></line>
</block>
```

`tdcv2 duty.tdc`

```
1 Mon: on duty Cole,Nguyen, seen by Nguyen
2 Tue: on duty Ho,Nguyen, seen by Nguyen
3 Wed: on duty Carr,Walker, seen by Walker
4 Mon: on duty Cole,Nguyen, seen by Nguyen
5 Tue: on duty Ho,Nguyen, seen by Ho
6 Wed: on duty Carr,Walker, seen by Walker
```

`per="Day"` называет колонку, объявленную выше пула. Все строки с одинаковым Day получают одну и
ту же таблицу, где бы они ни стояли в прогоне: строки 1 и 4 — обе понедельник, и в обеих
дежурят Cole и Nguyen. `SeenBy` берёт одного из врачей своего дня.

Строка с пустым Day — такое оставляют [`missing=`](../guides/missing-data.md#top) или `parent=` —
не входит ни в какую группу: из пула она ничего не читает.

## Новая таблица, когда что-то случилось: `renew=`

```xml
<env count="8" seed="shop" local="en">
  <sequence name="Event"><gen type="text" value="restock,sale,sale,sale,restock,sale,sale,sale" order="sequential"/></sequence>
  <sequence name="Delivered"><gen type="number" value="2..3"/></sequence>
  <pool name="Shelf" renew="Event == 'restock'" count="Delivered">
    <sequence name="sku" uniq="true"><gen type="regex" value="SKU-[0-9]{3}"/></sequence>
  </pool>
  <sequence name="Sold"><gen type="pool" value="Shelf"/></sequence>
</env>
<block>
  <line each="Shelf" if="Shelf._renewed"><data>  on the shelf: ${{Shelf.sku}}</data></line>
  <line><data>${{_count}} ${{Event}}: sold ${{Sold.sku}}</data></line>
</block>
```

`tdcv2 shelf.tdc`

```
  on the shelf: SKU-049
  on the shelf: SKU-842
1 restock: sold SKU-049
2 sale: sold SKU-842
3 sale: sold SKU-049
4 sale: sold SKU-842
  on the shelf: SKU-138
  on the shelf: SKU-418
5 restock: sold SKU-418
6 sale: sold SKU-418
7 sale: sold SKU-418
8 sale: sold SKU-138
```

`renew=` принимает условие, записанное так же, как [`if=`](../constructs/conditional-output.md#top).
Первая строка всегда начинает группу, а также каждая строка, где условие выполняется. Строки
после неё делят её таблицу до следующей такой строки. Здесь строки 1–4 продают из одной поставки,
а строки 5–8 — из следующей.

## Как строка читает пул

- **`<gen type="pool" value="OnDuty"/>`** берёт одного члена группы своей строки, как из любого
  пула. [`filter=`](filter.md#top) выбирает только среди членов этой группы.
- **`<line each="Shelf">`**, **`${{Shelf.sku}}`** и **`${{Shelf._length}}`** читают таблицу
  группы так же, как [пул на строку](per-row.md#как-строка-читает-свой-пул) читает свою.
- **`${{Shelf._renewed}}`** равно `true` на строке, которая начинает новую группу: на первой
  строке с группой и на каждой строке, чья группа отличается от группы предыдущей. `<line
  each="Shelf" if="Shelf._renewed">` печатает таблицу группы один раз, на её первой строке.

## Что видит член пула

- При `per="Day"` член видит колонку `Day` и больше ничего из строки. Строки одного дня делят
  таблицу и различаются во всех остальных колонках.
- Член, который отмеряет дату от `Day`, отмеряет её от того, что `Day` печатает. С
  `format="YYYY-MM-DD"` это полночь, даже если колонка вытянула и время; с `format="YYYY-MM"`
  это первое число месяца. Это верно для любого `Day`: шаблона, поля другого пула, веток `if=`
  со своими форматами. Формат без года, например `DD.MM`, не называет одной даты, и он
  отклоняется: командой `check` (`TDC240`) или при запуске, если формат известен только там.
- При `renew=` член видит каждую колонку, объявленную выше пула, такой, какая она на первой
  строке группы. `count=` может назвать такую колонку: здесь `Delivered` строки с поставкой
  задаёт её размер.

## Правила

- `per=` принимает `row` или колонку, объявленную выше пула (`TDC317`).
- `count=` — число или диапазон. При `per="Day"` диапазон разыгрывается один раз на значение,
  поэтому в каждый понедельник одинаковое число членов; колонка там запрещена, потому что строки
  одного дня не обязаны в ней совпадать (`TDC318`). При `renew=` можно назвать и колонку,
  объявленную выше, — её читают на первой строке группы.
- `per=` и `renew=` вместе не пишутся (`TDC322`), а `renew=` нужно условие (`TDC323`). Условие
  читает только колонки, объявленные выше пула (`TDC308`), потому что решает, какую таблицу
  получит строка.
- Из группового пула берёт колонка, объявленная ниже него (`TDC324`), но не член другого пула
  (`TDC319`) и не член `<uniq>` или `<distinct>` (`TDC325`): они сравнивают членов из одной
  таблицы, а у группового пула таблица своя у каждой группы.
- Каждая таблица строится из своего зерна: зерно прогона, имя пула и значение `Day` или строка,
  с которой началась группа. Строка находит свою группу, не строя группы до неё, поэтому
  потоковый движок и `--jobs` дают те же байты.

---

← Назад: [Пул для каждой строки](./per-row.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Обзор](../constructs/overview.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/pools/per-group)**
