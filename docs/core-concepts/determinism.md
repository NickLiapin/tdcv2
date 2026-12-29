<a name="top"></a>

**English** · [Русский](../ru/core-concepts/determinism.md#top) · [Español](../es/core-concepts/determinism.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/core-concepts/determinism)**

← Previous: [Output & formatting](./output-formatting.md#top) · **[Contents](../README.md#top)** · Next: [Three engines](./engines.md#top) →

---

# Determinism & proportions

Two properties make TDC's data trustworthy: the same **seed** reproduces the same data
byte for byte, and every share you declare comes out **exact** — 60% is 60 rows in every
100. The promise is precise about what has to match — the same config, the same seed, the
same core version and the same output mode. Any of those four changing is license for the bytes to change;
the language you run it from is not, which is why five implementations agree. A config
that asks for today's date adds a fifth condition —
[the clock](#the-clock-is-the-fifth-input). This page
covers
three attributes together — `seed`, `count`, and `percent` — because they interact:
`count` decides how many records you get, `seed` decides _which_ records, and `percent`
pins their proportions.

> [!NOTE]
> The example outputs below are illustrative — the exact names and numbers can differ by
> core version, but the _properties_ they show (reproducibility, prefixes, exact counts)
> always hold.

![](../img/guides/determinism.svg)

*Three runs of the same config, 60 rows each.*

- **A** — the first run, on one seed
- **B** — a second run on the same seed — identical value for value
- **C** — a different seed: the same shape of data, but none of the same numbers

## `seed` — reproducible randomness

Test data should look random but stay **reproducible**: run the same config tomorrow and
you get the same records. Without that, a bug report and a snapshot test have nothing to
stand on. Plain "random" can't give it to you — every run is a fresh set. `seed` can:
the same seed and the same config always produce exactly the same output.

> [!NOTE]
> **The same output, whichever engine runs**
>
> TDC has three engines and picks one from your config — the fast streaming one by
> default, the exact on-disk one for uniqueness, the small in-RAM one under `mode="memory"`
> and for the shapes that need a whole column at once. The object API is not one of those
> shapes: `toArray`, `iterate` and `getAt` run on whichever engine the router picked, the
> same as text output. A row's value is derived from `(seed, column name, row number)`, so it
> does not depend on which engine computed it, on what the columns beside it drew, or on how
> many threads wrote the file.
>
> **The exception is a combination kept unique**: a [`<uniq>`](../constructs/unique-values.md#top)
> group, or `uniq="true"` on a compound sequence. The in-memory engine and the exact one
> arrange such rows differently. TDC always picks the same engine for the same config, so you
> see the difference only when you name an engine yourself, with `engine=`, `--engine` or
> `mode="memory"`. See [Large outputs](../guides/large-outputs.md#top) for how the engine gets
> chosen.

`seed` is set on [`<env>`](configuration.md#top). Its value is any string — a hash, a word,
a number written as text — and internally the cyrb128 algorithm normalizes it to a
128-bit key. The CLI flag `--seed` and the API `{ seed }` option both override the
attribute.

```xml
<env count="4" seed="demo" local="en">
  <sequence name="Name"><gen type="template" value="person.male.firstName"/></sequence>
  <sequence name="Code"><gen type="number" value="1000..9999"/></sequence>
</env>
```

Both the name (from [`template`](../generators/template.md#top)) and the code (from
[`number`](../generators/number.md#top)) look random. Run the config **twice in a row** and
the output is identical, byte for byte:

`tdcv2 demo.tdc  —  two consecutive runs`

```
run 1                  run 2
Austin #2004           Austin #2004
Eduardo #2900          Eduardo #2900
William #2771          William #2771
Melvin #5951           Melvin #5951
```

Nothing drifts. Same seed, same config, same result — that's determinism.

### Change the seed → a different, equally stable set

Swap the seed for another word and you get a _different_ set that's just as
reproducible. Same config, only now `seed="alpha"`:

`tdcv2 demo.tdc  (seed=alpha)`

```
Daniel #1695
Benjamin #8152
Tanner #8337
Jacob #3363
```

That's how you keep several independent but reproducible datasets side by side:
`seed="demo"` for one test, `seed="alpha"` for another, each one stable across runs.

### Remove the seed → fresh every time

With no `seed` at all, TDC picks a random one per run and the output is new every time.
Do that when you want fresh sample data and don't care about reproducing a specific
output — but know that you're giving up the ability to point at a particular result
later.

> [!NOTE]
> **Cross-language guarantee**
>
> The PRNG (cyrb128 + sfc32) was chosen so that the same `seed` and config give identical
> results in every implementation. That portability is one of
> TDC's core promises.

### The clock is the fifth input

`value="today"`, `value="now"`, `person.b_day`, and a `date` generator given no bounds
read the clock while the run is happening. The seed pins which rows you get; it does not
pin what "today" is. A config that uses any of them reproduces within the day and drifts
after it:

`tdcv2 people.tdc  —  the same seed, a year apart`

```
--now 2026-04-23      --now 2027-04-23
Austin 1959-02-24     Austin 1960-02-24
Eduardo 2008-09-22    Eduardo 2009-09-22
William 1960-04-09    William 1961-04-09
```

The names are identical — a name comes from the seed alone. The birthdays moved, because
the age window is measured back from today.

Write the clock down and the drift stops:

```bash
tdcv2 people.tdc --seed demo --now 2026-04-23
```

Two runs with the same `--now` are identical byte for byte; two runs with a different
`--now` are not. The library API takes the same instant as milliseconds since the epoch —
`now` in TypeScript's `TdcOptions`, `now=` on Python's `TDC`, `Options.now(long)` in
Java, `Options.NowMillis` in C#, `Options.now_millis` in Rust. The accepted syntax and
the rest of the flag are on [`--now`](../reference/cli.md#--now--pin-the-clock).

## `count` — how many records

`count` is how many times the block is rendered. It's set on
[`<env>`](configuration.md#top), defaults to **10**, and is overridden by the CLI flag
`--count` or the API `{ count }` option. The value is a whole number, 0 or more, written as
a string. `count="0"` prints no records, only the `<before>` and `<after>` text. There is no row
for them to read, so a column in them is blank, `_count` and `_total` are `0`, and `_first` and
`_last` are `false`.

```xml
<env count="1000" seed="demo" local="en">
  ...
</env>
```

```bash
# Override from the CLI:
tdcv2 config.tdc --count 50
```

The important property: **a short run is the beginning of a long one.** Every generator
computes a row's value from its **row number** and the seed, never from the total. So the
first three rows of `count="3"` are exactly the first three rows of `count="6"`:

`tdcv2 demo.tdc --count 3   vs   --count 6`

```
count=3        count=6
Austin         Austin
Eduardo        Eduardo
William        William
               Melvin
               Albert
               Christopher
```

`count` doesn't _shift_ the data; it just continues the same series. So you can debug
on `count="3"` knowing those first records will be identical at `count="1000"`.

### A long run starts with the short one

With the same seed, a run of 1,000 rows is exactly the first 1,000 rows of a run of a
million. If you debug a config on 10 rows, the big run opens with the same 10 rows.

**How the shares stay exact.** TDC deals values in windows. A window is a run of
consecutive rows that holds the shares exactly, in a shuffled order.

- For shares in whole tens the window is 10 rows: with `percent="60,40"`, every 10 rows
  hold exactly 6 and 4.
- For shares that are multiples of five it is 20 rows: with `percent="75,25"`, that is 15
  and 5.
- For any other whole-number percents it is 100 rows. Inside the hundred the shares hold
  too: after every ten rows they are about one row off, and never more than two.
- A list of three values without `percent` has a window of 30 rows, 10 for each value.

Only the last part of a run, shorter than ten rows, is left to chance. The `Gender` column
[below](#percent--exact-proportions) asks for 60 and 40: 250 rows are exactly 150 and 100,
and out of 255 the seed decides how the last five are split.

You can see the prefix in the rows. With `percent="34,33,33"` and `seed="demo"`, a
four-row run is the start of an eight-row run:

`tdcv2 grade.tdc  —  count=4 and count=8`

```
count=4:   A A C B
count=8:   A A C B A B C B
```

**Names and cities with frequencies from packs.** Their window is huge, often longer than
the whole run, but the shares hold inside it too. Over 10,000 rows, a common name comes out
within a row or two of its share. A name whose share of such a run is less than one row may
appear or not: the seed decides.

**Two kinds of exception depend on `count` by definition:**

- [`uniq`](../constructs/unique-values.md#top) over a combination of fields: a `<uniq>` group,
  or `uniq="true"` on a compound sequence. To keep combinations from repeating, TDC arranges
  them across the whole run. `uniq="true"` on a single column does not depend on `count`,
  except on an [`advanced_regex`](../generators/advanced-regex.md#top).
- `_total`, `_last`, [statistics](../generators/stat.md#top), a
  [`pattern`](../generators/pattern.md#top) stretched over the run, and the row total sent
  to an [`http`](../generators/http.md#top) service.

### Built-ins that depend on the total

`_total`, the number of rows in the whole run, changes with `count`; `_count`, the
current row number, does not. Here's the same config rendered as
`${{_count}}/${{_total}}: ${{Name}}`:

`tdcv2 demo.tdc --count 3   vs   --count 6`

```
count=3            count=6
1/3: Austin        1/6: Austin
2/3: Eduardo       2/6: Eduardo
3/3: William       3/6: William
                   4/6: Melvin
                   5/6: Albert
                   6/6: Christopher
```

`_total` correctly reports `3` in one run and `6` in the other — by definition it
describes the whole run.

## `percent` — exact proportions

Add `percent` to a [`text`](../generators/text.md#top) generator (or to a `<mix>`) and the
shares land **exactly**. Shares in whole tens are exact in every 10 rows, any whole-number
percents in every 100. The only randomness left is in the _order_ of the rows.

```xml
<sequence name="Gender">
  <gen type="text" value="Male,Female" percent="60"/>
</sequence>
```

With `seed="demo"`, the first rows come out interleaved (the order depends on the seed):

`tdcv2 gender.tdc  —  first rows`

```
Male
Male
Male
Female
Female
Male
```

But count up **all** 100 rows and the split is exact to the record:

`tdcv2 gender.tdc  (count=100)`

```
Male     60
Female   40
```

Exactly 60 and 40 — not "about 60%". Every 10 rows hold that split, so 50 rows are 30 and
20, and 1,000 are 600 and 400. Only a part of a ten is left to chance: the first six rows
above are four men and two women.

### Partial lists — `percent` can be shorter than the values

The list above is just `percent="60"`, yet there are two values. A list shorter than the
[`value`](../generators/text.md#top) list gets expanded: the filled positions pin their own
percent, and the empty ones split whatever is left up to 100 evenly between them. That
covers most real cases with very little typing:

| Mask     | For 2 / 4 / 5 values, expands to |
| :------- | :------------------------------- |
| `60`     | `60,40`                          |
| `,40`    | `60,40`                          |
| `,10,10` | `40,40,10,10`                    |
| `,,25,,` | `18.75,18.75,25,18.75,18.75`     |
| `46,`    | `46,13.5,13.5,13.5,13.5`         |

The rules: if every position is filled, the numbers have to sum to 100. If any are **empty**
positions, the filled numbers have to sum to **no more than** 100, and the rest is
shared out across the blanks.

### Shares that don't divide evenly

Three equal grades come to 33.33% each, and a third of 10 isn't a whole number. So the
window grows until every share is whole: three equal shares repeat every 30 rows, 10 each.

```xml
<sequence name="Grade"><gen type="text" value="A,B,C" percent=",,"/></sequence>
```

`tdcv2 grade.tdc  (count=30)`

```
A   10
B   10
C   10
```

100 rows do not divide by three, so there the counts are 33, 34 and 33 with `seed="demo"`.
One of the three values gets the extra row, and the seed decides which. To choose it
yourself, write whole numbers: `percent="34,33,33"` gives 34, 33 and 33 under every seed.

The general rule: TDC reduces the shares to the smallest whole numbers with the same
ratio. If those add up to 100 or less, the window is the least common multiple of their
sum and 10; otherwise it is the sum itself. `percent="12.5,87.5"` is 1 to 7, which add up
to 8, so its window is 40 rows.

Explicit whole-number shares are taken just as literally:

```xml
<sequence name="Tier"><gen type="text" value="gold,silver,bronze" percent="50,30,20"/></sequence>
```

`tdcv2 tier.tdc  (count=100)`

```
gold      50
silver    30
bronze    20
```

### Small counts

A short file holds the shares as well as a long one: 20 rows with `percent="50,30,20"` are
exactly 10, 6 and 4. Only a run shorter than ten rows can come out lopsided, because it is
a part of one ten. With `percent="50,50"` on the `Gender` column and `count="3"`, most
seeds give two of one value and one of the other, and about one in six gives all three the
same, as `seed="3"` does.

### Inside a subset — `percent` with a parent

When the sequence has a [`parent`](sequences.md#top), the percentages are measured **within
the filtered subset**, not across the whole run. A 70/30 split of active users is 70/30
_of that parent's rows_, computed independently for each group. That's the foundation of
[hierarchical dependencies](../guides/hierarchical-dependencies.md#top).

A share inside an `if=` branch, a `<switch>` case, or a `<case>` of a `<mix>` is counted the
same way, over the rows that branch takes.

The rows of a group are counted down the file, and the rules are the same as for a whole
file: `70,30` is exact in every 10 rows of the group and `33,33,34` in every 100, however
many rows of the file they span.

### On `<mix>`

`percent` also drives `<mix>`, where the list length is checked against the number of
nested `<case>` branches instead of against a value list. Leave `percent` off and the
cases are distributed evenly.

## See also

- **[Text](../generators/text.md#top)** — `percent` in full, including
  [partial lists](../generators/text.md#partial-percent-lists).
- **[Hierarchical dependencies](../guides/hierarchical-dependencies.md#top)** — proportions inside a subset.
- **[Unique values](../constructs/unique-values.md#top)** — the layout that does change with `count`, and why.
- **[Large outputs](../guides/large-outputs.md#top)** — how exact proportions hold up while streaming.

---

← Previous: [Output & formatting](./output-formatting.md#top) · **[Contents](../README.md#top)** · Next: [Three engines](./engines.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/core-concepts/determinism)**
