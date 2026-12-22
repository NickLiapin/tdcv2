<a name="top"></a>

**English** · [Русский](../ru/constructs/mix.md#top) · [Español](../es/constructs/mix.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/constructs/mix)**

← Previous: [Overview](./overview.md#top) · **[Contents](../README.md#top)** · Next: [Lookup tables (switch)](./switch.md#top) →

---

# The `<mix>` block

**Use it when** the shares in a column aren't equal _and_ each share is more than
a single word. Real data is lopsided: most orders are `paid` and few are
`canceled`; most accounts are `free` and few are `premium`. You want a column
where the variants appear in **fixed proportions** — not split evenly, and not as
random noise.

`<mix>` is a **distribution**: a named source that lays its variants — the
[`<case>`](#a-named-distribution) branches — across the rows in exact percentages.
Think of it as a [`<sequence>`](../core-concepts/sequences.md#top) whose values are
spread by `percent`, except that each branch can be assembled from literals and
generators instead of being a single plain value. The layout is deterministic for
a given [`seed`](../core-concepts/determinism.md#top).

Example outputs below are illustrative — the exact values a given `seed` produces
can shift between core versions, but the **counts** that `percent` guarantees
never do.

![](../img/guides/mix-percent.svg)

*Declared shares against produced shares, over 1000 rows. Not approximately — the counts land on the declared shares exactly.*

- **band** — the percentages written in the config
- **made** — the share that actually came out

## A named distribution

`<mix>` sits **directly in [`<env>`](../core-concepts/configuration.md#top)**, right
beside `<sequence>` — no wrapper needed, just a `name`. You read the value with
`${{Name}}`, exactly like any other named source:

```xml
<env count="100" seed="demo" inject="${{%}}">
    <mix name="Code" percent="25,70">
        <case><gen type="text" value="A"/></case>
        <case><gen type="text" value="B"/></case>
        <case><gen type="text" value="C"/></case>
    </mix>
</env>
<block>
    <line><data>${{Code}}</data></line>
</block>
```

The first few rows tell you nothing — proportions only show up across the whole
sample:

`tdcv2 code.tdc (first 6 rows)`

```
B
A
A
A
A
B
```

Tally all 100 rows and the split is exact:

`tdcv2 code.tdc (count=100, tallied)`

```
A   25
B   70
C    5
```

Exactly `25 / 70 / 5`. The list sets the first two shares; the third branch takes
the **remainder**, `100 − 25 − 70 = 5`. This isn't "about 25%": every 100 rows hold
exactly 25 / 70 / 5, by the same rule that drives
[`percent`](../generators/text.md#top) on the `text` generator.

### Change the shares, change the split

Same `A/B/C` branches, but `percent="60,30"`:

```xml
<mix name="Code" percent="60,30">
    <case><gen type="text" value="A"/></case>
    <case><gen type="text" value="B"/></case>
    <case><gen type="text" value="C"/></case>
</mix>
```

`tdcv2 code.tdc (count=100, tallied)`

```
A   60
B   30
C   10
```

`60 / 30`, and the leftover `10` goes to the third branch. One number in the list
re-cuts the whole column.

## When you need `<mix>` — and when `text` is enough

For a plain distribution of ready-made strings, `<mix>` is overkill: the
[`text`](../generators/text.md#top) generator already does exact shares with
`percent`.

```xml
<sequence name="Gender">
    <gen type="text" value="Male,Female" percent="50,50"/>
</sequence>
```

`tdcv2 gender.tdc (count=100, tallied)`

```
Male     50
Female   50
```

`<mix>` earns its keep only when the branches are **compound** — when each variant
is assembled from its own combination of literal text and generators. That's the
case the next few sections build toward.

## Attributes

| Attribute | Required | What it does                                                                                    |
| :-------- | :------- | :---------------------------------------------------------------------------------------------- |
| `name`    | **yes**  | The name to interpolate with `${{Name}}`                                                        |
| `percent` | no       | The share of each `<case>`; omit for a uniform split                                            |
| `parent`  | no       | A parent sequence — the split is computed inside its subset                                     |
| `flag`    | no       | Adds an answer-key column marking the outlier branch (see [below](#marking-outliers-with-flag)) |
| `comment` | no       | A free-form note for the config author; never rendered                                          |

A `<mix>` must contain at least one **[`<case>`](#compound-branches)** — one
branch. Everything else is optional.

## `percent` — optional, and partial

Leave `percent` off entirely and the branches split **uniformly**. Three cases
over 300 rows means 100 apiece:

```xml
<mix name="Bucket">
    <case><gen type="text" value="low"/></case>
    <case><gen type="text" value="mid"/></case>
    <case><gen type="text" value="high"/></case>
</mix>
```

`tdcv2 bucket.tdc (count=300, tallied)`

```
low    100
mid    100
high   100
```

Three equal shares fit exactly into 300 rows, not into 100, so the split is exact in
every 300 rows. Over 99 rows the same block gives 30 / 32 / 37: close to even, not
exact. [`percent` on `text`](../generators/text.md#shares-that-dont-divide-evenly)
explains how long a window is.

When you do supply one, it follows the **same grammar** as
[`percent` on `text`](../generators/text.md#top): a number fixes that branch's share,
and the **empty positions** — a bare comma inside the list (`"25,,70"`) or a
trailing comma (`"25,70,"`) — divide what's left of 100 equally among themselves.
Both examples at the top of this page already rely on that rule: `percent="25,70"`
leaves the third branch to soak up the remainder.

## A row keeps its branch when `count` changes

`percent` is an exact count in every window of rows, not a coin flip per row. Ask for
15% and every 100 rows hold exactly 15 rows from that branch. Which branch a row gets
does not depend on `count`, so raising `count` adds rows at the end and leaves the
earlier rows alone.

```xml
<mix name="Temperature" percent="85">
    <case><gen type="number" value="-5..5" decimals="2"/></case>
    <case><gen type="number" value="[450..501],[650..701],[1000..1100]" decimals="2"/></case>
</mix>
```

Run it at `count="10"`, then again at `count="100"`, and compare the first ten rows:

`tdcv2 temp.tdc — the first ten rows, same seed`

```
count=10    -1.76  3.70  -0.44  0.96  4.33  0.21  2.18  2.20  -3.16  668.59
count=100   -1.76  3.70  -0.44  0.96  4.33  0.21  2.18  2.20  -3.16  668.59
```

The rows are identical, including the spike in row ten. With the same seed, the 10-row
run is exactly the start of the 100-row run, and of a 1,000,000-row run too.

The share is exact in every full hundred. A run that stops partway through a hundred gets
the spikes that happen to fall in its part:

| `count` | spike rows | 15% of `count` |
| ------: | ---------: | -------------: |
| 10      | 1          | 1.5            |
| 20      | 2          | 3.0            |
| 100     | 15         | 15.0           |
| 1000    | 150        | 150.0          |
| 1050    | 157        | 157.5          |

Before 0.6.0, the shares were laid out over the whole run. A share was exact at any
`count`, but a row's branch depended on `count`: at `count="10"` row two was a plain
reading, and at `count="100"` it became a spike. Now the rows stay put when `count`
changes, and the share is exact in every full hundred.

[`anomaly`](../generators/number.md#top) on a generator is the other way to add outliers. It
decides each row on its own, so its share is approximate at every `count`.

## `parent` — a distribution inside a subset

Give a `<mix>` a `parent` and the percentages are counted among the rows of the
**filtered subset**, not the whole run — the same rule that governs a dependent
[`<sequence>`](../core-concepts/sequences.md#top). Here the paid accounts get a tier
breakdown; the free accounts leave the column empty:

```xml
<sequence name="Segment">
    <gen type="text" value="Free,Paid" percent="70,30"/>
</sequence>

<mix name="Tier" parent="Segment.Paid" percent="60,30">
    <case><gen type="text" value="Silver"/></case>
    <case><gen type="text" value="Gold"/></case>
    <case><gen type="text" value="Platinum"/></case>
</mix>
```

Over `count="1000"`, 300 rows are `Paid`. The `60 / 30` split is applied **to those 300
rows**, so `Tier` splits `180 / 90 / 30`:

`tdcv2 tier.tdc (count=1000, Paid rows only, tallied)`

```
Silver     180
Gold        90
Platinum    30
```

`180 + 90 + 30 = 300` — the whole paid subset, not a percentage of the full 1,000.
Every 100 paid rows hold exactly 60 / 30 / 10. At `count="100"` there are only 30 paid
rows, less than one window, so the split comes out close rather than exact
(15 / 9 / 6). This is the heart of the hierarchical model; the full treatment, with
nested levels, is in
**[Hierarchical dependencies](../guides/hierarchical-dependencies.md#top)**.

### `<mix>` nests

A `<case>` can itself hold a nested `<mix>`, and the nested split is counted
against the rows that chose the **outer** branch — the same subset rule, one level
in. Here a third of all rows are `error`, and within those an inner `<mix>`
grades the severity:

```xml
<mix name="Status" percent="34,33">
    <case>
        <gen type="text" value="ok"/>
    </case>
    <case>
        <gen type="text" value="warn"/>
    </case>
    <case>
        <mix percent="70,20">
            <case><data>error/minor</data></case>
            <case><data>error/major</data></case>
            <case><data>error/fatal</data></case>
        </mix>
    </case>
</mix>
```

Over `count="10000"` the outer split is `3,400 ok / 3,300 warn / 3,300 error`. The inner
`70 / 20` split then divides **those 3,300 error rows** into `2,310 / 660 / 330`:

`tdcv2 status.tdc (count=10000, tallied)`

```
ok            3400
warn          3300
error/minor   2310
error/major    660
error/fatal    330
```

`2,310 + 660 + 330 = 3,300` — exactly the error subset. The inner split is exact in every
100 error rows, so it needs a run with whole hundreds of them: at `count="100"` there are
33 error rows, and they split 24 / 4 / 5.

The same holds one level out: a `<mix>` written inside a
[`<switch>`](./switch.md#a-share-inside-a-branch) branch counts its shares among the rows
that branch matched, not over the run.

## A share smaller than one record

The subset rule has an edge worth knowing before it costs you an afternoon. A
percentage is a share of **the rows that reach the branch**, not a chance rolled
for each row, and it is exact in every full window of those rows. When far fewer rows
reach the branch than one window holds, the share becomes a sample: the branch may
produce more than its share, or nothing at all.

This config gives every record a diagnosis. Ten percent of each sex gets a
diagnosis specific to that sex, and the rest get a general one:

```xml
<env count="10" seed="hospital-3" local="en">
    <sequence name="Gender">
        <gen type="text" value="Male,Female" percent="50,50"/>
    </sequence>
    <switch name="Diagnosis" on="Gender">
        <case is="Male">
            <mix percent="10,90">
                <case><gen type="template" value="medical.diagnosisMale"/></case>
                <case><gen type="template" value="medical.diagnosis"/></case>
            </mix>
        </case>
        <case is="Female">
            <mix percent="10,90">
                <case><gen type="template" value="medical.diagnosisFemale"/></case>
                <case><gen type="template" value="medical.diagnosis"/></case>
            </mix>
        </case>
    </switch>
</env>
```

`tdcv2 diagnosis.tdc (count=10, seed=hospital-3)`

```
Male,Otitis Media
Male,Generalized Anxiety Disorder
Female,Acne Vulgaris
Male,Urethral Stricture
Female,Social Anxiety Disorder
Female,Rheumatoid Arthritis
Female,Schizophrenia
Female,Diabetic Retinopathy
Male,Alcohol Use Disorder
Male,Prostatic Abscess
```

The male side came out heavy: `Urethral Stricture` on row 4 and `Prostatic Abscess` on
row 10 come from `medical.diagnosisMale`, so two of the five male rows carry a male-specific
diagnosis. The female side shows nothing from `medical.diagnosisFemale` — all five
female rows carry general conditions.

The data is right, the config is right, and the split is right. Count the rows on each
side: **five**. Ten percent of five rows is **half a row**, and the run gave one side
two and the other side none.

> [!CAUTION]
> **A share over a handful of rows is a sample, not a count.**
>
> `percent="10"` is exact in every 100 rows that reach the branch: 10 specific diagnoses,
> 90 general ones, in shuffled order. Five rows are the start of that shuffled hundred, so
> they can hold none of the ten, one, or several, and the `seed` alone decides which. The
> run above is not unlucky. Keep the config and change only the seed: across 1,000 seeds,
> the male-specific diagnosis was missing from 56% of the runs, appeared once in 35%, and
> two or more times in 9%.
>
> Whenever a share is small, multiply it by the number of rows that will actually
> reach it. Below 1, the column is a lottery.

The draw happens once, when you choose the seed — not again on every run. The
config above returns the same ten records forever, so a column that came out
empty stays empty, and re-running it proves nothing. That is
[determinism](../core-concepts/determinism.md#top) working as promised, and it is
what makes the trap hard to spot: the output is stable, repeatable, and wrong about
the share you asked for.

`check` warns before the run and does the arithmetic for you, once per branch:
[`TDC251`](../reference/errors.md#top) reports `percent="10" over 5 rows asks for 0.5
records`.

### The share sets the odds, not the count

The same config, one number changed, measured over 1,000 seeds each. The rows requested
are out of five, the average number of male rows in ten:

| `percent` | Rows requested | No male-specific diagnosis | One | Two or more |
| :-------- | :------------- | -------------------------: | --: | ----------: |
| `5`       | 0.25           | 76%                        | 21% | 3%          |
| `9`       | 0.45           | 60%                        | 33% | 7%          |
| `10`      | 0.5            | 56%                        | 35% | 9%          |
| `11`      | 0.55           | 52%                        | 37% | 11%         |
| `16`      | 0.8            | 40%                        | 39% | 21%         |
| `20`      | 1.0            | 32%                        | 39% | 30%         |

The odds move smoothly with the share, and no share makes a short run certain. Even
`percent="20"`, which asks for exactly one of five rows, misses in about a third of the
runs. The male rows are the start of a shuffled window of a hundred, and that window can
put its specific diagnoses anywhere in it.

Before 0.6.0, the shares were laid out over the rows of the run, so a share below one
row was all or nothing: most shares gave 0 or 1 under every seed, and only a share of
exactly half a row depended on the seed. Now every short run is a sample of a full
window, so every small share depends on the seed.

### How to make it certain

Give the branch a full window. A 10% share is exact in every 100 rows that reach it, so
the male side needs 100 rows. At `count="200"` the 50/50 split gives exactly 100 male
rows, and the male-specific branch takes exactly 10 of them, under every seed:

`tdcv2 diagnosis.tdc (count=200, tallied by branch)`

```
Male, specific        10
Male, general         90
Female, specific      10
Female, general       90
```

A larger share alone does not make a short run certain; it only improves the odds. With
`percent="20,80"` at `count="10"`, the male-specific diagnosis is still missing in about
a third of the seeds. If a value must appear, make sure the rows that reach its branch add
up to whole windows.

## Compound branches

Here's what `<mix>` gives you that a bare list of strings can't: a `<case>` can
assemble its value from several pieces — a literal [`<data>`](../core-concepts/output-formatting.md#top)
fragment, one or more [generators](../generators/overview.md#top), and a nested
`<mix>`. In this context `<data>` is just a **literal chunk of the value** (glue
text), not output formatting — for that, see
[Masks & case](../guides/masks-and-case.md#top).

```xml
<mix name="Charge" percent="10,12,34,">
    <case><data>refund: </data><gen type="number" value="1..10"/></case>
    <case><data>chargeback: </data><gen type="number" value="11..20"/></case>
    <case><gen type="number" value="21..40"/></case>
    <case><gen type="number" value="41..100"/><data> (flagged)</data></case>
</mix>
```

`tdcv2 charge.tdc (first 8 rows)`

```
31
32
24
36
refund: 4
chargeback: 16
43 (flagged)
58 (flagged)
```

Each branch built its own shape: `refund: 4` is the literal `refund: ` plus a
[`number`](../generators/number.md#top) in `1..10`; `43 (flagged)` is a number in
`41..100` followed by the literal ` (flagged)`; the third branch is a bare number
with no wrapper at all. Fold the 100 rows by branch and the shares are still exact:

`tdcv2 charge.tdc (count=100, tallied by branch)`

```
refund       10
chargeback   12
plain        34
flagged      44
```

`10 / 12 / 34 / 44`. The last branch has no percent of its own — the trailing comma
in `percent="10,12,34,"` leaves it open, so it takes the remainder, `44`.

## A distribution generates — it doesn't format

`<mix>` **produces data**, so it lives only in `<env>`. You can't put it inside
the output block: a `<mix>` placed directly in a `<line>` is rejected before the
run with error `TDC132`, because the
[output block](../core-concepts/output-formatting.md#top) is for layout only. Declare
`<mix name="…">` in `<env>` and interpolate `${{Name}}` where you want the value.

If you need a choice that **isn't** by percentage, two neighbors cover it:

- **`<switch>`** picks by a **key** — a lookup table, like `country → currency`.
- A [`<sequence>`](../core-concepts/sequences.md#top) with conditional
  [`<gen if="…">`](../core-concepts/sequences.md#top) branches picks by an **arbitrary
  condition** — the first true branch wins.

## Marking outliers with `flag`

A branch can be tagged as anomalous — `<case anomaly="true">` — and `flag` makes
the mix emit an answer-key column alongside it. The result is a dataset you can
**test an anomaly detector against**: the outliers are present, and a companion
column records exactly which rows they landed on.

```xml
<mix name="Temp" percent="75,25" flag="Bad">
    <case><gen type="number" value="20..24"/></case>
    <case anomaly="true"><gen type="number" value="90..99"/></case>
</mix>
```

`${{Bad}}` reads `true` on precisely the rows that came from the tagged branch —
25% of them — and `false` everywhere else. The label is derived from the **same
decision** that picked the branch, so it can never disagree with the value.
`anomaly="true"` is only a label: the outlier itself is whatever the branch's
generator produces, which is why you keep full control over how it looks. This is
one corner of a larger topic — outlier injection and the `flag` column get their
own full treatment in the anomalies guide.

The flag is a column like any other: `parent="Bad.true"` builds a sequence only on the
anomalous rows, and a formula or a `stat` may read it. A `stat` with `op="count"` over the
flag counts every row, though — every row has a flag, `true` or `false`. To count the
anomalies, turn the flag into a number first:

```xml
<sequence name="IsBad"><gen type="formula" expr="Bad == 'true' ? 1 : 0"/></sequence>
<sequence name="Anomalies"><gen type="stat" of="IsBad" op="sum"/></sequence>
```

## Next

- **[Text generator](../generators/text.md#top)** — exact `percent` shares for a plain
  list of options, when the branches are single words.
- **[Sequences](../core-concepts/sequences.md#top)** — the named source `<mix>` sits
  next to, and the `parent` model the two share.
- **[Hierarchical dependencies](../guides/hierarchical-dependencies.md#top)** — the
  full `parent` story, with nested percentages across multiple levels.

---

← Previous: [Overview](./overview.md#top) · **[Contents](../README.md#top)** · Next: [Lookup tables (switch)](./switch.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/constructs/mix)**
