<a name="top"></a>

[English](../../pools/filter.md#top) · **Русский** · [Español](../../es/pools/filter.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/pools/filter)**

← Назад: [Обзор](./overview.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Связывание пулов](./linking.md#top) →

---

# Отбор через `filter`

Без `filter` строка выбирает из всего пула. С ним — только из тех членов, которых
пропускает выражение.

Очевидный случай: пациент северной клиники должен попасть к врачу, который там работает.

```xml
<tdc>
  <env count="10" seed="clinic" local="en">
    <pool name="Doctors" count="6">
      <sequence name="clinic"><gen type="text" value="North,South"/></sequence>
      <sequence name="name"><gen type="template" value="person.lastName"/></sequence>
    </pool>

    <sequence name="Clinic"><gen type="text" value="North,South" percent="50,50"/></sequence>
    <sequence name="Patient"><gen type="template" value="person.female.firstName"/></sequence>
    <sequence name="Seen"><gen type="pool" value="Doctors" filter="clinic == Clinic"/></sequence>
  </env>
  <block>
    <line><data>${{Clinic}} | ${{Patient}} -> Dr. ${{Seen.name}} (${{Seen.clinic}})</data></line>
  </block>
</tdc>
```

`tdcv2 clinic.tdc`

```
North | Patsy -> Dr. Cole (North)
South | Carissa -> Dr. Thomas (South)
North | Christine -> Dr. Ho (North)
South | Kathryn -> Dr. Walker (South)
North | Hazel -> Dr. Carr (North)
North | Juanita -> Dr. Carr (North)
South | Lori -> Dr. Walker (South)
South | Rebecca -> Dr. Thomas (South)
South | Piper -> Dr. Walker (South)
North | Margaret -> Dr. Nguyen (North)
```

Клиника пациента и клиника врача совпадают в каждой строке.

## Выбор остаётся равномерным

`filter` решает, **какие члены предложены**, а не какой из них взят. Среди прошедших
выбор равномерный — северный пациент может попасть к любому из северных врачей.

Это стоит сказать вслух, потому что очевидная альтернатива — «взять первого
подходящего» — отдала бы всем северным пациентам одного и того же врача и тихо разрушила
разброс, ради которого пул и строился.

## Что означает имя внутри `filter`

Выражение вычисляется **сразу в двух областях видимости**: поля кандидата и столбцы
текущей строки.

| Имя              | Что читается                                             |
| :--------------- | :------------------------------------------------------- |
| `clinic`         | **поле** кандидата, если у пула есть поле с таким именем |
| `Clinic`         | **столбец** текущей строки                               |
| `Doctors.clinic` | всегда поле кандидата — уточнённая запись                |
| `North`          | голое слово, читается как строковый литерал              |

Порядок важен: голое имя сначала ищется среди полей члена и только потом среди столбцов
строки. Имя, которое есть и там и там, не угадывается, а отклоняется:

`tdcv2 clinic.tdc`

```
error[TDC232]: "clinic" in filter= is both a field of pool "Doctors" and a sequence — which one is meant is not decidable
 --> clinic.tdc:8:27
  |
8 |     <sequence name="Seen"><gen type="pool" value="Doctors" filter="clinic == clinic"/></sequence>
  |                           ^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^
  |
note: Rename one of them. Qualifying one side ("Doctors.clinic") does not help: the other "clinic" still reads as the member's field, so the test would compare a value with itself.
```

Уточнённое имя, которого у пула нет, тоже ловится:

`tdcv2 clinic.tdc`

```
error[TDC226]: filter= reads "Doctors.branch", but pool "Doctors" has no field "branch"
 --> clinic.tdc:7:27
  |
7 |     <sequence name="Seen"><gen type="pool" value="Doctors" filter="Doctors.branch == Site"/></sequence>
  |                           ^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^
  |
note: Fields of "Doctors": clinic.
```

**Неуточнённое** незнакомое имя намеренно не трогают: язык выражений читает голое слово
как строковый литерал, и именно так `filter="clinic == North"` говорит «только северные
врачи», ничего не объявляя.

## Это полноценное выражение

`поле == Столбец` — частая форма, но в `filter` можно писать всё, что понимает
[язык выражений](../constructs/conditional-output.md#операторы-сравнения): `!=`, `<`,
`>`, `<=`, `>=`, `&&`, `||`, `!` и арифметику.

Сравнение внутри фильтра подчиняется тем же правилам, что и везде, поэтому участник со
значением `01` находится строкой, которая произвела `1` — см.
[Сравнение и истинность](../reference/comparison.md#top).

Отсюда случаи поинтереснее клиники — покупатель берёт то, что ему по карману:

```xml
<tdc>
  <env count="8" seed="shop" local="en">
    <pool name="Catalog" count="6">
      <sequence name="item" uniq="true"><gen type="text" value="Kettle,Lamp,Chair,Desk,Rug,Clock"/></sequence>
      <sequence name="price"><gen type="number" value="10..300"/></sequence>
    </pool>

    <sequence name="Budget"><gen type="number" value="50..250"/></sequence>
    <sequence name="Buys"><gen type="pool" value="Catalog" filter="price <= Budget"/></sequence>
  </env>
  <block>
    <line><data>budget ${{Budget}} -> ${{Buys.item}} at ${{Buys.price}}</data></line>
  </block>
</tdc>
```

`tdcv2 shop.tdc`

```
budget 232 -> Rug at 11
budget 124 -> Clock at 92
budget 61 -> Rug at 11
budget 148 -> Rug at 11
budget 208 -> Lamp at 198
budget 54 -> Rug at 11
budget 102 -> Clock at 92
budget 60 -> Rug at 11
```

Никто не покупает дороже своего бюджета, и перечислять руками ничего не пришлось.

> [!WARNING]
> **Пишите `<=` и `&&` как есть**
>
> TDC не разворачивает XML-сущности. В `filter="price &lt;= Budget"` запись `&lt;` остаётся
> четырьмя обычными символами, и конфиг получает отказ (`TDC100`). Пишите тот оператор, который
> имеете в виду.

### Чего это стоит

Есть два пути, и какой из них сработает — решает то, как написан фильтр:

| Фильтр                              | Как отвечается строка                                                |
| :---------------------------------- | :------------------------------------------------------------------- |
| `поле == Столбец` (в любом порядке) | пул **один раз** раскладывается по корзинам; строка стоит один поиск |
| всё остальное                       | кандидаты перебираются на каждой строке — линейно по размеру пула    |

Оба варианта правильные. Именно эта разница объясняет, зачем у пула вообще есть
[потолок размера](overview.md#размер): перебор миллиона членов две тысячи раз — это
реальная цена, и потолок ровно там, где инструмент об этом говорит.

## `filter` — это не `if`, и `if` здесь недоступен

В других местах `if` сужает, спрашивая о **строке**, один раз на строку. `filter`
спрашивает о каждом **кандидате**, один раз на члена, — тридцать вопросов на строку для
пула из тридцати.

На ссылке на пул есть только `filter`. `if` [отвергается](../reference/errors.md#top),
потому что ссылка публикует целую ЗАПИСЬ, а не значение: условная не зарегистрировала бы
ни одной колонки `Ref.field`, и `${{Doctor.name}}` попал бы в вывод собственным текстом.

Чтобы часть строк осталась без записи, используйте `parent`. Он маскирует ссылку так же,
как любую другую последовательность, и на исключённых строках поля выходят пустыми:

```xml
<sequence name="Adult"><gen type="text" value="yes" if="Age >= 18"/></sequence>
<sequence name="Seen" parent="Adult"><gen type="pool" value="Doctors" filter="clinic == Clinic"/></sequence>
```

## Когда никто не подошёл

Раз `filter` не оставляет пустых ячеек, «никто не подошёл» — это ошибка, а не пропуск.
Сообщение называет строку и то значение, которое сузило выбор до нуля:

`tdcv2 clinic.tdc`

```
tdcv2: pool "Doctors": no member satisfies filter="clinic == Clinic" for row 3 (Clinic="South"). A filter narrows the members a row may draw from; when it narrows them to none there is nothing to substitute. Add a member that matches, or widen the filter.
```

Именно этот — отказ **во время прогона**: валидатор не знает, что ни один член не выйдет
`South`, пока пул не разыгран. Но там, где противоречие доказуемо по самой конфигурации —
обе стороны берутся из написанных списков, которые не пересекаются, — `check` отказывает
ещё до прогона и без догадок, кодом [`TDC225`](../reference/errors.md#top). Граница проходит
по тому, что можно доказать, а не по тому, когда отказ выпадает. Два способа починить
названы в сообщении — добавить подходящего члена или расширить фильтр, — а есть и третий:
задать полю пула тот же конечный список, из которого разыгрывается столбец строки, чтобы
каждое значение было представлено.

## Рядом

- [Обзор](overview.md#top) — что такое пул и тот потолок размера, о котором здесь речь
- [Связывание пулов](linking.md#top) — `filter`, читающий поле _другой_ ссылки на пул: так
  строится цепочка
- [Условия](../constructs/conditional-output.md#top) — `if` целиком, включая операторы,
  общие у него с `filter`

---

← Назад: [Обзор](./overview.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Связывание пулов](./linking.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/pools/filter)**
