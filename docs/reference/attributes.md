<a name="top"></a>

**English** · [Русский](../ru/reference/attributes.md#top) · [Español](../es/reference/attributes.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/reference/attributes)**

← Previous: [Tags](./tags.md#top) · **[Contents](../README.md#top)** · Next: [Generators](./generators.md#top) →

---

# Attributes reference

Every attribute in the tag DSL, with a one-line description and where it's covered.

The `<compute>` tags have attributes of their own (`v`, `name`, `sep`, `as`, `width`,
`fill`, `from`, `to`, `size`, `pattern`, `default`). Each is covered where its tags are
explained — see the [compute reference](compute.md#top).

## Writing a value

A value goes in double quotes: `value="a,b"`. To put a `"` inside one, quote the value
with single quotes instead:

```xml
<gen type="text" value='say "hi",wave'/>
<data if='City == "New York"'>…</data>
```

Nothing inside a value is escaped — not `\"`, not `&quot;` — so the other kind of quote
is the only way to write one. A value cannot hold both kinds at once; text like that
belongs in a `<data>` body, which takes every character as written.

## Environment & config

| Attribute       | What it sets                                  | See                                                           |
| :-------------- | :-------------------------------------------- | :------------------------------------------------------------ |
| `version` / `v` | The version of the TDC language the file is written in, not of the program: `v="0.1"` | [Configuration](../core-concepts/configuration.md#top) |
| `count`         | Number of records                             | [Determinism](../core-concepts/determinism.md#top)               |
| `seed`          | RNG seed, for reproducibility                 | [Determinism](../core-concepts/determinism.md#top)               |
| `local` | Locale for template data and date formats — on `<env>` for the whole run, and on one `<gen type="template">` or `<gen type="date">` to override it for that sequence alone | [Template](../generators/template.md#top), [Date](../generators/date.md#top) |
| `inject`        | Custom interpolation marker                   | [Output & formatting](../core-concepts/output-formatting.md#top) |
| `mode`          | `memory` / `disk` — which engine family; `stream` is a legacy alias that forces engine 2; `sequential` is a fourth value that `prev()` requires | [Large outputs](../guides/large-outputs.md#top), [Expressions](expressions.md#a-column-that-reads-its-own-past) |
| `engine`        | `1` / `2` / `3` — force one engine (advanced) | [Large outputs](../guides/large-outputs.md#top)                  |
| `comment`       | Free-form comment                             | [Configuration](../core-concepts/configuration.md#comment)   |

## Sequences & dependencies

| Attribute   | What it sets                                                                                                                                                | See                                                                  |
| :---------- | :---------------------------------------------------------------------------------------------------------------------------------------------------------- | :------------------------------------------------------------------- |
| `name` | On `<sequence>`: its name. On `<gen>`: makes it a field, `Sequence.Field`. On `<data>` inside a sequence: a constant field. On `<data>` inside a `<line>`: the column name in typed output | [Sequences](../core-concepts/sequences.md#a-constant-field) |
| `parent` | Parent filter: `Parent.Value` for one value of the parent, or `Parent` alone | [Hierarchical dependencies](../guides/hierarchical-dependencies.md#top) |
| `uniq`      | Combination that must be unique across all rows                                                                                                             | [Unique values](../constructs/unique-values.md#top)                     |
| `on` / `is` | Subject / branch key for `<switch>`                                                                                                                         | [Switch](../constructs/switch.md#top)                                   |
| `filter`    | On `<gen type="pool">`: which members this row may draw from                                                                                                | [Coherent records](../pools/filter.md#top)                              |
| `of`        | On `<gen type="running">`: the column to accumulate. On `<gen type="stat">`: the column to summarise. On `<gen type="date">`: the column to measure from                                                        | [Running total](../generators/running.md#top), [Statistic](../generators/stat.md#top) |
| `plus`      | On `<gen type="date" of="…">`: how far from that column — `7d`, `3..10d`, `1..3mo`, `-10..-3d`, or a column and a unit, `Length m`; a bare number or name means days | [An interval](../generators/date.md#an-interval-a-date-measured-from-another-date) |
| `op`        | On `<gen type="stat">`: which statistic — `sum`, `mean`, `median`, `min`, `max`, `count` or `stddev`                                                        | [Statistic](../generators/stat.md#top)                                  |
| `expr`      | On `<gen type="formula">`: the arithmetic this column is, written the way an `if=` condition is written                                                        | [Formula](../generators/formula.md#top)                                 |
| `that`      | On `<assert>`: the condition the finished run must satisfy, in the `if=` language                                                                            | [Self-checking configs](../constructs/self-checking.md#top)             |
| `says`      | On `<assert>`: the sentence a reader is given when it does not hold                                                                                         | [Self-checking configs](../constructs/self-checking.md#top)             |
| `reset`     | On `<gen type="running">`: a column whose change restarts the total                                                                                         | [Running total](../generators/running.md#top)                           |
| `per`       | On `<pool>`: `per="row"` builds the pool again for every row, with that row's own number of members (`count="1..4"`, or a column); `per="Day"` builds one table per value of the column `Day` and gives it to the rows that hold it | [A pool for every row](../pools/per-row.md#top), [A pool for a group of rows](../pools/per-group.md#top) |
| `renew`     | On `<pool>`: a condition; the first row and every row where it holds start a new table, which the rows after it share until the next such row | [A pool for a group of rows](../pools/per-group.md#top) |

## Generator values

| Attribute             | What it sets                                                                              | See                                                                                                       |
| :-------------------- | :---------------------------------------------------------------------------------------- | :-------------------------------------------------------------------------------------------------------- |
| `type` | On `<gen>`: which generator to use. On `<data name="…">` in a `<line>`: the output column type, such as `int64` | [Generators](../generators/overview.md#top), [Typed output](../guides/typed-output-parquet.md#top) |
| `value`               | The generator's main value (type-specific)                                                | [Generators](../generators/overview.md#top)                                                                  |
| `percent`             | Exact distribution of the values                                                          | [Text](../generators/text.md#top)                                                                            |
| `accumulate`          | Replace a `repeat` list with its running total, or say how a `running` column accumulates | [Several values in a cell](../constructs/multiple-values.md#accumulate--a-running-total-across-the-list) |
| `alphabet`            | Named Unicode alphabet                                                                    | [Symbol](../generators/symbol.md#top)                                                                        |
| `length`              | Output length or width                                                                    | [Number](../generators/number.md#top)                                                                        |
| `first_zero`          | Allow a leading zero                                                                      | [Number](../generators/number.md#top)                                                                        |
| `weekdays`            | Which weekdays a walked date axis keeps: `mon..fri`, `sun,wed`                            | [Date](../generators/date.md#top)                                                                          |
| `step`                | Counter stride, or how far a walked date axis advances: `15m`, `1h30m`, `3mo`             | [Counters](../generators/counters.md#top), [Date](../generators/date.md#top)                                     |
| `regex_max_length` | Length cap for a regex — on one `<gen>`, or on `<tdc>` for the whole file | [Regex](../generators/regex.md#top) |
| `include` / `exclude` | Keep or drop values from the pool                                                         | [Number](../generators/number.md#top)                                                                        |
| `decimals`            | Digits after the decimal point                                                            | [Number](../generators/number.md#top)                                                                        |
| `oldest` / `youngest` | Birthday age window                                                                       | [Date](../generators/date.md#top)                                                                            |
| `format`              | Date output format                                                                        | [Date](../generators/date.md#top)                                                                            |
| `from` / `to`         | Range endpoints, given separately                                                         | [Date](../generators/date.md#top)                                                                            |
| `precision`           | Step size for a date-time range                                                           | [Date](../generators/date.md#top)                                                                            |
| `range` | Date range. On `<gen type="date">`: `2020-01-01..2020-12-31`. On the `date.range` template: `2020.01.01 - 2020.12.31` | [Date](../generators/date.md#top), [Template](../generators/template.md#top) |

## Statistical shape

| Attribute        | What it sets                             | See                                                      |
| :--------------- | :--------------------------------------- | :------------------------------------------------------- |
| `distribution`   | Named distribution (`normal`, `zipf`, …) | [Distributions](../guides/statistical-distributions.md#top) |
| `min` / `max`    | Clip the drawn values to a range         | [Distributions](../guides/statistical-distributions.md#top) |
| `missing`        | Share of rows left empty                 | [Missing data](../guides/missing-data.md#top)               |
| `missing_as`     | How an empty cell is written             | [Missing data](../guides/missing-data.md#top)               |
| `missing_when`   | Which rows may go missing (MAR / MNAR)   | [Missing data](../guides/missing-data.md#top)               |
| `anomaly` | Share of rows turned into outliers. On a `<case>`, `anomaly="true"` marks the branch that holds the outliers, for `flag=` | [Anomalies](../guides/anomalies.md#top), [Mix](../constructs/mix.md#marking-outliers-with-flag) |
| `anomaly_factor` | How far an outlier is pushed             | [Anomalies](../guides/anomalies.md#top)                     |
| `anomaly_flag`   | Answer column that marks the outliers    | [Anomalies](../guides/anomalies.md#top)                     |

**Each distribution takes its own parameters**, and they are only read when
`distribution=` names that one. Every distribution also accepts `decimals`, `min`
and `max`. Each is explained, with a histogram, on the
[distributions guide](../guides/statistical-distributions.md#top).

| `distribution=` | Parameters        | What they mean                                                                          |
| :-------------- | :---------------- | :-------------------------------------------------------------------------------------- |
| `normal`        | `mean` `sd`       | The centre and the spread                                                               |
| `lognormal`     | `meanlog` `sdlog` | The centre and spread **of the logarithm** — the value itself is skewed right           |
| `exponential`   | `rate`            | Events per unit of time; the mean is `1/rate`                                           |
| `pareto`        | `alpha` `xmin`    | Tail thickness, and the smallest possible value                                         |
| `weibull`       | `shape` `scale`   | `shape` below 1 = early failures, above 1 = wear-out; `scale` sets the typical lifetime |
| `poisson`       | `lambda`          | Average count per interval (capped at 700)                                              |
| `zipf`          | `n` `s`           | How many ranks, and how steeply they fall off                                           |
| `gamma`         | `shape` `scale`   | Total wait for `shape` events that each take `scale` on average                         |
| `beta`          | `alpha` `beta`    | Pull toward 1 and toward 0 — the result is between 0 and 1                              |

## Timeseries

| Attribute   | What it sets                 | See                                        |
| :---------- | :--------------------------- | :----------------------------------------- |
| `base` | Starting level of the series. On `<gen type="running">`: the amount the total starts from | [Timeseries](../generators/timeseries.md#top), [Running total](../generators/running.md#top) |
| `trend`     | Drift per step               | [Timeseries](../generators/timeseries.md#top) |
| `period`    | Length of one seasonal cycle | [Timeseries](../generators/timeseries.md#top) |
| `amplitude` | Height of the seasonal swing | [Timeseries](../generators/timeseries.md#top) |
| `peak_at`   | Which row the seasonal wave peaks on | [Timeseries](../generators/timeseries.md#top) |
| `noise`     | Random jitter added on top   | [Timeseries](../generators/timeseries.md#top) |
| `noise_correlation` | How much of one row's jitter carries into the next | [Timeseries](../generators/timeseries.md#top) |

## Pattern (a drawing as the source)

| Attribute         | What it sets                                         | See                                  |
| :---------------- | :--------------------------------------------------- | :----------------------------------- |
| `points`          | Inline `x,y` pairs instead of a file                 | [Pattern](../generators/pattern.md#top) |
| `upper` / `lower` | Two boundary curves — a corridor                     | [Pattern](../generators/pattern.md#top) |
| `mode`            | `signal` (a trajectory) / `density` (a distribution) | [Pattern](../generators/pattern.md#top) |
| `y_range`         | `min..max` — the vertical scale (**required**)       | [Pattern](../generators/pattern.md#top) |
| `fit`             | `low..high` — where a drawing from `src` lands       | [Pattern](../generators/pattern.md#top) |
| `interp`          | `linear` / `smooth` / `step` between points          | [Pattern](../generators/pattern.md#top) |
| `spread`          | Widen the line into a band of ±N                     | [Pattern](../generators/pattern.md#top) |
| `ink_threshold`   | How dark a PNG pixel has to be to count as ink       | [Pattern](../generators/pattern.md#top) |

`mode` is really three different readings that share a name. On `<env>` it does two jobs:
`memory` / `disk` pick the engine family, while `sequential` is a promise about row ORDER —
row N is computed after row N−1, which is what `prev()` needs and what pins the run to
engine 1. On a `pattern` generator it picks what you're asking the drawing for.

The CLI's `--mode` covers only the engine-family half: `--mode memory` and `--mode disk` are
the whole set, so `sequential` is reachable from the config and nowhere else.

## Files & CSV

| Attribute   | What it sets                       | See                                          |
| :---------- | :--------------------------------- | :------------------------------------------- |
| `src`       | Path to a data file                | [File](../generators/file.md#top)               |
| `column`    | CSV column (name or number)        | [File](../generators/file.md#top)               |
| `header`    | Skip the first CSV row             | [File](../generators/file.md#top)               |
| `delimiter` | CSV separator                      | [File](../generators/file.md#top)               |
| `row`       | Linked-row key                     | [File](../generators/file.md#top)               |
| `weight`    | Frequency column for weighted rows | [Coherent data](../guides/coherent-data.md#top) |
| `read`      | `"quantile"` — read the file as a sorted sample and land anywhere on it | [File](../generators/file.md#top) |
| `sample`    | `"exact"` — sweep that distribution evenly instead of drawing from it | [File](../generators/file.md#top) |

## HTTP service

| Attribute  | What it sets                                            | See                                    |
| :--------- | :------------------------------------------------------ | :------------------------------------- |
| `src`      | Service URL (the same attribute as the file path above) | [HTTP service](../generators/http.md#top) |
| `in`       | Sequence whose value is sent with each row              | [HTTP service](../generators/http.md#top) |
| `on_error` | `fail` (default) or `empty` when a request fails        | [HTTP service](../generators/http.md#top) |
| `timeout`  | Seconds to wait for one batch's answer (default 30)     | [HTTP service](../generators/http.md#top) |
| `batch`    | Rows sent in one request (default 10000)                | [HTTP service](../generators/http.md#top) |
| `parallel` | Requests on the wire at once (default 1)                | [HTTP service](../generators/http.md#top) |
| `secret`   | Key each request is signed with — `env:`, `file:` or a literal | [HTTP service](../generators/http.md#proving-the-request-came-from-tdc) |

## Output & formatting

| Attribute              | What it sets                               | See                                                           |
| :--------------------- | :----------------------------------------- | :------------------------------------------------------------ |
| `if`                   | Display condition (an expression)          | [Output & formatting](../core-concepts/output-formatting.md#top) |
| `pair`                 | Paired marker for a literal `</data>`      | [Output & formatting](../core-concepts/output-formatting.md#top) |
| `mask`                 | Display mask (`x`/`w`/`*`)                 | [Masks & case](../guides/masks-and-case.md#top)                  |
| `case`                 | Letter case (`upper`/`lower`/…)            | [Masks & case](../guides/masks-and-case.md#top)                  |
| `order`                | Value order (`random` / `sequential`) — `text`, `file` and `date` only | [Generators](../generators/overview.md#top)                      |
| `cycle`                | With `sequential`: cycle or raise an error — the same three types | [Generators](../generators/overview.md#top)                      |
| `repeat` / `separator` | Several values in one cell                 | [Multiple values](../constructs/multiple-values.md#top)          |
| `lengths`   | Beside `repeat="A..B"`: the share of rows that get each possible length, `A` first — an exact quota, not an approximation                                                        | [Multiple values](../constructs/multiple-values.md#top)                  |
| `distinct` | No repeats inside one cell (needs `repeat`) | [Multiple values](../constructs/multiple-values.md#top)          |
| `each`                 | Repeat a line, or a `<group>` of lines, for each list element or pool record; on `<assert>`, a condition every row must satisfy | [Relational tables](../constructs/relational-tables.md#top), [Self-checking configs](../constructs/self-checking.md#top) |
| `flag`                 | Answer column that marks `<mix>` outliers  | [Mix](../constructs/mix.md#marking-outliers-with-flag)       |

---

← Previous: [Tags](./tags.md#top) · **[Contents](../README.md#top)** · Next: [Generators](./generators.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/reference/attributes)**
