<a name="top"></a>

**English** · [Русский](./ru/whats-new.md#top) · [Español](./es/whats-new.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/whats-new)**

← Previous: [Introduction](./intro.md#top) · **[Contents](./README.md#top)** · Next: [Installation](./getting-started/installation.md#top) →

---

# What's new

What changed in TDC that you can see — a new command or flag, a new check, something that
now works differently — newest first, each with a link to where the docs explain it now.
Changes inside the engine that alter nothing you write or read are left out; every change is
in the [changelog](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md).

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
  part. **What to do:** nothing, but a config without enough different values now says so.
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
  tokens from Moment, Java and .NET. ([#69](https://github.com/NickLiapin/tdcv2/issues/69))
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

## 4 November 2026 — version 0.3.7

- **A value can be written in single quotes.** `value='say "hi"'` holds a `"` exactly as
  written. Nothing inside a value is escaped, so the other kind of quote is how you write one.
  It works in every tag, and `tdcv2 format` keeps the quotes you chose. →
  [Writing a value](./reference/attributes.md#writing-a-value)
- **Parquet types a field by the field it reads.** `${{Dept.id}}`, read through a pool, comes
  out as the `int64` its `increment` makes, not as text. So does a compound sequence's field,
  such as `${{Address.zip}}`. →
  [You can skip `type=`](./guides/typed-output-parquet.md#you-can-skip-type--tdc-infers-it)
- **A Parquet column the config may leave empty is nullable.** A `parent=`, or a `<gen if>`
  with no fallback branch, used to stop the run at the first empty row. Those rows are `null`
  now. → [You can skip `type=`](./guides/typed-output-parquet.md#you-can-skip-type--tdc-infers-it)
- **`missing_as` keeps a Parquet column as text**, because the word it prints is what the cell
  holds. →
  [Three cases where inference is skipped](./guides/typed-output-parquet.md#four-cases-where-inference-is-deliberately-skipped)
- **A `timeseries` or `pattern` inside a `<mix>` case or under `parent=` keeps the run's time
  axis.** Before, the series was read at a shuffled position, so a smooth wave inside
  `<mix percent="99,1">` came out scrambled, even on the rows where the first case was chosen.
  Now row 7 reads the series at position 7, whichever case produced it. A rare second case
  only leaves gaps in the wave. →
  [`timeseries` details](./generators/timeseries.md#details)
- **The memory warning for `uniq` inside a `<pool>` counts the pool's records.** Before,
  `TDC299` used the run's `count`. A pool of 1,000 records with a `uniq` field warned about
  48 MB on a 200,000-row run, although the pool holds only its 1,000 records. Now the pool's own
  `count` decides. →
  [`TDC299`](./reference/errors.md#formatting-and-modifiers)
- **`if=` or `default=` on a `<case>` is an error in every package**, `TDC128`. Neither was ever
  read — a `<mix>` deals cases by share, a `<switch>` by the `is=` key — and the Python, Rust,
  Java and C# packages accepted them in silence. → [`TDC128`](./reference/errors.md#generators)
- **`tdcv2 big.tdc | head` ends quietly** in the TypeScript and Python packages. They used to
  print an EPIPE error and exit 1 when `head` closed the pipe; they now exit 0, as the other
  three did. → [Exit codes](./reference/cli.md#exit-codes)

## 25 October 2026 — version 0.3.6

- **`<line each="Pool">` prints a pool record by record.** One line per record, every field read
  as `${{Pool.field}}`, so a lookup table comes out of the same config as the rows that point at
  it. The positions `Pool._first`, `Pool._last` and `Pool._item` count the lines actually
  printed, which is what puts a comma between JSON objects and not after the last one. →
  [A whole pool, record by record](./constructs/relational-tables.md#a-whole-pool-record-by-record)
- **`<group>` keeps several lines together.** `<group each="Depts">` prints its lines once per
  department, and a group inside it prints that department's doctors — a nested JSON document from
  one config. Without `each`, its `if=` keeps or drops all its lines at once. →
  [Several lines per element](./constructs/relational-tables.md#several-lines-per-element-group)
- **The `json` filter.** `${{Name | json}}` writes a JSON string with the escaping done, or `null`
  for an empty value; `${{Tags | json:;}}` writes a list as a JSON array. A list printed without
  its separator gets a warning, `TDC312`. →
  [`json`](./guides/masks-and-case.md#json--a-complete-json-value)
- **`plus=` reads the distance from a column.** `<gen type="date" of="Start" plus="Length m">`
  ends each appointment its own length after it starts. →
  [A distance read from another column](./generators/date.md#a-distance-read-from-another-column)
- **The `if=` of an `each` line decides element by element.** `<line each="Orders" if="Orders >
  5000">` prints the large orders only; it used to keep or drop the whole line. →
  [What's visible inside an `each` line](./constructs/relational-tables.md#whats-visible-inside-an-each-line)
- **Fixture lines are checked, and their `if=` is read.** A misspelled `${{Name}}` in `<before>`
  is an error in `check` instead of reaching the file as written. →
  [Fixtures](./core-concepts/output-formatting.md#fixtures--text-around-the-records)
- **Health identifiers with real check digits:** the US NPI, Germany's KVNR and LANR, France's
  RPPS and FINESS, Brazil's CNS. →
  [National tax and document numbers](./reference/identifiers.md#national-tax-and-document-numbers)
- **US and Canadian phone numbers use every area code in service**, with 555-0100 to 555-0199,
  the line numbers reserved for fiction. Every US number used to start `+1 202 555`. →
  [Phone numbers](./reference/identifiers.md#phone-numbers)
- **The pack registry holds 295 bundles.** Traditional Chinese, Uzbek, Montenegrin,
  Breton, Sindhi, four more languages and 46 countries can be downloaded now, and `tdcv2 pack list` names countries as
  names: United States, not "Usa". → [`pack list`](./data-packs/installing-packs.md#pack-list--see-the-catalog)
- **Rust and C#:** a pack whose `<valid>` check rejects a value now redraws it the way the other
  three do. Before, these two packages could draw the same rejected value again on every retry,
  so the pack either failed or produced different values than in the other three. Eleven
  shipped packs were affected, the ISO 6346 container code and Slovenian postal codes among
  them. → [`<valid>`](./compute/conditionals.md#valid--reject-and-retry)
- **AI agents.** Claude Code, Codex, Cursor, VS Code and Gemini CLI can write and run TDC configs
  for you, through a skill and an MCP server. → [AI Agents](./ai-agents/overview.md#top)

## 17 October 2026 — version 0.3.5

- **`check` says which engine will run the config, and why.** A second line after "is valid",
  such as `runs on engine 1 (in memory): uniq="true" on "Code"` — that is where the run's memory
  goes. `--brief` leaves it out. → [`tdcv2 check`](./reference/cli.md#tdcv2-check)
- **`--engine 3` says when engine 1 runs the config instead.** Engine 3 cannot build a running
  total, a statistic or a `uniq="true"` column. Before, on such a config it handed the run to
  the in-memory engine 1 without a word, so if you measured memory, you measured engine 1
  without knowing it. Now it prints a note. →
  [Which engine runs your config](./guides/large-outputs.md#which-engine-runs-your-config)
- **Fixed: a lookup or a formula that reads a column of a `<uniq>` group gets its final
  value.** Before, it got the value from before the group rearranged its columns, so a printed
  day and the day looked up from it disagreed on almost every row. →
  [`<uniq>` — across separate sequences](./constructs/unique-values.md#uniq--across-separate-sequences)
- **Fixed: `<assert>` and `if=` read a field two or more pools deep**, such as
  `D.room.dept.dep_id`. → [How deep can it go](./pools/linking.md#how-deep-can-it-go)
- **Fixed: a filter inside a pool reads the fields beside it.** `filter="dept_no == want"`, with
  `want` a field of the same pool, was refused as a filter that can never match. →
  [What a name means inside `filter`](./pools/filter.md#what-a-name-means-inside-filter)
- **Fixed: every element of a `repeat=` is its own draw.** A repeated e-mail address no longer
  repeats one domain, and a distribution whose parameter names another column reads each row's
  own value. → [Multiple values in a cell](./constructs/multiple-values.md#top)
- **Fixed: February 29 stays February 29.** In the npm package a date bounded by or measured from
  2024-02-29 came out as March 1. →
  [A random date in a range](./generators/date.md#a-random-date-in-a-range)
- **Python, Rust, Java and C#:** a `<switch>` on a field of a pool record, a date measured from
  one, and `repeat=` inside a `<switch>` branch or a `<mix>` case work as they do in the npm
  package. → [Two names, one dot](./pools/overview.md#two-names-one-dot)

## 16 October 2026 — version 0.3.4

- **`init` can leave the examples out.** `tdcv2 init --yes --no-examples` writes the config
  and the pack folder and nothing else — for a script or an AI agent that sets up a project on
  someone's behalf. → [`--no-examples`](./data-packs/installing-packs.md#--no-examples--the-config-and-nothing-else)
- **`check` warns about three mistakes that used to pass in silence.** Each one ran without a
  word and gave the wrong data:
  - no `seed=` on `<env>`: every run draws a different file →
    [`seed`](./core-concepts/configuration.md#seed)
  - `mm` in a date format is minutes, so `YYYY-mm-DD` printed month `00`; the month is `MM` →
    [Formatting the output](./generators/date.md#formatting-the-output)
  - `&quot;` or another XML entity in `<data>` is printed as written →
    [`<data>` — raw text](./core-concepts/output-formatting.md#data--raw-text)

  They are warnings: `check` still exits with 0. A run given `--seed` has nothing to warn about,
  and a run without one prints the seed it drew instead. → [`tdcv2 check`](./reference/cli.md#tdcv2-check),
  codes `TDC309`–`TDC311` in the [diagnostics reference](./reference/errors.md#top)
- **A date measured from another date has its format checked.** `format="YYY"` on a date with
  `of=`/`plus=` printed `25Y` on every row; `check` now refuses it, as it does for any other
  date. → [A date measured from another date](./generators/date.md#an-interval-a-date-measured-from-another-date)
- **npm package: `init --locale` with no value is refused.** It used to write an `en` config
  without a word; the other four implementations already refused it. →
  [`--locale`](./data-packs/installing-packs.md#--locale-loc--pick-the-default-locale)

## 29 September 2026 — version 0.3.3

New: unique values from a `regex` or `advanced_regex` pattern. A few configs that used to pass
`check` and then fail at run time are now refused by `check` itself. If your program reads the
output of `check --brief`, see the seventh bullet.

- **`uniq="true"` works with a `regex` or `advanced_regex` pattern.** Before, such a column was
  refused as "its values cannot be enumerated." Now TDC counts how many different strings the
  pattern can make: `[A-Z]{2}-[0-9]{4}` makes 26² · 10⁴ = 6,760,000. A request for more rows
  than that is refused before generation, and the error names both numbers. In
  `advanced_regex`, the shares stay exact: with `(?%{60:77;40:78})[A-Z]{2}[0-9]{3}`, exactly 60%
  of the values start with `77`, and no two values are the same. A share that cannot make
  enough different strings is refused with its percentage and both numbers. →
  [Unique values in `regex`](./generators/regex.md#unique-values--uniqtrue),
  [in `advanced_regex`](./generators/advanced-regex.md#unique-values--uniqtrue)
- **`formula` and a date measured from another date work in a branch.** Before, a date with
  `of=` and `plus=` inside a `<case>` lost both attributes without a word and drew a random
  date instead. `formula`, `running`, and `stat` there stopped the run with
  `not yet supported`, although `check` had passed the config, and
  `<gen if="…" type="formula">` was refused with `TDC295`. Now `formula` and a date offset
  work in a `<case>`, in an `if=` branch, and in the fallback branch after them. Only the rows
  the branch gets are computed: `Y / X` in a branch that never sees `X = 0` no longer stops the
  run with a division by zero.
  `running`, `stat`, and a formula with `prev()` must be a `<sequence>` of their own, and a
  derived column cannot be a part of a composed sequence or a field of a compound one
  (`TDC295`). A pool reference outside a `<sequence>` of its own is `TDC268`; before, as the
  fallback branch or as a part of a composed sequence, it printed `${{Ref.field}}` as text. →
  [`formula` in a branch](./generators/formula.md#in-a-branch),
  [A date in a branch](./generators/date.md#in-a-branch)
- **A run that fails leaves the output file intact.** Before, with `-o out.csv`, a failed run
  erased the contents of the existing `out.csv` (in one package, it deleted the file), and if
  there was no file, it left an empty one that looked like success. Now the output is written
  to `out.csv.partial` and becomes `out.csv` only when the run finishes. On a failure, the
  previous file stays the same, byte for byte. Parquet and `--jobs` work the same way. →
  [Options](./reference/cli.md#options)
- **`tdcv2 pack` goes through the proxy that the environment names.** Before, behind a proxy —
  on a corporate network or a CI runner — `pack add` went to the registry directly and failed:
  the npm package with `fetch failed`, the Java package with `(null)`, even though npm and
  curl worked on the same machine. Now all five packages follow the rule that curl and npm
  use: `https_proxy`/`HTTPS_PROXY` (`http_proxy`/`HTTP_PROXY` for an `http` address), then
  `all_proxy`/`ALL_PROXY`, except the hosts in `no_proxy`/`NO_PROXY`. An error names the
  address, the proxy, and the variable the proxy came from. →
  [Behind a proxy](./data-packs/installing-packs.md#behind-a-proxy)
- **`check` is stricter about `<compute>`.** Before, a misspelled attribute passed in silence
  and changed the output: `<join sep="-">` gives `a-b-c`, but `<join seperator="-">` gave
  `abc`. Now it is `TDC015`, with the nearest real name, as on `<gen>`. A second value in a
  slot used to replace the first in silence: `<result><str v="a"/><str v="b"/></result>`
  printed `b`. Now it is `TDC189`. Several more shapes passed `check` and then stopped the run
  with a message that had no line and no code: an empty slot, an empty `<test>`, a `<when>`
  outside `<choose>`, and others. They are now refused before the run (`TDC180`, `TDC181`,
  `TDC183`, `TDC187`). → [`<compute>`](./reference/errors.md#compute)
- **`check` refuses a `uniq="true"` that the run would refuse (`TDC218`).** A unique value is
  drawn without replacement, and that needs a list of every possible value up front. Before,
  `check` passed such a config, and the run failed. The most common case is a unique email
  from the `common.internet.email` pack, which composes each address. Also refused are a
  built-in date template, a date range, a `timeseries`, a text list with `percent=`, and a
  `number` that is not a plain integer range. The hint shows the way out: build the value
  around a counter. →
  [`uniq` — the combination never repeats](./constructs/unique-values.md#uniq--the-combination-never-repeats)
- **`check --brief` counts columns from 1 and keeps the "did you mean" hint.** Before, the brief line
  counted the column from 0 while the full report counted from 1, and the brief line dropped
  the nearest name. Now the line looks like this:
  `CODE line:col message :: hint :: help: did you mean "…"?`. **What to do:** if your program
  added one to the column itself, remove that. → [`tdcv2 check`](./reference/cli.md#tdcv2-check)
- **Fixed:** `stat` with `mean`, `median`, or `stddev` over a column of words printed `NaN` on
  every row and exited with 0. It is now refused, with the column's name and the first cell
  that is not a number (`count` still counts any cell). In four of the five packages,
  `toArray`, `toColumns`, `iterate`, and `getAt` handed back rows that failed `<assert each>`.
  They now refuse, with the same message as the text output.

## 22 September 2026 — version 0.3.2

- **`dotnet tool install --global Tdcv2.Cli` installs a command that starts.** Before, the
  command was built for .NET 6 and did not start without .NET 6: on a machine with only .NET 8
  or 9, `tdcv2` answered "You must install or update .NET to run this application." Support
  for .NET 6 ended in November 2024, so this affected most machines. Now the command runs on
  whichever newer version of .NET is installed. The `Tdcv2` library was not affected. →
  [Installation](./getting-started/installation.md#top)

## 21 September 2026 — version 0.3.1

New: a check on every row, missing values that depend on the data, named groups in patterns,
and a `MAP` column in Parquet. A config where the condition on a `<gen>` reads a column
declared below it is now refused; see the last bullet.

- **`<assert each="…">` checks every row.** Before, `<assert>` had only `that=`: a condition
  about the whole run, read once. That is why `that="Amount > 0"` was refused: it would have
  checked one row. Now `each="Amount > 0"` is checked on every row, in the same language as
  `if=`, and it needs no `stat` column. The run stops at the first row that fails and names
  that row and its value: `assert failed on row 16: a fee is never negative`. `that=` and
  `each=` on one tag are an error, `TDC306`. In this version, such a config ran on one thread
  even with `--jobs`; since 0.5.3, it is split across threads. →
  [Every row — `each=`](./constructs/self-checking.md#every-row--each)
- **`missing_when=` decides which rows can go missing.** Before, `missing="p"` blanked values
  with no link to the rest of the data. Now a `missing_when` condition, written in the
  language of `if=`, picks the rows that may go missing at all, and `missing=` sets how often
  they do. With `missing_when="Age < 30"`, a gap depends on another column; with
  `missing_when="_value > 150000"`, it depends on the value itself. `_value` is the value
  after `anomaly=`. An empty condition, a condition without `missing=`, and `missing_when` on a
  column with `repeat=` are an error, `TDC303`. →
  [Which rows may go missing — `missing_when`](./guides/missing-data.md#which-rows-may-go-missing--missing_when)
- **`timeseries`: several seasons at once, and noise with a memory.** `period`, `amplitude`,
  and `peak_at` take a list, one value per wave, and the waves add up: `period="7,365"
  amplitude="120,400" peak_at="5,182"` is a weekly season and a yearly one in one column. A
  single wave prints as before, byte for byte. Before, the noise was independent;
  `noise_correlation="0.9"` makes it "sticky": a high value is more often followed by another
  high one. Lists of different lengths, or a `0` among several periods, are `TDC304`; a
  correlation outside −1..1 or without `noise=` is `TDC305`. →
  [Several seasons at once](./generators/timeseries.md#several-seasons-at-once),
  [Noise that remembers — `noise_correlation`](./generators/timeseries.md#noise-that-remembers--noise_correlation)
- **Named groups and conditionals in `regex` and `advanced_regex`.** Before, a pattern could
  repeat a group with `\1` but could not depend on it, and a separator that belongs to an
  optional part took two configs or a `<switch>`. Now, in `regex`, `(?<name>…)` names a group,
  `\k<name>` repeats it, and `(?(name)yes|no)` chooses by whether the group produced anything:
  `(?<area>0[1-9]{2})?(?(area)-|8 )[0-9]{4}`. In `advanced_regex`, the conditional `(?if{…})`
  reads a weighted choice: `(?<sex>(?%{50:male;50:female}))/(?if{sex=male:Mr;sex=female:Ms})`,
  and the shares of the choice stay exact. Two groups under one name, nested ones included,
  are an error (`TDC097` in `regex`, `TDC130` in `advanced_regex`), and so is a reference to a
  group declared later in the pattern. Before, `advanced_regex` printed `\k<name>` as text:
  `(?<a>[A-Z]{2})-\k<a>` gave `RI-k<a>`. Now it repeats the group, as `regex` does. →
  [Named groups](./generators/regex.md#named-groups--name),
  [Making one part follow another](./generators/advanced-regex.md#making-one-part-follow-another--if)
- **`number` takes a single number and a list of numbers.** Before, `number` knew only
  ranges, and "always 50" had to be written as `<gen type="text" value="50"/>`. Now
  `value="45"`, `value="10,20,35"`, and a mix such as `value="0,10..20,99"` work. Leading zeros
  set the width, as in a range: `value="007"` is three characters. This matters for
  `anomaly=`: in the text list `hello,50,error,20`, only the numbers can be spiked, so
  `anomaly="0.5"` spiked 25.7% of the rows. In `number`, every value is a number, and the
  declared share matches the result. Configs with ranges give the same output as before. →
  [One number, or a few](./generators/number.md#one-number-or-a-few)
- **`repeat=` with `order="sequential"`: several values in order in one row.** Before, this
  combination was refused (`TDC254`). Now each row takes the next N values, and the walk
  continues from one row to the next. `value="created,paid,shipped,delivered" repeat="4"
  order="sequential"` gives the whole list on every row, and `value="a,b,c" repeat="2"` gives
  `a,b`, then `c,a`, then `b,c`. With `repeat="1"`, the column is the same as with
  `order="sequential"` alone. Still refused are a range such as `repeat="2..5"` and a date with
  `order="sequential"` and `repeat=` (`TDC254`); `distinct="true"` beside them is a new error,
  `TDC307`. →
  [Several values per row — `repeat="N"`](./generators/overview.md#several-values-per-row--repeatn)
- **Parquet writes a `MAP` column: `type="{}int64"`.** Before, `MAP` was listed as "not yet
  supported." Now `<data name="gauges" type="{}int64|null">cpu:${{Cpu}},mem:${{Mem}}</data>`
  is read as `MAP<STRING, INT64>`: `gauges['cpu']` is a query, and `missing=` on a value gives
  a real `null` inside the map. The key is always text: everything before the first `:`. A
  piece without a `:`, an empty key, and a key repeated within one row are refused. →
  [Maps](./guides/typed-output-parquet.md#maps)
- **A pack folder can describe itself — `_pack.json` — and `tdcv2 pack info` reads it.**
  Before, a pack folder could not tell you where its data came from, who wrote it, or under
  which license. Now the folder can hold a `_pack.json` with a name, a version, a license, an
  author, a website, and a description; every field is optional. The file does not affect the
  data: the same seed gives the same bytes with or without it. A broken file is an error in
  `pack info` and is ignored by a run. →
  [Describing a folder — `_pack.json`](./data-packs/writing-your-own.md#describing-a-folder--_packjson)
- **Fixed:**
  - **A condition on a `<gen>` — `if=` or `missing_when=` — that reads a column declared
    below it is now an error, `TDC308`.** Before, the in-memory engine read such a column as
    empty, while the streaming engine built it on demand, so one config gave different files
    on the two engines. **What to do:** move the `<sequence>` that the condition reads above
    the sequence that holds the condition. `<data if>`, `<line if>`, and `<assert that>` can read any column, as before. →
    [Error codes](./reference/errors.md#top)
  - `${{Name}}` in a `<data>` inside a `<case>` was printed as written, and `check` passed the
    config. Now it reads the value on that row, as in an output line, filters included, and an
    undeclared name is `TDC193`. →
    [Exact percentages inside a generator — `<mix>` + `percent`](./data-packs/writing-your-own.md#exact-percentages-inside-a-generator--mix--percent)
  - In the Rust package, when the streaming engines rebuilt a `<distinct>` member with
    `repeat=` after it collided with a sibling, they left one element in the cell instead of
    all of them.
  - In the `tdcv2 pack` picker, Esc no longer swallows the next key, Delete no longer types a
    `~` into the search box, and F5 no longer acts as Home. In ASCII mode, the "can be opened"
    mark is now `+`, so it no longer looks like the `>` cursor. A country's dot on the map sits
    in the same place in all five packages.

## 1 September 2026 — version 0.3.0

The main change in this version is `uniq` at scale: millions of unique rows are worked out on
disk in minutes, and `--progress` shows what a run is doing. Also new are functions for
formulas, dates in the pack's language, and fixes for wrong data in Python, Java, C#, and Rust.
**With the same seed, many configs give different values, once** (see the sixth bullet).

- **`<uniq>` over millions of rows is worked out on disk, in minutes rather than hours.**
  Before, the disk engines refused an env-level `<uniq>` group, and a config with `uniq` over
  4,000,000 rows could run for three and a half hours without writing a byte. Now the same
  config finishes in 67 seconds. From a million rows up, repeats are found through short
  fingerprints on disk, with no table in memory: 194 million unique rows (20 GB) go through
  with memory capped at 1 GB. In Python, Java, and C#, a `<uniq>` group now splits across
  `--jobs` too. If a group is too tight for engine 3, `--engine 3` refuses and says what to do;
  before, it ran engine 1 without a word. →
  [Uniqueness across the whole dataset (`uniq`)](./guides/large-outputs.md#uniqueness-across-the-whole-dataset-uniq)
- **`--progress` shows what a long run is doing.** Before, a run was silent until the end, and
  a long step could not be told apart from a hang. Now `--progress` writes a file,
  `<output>.progress`, beside the output. It is a small JSON object, updated about once a
  second: the phase (`uniq-scan`, `uniq-sort`, `uniq-repair`, `render`), how many rows are
  done, and the percentage. A run split across workers is counted as a whole. The library
  gives the same through `onProgress` (`on_progress`, `OnProgress`, `ProgressHook`). →
  [`--progress` — watching a long run](./reference/cli.md#--progress--watching-a-long-run)
- **New functions in formulas: `hash`, `noise`, `gauss`, `clamp`, `lerp`, and `prev`.**
  `hash(n, salt)` gives a repeatable number in [0, 1), a different one for every row, without
  the `sin` trick. `noise(t, scale, salt)` is a smooth drift: a new value every `scale` rows,
  with a gradual change between them. `gauss(x, c, w)` is a bell curve; it gives the same bytes
  as `exp(-pow(…, 2))` written out by hand. `clamp(x, lo, hi)` keeps a value within bounds,
  and `lerp(a, b, t)` gives a point between `a` and `b`. `prev(Column, initial)` reads the
  column on the previous row and gives `initial` on the first row. It needs
  `<env mode="sequential">`: the rows are computed in order, so the run is held in memory.
  Without that mode, `prev()` is refused. →
  [Repeatable randomness, and shapes to put it in](./reference/expressions.md#repeatable-randomness-and-shapes-to-put-it-in),
  [A column that reads its own past](./reference/expressions.md#a-column-that-reads-its-own-past)
- **You can get a run as columns.** `toColumns()` (`to_columns()`, `ToColumns()`) is in all
  five packages. It returns each column as your language's array of numbers — `Float64Array`,
  `double[]`, `Vec<f64>`, `array('d')` — if every cell in it is a finite number, and as text
  otherwise. A column with empty cells, for example from `parent=`, comes back as text: TDC
  does not put `NaN` where there is no value. →
  [Terminal methods](./bindings/typescript.md#terminal-methods)
- **Dates in the pack's language, and a regional variant borrows from its base language.**
  Before, the engine did not open a pack's `DATE_LOCALE.json`: with `local="ka"`, the names
  came out in Georgian and the months in English. Now all five read this file, which seventy
  languages have. They write the months, including the form used inside a date
  (`15 იანვარს`), the weekdays, and the formats from `L` to `LLLL`. The twenty-four built-in
  languages do not change. `local="en-gb"` used to be refused, because `en-gb` has no data of
  its own. Now a variant uses its own files where it has them and takes the rest from its base
  language, dates included: `en-gb` takes from `en`, and `de-at` writes `März`, not `March`.
  It is always one step, and it never goes as far as English. →
  [Locale-aware formats: `L` and `LL`](./generators/date.md#locale-aware-formats-l-and-ll),
  [A regional variant falls back to its base language](./data-packs/overview.md#a-regional-variant-falls-back-to-its-base-language)
- **With the same seed, many configs give different values, once.** There are four cases:
  - an unweighted pack and a plain `file` list are laid out over the column in exact equal
    shares, like a plain `text` list. Before, each row drew its value on its own, and the
    shares drifted;
  - `uniq="true"` and `<uniq>` lay out the rows differently: the same values in the same
    shares, but on different rows. With a `<switch>` in the group, the values are split
    across its blocks in proportion, and a tight group can hold more rows;
  - a pack whose body declares shares (`hu.person.male.fullName`) or computes
    (`usa.finance.aba_routing`). Before, the values of such a pack shifted when an unrelated
    column was added to the config, and a pack with shares sent the run to the in-memory
    engine;
  - an address with interpolation (`person.${{G}}.firstName`) on a weighted pack respects the
    weights. Before, TypeScript ignored them, and the other four packages gave every row the
    same value.

  **What to do:** if you keep expected files with such columns, regenerate them once. →
  [Declared shares, or a draw from a source](./generators/overview.md#declared-shares-or-a-draw-from-a-source)
- **Python, Java, C#, and Rust compute the same way as TypeScript.** Before, in these packages:
  - adding fractional columns glued them together: with `A=1.5` and `B=2.25`, the formula
    `A + B` printed `1.52.25` (Python, Java, C#, Rust);
  - `local=` on a `<gen>` was ignored: `value="person.lastName" local="de"` gave `Smith` on
    every row (Python, Java, C#). Now a path that does not exist in that language is refused
    by `check` itself (`TDC217`);
  - a pack generator with a `<mix percent>` inside printed its own `${{…}}` placeholder on
    every row (Python, Java, C#);
  - a formula that gives a label rather than a number, such as
    `expr="A > 25 ? high : low"`, was refused as a reference to an undeclared column
    (`TDC240`) in all four.

  Also, all four now suggest a near name on a separate `help:` line, as TypeScript does. →
  [A column that follows another one](./generators/formula.md#a-column-that-follows-another-one)
- **Fixed:** `<distinct>` or `<uniq>` over two references to one `<pool>` did nothing without a
  word, so a row could get the same record twice. Now the records in a row differ, and three
  shapes that cannot mean anything are refused (`TDC302`). `pattern` reads `<rect>`,
  `<circle>`, and `<ellipse>` from an SVG; before, they vanished without a word next to a
  `<path>`, and a file of shapes alone was refused. A vertical edge in a drawing is now a
  step, not a slope. A pack with no lines at all crashed with a stack trace in Python, Rust,
  Java, and C#; all five now give `TDC170` with the address and the file. Sizes in
  `pack list` and in the memory warnings are printed in units that fit: `2.9 KB` and
  `20.5 GB` instead of `0.0 MB` and `20981 MB`.

## 15 August 2026 — version 0.2.2

New: a formula column, a file of measurements read as a distribution, and a shape for `repeat`
lists. One change affects CI rules: the memory warning for `uniq` has a new code (see the
seventh bullet).

- **A formula column: `<gen type="formula" expr="…">`.** Before, an expression could only
  answer yes or no, and the value itself was thrown away. Now a formula computes a column from
  the other columns of its row: `expr="Weight / pow(Height / 100, 2)"`. `decimals=` rounds the
  answer; without it, the value prints in full, and a whole number stays whole. An empty source
  cell makes an empty answer. A ternary gives a label instead of a number:
  `expr="BMI > 25 ? over : normal"`. Unlike `running` and `stat`, a formula streams. →
  [The `formula` generator](./generators/formula.md#top)
- **A file of measurements as a distribution: `read="quantile"`.** An ordinary read takes one
  of the file's values. For measurements, that is wrong: a thousand recorded amounts stretched
  over a million rows give the same thousand values and nothing between them. Now
  `<gen type="file" src="amounts.txt" read="quantile"/>` sorts the file and uses it as a ruler,
  and a row can land anywhere between two neighboring values. A repeated value keeps its share,
  and nothing falls outside the observed range. `sample="exact"` does not draw points at
  random; it spreads them over the whole distribution, so over the run the column reproduces
  the sample with no sampling noise. In Parquet, such a column is a number: `INT64` with
  `decimals="0"`, `DOUBLE` otherwise. →
  [`read="quantile"`](./generators/file.md#readquantile--a-measured-sample-as-a-distribution)
- **A shape for `repeat`: `lengths=`.** Before, every list length in a cell came up equally
  often, and a real one-to-many relationship never looks like that. Now
  `repeat="1..6" lengths="40,25,15,10,7,3"` sets a share for each length, starting with the
  shortest; the shares add up to 100. If the number of shares does not match the number of
  lengths in the range, the config is refused. →
  [`lengths=`](./constructs/multiple-values.md#lengths--how-many-rows-get-each-count)
- **A distribution parameter can read the columns beside it.** Before, a parameter could only
  be a number. Now `lambda="Traffic * 0.1"` is an intensity set by another column, and
  `sd="0.1 + 0.5 * _count"` is a sensor that gets noisier as the run goes on. Such a column
  still streams. A parameter that reads an empty cell gives an empty cell, and the rest of the
  column does not shift. A column that does not exist, or that is declared below, is an error,
  `TDC240`. →
  [A parameter can follow another column](./guides/statistical-distributions.md#a-parameter-can-follow-another-column)
- **`fit=` on `pattern`: where a drawing from a file lands.** A file carries only a shape, with
  no units and no origin. Now `fit="low..high"` says which numbers the lowest and the highest
  points of the drawing become. Without `fit=`, the drawing fills the whole `y_range`. Beside
  `points=`, `upper=`, or `lower=`, `fit=` is an error, `TDC300`. Two bugs in vector drawings
  are fixed too: an SVG with a single stroke could land at the very bottom of the range, and a
  corridor typed into the config stretched across the whole range in the Python, Rust, Java,
  and C# packages. →
  [`fit` — where a drawing from a file lands](./generators/pattern.md#fit--where-a-drawing-from-a-file-lands)
- **`check` covers expressions wherever they appear, and catches three more mistakes.** Each of
  these used to pass `check`:
  - a misspelled function name in `filter=`, `expr=`, or a distribution parameter. Before,
    `check` looked only at `if=`, and the run stopped with a bare `unknown function`, with no
    code and no line. Now the message names the place, for example `in an expr= expression`;
  - `plus=` on a date without `of=` (`TDC264`). Before, it was ignored, and the column came out
    as ordinary random dates;
  - `inject=` with two places for a value, such as `inject="[%]-[%]"` (`TDC021`). Before, no
    package substituted anything, and `[Id]-[Id]` was printed as written;
  - a `percent=` that leaves a named value at 0% (`TDC301`, a warning):
    `value="a,b,c" percent="50,50"` never gives `c`. A zero written out
    (`percent="50,0,50"`) does not warn.

  → [Error codes](./reference/errors.md#top)
- **The memory warning for `uniq` is now `TDC299`, not `TDC236`.** Before, one code meant two
  different things: an error (a pool reads a pool declared below it) and a warning (a `uniq`
  column longer than 100,000 rows). A CI rule that filters on `TDC236` could not tell a refused
  config from a run that will hold the column in memory. **What to do:** if your filter caught
  the memory warning by `TDC236`, change the code to `TDC299`. A filter that caught the pool
  error needs no change. → [Error codes](./reference/errors.md#top)
- **Fixed:** `--data-path` was the weakest source of `@data/…` files instead of the strongest,
  as `--help` promises, so a file from the project won over a file from the flag;
  `anomaly_flag` wrote `true` beside a cell that `missing=` had blanked, and for a counter, a
  `timeseries`, and other inline types, the streaming engines of Python, Rust, Java, and C#
  did not create the flag column at all; in the npm package, a `parent="Name"` with no value
  wrote an empty file at 100,000 rows and exited with code 1; a fractional counter
  (`<gen type="decrement" value="9.99" step="0.50"/>`) was refused in the Python, Rust, Java,
  and C# packages, and in the npm package it could not be written to Parquet; the Python,
  Rust, Java, and C# packages wrote `pattern`, `running`, `stat`, and `formula` columns to
  Parquet as text instead of numbers; in the same four packages, a pinned pack parameter that
  a `<valid>` check reads was drawn again, as if it had not been set; in the C# package,
  `decimals=` rounded a half to the even digit instead of away from zero.

## 11 August 2026 — version 0.2.1

A config with `<gen type="pattern">` and no `y_range` no longer runs — see the third bullet.
Many configs that used to give the wrong data in silence now stop in `check` and say what to
fix.

- **`distinct="true"`: no value twice in one cell.** Before, `repeat=` could take one value
  twice: `sport, sport, tech`. Now `distinct="true"` draws the row's values without
  replacement. It works with any generator that can carry `repeat`; by default, repeats are
  still allowed. The price is the precision of the shares: the column chooses values in each
  row instead of laying them out exactly over the whole run, so `percent` beside `distinct` is
  an error, `TDC291`. If the list has fewer different values than the cell needs, that is an
  error, `TDC292`, not a shorter cell. →
  [No repeats inside one cell](./constructs/multiple-values.md#no-repeats-inside-one-cell-distinct)
- **`http` signs its requests: `secret=`.** Before, a service could not tell a request from
  TDC from a request by anyone who could reach its port. Now, with `secret=`, every request
  carries the `X-TDC-Timestamp` and `X-TDC-Signature` headers — an HMAC-SHA256 of the
  timestamp, the seed, the row count, and the body — and the key itself is never sent. All five
  packages produce the same signature for the same request. The key comes from `env:NAME` or
  `file:PATH`; a key written right in the config works with a `TDC284` warning, and
  `secret=""` is an error. A new header, `X-TDC-Input: N`, says how many input lines a request
  with `in=` carries: before, an empty value gave an empty body, and the service could not tell
  it from a request with no input. Later, the signature came to cover the offset and the total
  (0.4.0), and then the method and the path (0.5.0). →
  [Proving the request came from TDC](./generators/http.md#proving-the-request-came-from-tdc)
- **`pattern` requires `y_range` and scales the canvas, not the line.** Before, a drawing
  without `y_range` gave raw coordinates, and the scale came from the line itself: its lowest
  point became the minimum, and its highest point the maximum. So a ripple of ten units and a
  mountain across the whole canvas gave the same numbers, and a horizontal line halfway up came
  out as zeros. Now the canvas is the scale: the frame of a PNG or SVG, and for points in the
  config, a 0..100 board. A line at 50 is the middle of any range. A row reads the value where
  its vertical line crosses the drawing, not an average over the stretch around it, and
  `interp="step"` reaches the last drawn point. **What to do:** add `y_range` wherever it is
  missing, and redraw the points typed into the config on a 0..100 board. `check` names every
  such place (`TDC293`). →
  [`y_range` — the scale, and it is required](./generators/pattern.md#y_range--the-scale-and-it-is-required)
- **`===` and `!==` compare characters.** Before, they tested for "the same type and the same
  value", and every column in TDC is text. So for a column `N` holding `1`, the condition
  `N === 1` was false on every row, and the rows it was meant to tag were simply missing. Now
  `===` asks whether both sides print the same, and `==`, as before, asks whether they are the
  same number. Two nearby cases are fixed too: `Total == 100` is now true for `100.00`
  (before, it was false, although `Total > 99` was true), and `if="1 - 1"` is false in every
  package (before, it was false in three and true in two). →
  [`===` — the same text](./reference/comparison.md#--the-same-text)
- **`check` refuses configs that used to give the wrong data in silence.** Each of them ran
  without a word:
  - an attribute that this generator does not read. `<gen type="number" from="1000" to="9999"/>`
    printed `3 4 4 6`; now `TDC015` names the generator that the attribute belongs to. The same
    goes for eleven more attributes, such as `format`, `length`, and `decimals`;
  - `uniq="true"` beside `mask=`, `case=`, `missing=`, `repeat=`, `separator=`, or `anomaly=`
    (`TDC267`). They were dropped, and a column with a mask came out without one;
  - `percent=` beside `order="sequential"` (`TDC271`). `percent="98,1,1"` over 100 rows gave
    34 / 33 / 33;
  - two ways of writing one date range on one `<gen>` (`TDC280`) — one worked, and the rest
    were dropped; a range that ends before it starts (`TDC281`) — the ends were swapped;
  - a second `<env>` or `<block>` (`TDC270`). It was dropped whole;
  - an empty `value=""`. The packages read it in different ways: `number` printed random
    numbers in four packages, and `increment` in the npm package counted from zero;
  - `decimals=` on a `number` without a range or beside `length=`, and a `first_zero="false"`
    that the range cannot satisfy (`TDC277`–`TDC279`).

  → [Error codes](./reference/errors.md#top)
- **Pack parameters: `base=` works, and the width is checked.** Before,
  `<gen type="template" value="common.payment.card.pan" base="4111111111111"/>` gave `TDC015`,
  because `base` is an attribute of `running` and `timeseries`. So `check` refused the
  parameter on 39 packs that build a number around a given prefix: ISBN13, IMEI, IBAN, and
  card numbers. Now the pack parameter is accepted. A parameter of the wrong width is an error,
  `TDC276`: before, `prefix="12345"` on `usa.finance.aba_routing` stopped the run with no code,
  and `tail="678"` silently gave six digits instead of a routing number. Three parameters that
  could not be set were renamed: `user` on `common.internet.email` (before, `local="bob"`
  chose a locale, not the name before the `@`), `kind` on the street-name packs, and `serial`
  on `france.docs.nir`. → [Parameters](./generators/template.md#parameters)
- **`anomaly_flag` marks what happened, and a spike keeps the column's format.** Before, the
  flag marked the row chosen for a spike even if the value did not change: a `type="template"`
  column of surnames got `true` beside an ordinary surname. Now the flag follows the result. A
  spike keeps the width of `length=` and the number of places of `decimals=`: before, `117`
  turned up among `00014 00046`, and `6.445` among `85.66 40.97`. The streaming engines of
  Python, Rust, Java, and C# did not create the flag column for `type="text"` and weighted
  columns, and `${{Flag}}` reached the output as written. `anomaly_flag` on a `<gen>` that is
  only part of a sequence is now an error, `TDC283`: before, the flag column never appeared. →
  [The ground-truth column — `anomaly_flag`](./guides/anomalies.md#the-ground-truth-column--anomaly_flag)
- **Fixed:** in the npm package, a run split across workers — on its own at a large size or
  through `--jobs` — lost the config's `local=`, the installed packs, and the config's folder,
  so just past the threshold the file came out in another language; the `group:` filter put a
  separator inside the fraction of a number (`1 970 .30`), and now it groups only the whole
  part: `1 234 567.89`; in the Python package, `timeout=` on `http` was read in milliseconds
  and defaulted to 10 s — now it is seconds and 30 s, as in the others; `uniq="True"` with a
  capital letter silently did nothing; a Parquet file now declares the sort order of its
  columns — without it, Spark, Hive, and Impala did not use the column statistics and read every
  row group in full; in the npm package, `-o out.parquet` on a config with `http` wrote text;
  in the Rust package, `${{_item_id}}` in two `<line each>` lines followed the alphabetical
  order of the sequence names instead of the order they were declared in.

## 7 August 2026 — version 0.2.0

Expressions in `if=` became a language, and dates gained intervals and a calendar axis. The
version shipped under one number on npm, PyPI, crates.io, Maven Central, and NuGet, and
everything below works in all five packages.

- **`if=` is now a language, not only comparisons.** Before, `if=` could compare. Now it has
  arithmetic and `%`, row counters as numbers (`_count % 2 == 0`), the functions `abs`,
  `round`, `min`, `max`, and others, the test `Country in [US, CA, MX]`, text tests such as
  `contains` and `starts_with`, and the ternary operator `a ? b : c`. TDC computes `sqrt`,
  `exp`, `log`, the trigonometric functions, `gamma`, and other functions itself instead of
  taking them from the platform, so all five packages agree to the last bit. Whole numbers stay
  whole past 2^53: `9007199254740993 == 9007199254740992` is false, and the difference is 1.
  Before, both answers were wrong. → [Functions](./reference/expressions.md#functions)
- **`<gen type="stat">` — one number for the whole run, on every row.** Before, there was no
  way to ask whether a row is above the average: the average is unknown until the last row
  exists. Now `op=` — `sum`, `mean`, `median`, `min`, `max`, `count`, or `stddev` — computes the
  number over a column declared above and puts it on every row. `stat` draws nothing, so the
  other columns do not change. → [`stat` — one number for the whole run](./generators/stat.md#top)
- **A date measured from another date, and a date that walks by a step.** Before, a date could
  only be drawn from a range. Now `of=` and `plus=` give an interval: admitted and discharged,
  ordered and shipped. `plus="3..10d"` draws a new gap on each row, `plus="7d"` gives one fixed
  distance, and negative bounds count backward. The offset reads the column's value, not the
  printed text, so a source in the `MMMM D` format, with no year, still shifts correctly, and a
  month is counted by the calendar: from the end of January, it lands on the last day of
  February. `order="sequential"` walks the range by the calendar: `step=` sets the step
  (`15m`, `1h30m`, `3mo`), `weekdays="mon..fri"` keeps only some days, and an axis with no
  upper bound grows with the run. →
  [An interval](./generators/date.md#an-interval-a-date-measured-from-another-date),
  [a date axis](./generators/date.md#a-date-axis-walking-the-range-instead-of-drawing-from-it)
- **A list inside a row: `<split>` and `at()`.** Before, a column with `repeat=` reached an
  expression as joined text, and nothing could take it apart again, so a sum of "quantity ×
  price" over the items of one order could not be written. Now `<split>` in `<compute>` splits
  a string into a list — the inverse of `<join>`. `at()` in an expression takes the n-th
  element of a list in the row, and the mistakes — not a list, a negative or a fractional
  index — are now named instead of giving an empty column. Since 0.5.1, the list functions read
  a `repeat=` column with no splitting. →
  [`<split>`](./compute/lists.md#split--a-string-to-a-list),
  [Lists inside one row](./reference/expressions.md#lists-inside-one-row)
- **`<assert that="…" says="…"/>` — a config checks its own output.** A statement about the
  whole run sits in `<env>` beside `<uniq>` and `<distinct>`. For example, `percent="70"`, a
  `parent=` filter, and a condition together can leave 42 percent in the file, and before,
  nothing said so. If the condition holds, nothing happens. If not, the run stops before the
  first row, prints your sentence from `says=`, and exits with code 1. →
  [`<assert>`](./constructs/self-checking.md#top)
- **`check` is stricter and can answer briefly.** `check --brief` prints one line per
  message — for a script, not a person. These configs, which used to give a column that looked
  right, are now errors: a `<mask>` with no pattern (`TDC256`), `decimals=` beside `include=`
  or `exclude=` (`TDC255`), a `<gen>` attribute that this type does not read (`TDC015`), and a
  closing tag that does not match the opening one. An invented tag is refused everywhere in the
  same words. A `percent` share smaller than one row — 10% of five rows — is now a warning,
  `TDC251`; before, the engine dropped it in silence. →
  [`tdcv2 check`](./reference/cli.md#tdcv2-check)
- **Packs: the `person.*` addresses in ten locales, not two.** The Ukrainian pack gained the
  core person data and dates; the masculine and feminine forms of surnames and patronymics
  match line for line. The Chinese pack was set up as a language pack, although its data is
  about a country, so it could not be used. Now it is the `china` country pack and the `zh-cn`
  language pack. → [Person data](./generators/template.md#person-data)
- **Fixed:** a `uniq` group that does not have enough values for `count` now says so before it
  takes up memory — before, two lists of ten values and `count="1000000000"` crashed with a
  heap dump; a date measured from a date with `order="sequential"` came out empty; in the npm
  package, `${{Name}}` in `<before>`, `<after>`, and the tags beside them is now substituted,
  as in the other four; the npm package's types no longer promise `require()`, since the
  package works only as ESM.

## 4 August 2026 — version 0.1.7

New: a `<switch>` inside a `<case>`. **The values of two kinds of config change in this
version**: with a share inside a `<switch>` branch, or with `local="ru"`, the same config and
seed print different rows than they did in 0.1.6.

- **A `<switch>` inside a `<case>`.** A branch can hold a whole second lookup table, for a value
  that depends on two columns: on `a`, and for one value of `a`, on `b` as well. Before, this
  took a separate sequence for every combination, plus an expression to choose between them. A
  nested `<switch>` works in a `<case>` of a `<mix>` too. A `name` on it is an error
  (`TDC245`), and its `<default>` covers the rows of its own branch that match no key.
  → [A `<switch>` inside a `<case>`](./constructs/switch.md#a-switch-inside-a-case)
- **A share inside a `<switch>` branch is counted over the rows of that branch.** Before,
  `<mix percent="20,80">` inside `<case is="a">` handed out its 20% over the whole run, and the
  values that landed on rows of another branch were lost. A branch of five rows got 0, 1, or 2
  values instead of one, and in 23 runs out of 100 it got none. Now the share is exact within
  the branch. A branch with a single key still streams. A share in a branch with several keys
  (`is="a|b"`) or in `<default>` moves the config to the in-memory engine.
  → [A share inside a branch](./constructs/switch.md#a-share-inside-a-branch)
- **Russian names are fuller.** The name lists for `local="ru"` were filled out to the size of
  the English ones, so the names drawn from them differ with the same seed.
- **Java: the dependency no longer pulls in the ANTLR compiler.** Before, the package on Maven
  Central required `org.antlr:antlr4` and, behind it, ICU4J: about 34 MB of build tools. The
  command-line jar was 16.68 MB. Now the only dependency is `antlr4-runtime`, and the jar is
  1.24 MB.
  → [Getting it](./bindings/java.md#getting-it)
- **Fixed:** `--jobs` no longer kills a run that completes on one thread, because the engine
  for such a config is now chosen before the run starts; Python and Rust check what is inside
  the `<case>` and `<default>` of a `<switch>`, where before they ran a config that the npm
  package refused.

## 3 August 2026 — version 0.1.6

- **The Rust package carries the data packs again.** Version 0.1.5 shipped without the embedded
  starter set, and `cargo install tdcv2` gave a program that answered every `type="template"`
  with `no data packs found`. That version was yanked from crates.io, and 0.1.6 carries all 489
  embedded files. The other four packages were fine in 0.1.5. They were released as 0.1.6
  unchanged, so that all five still share one version number. → [Getting it](./bindings/rust.md#getting-it)

## 3 August 2026 — version 0.1.5

- **Rust: a running total works.** Before, a config with `<gen type="running">` failed in Rust
  and worked in the other four. The streaming engine refuses such a config, and the other four
  handed the run to the in-memory engine, but Rust did not. Now it does. A config that names the
  streaming engine itself (`engine="2"`, `mode="stream"`) still gets the refusal.
  → [Which engine runs it](./generators/running.md#which-engine-runs-it)
- **Rust: `-o` on the streaming engine no longer holds the whole output in memory.** Before,
  memory grew with the number of rows, up to 1,051 MB for 2,000,000 rows. Now the rows are
  written to the file one at a time, and anything from 10,000 to 2,000,000 rows takes 4 MB. The
  bytes are the same.
- **Fixed:** the refusal of `uniq` on a number named four of the five attributes that block it,
  leaving out `first_zero=`, which is how a number gets a fixed width; with
  `order="sequential" cycle="false"`, the message about a source that ran out names the row
  where it ran out, where before a config with `count="6"` over a four-line file was told
  `only 4 values for 5 rows`.

## 3 August 2026 — version 0.1.4

- **All five implementations find packs by one rule.** Before, the same config, run outside a
  checkout of the repository, got Polish names in npm, Rust, and C#, and in Python and Java an
  error saying that the address `pl.person.lastName` did not exist. Now the order is the same
  everywhere: the folder named in `TDCV2_PACKS`, then the TDC source the program was built
  from, then the starter set inside the package. A folder of yours that is merely called
  `data/packs` is no longer picked up by mistake.
  → [Where the base layer comes from](./data-packs/installing-packs.md#where-the-base-layer-comes-from)
- **A pack refuses what it cannot carry out.** `uniq=` and `order=` describe the whole column,
  and a pack answers with one value per row. Before, all five accepted them and did nothing;
  now they are an error. A `<mix>` inside a pack's `<sequence>` is refused too, as it is in a
  config. Before, the npm package printed the `${{…}}` marker straight into the data, and the
  run looked successful. `<distinct>` in a pack works as before.
  → [A generator that calls another generator](./data-packs/writing-your-own.md#a-generator-that-calls-another-generator)
- **A pack cannot reach the network or files, now in all five.** A pack body may use the eight
  generators that produce a value on their own (`text`, `number`, `regex`, `advanced_regex`,
  `symbol`, `date`, `increment`, and `decrement`), plus `template` inside a `<sequence>`. The
  npm package always refused the rest, but Python, Java, C#, and Rust exited with code 0 and an
  empty line on a pack with `<gen type="http">`. Now all five refuse it and name the generator.
  → [A generator that calls another generator](./data-packs/writing-your-own.md#a-generator-that-calls-another-generator)
- **`src="pkg:…"` on the `file` and `pattern` generators is removed.** It read a file from an
  installed npm package, so it worked only in npm. Now `pkg:@scope/name/file.txt` is an
  ordinary file name, and the run stops with the usual error about an unreadable source. To use
  data from someone else's package, use a pack: packs work in all five. → [Data Packs](./data-packs/overview.md#top)
- **Fixed:** two files with one address (`a.txt` and `a.tdc` in one folder) are now an error in
  all five, where Python, Java, C#, and Rust silently read the `.txt`; a `<gen>` without
  `type=` in a pack gets a message that says exactly that, where before those four answered
  with an internal `is not ported yet`.
  → [Errors and ignored files](./data-packs/writing-your-own.md#errors-and-ignored-files)

## 2 August 2026 — version 0.1.3

All five implementations — TypeScript, Python, Java, C#, and Rust — were released together,
under one version number.

- **TDC for Java, C#, and Rust.** Before, TDC was installed from npm and PyPI. Now Maven
  Central, NuGet, and crates.io join them, and all five packages share one version number: the
  same number means the same engine. The starter set of packs (`common`, `en`, and USA) is
  embedded in the Rust program too, so `cargo install tdcv2` works without any other files. A
  pack folder on disk still takes precedence over the embedded set.
  → [Installation](./getting-started/installation.md#top)
- **Quick API in all five.** Before, a single value without a config was available only in npm
  and Python. The form is whatever suits the language: in C#, `tdc.person.lastName()`; in Java
  and Rust, the address as a string, `tdc.get("person.lastName")`. The string is deliberate: it
  also works for the address of a pack downloaded after the build, such as
  `tdc.get("ru.person.lastName")`. With the same seed and address, the value is the same in all
  five. → [Quick API](./getting-started/quick-api.md#top)
- **Pack parameters work in all five.**
  `<gen type="template" value="common.internet.email" domain="example.test"/>` puts its own
  domain in place of the pack's `domain` sequence. Before, this worked only in npm, and the
  other four refused the config with `TDC015`. → [Parameters](./generators/template.md#parameters)
- **Mistakes in pack parameters no longer pass in silence.** A parameter on a pack that is a
  plain list (`value="person.lastName" domain="x"`) used to do nothing and say nothing. Now it
  is an error, because a list has no parameters. An address without a locale
  (`person.lastName`) is now checked the same way as a full one (`common.…`); before, only full
  addresses were checked. → [Error codes](./reference/errors.md#top)
- **`<tdc version="…">` is the version of the language, not of the package.** Before, the
  highest version the npm package accepted rose with every release: `<tdc version="0.1.3">`
  passed in npm and was refused with `TDC005` in the other four. Now the ceiling is `0.1.0` in
  all five, and it rises only when the language gains something that an earlier version could
  not have understood. **What to do:** if a config says `version="0.1.1"` or higher, set it to
  `0.1.0` or remove the attribute.
  → [`version` (alias `v`)](./core-concepts/configuration.md#version-alias-v)

## 2 August 2026 — version 0.1.2

- **TDC for Python: `pip install tdcv2`.** Before, TDC was only on npm. The same version number
  means the same engine: `tdcv2 0.1.2` from PyPI and from npm give the same bytes on the same
  config.
  → [Getting it](./bindings/python.md#getting-it)
- **Quick API in Python.** `from tdcv2 import tdc`, then `tdc.person.lastName()`,
  `tdc.person.lastName.many(5)`, or `tdc.gen.number("18..80")`. With the same seed and address,
  the value is the same as in npm. `seed()` and `locale()` return a new object rather than
  changing a shared one, so two tests can hold two different seeds at once. → [Quick API](./getting-started/quick-api.md#top)
- **An address from a pack that isn't installed names the pack and the command that installs
  it.** Before, `tdc.lang.ru.person.lastName()` on a fresh install answered
  `Did you mean "en.person.lastName"?`. That answer suggested English to someone who asked for
  Russian, as if the address had a typo. A typo inside an installed pack still gets the nearest
  address.
  → [An address that isn't installed says so](./getting-started/quick-api.md#an-address-that-isnt-installed-says-so)

## 2 August 2026 — version 0.1.1

- **The npm package page shows both ways of working with TDC:** take one value with a call to
  `tdc.person.lastName()`, or describe a dataset in a config. These are two tools over the same
  data, and the page opens with the choice between them.
  → [Ways to use TDC](./getting-started/ways-to-use.md#top)

## 2 August 2026 — version 0.1.0

The first public release: the `tdcv2` package on npm (`npm install tdcv2`), with a library
for Node.js and the `tdcv2` command. TDC builds test data from a `.tdc` config. You describe
the columns, their shares, and the links between them, and TDC prints rows in the text format
you need. There were no packages for other languages yet: Python arrived in 0.1.2, and Java,
C#, and Rust in 0.1.3.

- **A config describes the whole dataset.** A column is a `<sequence>`, and a line of output is
  a `<line>` with `${{Name}}`, so the format can be any text: CSV, JSON, SQL, or Markdown.
  `percent=` sets exact shares: `42,58` over 100 rows is exactly 42 and 58. `parent=` fills a
  column only where the parent gave the right value, and the shares inside it are counted over
  those rows. `if=` and `<switch>` choose a value by other columns, and `uniq` keeps values
  from repeating. The same seed gives the same bytes. Without a seed every run is new, and the
  seed it prints reproduces that run.
  → [Sequences](./core-concepts/sequences.md#top)
- **Generators:** `text`, `number`, `date`, `file` (the lines of a file or a CSV column; `row=`
  takes fields from one CSV line), `template` (data from packs, such as names and
  countries), `regex` and `advanced_regex` (the second one with a weighted choice,
  `(?%{70:A;30:B})`), `symbol` (a string from a named alphabet: Cyrillic, Greek, Hebrew, or
  kana), `increment` and `decrement`, and `pattern` (values along a curve from a PNG or SVG
  drawing).
  → [The generators](./generators/overview.md#the-generators)
- **Identifiers, through `<gen type="preset">`:** UUID, IBAN, card numbers, ISBN, IMEI, VIN, the
  US SSN, the Polish PESEL, the Russian SNILS and INN, the Brazilian CPF, the VAT numbers of
  every EU country, and dozens more, with correct check digits where they have them. Later,
  `preset` was replaced by `template` paths, such as `common.id.uuid`.
  → [Technical identifiers](./generators/template.md#technical-identifiers)
- **`<pool>`: a row references a whole record.** A pool is a small table built before the rows
  of output. A sequence draws a whole record from it, and the fields are read as
  `${{Ref.field}}`, so two fields of one reference in a row always come from the same record.
  `filter=` narrows the choice (`filter="price <= Budget"`), and a record of one pool can hold
  a record of another.
  → [Pools](./pools/overview.md#top)
- **Running totals.** `accumulate="sum"` (or `min`, or `max`) turns a `repeat` list in a cell,
  `100, 150, 150`, into `100, 250, 400`. `<gen type="running" of="Op">` carries a total down
  the column: `base=` sets the starting value, and `reset=` starts the total over for each
  group.
  → [`running`](./generators/running.md#top)
- **A sequence composes its own value.** Unnamed `<gen>` tags and the `<data>` text between
  them are joined into `${{Name}}`, such as a first name, a space, and a last name. A named
  `<gen>` stays a field beside it. `<data name="source">import</data>` is a constant field in
  every record. Unlike a `<gen type="text">` with the same value, it takes no random numbers,
  so the columns after it do not shift. → [A composed sequence](./core-concepts/sequences.md#a-composed-sequence)
- **The `tdcv2` command.** `tdcv2 data.tdc` prints the data or writes it to a file
  (`-o out.csv`), and `--seed`, `--count`, and `--locale` override the values in the config.
  `tdcv2 check` checks a config without running it, and an error in a config stops the run
  itself instead of silently producing wrong data. `tdcv2 pack` opens a full-screen pack
  picker with a map of the continents and a search. → [CLI reference](./reference/cli.md#top)
- **A library for Node.js.** The `TDC` class takes a config from a file or a string. It returns
  the result as text, through `toString()`, `writeFile()`, `toIterator()`, or the
  `toStream()` stream, or as objects, through `toArray()` and `getAt(index)`. Single values
  without a config came from `tdc.gen.*` (`tdc.gen.person.firstName()`, `tdc.gen.id.uuid()`);
  later, the [Quick API](./getting-started/quick-api.md#top) took its place.
  → [Terminal methods](./bindings/typescript.md#terminal-methods)

---

← Previous: [Introduction](./intro.md#top) · **[Contents](./README.md#top)** · Next: [Installation](./getting-started/installation.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/whats-new)**
