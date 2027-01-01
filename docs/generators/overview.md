<a name="top"></a>

**English** · [Русский](../ru/generators/overview.md#top) · [Español](../es/generators/overview.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/generators/overview)**

← Previous: [Three engines](../core-concepts/engines.md#top) · **[Contents](../README.md#top)** · Next: [Text](./text.md#top) →

---

# Generators

A `<gen>` produces the values of a [sequence](../core-concepts/sequences.md#top). Its
`type` attribute chooses which generator to use, and every other attribute is a
parameter of that generator:

```xml
<sequence name="Status">
    <gen type="text" value="new,active,closed"/>
</sequence>
```

`tdcv2 demo.tdc`

```
active
new
closed
active
closed
```

Example outputs on this page are illustrative — the exact values depend on the
seed and can shift between core versions. What stays fixed is the **shape** of the
result: the format, the counts, and the distribution.

## Where a generator can live

A `<gen>` lives **where data is declared**:

- inside a [`<sequence>`](../core-concepts/sequences.md#top) — simple, composed,
  compound, or conditional — where it fills `count` values (or as many as the filtered
  subset holds, if the sequence has a `parent`). "An array of `count` values" is the
  model to reason with; the default engine produces them one row at a time as the file
  streams, without ever holding the array;
- inside a [`<case>`](../reference/tags.md#top) of a [`<mix>`](../reference/tags.md#top) —
  one branch of a percentage split.

Several `<gen>`s can share one sequence body, and `name` decides what each becomes.
Leave a generator **unnamed** and its value is concatenated into the sequence's own
value, along with any `<data>` literal beside it — a
[composed sequence](../core-concepts/sequences.md#a-composed-sequence). Give it a
`name` and it is a field of its own, read as `${{Sequence.Field}}` — a
[compound sequence](../core-concepts/sequences.md#a-compound-sequence). The two mix
freely in one body.

It is **not** allowed directly in the output block. A `<gen>` placed as a child of
[`<line>`](../core-concepts/output-formatting.md#top) is error `TDC131`: the block only
formats text; it doesn't generate anything. To put a generated value in the output,
declare a named sequence and reference it with `${{Name}}` — see
[Output & formatting](../core-concepts/output-formatting.md#top).

## Common attributes

These are shared between generators; the rest depend on `type`.

| Attribute | Required | What it does                                                                                                                                                                               |
| :-------- | :------- | :----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `type`    | **yes**  | Which generator to use (see the table below)                                                                                                                                               |
| `name`    | no       | Makes this generator a **field** of its sequence, read as `${{Sequence.Field}}`. Without it the value joins the [sequence's own value](../core-concepts/sequences.md#a-composed-sequence) |
| `if`      | no       | Branch condition inside a [conditional sequence](../core-concepts/sequences.md#top) — the first true `<gen>` wins                                                                             |
| `comment` | no       | Free-form comment, ignored by the engine                                                                                                                                                   |

`type` and `comment` work everywhere. [`running`](running.md#top), [`stat`](stat.md#top) and
[`pool`](../pools/overview.md#top) take neither `name` nor `if`; [`formula`](formula.md#top) and a
[`date` with `of=`](date.md#an-interval-a-date-measured-from-another-date) take `if` but not
`name`. Each has a sequence of its own, so refer to that sequence instead.

## The generators

Each type has its own page, with every parameter and worked examples.

| `type`                                    | Produces                                                            |
| :---------------------------------------- | :------------------------------------------------------------------ |
| [`text`](text.md#top)                        | A value from a set — uniform, or by exact `percent`                 |
| [`number`](number.md#top)                    | An integer in a range, or a fixed-width digit string                |
| [`template`](template.md#top)                | Built-in realistic data and technical IDs                           |
| [`file`](file.md#top)                        | Values read from your own files and CSV columns                     |
| [`date`](date.md#top)                        | A date or date-time in a range and format                           |
| [`symbol`](symbol.md#top)                    | A string of characters from a set or named alphabet                 |
| [`regex`](regex.md#top)                      | A string matching a finite regular expression                       |
| [`advanced_regex`](advanced-regex.md#top)    | Regex plus weighted choice between alternatives                     |
| [`increment` / `decrement`](counters.md#top) | Rising and falling counters                                         |
| [`timeseries`](timeseries.md#top)            | A time series — trend + seasonality + noise                         |
| [`pattern`](pattern.md#top)                  | A distribution shaped like a drawn curve                            |
| [`http`](http.md#top)                        | Values answered by your own service, batch by batch                 |
| [`pool`](../pools/overview.md#top)           | One whole member of a `<pool>` — a record, not a value              |
| [`running`](running.md#top)                  | A total that carries down the column — a balance, a high-water mark |
| [`stat`](stat.md#top)                        | One number for the whole run — an average, a total, a largest        |
| [`formula`](formula.md#top)                  | Arithmetic over the other columns of the same row                   |

**Identifiers are templates.** UUIDs, IBANs, credit-card numbers, git SHAs, and national IDs
are [`template`](template.md#top) paths: global ones under the `common.` prefix (for example
`common.id.uuid`), country ones under their country (for example `usa.docs.ssn`). The
[`template`](template.md#top) page and the [identifier catalog](../reference/identifiers.md#top)
list the paths; the [pack catalogue](../data-packs/catalogue.md#top) shows which pack holds
what.

## Declared shares, or a draw from a source

Two kinds of generator sit side by side in that table, and they answer "how often does
each value appear?" differently. It is worth knowing which one you are holding.

**You declared the shares — you get them exactly.** TDC deals the shares in windows of
rows and shuffles the order inside each window. `percent="30,70"` is 3 and 7 in every
10 rows, not "about". Left unset, the shares are equal, and equal is exact too:

`10 values over 1000 rows`

```
text:  100 100 100 100 100 100 100 100 100 100
```

That covers [`text`](text.md#top) and [`<mix>`](../constructs/mix.md#top),
[`number`](number.md#top) **when its `percent` splits `length` groups** — `length="2,3"
percent="70,30"` over a thousand rows is 700 and 300 exactly — and a plain
[`file`](file.md#top) list, whose lines count as equal shares. A run that stops partway
through a window is a row or two away from the shares; see
[Determinism & proportions](../core-concepts/determinism.md#a-long-run-starts-with-the-short-one).

> [!CAUTION]
> **`missing=` on the same generator changes the counts**
>
> The shares are dealt first, and `missing=` then blanks cells without regard to which
> value they hold. So `percent="90,10" missing="0.5"` over a thousand rows
> gives exactly 500 blank, and about 450 and 50 of the two values: the RATIO of the surviving
> values stays near 90:10, and the absolute counts are not what `percent` alone would give.
>
> That is not a rounding slip, and no ordering fixes it — the two requests are inconsistent.
> Exactly 100 `fail` rows AND half the file blank would make `fail` 100 of the 500 surviving
> values, which is 20%, not the 10% asked for. If you need an exact number of a value in the
> finished file, keep `missing=` off that generator.

A [`number`](number.md#top) value is the other kind. `value="1..10"` draws, and over a
thousand rows the ten values come out `108 93 110 90 83 95 110 101 101 109` — the spread of
a draw, not a quota. A list in `number`, such as `value="10,20,35"`, is drawn from the same
way. When the counts matter, write the list in `text`.

**You pointed at a pool — you get a draw.** A [pool](../pools/overview.md#top) is a set you
reach into, once per row, independently. Over the same 1000 rows the counts land where
chance puts them:

`the same 10 values, read from a pool`

```
pool:   82  82  90  94 104 105 106 110 111 116
```

This is not a weaker version of the first. Nobody declared a proportion, so there is
none to honor — a pool behaves the way drawing from a hat behaves, which is what makes
it look like real usage rather than a rota.

**When a file needs proportions, it takes them from the data.** A CSV that knows how
often each item sells says so in a column, and
[`weight="sales"`](../guides/coherent-data.md#top) makes the rows follow it, dealt in
windows like `percent`. That is the honest place for the numbers: a catalog of 3,000
items has its frequencies in the file, not in your config. When the weights add up to a
large number, the window is that long too, but the shares hold inside it as well: each
count is within a row or two of its weight.

## Formatting a generated value

A handful of attributes work on almost any `type`. The value is generated as usual,
then reshaped on its way out. The generator itself is unaffected by which of these
you attach.

`formula`, `running`, `stat`, `pool`, and a `date` with `of=` refuse the attributes below
(`TDC015`). Format those where the value is printed: `${{Total|mask:x}}`. See the
[generator reference](../reference/generators.md#top) for the rule.

### `case=` / `mask=` — letter case and display masks

**Use it when** the raw value is correct but should _look_ a certain way: a column
that has to be all uppercase, or a plain number that should read like a formatted ID.

`case=` changes letter case; `mask=` splits and rearranges characters into a fixed
template. Both wrap the **whole** generator. The example below feeds the same four
US cities through three sequences — the raw value, then the same list with
`case="lower"` and `case="upper"`. `order="sequential"` keeps the cities in step so
the columns line up.

```xml
<sequence name="Raw"><gen type="text" value="New York,Chicago,Denver,Austin" order="sequential"/></sequence>
<sequence name="Low"><gen type="text" value="New York,Chicago,Denver,Austin" order="sequential" case="lower"/></sequence>
<sequence name="Up"><gen type="text" value="New York,Chicago,Denver,Austin" order="sequential" case="upper"/></sequence>
...
<data>${{Raw}}  ->  lower: ${{Low}}  |  upper: ${{Up}}</data>
```

`tdcv2 cities.tdc`

```
New York  ->  lower: new york  |  upper: NEW YORK
Chicago  ->  lower: chicago  |  upper: CHICAGO
Denver  ->  lower: denver  |  upper: DENVER
Austin  ->  lower: austin  |  upper: AUSTIN
```

`mask=` does the same for identifiers that should read as formatted: a bare
`37898432363` with `mask="xxx-xxx-xxx xx"` comes out as `378-984-323 63`. Every
mask slot (`x`, `w`, `*`), every case mode, and multi-step filter chains are covered
in full on **[Masks & case](../guides/masks-and-case.md#top)**.

### `order=` / `cycle=` — the order of values

**Use it when** values must come out in a fixed sequence rather than at random —
month names in calendar order, a lookup list walked top to bottom, or two columns
that have to stay aligned (as in the example above).

By default `order="random"`. Set `order="sequential"` and row _i_ takes the _i_-th
value in order, cycling back to the start when the list runs out. `cycle="false"`
turns that wrap-around into a clear error instead — useful when running out of
values should be a failure, not a silent repeat.

Both are read by the three generators that have an **order to walk**: `text` (its
comma-separated list), `file` (its lines or CSV column) and `date` (its `range=`, walked
in `step=` units). On any other type there is nothing to walk — a draw never runs out —
so the engine refuses them (TDC015) rather than accepting a request it cannot honor.

```xml
<sequence name="Rand"><gen type="text" value="Jan,Feb,Mar"/></sequence>
<sequence name="Seq"><gen type="text" value="Jan,Feb,Mar" order="sequential"/></sequence>
...
<data>random=${{Rand}}   sequential=${{Seq}}</data>
```

`tdcv2 order.tdc (7 rows)`

```
random=Feb   sequential=Jan
random=Feb   sequential=Feb
random=Mar   sequential=Mar
random=Jan   sequential=Jan
random=Feb   sequential=Feb
random=Mar   sequential=Mar
random=Jan   sequential=Jan
```

The same applies to files: `<gen type="file" src="cities.txt" order="sequential"/>`
walks the file line by line. Full details are on
**[Masks & case](../guides/masks-and-case.md#top)**.

#### Several values per row — `repeat="N"`

Add a fixed [`repeat`](../constructs/multiple-values.md#top) and the row takes **N values
off the walk** instead of one. The walk carries on across rows, so element _k_ of row _r_
is source value _r_×N+_k_:

```xml
<sequence name="Step"><gen type="text" value="created,paid,shipped,delivered" repeat="4" order="sequential"/></sequence>
```

`tdcv2 steps.tdc (3 rows)`

```
created,paid,shipped,delivered
created,paid,shipped,delivered
created,paid,shipped,delivered
```

Four steps over a list of four is the whole list on every row — which is how you write a
record's [whole lifecycle](../constructs/relational-tables.md#top) in one sequence. Over a
shorter list the rows differ: `value="a,b,c" repeat="2"` gives `a,b` then `c,a` then
`b,c`.

Carrying on rather than restarting is what makes `repeat="1"` mean exactly what
`order="sequential"` alone means — the same column, not a special case.

Two shapes are refused rather than guessed at. **A ranged `repeat="2..5"`** (`TDC254`): a
walk advances by a fixed number of values per row, and a row whose length comes from the
[length quota](../constructs/multiple-values.md#top) has no such number. **A walked `date`**
(`TDC254`): it carries an instant beside its text, and a row holding several dates has no
single one to give `of=` and `plus=`. `distinct="true"` is refused too (`TDC307`) — a
walked row draws nothing, so there is no draw to make without replacement.

### `missing=` / `anomaly=` — blanks and outliers

**Use it when** you need data that looks like the real world — where some fields are
empty and a few values sit far outside the normal range. `missing=` injects blank
cells (missing-completely-at-random gaps); `anomaly=` injects outliers so a
downstream pipeline or model has something abnormal to cope with. Both attach to the
generator like `case=` and are applied after the value is produced. Both are shares, and as
exact as `percent=`: `missing="0.3"` is 3 blank cells in every 10 rows.

Both change what the column looks like as a whole — some
cells empty, a few values far out of range — rather than how the underlying value is
drawn. They differ in what they can act on: `missing=` blanks a cell whatever was in it,
while `anomaly=` **multiplies**, so it only bites on values that read as numbers. A
numeric string from a `text` list is multiplied; a name beside it is passed through
unchanged, and a `text` list with no numbers at all is refused. Full rules on
**[Anomalies & missing values](../guides/anomalies.md#top)**.

---

← Previous: [Three engines](../core-concepts/engines.md#top) · **[Contents](../README.md#top)** · Next: [Text](./text.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/generators/overview)**
