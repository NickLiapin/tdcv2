<a name="top"></a>

**English** · [Русский](./ru/whats-new-archive.md#top) · [Español](./es/whats-new-archive.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/whats-new-archive)**

← Previous: [The same names everywhere](./bindings/same-names.md#top) · **[Contents](./README.md#top)**

---

# What's new: earlier versions

What changed in versions 0.1.0 to 0.3.7, newest first. Newer versions are on the
[What's new](./whats-new.md#top) page.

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

← Previous: [The same names everywhere](./bindings/same-names.md#top) · **[Contents](./README.md#top)**

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/whats-new-archive)**
