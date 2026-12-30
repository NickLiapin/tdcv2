<a name="top"></a>

**English** · [Русский](../ru/generators/file.md#top) · [Español](../es/generators/file.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/generators/file)**

← Previous: [Template](./template.md#top) · **[Contents](../README.md#top)** · Next: [Date](./date.md#top) →

---

# The `file` generator

**Use it when** the values already live in a file — a list of cities, an export, a
CSV — and you don't want to paste them into the config. The [`src`](../reference/attributes.md#top)
attribute tells the generator where to read them from, and one more attribute,
[`column`](../reference/attributes.md#top), decides whether that file is a plain list or
a table.

Example outputs below are illustrative — the exact values are random and can differ
by core version; only the shape and the counts are the point.

![](../img/concepts/csv-row-link.svg)

*One CSV read twice, six rows each time.*

- **A** — the source file: four lines, three columns
- **B** — without row= every field picks its own line, so the record gets assembled from pieces that never belonged together (the gray cells)
- **C** — with row= all three fields read the same line, so every record is a real line of the file

## At a glance

| Attribute                                  | Required | What it does                                                        |
| :----------------------------------------- | :------- | :------------------------------------------------------------------ |
| [`src`](../reference/attributes.md#top)       | yes      | Where the file is — relative, `@data`, or absolute path             |
| [`column`](../reference/attributes.md#top)    | no       | Read one CSV column, by name or 1-based number (switches to CSV)    |
| [`delimiter`](../reference/attributes.md#top) | no       | Cell separator for CSV mode — comma by default                      |
| [`header`](../reference/attributes.md#top)    | no       | Skip the first line when a column is chosen **by number**           |
| [`row`](../reference/attributes.md#top)       | no       | Link several fields to the **same** CSV line (keeps a record whole) |

## `src` — where the file is

`src` is **required**. It can be a plain path or a resolver source:

| `src`                              | Resolves to                                      |
| :--------------------------------- | :----------------------------------------------- |
| `src="names.txt"`                  | Next to the `.tdc` config file                   |
| `src="@data/names.txt"`            | Searched in the folders passed via `--data-path` |
| `src="/absolute/path/names.txt"`   | An absolute path                                 |
| `src="file:///absolute/path/names.txt"` | The same file, written as a URL           |

The file is read as UTF-8. One saved in another encoding stops the run with its name, where
its letters would have come out as `�`. If the path can't be resolved, rendering stops with an
error instead of silently producing nothing.

## Two modes — list or CSV

The same `src` reads a file in one of two modes, and the mode is decided not by `src`
but by whether [`column`](../reference/attributes.md#top) is present:

- **without `column`** — the file is a plain list: each non-empty line is one value
- **with `column`** — the file is a CSV, and values come from the named column

### List mode — one line, one value

**Problem.** You need a pool of cities, but hard-coding a long list into `value="…"`
is awkward to edit and impossible to reuse.

**Tool.** Put one value per line in a file — `data/cities.txt`:

```text
Chicago
Austin
Denver
Boston
Seattle
```

```xml
<sequence name="City">
  <gen type="file" src="@data/cities.txt"/>
</sequence>
...
<data>${{City}}</data>
```

Pass the data folder at run time with `--data-path`:

```bash
tdcv2 example.tdc --data-path ./data
```

**Result.** Every line gets an equal share: five lines come out twice each in every
10 rows, in shuffled order. So even among five rows a line can repeat (`Austin` came up
twice):

`tdcv2 example.tdc --data-path ./data --seed s`

```
Boston
Chicago
Austin
Seattle
Austin
```

Empty lines are skipped in list mode. A blank CELL in column mode is a different thing and is refused: skipping it would take the whole row out of the pool, so the file's own proportions would stop being the run's. Fill it in, remove the row, or point `column=` at a column that is complete. For strict file order instead of random
picks, add `order="sequential"` — it emits the lines in exactly the order they
appear in the file (see [`order=` / `cycle=`](overview.md#top)).

> [!WARNING]
> **Past the end of the file, it starts again**
>
> `order="sequential"` walks the file and then **wraps back to the first line**, so a
> `count` larger than the file repeats rows — silently, with no warning. For a list of
> weekday names that is the point; for a file of real records it means duplicates in
> your output that nothing draws attention to.
>
> Add `cycle="false"` when running out of lines should stop the run rather than repeat
> it. The message names the row that ran out. With `-o` no file is written; on standard output
> the rows before it are already printed, and the exit code is 1.

### CSV mode — a value from a column

**Problem.** The file isn't a single column but a table, and you want just one
field — say only the email addresses. Let `data/users.csv` be:

```text
first_name,last_name,email,city
John,Smith,john.smith@example.com,Austin
Mary,Johnson,mary.johnson@example.com,Denver
James,Williams,james.williams@example.com,Boston
Emma,Brown,emma.brown@example.com,Seattle
```

**Tool.** The same `src`, plus [`column`](../reference/attributes.md#top) — its mere
presence switches the generator into CSV mode:

```xml
<sequence name="Email">
  <gen type="file" src="@data/users.csv" column="email"/>
</sequence>
...
<data>${{Email}}</data>
```

**Result.** The first line is treated as the header and never appears in the
output; values come only from the `email` column:

`tdcv2 example.tdc --data-path ./data`

```
emma.brown@example.com
james.williams@example.com
mary.johnson@example.com
mary.johnson@example.com
emma.brown@example.com
```

## `column` — by name or number

The presence of `column` is what turns the file from a line-per-value list into a
CSV. Without it, the generator would take the whole line
(`John,Smith,john.smith@example.com,Austin`) as a single value. You can address the
column in two ways.

### By name

Use a name from the header line. The header row is dropped automatically, and
values start from the second line:

```xml
<gen type="file" src="@data/users.csv" column="email"/>
```

`tdcv2 example.tdc --data-path ./data`

```
emma.brown@example.com
emma.brown@example.com
john.smith@example.com
james.williams@example.com
john.smith@example.com
```

### By number (1-based)

Give a 1-based index instead of a name. `column="2"` is the **second** column
(`last_name`) — numbering starts at one, so the first column is `column="1"`, never
`column="0"`. When you address by number, TDC has no header names to recognize, so
add [`header="true"`](../reference/attributes.md#top) to skip the header line (`"1"` and
`"0"` are accepted for it too):

```xml
<gen type="file" src="@data/users.csv" column="2" header="true"/>
```

`tdcv2 example.tdc --data-path ./data`

```
Brown
Brown
Smith
Williams
Smith
```

The same file with `column="3"` reads the third column, `email` — identical data to
`column="email"`, just addressed by position. It needs `header="true"` for the same
reason `column="2"` did: when a column is addressed by number, TDC has no header to
recognize, and without it the word `email` itself gets drawn as a value.

```xml
<gen type="file" src="@data/users.csv" column="3" header="true"/>
```

`tdcv2 example.tdc (column="3" header="true")`

```
emma.brown@example.com
emma.brown@example.com
john.smith@example.com
james.williams@example.com
john.smith@example.com
```

### Edge cases

- `column="0"` is **not** a valid index (numbering starts at 1) — it's read as the
  literal name `0`, which isn't in the header, so you get
  `error[TDC062]: file generator: CSV column "0" was not found in the header row`.
- A number past the last column (`column="9"` on a four-column file) fails with
  `error[TDC062]: file generator: CSV column "9" is past the last column — the file has 4`.
- If the file's separator isn't a comma, set [`delimiter`](../reference/attributes.md#top).
  Without it the whole line lands in one cell. A column name, or any number above 1, then
  fails with `TDC062`; `column="1"` does **not** fail, it returns whole lines.

## `delimiter` — how cells are separated

**Problem.** Not every table is comma-separated. Exports from spreadsheets often use
a semicolon or a tab. Tell TDC nothing and it splits on commas, finds none, and treats the
whole line as a single field.

`delimiter` takes either a single character (`delimiter=";"`) or one of these
name aliases:

| Value       | Separator                     |
| :---------- | :---------------------------- |
| `comma`     | comma `,` (the default)       |
| `semicolon` | semicolon `;`                 |
| `pipe`      | vertical bar                  |
| `tab`       | tab character (TSV files)     |
| `\t`        | tab character (same as `tab`) |

For a TSV file (tab-separated columns), `delimiter="tab"` and `delimiter="\t"` are
equivalent — both read the tab as the separator.

### Semicolon — the common case

Take the same users, but semicolon-separated — `data/users_semicolon.csv`:

```text
first_name;last_name;email;city
John;Smith;john.smith@example.com;Austin
Mary;Johnson;mary.johnson@example.com;Denver
James;Williams;james.williams@example.com;Boston
Emma;Brown;emma.brown@example.com;Seattle
```

**Without `delimiter`** (comma is assumed) the whole line is one cell, so the
`email` column can't be found:

```xml
<gen type="file" src="@data/users_semicolon.csv" column="email"/>
```

`tdcv2 example.tdc --data-path ./data`

```
error[TDC062]: file generator: CSV column "email" was not found in the header row
note: For CSV files, use a header name like column="email" or a 1-based index like column="2".
```

**With `delimiter="semicolon"`** (or `delimiter=";"`) the cells split correctly:

```xml
<gen type="file" src="@data/users_semicolon.csv" column="email" delimiter="semicolon"/>
```

`tdcv2 example.tdc --data-path ./data`

```
emma.brown@example.com
emma.brown@example.com
john.smith@example.com
james.williams@example.com
```

### Pipe

A file whose columns are separated by `|` reads with `delimiter="pipe"`:

```xml
<gen type="file" src="@data/users_pipe.csv" column="email" delimiter="pipe"/>
```

`tdcv2 example.tdc --data-path ./data`

```
emma.brown@example.com
emma.brown@example.com
john.smith@example.com
```

### Tab (TSV)

A tab-separated file reads with `delimiter="tab"` (or `delimiter="\t"`):

```xml
<gen type="file" src="@data/users.tsv" column="email" delimiter="tab"/>
```

`tdcv2 example.tdc --data-path ./data`

```
emma.brown@example.com
emma.brown@example.com
john.smith@example.com
```

## `header` — skip the header row for a numeric column

**Problem.** In a CSV the first line is usually a header (`first_name,last_name,…`).
When you pick a column **by name**, TDC knows the first line is the header and drops
it. But when you pick **by number**, there are no column names to recognize — TDC
can't tell a header from data, so by default it keeps everything, including the
header line, and junk like `first_name` leaks into the output.

`header` is `true` or `false` (default `false`). It affects a **numeric** `column` and a
plain list.

**Without `header`** — the header cell `first_name` is treated as an ordinary value
and shows up in the output:

```xml
<gen type="file" src="@data/users.csv" column="1"/>
```

`tdcv2 example.tdc --data-path ./data`

```
Emma
Emma
John
Mary
first_name
```

**With `header="true"`** — the first line is dropped, leaving only real values:

```xml
<gen type="file" src="@data/users.csv" column="1" header="true"/>
```

`tdcv2 example.tdc --data-path ./data`

```
Emma
Emma
John
James
John
```

### When `header` isn't needed

For a column chosen **by name** (`column="email"`), you never need `header="true"`:
a named column is always looked up in the first line, and data is read from the
second line on. `header` matters for a numeric `column`, and for a plain list with no
`column` at all: there `header="true"` drops the first line of the list.

## `row` — keep a record together

**Problem.** Several fields need to come from the **same** CSV line. Without `row`,
each `file` generator picks independently, so a record falls apart — the first name
from one line, the last name from another, the city from a third.

`row` takes any non-empty key, e.g. `row="user"`. Every `type="file"` generator that
shares the same `row` — with the same `src`, `delimiter`, and header mode — reads the
**same line** for each record. One line is chosen per record, and different `column`
values read different cells from it. A key over two different files is refused by `check`:
a link is one line of ONE file, so there is no line that belongs to both.

**Without `row`** — three independent generators, so the records don't line up
(Emma with Johnson's last name, John in the wrong city):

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
Emma Johnson — Boston
John Brown — Seattle
Mary Johnson — Boston
Mary Williams — Austin
Emma Brown — Denver
```

**With `row="user"`** — all three fields come from one line, so every record is
coherent:

```xml
<sequence name="User">
  <gen name="First" type="file" src="@data/users.csv" column="first_name" row="user"/>
  <gen name="Last"  type="file" src="@data/users.csv" column="last_name"  row="user"/>
  <gen name="City"  type="file" src="@data/users.csv" column="city"       row="user"/>
</sequence>
```

`tdcv2 example.tdc --data-path ./data --seed s`

```
Emma Brown — Seattle
Mary Johnson — Denver
John Smith — Austin
John Smith — Austin
James Williams — Boston
```

Now `first_name`, `last_name`, and `city` always come from one CSV line — the fields
can't drift apart. This works on **any** engine (the default is streaming, so memory
doesn't grow with the number of rows).

Every line of the file gets an **equal share**, as in a plain list: the four lines of
`users.csv` come up 5 times each in every 20 rows, in shuffled order. When all the
linked fields stand under the same `parent=` or in the same branch, the shares are
counted over the rows of that group.

### Weighted rows — `row` + `weight`

By default every line comes up equally often. Add
[`weight="column"`](../reference/attributes.md#top) to one field in the group and the
row is drawn by a **weighted quota** from that column (exact, like `percent`), while
the other fields still read from the same chosen line. That way an item shows up at
its real sales frequency, and its price and category come from its own row —
`data/catalog.csv`:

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

The quota is exact over a window of rows that the weights decide. Reduced to their
smallest whole numbers, `500,1200,80` become `25,60,4`, which add up to 89, so the window
is 890 rows: every 890 rows hold exactly 250 `Pen`, 600 `Coffee` and 40 `Backpack`.
Real-world counts usually make the window far longer than the run, but the shares hold
inside it too: the number of times a line comes up is within a row or two of its weight.

**Engine note.** Without `weight`, a linked group runs on any engine. **With
`weight`**, the config always runs on the in-memory engine: a streaming engine can't
weight the row choice without first knowing the file's totals. If you force
`--engine 2`, TDC says so plainly rather than silently emitting incoherent columns.
The cost is that memory then grows with `count` — see [Which engine runs your
config](../guides/large-outputs.md#which-engine-runs-your-config). Linked groups
themselves are covered in **[Coherent & relational
data](../guides/coherent-data.md#top)**.

### Limitations (v1)

- `row` works only inside a `<sequence>`. The output block has no generators at all,
  so the question doesn't arise there.
- `row` requires [`column`](../reference/attributes.md#top) — it's a CSV feature, and a
  plain text list has nothing to link.
- One `row` key links columns of **one** file. The same key over two files is refused with
  [`TDC298`](../reference/errors.md#top). The two `src` values are compared as written, so
  `data/users.csv` and `@data/users.csv` count as two files.
- Give every column on a link the same `delimiter` and the same `header`. A column given
  by name always skips the header line; one given by number skips it only with
  `header="true"`. Members that disagree are refused with `TDC298` too: they would take their
  cells from different lines.
- `row` cannot be combined with [`repeat`](../reference/attributes.md#top)
  ([`TDC328`](../reference/errors.md#top)). A link gives each row one line of the file,
  and a cell holding several values has no single line to share. Drop `repeat=` to keep
  the record together, or drop `row=` to repeat the column on its own.
- **The line belongs to the output row.** A field on a link reads the line chosen for
  its row even when it sits under [`parent=`](../core-concepts/sequences.md#top) or inside
  a `<mix>` case. Fields that share one link always land on the same line of the same
  row, whether or not some of them are filtered.

## `read="quantile"` — a measured sample as a distribution

Everything above treats the file as a **bag of values**: pick one, put it in the
cell. That is exactly right when the values are countable — a city, a status, a
number of orders — and `weight=` even honours their shares to the row.

It is wrong for a **measurement**. A file of a thousand real transaction amounts,
read as a bag, gives a thousand distinct amounts no matter how many rows you ask
for. A million rows still hold a thousand values with nothing between them — a
comb. Real money is not shaped like a comb, and a model trained on the output
learns a structure the real data never had.

`read="quantile"` reads the same file the other way: sorted once, and treated as
a ruler. A row lands anywhere on it, and when it falls between two observations it
takes the value between them.

```text title="amounts.txt"
23.10
25.40
25.40
31.00
40.75
```

```xml
<sequence name="Amount"><gen type="file" src="amounts.txt" read="quantile"/></sequence>
```

Measured on a 951-value sample of transaction amounts, 100,000 rows:

| | source | `read="quantile"` | ordinary pick |
| :-- | --: | --: | --: |
| 10th percentile | 25.25 | 25.13 | 25.12 |
| median | 53.30 | 52.98 | 53.64 |
| 99th percentile | 227.66 | 227.39 | 231.52 |
| **distinct values** | **951** | **15,083** | **951** |

Three things follow from reading a file this way, and each of them is the reason
to prefer it for a measured quantity:

- **The resolution follows the mass, not the range.** A tail six orders of
  magnitude long costs no more points than a narrow hump, because the file's own
  density decides where the detail is.
- **A repeated value stays an atom.** `25.40` twice in the sample above is a flat
  shelf on the ruler. The shelf runs from the first of the equal values to the last, so
  `k` equal values out of `n` keep about `(k − 1) / n` of the rows: here one row in five
  is exactly `25.40`, and everything around it stays continuous. Discrete and continuous
  live in one file.
- **Nothing beyond the sample is invented.** The generated range is exactly the
  observed one — a sample cannot support a claim about values it never saw.

**The precision is decided by your file, not by a guess.** Interpolating between
31 and 40 gives 35.4, which is right for money and wrong for a count of orders. So
the answer is written with as many decimal places as the source used: a
whole-number sample gives whole numbers, a sample written to the cent gives cents, and
`1.5e-3` counts as `0.0015`, four places.
[`decimals`](../reference/attributes.md#top) overrides it when you want something else.

> [!NOTE]
> **What the quantile read does not promise**
>
>
> It reproduces the **shape**, not the share of any individual value. Interpolation
> takes mass from the observed points and gives it to the values in between — that
> is the whole cure for the comb, and it cannot be had without the trade.
>
> What decides it is the DISTANCE to the next observation, not how often a value
> repeats. Measured over 100,000 rows with `sample="exact"`, on a file of eight whole
> numbers, every one of them appearing exactly once — four standing one apart and four far
> away:
>
> ```
> 10 → 12.5%    11 → 12.5%    12 → 12.5%    13 → 6.5%
> 40 → 0.4%     80 → 0.2%    160 → 0.1%    320 → 6.3%
> ```
>
> Each owes 12.5%. `10`, `11` and `12` keep all of it. `13` keeps half, because one side is
> dense and the other is a gap. `40`, `80` and `160` dissolve into the values between them.
> `320` keeps half because the ruler ends there: nothing lies beyond the largest value, so
> half of its share has nowhere to spread. A big atom survives for the same reason — forty
> zeros in a sample of a hundred come back as between 39.5% and 40% of the rows, depending
> on how far the next value is.
>
> So the check to run on your own file needs no generation at all:
>
> - **No gaps at the file's own step** — whole numbers in a row, amounts to the cent
>   in a row — and every value keeps its share. Measured on the integers 0…20 with
>   `sample="exact"`: every one of the 21 stays within 0.05 percentage points of its share
>   over 100,000 rows.
> - **Gaps** — the shape is reproduced and an individual value's share spreads into
>   the gap, the wider the gap the more.
>
> And if the exact share of each listed value is the requirement, that is
> [`weight=`](#weighted-rows--row--weight) and its exact quota. The quantile read is
> for the case where the sample stands for something continuous.
>

### `sample="exact"` — reproduce the sample, without sampling noise

By default each row throws its own dice, so the shares wobble by the ordinary
amount any sample does. Add `sample="exact"` and the ruler is cut into a hundred bands
of equal probability. Every 100 rows take each band exactly once, in shuffled order,
and each row lands at a random point inside its band. So every full hundred rows
covers the distribution once over, and a row's value does not depend on `count`.

```xml
<sequence name="Amount">
  <gen type="file" src="amounts.txt" read="quantile" sample="exact"/>
</sequence>
```

Measured on a sample of 951 amounts, 100,000 rows: how far the share of rows below
each of the 99 percentiles strays from the percentile itself, at worst:

| | worst error |
| :-- | --: |
| drawn (default) | 0.21 percentage points |
| `sample="exact"` | **0.00** |

The figures are for values kept at full precision. Written to the cent, as the sample is,
values round across the percentiles, and `sample="exact"` strays by about 0.05 points:
that is rounding, not sampling. At full precision the `0.00` holds at every multiple of
100 rows. A run that stops partway through a
hundred covers the bands it reached, so its shares are close rather than exact.

The column does **not** come out sorted — the bands are dealt in a seeded, shuffled
order — and the run stays reproducible, streamable and parallel: all three engines
produce the same bytes, and `--jobs 7` equals `--jobs 1`.

`sample="exact"` cannot be combined with [`repeat`](../reference/attributes.md#top)
([`TDC328`](../reference/errors.md#top)): each row is dealt one band, and a row holding
several values has no band of its own for each. Drop `sample="exact"` to draw every
value from the distribution, or drop `repeat=`.

### Which reading to use

| your column | file | what to write |
| :-- | :-- | :-- |
| countable (city, status, number of orders) | `value,count` | [`weight="count"`](#weighted-rows--row--weight) — an exact quota |
| measured (money, weight, duration) | the raw sample, one per line | `read="quantile"`, plus `sample="exact"` to remove the noise |

`read="quantile"` cannot be combined with `weight=`, `row=` or
`order="sequential"` — each of those is a different way of reading the same file,
and asking for two at once is [`TDC297`](../reference/errors.md#top).

## See also

- [`src`](../reference/attributes.md#top), [`column`](../reference/attributes.md#top),
  [`delimiter`](../reference/attributes.md#top), [`header`](../reference/attributes.md#top),
  [`row`](../reference/attributes.md#top), and [`weight`](../reference/attributes.md#top) in
  the attribute reference.
- **[Files & CSV](../guides/files-and-csv.md#top)** — the end-to-end guide to loading
  external data.
- **[Coherent & relational data](../guides/coherent-data.md#top)** — linking whole
  records together and weighted rows.

---

← Previous: [Template](./template.md#top) · **[Contents](../README.md#top)** · Next: [Date](./date.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/generators/file)**
