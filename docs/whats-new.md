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
  [Three cases where inference is skipped](./guides/typed-output-parquet.md#three-cases-where-inference-is-deliberately-skipped)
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
- **The pack registry holds 294 bundles.** Traditional Chinese, Uzbek, Montenegrin,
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

---

← Previous: [Introduction](./intro.md#top) · **[Contents](./README.md#top)** · Next: [Installation](./getting-started/installation.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/whats-new)**
