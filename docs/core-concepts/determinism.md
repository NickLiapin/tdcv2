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
Michael #2004          Michael #2004
Marcus #2900           Marcus #2900
Phillip #2771          Phillip #2771
Christopher #5951      Christopher #5951
```

Nothing drifts. Same seed, same config, same result — that's determinism.

### Change the seed → a different, equally stable set

Swap the seed for another word and you get a _different_ set that's just as
reproducible. Same config, only now `seed="alpha"`:

`tdcv2 demo.tdc  (seed=alpha)`

```
Louis #1695
Stanley #8152
Parker #8337
Roy #3363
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
Michael 1959-02-24    Michael 1960-02-24
Marcus 2008-09-22     Marcus 2009-09-22
Phillip 1960-04-09    Phillip 1961-04-09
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
a string. `count="0"` prints no records, only the `<before>` and `<after>` text.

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
Michael        Michael
Marcus         Marcus
Phillip        Phillip
               Christopher
               Harrison
               Nicholas
```

`count` doesn't _shift_ the data; it just continues the same series. So you can debug
on `count="3"` knowing those first records will be identical at `count="1000"`.

### A long run starts with the short one

With the same seed, a run of 1,000 rows is exactly the first 1,000 rows of a run of a
million. If you debug a config on 10 rows, the big run opens with the same 10 rows.

**How the shares stay exact.** TDC deals values in windows of rows.

- For whole-number percents the window is 100 rows. Every 100 rows hold the shares
  exactly: with `percent="60,40"` that is exactly 60 and 40, in a shuffled order inside
  the window.
- A list of three values without `percent` has a window of 300 rows, and each value
  appears 100 times in it.
- When `count` is a multiple of the window, the shares are exact. When it is not, they
  are approximate in the last, partial window. The `Gender` column
  [below](#percent--exact-proportions) asks for 60 and 40; with `seed="demo"`, 250 rows
  come out 147 and 103 instead of 150 and 100, and the first six rows are three and
  three — simply a random sample.

You can see the prefix in the rows. With `percent="34,33,33"` and `seed="demo"`, a
four-row run is the start of an eight-row run:

`tdcv2 grade.tdc  —  count=4 and count=8`

```
count=4:   B C A A
count=8:   B C A A C C C B
```

**Names and cities with frequencies from packs.** Their window is huge, so in practice
this is a random choice by weight: common names come up more often.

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
1/3: Michael       1/6: Michael
2/3: Marcus        2/6: Marcus
3/3: Phillip       3/6: Phillip
                   4/6: Christopher
                   5/6: Harrison
                   6/6: Nicholas
```

`_total` correctly reports `3` in one run and `6` in the other — by definition it
describes the whole run.

## `percent` — exact proportions

Add `percent` to a [`text`](../generators/text.md#top) generator (or to a `<mix>`) and the
shares land **exactly**: every window of 100 rows holds each value exactly as many times
as its percent says. The only randomness left is in the _order_ of the rows.

```xml
<sequence name="Gender">
  <gen type="text" value="Male,Female" percent="60"/>
</sequence>
```

With `seed="demo"`, the first rows come out interleaved (the order depends on the seed):

`tdcv2 gender.tdc  —  first rows`

```
Female
Male
Female
Male
Female
Male
```

But count up **all** 100 rows and the split is exact to the record:

`tdcv2 gender.tdc  (count=100)`

```
Male     60
Female   40
```

Exactly 60 and 40 — not "about 60%". Every further 100 rows repeat the split, so 1,000
rows are 600 and 400. The first six rows above, three and three, show what a run shorter
than the window is: a sample of it.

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

Three equal grades come to 33.33% each, and a third of 100 isn't a whole number. So the
window grows until every share is whole: three equal shares repeat every 300 rows, 100
each.

```xml
<sequence name="Grade"><gen type="text" value="A,B,C" percent=",,"/></sequence>
```

`tdcv2 grade.tdc  (count=300)`

```
A   100
B   100
C   100
```

At 100 rows that window is only a third full, so the counts are approximate: 31, 38 and
31 with `seed="demo"`. If you need an exact split in every 100 rows, write whole numbers:
`percent="34,33,33"` gives 34, 33 and 33.

The general rule: TDC reduces the shares to the smallest whole numbers with the same
ratio. If those add up to 100 or less, the window is the least common multiple of their
sum and 100; otherwise it is the sum itself. `percent="12.5,87.5"` is 1 to 7, so its
window is 200 rows.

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

### Small counts — a sample of the window

A run shorter than the window is a sample from it. With `percent="50,50"` on the `Gender`
column and `count="3"`, most seeds give two of one value and one of the other, and some
give all three the same, as `seed="3"` does. The share settles as the run grows, and it
is exact again at every multiple of 100 rows.

### Inside a subset — `percent` with a parent

When the sequence has a [`parent`](sequences.md#top), the percentages are measured **within
the filtered subset**, not across the whole run. A 70/30 split of active users is 70/30
_of that parent's rows_, computed independently for each group. That's the foundation of
[hierarchical dependencies](../guides/hierarchical-dependencies.md#top).

A share inside an `if=` branch, a `<switch>` case, or a `<case>` of a `<mix>` is counted the
same way, over the rows that branch takes.

The rows of a group are counted down the file, and the shares are exact in **every hundred of
them**: the first 100 rows of the group, the next 100, and so on. With `percent="33,33,34"`,
any such hundred holds exactly 33, 33, and 34, however many rows of the file it spans.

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
