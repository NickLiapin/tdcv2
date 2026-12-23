<a name="top"></a>

**English** · [Русский](../ru/pools/per-row.md#top) · [Español](../es/pools/per-row.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/pools/per-row)**

← Previous: [Linking pools together](./linking.md#top) · **[Contents](../README.md#top)** · Next: [A pool for a group of rows](./per-group.md#top) →

---

# A pool for every row

An order has lines, a patient has visits, a customer has addresses. Each of those is a
**record that owns a list of records**, and each record in the list has several fields: a
product, a quantity and a price; a date, a doctor and a diagnosis.

A [pool](overview.md#top) already builds records like that: its members draw from other pools,
compute formulas, walk dates. But an ordinary pool is built **once, for the whole run**, with a
fixed number of members. `per="row"` builds the pool again **for every row**, with that row's
own number of members, and the row owns the result.

```xml
<env count="4" seed="demo" local="en">
  <pool name="Products" count="5">
    <sequence name="sku" uniq="true"><gen type="regex" value="SKU-[0-9]{4}"/></sequence>
    <sequence name="price"><gen type="number" value="10..99"/></sequence>
  </pool>
  <sequence name="Id"><gen type="increment" value="1"/></sequence>
  <sequence name="Size"><gen type="number" value="1..3"/></sequence>
  <pool name="Lines" per="row" count="Size">
    <sequence name="product" uniq="true"><gen type="pool" value="Products"/></sequence>
    <sequence name="qty"><gen type="number" value="1..5"/></sequence>
    <sequence name="total"><gen type="formula" expr="qty * product.price"/></sequence>
  </pool>
  <sequence name="OrderTotal"><gen type="formula" expr="sum(Lines.total)"/></sequence>
</env>
<block>
  <line><data>INSERT INTO orders VALUES (${{Id}}, ${{OrderTotal}});</data></line>
  <line each="Lines"><data>INSERT INTO order_lines VALUES (${{_item_id}}, ${{Id}}, '${{Lines.product.sku}}', ${{Lines.qty}}, ${{Lines.total}});</data></line>
</block>
```

`tdcv2 orders.tdc`

```
INSERT INTO orders VALUES (1, 714);
INSERT INTO order_lines VALUES (1, 1, 'SKU-3945', 3, 219);
INSERT INTO order_lines VALUES (2, 1, 'SKU-3751', 5, 495);
INSERT INTO orders VALUES (2, 146);
INSERT INTO order_lines VALUES (4, 2, 'SKU-3945', 2, 146);
INSERT INTO orders VALUES (3, 249);
INSERT INTO order_lines VALUES (7, 3, 'SKU-3751', 1, 99);
INSERT INTO order_lines VALUES (8, 3, 'SKU-7400', 1, 77);
INSERT INTO order_lines VALUES (9, 3, 'SKU-3945', 1, 73);
INSERT INTO orders VALUES (4, 500);
INSERT INTO order_lines VALUES (10, 4, 'SKU-3945', 5, 365);
INSERT INTO order_lines VALUES (11, 4, 'SKU-3751', 1, 99);
INSERT INTO order_lines VALUES (12, 4, 'SKU-9432', 2, 36);
```

Every order has as many lines as its `Size` says. Each line takes a product from the
catalogue, and its price is that product's price on every order. No order has the same product
twice. The order's total is the sum of its own lines.

## How many members: `count`

| Written as     | Each row gets                                                       |
| :------------- | :------------------------------------------------------------------ |
| `count="3"`    | three members                                                       |
| `count="0..3"` | zero to three, drawn per row, both ends included                    |
| `count="Size"` | the whole number in the row's column `Size`, declared above the pool |

Zero is a size like any other: an order with no lines, a customer with no address. An `each`
over the pool then prints nothing for that row.

A column count has to be a whole number from 0 to 10,000 on every row. A blank cell, which
`missing=` or `parent=` can leave, counts as zero. Any other value stops the run with a line
that names the pool, the row and the column.

## What a member can read

Inside the pool everything an [ordinary pool](overview.md#a-pool-is-a-miniature-env) allows
works with the same meaning, over the members of **this row**:

- a `<mix>` divides this row's members by its shares;
- `uniq` makes this row's members differ from one another;
- `running` adds up this row's members and starts again on the next row.

A member can also draw from a pool declared above, as `product` does here. It can also read a
**column of its own row** declared above the pool. In this example each visit comes one to
three days after its own patient's admission:

```xml
<env count="3" seed="demo" local="en">
  <sequence name="Admitted"><gen type="date" from="2026-01-01" to="2026-03-31" format="DD.MM.YYYY"/></sequence>
  <pool name="Visits" per="row" count="1..2">
    <sequence name="at"><gen type="date" of="Admitted" plus="1..3d" format="YYYY-MM-DD"/></sequence>
  </pool>
</env>
<block>
  <line><data>${{Admitted}} -> ${{Visits.at}}</data></line>
</block>
```

`tdcv2 visits.tdc`

```
20.01.2026 -> 2026-01-22
27.03.2026 -> 2026-03-29
20.02.2026 -> 2026-02-21
```

A name inside the pool is either one of its fields or a column of the row, never both. A field
named like a row column is refused (`TDC320`).

> [!NOTE]
> **Shares in a small pool**
>
> `percent=` inside a per-row pool divides the two to four members of ONE row, not every line of
> the run. For "30% of all order lines carry a discount", put the share on the catalogue or on a
> column of the row.

## Reading the pool from the row

- **`<line each="Lines">`** and **`<group each="Lines">`** print one line per member of the
  current row. Inside, `${{Lines.qty}}` is that member's value. The positions `Lines._item`,
  `Lines._first` and `Lines._last` count the lines printed, and an `if=` is asked of each
  member.
- **`${{Lines.qty}}`** outside an `each` is the list of that field over the row's members,
  joined with a comma, as a [`repeat=`](../constructs/multiple-values.md#top) cell prints.
- **`${{Lines._length}}`** is how many members the row has.
- **List functions read it as a list.** `sum(Lines.total)`, `count(Lines.qty)`,
  `max(Lines.qty)` and `at(Lines.qty, 0)` get the members' values, without `split()`. A
  value that holds a comma, a street like `Main St, 5`, stays one element. The pool itself is
  not a list: `count(Lines)` is an error (`TDC215`), write `Lines._length`.

`_item_id` in an `each` over the pool is unique across the run. Each row gets a block as large
as the most members a row can have (3 for `count="1..3"`), so the keys rise with gaps where a
row has fewer.

A field that may be a list on at least one member, a `repeat=` inside the pool, is read inside
an `each` over the pool. Outside it, it would be a list of lists, and that is refused (`TDC321`).

## No member twice: `uniq` on a reference

`uniq="true"` on a `<sequence>` that holds a `<gen type="pool">`, as on `product` above, draws
the referenced records **without replacement**. Here no order holds one product twice. It works
the same in an ordinary pool:
four doctors in four different offices. A row that asks for more different records than the
referenced pool has stops the run with the pool, the row and both numbers. `uniq=` and
`filter=` are not combined on one reference (`TDC218`).

## In Parquet

`${{Lines.qty}}` as a named column is a **list** of the field's type, written from the members
themselves: `[5,7]`, and `[]` for a row with none.

## Rules

- `per=` takes `row` (`TDC317`). Without it a pool is built once for the run. A
  table shared by a group of rows is [`per="Day"` or `renew=`](per-group.md#top).
- `count=` is a number, a range or a column declared above, from 0 to 10,000 (`TDC318`).
- A per-row pool is not drawn from: there is no single member for a `<gen type="pool">` to
  take (`TDC319`). Read its fields, its `_length`, or print it with `each`.
- Each row's pool comes from a seed of its own, the run's seed with the pool's name and the
  row number. Adding a per-row pool moves no other column. A row can be built without the rows
  before it, so the streaming engine and `--jobs` produce the same bytes.
- A per-row pool lives for one row. What one row writes, the next does not see.

---

← Previous: [Linking pools together](./linking.md#top) · **[Contents](../README.md#top)** · Next: [A pool for a group of rows](./per-group.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/pools/per-row)**
