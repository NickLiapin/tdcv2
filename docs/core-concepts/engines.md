<a name="top"></a>

**English** · [Русский](../ru/core-concepts/engines.md#top) · [Español](../es/core-concepts/engines.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/core-concepts/engines)**

← Previous: [Determinism & proportions](./determinism.md#top) · **[Contents](../README.md#top)** · Next: [Overview](../generators/overview.md#top) →

---

# Three engines

TDC can build data in three ways. You don't have to choose: TDC reads the config and takes
the one that fits. The same config goes to the same engine on every machine and in all five
languages.

| Engine | What it does | Memory |
| :--- | :--- | :--- |
| **1 — in memory** | Builds each column in full, then prints the rows | Grows with `count` |
| **2 — streaming** | Computes each row from its number and writes it at once | Does not grow with the number of rows |
| **3 — exact, on disk** | Computes rows as the streaming engine does, and finds and repairs repeats through files on disk | Does not grow while repeats are few |

## Which engine your config gets

One question decides it: **can a row be computed without looking at the others?**

- **It can** — the streaming engine. Almost everything works this way: lists with
  [`percent`](determinism.md#percent--exact-proportions), numbers, dates, templates,
  counters (with `uniq="true"` too), [`parent`](../guides/hierarchical-dependencies.md#top),
  [`<mix>`](../constructs/mix.md#top), [formulas](../generators/formula.md#top).
- **It can't, but the check can run on disk** — the exact engine. That covers a
  [`<uniq>`](../constructs/unique-values.md#top) group at the `<env>` level, and `uniq="true"`
  on a compound sequence made of [`text`](../generators/text.md#top) lists.
- **The whole column is needed at once** — the in-memory engine. That covers `uniq="true"`
  on one drawn column, a [running total](../generators/running.md#top), a
  [statistic](../generators/stat.md#top), and a few more cases. The full list is on the
  [Large outputs](../guides/large-outputs.md#which-engine-runs-your-config) page.

To see the engine and the reason in advance, without generating anything, run
[`tdcv2 check`](../reference/cli.md#top):

`tdcv2 check users.tdc`

```
tdcv2: users.tdc is valid
tdcv2: runs on engine 2 (streaming): every column can be built one row at a time
```

The same config with `uniq="true"` on the column `K`:

`tdcv2 check users.tdc`

```
tdcv2: users.tdc is valid
tdcv2: runs on engine 1 (in memory): uniq="true" on "K"
```

## `mode="disk"` and `mode="memory"`

`mode` on `<env>` says how much memory a run may use:

- **`mode="disk"`** is the default. TDC picks from the three engines itself and takes the
  in-memory one only when nothing else can do the job.
- **`mode="memory"`** means engine 1. It suits small runs.

There is also `engine="1"`, `"2"`, or `"3"` (`--engine` on the command line), which names the
engine directly and wins over `mode`. If engine 2 cannot build the config, the run stops with
an error. If engine 3 cannot, engine 1 runs the config, and a note on stderr says so. You
usually need this only for benchmarks.

## When a run is split across cores

Engines 2 and 3 compute a row from its number, so the rows can be shared among several
cores. The output bytes stay the same.

| Language | Splits on its own | What it splits into |
| :--- | :--- | :--- |
| TypeScript | from 100,000 rows | separate threads, each with its own memory |
| Python | from 100,000 rows | separate processes |
| Java | from 100,000 rows | threads inside one process |
| C# | from 100,000 rows | threads inside one process |
| Rust | never | always one thread |

On its own, TDC takes every core but one. TypeScript and Python take fewer when that many
workers would not fit in memory. Java takes fewer on short runs: one thread per 25,000 rows,
which is four at 100,000. `--jobs N` sets the number by hand, and then there is no threshold.
These runs are not split:

- a run on the in-memory engine;
- `uniq="true"` on a compound sequence;
- a run that calls a web service ([`type="http"`](../generators/http.md#top)), unless you pass
  `--jobs` yourself;
- a run that calls a web service and also picks rows by something other than a plain list:
  by the service's answer, by a number, or by an `if=` condition.

If you pass `--jobs` and the run cannot be split, TDC says so:

`tdcv2 users.tdc --jobs 4`

```
tdcv2: --jobs needs an engine that resolves each row on its own; this config uses the in-memory engine. Running single-threaded.
```

## See also

- [Large outputs & streaming](../guides/large-outputs.md#top) — each engine and its memory in detail.
- [Performance](../guides/performance.md#top) — measurements for all five languages.
- [Uniqueness](../constructs/unique-values.md#top) — how the forms of `uniq` differ.

---

← Previous: [Determinism & proportions](./determinism.md#top) · **[Contents](../README.md#top)** · Next: [Overview](../generators/overview.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/core-concepts/engines)**
