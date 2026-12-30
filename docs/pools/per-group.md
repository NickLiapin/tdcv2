<a name="top"></a>

**English** · [Русский](../ru/pools/per-group.md#top) · [Español](../es/pools/per-group.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/pools/per-group)**

← Previous: [A pool for every row](./per-row.md#top) · **[Contents](../README.md#top)** · Next: [Overview](../constructs/overview.md#top) →

---

# A pool for a group of rows

A [per-row pool](per-row.md#top) belongs to one row. Some lists belong to a group of rows
instead: the doctors on duty on a given day, the stock on the shelf until the next delivery.
Every patient seen on Monday is seen by one of Monday's doctors, and every sale until the next
delivery comes off the same shelf.

`per="Day"` and `renew=` build one table for such a group and give it to every row in the
group. A row draws a member from it as it draws from any [pool](overview.md#top), and reads or
prints the whole table as it does a per-row pool's.

## One table per value: `per="Day"`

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

`per="Day"` names a column declared above the pool. Every row that holds the same Day gets the
same table, wherever the row is in the run: rows 1 and 4 are both Monday, and both have Cole
and Nguyen on duty. `SeenBy` takes one of the row's own day's doctors.

A row whose Day is blank, which [`missing=`](../guides/missing-data.md#top) or `parent=` can
leave, belongs to no group: it reads nothing from the pool.

## A new table when something happens: `renew=`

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

`renew=` takes a condition, written as an [`if=`](../constructs/conditional-output.md#top) is. The first
row always starts a group, and so does every row where the condition holds. The rows after it
share its table until the next such row. Here rows 1 to 4 sell from one delivery and rows 5 to
8 from the next.

## Reading the pool from the row

- **`<gen type="pool" value="OnDuty"/>`** takes one member of the row's group, as from any
  pool. [`filter=`](filter.md#top) chooses among that group's members only.
- **`<line each="Shelf">`**, **`${{Shelf.sku}}`** and **`${{Shelf._length}}`** read the
  group's table as a [per-row pool](per-row.md#reading-the-pool-from-the-row) reads its own.
- **`${{Shelf._renewed}}`** is `true` on a row that starts a new group: the first row with a
  group, and every row whose group differs from the row before it. `<line each="Shelf"
  if="Shelf._renewed">` prints a group's table once, on its first row.

## What a member can read

- Under `per="Day"`, a member reads the column `Day` and nothing else of the row. The rows of
  one day share the table and differ in every other column.
- A member that measures a date from `Day` measures from what `Day` prints. With
  `format="YYYY-MM-DD"` that is midnight, also when the column drew a time of day; with
  `format="YYYY-MM"` it is the first of the month. This holds for any `Day`: a template, a field
  of another pool, or `if=` branches with formats of their own. A format that leaves out the
  year, such as `DD.MM`, names no one date and is refused, by `check` (`TDC240`) or by the run
  when only the run knows the format.
- Under `renew=`, a member reads every column declared above the pool, as it stands on the
  group's first row. `count=` may name such a column: here `Delivered` on the restock row sizes
  the delivery.

## Rules

- `per=` takes `row`, or a column declared above the pool (`TDC317`).
- `count=` is a number or a range. With `per="Day"` a range is drawn once per value, so every
  Monday has the same number of members; a column is refused there, because the rows of a day
  need not agree on it (`TDC318`). With `renew=` it may also name a column declared above,
  read on the group's first row.
- `per=` and `renew=` are not written together (`TDC322`), and `renew=` needs a condition
  (`TDC323`). The condition reads only columns declared above the pool (`TDC308`), because it
  decides which table a row gets.
- A group pool is drawn from by a column declared below it (`TDC324`), not by a member of
  another pool (`TDC319`), and not inside a `<uniq>` or `<distinct>` (`TDC325`): those compare
  members out of one table, and a group pool has one per group.
- Each table comes from a seed of its own: the run's seed with the pool's name and the value
  of `Day`, or the row its group started on. A row finds its group without building the groups
  before it, so the streaming engine and `--jobs` produce the same bytes.

---

← Previous: [A pool for every row](./per-row.md#top) · **[Contents](../README.md#top)** · Next: [Overview](../constructs/overview.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/pools/per-group)**
