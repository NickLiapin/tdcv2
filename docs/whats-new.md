<a name="top"></a>

**English** · [Русский](./ru/whats-new.md#top) · [Español](./es/whats-new.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/whats-new)**

**[Contents](./README.md#top)** · Next: [What's new: earlier versions](./whats-new-archive.md#top) →

---

# What's new

What changed in TDC that you can see — a new command or flag, a new check, something that
now works differently — newest first, each with a link to where the docs explain it now.
Changes inside the engine that alter nothing you write or read are left out; every change is
in the [changelog](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md).

Versions 0.3.7 and older are on [a page of their own](./whats-new-archive.md#top).

## 29 December 2026 — version 0.8.0

Shares are now exact in a file of ten rows too, numbers and expressions are read the same way in all
five languages, and Python now works on Windows. **Some values change once, and some configs that
used to run are now stopped by the check.** The first two sections list both, with the reason for
each. If you compare output with a saved file, make that file again.

**Values that change**

- **Columns with shares.** A share was exact on every hundred rows and random inside the hundred, so
  `percent="50,50"` over 20 rows could give 13 and 7. Now shares in whole tens are exact in every 10
  rows, multiples of five in every 20, three equal shares in every 30, and any whole-number percents
  in every 100. The same holds for lists, `<mix>`, files, packs and shares inside a group. ([#78](https://github.com/NickLiapin/tdcv2/issues/78))
  → [Exact proportions](./core-concepts/determinism.md#percent--exact-proportions)
- **CSV fields that share `row=`.** The line of the file was picked at random: four lines over 1,000
  records came out 234, 267, 266 and 233 times. Now every line comes up equally often, 250 times
  each. ([#79](https://github.com/NickLiapin/tdcv2/issues/79)) → [Keep a record together](./guides/files-and-csv.md#keep-a-record-together--the-row-key)
- **`<uniq>` groups with blank cells.** A record with a blank cell was left out of the comparison and
  could repeat. A blank counts as a value now. When there are not enough different combinations, the
  run stops and says how many there are. ([#86](https://github.com/NickLiapin/tdcv2/issues/86))
  → [`<uniq>`](./constructs/unique-values.md#uniq--across-separate-sequences)
- **Dates inside a `per="Day"` pool.** A field with `of="Day"` was measured from the hidden time of
  the row that built the table, and came out different with `--jobs`. It is measured from what `Day`
  prints now. A date without a year (`DD.MM`) does not name one day, and is the error `TDC240`. ([#83](https://github.com/NickLiapin/tdcv2/issues/83))
  → [A pool per group](./pools/per-group.md#top)
- **Numbers at the edge of precision.** An anomaly on a number of more than 15 digits printed wrong
  last digits. A sum of 1.005 with two decimals was rounded to 1.00, not 1.01. A distribution with
  `max="0.125"` and two decimals reached 0.13. The mean of a `gamma` with a `shape` of several
  thousand was far too low. All of these are exact now. ([#102](https://github.com/NickLiapin/tdcv2/issues/102))
  → [Distributions](./guides/statistical-distributions.md#top)
- **Long dates, and Chinese.** Galician, Lithuanian, Basque and Mongolian dates in words were printed
  with a mistake: `7 de de abril de 2024`. ([#104](https://github.com/NickLiapin/tdcv2/issues/104)) `local="zh-CN"` printed Traditional characters, and
  prints Simplified ones now. ([#96](https://github.com/NickLiapin/tdcv2/issues/96))
  → [`L` and `LL` formats](./generators/date.md#locale-aware-formats-l-and-ll)

**What the check stops now**

- **`percent=` on a generator with nothing to share out.** The attribute works on `text` and `number`.
  On the others it had no effect, and nothing said so; it is `TDC015` now. **What to do:** to choose
  between generators by share, use `<mix>`. ([#105](https://github.com/NickLiapin/tdcv2/issues/105)) → [`<mix>`](./constructs/mix.md#top)
- **A number in a spelling of its own.** `0x1F`, `1_000` and `1d` were read by some languages and
  refused by others, so one config did not work everywhere. A number is now the digits 0 to 9, a sign,
  a point and an exponent. ([#109](https://github.com/NickLiapin/tdcv2/issues/109)) → [Values](./reference/expressions.md#values)
- **A missing comma in an expression.** TypeScript read `['US' 'CA']` as if the comma were there. It is
  `TDC100` in every language now. `.5` and `+2`, on the other hand, are allowed. ([#109](https://github.com/NickLiapin/tdcv2/issues/109))
  → [Values](./reference/expressions.md#values)
- **A condition inside a pool on a column declared below it.** Its name was read as an ordinary word, so
  `if="Kind == a"` never held. It is `TDC308` now. **What to do:** move the column up. ([#97](https://github.com/NickLiapin/tdcv2/issues/97))
  → [The order rule](./pools/linking.md#the-order-rule)
- **A pack address in the wrong case.** Java, C# and Rust accepted `person.lastname`, TypeScript and
  Python refused it. It is `TDC071` everywhere now. `local=`, on the other hand, is read in any case.
  ([#96](https://github.com/NickLiapin/tdcv2/issues/96)) → [Templates](./generators/template.md#top)
- **`of=` on a date from a pool built for a row or a group.** A cell of such a field holds a list, so
  there is no one date to measure from: the run stopped, or took the date of the first member. `TDC240`
  says so before the run now. ([#98](https://github.com/NickLiapin/tdcv2/issues/98)) → [What `of` rules out](./generators/date.md#what-of-rules-out)
- **A file that is not UTF-8.** Its letters were printed as `�`. The run stops now and names the file.
  **What to do:** save the file as UTF-8. ([#100](https://github.com/NickLiapin/tdcv2/issues/100))
  → [Where the file is](./generators/file.md#src--where-the-file-is)
- **Rare cases.** `<case is="">` (`TDC137`), a `count=` over 2147483647 (`TDC020`), `type="map"` on a
  Parquet column (`TDC194`), a `decimals=` outside 0 to 10 on a file of measurements (`TDC316`) ([#105](https://github.com/NickLiapin/tdcv2/issues/105));
  a length of `3-1` (`TDC083`) ([#109](https://github.com/NickLiapin/tdcv2/issues/109)); limits of a distribution with no number of that precision
  between them (`TDC089`). ([#102](https://github.com/NickLiapin/tdcv2/issues/102)) → [Errors](./reference/errors.md#top)

**Windows and installing**

- **Python on Windows refused every config** with `TDC201`: the size of the memory could not be read
  there and was taken for zero. It is read correctly now.
  → [Installation](./getting-started/installation.md#top)
- **Windows gives the same bytes as other systems.** Python ended lines with `\r\n`, and Python, Java
  and C# lost letters when the output went to a file through `>`. A config saved by a Windows editor
  gives the same result too. → [Reproducible output](./core-concepts/determinism.md#top)
- **Python installed from source is ready to use.** `pip install -e .` finished without an error, but
  the commands then could not find the parser. The install builds it now, and needs Node.js for that.
  ([#81](https://github.com/NickLiapin/tdcv2/issues/81)) → [Installation](./getting-started/installation.md#top)

**Fixed**

- **Pools and branches are the same in every language.** `<switch>` reads `_count`, `_first`, `_last`,
  `_total` and the fields of a pool built for the row ([#92](https://github.com/NickLiapin/tdcv2/issues/92), [#93](https://github.com/NickLiapin/tdcv2/issues/93)); `filter=` in such a pool compares with
  a column of the row ([#94](https://github.com/NickLiapin/tdcv2/issues/94)); conditions inside a pool see flag columns. ([#95](https://github.com/NickLiapin/tdcv2/issues/95))
  → [What can be read](./pools/linking.md#top)
- **Expressions.** `N > 0 && 10 % N == 0` no longer stops the run when `N` is 0 ([#99](https://github.com/NickLiapin/tdcv2/issues/99)); `'\t'` is a tab in
  every language ([#85](https://github.com/NickLiapin/tdcv2/issues/85)); `stat` and `running` take a number with an exponent. ([#84](https://github.com/NickLiapin/tdcv2/issues/84))
  → [Operators](./reference/expressions.md#operators)
- **`http`.** An empty last value in a reply is no longer lost ([#90](https://github.com/NickLiapin/tdcv2/issues/90)), and a batch is never larger than
  the run. ([#106](https://github.com/NickLiapin/tdcv2/issues/106)) → [Batches](./generators/http.md#batches-one-request-per-ten-thousand-rows)
- **`tdcv2 format` keeps your file safe.** A comment stays in its tag ([#91](https://github.com/NickLiapin/tdcv2/issues/91)); with `-w` a link stays a
  link, permissions are kept, a `<map>` row it cannot read does not vanish, and the new text goes in
  only when all of it is written. ([#101](https://github.com/NickLiapin/tdcv2/issues/101)) → [`tdcv2 format`](./reference/cli.md#tdcv2-format)
- **The TypeScript library** returns every column, flags and pools included ([#88](https://github.com/NickLiapin/tdcv2/issues/88), [#89](https://github.com/NickLiapin/tdcv2/issues/89)). In TypeScript,
  Python and Java an exception names the first error, not a warning above it. ([#108](https://github.com/NickLiapin/tdcv2/issues/108))
  → [TypeScript](./bindings/typescript.md#top)
- **Edge cases.** `count="0"` no longer crashes Python and Java ([#87](https://github.com/NickLiapin/tdcv2/issues/87)); the last milliseconds of the year
  9999 are right in C# ([#103](https://github.com/NickLiapin/tdcv2/issues/103)); an empty file and a column number past the last are refused the same way
  everywhere. ([#107](https://github.com/NickLiapin/tdcv2/issues/107)) → [Errors](./reference/errors.md#top)

## 23 December 2026 — version 0.7.0

Shares inside groups are now exact in every hundred rows, list functions see a list wherever it
comes from, and fewer large runs hold everything in memory. **Some values change once**: where a
share or a counter stands inside a group (`parent=`, an `if=` branch, `<mix>` or `<switch>`), in
lists with shares under `repeat=`, in `<uniq>` groups with columns that depend on others, in
columns with `noise_correlation`, in date ranges with a time that are longer than 49 days, in
number ranges wider than 4 billion, in templates whose address reads a column, and in the packs
named below.

**Data**

- **Shares inside a group are exact in every hundred of its rows.** Before, a share under
  `parent=` or in a branch only evened out over a long stretch: with `33,33,34`, one hundred rows
  of the group could come out 29/39/32, and an `if=` branch could miss over the whole file. Now
  the rows of a group are counted down the file, and every hundred is exact. A counter inside a
  group goes 1, 2, 3 in order. The same holds for branches on a field of a compound sequence
  (`on="P.g"`). ([#70](https://github.com/NickLiapin/tdcv2/issues/70), [#74](https://github.com/NickLiapin/tdcv2/issues/74))
  → [Inside a subset](./core-concepts/determinism.md#inside-a-subset--percent-with-a-parent)
- **A pack named by a column keeps its shares.** With `value="common.vehicle.model.${{Brand}}"`, the
  shares of the pack only evened out over a long run. Now every hundred rows that name one pack
  hold them exactly.
  → [Coherent data](./guides/coherent-data.md#things-to-remember)
- **`count`, `sum`, `at` and the other list functions see a list everywhere.** Before, `count(A)`
  answered 1 for `a;b;c` when the list came from a named field, an `if=` branch, a `<mix>`, a
  `<switch>` or a pool, or when the question stood in `filter=`, `missing_when=`, `<assert>`, a
  distribution parameter or a `<pool per="row">`. Now it answers 3.
  → [Lists inside one row](./reference/expressions.md#lists-inside-one-row)
- **`uniq` no longer tears linked columns apart.** To make rows different, `uniq` swaps values
  between them. Before, a name chosen for Spain could land on a row that says France, and a first
  and a last name from one CSV line could part. Now a value trades places only where what it was
  drawn from is the same. When there are not enough different combinations, the run stops and says
  how many there are.
  → [A `<switch>` in the group](./constructs/unique-values.md#a-switch-in-the-group-cuts-it-into-blocks)
- **`uniq` and `<distinct>` no longer let repeats through in silence.** A column with text beside its
  `<gen>` (`<data>x</data>`), or with `if=` on the `<gen>`, dropped out of the check. Now it takes
  part. A `<distinct>` around `<gen>`s without `name=` compared nothing; now it is the error `TDC343`.
  **What to do:** name those fields; a config without enough different values now says so.
  → [Unique values](./constructs/unique-values.md#top)
- **`<distinct>` repairs a repeat the same way on every engine.** Before, the in-memory engine picked
  the replacement differently from the streaming one. Values change in the rows that had a repeat.
  → [Different within a row](./constructs/unique-values.md#distinct--different-within-a-row)
- **An empty cell in `<distinct>` is not a value.** Before, two empty cells in a row counted as a
  repeat, and the share of blanks slipped: 28% instead of 60%. Now the share holds.
  → [How it works](./constructs/unique-values.md#how-it-works-and-the-details)
- **A date can be measured from any source.** Before, `of=` on a date from a record, a pool, a branch
  or a pack read the printed text: `format="DD.MM.YYYY"` stopped the run, and the time was lost. Now
  the distance is counted from the date itself, in any format.
  → [An interval](./generators/date.md#an-interval-a-date-measured-from-another-date)
- **Counters and large numbers are exact to the last digit.** `9.99` with a step of `0.50` used to
  reach `1.4900000000000002`; now it always has two decimals. Counters and ranges are exact up to 64
  bits. → [Fractional steps](./generators/counters.md#fractional-steps)
- **Math in formulas is accurate over the whole range.** `sin(1000000000)` was wrong in the eighth
  digit, and `zeta` and `lgamma` lost most of theirs near special points. Now every function is
  within 4 units of the last place, with one exception that the page names.
  → [Expressions](./reference/expressions.md#why-tdc-computes-its-own-transcendentals)
- **`noise_correlation` keeps the link it promises.** At `0.999`, rows 32 apart were linked at 0.50
  instead of 0.97.
  → [Noise that remembers](./generators/timeseries.md#noise-that-remembers--noise_correlation)
- **25 tax and personal numbers now carry the right check digit** (VAT for Ireland, Denmark and the
  Netherlands, the Canadian business number and others), and phone numbers for France, Germany and
  Ireland come only from the ranges set aside for films.
  → [National numbers](./reference/identifiers.md#national-tax-and-document-numbers)
- **`anomaly_flag` is `true` only where the value changed.** Before, it could stand beside a `0` that
  the spike does not move. `anomaly_factor="1"` now gets a warning, `TDC329`. ([#68](https://github.com/NickLiapin/tdcv2/issues/68))
  → [The ground-truth column](./guides/anomalies.md#the-ground-truth-column--anomaly_flag)

**Large runs**

- **More configs stream, with constant memory.** A share in any branch, `parent=` on any column, a
  pool reference with `parent=`, `uniq="true"` on a counter, and `<distinct>` with a `<mix>` or a
  `<switch>` inside. A counter with `uniq="true"` over 4 million rows used to need 1 GB; 64 MB is
  enough now.
  → [Which engine runs your config](./guides/large-outputs.md#which-engine-runs-your-config)
- **npm starts faster when many packs are installed.** Before, every worker read every file of every
  pack; now it reads the ones it needs. With 33,000 files, one row takes 0.6 s instead of 2.3, and
  200,000 rows on eleven workers take 1.1 s instead of 5.2. ([#59](https://github.com/NickLiapin/tdcv2/issues/59)) Java takes fewer workers on short
  runs and finishes sooner. ([#66](https://github.com/NickLiapin/tdcv2/issues/66))
  → [Parallelism — automatic](./guides/large-outputs.md#parallelism--automatic)

**Checks**

- **`check` names the engine that really runs the config.** Before, it named the wrong one for some
  forms of `uniq` and for a weighted choice in `advanced_regex`, and Python, Java and C# stopped with
  an error when they split such a run. Now it goes through. ([#67](https://github.com/NickLiapin/tdcv2/issues/67))
  → [`tdcv2 check`](./reference/cli.md#tdcv2-check)
- **`check` finds what used to stop the run.** A `<uniq>` group without enough values (`TDC341`), a list
  shorter than the run with `cycle="false"` (`TDC340`), an engine that cannot build the config
  (`TDC342`), `prev()` where there is no previous row (`TDC331`), and a broken pack, reported at the
  place that asks for it. → [`tdcv2 check`](./reference/cli.md#tdcv2-check)
- **A typo in a column name no longer passes in silence.** `Pirce` beside a column `Price` was printed
  as a word; now it is the warning `TDC330`. → [Values](./reference/expressions.md#values)
- **A name that a column reads is declared above it.** This covers `filter=`, a pack address with a
  column in it, and the `<data>` of a `<case>`. **What to do:** move the column it reads higher.
  → [The order rule](./pools/linking.md#the-order-rule)
- **`parent=` compares the value that was drawn, not the printed one.** `Kind.ALPHA` with `case="upper"`
  worked on one engine and gave an empty column on another. Write `Kind.alpha`; `check` warns about
  the old spelling (`TDC216`).
  → [Dependent sequences](./core-concepts/sequences.md#dependent-sequences-parent)
- **Date tokens from other tools are an error, not letters in the file.** `DD.MM.yyyy` used to print
  `28.11.yyyy` on every row. Now `TDC152` suggests `YYYY`. The same goes for `Do`, `Q`, `w` and other
  tokens from Moment, Java and .NET, and for `DDD`, which printed the day twice (`055`). ([#69](https://github.com/NickLiapin/tdcv2/issues/69))
  → [Formatting the output](./generators/date.md#formatting-the-output)
- **`true`, `false`, and nothing else.** `uniq="yes"` used to print repeats in silence; now it is the
  error `TDC289`. → [Errors](./reference/errors.md#top)
- **Pack parameters whose names the engine already uses are refused** (`count`, `parent`, `flag`,
  `repeat` and others): such a parameter never reached the pack. **What to do:** rename it.
  → [Parameters](./compute/overview.md#parameters)
- **Clearer messages.** For `and` and `or` in a condition, the error suggests `&&` and `||`. ([#71](https://github.com/NickLiapin/tdcv2/issues/71)) All
  five languages say when `--jobs` cannot help, and Java checks dates the way the others do. ([#72](https://github.com/NickLiapin/tdcv2/issues/72))
  `--help` explains that memory with `--jobs` depends on the config. ([#73](https://github.com/NickLiapin/tdcv2/issues/73))
  → [Errors](./reference/errors.md#top)

**Parquet, the editor and the Quick API**

- **Leading zeros stay in Parquet.** `0007` was written as the number `7`; now the column is text.
  **What to do:** if you want the number, write `type="int64"`.
  → [Where inference is skipped](./guides/typed-output-parquet.md#four-cases-where-inference-is-deliberately-skipped)
- **A column that can be empty becomes nullable by itself**, under a `<switch>` with no `<default>`, in
  a formula and in a list too. Before, the run stopped at the first empty cell.
  → [You can skip `type=`](./guides/typed-output-parquet.md#you-can-skip-type--tdc-infers-it)
- **Renaming in the editor changes the name everywhere**: in conditions, formulas, filters and pools,
  not only in `${{Name}}`. → [What you get](./getting-started/editor-support.md#what-you-get)
- **The Quick API in Java and Rust takes the long address** `country.usa.geo.city`, as the other three
  languages do. ([#58](https://github.com/NickLiapin/tdcv2/issues/58)) → [Quick API](./getting-started/quick-api.md#top)
- **In the docs** there is a new page, [Three engines](./core-concepts/engines.md#top), ([#60](https://github.com/NickLiapin/tdcv2/issues/60)) and the table
  of shapes that are computed in memory is now one complete table. ([#61](https://github.com/NickLiapin/tdcv2/issues/61))
- **Fixed:** `check` missed an error in the `renew=` condition; a distribution parameter could not read
  a per-row pool; `uniq="true"` on a counter with `step="0"` printed one number on every row (now
  `TDC218`); a spike rounded to zero printed `-0` in Java, C# and Rust; `parent=` inside a per-row pool
  compared the printed text; the language server's test no longer depends on `npx`. ([#62](https://github.com/NickLiapin/tdcv2/issues/62))

## 16 December 2026 — version 0.6.0

A short run is now the start of a long one, and `--jobs` streams instead of writing temp
files. **The values of almost every config change once, in this version**: the same config and
seed print different rows than they did in 0.5.3.

- **A row no longer depends on `count`.** Before, an exact share — `percent=`, a plain list, a
  weighted pack, `<mix>` — was laid out over the whole run, so changing `count` changed every
  row. Now, with the same seed, 1,000 rows are exactly the first 1,000 rows of a million.
  Shares are exact in every 100 rows for whole-number percents; a shorter run is a sample of
  them. `uniq` still depends on `count`, because it is laid out over the whole run.
  → [A long run starts with the short one](./core-concepts/determinism.md#a-long-run-starts-with-the-short-one)
- **`--jobs` writes no temp files.** Before, each worker wrote its share to disk and the parts
  were joined at the end. Now the rows come out in order as soon as they are made, with the same
  bytes, and Python, Java and C# split a run that prints to stdout too.
  → [Parallelism — automatic](./guides/large-outputs.md#parallelism--automatic)
- **An anomaly spikes only a plain decimal.** Before, an empty cell could become a flagged `0`
  and `0x10` came out as `0160`. Now only a number like `12` or `-3.50` is spiked; anything else
  stays as it is, with `anomaly_flag` false. → [How to enable](./guides/anomalies.md#how-to-enable)
- **`anomaly_flag` on a repeating column labels every element** (`true,false,false`), for text,
  pack and file lists as it already did for numbers.
  → [Missing, anomalies, and formatting act per element](./constructs/multiple-values.md#missing-anomalies-and-formatting-act-per-element)
- **A `row=` link under `parent=` or in a `<mix>` case reads the line of the output row**, so
  every field on the link comes from the same line on every engine.
  → [Keep a record together — the `row` key](./guides/files-and-csv.md#keep-a-record-together--the-row-key)
- **`repeat=` beside `read="quantile" sample="exact"`, or beside `row=`, is refused
  (`TDC328`).** Before, the run stopped halfway or ignored `repeat=`, depending on the engine.
  → [Errors](./reference/errors.md#top)
- **Fixed:** a pack whose whole body is one `<gen>` with shares printed `${{value}}`; a fixed
  `repeat=` with `order="sequential"` ignored `missing=`, `anomaly=` and `case=`; in Java, C#
  and Python a pack read under a second locale gave the first locale's values.

## 6 December 2026 — version 0.5.3

Faster runs for configs that check themselves and for large runs on npm, and a check that
Parquet files skipped. Configs
work unchanged, except the case in the second bullet.

- **A config with `<assert each>` uses every thread.** Before, a per-row assertion kept
  `--jobs` on one thread, so a large run took three to five times longer. Now the run is
  split, and a failure names the same row as on one thread. → [Every row — `each=`](./constructs/self-checking.md#every-row--each)
- **A Parquet file checks `<assert each>`.** Before, `-o out.parquet` wrote rows that broke the
  claim and exited 0. Now the run stops at the first failing row, as text output does. **What
  to do:** nothing, unless such a run wrote rows that broke its claim; it now fails and names
  the row. → [Every row — `each=`](./constructs/self-checking.md#every-row--each)
- **npm splits a large run from 100,000 rows, not 3,000,000.** Java, C# and Python already did.
  Before, a run of a million rows stayed on one thread in npm; on twelve cores it now takes
  about a quarter of the time, with the same bytes. → [Parallelism — automatic](./guides/large-outputs.md#parallelism--automatic)

## 5 December 2026 — version 0.5.2

New: a pool shared by a group of rows. `check` now catches several mistakes it used to let
through in silence, and all five packages report errors in the same words. Configs work
unchanged, except one case in the third bullet.

- **A pool for a group of rows: `per="Day"` and `renew=`.** Before, a pool belonged to the
  whole run or to one row, so the doctors on duty on a given day had no form. Now `per="Day"`
  gives every row of one day the same table, and `renew="Event == 'restock'"` starts a new one
  when something happens. → [A pool for a group of rows](./pools/per-group.md#top)
- **Every package streams to stdout.** Before, the Rust, Java, C# and Python packages built the
  whole output in memory when there was no `-o`, so `tdcv2 big.tdc | gzip` could run out of
  memory. Now they write row by row, like into a file. → [Practical rules](./guides/large-outputs.md#practical-rules)
- **`parent=` works on a sequence with `if=` branches.** Before, it was ignored, and a branch
  without a condition filled rows outside the parent too. Now those rows stay empty. **What to
  do:** nothing, unless a branch could fire outside the parent's rows; then those rows are now
  empty. → [A sequence with `if=` branches under a parent](./guides/hierarchical-dependencies.md#a-sequence-with-if-branches-under-a-parent)
- **A `<data name="…">` beside `if=` branches is a constant field.** Before, it was dropped.
  Now `${{T.source}}` reads it on every row. A `<data>` without a name there is refused
  (`TDC327`), and so is a `name=` on a branch (`TDC015`). → [A conditional sequence](./core-concepts/sequences.md#a-conditional-sequence)
- **`check` warns about `${{…}}` in a sequence's `<data>` (`TDC326`).** There it is printed as
  written, braces included. → [A composed sequence](./core-concepts/sequences.md#a-composed-sequence)
- **Named fields beside text: the text is the value.** Before, `check` refused such a sequence
  as a parent while the engine gave it a value. Now it may be a parent. An empty `<data/>` adds
  nothing. → [A composed sequence](./core-concepts/sequences.md#a-composed-sequence)
- **A run says when a `<uniq>` group is too tight for engine 3.** Before, it moved to the
  in-memory engine without a word. Now it prints one `note:` line. → [Which engine runs your config](./guides/large-outputs.md#which-engine-runs-your-config)
- **A formula or a date offset under a `<switch>` or `<mix>` parent streams.** Before, it sent
  the config to engine 3. → [Parent dependencies in the stream](./guides/large-outputs.md#parent-dependencies-in-the-stream)
- **All five packages report the same errors, in the same words and order.** Before, a
  suggestion could be missing in one package or a list sorted another way. →
  [Errors](./reference/errors.md#top)
- **`if="Lines._length > 0"` on a line is accepted.** Before, it was refused with `TDC215`. →
  [Reading the pool from the row](./pools/per-row.md#reading-the-pool-from-the-row)

## 3 December 2026 — version 0.5.1

New: a pool built again for every row, and date offsets that stream. One change needs a look
on your side: with the same seed, four constructs now draw different values (see the second
bullet). Configs work unchanged.

- **A pool for every row: `<pool per="row">`.** Before, a pool was built once for the whole
  run, so a record could not own a list of records — an order's lines, a patient's visits. Two
  `repeat=` columns beside each other also fell out of step. Now `per="row"` builds the pool
  again for every row, with that row's own number of members: `count="3"`, `count="1..4"`, or
  a column. The row prints its members with `<line each>`, reads a field as a list
  (`${{Lines.qty}}`) and counts them with `${{Lines._length}}`. A member can read the columns
  of its own row. → [A pool for every row](./pools/per-row.md#top)
- **With the same seed, four constructs draw new values, once.** These four:
  - a date offset with a ranged `plus=`;
  - a template whose address reads another column (`person.${{G}}.firstName`);
  - `uniq="true"` on a simple column;
  - a file `row=` link.

  Before, they shared one stream of random numbers in declaration order. Adding a ranged
  offset above any of them moved its values, and the in-memory engine printed a plain `row=`
  link differently from the other two. Now each draws from a stream of its own. Ranges, shares
  and uniqueness are unchanged. **What to do:** if you keep expected files for these columns,
  regenerate them once. → [Which engine runs your config](./guides/large-outputs.md#which-engine-runs-your-config)
- **A date offset and a template that reads another column stream.** Before, either one sent
  the whole config to the in-memory engine, whose memory grows with the row count, so a chain
  of dates stopped at a few million rows. Now each reads only its own row, runs on the
  streaming engine in bounded memory, and `--jobs` splits it. →
  [The offset reads the value, not the printed text](./generators/date.md#the-offset-reads-the-value-not-the-printed-text)
- **List functions read a list column directly.** Before, a `repeat=` column reached an
  expression as its joined text: `sum(Prices)` added up one string, `count(Prices)` was 1, and
  `at(Prices, 0)` was `TDC260`. Now `sum`, `count`, `at`, `min`, `max` and the other list
  functions read its elements, with no `split()`. `len(Prices)` still counts characters. →
  [Lists inside one row](./reference/expressions.md#lists-inside-one-row)
- **`uniq="true"` on a pool reference inside a pool.** Before, it was refused. Now the
  references take different records: no order holds one product twice. →
  [No member twice](./pools/per-row.md#no-member-twice-uniq-on-a-reference)
- **A date offset measured from a walked axis keeps its time.** Before, the Rust, Java and C#
  packages measured from the axis's printed text, so a source printed as `YYYY-MM-DD` put every
  offset at midnight. Now all five measure from the date itself. `local=` on an offset now
  chooses its language; before, it was ignored. →
  [The offset reads the value, not the printed text](./generators/date.md#the-offset-reads-the-value-not-the-printed-text)
- **A date outside the years 1 to 9999 stops the run.** Before, an offset past either edge
  printed `0000-12-02` or `10002-06-10`, and the C# package stopped on a .NET message. Now an
  offset that leaves those years is refused with its column and row. A walk with no end is
  refused with its `from=` and `step=`, and a bound in year 0 is `TDC151`. →
  [`plus` — the distance](./generators/date.md#plus--the-distance)
- **A run-time error inside `<compute>` names its column and row**, as in
  `compute ("Total") on row 2: <at>: index 1 is out of range`. Before, only the second half
  was printed. → [Compute](./compute/overview.md#top)
- **`repeat=` on a pool reference or a derived column explains itself (`TDC015`).** Before,
  the note talked about masks. `mask=`, `repeat=` and the other wrappers on a `formula` are now
  refused in all five; before, three packages ignored them. →
  [Errors](./reference/errors.md#top)

## 25 November 2026 — version 0.5.0

One change needs work on your side: a service that checks the `secret=` signature has to sign
two more values. That is why the version is 0.5.0. Configs run unchanged, unless a `src=`
contains `..` (see below).

- **The `secret=` signature now includes the request's method and path.** Before, it covered
  the timestamp, the seed, the row numbers and the body, but not the address the request was
  sent to. If several endpoints of one service shared a secret, a request signed for `/a`
  also passed the check at `/b`. Now the method and the path come first in the signed text, so
  a signature is valid only at the path it was made for. **What to change:** in your service,
  sign `method \n path \n timestamp \n seed \n count \n offset \n total \n body`. The method
  is always `POST`. The path is the path and query exactly as they arrived (`req.url` in
  Node). Until you change it, the service answers every request from TDC 0.5 with 401. →
  [Proving the request came from TDC](./generators/http.md#proving-the-request-came-from-tdc)
- **The path reaches the service in the same form from every package.** Before, each
  package's HTTP library rewrote the path in its own way. The C# package turned `%7e` into `~`,
  and the npm package turned `'` into `%27` and dropped an empty `?`. So one `src=` could
  arrive in different forms. Now TDC writes the path in one form before sending it: a space
  becomes `%20`, `%7e` becomes `~`, `'` becomes `%27`, and an empty `?` is dropped. →
  [Proving the request came from TDC](./generators/http.md#proving-the-request-came-from-tdc)
- **A `src=` with a `.` or `..` segment, or with a backslash before the path, is an error,
  `TDC066`.** Before, `src="https://svc.example.com/a/../b"` reached the service as `/a/../b`
  from some packages and as `/b` from others, and some libraries read a `\` as `/`. Now the
  path is signed, so it has to arrive exactly as TDC signed it, and TDC refuses these forms
  rather than guess. Write the path the service serves: `https://svc.example.com/b`. →
  [Proving the request came from TDC](./generators/http.md#proving-the-request-came-from-tdc)
- **The npm package needs Node.js 22.22.2 or newer, or 24.15 or newer.** Before, Node 20 was
  supported too. Node 20 stopped getting security fixes on April 30, 2026, and a library that
  `tdcv2 init` uses already requires the newer versions. Upgrade Node before you upgrade
  TDC. The Python, Java, C# and Rust packages are not affected. →
  [Installation](./getting-started/installation.md#top)
- **A column that `http` sends to the service through `in=` is generated once per row.**
  Before, each of its values was generated twice: once for the request and once for the row
  that prints it. Both times gave the same value, so the output does not change. The run is
  faster: 200,000 hashed rows take 7.5 s instead of 12.2 s in Python. →
  [The `http` generator](./generators/http.md#top)

## 19 November 2026 — version 0.4.1

Bug fixes and a faster streaming engine. A config that worked needs no change. A few configs
that used to produce wrong data without a word now stop with an error that says what to fix.

- **`parent=` works on a `formula` and on a date measured from another date.** Before, it was
  ignored on both. A formula under `parent="Status.paid"` filled every row, not only the paid
  ones, and a `stat` count over it counted every row. Now the rows the parent skips are empty,
  as in any other column. On a `running` total, a `stat` or a formula that reads `prev()`,
  `parent=` is now an error, `TDC315`. These read the rows around the current one, so it is
  unclear which rows the filter should drop. Put `parent=` on the column they read instead. →
  [An empty source makes an empty answer](./generators/formula.md#an-empty-source-makes-an-empty-answer)
- **`stat` with `sum`, `min` or `max` skips empty cells.** Before, if the last cell of the
  column was empty, for example blanked by `missing=`, the result was empty on every row. Now
  the empty cells are skipped, and the result is computed over the others. →
  [`stat`](./generators/stat.md#top)
- **An unknown escape in `regex` is an error.** Before, TDC dropped the backslash and printed
  the letter: `\bINV-\d{6}\b`, copied from a validator, printed `bINV-123456b`. Now `\b`,
  `\B`, `\A`, `\Z`, `\z`, `\G` and any other unknown backslash-letter are `TDC097` (`TDC130` in
  `advanced_regex`). The first six check what surrounds a match, and a generated value has
  nothing around it. `\xHH` and `\uHHHH` now give the character with that code; before,
  `\x41` printed `x41`. → [Escaping](./generators/regex.md#escaping)
- **`parent=`, `of=` and a formula can read the `flag=` column of a `<mix>`.** Before, the
  npm package allowed it and the other four packages refused it with `TDC035` or `TDC240`, so
  one config passed `check` in one language and failed in the rest. Now all five allow it. →
  [Marking outliers with `flag`](./constructs/mix.md#marking-outliers-with-flag)
- **Distributions and `timeseries` print the same digits in every package.** Before, with many
  decimals, such as `lognormal` with `decimals="10"`, the packages could differ in the last
  digits, because each one used its own platform's math functions. Now all five compute the
  same way. At the usual 2–4 decimals nothing changed. →
  [Statistical distributions](./guides/statistical-distributions.md#top)
- **A value that rounds to zero prints `0.00`, not `-0.00`.** Before, `-0.001` with
  `decimals="2"` printed `-0.00` in four packages and `0.00` in Java. →
  [`decimals`](./generators/number.md#decimals--a-fractional-column)
- **`decimals=` on a `number` range or a `timeseries` must be a whole number from 0 to 10,
  `TDC316`.** Before, a larger value such as `decimals="17"` stopped the run in three packages
  and printed meaningless trailing digits in the other two. →
  [`decimals`](./generators/number.md#decimals--a-fractional-column)
- **Russian `MMM` after a day uses the form for dates:** `15 мая`, `15 июн.`. Before, four
  months used the standalone form, so `15 май` stood beside `15 янв.`. →
  [Formatting the output](./generators/date.md#formatting-the-output)
- **`<pad>` counts characters, and case changes agree in every package.** Before, in the npm
  package `<pad>` counted an emoji as two characters, so `😀ab` padded to 8 got one fill
  character too few. The C# package changed the case of some letters differently from the
  other four: a final `Σ` became `σ` instead of `ς`. →
  [`<pad>`](./compute/strings.md#pad--pad-on-the-left-to-a-fixed-width)
- **The streaming engine is two to three times faster** on `regex`, `advanced_regex` and
  `number` columns. Before, it parsed the pattern or the range again for every row, and a
  column read twice in one row was generated twice. The output is the same, byte for byte. →
  [Performance](./guides/performance.md#top)
- **Python's command line uses every processor core on a large run, without `--jobs`.**
  Before, it ran on one core unless you passed `--jobs`, while the other four packages split a
  large run by themselves. A config that calls a service still runs as one process. The npm
  package now starts fewer workers on a machine with little memory: it used to count about
  120 MB per worker, but a worker on a long run holds about 600 MB, so a large run could use up
  the memory. The Rust package always runs on one thread and ignores `--jobs`; the docs used to
  say otherwise. → [Parallelism — automatic](./guides/large-outputs.md#parallelism--automatic)

## 9 November 2026 — version 0.4.0

The `http` generator now works at any size. If you wrote a service for it, the second and
third items below need a change on the service's side, which is why the version is 0.4.0.

- **`http` sends a column in batches.** One request carries `batch=` rows, 10,000 by default,
  and rows are written as the answers arrive. The whole column used to go in one request, and
  a run stopped at about a million rows. A gigabyte of hashed rows now runs in every package.
  `parallel=` puts several batches on the wire at once. A value for either that is not a whole
  number above zero is `TDC313`. →
  [Batches](./generators/http.md#batches-one-request-per-ten-thousand-rows)
- **A service called without `in=` must send `X-TDC-Offset` back.** Before, a run sent one
  request, so there was nothing to number. Now each request says which rows it covers:
  `X-TDC-Offset` is the first row of the batch, and `X-TDC-Total` is the number of rows in the
  run. A service called without `in=` makes each value from its row number, so it has to
  return the offset it received in a response header of the same name. Without it, a run
  longer than one batch stops, because the service would answer every batch with rows 0, 1,
  2… again. A service that receives an `in=` column needs no change. →
  [The contract](./generators/http.md#the-contract-your-service-implements)
- **The `secret=` signature includes the offset and the total.** Before, it covered the
  timestamp, the seed, the row count and the body. Now it also covers which rows a request is
  for, so nobody can change the row numbers of a signed request. **What to change:** a service
  that checks signatures signs `timestamp \n seed \n count \n offset \n total \n body`. →
  [Proving the request came from TDC](./generators/http.md#proving-the-request-came-from-tdc)
- **A column that reads an `http` answer gets the answer.** `if="Hash == ''"`, a `<switch>` on
  the answer, or a line that prints it used to see an empty string. A call inside a `<mix>` or
  `<switch>` case, an `if=` branch, or a compound's field used to print an empty cell; it prints
  the answer now. `parent=` on an `http` sequence used to be ignored; it now blanks the rows the
  parent leaves empty. → [The `http` generator](./generators/http.md#top)
- **An `http` column cannot be a member of `<uniq>` or `<distinct>`, `TDC314`.** A `<uniq>`
  group moved answers between rows, so a hash could land beside another row's password. Put the
  group around the columns the service reads, and the `http` column follows them. →
  [What it does not promise](./generators/http.md#what-it-does-not-promise)
- **`uniq="true"` on an `http` sequence checks the answers.** It used to be refused with
  `TDC218`. The run reads every answer before it writes the first row, and stops at the first
  repeat, naming both rows. →
  [What it does not promise](./generators/http.md#what-it-does-not-promise)
- **In TypeScript, `toString()` and `writeFile()` work with `http`.** They used to throw and
  point you to `toStringAsync()`, which stays for older code. `usesHttp()` in TypeScript, Python,
  and Java now finds a service called from a case or a branch. →
  [Terminal methods](./bindings/typescript.md#terminal-methods)
- **The plugin for AI agents is 0.4.0 too, and runs this engine.** From this release its first
  two numbers follow the engine: plugin 0.4.x works with TDC 0.4.y. →
  [Versions](./ai-agents/overview.md#versions)

---

**[Contents](./README.md#top)** · Next: [What's new: earlier versions](./whats-new-archive.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/whats-new)**
