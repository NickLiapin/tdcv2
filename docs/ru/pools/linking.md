<a name="top"></a>

[English](../../pools/linking.md#top) · **Русский** · [Español](../../es/pools/linking.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/pools/linking)**

← Назад: [Отбор через filter](./filter.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Пул для каждой строки](./per-row.md#top) →

---

# Связывание пулов

Один пул даёт строке согласованную запись. Несколько пулов дают строке согласованный
**мир**: клиники, которые существуют, врачи, работающие в одной из них, медсёстры,
работающие рядом с этими врачами. Эта страница о том, как части соединяются.

Способов связать ровно два, и отвечают они на разные вопросы:

| Связь                               | Где закрепляется                                          | Как пишется                              |
| :---------------------------------- | :-------------------------------------------------------- | :--------------------------------------- |
| **Пул разыгрывает из пула**         | на члене — этот врач работает в той клинике, всегда       | `<gen type="pool">` внутри `<pool>`      |
| **Две ссылки в строке согласованы** | на строке — медсестра этого пациента из клиники его врача | `filter=`, называющий поле другой ссылки |

Первое строит мир. Второе держит вместе одну строку.

## Пул, разыгрывающий из пула

Член одного пула может держать целого члена другого. Врачи принадлежат клиникам:

```xml
<tdc>
  <env count="8" seed="probe" local="en">
    <pool name="Clinics" count="3">
      <sequence name="city" uniq="true"><gen type="text" value="North,South,East"/></sequence>
      <sequence name="phone"><gen type="number" value="100..999"/></sequence>
    </pool>

    <pool name="Doctors" count="5">
      <sequence name="name"><gen type="template" value="person.lastName"/></sequence>
      <sequence name="at"><gen type="pool" value="Clinics"/></sequence>
    </pool>

    <sequence name="Seen"><gen type="pool" value="Doctors"/></sequence>
  </env>
  <block>
    <line><data>Dr. ${{Seen.name}} @ ${{Seen.at.city}} (tel ${{Seen.at.phone}})</data></line>
  </block>
</tdc>
```

`tdcv2 clinics.tdc`

```
Dr. Watson @ East (tel 825)
Dr. Watson @ East (tel 825)
Dr. Lewis @ North (tel 997)
Dr. Johnson @ South (tel 415)
Dr. Johnson @ South (tel 415)
Dr. Lewis @ North (tel 997)
Dr. Myers @ North (tel 997)
Dr. Lewis @ North (tel 997)
```

> [!NOTE]
> **Вывод показан для примера**
>
> Значения получены с фиксированным `seed`, то есть воспроизводимы, но конкретные строки
> могут отличаться между версиями ядра. Смотрите на них как на пример _формы_, а не как на
> гарантию.

Из этого вывода читаются три факта:

- **Точка уходит на уровень глубже.** `at` называет целую клинику, поэтому своего
  значения у неё нет; её поля — это `${{Seen.at.city}}` и `${{Seen.at.phone}}`. Написать
  `${{Seen.at}}` нельзя по той же причине, по которой нельзя `${{Seen}}`.
- **Связь закреплена на члене, а не на строке.** Dr. Watson в клинике East в каждой
  строке, где выпал этот врач, потому что клиника решилась тогда, когда строился
  _врач_.
- **Поля самой клиники ездят вместе.** East — это всегда 825: телефон принадлежит записи
  клиники, а не строке.

### Правило порядка

Пул может разыгрывать только из пула, **объявленного выше**. Пулы строятся в том порядке,
в каком написаны, поэтому у пула, названного ниже, таблицы ещё нет:

`tdcv2 clinics.tdc`

```
error[TDC236]: pool "Doctors" draws from "Clinics", which is not declared above it
 --> clinics.tdc:5:7
  |
5 |       <sequence name="at"><gen type="pool" value="Clinics"/></sequence>
  |       ^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^
  |
note: Pools are built in declaration order, so a pool can only read the pools above it. Move "Clinics" above "Doctors". That order is also why a cycle between pools cannot be written down.
```

Это правило заодно делает вторую работу: **цикл между пулами невозможно записать.**
Никакой проверки на циклы в TDC нет, потому что нечего проверять — `Doctors`,
дотягивающийся до `Clinics`, это поиск в таблице, а `Clinics`, дотягивающийся до
`Doctors`, это имя, которого ещё не существует. Пул, назвавший сам себя, получает тот же
код по той же причине.

### Насколько глубоко это идёт

Насколько напишете. Каждый уровень — обычный пул, который просто держит ссылку, поэтому
`${{Seen.at.region.name}}` не особый случай: это три таблицы и две связи.

Цена остаётся там, где хочется: каждый пул строится один раз до прогона, поэтому цепочка
в три уровня — это три небольшие таблицы и никакой работы на строку сверх самих выборов.

## Две согласованные ссылки

Второй вид связи — между двумя ссылками **в одной строке**. `filter` читает столбцы
текущей строки, а поля ссылки — такие же столбцы, как все остальные, поэтому медсестру
можно отобрать по клинике, в которой работает врач этой строки:

```xml
<tdc>
  <env count="8" seed="clinic" local="en">
    <pool name="Clinics" count="3">
      <sequence name="city" uniq="true"><gen type="text" value="North,South,East"/></sequence>
    </pool>
    <pool name="Doctors" count="6">
      <sequence name="name"><gen type="template" value="person.lastName"/></sequence>
      <sequence name="at"><gen type="pool" value="Clinics"/></sequence>
    </pool>
    <pool name="Nurses" count="9">
      <sequence name="name"><gen type="template" value="person.female.firstName"/></sequence>
      <sequence name="city"><gen type="text" value="North,South,East"/></sequence>
    </pool>

    <sequence name="Seen"><gen type="pool" value="Doctors"/></sequence>
    <sequence name="Assisted"><gen type="pool" value="Nurses" filter="city == Seen.at.city"/></sequence>
  </env>
  <block>
    <line><data>Dr. ${{Seen.name}} (${{Seen.at.city}}) + nurse ${{Assisted.name}} (${{Assisted.city}})</data></line>
  </block>
</tdc>
```

`tdcv2 team.tdc`

```
Dr. Malone (East) + nurse Virginia (East)
Dr. Smith (North) + nurse Nancy (North)
Dr. Santiago (East) + nurse Mildred (East)
Dr. Harris (South) + nurse Victoria (South)
Dr. Smith (North) + nurse Nancy (North)
Dr. Smith (North) + nurse Nancy (North)
Dr. Myers (North) + nurse Andrea (North)
Dr. Malone (East) + nurse Savannah (East)
```

Фильтр в одном выражении дотягивается через две связи: `Seen.at.city` — это город клиники
врача этой строки. Ничего специального для этого не сделано: к моменту, когда строится
`Assisted`, `Seen.at.city` уже столбец строки, потому что ссылки разрешаются в **порядке
объявления**, ровно как последовательности.

Объявлять ссылку, по которой вы фильтруете, **выше** той, которая фильтрует, — хорошая
привычка: так читается в том порядке, в каком всё происходит. Но движок этого не требует:
если поменять `Seen` и `Assisted` местами, вывод будет тот же, а `check` промолчит —
ТАБЛИЦЫ пулов строятся до того, как вытянута первая строка, поэтому фильтр находит нужное
на любой строке.

## Разобранный пример

Три уровня, четыре вида связи, один конфиг. Клиники существуют; врачи принадлежат клинике
и имеют специальность в заданной доле; пациенту нужна специальность, и его принимает
врач, у которого она есть.

```xml
<tdc>
  <env count="10" seed="clinic" local="en">
    <pool name="Clinics" count="3">
      <sequence name="city" uniq="true"><gen type="text" value="North,South,East"/></sequence>
      <sequence name="phone"><gen type="number" value="200..299"/></sequence>
    </pool>

    <pool name="Doctors" count="8">
      <sequence name="name"><gen type="template" value="person.lastName"/></sequence>
      <mix name="role" percent="25,75">
        <case><gen type="text" value="surgeon"/></case>
        <case><gen type="text" value="therapist"/></case>
      </mix>
      <sequence name="at"><gen type="pool" value="Clinics"/></sequence>
    </pool>

    <sequence name="Patient"><gen type="template" value="person.female.firstName"/></sequence>
    <sequence name="Needs"><gen type="text" value="surgeon,therapist" percent="30,70"/></sequence>
    <sequence name="Seen"><gen type="pool" value="Doctors" filter="role == Needs"/></sequence>
  </env>
  <block>
    <line><data>${{Patient}} needs a ${{Needs}} -> Dr. ${{Seen.name}}, ${{Seen.at.city}} clinic, tel ${{Seen.at.phone}}</data></line>
  </block>
</tdc>
```

`tdcv2 clinic.tdc`

```
Blanca needs a therapist -> Dr. Lang, East clinic, tel 233
Alison needs a therapist -> Dr. Malone, East clinic, tel 233
Lora needs a therapist -> Dr. Santiago, East clinic, tel 233
Phyllis needs a therapist -> Dr. Smith, North clinic, tel 255
Hannah needs a surgeon -> Dr. Sandoval, South clinic, tel 233
Linda needs a therapist -> Dr. Malone, East clinic, tel 233
Helene needs a surgeon -> Dr. Myers, North clinic, tel 255
Cynthia needs a therapist -> Dr. Lang, East clinic, tel 233
Lynn needs a therapist -> Dr. Santiago, East clinic, tel 233
Doris needs a therapist -> Dr. Smith, North clinic, tel 255
```

Каждое условие этого конфига выполняется в каждой строке, и ни одно не написано дважды:

- Двое из восьми врачей — хирурги, потому что `percent="25,75"` применяется к **членам**.
- Двоим из десяти пациентов нужен хирург, потому что `percent="30,70"` применяется к
  **строкам**. Это разные совокупности, и каждая доля точна в каждой своей сотне: 100
  членов, 100 строк. Восемь членов и десять строк — лишь начало такой сотни, поэтому обе
  доли здесь — выборки: двое из восьми — это сама доля, двое из десяти — близко к ней.
- Пациент, которому нужен хирург, к хирургу и попадает, потому что `filter="role == Needs"`
  сужает кандидатов.
- Телефон всегда принадлежит названному городу, потому что клиника — это запись, которую
  держит врач.

Маленький пул — это выборка из своего окна, поэтому при другом сиде хирургом может
оказаться один врач, трое или ни одного. Если ни одного, у первого пациента, которому
нужен хирург, кандидата нет, и прогон останавливается с ошибкой, называющей эту строку.
При `seed="s5"` этот конфиг останавливается на строке 3: _pool "Doctors": no member
satisfies filter="role == Needs" for row 3_. Пул из 100 врачей держит ровно 25 хирургов
при любом сиде.

Добавьте четвёртый уровень — регион, которому принадлежит клиника, — и форма конфига не
изменится. В этом и смысл конструкции.

## Чего нет

- **`<pool>` внутри `<pool>`.** Отклоняется (`TDC230`). Пул остаётся плоской таблицей,
  которую можно распечатать; вложенность сделала бы его деревом, и каждый следующий
  вопрос — уникальность, отбор, потолок памяти — пришлось бы задавать с уточнением «на
  какой глубине?». Вместо этого один пул ссылается на другой — о чём эта страница.
- **Пул, разыгрывающий из пула ниже себя или из самого себя.** Отклоняется (`TDC236`),
  как выше.
- **Веса у членов.** Собственного веса у члена пула нет. Используйте
  [`<mix>`](../constructs/mix.md#top) внутри пула — это то же самое, сказанное языком, на
  котором пул уже говорит, и оно точно в каждой сотне членов.
- **Ссылка с `parent=` на потоковом движке.** Это не отказ: такой конфиг направляется на
  движок в памяти, которому нужен весь столбец родителя, чтобы знать, какие строки вообще
  существуют.

## Рядом

- [Обзор](overview.md#top) — что такое пул и потолок размера
- [Отбор через `filter`](filter.md#top) — язык выражений, на котором записывается связь
- [Иерархические зависимости](../guides/hierarchical-dependencies.md#top) — `parent`, другой
  способ связать строки между собой

---

← Назад: [Отбор через filter](./filter.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Пул для каждой строки](./per-row.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/pools/linking)**
