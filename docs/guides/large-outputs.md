<a name="top"></a>

**English** · [Русский](../ru/guides/large-outputs.md#top) · [Español](../es/guides/large-outputs.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/guides/large-outputs)**

← Previous: [Typed output & Parquet](./typed-output-parquet.md#top) · **[Contents](../README.md#top)** · Next: [Writing a service generator](./writing-a-service.md#top) →

---

# Large outputs & streaming

**By default, TDC generates straight to disk.** Memory does **not** grow with the row
count: each row is computed on the fly from its number rather than stored in an array, so
the practical limit is disk space and time, not RAM. This needs no setup — it is how an
ordinary run already behaves. The exceptions are the shapes in the table under
[Which engine runs your config](#which-engine-runs-your-config).

Example outputs on this page are illustrative and can differ by core version. Where the
page makes a numeric claim ("exactly 70/30", "128 MB flat"), watch the shape of the
result, not the exact bytes.

![](../img/guides/streaming.svg)

*Memory against rows produced. Schematic, not measured — the point is the shape of each curve, not its height.*

- **A** — holding every row in memory: the cost grows with the run
- **B** — streaming: one window at a time, so the cost stays flat however long the run is

## Two disk engines, chosen for you

Two engines run under "disk", and TDC picks between them **from your config**:

- **The fast streaming engine** — used for almost everything. Lazy, multi-threaded (see
  [`--jobs`](../reference/cli.md#top); Rust runs it on one thread), memory O(number of fields). Exact percentages,
  [`parent`](hierarchical-dependencies.md#top) dependencies, [`<mix>`](../reference/tags.md#top),
  [`<distinct>`](../constructs/unique-values.md#top) — all on the fly.
- **The exact on-disk engine** — for a promise about the **finished** column rather than
  the current row: an env-level [`<uniq>`](../constructs/unique-values.md#top) group
  and [`uniq="true"`](../constructs/unique-values.md#top) on a compound sequence of `text` lists.
  It guarantees the result exactly, and it pays for that by checking every tuple and
  repairing the few that repeat. Memory stays bounded while the repeats stay under the
  repair's cap. Past the cap, a run of up to 20,000,000 rows hands itself to the in-memory
  engine, and the memory follows `count`; a longer run stops with an error. See the table
  below — the cap is the number to reason about, not the row count.

  Uniqueness is a promise about the **finished dataset**, not about any one row, so it
  cannot be settled a row at a time. A worker sees only its own range of rows and could not
  tell a duplicate outside that range from a value it has never seen — so nobody asks it to.
  The arrangement is worked out ONCE, before any worker starts, and handed down; the workers
  only lay out the rows they were given. An env-level `<uniq>` group therefore splits across
  `--jobs` like anything else, in every implementation that splits a run.

  `uniq="true"` on a compound sequence does not, and cannot: it rearranges the generators
  inside one column, which a worker resolving a row on its own has no way to reproduce. That
  one stays on a single thread and says so.

Disk mode has a third destination, and it is the one worth knowing about: some config
shapes send the run back to the small in-memory engine, where memory grows with `count`.
One of them is the commonest way of writing `uniq`. The table in [Which engine runs your
config](#which-engine-runs-your-config) lists them all.

The choice is **deterministic — based on the config, not the hardware** — so the same
config gives the same result on every machine (reproducibility across machines is a core
TDC guarantee).

## Which engine runs your config

`mode="disk"` asks for bounded memory. It does not always get it. TDC reads the config
first, and any one of the shapes in the table below routes the run to the **small in-memory
engine**, whose memory grows with the row count.

| Shape                                                                                                                                                                | Why it cannot stream                                                                                                                           |
| :------------------------------------------------------------------------------------------------------------------------------------------------------------------- | :--------------------------------------------------------------------------------------------------------------------------------------------- |
| [`weight=`](../generators/file.md#top) and [`row=`](../generators/file.md#top) on the same `file` generator                                                                | Weighting a linked row draw to an exact quota needs the file's totals up front. **`weight=` on its own streams** — it is the pair that cannot.                                                                |
| `uniq="true"` on a single drawn column, alone or beside literal text; on a compound sequence where at least one field is not a `text` list; on a compound sequence with [`parent=`](hierarchical-dependencies.md#top) | To avoid a repeat, the engine has to remember everything drawn so far. The exact engine can do that on disk, but only for `text` list fields without `parent=`. |
| A [`<uniq>`](../constructs/unique-values.md#top) group over [references to a pool](../pools/linking.md#top) | The group decides which member of the pool each row gets, and that takes all the rows at once. |
| A [running total](../generators/running.md#top) or a [statistic](../generators/stat.md#top) | A running total adds up the rows before its own, and a statistic is computed over every row of the run. |
| A weighted choice `(?%{…})` in [`advanced_regex`](../generators/advanced-regex.md#top) — in the column itself, in one part of a composed value, in an `if=` branch, a `<mix>` or a `<switch>` | The share is a quota over the rows that **reach** the choice, and which rows those are is known only once the pattern has been walked for every row. |
| A pack that both keeps exact shares and rejects values with its own [`<valid>`](../compute/conditionals.md#valid--reject-and-retry) | The shares are counted over the whole column, and a rejected row is drawn again after that. An address with `${{…}}` counts as every pack it can name. |
| `mode="sequential"` on `<env>`, which [`prev()`](../reference/expressions.md#top) needs | Each row may read the one before it, so the rows are built strictly in order and held. |

A formula, a date measured from another column, and a template whose address reads another
column are not on the list. A formula and a date read only their own row. The rows of such a
template are counted address by address, the way the rows of a `<switch>` case are. Each
streams like any other column.

Whatever is left that asks about the finished column goes to the exact on-disk engine, and
everything else streams.

So `uniq` lands on two different engines depending on how it is written:

| `uniq` written as                                                        | Engine        | Memory                                |
| :----------------------------------------------------------------------- | :------------ | :------------------------------------ |
| `uniq="true"` on a [counter](../generators/counters.md#top), alone or beside literal text | streaming | **does not grow** |
| `uniq="true"` on one drawn column, alone or beside literal text          | in-memory     | grows with `count`                    |
| `uniq="true"` on a compound sequence of `text` lists                     | exact on-disk | **bounded** while repeats stay in hand |
| `uniq="true"` on a compound sequence with another kind of field (a number, a date, a pack) or with `parent=` | in-memory | grows with `count` |
| An env-level [`<uniq>`](../constructs/unique-values.md#top) group           | exact on-disk | **bounded** while repeats stay in hand |
| An env-level `<uniq>` group over references to a pool                    | in-memory     | grows with `count`                    |

A counter has nothing to remember: it does not repeat itself. A run of 4,000,000 rows
finished with the heap capped at 64 MB.

The two **bounded** rows were proved by FORBIDDING the memory rather than watching it: each
run below was given a hard heap ceiling and had to finish inside it.

```
env-level <uniq> group   4,800,000 rows   finished with the heap capped at 256 MB
compound uniq            4,800,000 rows   finished with the heap capped at 256 MB
env-level <uniq> group  10,000,000 rows   finished with the heap capped at 512 MB
```

Watching alone would mislead. Left uncapped, the 4,800,000-row group peaks around 850 MB —
but it completes in 256 MB when it is not allowed more, because a garbage-collected runtime
takes the room it is given. Peak resident measures what the runtime CHOSE; the ceiling
measures what the run NEEDS.

**What breaks the bound is repeats, not rows.** The repair works on the rows whose tuples
collide, and it holds them. Past `max(20,000, count / 1000)` of them it stops. A run of up to
20,000,000 rows then goes to the in-memory engine, where memory follows `count` again; a
longer one stops with an error, because that many rows would not fit in memory. A row that holds
a number, a date or a pattern draws it again and hardly takes any memory, so the cap for such rows is
ten times higher or more: `max(200,000, count / 50)`. The same 4,800,000 rows:

```
two lists of 20,000 values     → failed even with the heap capped at 512 MB
two lists of 40,000 values     → finished inside 256 MB
two ranges of 20,000 numbers   → finished inside 256 MB
```

So the number to reason about is how many tuples your values can make against how many rows
you asked for — not the row count on its own. Widen a column and the same run fits. How many
repeats a given config actually produces follows the birthday formula closely — a
6,000,000-row run over 900,000,000 possible pairs handed the verifier 19,851 candidate
groups where the formula predicts about 20,000 — but what that costs does not. Run it and
watch `--progress`.

[`TDC299`](../reference/errors.md#top) warns about every `uniq="true"` that is held in memory, from
100,000 rows up. A counter and a compound of text lists laid out on disk do not raise it.

**Apart from a counter, no form of `uniq` is sent to the fast streaming engine.** Name that
engine yourself, and it refuses `uniq="true"` on a sequence rather than hand you data that
quietly repeats:

`tdcv2 uniq.tdc --engine 2`

```
tdcv2: stream mode: uniq (a whole-column rearrangement) ("K") is not supported yet — use mode="disk" instead (the router then picks an engine that can), or remove it.
```

You normally never see a message like that. The router picks the engine itself, and a
refusal only surfaces when a config _names_ a streaming engine and so has asked to be told.

A downgrade is not a bug. Each shape in the first table needs more than its own row, and an
engine that answered it from one row would emit data that looks right and is not. What it
costs is memory: on the in-memory engine the whole column is held, so a run using one of
these shapes is bounded by RAM rather than by disk. [`preflight()`](#preflight--a-memory-risk-estimate)
estimates that before the run.

The list above is decided **before** the run. Name `--engine 2` yourself, and a config with
one of these shapes stops with an error — which is the point of naming it:

`tdcv2 report.tdc --engine 2`

```
tdcv2: a statistic ("Avg") is computed over every row of the run, including the ones after this one, so it cannot be computed one row at a time; the in-memory engine handles it (run without a forced streaming engine)
```

A forced `--engine 3` is the exception, and worth knowing before you measure anything:
it refuses only a `uniq` too tight for its bounded repair, and hands every other shape in the
list above to the in-memory engine, which prints the bytes — exit 0. That is deliberate:
those shapes are the ones the lazy path cannot express at all, and covering them is what
naming engine 3 is for. The run says so on stderr, because a memory reading taken with
`--engine 3` on one of them is a reading of engine 1:

`tdcv2 report.tdc --engine 3`

```
tdcv2: note: engine 3 cannot build this config, so engine 1 (in memory) runs it: \"R\" adds up the rows before it
```

[`tdcv2 check`](../reference/cli.md#tdcv2-check) prints the same choice before anything runs.

One choice can only be made once the run has started: whether a `<uniq>` group fits engine
3's bounded repair. `check` names engine 3 for it, because that depends on how many rows the
group's values can fill, which only the run finds out. When the group is too tight for the
rows asked, an automatic run of up to 20,000,000 rows hands it to the in-memory engine, whose
memory then grows with the row count, and says so on stderr:

`tdcv2 tight.tdc`

```
tdcv2: note: uniq \"G × F × L\" is too tight to repair without holding the whole table (1 row(s) couldn't be placed), so engine 1 (in memory) runs it and its memory grows with the row count
```

The promise is kept either way: no combination repeats. To keep such a run on disk, give the
group's columns more values to combine.

### What streams that you might expect not to

Two constructs read the columns beside them and still stream, because each needs only
its OWN row — and one row is exactly what the lazy registry can produce:

| Construct                                                                             | Streams? | Why                                                                              |
| :------------------------------------------------------------------------------------ | :------- | :------------------------------------------------------------------------------- |
| [`<gen type="formula">`](../generators/formula.md#top)                                   | **yes**  | Row i is computed from row i. Nothing before it takes part.                      |
| A [distribution parameter](statistical-distributions.md#a-parameter-can-follow-another-column) written as an expression | **yes**  | It changes the value the draws become, never how many draws a row spends.        |
| [`read="quantile"`](../generators/file.md#top) on a file                                 | **yes**  | The file is sorted once; a row then takes one point on it.                       |
| [`<gen type="running">`](../generators/running.md#top)                                   | no       | Row 900,000,000 IS the sum of everything before it.                              |
| [`<gen type="stat">`](../generators/stat.md#top)                                         | no       | The rows AFTER this one are part of the answer.                                  |

The dividing line is not "drawn or computed" — it is whether the answer needs a row
other than this one.

> [!CAUTION]
> **`uniq` on a huge output costs time, and repeats are what costs the most**
>
> Guaranteeing that **no two rows repeat** is work a plain run does not do: the exact engine
> checks every combination against all the others, then **repairs the ones that repeat**. The
> check follows the row count; the repair follows the number of repeats.
>
> With few repeats, `uniq` is practical at gigabyte scale: 9,700,571 unique rows took 55 s on
> 11 threads and 211 s on one, and 194,011,420 rows took 84 minutes on one thread. The table is
> in [Performance](performance.md#uniqueness-at-gigabyte-scale). The closer `count` comes to
> the number of combinations your values can make, the more repeats there are and the longer
> the run takes.
>
> If a run is too slow, **give the columns more values**: a longer list, a wider range, one
> more column in the group. If you only need something that never repeats, take a
> [counter](../generators/counters.md#top): it is unique **by construction** and costs nothing. A
> plain (non-`uniq`) run of any size stays fast.

> [!NOTE]
> **Advanced escape hatches**
>
> `mode="disk"` is the default — no flag needed. `mode="memory"` runs a **small** in-RAM
> engine (exact, but doesn't scale). Force a specific engine with
> [`--engine 1|2|3`](../reference/cli.md#top); `--stream` is a legacy alias of the fast streaming
> engine.

## A billion rows

```xml
<env count="1000000000" seed="s">
  <sequence name="Gender"><gen type="text" value="M,F" percent="70,30"/></sequence>
  <sequence name="Id"><gen type="increment" value="1"/></sequence>
</env>
```

Here are the first eight rows of that run:

`tdcv2 big.tdc   (first 8 rows of the billion)`

```
M,1
M,2
M,3
M,4
M,5
F,6
F,7
M,8
```

> [!NOTE]
> **A small `count` previews the real run**
>
> Change `count="1000000000"` to `count="8"` to see it quickly, and you get exactly the
> eight rows above: with the same seed, a short run is the beginning of a long one. The
> 70/30 shares are exact in every 10 rows, and eight rows already come close to them: here six
> `M` and two `F`. A small `count` checks the format, that the fields agree, and which value
> lands on row 5 of the real run. Only combinations kept unique by `uniq` and whatever
> describes the whole run, such as `_total`, change with the count; see
> [Determinism & proportions](../core-concepts/determinism.md#a-long-run-starts-with-the-short-one).

TDC uses the fast streaming engine here (no heavy uniq). It does **not** materialize a
registry — each row's value is computed from its number, so memory is **O(fields)**, not
O(rows), and the percentages stay **exact** (precisely 70/30 in every 10 rows, with no
array held anywhere). The result is deterministic.

**The fast engine handles almost everything:** simple and compound
[`<sequence>`](../core-concepts/sequences.md#top), independent generators
([`text`](../generators/text.md#top), [`number`](../generators/number.md#top),
[`date`](../generators/date.md#top), [`regex`](../generators/regex.md#top),
[`symbol`](../generators/symbol.md#top), [`template`](../generators/template.md#top)), exact
[`percent`](../reference/attributes.md#top), [counters](../generators/counters.md#top), the
[built-ins](../reference/builtins.md#top) (`_count`/`_first`/`_last`/`_total`),
[`parent`](hierarchical-dependencies.md#top) dependencies (any depth),
[`<distinct>`](../constructs/unique-values.md#top), and [`<mix>`](../reference/tags.md#top) — all on the fly,
exact, and in parallel. The one form of [`uniq`](../constructs/unique-values.md#top) it takes is
a counter's, which cannot repeat itself. Any other is a promise about the finished column,
and this engine only ever sees one row, so it goes elsewhere — to the exact on-disk engine or
to the in-memory one, depending on how it is written. [Which engine runs your
config](#which-engine-runs-your-config) says which.

### Parent dependencies in the stream

A child sequence with [`parent="Parent.Value"`](hierarchical-dependencies.md#top) is active
on exactly the rows where the parent produced that value, and its percentages are **exact
within the subset**. Nesting goes any depth (parent → child → grandchild).

```xml
<env count="1000" seed="s">
  <sequence name="Gender"><gen type="text" value="M,F" percent="70,30"/></sequence>
  <sequence name="Male" parent="Gender.M"><gen type="text" value="James,William,Robert" percent="50,30,20"/></sequence>
  <sequence name="Female" parent="Gender.F"><gen type="text" value="Mary,Emma" percent="60,40"/></sequence>
</env>
```

On `M` rows the `Male` field is filled; on `F` rows the `Female` field is. First 6 of
1000 rows:

`tdcv2 parent.tdc   (first 6 of 1000)`

```
M,James,
M,James,
M,William,
M,Robert,
M,James,
F,,Emma
```

The distribution is exact at every level — no arrays, each row computed from its number:

`tdcv2 parent.tdc   (counts over 1000 rows)`

```
Gender  M         700
Gender  F         300
Male    James     350
Male    William   210
Male    Robert    140
Female  Mary      180
Female  Emma      120
```

Exactly 700 `M` and 300 `F`; inside the 700 males exactly 350/210/140 (50/30/20 of 700),
inside the 300 females exactly 180/120 (60/40 of 300). On "foreign" rows the child field
is blank — `Male` is empty on female rows, `Female` on male rows.

The parent can be any column: a list, a number, a pack, a file, a
[formula](../generators/formula.md#top), a `<mix>`, or a `<switch>`. Its rows are counted down the
file, and the share is counted over them just as over a whole file.

### Uniqueness across the whole dataset (`uniq`)

[`uniq="true"`](../constructs/unique-values.md#top) on a compound sequence makes the **tuple of all its
fields unique across the whole dataset**. That is a promise about the finished column. When
every field is a `text` list and there is no `parent=`, it runs on the exact on-disk engine:
each column is laid out to its exact quota and the tuples are then checked against each other.
With any other field the in-memory engine does it.

```xml
<env count="6" seed="s">
  <sequence name="Combo" uniq="true">
    <gen name="Letter" type="text" value="A,B,C"/>
    <gen name="Digit" type="text" value="1,2"/>
  </sequence>
</env>
```

All 6 rows are different — that's the full `3 × 2` space:

`tdcv2 uniq.tdc   (all 6 rows)`

```
C,1
B,1
B,2
C,2
A,1
A,2
```

The same holds for env-level [`<uniq>`](../constructs/unique-values.md#top), where the unique tuple is
built from **separate** sequences rather than from the fields of one:

```xml
<env count="6" seed="s">
  <uniq>
    <sequence name="A"><gen type="text" value="x,y,z"/></sequence>
    <sequence name="B"><gen type="text" value="m,n"/></sequence>
  </uniq>
</env>
```

`tdcv2 env-uniq.tdc   (all 6 combinations of 3 x 2)`

```
y,m
x,m
z,n
z,m
x,n
y,n
```

In both of these the memory stays bounded while repeats are few: the columns are resolved
from the row number, and the duplicate check runs on disk rather than holding the dataset.
Time is the cost, not RAM — see the warning above.

The check keeps its files in the system's temporary folder, up to 26 MB for each million rows
of a `<uniq>` group, and removes them when the run finishes, fails or is stopped. To put them on
another disk, set `TMPDIR` (`TEMP` on Windows) to a folder there.

**Capacity is checked before the run starts.** If you ask for more unique rows than the
data can produce, TDC fails immediately with a clear error, not halfway through the file:

`tdcv2 oversized-uniq.tdc`

```
tdcv2: uniq: group "K1 × K2" cannot produce 10000000 unique combinations — the values drawn for these sequences allow at most 100 distinct rows. Add more values to a member (more distinct names, wider ranges…) or lower the count.
```

> [!NOTE]
> **It arrives at any size**
>
> The check runs **before a single row is built**, from the config alone: a list of ten names
> can make ten values, an integer range `1..100` can make a hundred, and the product is the
> most distinct rows the group could ever hold. A `count=` in the billions is therefore
> answered in milliseconds rather than after the run has reached for memory it will not get.
>
> The one thing it will not do is guess. If any member's capacity is not knowable from its
> spec — a regex, a pack draw, a file — the group is unbounded here and the answer comes from
> the check over the built columns instead. A refusal is always a proof.

### `<mix>` in the stream

[`<mix>`](../reference/tags.md#top) picks a case for each row by **exact percent** (the same
math as `percent`), then assembles the case body: text, generators, and **nested
`<mix>`** to any depth. A generator or nested `<mix>` inside a case runs **on that case's
subset** of rows — its counter counts within the case, and nested percentages are exact
within the subset.

```xml
<env count="1000" seed="s">
  <mix name="Status" percent="20,50,30">
    <case><data>new</data></case>
    <case><data>active-</data><gen type="number" value="1..3"/></case>
    <case><data>closed</data></case>
  </mix>
</env>
```

First 6 of 1000 rows:

`tdcv2 mix.tdc   (first 6 of 1000)`

```
active-1
active-2
new
active-3
active-1
closed
```

Over 1000 rows the split is exact: 200 `new`, 500 `active-N`, 300 `closed`. `<mix>` also
composes with [`parent`](hierarchical-dependencies.md#top), in which case it's active only
on the parent's rows.

## Why `percent` + `uniq` is the expensive pair

Each of the two is affordable on its own. Together they make repeats more frequent, and
repeats are what the exact engine spends its time on. A column with a large share of one value
gives fewer different combinations: two values at 50/50 combined with ten others make 20
unique rows, and the same two at 70/30 make 15 at most.

A value from a list cannot simply be drawn again for a repeated row, because that would break
the shares. The repair exchanges such values between rows until no combination repeats, and the
shares stay exact. A number, a date or a pattern in the group holds no share, so the repeated row
draws it again. That is much cheaper: one such column makes the whole repair fast.

## Parallelism — automatic

Generation is **CPU-bound**, not disk-bound (writing is far faster than computing rows),
and rows in the streaming engine are independent (each one comes from its own number), so
TDC computes them on several cores — which the architecture allows without any extra work on your part.

**You set nothing.** If the config can be split and the file is big enough, TDC uses
`cores − 1` (7 on an 8-core box); otherwise it quietly runs on one core:

```bash
npx tdcv2 customers.tdc -o customers.csv
```

The result is **byte-identical regardless of core count** (same seed). The run is cut
into small blocks of at most 1,000 rows, the cores take them in turn, and the blocks are
written strictly in order as they are finished. Thread count is only about speed — it
never affects the data.

Nothing is written to disk on the way: the first rows come out while the rest are still
being made, and a core never gets more than a few blocks ahead of the writer, so the
memory stays the same however long the run. That makes a split run safe to pipe:

```bash
npx tdcv2 customers.tdc --count 50000000 | zstd -q -o customers.csv.zst
```

The automatic count is also cut to fit memory, and this is the usual answer to "why is
this not faster?". Each worker is charged a fixed amount — 600 MB in TypeScript, 100 MB
in Python — plus **50×** the on-disk size of every `src=` file it will parse, and the
total may not exceed half of physical RAM. So a config reading a large CSV gets far fewer
workers than there are cores. Java and C# do not cut the count for memory: their workers
are threads of one process and share the pack data rather than copying it. The reduction
is announced only when `--jobs` was passed explicitly; an automatic run makes it in
silence.

**Rust is the exception: it always runs on one thread.** It accepts `--jobs`, so the same
command works in all five, and ignores the number. Its memory stays at a few megabytes
however long the run.

**In TypeScript every worker is a JavaScript engine of its own**, with its own heap, so the
memory a run shows grows with the number of workers, not with the rows. Measured on one
config: about 0.7 GB with one worker and 2.7 GB with four. Most of that is not data the run
needs: the engine keeps garbage for a while when it has memory to spare. If memory matters
more than time, cap the count with `--jobs`.

A benchmark — 1,000,000 rows, six fields (a counter, two template names, a `percent`
column, a normal distribution, a date), a 74 MB file, on a 12-core machine:

| `--jobs` |   time |  speedup |
| :------- | -----: | -------: |
| 1        | 6.93 s |       ×1 |
| 2        | 4.04 s |     ×1.7 |
| 4        | 2.27 s |     ×3.1 |
| 8        | 1.57 s | **×4.4** |
| 12       | 1.72 s |     ×4.0 |
| auto     | 1.69 s |     ×4.1 |

Two lessons. **More threads isn't always faster:** twelve threads on twelve cores lose to
eight — they fight over the same cores and the same disk. And **the numbers above belong to
that machine**, not to TDC.

Where that matters most is a machine whose cores are not all the same. Auto takes
`cores − 1`, and on an Apple M2 Max — 12 cores, but 8 performance and 4 efficiency — that
reaches into the slow four. The same six-field config, measured here:

| `--jobs` |   time |
| :------- | -----: |
| 1        | 8.82 s |
| 2        | 6.57 s |
| 4        | **5.00 s** |
| 8        | 5.63 s |
| 12       | 6.40 s |
| auto     | 6.07 s |

Auto is 21% off the best, and the peak win is ×1.8 rather than ×4.4. On a CPU-heavy column
it can go further wrong: a `formula` doing `sin`, `log` and `gauss` over 1,000,000 rows took
3.05 s on one thread and 4.71 s on auto — slower in wall time and six times the CPU.

So: leave it alone on a machine with uniform cores, and if a run matters, time it at a few
values of `--jobs` on the machine that will do it. What never changes is the data — every
one of those runs produced the same bytes.

The speedup depends on how expensive a row is. On a truly cheap config (two fields, a
counter and `M,F`) the win is only ~×1.6 — spinning up threads costs time, and on light
work that overhead eats most of the gain. A speedup figure quoted without its config is
meaningless.

Set it by hand with [`--jobs N`](../reference/cli.md#top) if you want (`--jobs 1` forces
single-threaded); the output is identical either way:

```bash
npx tdcv2 customers.tdc --jobs 8 -o customers.csv
```

Sometimes parallelism does **not** kick in, and the rule is narrower than it looks. Both
row-at-a-time engines split a run across cores — the fast streaming one and the exact
on-disk one — so a config with a `<uniq>` group still uses every core. What cannot be split
is a run on the **in-memory** engine, and one shape of the exact one: `uniq="true"` on a
compound sequence, which rearranges the generators inside one column, and a worker resolving
a row on its own cannot reproduce that.

A `<uniq>` GROUP at the `<env>` level is not that shape and does parallelise. Measured on
1,500,000 rows: `--jobs 1` spent 17.4 s of CPU, `--jobs 8` spent 52.0 s across eight
workers, and the two files are byte-identical, exactly as `--jobs` promises.

Auto stays quiet when it cannot split, but if you asked for `--jobs` explicitly, TDC tells
you why. The output is correct either way.

A config that calls a web service ([`type="http"`](../generators/http.md#top)) and picks rows by
something other than a plain list — by the service's answer, by a number, or by an `if=`
condition — does not split either. To learn a row's number in its group, a worker would have to
ask the service again for every row above its own. The same goes for such a config with a
template whose address reads a column, unless that is one plain list and the template has no
`repeat=`, `parent=` or `if=` and stands in no case.

**Nor does it below 100,000 rows.** Under that, spawning the threads and joining the
pieces costs more than the split saves, so auto stays on one. The number is worth knowing
for one reason: it is the only thing that changes between a run of 99,999 rows and one of
100,000, so if those two ever differ in anything but length, the split is where to look.

## The engine is chosen from your config, not your hardware

Which of the three engines runs is decided by TDC **from the config's contents**, never
from the machine. This matters: if the choice depended on "how much RAM is free right
now", then **the same config with the same seed could produce different data on different
computers** — and cross-machine reproducibility is TDC's central guarantee. Because
routing depends only on the config, a given config always takes the same engine and gives
the same result everywhere.

The memory estimate (`preflight()`, below) is only **advice**; it switches nothing and
changes no output. To force a specific engine use
[`--engine 1|2|3`](../reference/cli.md#top) (advanced); `mode="memory"` is the small in-RAM
engine for small datasets.

The same override exists **inside the config**, as `engine` on `<env>` — the flag
without the command line:

```xml
<env count="1000" seed="s" engine="1">
```

`1` is in-memory, `2` streaming, `3` exact-on-disk; anything else is an error. Prefer
`mode="memory"` / `mode="disk"`, which say what you want rather than which
implementation delivers it — engine numbers are an escape hatch for reproducing a
specific behavior, and a config pinned to an engine won't benefit from better routing
later. When both are present, `engine` wins over `mode`; a `--engine` or `--mode` on the
command line overrides either.

## Terminal methods (the library)

Every method here goes through whichever engine [the router
picks](#which-engine-runs-your-config) — the object ones included. None of them forces the
in-memory engine, so none of them materialises a registry: memory is O(fields) unless the
method's own return value is the thing that grows.

| Method         | Text output             | Memory                    | Use for                          |
| :------------- | :---------------------- | :------------------------ | :------------------------------- |
| `toString()`   | collected whole         | O(fields) + the full text | small / medium results           |
| `toIterator()` | one row at a time       | O(fields)                 | large text results, row by row   |
| `toStream()`   | Node `Readable`         | O(fields)                 | pipe to a file / HTTP / archiver |
| `writeFile()`  | chunks to a file        | O(fields)                 | simplest way to write a big file |
| CLI            | chunks                  | O(fields)                 | the command line                 |
| `toArray()`    | object rows, whole      | O(rows) — it returns them | small / medium object fixtures   |
| `iterate()`    | object rows, one-by-one | O(fields)                 | object output, one row at a time |
| `getAt(index)` | one object row          | O(fields)                 | point access, not bulk           |

`toArray()` is the only object method whose memory grows with `count`, and it grows because
the array it hands back IS every row. `iterate()` and `getAt()` build nothing of the sort.
Measured on a 50,000,000-row config: `getAt(49_999_999)` answered in 4 ms and the first
three rows of `iterate()` arrived in 2 ms, both on a flat heap.

For big files, use the CLI, `writeFile()`, `toIterator()`, `toStream()` — or `iterate()`
if you want objects rather than text:

```ts
const tdc = new TDC({ configFile: "./customers.tdc" });
tdc.writeFile("./customers.csv");
```

Or through a stream:

```ts
import { createWriteStream } from "node:fs";

tdc.toStream().pipe(createWriteStream("./customers.csv"));
```

### Proof: half a million rows, memory stays flat

Claims about "O(fields)" are worth more with real numbers behind them. Take a
500,000-row config and run the terminal methods.

**`writeFile()` — a file on disk.** It writes chunks as it generates:

`node writeFile.js   (500,000 rows)`

```
bytes: 4388895        // ~4.4 MB, 500,000 rows
M,1
M,2
M,3
```

**`toIterator()` — walk every row, memory doesn't move.** Sampling process RSS at
checkpoints as the row count grows:

`node measure.js`

```
rows=100000  RSS=128 MB
rows=200000  RSS=128 MB
rows=300000  RSS=128 MB
rows=400000  RSS=128 MB
rows=500000  RSS=128 MB
```

The line is **flat** — 128 MB at 100,000 rows and the same 128 MB at 500,000. Watch the
flatness, not the absolute number: RSS depends on the machine and the Node version, and
this was an Apple M2 Max on Node 20.

**`toStream()` equals `writeFile()` byte-for-byte.** Both take the same streaming path:

```ts
new TDC({ configFile: "./customers.tdc" })
  .toStream()
  .pipe(createWriteStream("out2.csv"));
// md5(out2.csv) === md5(out.csv)  →  true
```

## `preflight()` — a memory-risk estimate

`preflight()` estimates memory risk before generating, comparing the estimate to the
machine's **total** RAM (not "free right now" — the OS hands memory to a process on
demand, so a snapshot of what's free at this instant is misleading).

```ts
const diagnostic = tdc.preflight();
```

On a normal (disk) run even half a million rows is no risk at all — `preflight()` returns
`undefined`. It warns when the run holds its columns in memory, on a large `count`: with an
explicit `mode="memory"`, or with a config that [goes to the in-memory
engine](#which-engine-runs-your-config) on its own:

```ts
// disk (default), 500,000 rows:
new TDC({ configFile: "./customers.tdc" }).preflight();
//  →  undefined

// mode="memory", 50,000,000 rows — returns a Diagnostic:
const d = new TDC({
  configFile: "./customers.tdc",
  mode: "memory",
  count: 50_000_000,
}).preflight();
```

`node preflight.js`

```
d.severity  warning
d.code      TDC200
d.message   estimated memory need (~20.5 GB) is a large share of this
            machine's RAM (32.0 GB) — may lean on swap and slow down
d.hint      This will still run; for very large datasets mode="disk"
            keeps memory flat regardless of count.
```

On the streaming engine and on the exact one preflight never fires: they hold O(fields), not
O(rows), so a billion rows go through without a complaint. The estimate is only **advice**;
it doesn't switch engines or change output.

If you know you'll consume streaming output through `toString()`, name the scenario
explicitly:

```ts
const diagnostic = tdc.preflight({ output: "streaming" });
```

## What gets materialized in RAM

Both disk engines keep nothing extra in memory. Materialization happens in the **small
in-RAM engine** — reached by an explicit `mode="memory"` and by any of the [shapes that route
a disk run back to it](#which-engine-runs-your-config). There it holds, up front:

- the built-ins `_count`, `_first`, `_last`, `_total`;
- each simple `<sequence>`;
- each field of a compound sequence;
- parent-filtered arrays of values or `undefined`;
- CSV row-link plans for linked external data.

A rough estimate: `count × number_of_sequence_slots`. For example, this compound sequence:

```xml
<sequence name="Person">
  <gen name="FirstName" type="template" value="person.female.firstName"/>
  <gen name="LastName" type="template" value="person.lastName"/>
</sequence>
```

`tdcv2 person.tdc   (${{Person.FirstName}} ${{Person.LastName}})`

```
Emma Johnson
Olivia Smith
Sophia Brown
Ava Davis
Mia Wilson
```

takes two sequence slots: `Person.FirstName` and `Person.LastName`.

## Practical rules

- For a file of any size, just use `writeFile()` or the CLI — it's disk by default, and
  memory doesn't grow with rows.
- A pipe works like a file: `tdcv2 big.tdc | gzip > big.csv.gz` holds one row at a time.
  If a row fails partway, every complete row before it has already gone down the pipe; with
  `-o` the file is left as it was.
- Before a very large run, check the config against [the shapes that route it back into
  memory](#which-engine-runs-your-config), or ask `tdcv2 check`, which names the engine.
  `uniq="true"` on one drawn column is the one to watch.
- To speed up a big run, add [`--jobs N`](../reference/cli.md#top) (on the two disk engines).
- `toString()` suits tests and small results, but collects all text into one
  string — not for big files.
- `toArray()` returns every row as an object, so its memory is the array itself — that one
  is for small sets. `iterate()` and `getAt()` are not: they run on the same engine as text
  output and hold nothing, so `iterate()` is a fine way to stream objects.

## See also

- **[CLI](../reference/cli.md#top)** — `--jobs`, `--mode`, `--engine`.
- **[Unique values](../constructs/unique-values.md#top)** — `uniq`, `<uniq>`, `<distinct>` in depth.
- **[Hierarchical dependencies](hierarchical-dependencies.md#top)** — `parent` in depth.
- **[Language Bindings](../bindings/typescript.md#top)** — the library API in full.

---

← Previous: [Typed output & Parquet](./typed-output-parquet.md#top) · **[Contents](../README.md#top)** · Next: [Writing a service generator](./writing-a-service.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/guides/large-outputs)**
