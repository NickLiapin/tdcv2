<a name="top"></a>

**English** · [Русский](../ru/generators/text.md#top) · [Español](../es/generators/text.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/generators/text)**

← Previous: [Overview](./overview.md#top) · **[Contents](../README.md#top)** · Next: [Number](./number.md#top) →

---

# The `text` generator

**Use it when** you have a short, fixed list of options to pick from — gender,
status, category, payment type, tier. If you need exact shares of each (say, 60%
one, 40% the other), that's a single extra attribute.

Example outputs below are illustrative — the exact values a given `seed`
produces can shift between core versions, but the **counts** that `percent`
guarantees never do.

## At a glance

| Attribute | Required | What it does                                                             |
| :-------- | :------- | :----------------------------------------------------------------------- |
| `value`   | **yes**  | The options, comma-separated: `"a,b,c"`                                  |
| `percent` | no       | Exact share of each option; see [below](#exact-proportions-with-percent) |

On top of these, `text` accepts the cross-cutting generator attributes —
`case=` / `mask=` for [output formatting](../guides/masks-and-case.md#top) and
`order=` / `cycle=` for [value order](overview.md#top).

## `value` — a list of options

The core parameter. For `text`, `value` is a **comma-separated list** of the
options to draw from; the generator picks one at random for each row.

> [!CAUTION]
> **The comma is the separator, and there is no escape**
>
> Three consequences worth knowing before an option surprises you:
>
> - **Spaces around an option are trimmed.** `value=" x , y "` gives `x` and `y`, not
>   `" x "` and `" y "`. An option that must keep a leading or trailing space has to come
>   from a [file](file.md#top) instead.
> - **An option cannot contain a comma.** `value="Smith, Jr.,Brown"` is three options —
>   `Smith`, `Jr.` and `Brown` — not the two the author meant.
> - **A bare comma makes an EMPTY option.** `value="a,,b"` is three options, one of which
>   is the empty string, so about a third of the rows come out blank. To blank rows on
>   purpose use [`missing=`](../guides/missing-data.md#top), which says so.

```xml
<sequence name="Color">
    <gen type="text" value="red,green,blue"/>
</sequence>
```

`tdcv2 color.tdc (count=6)`

```
blue
green
red
red
green
red
```

With no `percent`, the options are shared out **evenly**, and evenly means exact counts,
not a die rolled for each row. TDC deals the values in **windows**: with three options,
every 30 rows hold each value exactly 10 times, in an order shuffled by the `seed`. The
same `seed` always reproduces the same sequence. Values may repeat freely from row to row
(`green` twice above); if you need every row to differ, see
[Unique values](../constructs/unique-values.md#top).

A row's value never depends on `count`. With the same `seed`, a 6-row run is exactly the
first six rows of a 6,000-row run, so a short trial shows you how the long run begins. A run
that stops partway through a window is a row or two away from an even split. See [Determinism](../core-concepts/determinism.md#top).

For strict list order instead of random picks, add
`order="sequential"` — see [Generators overview](overview.md#top).

> [!NOTE]
> **`value` reads differently per generator**
>
> `value` is every generator's main input, but its **meaning depends on `type`**.
> In `text` it's a list of whole words; in [`number`](number.md#top) it's a numeric
> range like `1..100`; in [`date`](date.md#top) it's a date range or a mode word
> like `today`; in [`regex`](regex.md#top) it's a pattern. Same attribute, different
> grammar — this page covers the `text` reading only.

## Exact proportions with `percent`

This is what sets `text` apart from a plain random picker. Add `percent` and the
values land in exactly those proportions: shares in whole tens are exact in every 10 rows,
any whole-number percents in every 100. The randomness is only in the _order_ of the
rows — which is why `percent` and `order="sequential"` exclude each other (`TDC271`): walking the list in order already fixes which value each row gets,
leaving no share to apportion.

```xml
<sequence name="Gender">
    <gen type="text" value="Male,Female" percent="60,40"/>
</sequence>
```

The rows come out shuffled:

`tdcv2 gender.tdc (first 6 rows)`

```
Male
Male
Male
Female
Female
Male
```

…but count them and the split is exact. Over `count="100"`:

`tdcv2 gender.tdc (count=100, tallied)`

```
Male     60
Female   40
```

Exactly 60 `Male` and 40 `Female` — not "about 60%", but 60. Every ten rows hold the same
split, so 50 rows give 30 and 20, 250 rows give 150 and 100, and 1,000,000 rows give
600,000 and 400,000. Only the order depends on the seed.

Shares that are multiples of five are exact in every 20 rows. Other whole-number percents,
such as `percent="37,63"`, are exact in every 100, and inside the hundred, after every ten
rows, they are about one row off, always less than three.

### Shares that don't divide evenly

Three equal shares are 33.33% each, and no block of 10 rows can hold that exactly. So
the window grows until every share fits as a whole number of rows. For three equal
shares the window is 30 rows, and each value takes exactly 10 of them:

```xml
<sequence name="Grade">
    <gen type="text" value="A,B,C" percent=",,"/>
</sequence>
```

`tdcv2 grade.tdc (count=30, tallied)`

```
A   10
B   10
C   10
```

100 rows do not divide by three, so there the same config gives 33 / 34 / 33: one of the
values gets the extra row, and the seed decides which. To choose it yourself, write the
shares as whole percentages: `percent="34,33,33"` gives exactly 34 / 33 / 33 under every
seed.

> [!NOTE]
> **How long a window is**
>
> Reduce the shares to the smallest whole numbers with the same ratio, and add them up:
> `60,40` becomes `3,2` (sum 5), three equal shares become `1,1,1` (sum 3). If the sum is
> 100 or less, the window is the smallest multiple of 10 that the sum divides: 10 rows for
> `60,40`, 30 for three equal shares. If the sum is more than 100, the window is the sum
> itself: `percent="46,"` over five values means `46` and four shares of `13.5`, and the
> window is 200 rows.

Explicit shares are taken just as literally:

```xml
<sequence name="Tier">
    <gen type="text" value="gold,silver,bronze" percent="50,30,20"/>
</sequence>
```

`tdcv2 tier.tdc (count=100, tallied)`

```
gold     50
silver   30
bronze   20
```

### Small counts

A short file holds the shares as well as a long one: 20 rows with `percent="50,30,20"` are
exactly 10, 6 and 4. A run shorter than ten rows can come out lopsided, because it is a
part of one ten. With `percent="50,50"` and `count="3"`, the three rows are the first three
of a shuffled ten that holds 5 of each value:

`tdcv2 coin.tdc (value=Heads,Tails percent=50,50 count=3)`

```
Heads
Heads
Tails
```

Here the split is `2 + 1`. Under other seeds it is `1 + 2`, and in about one run in six
all three rows carry the same value.

This matters most when a share is **small**. `percent="10"` over 5 rows asks for half a
row, and the rare value appears in only half of the runs. A rare option can vanish from a
short run entirely while the config looks correct. Multiply the share by the number of rows before
you trust it, and see
[A share smaller than one record](../constructs/mix.md#a-share-smaller-than-one-record)
for the worked example.

### Partial percent lists

You don't have to fill in every position. The rule is:

- **A number fixes that value's share.**
- **Every empty position takes an equal cut of whatever is left of 100** — and
  "empty" means both a bare comma inside the list _and_ any position past the end of
  a list that is shorter than the value list.

The `Values` column below gives the length of the value list the shares are applied to,
since the same `percent` expands differently depending on how many values there are:

| `percent` | Values | Expands to                   | Why                                                      |
| :-------- | :----- | :--------------------------- | :------------------------------------------------------- |
| `60`      | 2      | `60,40`                      | value 1 = 60; value 2 takes the rest                     |
| `,58`     | 2      | `42,58`                      | value 2 = 58; value 1 takes the rest                     |
| `,10,10`  | 4      | `40,40,10,10`                | values 3–4 = 10; values 1–2 split the remaining 80       |
| `46,`     | 5      | `46,13.5,13.5,13.5,13.5`     | value 1 = 46; values 2–5 split the remaining 54 (÷4)     |
| `,,25,,`  | 5      | `18.75,18.75,25,18.75,18.75` | value 3 = 25; the other four split the remaining 75 (÷4) |

Take `46,` on a five-value list: only the first share is set, so the other four
values divide the leftover `100 − 46 = 54` evenly — `13.5` each. The lone trailing
comma just signals "and the rest are open".

So the exact-60/40 example above can be written even shorter — the second share is
just "the rest":

```xml
<gen type="text" value="Male,Female" percent="60"/>
```

If every position is filled, the numbers must sum to 100. If any position is empty, the
filled numbers must sum to **at most** 100.

## Proportions inside a subset

When the sequence has a [`parent`](../core-concepts/sequences.md#top), the percentages
are counted among the rows of the **filtered subset**, not the whole run, and they are as
exact there as in a whole file: `70,30` in every 10 rows of the subset. That's the key to hierarchical dependencies — a
"70% Private / 30% Captain" split that applies only to the men, for example. See
**[Hierarchical dependencies](../guides/hierarchical-dependencies.md#top)**.

## `percent` beyond `text`

The same grammar and the same windows drive the branch shares of a `<mix>`
block. There the list is matched against the number of nested `<case>` branches, and
leaving `percent` off spreads the cases evenly. Learn `percent` here and you know it
everywhere it appears.

A `number` takes `percent` too, over its list of [lengths](number.md#top). Every other generator has
no list to share out, and `percent` on one is refused (`TDC015`). To choose between generators
by share, put each in a `<case>` of a [`<mix>`](../constructs/mix.md#top).

## Formatting

`text` accepts `case=` / `mask=` and `order=` to transform its output — for example uppercasing the picked word, or forcing sequential order. See
**[Masks & case](../guides/masks-and-case.md#top)**.

## Next

- **[Number](number.md#top)** — integers, ranges, and fixed-width digit strings.
- **[File](file.md#top)** — the same "pick from a list" idea, but the list lives in a file or CSV column.

---

← Previous: [Overview](./overview.md#top) · **[Contents](../README.md#top)** · Next: [Number](./number.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/generators/text)**
