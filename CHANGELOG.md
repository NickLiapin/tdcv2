# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

This file is the engine's: anything that changes what a config produces belongs
here, and is true of all five implementations at the same version number.

What is specific to one package — its API surface, its command line, its landing
page — is tracked in that implementation's own changelog:
[TypeScript](typescript/CHANGELOG.md) · [Python](python/CHANGELOG.md) ·
[Java](java/CHANGELOG.md) · [C#](csharp/CHANGELOG.md) · [Rust](rust/CHANGELOG.md).

## [Unreleased]

### Changed

- **The filler texts of `bg`, `cs`, `he`, `ja` and `ro` are new.** `text.sentence`, `text.paragraph`
  and, except in `ja`, `text.word` of these five locales are rebuilt from another set of books. A
  third of the Bulgarian sentences had words cut in two by a hyphen, the Czech, Hebrew and Romanian
  lists held a cast of characters, a printer's address and an editor's note, and part of the
  Japanese was in the spelling used before 1946. **The values of these addresses change once.**
- **Dates written year first are compared as dates**
  ([#182](https://github.com/NickLiapin/tdcv2/issues/182)). `<`, `>`, `<=` and `>=` read both sides as
  numbers, so `Paid > Ordered` over dates like `2024-02-27` was false on every row, and nothing said
  so. `2024-02-27`, `2024/02/27` and `2024.02.27` are dates now, alone or with a time, a fraction
  of a second and a zone. Every other spelling stays without an order, because `03/04/2024` is two
  different days in two countries.
- **`check` stops a comparison that has no order (TDC344):** a column that prints dates like
  `11/25/2034`, the default format; a date without quotes, which is a subtraction; and a word. Such a
  comparison was false on every row. **A config that has one no longer runs.**

### Fixed

- **Arithmetic on fractions was off in the last digit, and money a cent off**
  ([#193](https://github.com/NickLiapin/tdcv2/issues/193)). `0.1 + 0.2` was `0.30000000000000004`,
  7.5% of 747 with `decimals="2"` came out `56.02` instead of `56.03`, and `100 * 1.1 > 110` was true. On
  2–3% of the rows of a tax column the cents were wrong. Numbers of up to fifteen digits are counted
  as they are written now, in `+ - * / %`, in comparisons, in `pow` with a whole exponent and in
  `sum`, `mean`, `median` and `stddev`, and `decimals=` rounds the number that would be printed, a
  half away from zero. **Formulas and statistics over fractions change their last digits once.**
- **`missing=` and `anomaly=` give the share they name**
  ([#195](https://github.com/NickLiapin/tdcv2/issues/195)). Each value was drawn on its own, so
  `missing="0.3"` over 1,000 rows left anything from 270 to 330 of them empty. Both are dealt like
  `percent=` now: 300 rows of 1,000, 3 in every 10, and `anomaly="0.05"` is 50 of 1,000. In a column
  with `parent=` or in a `<case>` the share is counted over the rows that reach it, with `repeat=`
  over the elements of the lists, and with `missing_when=` over the rows the condition picks. **Every
  column with `missing=` or `anomaly=` puts its blanks and its outliers on other rows once.**
- **A pack whose body is a single `<gen>` lost its `mask=`, `case=` and `repeat=`**
  ([#195](https://github.com/NickLiapin/tdcv2/issues/195)) in Python, Java, C# and Rust, so such a
  column printed other values than in TypeScript. All five print what the pack says now.
- **A mask over an empty cell printed its own punctuation**
  ([#194](https://github.com/NickLiapin/tdcv2/issues/194)) in the `|mask:` filter and in the `<mask>`
  tag: a phone that `missing=` had taken away came out as `() -`. It is empty now, as it already was
  under `mask=` on a `<gen>`.
- **A mistake in the body of a data pack is named**
  ([#196](https://github.com/NickLiapin/tdcv2/issues/196)). A misspelt attribute there was dropped
  without a word, and a broken range stopped the run without saying which file to open. The body is
  held to the rules of a config now, by `check` and by the run: `TDC170`, with the pack, its file and
  the near name. **A pack of your own with such a mistake is refused.**
- **A `per="Day"` pool stopped on a `Day` it had printed itself**
  ([#115](https://github.com/NickLiapin/tdcv2/issues/115)). When `Day` was a template, a field of
  another pool, or `if=` branches with different formats, a member measuring a date from it stopped
  with `"01/03/2024" in column "Day" is not a date this can measure from`. In 0.7.0 it ran. The
  member measures from what the row's `Day` prints now, whatever made it. Two branches that print
  one text for two dates, such as `DD/MM/YYYY` and `MM/DD/YYYY`, are two groups when a member
  measures from `Day`.
- **A `<uniq>` group with a member blank on many rows ran out of time**
  ([#116](https://github.com/NickLiapin/tdcv2/issues/116)). Blanks from `parent=` or `if=` count in
  the group since 0.8.0, and the disk engine then compared every pair of the rows that shared a
  blank: 20,000 rows took seconds and 40,000 took a minute or more. It skips a search that cannot
  help now, and 40,000 rows take about a second. **On the disk engine such a group may put its
  values on other rows than in 0.8.0;** each column keeps its shares and no record repeats.
- **Python 3.12 and newer printed other rows than Python 3.10 and the other four languages**
  ([#111](https://github.com/NickLiapin/tdcv2/issues/111)) for some `<uniq>` groups and some
  patterns drawn from an SVG path. The built-in `sum()` rounds sums of fractions differently since
  Python 3.12. **On Python 3.12 and newer such a config prints other rows once.**
- **`parent=` on a sequence that holds `<compute>` was ignored**
  ([#114](https://github.com/NickLiapin/tdcv2/issues/114)), so the column was filled on every row. It
  is empty now where the parent does not match, as a formula or a `<gen>` is, and so are the
  sequences with `parent=` on it. **Such a config prints other rows.**
- **A `<compute>` that read an empty cell stopped the run**
  ([#113](https://github.com/NickLiapin/tdcv2/issues/113)) with `"V" is not in scope` when `parent=`, an
  `if=` with no fallback or a `<switch>` with no matching case had left the cell empty. It reads
  empty text there, as it does after `missing=`. Python did so already.
- **`<distinct>` moved the shares of its members**
  ([#153](https://github.com/NickLiapin/tdcv2/issues/153)). Two members with `percent="50,30,20"` over one
  list were dealt apart, and wherever they met, the later one was drawn again: its shares came out far
  from the ones asked for, and nothing said so. Members that take their values from a list, a pack, a
  file or the cases of a `<mix>` or a `<switch>` are dealt together now, and where one row would get a
  text twice it trades a value with a row nearby, so every share stays exact in every member. A member
  that stands on some of the rows only (`parent=`, `if=`, a `<switch>` with plain text) keeps its shares
  too when a list says which rows those are, and the others are dealt around it. A number,
  a date or a pattern beside a list is the one that is drawn again, and a number keeps the shares of its
  `length=`. The order of the members no longer matters: one that can print a single value may be written
  last, where a collision used to stop the run. **Rows of a `<distinct>` whose members can print the same
  text change once.**
- **`<distinct>` moved the shares of a list written beside a number in one `<case>`**
  ([#185](https://github.com/NickLiapin/tdcv2/issues/185)), as in `a7`: a repeated text was drawn again
  whole, the word too. Only the number is drawn again now. The word stays, and so do the case of a
  `<mix>` inside a case, the shares of `length=` and the shares of the lengths of `repeat="1..3"`.
- **`<distinct>` and `<uniq>` moved the shares of a weighted choice in a pattern**
  ([#188](https://github.com/NickLiapin/tdcv2/issues/188)), as in `(?%{70:RU;30:US})-[0-9]`. A `<distinct>`
  drew the repeated value again whole, the country too, and a `<uniq>` did not draw it again at all, so it
  could refuse a run it had room for. Now the value keeps its branch and only the rest of the pattern is
  drawn again. The same goes for a list of such patterns, and for a list of numbers with several lengths,
  `length="1,2" percent="70,30" repeat="1..2"`: every number stays in the length it was dealt. **Rows of
  such groups change once, where a text used to repeat.**
- **`<distinct>` and `<uniq>` moved the shares inside a data pack**
  ([#189](https://github.com/NickLiapin/tdcv2/issues/189)). A pack can keep a share and draw a number
  beside it, such as a country of 70/20/10 and then a digit. A `<distinct>` drew the repeated value
  again whole, the country too, and a `<uniq>` did not draw it again at all, so it could refuse a run it
  had room for. Now the parts with a share stay where they were dealt, and only the numbers, dates and
  patterns beside them are drawn again. The same goes for a list of such values, for a pack inside a
  pack, and for a weighted choice in a pattern of the pack. A pack with a `<valid>` of its own passes it
  on every new draw. **Rows of such groups change once, where a value used to repeat.**
- **Java and C# printed other values than the other three languages for some lists in a `<distinct>`.**
  The list had `repeat=` over a data pack with a date and a second date measured from it by a range,
  such as `plus="1..3d"`, and a value of the list was drawn again.
- **`check` warns when a `<distinct>` cannot keep its shares (TDC345):** one text is asked for on more
  rows than there are, over the whole run or on the rows of one branch, or a member stands on rows that
  only the run can tell (`if="Age > 60"`) and shares a text with a member on other rows. The values still
  differ in every row.
- **A `<uniq>` group beside a number, a date or a pattern refused runs it could have made**
  ([#154](https://github.com/NickLiapin/tdcv2/issues/154)). The engine only moved the values it had drawn
  between rows, and a range that had missed a few of its values stopped the run: three names beside
  `1..9` make 27 rows, and a run of 15 went through on some seeds only. Now the row that repeats an
  earlier one draws its number, date or pattern again until the record is new, and no other row changes.
  Lists, packs, files and the cases of a `<mix>` keep their shares and move as before, a number keeps the
  shares of its `length=`, a list the shares of its lengths, an empty cell stays empty, and a number with
  `anomaly_flag=` keeps its first draw. `uniq="true"` on a sequence with several fields works the same
  way. When every list in the group has equal shares, every `count` up to the number of combinations
  runs, from every seed. **Rows of such groups and sequences change once, where a combination used to
  repeat.**
- **A `<uniq>` group over references to a pool broke their `filter=`**
  ([#184](https://github.com/NickLiapin/tdcv2/issues/184)). To part two rows with the same members the
  engine traded members between rows, and a row could get one its own filter refuses: a nurse from
  another clinic. Now the row that repeats an earlier one is given other members that its filters
  accept, and no other row changes unless that row has nothing left to take. Every count up to the
  number of possible combinations runs, from every seed, and the refusal names that number exactly.
  **Rows of such groups change once, where a combination used to repeat.**
- **A `filter=` can read another reference of its own `<uniq>` or `<distinct>` group**, such as
  `filter="dept == Lead.dept"`. The filter used to see an empty value there: the run stopped with "no
  member satisfies", or the filter was not kept. On the streaming engines TypeScript stopped with
  `Maximum call stack size exceeded`.
- **`nested()` lost data when a sequence had both its own value and a named part**
  ([#134](https://github.com/NickLiapin/tdcv2/issues/134)). Python and C# lost the value, Rust the
  part, and Java one or the other by engine. Both are there now: the value under the name,
  `AgeGroup`, and the part under its full one, `AgeGroup.scheme`, as in `toArray()` of TypeScript.
- **A pack over a CSV drew the heading of the file as a value**
  ([#135](https://github.com/NickLiapin/tdcv2/issues/135)). A pack with `file:` and a numbered
  `column:` takes `header: true` now, as `<gen type="file">` does. `header="true"` works on a plain
  list with no `column=` too, where it was ignored.
- **A line of a pack's header that did nothing passed without a word.** A misspelt key such as
  `wieght:`, `weight:` in a pack without `file:`, or `weighted: yes` instead of `true` left the pack
  drawing something else. Each is an error now (`TDC170`) that names the line, when a config asks for
  the pack. A line that starts with `#` is a note, and an indented line goes on with the value above
  it. **A pack with a key of its own, such as `license:`, stops until the line is a note.**
- **An output filter on an empty cell stopped C#**
  ([#112](https://github.com/NickLiapin/tdcv2/issues/112)) with `Object reference not set to an instance
of an object`, on the in-memory engine. It prints what the other four print.
- **`max()` and `min()` with a list beside other values gave a wrong answer or stopped the run**
  ([#158](https://github.com/NickLiapin/tdcv2/issues/158)). `max(3, L)` answered `3` for the list
  `8;9`. Every list among the arguments gives its elements now, one made by `split()` too, which
  `check` used to refuse there.
- **`max(10, Score)` answered `10` where `Score` held text**
  ([#124](https://github.com/NickLiapin/tdcv2/issues/124)), while `max(Score, 10)` stopped the run. Both
  stop now and name the column, and in a condition both are false.
- **`count()` of an empty cell was 1 in a condition**
  ([#159](https://github.com/NickLiapin/tdcv2/issues/159)). An empty cell is an empty list there, as the
  documentation says, so `count(N) == 0` is true and a condition on its `mean` or `max` is false.
- **`decimals=` was ignored when a formula handed back a column as it is**
  ([#125](https://github.com/NickLiapin/tdcv2/issues/125)). `Qty > 5 ? Price * 0.9 : Price` with
  `decimals="2"` rounded one branch and not the other. **Such a column prints rounded values now.**
- **`.5` in `points=`, `upper=` and `lower=` was read as 5**
  ([#117](https://github.com/NickLiapin/tdcv2/issues/117)), so the drawing had another shape. A number
  too large to hold, such as `1e400`, printed `NaN` on every row; `check` refuses it now.
- **A sample with numbers like `1.5e-3` lost its decimals under `read="quantile"`**
  ([#118](https://github.com/NickLiapin/tdcv2/issues/118)), and every row printed `0`. The exponent
  counts now: `1.5e-3` has four decimals. TypeScript stopped when a sample had more than 100.
- **Python stopped on a number of more than 28 digits with its decimals**
  ([#126](https://github.com/NickLiapin/tdcv2/issues/126)) with `decimal.InvalidOperation`. It prints
  what the other four print.
- **`is_empty()` asked of a blank cell left the formula blank**
  ([#160](https://github.com/NickLiapin/tdcv2/issues/160)). A formula that reads an empty cell is
  empty, so `is_empty(N) ? 0 : N` never gave the `0`. The question no longer counts as reading the
  cell. A typed column over such a formula is required, not nullable.
- **A cell of spaces emptied a formula in Java, C# and Rust.** `len()` of two spaces is 2 there too.
- **A large `<uniq>` run kept its temporary files beside the config**
  ([#157](https://github.com/NickLiapin/tdcv2/issues/157)), so a config in a folder that cannot be
  written to stopped with a system error, and in some languages went to the in-memory engine
  instead. The files go to the system's temporary folder now; `TMPDIR` (`TEMP` on Windows) names
  another one, and a folder that cannot be written to is named in the error.
- **A run that failed or was stopped left its temporary files behind**
  ([#157](https://github.com/NickLiapin/tdcv2/issues/157)). Ctrl-C, `kill` and a closed terminal
  remove them now, and the `.partial` file beside the output with them.
- **Two runs with one `-o` wrote into one `.partial` file**
  ([#164](https://github.com/NickLiapin/tdcv2/issues/164)), and the output could hold rows of both.
  Each run has a file of its own now, and the output is the whole file of the run that finished
  last. With `--progress`, such a pair could also stop on the status file; it no longer does.
- **A frame, a background or a clip rectangle in an SVG turned the line into noise**
  ([#150](https://github.com/NickLiapin/tdcv2/issues/150)). `type="pattern"` measured every shape in
  the file, so a line inside a `<rect>` became a band as tall as the rectangle. A rectangle with every
  other shape inside it is left out now, and beside a single line so are the other `<rect>`, `<circle>`
  and `<ellipse>`. **A pattern drawn from such a file prints other values.**
- **An arc whose flags are written together was misread**
  ([#151](https://github.com/NickLiapin/tdcv2/issues/151)). `A50 50 0 01100 50`, as minifiers write
  it, draws the same curve as `A50 50 0 0 1 100 50` now.
- **An SVG is read as a browser draws it** ([#152](https://github.com/NickLiapin/tdcv2/issues/152)).
  Shapes in comments, `<defs>`, `<marker>` and `<symbol>`, and shapes hidden with `display` or
  `visibility`, were part of the drawing; they are not now, and a shape that `<use>` draws is. `d` is
  no longer taken from `data-d` or `inkscape:original-d`, the gap between two parts of one path is not
  read as a line, and sizes in `px`, `mm`, `%` and the like and names such as `<svg:path>` are read.
  Broken path data gave another curve in each language, or `NaN`; now it stops the run, and the message
  quotes the place. **A pattern drawn from such a file prints other values.**
- **A PNG with a transparent colour was read as a solid picture**
  ([#170](https://github.com/NickLiapin/tdcv2/issues/170)). A grey or RGB file can name one colour
  as transparent, and many tools save it that way. That colour is empty space now, as it is in the
  same picture with an alpha channel. **A pattern drawn from such a file prints other values.**
- **A PNG that is cut off gave values in Java and C#**
  ([#171](https://github.com/NickLiapin/tdcv2/issues/171)), made from the rows that had arrived. All
  five refuse it now with `TDC285` and the same message, and a damaged one with it.
- **A data pack or an SVG that is not UTF-8 is refused by name, as a CSV is**
  ([#127](https://github.com/NickLiapin/tdcv2/issues/127)). From such a pack TypeScript and C# printed
  `�` for the letters; Python, Java and Rust said that its address is unknown, and one such file in a
  data folder stopped every run. A pack that the config does not ask for stops nothing now. An SVG was
  drawn by four of the five, and Python stopped with a system error.
- **A mistake in a pack's `DATE_LOCALE.json` is named where a date needs it (TDC170)**
  ([#191](https://github.com/NickLiapin/tdcv2/issues/191)). TypeScript stopped every run that named the
  folder, and the other four said that the locale is unknown or printed English months. A file that no
  date needs stops nothing.
- **Python printed other values than the other four languages for an SVG curve that runs straight up
  or down.** It multiplied in another order, which moves the last digit, and on such a curve the last
  digit decides which points share a position. **Such a config prints other rows in Python once.**
- **Several threads reading one `TDC` got wrong rows in Python**
  ([#167](https://github.com/NickLiapin/tdcv2/issues/167)), with no error, on the streaming engines: a
  column keeps the last row it worked out, and one thread read half of another's. Each thread gets
  the rows a single one gets now. In C# the same went wrong in one place, the `anomaly_flag=` of a
  column with `repeat=`.
- **TypeScript lost everything after 64 KB in `writeFile("/dev/stdout")`**
  ([#168](https://github.com/NickLiapin/tdcv2/issues/168)) when the reader of the pipe was slower than
  the program, with no error and exit code 0. Every byte arrives now, and a write that a full disk
  cuts short is an error on that write.
- **On Linux `/dev/stdout` could not be the output when stdout was a pipe**, as in
  `tdcv2 people.tdc -o /dev/stdout | gzip`: TypeScript and Java looked for the name of the pipe among
  the files and stopped with an error, and Rust, when run as root, put a file in place of
  `/dev/stdout`. The rows go into the pipe now, as in Python and C#.
- **TypeScript cut a long error report at 64 KB in a pipe**
  ([#123](https://github.com/NickLiapin/tdcv2/issues/123)), so a CI log could lose the last errors and
  the summary. The command waits until the report is out before it ends.
- **A long expression or a deeply nested pattern ended the run in a stack overflow**
  ([#163](https://github.com/NickLiapin/tdcv2/issues/163)). A sum of 3,000 terms was enough in
  TypeScript and one of 1,000 in Python; a pattern 3,000 groups deep in TypeScript and Java and one of
  300 in Python. A sum, a row of `||` or a ladder of `A ? 1 : B ? 2 : 3` may be of any length now. What
  nests has one limit in all five, 32 levels: the brackets of an expression had it already, and the
  middle of `A ? … : B`, every sign after the first in `!!A` and the groups of a `regex` or an
  `advanced_regex` have it too. **A config that nests deeper is refused** with `TDC100`, `TDC097` or
  `TDC130`.
- **TypeScript took `seed=""` for a seed** ([#137](https://github.com/NickLiapin/tdcv2/issues/137)):
  every run gave the same rows and said nothing. It is no seed, as in the other four: the run draws
  one and prints it. `check` warns about it (`TDC309`) in all five, and `tdc.seed("")` of the quick
  API draws a seed too.
- **TypeScript read the clock again on every call**
  ([#121](https://github.com/NickLiapin/tdcv2/issues/121)): with `value="now"` the row `getAt()`
  returned was not the row `toString()` had printed, and around midnight `today` was two days. One
  `TDC` object has one moment now, the one it was made at, as in the other four.
- **One `TDC` object asked a web service again for every reading**
  ([#162](https://github.com/NickLiapin/tdcv2/issues/162)). In TypeScript each `toString()`,
  `toArray()` or `writeFile()` sent every request again; in the other four languages a run on disk
  did, once it had more batches than the few held in memory. A service that does not answer alike twice
  then gave the records other values than the text. The object asks for each batch once now and keeps
  the answers, 4 MB a column in memory and the rest in a temporary file. In Python, Java and C# such an
  object writes its file with one worker, whatever number it is given; `parallel=` on the generator is
  how many requests may be out together. The command line splits a run with `--jobs` as before.
- **The IBANs of six countries had digits where the bank code is letters**
  ([#155](https://github.com/NickLiapin/tdcv2/issues/155)): Bahrain, Iraq, Jordan, Kuwait, Palestine and
  Qatar. Their check digits were right, but a validator that knows the structure refused them. They carry
  the four letters of a real bank now, such as `NBOK` or `QNBA`.
- **Phone numbers open with prefixes the country has given out**
  ([#156](https://github.com/NickLiapin/tdcv2/issues/156)). Twelve paths gave numbers of a wrong length
  or in ranges that do not exist, most of all `libya.phone`, `madagascar.phone`, `yemen.phone`,
  `east_timor.phone`, `guinea_bissau.phone`, `kiribati.phone` and `marshall_islands.phone`, where not one
  number was valid. Over a hundred more drew part of theirs from prefixes nobody has. `poland.phone`,
  `austria.phone` and `india.phone` mixed landlines into the mobile numbers they promise. libphonenumber
  accepts what every path gives now, except `france.phone` and `united_kingdom.phone`, whose numbers are
  kept for fiction, and the newest area codes of `usa.phone`. **These paths give other values than before.**
- **The birth date inside an identity number is a day that has been**
  ([#175](https://github.com/NickLiapin/tdcv2/issues/175)). A third or more of the Polish, Kazakh,
  Kyrgyz, Belarusian and Armenian numbers belonged to people not born yet, and dates such as 31 September
  came out. The three Norwegian packs and the Belgian, Danish, Rwandan, Qatari and Bahraini ones had the
  same fault. In the Danish number the seventh digit fits the century now, in the Rwandan one the sixth
  digit is the sex, and a Kazakh number that no check digit fits is drawn again. **These paths give other
  values than before.**
- **Numbers of five countries follow the published structure**
  ([#178](https://github.com/NickLiapin/tdcv2/issues/178)). `belarus.docs.personalNumber` has three digits
  of serial, `PB`, `BA` or `BI`, and a computed check digit. `kyrgyzstan.docs.inn` writes the date as day,
  month, year. In `italy.tax.vat` digits 8 to 10 are an office that issues such numbers. The New Zealand
  packs `docs.ird`, `docs.irdFormatted` and `tax.gst` stay under the highest number Inland Revenue
  accepts. `vietnam.geo.postalCode` has five digits, as since 2018, and begins with the code of a province.
- **The national check digits inside an IBAN are computed in twelve more countries**
  ([#177](https://github.com/NickLiapin/tdcv2/issues/177)): Poland, Finland, Croatia, Albania, Tunisia,
  Mauritania, Comoros, East Timor, Cape Verde, Angola, Mozambique and São Tomé and Príncipe. The two
  digits in front were right, but a bank in the country would have refused nine numbers in ten or more.
  That makes 29 countries with such a rule.
- **Arabic number plates carry letters that are on real plates**
  ([#176](https://github.com/NickLiapin/tdcv2/issues/176)). Seven packs drew from a range that also holds
  the stretching mark and letters of other languages. Egypt and Saudi Arabia have the 17 letters each of
  them uses, Morocco the seven series given out so far. Lebanon and Iraq write the letter in Latin script,
  and so do their packs now. In Sudan only the letter of Khartoum could be confirmed.
- **The Kurdish diagnoses are in Central Kurdish** ([#179](https://github.com/NickLiapin/tdcv2/issues/179)).
  `ku.medical.diagnosis`, `diagnosisMale` and `diagnosisFemale` were in another variety of Kurdish and in
  Latin letters. All 246 are in Arabic script now, like the rest of the locale.
- **Lists that a law or a standard changed are up to date**
  ([#180](https://github.com/NickLiapin/tdcv2/issues/180)): the provinces of Angola (21) and Burundi (5),
  the regions of Burkina Faso (17, most with new names) and Mali (19 and Bamako), the departments of the
  Republic of the Congo (15), the governorates of Iraq (19), the ISO codes of the Estonian counties, and
  the Danish holidays, without Store bededag. Bulgaria has the euro in `lb` and `tg` too, and Zimbabwe the
  Zimbabwe Gold in every locale that names it.
- **Small mistakes in the data packs are corrected**
  ([#181](https://github.com/NickLiapin/tdcv2/issues/181)). `common.book.isbn13` no longer gives numbers
  kept for sheet music, `common.dev.spdxLicense` has the current identifiers, such as `GPL-2.0-only`, and
  `common.finance.currencySymbol` has lost the sign of the French franc. No Finnish plate has the
  number zero. Five words that mixed two alphabets are in one, and 74 repeated values are gone from the
  lists.
- **An attribute on `<block>`, on a fixture or on `<map>` is an error (TDC015).** A `<block if="…">`
  printed every row, and `<before>`, `<after>`, the other tags around blocks and lines, and `<map>`
  took any attribute without a word. The message for `if=` and `each=` shows where they belong: on a
  `<line>`. `comment=` is still allowed
  ([#129](https://github.com/NickLiapin/tdcv2/issues/129)).
- **`lengths=` works on a `date`, an `advanced_regex` and a `formula` in Python and Rust.** They
  refused it, and they passed a `filter=` on a generator that does not read one
  ([#128](https://github.com/NickLiapin/tdcv2/issues/128)).
- **A mistake in `tdcv2.config.json` ended `tdcv2 pack` in a stack trace in Python, Java and C#**
  ([#131](https://github.com/NickLiapin/tdcv2/issues/131)). It is one line and exit code 2 in all
  five now. A byte order mark at the start of the file is skipped, a file that is not UTF-8 is refused
  by name, and `"dataPaths": null` is an error in Python and Java too. `_pack.json` is read the same
  way.
- **C#: a read-only file could not be written again**
  ([#132](https://github.com/NickLiapin/tdcv2/issues/132)). `tdcv2 format -w` ended in a stack trace,
  a run with `-o` in an error. The file is rewritten and stays read-only now, as in the other four.
  When nothing can be written there at all, `format -w` says so in one line in TypeScript and Python
  too.
- **`toColumns()` took a column of codes for numbers**
  ([#133](https://github.com/NickLiapin/tdcv2/issues/133)). Each language asked its own parser: `1D`
  was `1` in Java, `0x1F` was `31` in TypeScript, `1_000` was `1000` in Python, and Rust left a
  `5` with spaces around it as text. A number is now what it is in an attribute, in all five: digits,
  a sign, one point, an exponent, spaces around it aside. A column of anything else stays text.
- **Numbers that only some of the five read**
  ([#138](https://github.com/NickLiapin/tdcv2/issues/138)). One answer now:
  - a comma or a semicolon before the first expression of `if=` is refused (`TDC100`);
  - a no-break space around the dots of a range or the hyphen of `length=` is a space;
  - `decimals="05"` on `stat` is five;
  - a `length=` past 2147483647 is refused (`TDC083`), instead of a run that never ends;
  - `step=` and `plus=` past 285 thousand years are refused by `check` (`TDC247`, `TDC264`), and so
    are `1e400` in a distribution (`TDC089`) and in `timeout=` (`TDC069`), and `timeout="Infinity"`.
- **Java: a distance read from a column could wrap round to an ordinary date.** `plus="N d"` with
  `213503982334` in `N` printed the source date moved back by a day. The run stops now and names the
  row, as in the other four.
- **`stat` with `decimals=` rounds a mean and a median exactly**
  ([#139](https://github.com/NickLiapin/tdcv2/issues/139)). Over the single value `1.005`, `max` with
  `decimals="2"` printed `1.01` while `mean` and `median` printed `1.00`. They are worked out in
  whole numbers now, as a sum is, and a half goes away from zero in all of them.
- **`.5` and `5.` are numbers for a running total and a statistic**, in `base=` and in the cells they
  read. `base="abc"` is refused by `check` (`TDC090`); before, it stopped the run.
- **`round(0.49999999999999994)` is `0`**, not `1`.
- **An `http` reply was read differently in the five languages when it was not plain UTF-8**
  ([#140](https://github.com/NickLiapin/tdcv2/issues/140)).
  - A reply in another encoding, such as Windows-1251, stopped Python with a decoding error even
    under `on_error="empty"`, and printed `�` for every letter in the other four. It is a failed
    batch now, `answered with text that is not UTF-8`, and follows `on_error=`.
  - A byte order mark at the start of a reply stayed in the first value, except in TypeScript.
  - A reply with CRLF line ends left a carriage return at the end of every value.
- **What a data pack said and nothing read was dropped without a word**
  ([#141](https://github.com/NickLiapin/tdcv2/issues/141)). In the body of a pack generator a second
  `<data>`, `<gen>` or `<valid>`, a `<block>`, a `<pool>`, a `<uniq>` or `<distinct>` around whole
  sequences, a misspelt tag and the first of two sequences with one name had no effect. Each is
  `TDC170` now, at the `value=` that asks for the pack. **A pack with such a tag no longer runs.**
- **A weight in a data pack may be a fraction**, such as `0.5`
  ([#141](https://github.com/NickLiapin/tdcv2/issues/141)). A file named by `file:` took one and a list
  written in the pack refused it. Both take a number, zero or more, as `weight=` in a config does.
  `0x10` is no longer read as 16 there.
- **The suggestion for an unknown template address no longer changes from run to run**
  ([#142](https://github.com/NickLiapin/tdcv2/issues/142)). When several addresses are equally near,
  Python's `check` and Java's quick API named a random one. All five name the first in the alphabet.
- **`baseDir` names the project in all five languages**
  ([#143](https://github.com/NickLiapin/tdcv2/issues/143)). A config given as text belongs to the
  folder its `baseDir` names: the `tdcv2.config.json` found from there gives the packs and the
  language. Java read neither from it, and Python only the language, so the same call ended in
  `unknown template path` there and worked in the other three. A `baseDir` given beside a config
  file is the one that counts too.
- **An option that makes no sense is refused by name**
  ([#143](https://github.com/NickLiapin/tdcv2/issues/143)). `engine: 5` and `mode: "foo"` ran in
  TypeScript as if nothing had been asked, and `count: -1` gave an empty text and a run of -1 rows
  in all but Rust. The constructor now stops with the option and what it takes:
  `invalid count "-1" — expected a non-negative integer`. An empty `mode` and
  `mode: "sequential"` are refused as options too; a config still says `mode="sequential"` itself.
  In Python a whole number is a `seed` as its text is: `seed=5` raised an `AttributeError`.
- **Columns come in the order of the config in Rust and Java too**
  ([#143](https://github.com/NickLiapin/tdcv2/issues/143)). `to_columns()` in Rust gave them in the
  order of the alphabet for a run in memory, and in the order of the config for a streamed one.
  Java put the flag and the constants of a sequence with `if=` branches before the sequence.
- **Editor completions after a `>` in a value and after a `_`**
  ([#144](https://github.com/NickLiapin/tdcv2/issues/144)). The language server took the last `>`
  for the end of a tag, so nothing was offered after `<gen if="A > 1"`, and nothing after
  `<before_`. It now reads a tag as the engine does: quotes, comments and the raw body of `<data>`
  and `<map>` hold no tags. After `</` it offers the element that is open, and no longer the tags
  that could stand inside it.
- **A condition compared with a column declared below it, and the engines read it differently**
  ([#192](https://github.com/NickLiapin/tdcv2/issues/192)). In `if="Tier == Kind"`, in
  `contains(Tier, Kind)` and in `missing_when=`, memory took a `Kind` declared further down for the
  word and disk took it for the column. A column whose condition named itself,
  `<sequence name="Gold"><gen if="Tier == Gold" …>`, ended a disk run with a stack overflow in
  TypeScript, Java, C# and Rust. Such a name is `TDC308` now, as it always was on the left of a
  comparison. In quotes, `Tier == 'Gold'`, it is the word.
- **A pool built in the row called a column below it undeclared**
  ([#145](https://github.com/NickLiapin/tdcv2/issues/145)). When a member of a `per="row"` or
  `renew=` pool read a column that stands after the pool, `check` said that there is no such
  sequence, or that `filter="tier == Kind"` can never match. It now says that the column is declared
  below (`TDC308`, and `TDC240` for a `filter=` and the `<data>` of a `<case>`) and to move it above
  the pool.
- **Attributes that were accepted and did nothing are refused**
  ([#146](https://github.com/NickLiapin/tdcv2/issues/146)). Each of these passed `check` and left
  the column as if the attribute had not been written. **A config that has one no longer runs;** the
  message says what to write instead.
  - One attribute waiting for another: `missing_as=` without `missing=`, `anomaly_factor=` without
    `anomaly=`, `period=` without `amplitude=` and the reverse, `decimals=` on a file without
    `read="quantile"`, `delimiter=` without `column=` (`TDC015`).
  - `value=` on `file`, `formula`, `http`, `pattern`, `running`, `stat` and `timeseries`, and `local=`
    on anything but a date or a template (`TDC015`).
  - On a date: `oldest=` and `youngest=` without `value="birth"`, `precision=` where no date is drawn
    from a range (`TDC015`), and `anomaly=` when the date does not print as a number (`TDC243`).
  - Beside `distribution=`: a parameter of another distribution (`TDC089`) and `first_zero=`
    (`TDC088`).
  - `if=`, `name=` and `type=` on a `<data>` inside a `<case>`: a false condition printed the text
    all the same (`TDC015`).
- **`check` passed a date format that prints nothing or prints a stray letter**
  ([#146](https://github.com/NickLiapin/tdcv2/issues/146)). `format=""` left every cell empty, and
  `LT` and `LTS`, the hour in Moment, printed `10/18/2024T`. Both are `TDC152` now. `LTHH:mm` is a
  date, a `T` and an hour, as before.
- **`header="maybe"` on a plain list passed `check` and stopped the run**
  ([#146](https://github.com/NickLiapin/tdcv2/issues/146)). It is `TDC289` now, with its line, on a
  list and on a column alike.
- **Python, C# and Rust took other characters for spaces than TypeScript and Java**
  ([#147](https://github.com/NickLiapin/tdcv2/issues/147)). `${{V | json:;}}` cut the characters
  U+001F and U+0085 off the ends of an element in Python and U+0085 in C#, and an attribute with a
  byte-order mark or one of these beside a number, a date or a share ran in some languages and was
  refused in others. All five have one set now: the space, the tab, the line breaks, every Unicode
  space, the no-break one among them, and the byte-order mark.
- **A locale with spaces around it passed `check` and was not found by the run**
  ([#147](https://github.com/NickLiapin/tdcv2/issues/147)). With `local=" de "` on `<env>` dates were
  printed in English without a word, and a template stopped the run. `check` reads `local=` as the run
  does now: `TDC217` on a template, a `TDC272` warning on a date, and the same for an empty `local=""`.
- **Rust accepted `<switch on=" G ">`** ([#147](https://github.com/NickLiapin/tdcv2/issues/147)) and
  gave every row its `<default>`. It is `TDC134`, as in the other four.
- **`<int v=" 5 "/>` in a `<compute>` passed `check` and stopped the run** everywhere but in Python
  ([#147](https://github.com/NickLiapin/tdcv2/issues/147)). It is 5, as `<list v="5, 6"/>` is a list
  of two.
- **Rust was slow on a config of hundreds of columns**
  ([#148](https://github.com/NickLiapin/tdcv2/issues/148)). In memory mode, twelve rows of 800 columns
  took 18 seconds, and twice the columns eight times as long: each finished column was looked for in
  every expression of the config, again for every column. The same file takes 0.02 seconds now, and a
  pool that is built for every row is a third faster.
- **Three pages of the documentation named numbers their configs do not print**
  ([#149](https://github.com/NickLiapin/tdcv2/issues/149)). Self-checking said that 173 shipped orders
  come out without a tracking number, and it is 181; Relational tables named the wrong order keys and
  the wrong split of the paths; Number counted 16 leading zeros where there are 15. The check of the
  examples reads the message of a run that stops now, and numbers in the text beside an example.
- **A Parquet column says when a value is not of its type.** In Node a space in a `double` column was
  written as `0`, and `0x1F` as 31; the other four refused both, and now all five do. An offset that
  no clock shows, as in `2024-01-01T00:00:00+99:99`, moved the instant by four days and is refused.
  The year `0000` is refused in a `date` and in a `timestamp` column too: dates live in the years 1
  to 9999, as they do everywhere else.
- **In Python a Parquet column of dates is required again.** Beside a list that can be empty, and in
  a list of dates that can be empty, the column of dates was declared nullable. The other four
  declared it required, so the files differed.
- **A formula with no answer leaves its cell out of the row in Python.** Where a formula reads a
  column outside its `parent=`, `to_array()` gave the name with an empty text. The other four leave
  the name out, as Python does for every other column without a value.
- **C# leaves no empty file beside a folder.** `-o out`, where `out` is a folder, is refused in all
  five; C# had made an empty `out.partial` first, and left it there.
- **The quick API takes numbers and booleans.** `first_zero=True` was refused in Python, and
  `tdc.seed(42)` failed in Python and in plain JavaScript with an error about a method. In plain
  JavaScript `tdc.gen.number.many(5, 50)` ignored the `50` and drew from 0 to 9. A number or a
  boolean now becomes the text a config would hold, in TypeScript, Python and C#; an option that is
  `undefined` or `None` counts as not given; and a list is refused by the name of its argument.
- **The advice to install a pack names a pack that exists.** Under `.locale("ru-RU")` all five
  advised `tdcv2 pack add ru-ru`. The Russian pack is called `ru`, and the advice says so now.
- **An attribute written twice in one tag is refused**
  ([#183](https://github.com/NickLiapin/tdcv2/issues/183)). A `<gen>` with both `value="1..9"` and
  `value="100..200"` drew from the second, and neither `check` nor the run said that the first was
  thrown away; Rust read the first of two `if=` instead. The message names the tag and the line where
  the attribute stands already. It applies to every tag, and to a data pack too.
- **`each=` walked only a sequence with `repeat=`**
  ([#161](https://github.com/NickLiapin/tdcv2/issues/161)). A list in a `<mix>`, in a `<switch>`, in
  a named field or on the member a pool reference took is a list for `count()` and for Parquet, and
  a line over it was refused with TDC207. It prints a line per element now: `each="Basket"`,
  `each="Client.phones"`, `each="Doctor.phones"`. Where the list is in a field, the refusal names
  the field.
- **`each=` over a list that stands beside other text is refused with TDC207.** The whole value is
  one text there, and the line cut it at every comma, the text included. `each="Client"` is refused
  too when the list is in a field of `Client`: it printed nothing.
- **`_item_id` leaves room for every list of the config**, in the order they are written. **Where a
  config has a list in a `<mix>`, a `<switch>`, a field or a pool member beside the walked one, the
  ids are other numbers once.**
- **A misspelt position of a walked list is met with the right name in all five.** `${{Tags._lst}}` on
  a line with `each="Tags"` is answered with "did you mean `Tags._last`"; Python, Java, C# and Rust
  said that `Tags` has no fields.
- **A counter in the quick API started again after 512 values**
  ([#136](https://github.com/NickLiapin/tdcv2/issues/136)), and so did a `timeseries` and a list, a file
  or a date with `order="sequential"`. They go on now, however many values are taken.
- **Threads that shared one quick API object** got a value twice or an error in Python, Java and C#. They
  take turns now.
- **A counter inside a data pack is refused** ([#136](https://github.com/NickLiapin/tdcv2/issues/136)). A
  pack is asked for one value per row and knows no row, so `increment` printed its first number on every
  row. `check` answers with `TDC170`; the counter goes into the config that draws from the pack. **A
  config that draws from such a pack no longer runs.**
- **`_count`, `_first` and `_last` inside a data pack are refused**
  ([#190](https://github.com/NickLiapin/tdcv2/issues/190)), for the same reason: `_count` was 1 on every
  row, and in a pack with a `percent=` it was the row's number. Read them in the config that draws from
  the pack. `_total` stays, because it is the same on every row. **A config that draws from such a pack
  no longer runs.**
- **A space in the argument of a filter counts**
  ([#130](https://github.com/NickLiapin/tdcv2/issues/130)). `${{W | replace:_, }}` deleted the
  underscore instead of putting a space, and `${{W | replace: ,_}}` changed nothing. The spaces at
  either end of an argument of `replace`, `group` and `mask` are read now. Not read are the one space
  before the next `|`, and the one before `}}` when there is one after `${{` too. **If you write a space
  after the colon**, as in `replace: -,/`, take it out: it is part of what is looked for.
- **`distribution="zipf"` was slow in a run that makes a row at a time**
  ([#120](https://github.com/NickLiapin/tdcv2/issues/120)). Its table of `n` ranks was worked out again
  for every row, and so was the table of `poisson`. A table is kept now: 1,000 rows over 10,000 ranks
  took from 3 to 8 seconds and take less than half a second. The values are the same.
- **`<assert that=>` on a run of 0 rows in TypeScript**
  ([#122](https://github.com/NickLiapin/tdcv2/issues/122)) read the name of a blank total instead of the
  blank, so `Total >= 0` stopped the run and `Total` alone passed. It answers as the other four do.
- **Python takes the time and the folders as Python writes them**
  ([#119](https://github.com/NickLiapin/tdcv2/issues/119)). `now=time.time() * 1000` is a float, and a
  date came out as `2025.0-12.0-30.0`. `base_dir=`, `packs_dir=` and `data_paths=` take a string as
  well as a `Path`, as `config_file=` does.
- **A `lambda=` or `n=` past its limit is named as it was written** in Java and C#, which wrote `800.0`
  and `2147483647`.
- **Python did not see `prev()` behind a sign.** `expr="-prev(A, 5)"` in the column `A` was refused with
  `TDC240`, and without `mode="sequential"` the run stopped where `check` should have said `TDC331`.
  Both work as in the other four languages now.
- **`check` took the square of the length over a long run of `${{` that nothing closes.** 120,000
  characters of them in a `<data>` or in the address of a pack took seconds, in all five languages. A
  text is read once now. What is reported is the same.

## [0.8.0] — 2026-12-29

### Fixed

- **Shares were far off in files shorter than 100 rows**
  ([#78](https://github.com/NickLiapin/tdcv2/issues/78)). A share was exact on every hundred
  rows and a random sample inside it, so 20 rows of `percent="50,50"` could come out 13 and 7.
  Now shares in whole tens are exact in every 10 rows, multiples of five in every 20, three
  equal shares in every 30, and any whole-number percents in every 100, where every ten rows
  in between are about one row off and always less than three. The same holds for `text`, `<mix>`,
  a `file` list, `read="quantile" sample="exact"`, `weight=`, the lengths of `repeat=`, a pack that keeps shares, a weighted
  choice in `advanced_regex`, the members of a pool, and every share inside a group or a
  branch. A weighted pack such as names or cities, whose counts add up to more than any run,
  strayed by up to 35 rows in 10,000 for a common value; now it is within two or three. A run
  is still the start of a longer one. **Values of columns with shares change once.**
- **Linked CSV rows did not come out in equal shares**
  ([#79](https://github.com/NickLiapin/tdcv2/issues/79)). Fields that share `row="K"` picked
  the line of each row at random: over a file of four lines, 1,000 rows gave 234, 267, 266
  and 233. Now every line comes up equally often, 250 times each, as in a plain list.
  When every field of the link stands under one `parent=`, or in one branch, the shares are
  counted over the rows of that group, with `weight=` too. **Values of linked columns change
  once.**
- **A `per="Day"` pool gave other values under `--jobs`**
  ([#83](https://github.com/NickLiapin/tdcv2/issues/83)). When `Day` is a date that draws a time
  and prints none, a member with `of="Day"` measured from the hidden time of whichever row built
  the table, and rows of the same day built it from different ones. A member now measures from
  what `Day` prints: midnight for `YYYY-MM-DD`, the first of the month for `YYYY-MM`. A `Day`
  printed without its year (`DD.MM`) names no one date and is refused with `TDC240`. **Values of
  such members change once.**
- **`stat` and `running` stopped at a number with an exponent**
  ([#84](https://github.com/NickLiapin/tdcv2/issues/84)). `0.1 + 0.2 - 0.3` prints as
  `5.551115123125783e-17`, and a run that met such a row ended with "is not a number". It is
  counted now, exactly. In Rust a total longer than 38 digits is exact too, where it used to
  overflow.
- **Python, Java, C# and Rust: `'\t'` in an expression meant the letter `t`**
  ([#85](https://github.com/NickLiapin/tdcv2/issues/85)). `count(split(V, '\t'))` gave 1 for a line
  of three tab-separated cells, and 3 in TypeScript. `\t`, `\n`, `\r`, `\b`, `\f` and `\v` are the
  characters they name in all five now.
- **A `<uniq>` group let rows with a blank repeat**
  ([#86](https://github.com/NickLiapin/tdcv2/issues/86)). When `parent=`, `if=` or a `<switch>` with
  no matching `<case>` left one member empty, the row was left out of the group, and `a` beside a
  blank came out several times. A blank counts as a value now: no such record repeats, and a run
  that needs more of them than the values allow stops and says how many there are. References to
  a pool follow the same rule. **Rows of such groups change once.** In TypeScript a `<uniq>` of
  pool references with `parent=` or `filter=` on a column above the group stopped the run; it works
  now, as in the other four.
- **`count="0"`: Python and Java crashed, and `<before>` and `<after>` printed a row that is not
  there** ([#87](https://github.com/NickLiapin/tdcv2/issues/87)). An `<after>` that read a `stat`
  or a `running` stopped Python and Java with an index error, and elsewhere the two fixtures
  printed the values row 1 would have had. In a run of 0 rows a column is blank in all five now,
  `_count` and `_total` are `0`, and `_first` and `_last` are `false`. `<assert that=>` reads the
  same values.
- **`http`: a reply that ended with an empty value was counted one line short**
  ([#90](https://github.com/NickLiapin/tdcv2/issues/90)). The last line break of a reply was always
  dropped, so `a`, `b` and an empty value stopped the run with
  `returned 2 line(s) for a batch of 3`, and under `on_error="empty"` the whole batch came out
  blank. It is dropped now only when the reply has one line more than the batch asked for.
- **`tdcv2 format` moved a comment out of its tag**
  ([#91](https://github.com/NickLiapin/tdcv2/issues/91)). A comment after the last child of a tag,
  or alone in one, came out after the closing tag, sometimes at the very end of the file, and a
  second pass moved it again. It stays where it was written, and a second pass changes nothing.
- **TypeScript: `toArray()`, `iterate()`, `getAt()` and `toColumns()` left columns out**
  ([#88](https://github.com/NickLiapin/tdcv2/issues/88),
  [#89](https://github.com/NickLiapin/tdcv2/issues/89)). They read the declared sequences only, so
  a column named by `anomaly_flag=` or by the `flag=` of a `<mix>` was missing, and a `<pool>` with
  `per=` came as nothing at all or as a column of `null`. They read every column of the run now, as
  the other four libraries do.
- **`<switch>` on a built-in or on a pool of the row was refused**
  ([#92](https://github.com/NickLiapin/tdcv2/issues/92),
  [#93](https://github.com/NickLiapin/tdcv2/issues/93)). `on="_count"`, `_first`, `_last` and
  `_total` worked in TypeScript only, and the other four stopped with `TDC134`. Rust refused a
  field, the `_length` and the `_renewed` of a pool with `per=` as well, and Rust and C# a column
  named by `anomaly_flag=`. All five take them now.
- **A `filter=` in a pool of the row that compares with a column of the row**
  ([#94](https://github.com/NickLiapin/tdcv2/issues/94)). In a `<pool>` with `per=`,
  `filter="tier == Tier"` with `Tier` a column of the row is a working filter, and C# refused it
  as one that can never match (`TDC225`). The other side of it: when the column really cannot
  match any member, TypeScript and Java said nothing at the check and stopped on the first row.
  All five accept the first and report the second.
- **A flag column inside a `<pool>` was refused**
  ([#95](https://github.com/NickLiapin/tdcv2/issues/95)). An `if=` on the `flag=` of a `<mix>` or
  the `anomaly_flag=` of a `<gen>` of the same pool stopped Python, Java and C# with `TDC215`, and
  `parent="Spike.true"` on an `anomaly_flag=` column stopped Rust and C# with `TDC035`. All five
  read both, in a pool and in `<env>`.
- **An `if=` or a `missing_when=` in a `<pool>` on a column declared below it**
  ([#97](https://github.com/NickLiapin/tdcv2/issues/97)) read the name as a word, in all five and
  with no message: `if="Kind == a"` held for no member, and `if="Spike"` for every one. It is
  `TDC308` now, as it is outside a pool: a condition reads only the columns declared above it.
- **`local="zh-CN"` printed Traditional Chinese, and an address in the wrong case ran in some
  languages** ([#96](https://github.com/NickLiapin/tdcv2/issues/96)). A locale is read in any case
  now: `zh-CN` is `zh-cn`, `RU` is `ru`. An address is matched letter for letter: Java, C# and
  Rust took `person.lastname`, `USA.geo.city` or `person/lastName` where TypeScript and Python
  refused, and on Linux some of these were refused too. All five answer `TDC071`.
- **`of=` on a date from a pool the row builds**
  ([#98](https://github.com/NickLiapin/tdcv2/issues/98)). `<gen type="date" of="P.d">` over a `per="row"`, `per="Day"` or `renew=` pool
  was accepted, and the run then stopped, or printed a date measured from the first member.
  Each cell of such a field is a list, whatever the count, so `of=` and `plus=` on it are
  `TDC240`, as they are on a column with `repeat=`.
- **Python, Java, C# and Rust: a guard in front of `&&` or `||` did not guard**
  ([#99](https://github.com/NickLiapin/tdcv2/issues/99)). Both sides were computed first, so `N > 0 && 10 % N == 0` stopped the run on
  a row where `N` is 0. The right side is computed only when the left has not settled the
  answer.
- **Numbers past what a double holds, and distributions at their edges**
  ([#102](https://github.com/NickLiapin/tdcv2/issues/102)). An `anomaly=` on a number of more than fifteen digits printed invented
  digits or `1.69e+25`; the multiplication is exact now. `decimals=` on a `stat` sum, min or
  max, and on a whole-number formula, rounds the digits that are printed: 1.005 gives 1.01, not
  1.00. A distribution never prints a number past its `min` or `max`: with `max="0.125"
decimals="2"` it was 0.13 and is 0.12, and limits with no such number between them are
  `TDC089`. A value past the range of a number stops the run where `Infinity` was printed.
  `gamma` with a `shape` of some thousands and more came out far below its mean; the series is
  carried to its end now, and `shape` is capped at 1,000,000. `erf` and `erfc` answer for any
  number. **Such values change once.**
- **C#: the last milliseconds of the calendar**
  ([#103](https://github.com/NickLiapin/tdcv2/issues/103)). An offset from `9999-12-31T23:59:59.999` could lose a millisecond or stop
  the run.
- **Long dates in Galician, Lithuanian, Basque and Mongolian**
  ([#104](https://github.com/NickLiapin/tdcv2/issues/104)). `LL` printed `7 de de abril de 2024` in Galician, and the month in its bare
  form in the other three: `2024 m. sausis 26 d.` is `2024 m. sausio 26 d.` now.
- **TypeScript, Python and Java: an exception named the first warning**
  ([#108](https://github.com/NickLiapin/tdcv2/issues/108)). When a config had both, the message of `TdcDiagnosticError` quoted a warning
  that stood above the error. It quotes the first error now, as C# and Rust did.
- **A data file in another encoding**
  ([#100](https://github.com/NickLiapin/tdcv2/issues/100)). A `.csv` or a list saved as Windows-1251 or UTF-16 printed `�` for its letters in
  some languages and ended with an unexplained error in others. The run stops now and names the
  file: `"people.csv" is not UTF-8 text — save it as UTF-8 and run again`. A config is read the same
  way.
- **`tdcv2 format -w` replaced a link with a file and dropped a broken `<map>` row**
  ([#101](https://github.com/NickLiapin/tdcv2/issues/101)). It rewrites the file a link points to now, keeps the permissions, and puts the new
  text in place only when all of it is written. A row it cannot read stays as it was; in
  `<map>a:1, b</map>` the `b` used to vanish together with the warning about it. TypeScript lays
  out `<group>` as the other four do, and columns with wide letters line up the same in all five.
- **Attributes that were accepted and did nothing**
  ([#105](https://github.com/NickLiapin/tdcv2/issues/105)). `percent=` belongs to `text` and `number`, which have a list to share out; on any other
  generator it is `TDC015` now. To choose between generators by share, use `<mix>`. A `decimals=`
  that is not a whole number from 0 to 10 is `TDC316` with `read="quantile"` too, `<case is="">`
  is `TDC137`, a `count=` past 2147483647 is `TDC020` where TypeScript and Python ran without
  end, and `type="map"` on a Parquet column is `TDC194`. Rust took `name=" A "` for `A`; it
  refuses the spaces now, as the others do. `--count` and `--jobs` past 2147483647 are refused.
- **`http`: `batch=` larger than the run**
  ([#106](https://github.com/NickLiapin/tdcv2/issues/106)). A batch is never larger than the run, so `batch="1000000000"` over ten rows no longer
  asks for the memory of a billion.
- **Files at their edges**
  ([#107](https://github.com/NickLiapin/tdcv2/issues/107)). An empty list file is refused in the same words in all five, a column number past the last
  column is `TDC062` however long it is, where Rust read the first column, and Java cuts a no-break space around a value as the
  others do.
- **One spelling of a number, and of an expression**
  ([#109](https://github.com/NickLiapin/tdcv2/issues/109)). Each language read some spellings the others refused. A number is digits 0 to 9 now, with a
  sign, a point and an exponent where they make sense: `0x1F`, `1_000`, `1d` and digits of other
  scripts are refused in every attribute, in a weight and in a file of measurements, and a
  no-break space around a number is a space. A length range that counts down, `3-1`, is
  `TDC083`. In an expression `.5` and `+2` are numbers, a name may hold letters of any script,
  and a comma left out or doubled, `['US' 'CA']`, is `TDC100`: TypeScript read such a list as if
  the comma were there. So are `'a'.len` and `max(1, 2).x`. A `formula` that answers `null`
  prints an empty cell in Python too, and in Rust a number exactly between two shortest
  spellings prints the one the others print. `decimals=` of a `pattern` goes up to 100.
  `check` names a broken set of characters in a `symbol`, such as `value="[z-a]"`, as `TDC099` in
  Python, Java, C# and Rust too, where only the run used to stop.
- **A config or a data file saved on Windows.** One config with one seed gave other bytes when an
  editor had saved it with `\r\n` line ends: the `\r` of a `<data>`, or of a quoted CSV field,
  that spans lines went into the output, in every implementation but Python. A byte order mark in
  front of a config stopped it with `TDC001` everywhere but C#, and in Python and Java the mark
  stayed in the first value of a list file. Both are now read as if the file had been saved
  without them.
- **Python, Java and C#: letters lost or refused on Windows when the output goes to a file or
  another program.** Python stopped at the first letter the system's encoding lacks, on
  `tdcv2 people.tdc > people.csv` and on `tdcv2 init` alike. In Java and C#,
  `tdcv2 format a.tdc > b.tdc` wrote `?` for such letters. All of it is UTF-8 now, as the rows of
  the other implementations already were.
- **Python on Windows ended the lines of every file with `\r\n`**, with `-o` and from
  `write_file()` alike, so the same config and seed gave other bytes there. They end with `\n`
  now, as in the other four. The files that `init`, `format` and `pack add` write were affected
  too, and in C# the record of installed packs.
- **TypeScript on Windows: `tdcv2 init` wrote the full path of the pack folder** into a project's
  config, `C:\Users\…\tdcv2-packs`, so the project could not be checked out anywhere else. It is
  `./tdcv2-packs` now, as on other systems and in the other four.
- **Python on Windows: `tdcv2 big.tdc | head`** ended with `[Errno 22] Invalid argument` when the
  reader stopped reading. It ends quietly now, as on other systems.
- **Rust: `src="file:///…"` with a space or a non-Latin letter in the path** was not found: the
  `%20` a URL writes them with was read as part of the name. On Windows the drive letter of such
  a URL, and of a `--registry file:///C:/…`, is understood too.
- **Java on Windows: a `?`, `:` or `*` in a pack address or a file name** ended in an
  `InvalidPathException` instead of the error that says there is no such pack or file.
- **Rust on Windows: no warning before a run that does not fit in memory.** `TDC200` and `TDC201`
  could not tell how much memory there is, and said nothing.
- **Python: `anomaly_flag` on a repeating column whose row drew no values** printed `false` on
  the streaming engines, where the other four print nothing. Values are unchanged.

## [0.7.0] — 2026-12-23

### Fixed

- **`--jobs` on a weighted choice in `advanced_regex` failed in Python, Java and C#**
  ([#67](https://github.com/NickLiapin/tdcv2/issues/67)). Python stopped with
  `Rendered.records() takes 1 positional argument`; Java and C# refused with the streaming
  engine's "not supported yet". `check` named engine 3 for such a config — engine 2 when the
  choice sat in a `<mix>`, a `<switch>`, an `if=` branch or one part of a composed value —
  while engine 1 always built it. A weighted choice anywhere in a sequence now routes to
  engine 1 in all five, `check` says so, and `--jobs` prints the rows one thread prints. No
  value changes.
- **`anomaly_flag` said `true` beside a value the spike had not moved**
  ([#68](https://github.com/NickLiapin/tdcv2/issues/68)): a `0` (0 × 10 is 0), a `0.00`, and
  every selected row under `anomaly_factor="1"`. The flag recorded the selection; it now
  records whether the printed value changed, on every engine and in all five. Values are
  unchanged. `anomaly_factor="1"` gets a warning, `TDC329`.
- **A spike that rounded to zero printed `-0`, `-0.0` or `-0.00` in Java, C# and Rust**
  (`-3` at `anomaly_factor="0.1"`), where TypeScript and Python printed `0`. A zero prints
  without a sign in all five, as `decimals=` already prints it.
- **A share inside a group was exact only over a long run**
  ([#70](https://github.com/NickLiapin/tdcv2/issues/70),
  [#74](https://github.com/NickLiapin/tdcv2/issues/74)). The rows under `parent=`, in a
  `<mix>` or `<switch>` case, and in an `if=` branch were numbered by their place in the
  parent's shuffled deck, so one hundred of them taken from the file could hold 29/39/32
  where `percent="33,33,34"` was asked for; an `if=` branch was dealt over the whole run and
  could miss by more. The rows of a group are now numbered 0, 1, 2 in the order of the file,
  and every hundred of them holds the share exactly, in all five implementations and on every
  engine. A counter in a group counts down the file: 1, 2, 3. The same holds for a compound's
  field used as a subject (`on="P.g"`, `if="P.g == 'x'"`), and for the values of a `repeat`
  of varying length, read one after another. **Values inside groups change once.**
- **More configs stream.** A share streams, and splits over `--jobs`, whatever picks its rows:
  a multi-key `<case>`, `<default>`, a nested `<switch>`, any `if=` condition, the branch with
  no `if=`, a bare `parent="P"`, and a parent that is a number, a pack, a formula, a `<mix>`
  or a `<switch>`. These went to engine 1 or 3 before. One case does not split: a config that
  asks a web service (`type="http"`) and picks rows by something other than a plain list keeps
  one thread, and `--jobs` says so.
- **`parent=` compares the value the parent drew, on every engine.** The streaming engines
  compared the drawn value and the in-memory engine the printed cell, so with `missing=`,
  `case=` or `mask=` on the parent one config had two answers. A value written in its printed
  spelling (`parent="Kind.ALPHA"` for `value="alpha" case="upper"`) is now the warning
  `TDC216`, which names the drawn spelling.
- **`check` named an engine that did not run the config.** A column with `uniq="true"` that holds
  a number, a pack or `parent=`, a weighted row of a file (`weight=` with `row=`) beside a literal,
  in a field, a branch or a `<case>`, and a pack that both keeps a share and rejects values with
  `<valid>` were sent to a streaming engine, which refused them and handed the run to engine 1.
  Nobody saw that on one thread. Split over threads — by `--jobs`, or on its own from 100,000 rows
  — Python, Java and C# stopped instead. Every such config is now routed to the engine that builds
  it, `check` says which and why, and a run of any size prints the rows. TypeScript could not
  draw from that last kind of pack at all.
- **More configs stream:** a pool reference with `parent=`, `uniq="true"` on a counter, and a
  `<distinct>` that holds a `<mix>`, a `<switch>`, a value with a literal beside it or a single
  `<gen if="…">`. They went to engine 1 before, or were refused under `--engine 2`.
- **A named `<data>` beside a `parent=` printed on every row** when TypeScript streamed the run.
  `<data name="c">` belongs to its sequence, so it is blank on a row the parent leaves out, as the
  other fields are and as the other four implementations print it.
- **A `uniq="true"` counter kept a run on one thread.** `--jobs` said the config held a compound
  column and could not be split. A counter gives every row a number of its own, so the run now
  splits, on its own from 100,000 rows. `uniq="true"` on a `type="http"` sequence still keeps one
  thread, and `--jobs` says why.
- **`uniq="true"` and `<distinct>`/`<uniq>` groups let repeats through in silence** when a member
  carried a literal: `<data>x</data>` beside the `<gen>` took the column out of the group, and
  switched `uniq="true"` off for a record. The same for a member with a single `<gen if="…">`.
  They are held to the group like any other.
- **A `<distinct>` inside a `<sequence>` printed different rows in memory and in the stream.**
  The replacement for a repeated value is now drawn from the same numbered stream everywhere.
  Values change in memory (engine 1) on the rows that had a repeat.
- **A `<distinct>` beside the parts of a composed value was not enforced.** With
  `<distinct>…</distinct><data>…</data>` in one sequence, engine 1 left equal fields as they
  were and engines 2 and 3 stopped with "too few distinct values". All of them repair the row.
- **A member of a `<uniq>` or `<distinct>` that names another member stopped the streaming
  engines.** `parent="A.2"` or `parent="A"` inside the group ended in a stack overflow, or in
  other rows than engine 1 gives when `A` had `missing=` or `mask=`. A member now reads the
  others as they were drawn, on every engine.
- **A formula, a date offset, or an `if=` sequence below a group followed the wrong value.** Under
  `parent="A.2"`, with `A` in a `<distinct>` or `<uniq>`, engines 2 and 3 compared the value from
  before the group settled the row. A bare `parent="C"` also stood on rows where the `<uniq>`
  member `C` was empty. Both follow the value the row prints.
- **`parent=` inside `<pool per="row">` or `<pool renew="…">` compared the printed cell**, so
  under a column with `case=`, `mask=` or `missing=` it picked other rows than the same `parent=`
  outside the pool. It compares the value drawn. Inside `<pool per="Day">` the members share
  the `Day` the rows print, and `parent="Day.…"` is about that one.
- **A `type="pattern"` member of a `<distinct>` differed between engines** once a value had to be
  redrawn: engines 2 and 3 read the curve as if the run were one row long.
- **Rust redrew a `type="timeseries"` or `type="pattern"` member of a `<distinct>` at the first
  row** of the series, whichever row was being repaired.
- **`${{R.s.a}}` was called a typo in Python, Java, C# and Rust** when the pool member `s` keeps
  its fields `a` and `b` inside a `<distinct>`. TypeScript printed it, and now all five do.
- **An empty cell in `lambda="M"` or another distribution parameter stopped the run in Python** on
  engine 1. The row comes out empty, as in the other languages.
- **A date measured from a `<distinct>` or `<uniq>` member could start from the date before the
  group changed it** — in Python on every engine, in Rust and C# on engine 1. It starts from the
  date the row prints.
- **`count()`, `at()`, `sum()` and the other list functions took a list for one element** almost
  everywhere but in a formula over a plain `repeat=` column, in all five. `count(A)` was 1 for
  `a;b;c` when the list came from a named field, an `if=` branch, a `<case>` of a `<mix>` or
  `<switch>`, or a member of a `<pool>`; and when the question stood in `missing_when=`, in
  `filter=`, in a distribution parameter such as `lambda="count(A) * 100"`, in `<assert>`, or
  inside a `<pool per="row">`. A value is a list wherever one `<gen>` with `repeat=` made the
  whole of it, each branch cut at its own `separator=`; on a row where another branch gave a
  single value, that value is a list of one, and an empty cell is an empty list. `check` follows
  the same rule, so `at(N.tags, 0)` is no longer refused with `TDC260` on a real list.
- **`uniq="true"` on a counter with `step="0"` printed one number on every row.** It is refused
  with `TDC218`. The memory warning `TDC299` is no longer given for a counter, which holds no
  column.
- **`check` did not read `renew=`.** An unknown function or a condition that does not parse was
  called valid, and the run stopped. It is checked like every other condition, in all five.
- **A distribution parameter could not read a `<pool per="row">`**: `mean="sum(Lines.price)"`
  was refused with `TDC240` over the pool's own name, while the same words in `expr=` worked.
- **`${{P.s.a}}` was printed as written in TypeScript and Rust** when `s` is a member of a
  `<pool per="…">` or `<pool renew="…">` that names one of the parts of its composed value.
- **A redraw with `missing_when=` asked about the repaired fellow member** on engine 1 in Python
  and C#, where the other languages ask about the one drawn. C# also redrew a `repeat=` member of
  a `<distinct>` with the elements of the first row.
- **`<distinct>` gave up after 64 or 100 redraws in Python, C# and Rust**, and after 1000 in
  TypeScript and Java, so a list with one rare value printed in one language and was refused in
  another. The limit is 1000 in all five.
- **C# wrote one `anomaly_flag` per row** for a `repeat=` inside an `if=` branch on engine 1. It
  writes one per value, as the others do.
- **`missing_when=` on a `<distinct>` member read the first row's columns** when engine 1
  redrew a repeated value. It reads the row being repaired.

- **A year written the Java way printed as letters**
  ([#69](https://github.com/NickLiapin/tdcv2/issues/69)): `DD.MM.yyyy` gave `28.11.yyyy` on
  every row and `check` called the file valid. Tokens that exist in Moment, Java or .NET and
  not here — `yyyy`, `yy`, `Q`, `w`, `W`, `X`, `x`, `k`, `E`, `G`, `g`, and the ordinals `Do`
  and `Mo` — are now refused with `TDC152` when they stand alone. For a year and an ordinal
  the error names the token to write: `did you mean "YYYY"?`. Words in a format (`by`, `of`,
  `Week`) are left alone, and `[yyyy]` prints the letters.
- **`format="DDD"` printed the day twice**: `055` for the 5th, on every row, and `check` called the
  file valid. `DDD` is the day of the year in Moment and Java; here it was read as `DD` and `D`.
  A letter repeated more times than its token has — `DDD`, `HHH`, `MMMMM` (`March3`), `YYYYYY`
  (`202424`), `LLLLL` — is refused with `TDC152`. Tokens of different letters may still stand
  without a separator: `YYYYMMDD`.
- **`<distinct>` around `<gen>`s without a `name=` compared nothing.**
  `<distinct><gen …/><gen …/></distinct>` printed `11` and `22` in silence, on every engine. It is
  the error `TDC343` now, which says to name the fields. So is a `<distinct>` around `<gen if="…">`
  branches, where one branch writes the row and there is nothing to compare.
  <!-- covers: ISO_TIME -->
- **`if="A != 1 and B != 2"` was refused without saying why**
  ([#71](https://github.com/NickLiapin/tdcv2/issues/71)). The hint for `TDC100` now names the
  operator: `Write && instead of "and".` The same for `or`.
- **Python, Java, C# and Rust did not say that `--jobs` had no effect**
  ([#72](https://github.com/NickLiapin/tdcv2/issues/72)). A number that cannot be honoured —
  the in-memory engine, or `uniq="true"` on a sequence — is now answered with the line
  TypeScript prints.
- **Java checked a date in its own order**
  ([#72](https://github.com/NickLiapin/tdcv2/issues/72)): an unknown `local=` came before a
  bad `format=`. It now reports in the order of the other four. Java also gains the checks it
  skipped: an unknown `local=` on `date.range` and `person.b_day` (`TDC153`), and a date
  measured from another in a run locale without date names (`TDC272`). Java and C# no longer
  judge the direction of a range that does not parse.

- **`country.usa.geo.city` failed in the Quick API of Java and Rust**
  ([#58](https://github.com/NickLiapin/tdcv2/issues/58)), where the short `usa.geo.city`
  worked. Both forms of the address answer in all five.
- **`--help` gave one memory figure for `--jobs` as if it held for every config**
  ([#73](https://github.com/NickLiapin/tdcv2/issues/73)). It says that the figure depends on
  the config.
- **`ireland.tax.vat`, `denmark.tax.vat` and `netherlands.tax.vat` gave numbers that a VAT check
  refuses.** The last digit or letter was random. They now carry the real check: an Irish number
  has the control letter of the PPS number, a Danish one is a valid CVR number, a Dutch one is
  built on a valid RSIN.
- **`canada.tax.bn`, `canada.tax.program_account` and `canada.tax.gst` failed the Luhn check** in
  nine cases out of ten. Every business number now passes it.
- **`guatemala.docs.cui`, `guatemala.tax.nit` and `el_salvador.tax.nit` had the wrong shape and no
  check digit.** The CUI now has its check digit in the ninth place and ends in a real department and
  municipality. The Guatemalan NIT is a serial of six to eight digits and a check digit or `K`,
  not a copy of the CUI. The Salvadoran NIT is 14 digits: municipality, date, serial, check
  digit.
- **Sixteen more identifiers had a random digit where the real number has a check digit.** They
  now compute it: `azerbaijan.tax.voen` and `azerbaijan.tax.vat`, `belarus.docs.unp`,
  `ghana.tax.tin` and `ghana.tax.tinCorporate`, `kuwait.docs.civilId`, `mauritius.docs.nid`,
  `montenegro.docs.jmbg`, `mozambique.docs.nuit`, `new_zealand.docs.nhi` and
  `new_zealand.finance.account`, `portugal.docs.cc`, `singapore.tax.uen` and `singapore.tax.vat`,
  `south_africa.tax.taxRef`, `united_kingdom.tax.utr`.
- **`france.phone`, `germany.phone` and `ireland.phone` gave numbers that could belong to
  somebody.** They now come only from the ranges the French, German and Irish regulators set aside
  for films: 10,000, 5,200 and 1,000 different numbers. The French and German numbers in
  `common.phone.e164` come from the same ranges.
- **After `tdcv2 pack add puerto_rico` without the `usa` pack, every config stopped with
  `TDC170`,** even one that only asked for `puerto_rico.phone`. Two of its files borrowed from
  `usa`. They no longer do, and the pack works alone.
- **`europe.tax.vat` was documented and no pack contained it,** so an installed copy could not use
  it. `tdcv2 pack add europe` now installs it.
- **`noise_correlation` near 1 came out far too weak.** The noise remembered 64 rows and forgot
  the rest, so `noise_correlation="0.999"` gave neighbouring rows a correlation of 0.98 and rows
  32 apart 0.50 where the attribute promises 0.968; at `0.99` rows 32 apart had 0.47 for 0.725.
  Now rows h apart correlate at `noise_correlation` to the power h, at every distance, for every
  value between −1 and 1, and every row has the spread `noise=` names. The value of a row still
  comes from its number alone: all engines and `--jobs` print the same rows, whatever `count` is,
  and a run costs one draw a row, about half of what it cost before. **Values of a column with
  `noise_correlation` change once.** A column without it keeps its values.
- **`mode="density"` with `interp="step"` put values where no bar stands.** The jump between two
  bars was read as a slope one grid cell wide: `points="0,0 50,100 100,100"` gave 364 of 200,000
  values below 50, where nothing is drawn. A bar now starts and ends exactly where it is drawn
  and takes exactly its share. The same holds for a vertical line in any `interp`. A drawing that
  lies on the floor from end to end is a uniform spread even when its points stand unevenly;
  before, half the values fell between the first two points of `0,0 1,0 100,0`.
- **`sin`, `cos` and `tan` lost digits on large arguments.** `sin(1000000000)` printed
  0.5458434962682148 for 0.5458434494486996, `sin(1000000000000000)` was wrong in its second digit,
  and past about 1e155 there was no answer at all. Whole turns are now taken off exactly for an
  angle of any size, and all three are within 3 ulp of the true value everywhere, next to their
  zeros and poles too.
- **`gamma`, `lgamma`, `digamma`, `beta`, `zeta`, `erfc`, `pow` and `gauss` keep every digit.**
  `zeta(0.0000000000001)` printed -0.49984457573488617 for -0.5000000000000919, `digamma` and
  `lgamma` lost most of their digits near a zero or a pole on the negative side, `beta(871431,
0.0000073)` lost ten, `pow` drifted by hundreds of ulp as the exponent grew, and `sinh` and
  `cosh` lost three digits above 709. Every function of the expression language is now within
  4 ulp of the true value. The last digits of a formula that prints all of them can change. In a
  generated column (`distribution=`, a seasonal wave) only a value printed to its 16th digit can.
- **The hints for `peak_at` were a day off.** `TDC252` and the hint for `phase=` said that
  `peak_at="182"` over `period="365"` is the first of July. Rows count from 0, so it is 181, and
  both now say so, as does the example in `TDC304`.
- **A date measured from another date read the printed text of its source, unless the source was a
  plain date column.** `<gen type="date" of="…" plus="…"/>` measured from a field of a record, a
  `<gen if="…">` branch, a case of a `<switch>` or a `<mix>`, a field of a pool, a member of an
  env-level `<uniq>` or `<distinct>`, or a pack that prints a date (`person.b_day`, `date.range`, a
  pack of your own). `format="DD.MM.YYYY"` on such a source stopped the run, and a format that
  prints no time lost the time without a word: `plus="6h"` counted from midnight. An offset now
  works from the date TDC generated in all of them, with any `format` and any `local`, in all five
  implementations, on every engine and over `--jobs`. When `<distinct>` draws a date again or
  `<uniq>` moves it to another row, the offset follows the date that ended up in the row.
  **Offsets from these sources change where the printed text had lost a part of the date.** Text
  that TDC did not generate as a date — a file, a text list, a web service — is still read as text
  and has to be `YYYY-MM-DD`.
- **An offset from a source with `missing_as="N/A"` in a branch, a case or a record stopped the
  run** on the first blanked row. The row now gets no date, as it does for a plain column.
- **`of=` naming a list is refused by `check`, wherever the list is.** A date with `repeat=` in a
  field, a case or a pool was found out by the run only; it is `TDC240` now. A column that has the
  same name as a repeating field of some pool is no longer refused by mistake.
- **`spread=` pushed values of a `pattern` past `y_range`.** With `y_range="0..100"` and
  `spread="20"`, a curve printed -20 at its floor and 106 at its top. A value that would leave the
  range now takes the end of it. Values inside the range do not change.
- **`fit=` outside `y_range=` is refused** (`TDC300`), by `check` and by the run. It put the whole
  drawing outside the axis it is placed on.
- **`weekdays=` on a range that holds no such day printed a date outside the range.**
  `range="2026-01-05..2026-01-06" order="sequential" weekdays="sat"` answered 10 January. `check`
  refuses it (`TDC250`), and a range only the clock knows, `value="today"`, stops the run. The same
  for a step that never lands on the day.
- **`weekdays=` and `precision=` beside `of=` were ignored.** They are refused with `TDC264`, like
  the other attributes that place a date's own draw.
- **A `pattern` with two drawings used one and dropped the other.** `points=` beside
  `upper=`/`lower=`, or either beside `src=`, is refused by `check` (`TDC244`).
- **`check` passed drawings the run refused:** `spread=` with `mode="density"`, an `ink_threshold=`
  outside 0 to 1, a `y_range=` that is not two numbers, and a file with nothing to read in it.
  They are `TDC285`, in the words the run uses.
- **`date.range` with a range that ends before it starts drew from the range turned round.** It is
  `TDC281`, like every other date range.
- **The note under `TDC089` names the parameters of the distribution you asked for.** It listed
  four of the nine, whichever one was wrong.
- **`${{_total}}` in a pack whose address is chosen by the row said 1 in TypeScript and C#.** With
  `value="common.${{Kind}}.code"` the pack's own text counted a run of one, while the same pack under
  a fixed address, and the other three implementations, gave the number of rows. It is the number of
  rows everywhere now.
- **`check` called configs valid that the run then refused.** Each of these is now an error with a
  code and a place, before the run:
  - an engine the config names that cannot build it: `engine="2"` beside a running total, a
    statistic, a unique column, a weighted choice, or anything else that engine does not take
    (`TDC342`, in the run's own sentence);
  - an `engine=` or `mode=` that does not exist, and `engine="2"` or `"3"` beside
    `mode="sequential"` (`TDC338`);
  - a list walked with `cycle="false"` that is shorter than the run (`TDC340`);
  - a `<uniq>` group whose members cannot make enough different rows (`TDC341`);
  - `prev()` inside a `<pool>` (`TDC331`);
  - a pool member that names a column it cannot see, in any attribute: a formula, `of=`, `parent=`,
    `on=`, `mean=`, a checksum, a pack address;
  - a pack address naming a column nobody declared, or one declared below it (`TDC240`);
  - `base=`, `trend=`, `noise=`, `period=`, `amplitude=` or `anomaly_factor=` that is not a number,
    and a negative `noise=` or `period=` (`TDC090`);
  - `count="1e3"`, `count="0x10"` and `count=""`: TypeScript read them, the others refused them
    (`TDC020`);
  - `Orders._last`, `Orders._first` and `Orders._item` in the `if=` of the very line or group that
    walks `Orders` (`TDC215`). They were accepted and never held.
- **`uniq="yes"` printed repeats, and `cycle="no"` started again.** An attribute that takes `true` or
  `false` refuses every other word (`TDC289`): `uniq=`, `cycle=` and `anomaly=` on a `<case>`, as
  `distinct=` already did.
- **`<line/>` disappeared from the output.** `check` accepted it and the run dropped it. It is now
  `<line></line>`, an empty line, and every other container written self-closed (`<group/>`,
  `<case/>`, `<default/>`, `<mix/>`, `<pool/>`) is the empty one too. `<assert that="…"></assert>` was not
  asserted at all; it is now.
- **An attribute in single quotes was not read by every check.** `type='number'` made `mean=` and
  `step=` unknown attributes, and a pack whose parameters were declared in single quotes had none.
- **A quoted value a column never holds went unnoticed.** `if="Gender == 'Mael'"` warns as
  `Gender == Mael` does (`TDC216`), and `filter="city == 'Pariss'"` is refused (`TDC225`).
- **A second `<tdc>` was ignored in silence**, with everything in it. It is `TDC270`, as a second
  `<env>` is, and any other tag outside `<tdc>` is `TDC013`.
- **`parent="Group."` was accepted** and read as the whole column. It is `TDC034`.
- **Four messages advised what does not work.** `TDC269` sent the reader to `<case if="…">`, which is
  refused; it now says to declare the `<gen>` as a sequence and name it in the case. `TDC263` said
  braces work only in a `<line>`; they work in a `<case>` too. `TDC281` told what an old version did.
  `TDC299` warned of memory for a `uniq` record of text lists, which is laid out on disk.
- **`--mode` did not always win over the config.** Beside `engine=` in the config `--mode disk` was
  ignored in some of the five.
- **`--engine 3` handed a run to the in-memory engine without a word** when the reason came up while
  the columns were being built. It says so every time now.
- **`--count` and `--jobs` take digits only, in all five.** TypeScript read `--count 1e3` as 1000 and
  `--count 0x10` as 16.
- **`check` and `format` on a file that is not there printed the system's error.** They say `no config
file at "…"`, as the run does. `format a.tdc b.tdc` formatted the first and ignored the second; it
  names the second and stops. Every message of `format` begins with `tdcv2: format:`.
- **`--progress` could go back in Java**, from 60 percent to 55, when a run was split.
- **`--progress` announced a repair of repeated rows on a config with no `<uniq>` group**, in
  TypeScript.
- **`--help` in the ports was out of date.** `check` takes `--brief`, `pack` without a name opens the
  picker, and `tdcv2.config.json` is looked for from the config's folder up.
- **A number printed in one language did not always match the other four.** `pow(2, 63)` came out as
  9223372036854775807 in Rust, large and tiny values were written `1E+21` in C# and `1.0E21` in
  Java, and Java 17 printed some values with a digit too many. All five now follow one rule, that of
  JavaScript: the shortest digits that read back as the same number, an exponent only from 1e21 up
  and below 1e-6. A shared table of 478 values checks each language.
- **A counter with a fractional step printed `1.4900000000000002`, and a price lost its zeros.**
  `<gen type="decrement" value="9.99" step="0.50"/>` now counts in hundredths and always prints two decimals: `9.99`,
  `9.49`, `8.99`. The number of decimals is the longer of `value=` and `step=` as written, so
  an increment from `value="1.00"` prints `1.00, 2.00`.
- **Counters and ranges above 2^53 skipped and repeated numbers in TypeScript.** `value="9007199254740993"`
  counted 9007199254740992, 9007199254740994. Both are now exact up to the signed 64-bit limits, and
  `check` refuses a bound or a step past them. A column with `uniq="true"` over such a range printed
  rounded numbers, `7480769696661242000`; it prints the number it drew.
- **A range of more than 2^32 numbers could not give most of them.** One draw has 2^32 values, so
  `1..9223372036854775807` was an even number on every row, `1..8589934592` an odd one, and
  `1000000000..9999999999` could never print more than half of its numbers. Such a range now takes a
  second draw, and every number in it can appear. The same holds for `decimals=` when the range has
  that many steps (`0..99` at `decimals="9"`), for `include=` and `exclude=`, for `uniq="true"`, for
  a date with a time in a stretch of more than 49 days (milliseconds: one in seven could appear in
  a year), and for a ranged `plus=` of that many steps. **The values of these columns change once,**
  in their last digits (a `uniq="true"` column entirely); a range of up to 2^32 numbers, a date without a time, and everything else
  keep their values. Six packs are such ranges: `zambia.tax.tpin`, `ethiopia.tax.tin`,
  `ethiopia.docs.fayda`, `ethiopia.finance.account`, `afghanistan.tax.tin` and
  `trinidad_and_tobago.docs.nationalId`.
- **`uniq="true"` on a range past 64 bits stopped `check` in C# and Java with an internal error.** It is
  reported like any other range it cannot read, and the whole 64-bit range is accepted.
- **`length=` padded a negative number before the minus.** `-45` at `length="4"` came out `0-45`; it
  is now `-045`. The width is counted in characters, the minus included. A range written with leading
  zeros keeps its width below zero too: `value="-05..05"` gives `-03` and `05`.
- **`group` counted the minus as a digit.** `-123` came out `-,123`, and is now `-123`.
- **A mask such as `w[1..-1]` printed a one-word value it was meant to leave out.** When the end
  counted from the back lies before the start there is nothing between them, and the slice is empty.
  A range written backwards on purpose, `x[3..0]`, still reverses.
- **`compact` left an integer above 2^53 as it was.** It now converts any signed 64-bit integer.
- **`starts_with(Pan, 4)`, `len(10)` and `contains(D, 10)` answered as if the number were empty in
  TypeScript.** A string function reads a number by its digits: `len(10)` is 2.
- **`Text + 5.5` stopped the run where `Text + 5` joined the two.** Both now join.
- **`max`, `min`, `mean`, `median` and `stddev` of an empty list stopped the run.** In a formula and
  in a distribution parameter they now leave the cell empty, as a blank operand does.
- **`trim`, `title` and a mask's `w` disagreed about what a space is.** One definition in all five:
  it includes the no-break space and the byte-order mark a spreadsheet leaves behind. The items of a
  `<gen type="text" value="a, b">` list are trimmed by the same rule.
- **`upper` in C# left `ß` and `ı` as they were, and case in Java followed the language of the
  machine.** `straße` is `STRASSE` everywhere, and a Turkish locale no longer changes the output.
- **`--engine 3`, `--stream` and, in TypeScript and C#, `--mode disk` on a config with
  `mode="sequential"` failed with the advice to add `mode="sequential"`.** An engine named beside it
  is refused with a sentence that names both; `--mode disk` leaves the order of the rows alone.
- **`--mode` did nothing in Rust.** `--mode memory` now picks the in-memory engine, and either value
  overrides an `engine=` in the config, as in the others.
- **A remainder by zero in an `if=` was worded differently per language**, and so was a failed
  `<assert each>` on an absent value. The first says "the right side of % must not be zero", the
  second shows `(empty)`; each column is listed once.
- **Logarithms, powers and gamma functions at their edges stopped the run in Python** (`log10(0)`,
  `pow(0, -1)`, `lgamma(-1/0)`). They are an infinity or a NaN to compare, as in the others. On
  Python 3.12 and later `sum` and `mean` of a list also gave another last digit; fixed.
- **A text column was read as a number in different ways.** `0b101` and `0o17` counted as text in C#,
  and the word `infinity` as a number. All five read what JavaScript reads.
- **`<at default="…">` stopped the run on an index past 32 bits in Java and C#.** It gives the default.
- **`abs(-9223372036854775807 - 1)` in Python left the 64-bit range.** It is refused as an overflow, as
  in the others.
- **`hash` and `noise` gave another value for a zero that came out of `0 * -1.5`.** Minus zero reads
  as zero.
- **`<multiply>` could wrap around in Rust** on a product past 128 bits; it is now refused as any
  overflow is.
- **A column of the run was refused, or warned about, because a pool has a member of the same name.**
  `parent="color.3"` failed when a pool's own `color` was a list of words.
- **`file:`, `column:`, `weight:` and `inject:` in a pack header were read by TypeScript alone.**
  Python, Java and C# answered `has no values`, or printed `<<s.env>>` as text. All five read every
  header key, and the delimiter names `tab`, `semicolon` and `pipe`, the same way. A key may be
  written in any case, the header may hold blank lines and `#` comments, and the lines of a plain
  list are trimmed.
- **`address:` in a pack of your own did not replace the built-in pack at that address** outside
  TypeScript. It always wins now, and a file with an `address:` is no longer also found by its path.
  An `address:` may open a namespace of its own, as a folder does.
- **Two pack files at one address: one of them won in silence** outside TypeScript. This is `TDC170`
  in all five and names both files. So is a file whose `address:` is the place of another file.
- **A weighted pack with a negative, fractional, empty or non-numeric count was read as something
  else.** Each is `TDC170` and names the value and the count. A count of `0` still excludes the
  value.
- **A broken pack is reported where it is asked for.** `check` and the run point at the `value=`
  that names the pack, with the file and the reason (`TDC170`). A broken file nobody asks for stops
  no config. A pack that draws from itself, from an unknown address, or from a list its locale does
  not have is reported this way too, and `check` finds it before the run.
- **A name that a pack does not declare was printed as `${{Name}}` in the data.** It is refused,
  in the output and in a `<case>` (`TDC170`). The bare name of a compound sequence is refused as
  well, and the message lists its fields.
- **`order=` and `uniq=` on a `<gen>` inside a pack were ignored.** They are refused, as they are on
  a `<sequence>` there.
- **A pack could declare a parameter that never arrived.** `missing_when`, `repeat`, `separator`,
  `distinct`, `lengths`, `accumulate`, `parent`, `count`, `flag` and `phase` are read by the engine
  from the calling `<gen>`, so a pack sequence with such a name is refused (`TDC170`).
- **A pack that `check` accepted could stop the run**, or draw every row from the largest share: a
  body with a `<switch>`, a `<mix>`, `if=` branches, a compound sequence, a joined value or a child
  of another sequence. Such a body is built as the same tags are in a config, on every engine that
  runs it, and a parameter may replace any of them.
- **`<valid>` in a pack beside a share.** `<mix percent=…>`, a weighted list, a `<switch>`, `if=`
  branches or a compound sequence next to `<valid>` either stopped the run or lost the share. The
  pack works, and the share is exact over the values that pass. Only what the condition reads is
  drawn again. **Four shipped packs give other values once:** `finance.accountNumber` and
  `finance.iban` for Czechia and for Slovakia.
- **A weighted choice in the `advanced_regex` of a pack kept no shares.** It keeps them, and a config
  that uses such a pack runs on the in-memory engine.
- **An address made of a column that leads to no pack had five different messages.** All five print
  `sequence: template value "…${{Brand}}" resolved to unknown address "…Ford"`. When the address
  leads to a generator, each row is a separate value; Python, Java, C# and Rust repeated one.
- **`--locale`, and `locale` in `tdcv2.config.json`, did not reach the check that runs before the
  data is built.** An address that has no data in that locale is `TDC217` now, before the run, and
  the date warning (`TDC272`) names the locale in use rather than `<env local=…>`.
- **Quick API: a wrong address and a wrong parameter are told apart.** A misspelled parameter is
  named as a parameter (`TDC072`), an address of a pack you have not installed names the command
  that installs it, and a misspelled address proposes the nearest one.
- **Rust: packs from `packs_dir` were unknown to the check**, which refused a config the run could
  build.
- `vietnam.tax.mstBranch`: the parameter that sets the head office's code is `head`; it was
  `parent`, which the engine reads itself, so it never reached the pack. The values are the same.
- **A Parquet column lost the leading zeros the config asked for.** `value="0000..9999"`,
  `value="007..012"`, `value="-05..05"` and a `length="6"` whose values can be shorter print a fixed width, and the
  column they fed was inferred as `INT64`, so `0970` was written as `970`. Such a column is now
  text, as CSV already printed it. An explicit `type=` still decides. A sum of such a column
  (`stat op="sum"`, `running` with `accumulate="sum"`) stays a number.
- **A Parquet run stopped with "empty value in a required column" on a config that allowed the
  blank.** Only `missing=`, `parent=` and an `if=` with no fallback made a column nullable. Now
  every column the config can leave empty is: a `<mix>` or `<switch>` case that can be blank, a
  `<switch>` with no `<default>` for some value, a `formula`, `running`, `stat` or date `of=` that
  reads a column with blanks, a formula that asks `max`, `min`, `mean`, `median` or `stddev` of a
  list that may hold nothing, a field of a pool with a lifetime on a row where the pool has no
  members, an empty item in a list, a pattern that can match nothing. The answer comes from the
  config, before the first row, so the schema does not depend on the rows drawn. A column that
  cannot be blank stays required.
- **A Parquet run stopped at `"3,1" is not an integer` when a branch repeats.** A `<mix>` case or
  an `if=` branch with `repeat=` puts a list in the cell, and the column was typed by what one value
  would be. It is text now.
- **A Parquet run stopped on the `anomaly_flag` of a generator that repeats**, at
  `"false,false,false" is not a boolean`. The column is a list of booleans now, one for each element
  of the value beside it, whatever `separator=` joins them.
- **A Parquet run stopped on the `anomaly_flag` of an `if=` branch where no branch was taken**:
  outside `parent=`, or in a sequence with no fallback branch. The flag is a nullable `BOOLEAN`
  there. It was text before; it is text still when a branch that writes it repeats.
- **`${{Lines._length}}` and `${{Shelf._renewed}}` came out of Parquet as lists of strings.** The
  first is `INT64`, the second `BOOLEAN`.
- **A mask printed its punctuation over a blank cell.** With `mask="(xxx) xxx-xxxx"` a value that
  `missing=` took away came out as `() -`, in every output format and on every engine, and in
  Parquet it was a text rather than a `null`. `mask=` and `case=` on a generator now leave an empty
  cell empty. A `missing_as=` marker is a text and is formatted like any other value, as before.
- **A Parquet `timestamp` cut everything past the millisecond without a word.** The run now stops
  and names the value, as `decimal(p,s)` does for a digit it cannot hold. Zeros past the third
  digit lose nothing and pass. The accepted shape is now one in all five implementations: a day,
  then `T` or a space and a clock, then `Z` or an offset with or without its colon; a day or an
  hour that does not exist is refused. TypeScript moved `2023-02-30` to 2 March, Java refused a
  space in place of `T`, and C# accepted any date .NET could read.
- **Rename left half the config behind.** It followed `${{Name}}` and `parent=` only, so a renamed
  sequence was still called by its old name in `if=`, `on=`, `expr=`, `of=`, `reset=`, `plus=`,
  `filter=`, `count=`, `<assert>`, a compute `<field>` and the text of a `<case>`, and the config
  stopped passing `check`. Rename and find references now follow every place that reads a name:
  sequences, their fields, pools and pool members. A quoted word and a plain value are left alone.
  A rename that would change what the config says is refused, with the reason.
- **The language server underlined files and packs that `check` had no trouble with.** A relative
  `src=`, an `@data/` path and the packs of a project's `tdcv2.config.json` were looked for from
  the folder the server was started in. They are now looked for from the document's own folder,
  as a run of it would. A syntax error carries its code, `TDC001`.
- **A share under `repeat=` was exact for `text` and approximate for everything else.** A weighted
  choice in `advanced_regex`, `percent=` over the lengths of a `number`, and a pack whose own body
  keeps a share were drawn anew for each element. The elements are now numbered down the file, and
  every hundred of them holds the share exactly. **Values in these lists change once.**
- **`<distinct>` gave blanks away.** Two blank cells on a row counted as a collision, so with
  `missing="0.6"` on two members the first came out blank on 60% of the rows and the second on 28%,
  and two members blank under the same `parent=` stopped the run. A blank is not a value: it never
  collides, wherever it came from (`missing=`, `missing_when=`, `parent=`, a `<switch>` with no
  match, with or without a `mask=`), and a redraw keeps the share of `missing=`. The same holds for
  the elements of a `distinct="true"` list. **Rows of a `<distinct>` that hold a blank change
  once.**
- **A `<distinct>` member with an `if=` that reads another member overflowed the stack** on the disk
  engines, in TypeScript and Java.
- **A pack address with a column in it works wherever a `<gen>` does.**
  `value="common.vehicle.model.${{Brand}}"` was read in a sequence of its own; as a field, a part of
  a composed value, inside a `<case>`, in an `if=` branch or under `repeat=` it passed `check` and
  stopped the run. It now works in all of them and on every engine, streams, and splits over
  `--jobs`. With `repeat="3"` each element is a draw of its own from the pack the row names.
- **A pack that builds its values printed one of its parts the same on every row** when a column
  picked it: `common.internet.${{Kind}}` gave every address of the run one domain. **Those values
  change once.**
- **`uniq` moved a value to a row it did not fit.** Making the records different rearranges the
  values between rows, and only a column under a `<switch>` stayed on the rows it was drawn for. With
  `Age` drawn from its `Group` and both in a `<uniq>`, half the rows held an age outside the group.
  A value now trades places only among the rows that agree on what it was drawn from: a column named
  in a distribution's parameter, a formula, a `filter=`, a pack address, `of=`, a `<switch>` nested
  in a `<case>` or a `${{Name}}` printed there. With `missing_when=` they only have to agree on
  whether the condition holds, so under `missing_when="Id % 2 == 0"` the even rows trade among
  themselves and the odd ones among themselves; a condition on `_value` still asks for the same
  values in the other columns it names. The same holds for the fields of a `uniq="true"` record. Rows
  that agree may hold too few combinations: the run then stops and says how many there are, where it
  used to break the tie in silence. **Groups and records with such a column change once.**
- **`uniq` tore a `row=` link apart.** With the first and the last name of one line in a `<uniq>`, or
  one of them inside and the other outside, most rows held the first name of one person beside the
  last name of another. A column that belongs to its own row now stays where it is, and the columns
  beside it do the moving: a linked column, a list or date with `order="sequential"`, a `timeseries`,
  a `pattern`, an `increment` and a `decrement`. In a `uniq="true"` record such a field is not drawn
  again either. When nothing beside it can make the rows different, the run stops and says so.
  **Groups and records with such a column change once.**
- **A `<uniq>` cut into many blocks could print an empty value.** When a column was dealt over
  three blocks or more, a value could find no room where it was owed and was lost.
- **The disk engines refused a `<uniq>` whose blocks are small, although the rows could be made
  different.** They now also trade a value with a row of another block wherever the column allows it.
- **The disk engine could hand one record to two rows** when a `<uniq>` was cut into blocks, by a
  `<switch>` for one, and two blocks drew the same values.
- **`uniq="true"` on a sequence whose pack each row names did nothing.** It is refused (`TDC218`):
  there is no one list to draw from without replacement. On a record with such a field it works.
- **A character outside the basic plane was cut in two in `regex` and `advanced_regex`**, in
  TypeScript, Java and C#: `[😀😂]` drew half a character, and `😀{3}` repeated a half. A pattern is
  now read by character in all five, and an offset in an error message counts characters.
- **`\a` in a pattern printed the letter `a`.** Without a name after it, it is refused like every
  other unknown escape; `\a{NAME}` is an alphabet, as before.
- **A `row=` link was checked one sequence at a time.** `order="sequential"` on one member and not on
  another is now found when they stand in different sequences or in the cases of a `<mix>`
  (`TDC282`), and so are two files under one key (`TDC298`).
- **A `row=` link whose members read the file differently gave a record made of two.** A column named
  by its heading skips the first line; `column="2"` without `header="true"` counts it, so the first
  name of one person stood beside the last name of the next. `check` refuses members that disagree
  about the heading line or the `delimiter=` (`TDC298`). One key used inside a pool and in the run
  is two links, and is not refused.
- **A `<data>` in a `<case>` inside a `<pool>` could not print a field of a member the pool had
  drawn**, and a name of the run was accepted there although a pool never sees it.
- **C# refused a `${{…}}` in a `<data>` under another marker** (`inject="[%]"`), where it is text to
  print.
- **A pack with shares, named by a column (`value="common.demo.tone_${{K}}"`), came out near its
  shares and not on them.** Each row drew for itself, so a list weighted 60/30/10 only averaged
  those numbers. The rows that come to one address are now a column of their own, numbered down the
  file: every hundred of them holds the pack's shares exactly, on every engine, with `--jobs`, and
  inside a `parent=`, an `if=` branch, a `<case>` and a pool. The same holds for a pack with
  `percent=` in its body. With `repeat=`, `lengths=` is a share of all the rows of the column, and
  the elements of each address are counted one after another. The price of `distinct="true"` in a
  list is the one it has with a fixed address: a list without repeats bends the shares. **Values of
  a column whose address holds `${{…}}` change once.**
- **A config whose address can name a pack only engine 1 builds now runs on engine 1**, and `check`
  names it: a pack that keeps shares and also rejects values with its own `<valid>`, or one with a
  weighted choice `(?%{…})`. With a fixed address it already did.
- **A parameter no pack takes was ignored on an address with a column in it.** `decimals="2"` on
  `value="person.${{Gender}}.firstName"` did nothing and said nothing. It is now the error `TDC072`
  a fixed address gives, with the parameters the packs behind the address take. A parameter that at
  least one of them takes is accepted.
- **A pool or a record read as a column was taken for a word.** `if="count(Doctors) == 1"` counted
  the word `Doctors`, one on every row, and the branch was always taken; `sum(Doctors.age)` in the
  `if=` of a line or in an `<assert>` had no row to read. The same went for the members of a
  per-row pool that read a record of the row by its bare name, and for `filter="count(Lines) > 1"`.
  Each is now the error `TDC215`. A name standing as a word (`Role == Doctors`) still is one.
- **An emoji in a list with `separator=""` came apart into two broken characters.** Such a list is
  read back from its text, one character at a time, and TypeScript, Java and C# cut an emoji in
  half: `<line each="L">` printed it as two lines. All five now cut between whole characters, as
  `split(L, '')` and `len()` count them, and a Parquet list column does the same.
- **A Parquet `{}` column fed by a list with `separator=""` wrote a wrong pair in C#**: the key `a`
  with the value `1b:2`. It is refused, as in the other four.
- **`<assert each=>` beside a Parquet list column stopped the run in Rust** on a config `check` had
  passed.

### Changed

- **The npm package reads a pack when a column asks for it**
  ([#59](https://github.com/NickLiapin/tdcv2/issues/59)), as the other four do. It read every
  file of every installed pack at startup, once per worker. With 33,000 files installed and
  twelve cores: one row 2.3 s to 0.6 s, 200,000 light rows on eleven workers 5.2 s to 1.1 s.
- **Java takes one thread per 25,000 rows on a run it splits by itself**
  ([#66](https://github.com/NickLiapin/tdcv2/issues/66)), up to every core but one. `--jobs` is
  taken as written, and the output does not depend on it.
- **Values and some parameters of these packs change once.** With the same seed the packs above
  print other values than before. These parameters are gone, because the part they set no longer
  exists on its own: `body` of `guatemala.docs.cui`, `guatemala.tax.nit`, `el_salvador.tax.nit`
  and `new_zealand.finance.account`, `serial` of `netherlands.tax.vat`, `digits` of
  `mauritius.docs.nid`, `prefix` and `sub` of `germany.phone`.
- **Descriptions of five `common` packs say what the pack does.** `common.payment.card.pan` is not
  a published test card, `common.finance.iban` is always German, and `common.security.api_key`,
  `otp` and `totp_secret` have one fixed form.
- **Building the VS Code extension takes one command.** `npm run build` in `editor/vscode/` builds
  the language server first. On a clean clone it used to stop with "No compiled server", and after
  a change in `typescript/` it packed the old one.
- **`bench/cli_bench.py` runs on any machine.** It installs the published packages itself, skips
  and names a registry whose tools are missing, and reads GNU `time` as well as BSD `time`. New
  options: `--only`, `--version`, `--command`, `--work`, `--results`.
- **A name a column reads while it is being built has to be declared above it.** `filter=` on a pool
  reference, a pack address (`value="person.${{Sex}}.firstName"`) and a `<data>` inside a `<case>`
  could name a column declared below. The disk engines ran such a config; the in-memory one stopped
  on the first row, or printed the braces. Two filters that read each other ran until the stack was
  full. `check` now refuses all of it with `TDC240`, on every engine, as it does for `of=` and a
  formula. An address that names a whole record is `TDC229`.
- **The fields of one record do not see each other.** `mean="K.a"` on another field of `K` passed
  `check` and stopped the in-memory engine. It is `TDC240`.

### Added

- **`TDC329`** (warning): `anomaly_factor="1"` leaves every value as it was.
- **TDC330 (warning): a bare word one slip away from a column.** `N > 5 ? Pricee : 0` prints the word
  "Pricee". The warning names the column and says to quote the word if it is meant as text. A quoted
  word never warns.
- **TDC331: `prev()` where no row comes before.** Without `mode="sequential"`, in a condition and in
  a distribution parameter, `check` now says what the run said.
- **TDC215 covers formulas and distribution parameters.** `LP.zz` where the pool, record or
  compound has no such field, and `LP` alone, were read as text: `count(LP.zz)` was 1.
- **TDC259 covers `split()` used as a single value.** `split(X, ",") == "a"` could never be true.
- **TDC188 covers `<pad width>`, `<slice from>` and `<slice to>`** that are not whole numbers.
- **TDC277 covers `decimals=` on `value="bit"`**, which turned the flag into a fraction such as 0.78.
- **TDC279 looks at the lower bound of a range too**, and no longer proposes a range that cannot exist.
- **TDC090 is reported for a blank `value=` or `step=`, for `0x10`, and for a number past 64 bits.**
- **TDC087 in C# is reported for a list `include=` or `exclude=` cannot be read from, and for a set
  with nothing left.** Only the run said so.

## [0.6.0] — 2026-12-16

### Changed (breaking)

- **A row's value no longer depends on `count`.** An exact share — `percent=`, the equal
  shares of a plain list, a weighted pack or file, `<mix>` and `<switch>` percents, repeat
  and number lengths, `advanced_regex` weights, `read="quantile" sample="exact"` — was laid
  out over the whole run. Change `count` and every row was dealt again: a 10,000-row sample
  was not the start of the 10,000,000-row run with the same seed, and a bug seen on row 7,510
  of the big run was somewhere else in the small one. Now values are dealt in windows of a
  fixed size, so with the same seed a run of 1,000 rows is exactly the first 1,000 rows of a
  run of a million. Shares are exact in every full window: 100 rows for whole-number percents
  (`percent="60,40"` is 60 and 40 in every 100 rows), 300 rows for three equal values; in the
  last, partial window they are close rather than exact (60/40 over 250 rows gives 151 and
  99). A weighted pack's window is its total line count, so in practice it is a choice by
  weight. Rows under `parent=`, in a `<switch>` branch or a `<mix>` case are numbered within
  their group the same way, so they keep their values too. **The values of almost every
  config change once, in this version.** What still depends on `count`, by meaning: members
  of a `uniq` group or a compound `uniq`, which are laid out over the whole run so nothing
  repeats; `_total`, `_last`, `stat`, a `pattern` stretched over the run, and the http total.

### Changed

- **An anomaly spikes only a plain decimal.** Whether a value counted as a number was each
  language's own parser, and each said yes to a different set: an empty cell became a flagged
  `0`, `0x10` was read as hexadecimal and printed as `0160`, `+7` and `1e3` were spiked in some
  languages and left alone in others. Now a value is spiked only when it is a plain decimal —
  an optional minus, digits, an optional fraction. Anything else comes back unchanged with
  `anomaly_flag` false, and `TDC243` (an anomaly with nothing to perturb) counts only plain
  decimals.
- **`anomaly_flag` on a repeating text, pack or file column is a list, one label per
  element.** A drawn repeat already printed `true,false,true`; a listed one printed nothing on
  the in-memory engine and a single `false` on the streaming engines, even beside a spike.
- **A `row=` link under `parent=` or inside a `<mix>` case reads the file line of the output
  row.** The in-memory engine read the line of the row's place inside its group, and the
  streaming engines the line of the row itself; fields sharing one link with one of them
  filtered were refused on the first and paired on the others. Every engine now reads the line
  of the output row, so fields on one link always come from the same line.
- **`--jobs` streams.** A split run used to write each worker's share to a temp file and join
  the files at the end: as much free disk as the whole output, nothing in a pipe until the
  last worker had finished, and the files left behind when the run was killed. The run is now
  cut into blocks of at most 1,000 rows that the workers take in turn, and the blocks are
  written in order as they are finished. Nothing goes to disk, the first rows come out at
  once, and memory does not grow with the run. The output is byte for byte the same.
- **Python, Java and C# split a run that prints to stdout.** They used to split only a run
  written with `-o`, and said that `--jobs` needs it. Rust runs one thread with or without
  `--jobs`, so nothing changes there.
- **Python takes `--jobs N` as written.** It used to give each worker at least 50,000 rows, so
  `--jobs 4` on a short run quietly ran one process. Now, as in the other three, the row floor
  (100,000) applies only when the worker count is chosen automatically.

### Added

- **`repeat=` beside `read="quantile" sample="exact"`, or beside `row=`, is refused
  (`TDC328`).** An exact quantile read gives each row one stratum of the distribution, and a
  row link gives each row one line of the file; a cell holding several values has neither of
  its own. The in-memory engine stopped mid-run on the row link and repeated the median for the
  quantile, while the streaming engines ignored `repeat=`. The error names both ways out.

### Fixed

- **A pack whose whole body is one `<gen>` declaring shares printed `${{value}}`** on every row
  instead of the values.
- **`missing=` and `anomaly=` on a pack, a pack body, a file, number length groups, a walked
  date or an exact quantile read gave different rows on the in-memory engine** than on the
  streaming ones. Every engine now draws them per row.
- **The streaming engines applied `mask=`, `missing=` and `anomaly=` twice to number length
  groups**: a mask printed `32--42`, and `missing="0.3"` blanked about half the rows.
- **`repeat=` on a template whose pack body is a generator was ignored by the streaming
  engines**; it repeats on every engine now, under `parent=` too.
- **A fixed `repeat=` with `order="sequential"` ignored `missing=`, `anomaly=`,
  `anomaly_flag=`, `case=` and `mask=` on the in-memory engine**, while the streaming engines
  blanked or re-cased the whole cell and never spiked it. Each element now takes them on its
  own and gets its own flag, on every engine.
- **`anomaly_flag` beside `missing_when=` marked blanked cells as spiked** on the streaming
  engines.
- **Number length groups with `percent=` gave different bytes on the in-memory and streaming
  engines**, and so did `_total` or `_last` inside a pack body under `parent=`.
- **The streaming engine put a `parent=` child's value on rows outside its parent** when both
  were in a `uniq` group.
- **Java, C# and Python: a pack read under a second locale in the same run returned the first
  locale's values** — a Spanish `person.male.fullName` after a Hungarian one gave Hungarian
  names.
- **Java, C# and Rust: `anomaly_flag` was true on a row the anomaly selected but could not
  change**, such as a word beside an untouched value.
- **Java: a weighted pack with a non-integer line count is refused (`TDC170`)**, as in the
  other four; Java read `2.5` and used it. And the Java streaming engine now applies
  `missing=`, `anomaly=`, `mask=` and `case=` to a column whose pack body is laid out whole.
- **Python and Rust: a pack body, an exact quantile read or a `row=` link printed the literal
  `${{F}}` for its `anomaly_flag` column** on the streaming engines. Rust's streaming engine
  also refused a pack whose whole body is one `<gen>`, and Python's printed `$BBB` for it under a
  config with its own `inject=`.

## [0.5.3] — 2026-12-06

### Changed

- **A config with `<assert each="…">` is split across threads.** Before, any per-row
  assertion turned `--jobs` off and the run went on one thread, because the failure names the
  first failing row and threads raced to report theirs. The check itself costs a few percent;
  the single thread made a large run three to five times slower. Now each thread checks its
  own range, and when rows fail in several ranges the run reports the one from the earliest
  range: the same row and message a single thread gives. Threads on later ranges stop as soon
  as an earlier one fails. The output of a passing run is unchanged. Rust runs one thread with
  or without `--jobs`, so nothing changes there.
- **npm splits a run across threads from 100,000 rows, as Java, C# and Python do.** It waited
  for 3,000,000. That line was measured on a source checkout, where every worker reads all
  33,000 pack files before its first row; an installed package starts a worker in a fraction of
  a second, and the split pays from about 100,000 rows. A million rows of six fields drawing
  from packs: 10.3 s → 2.4 s on twelve cores, the same bytes. Between 100,000 and 3,000,000 rows
  a run now holds more memory, about 0.6 GB per worker, still capped at half the machine. The
  lightest configs, a field or two, lose up to a fifth of a second below 200,000 rows;
  `--jobs 1` keeps one thread.

### Fixed

- **A Parquet file checks `<assert each="…">`.** The Parquet writer has its own row loop, and
  the check was not in it: `-o out.parquet` wrote rows that broke the claim and exited 0. Now
  the run stops at the first failing row with the same message as text output, and writes no
  file.

## [0.5.2] — 2026-12-05

### Changed

- **A date offset or a formula under `parent=` on a `<switch>` or a `<mix>` runs on the
  streaming engine.** Before, any `parent=` that did not name a listed `<sequence>` sent the
  config to engine 3, with the reason "which is not a list of values". These two columns
  never needed it: each computes a row from that row alone, and keeps or blanks it by reading
  the parent's value on that row. Now they stream, and `--jobs` splits the run. The output is
  unchanged. A column that draws over its parent's rows, such as a text column with
  `percent=`, still needs a listed `<sequence>` as its parent, as before.

- **A `<data>` without a name beside `<gen if="…">` branches is refused (`TDC327`).** A sequence
  with `if=` branches picks one branch per row, and text written beside the branches belonged to
  none of them: the engine dropped it, and `check` called the config valid. No config, example
  or page wrote such a thing, so it is refused rather than given a meaning; the error says where
  the text goes instead — the line that prints the value, a `<compute>` sequence, or a `<mix>`
  or `<switch>` case for text that differs per branch.

- **A name on a `<gen>` beside `if=` branches is refused (`TDC015`).** A sequence with `if=`
  branches has one value, what the branch that fired drew, and no field per branch. A
  `<gen name="x" if="…">` did nothing: `check` called the config valid, and `${{Seq.x}}` was then
  refused as a field the sequence does not have. The error says to remove `name=`, and names the
  ways to get several columns: one conditional sequence per column, or a `<data name="…">`
  beside the branches for a constant.
- **A `<data type="…"/>` in a `<sequence>` is reported like the paired form (`TDC015`).** Inside a
  sequence a `<data>` reads `name=` and nothing else, and `check` said so for `<data …>…</data>`
  but passed the self-closing `<data type="int"/>` in silence.

### Added

- **A pool for a group of rows: `<pool per="Day">` and `<pool renew="…">`.** A run-wide pool has
  one table for the whole run and a per-row pool one for each row, so a list shared by SOME rows —
  the doctors on duty on a given day, the stock on the shelf until the next delivery — had no
  form. Now `per="Day"` builds one table for every value of a column declared above and gives
  it to every row that holds that value, wherever it is in the run, and `renew="Event ==
'restock'"` starts a new table on the first row and on every row where the condition holds,
  shared by the rows after it until the next one. A row draws a member from its group's table
  with `<gen type="pool">`, `filter=` included, reads or prints the table as a per-row pool's
  (`each`, `G.field`, `G._length`), and `G._renewed` says whether the row starts a new group.
  The streaming engine and `--jobs` give the same bytes. New diagnostics: `TDC322` (`per=` and
  `renew=` together), `TDC323` (`renew=` with no condition), `TDC324` (a group pool drawn from
  above its declaration) and `TDC325` (a group pool in a `<uniq>` or `<distinct>`); `TDC317`,
  `TDC318`, `TDC319` and `TDC308` cover the new forms.
- **A run says when a `<uniq>` group is too tight for engine 3.** `check` names engine 3 for a
  config with a `<uniq>` group. Whether the group fits engine 3's bounded repair is known only
  once the run tries it, and when it does not, an automatic run hands the group to the
  in-memory engine, whose memory grows with the row count: about 2 GB at two million rows of a
  small three-column group. That used to happen without a word. Now the run prints one `note:`
  line on stderr saying so. The data is unchanged, and a config that names engine 3 still
  refuses instead.

- **A constant field works beside `<gen if="…">` branches.** `<data name="scheme">who-2024</data>`
  is a constant field in any sequence: `${{Seq.scheme}}` is its text on every row, and it costs
  no draw. In a sequence with `if=` branches it was dropped instead: `check` called the config
  valid, and `${{Seq.scheme}}` was refused with `TDC193` ("has no fields"). Now it is the same
  field there as anywhere — its text on every row, whichever branch fired or none — and a
  condition can read it.
- **`check` warns when `${{…}}` is written in a `<data>` inside a `<sequence>` (`TDC326`).**
  There the text is part of the value and is all text, the braces too, so
  `<data>${{FirstName}}.</data>` printed `${{FirstName}}.42@mail.com`, and `check` called the
  config valid. `${{…}}` is filled in only in the `<data>` of a `<line>` or of a `<case>`. The
  warning says so and names the ways to build such a value: a `<compute>` sequence, or the
  parts side by side in the line.

### Fixed

- **Writing to stdout takes flat memory in every package.** Without `-o`, the Rust, Java, C# and
  Python packages built the whole output before printing it, so `tdcv2 big.tdc | gzip` needed
  memory in proportion to the run: Rust 612 MB at two million short rows, Java out of memory at
  six million under `-Xmx256m`. Each now writes the rows as they are made, as it already did into
  a file: Rust about 4 MB, Java ten million rows in `-Xmx32m`, Python flat. Rust's engine 3 now
  streams too; it held the whole run even with `-o`. A run that fails part way has printed every
  complete row before the failing one, in all five, and never part of the failing row.
- **C#: `tdcv2 big.tdc | head` stops when `head` has its lines.** It printed them and then
  generated the rest of the run for nobody, because .NET drops writes to a closed pipe. Now the
  run ends there, with exit 0 and nothing on stderr.
- **`parent=` on a sequence with `if=` branches is honoured.** It was ignored: every row took a
  branch, so `<sequence name="Title" parent="Gender.Male">` with a fallback `<gen>` filled the
  female rows too, while `check` called the config valid. Now a row outside the parent's rows
  takes no branch, the fallback included, and the value is empty there, as every child's is.
  A row inside keeps the value it had. Configs whose branch conditions already lie inside the
  parent, as the documented ones do, print the same bytes. The parent is read row by row, so
  it may be a `<switch>` or a `<mix>` and the config still streams.
- **One rule for a constant field's name.** `<data name=" c ">` passed `check` as the field `K.c`
  while the engine stored it under the name with its spaces, so `${{K.c}}` found nothing; and
  `<data name="e"/>` was a column the engine built but `check` refused to read (`TDC193`). Now
  the name is trimmed everywhere, and `<data name="e"/>` is a constant field with empty text.
- **Python, Java, C# and Rust agree with TypeScript on a few more edge cases.**
  - An empty `<data></data>` or `<data/>` in a `<sequence>` adds nothing; it does not make the
    body a composed one. Rust and Python let it: in Rust a pool member's field beside one was
    printed as `${{P.m.f}}`, and in Python an `anomaly_flag=` column beside one was printed as
    `${{FL}}` and its values were drawn differently.
  - `${{T.x}}` on a sequence whose `if=` branch is named is refused (`TDC193`) beside the name
    itself (`TDC015`); the other four reported only the name.
  - A `<data>` inside `<distinct>` is `TDC010` everywhere; Python, Java and C# reported `TDC013`.
  - `check` lists its messages in the same order everywhere — a `<sequence>`'s own errors before
    its `uniq=` refusal — and words `TDC308` ("Declared above: …", in declaration order, six at
    most) and `TDC193` on a pool field the same way.
- **Named fields beside a literal make a sequence with a value.** In
  `<sequence name="V"><gen name="f" …/><data>-</data></sequence>` the literal is V's value — the
  engine always built it so — but `check` called V a compound with no value of its own and
  refused it as a parent (`TDC214`). Now `parent="V.-"` is accepted.
- **`uniq="true"` on an http column beside an empty `<data/>` checks the answers**, as on an
  http column alone. An empty `<data/>` adds nothing; it was counted as text, and the sequence
  was refused (`TDC218`).
- **`check` gives the same answers in all five on a further set of configs.**
  - A pool member's bare name (`m` instead of `P.m`) outside its pool is refused everywhere
    (`TDC215`, `TDC193`); the other four accepted it in a line, in a condition, or both.
  - `missing_when=` is checked like any condition even without `missing=`: its names, its
    syntax, and that it reads only columns declared above.
  - Every "Declared above: …" hint — a formula, a running total, a stat, a date offset, a
    condition — lists the same names in declaration order, six at most.
  - `<gen>` with a `<case>` inside, a `<gen>` directly in a `<mix>`, a `<gen>` in an env-level
    `<distinct>`, `parent=` on a `<switch>`, `anomaly_flag=` without `anomaly=` on an `if=`
    branch: each is reported, and with the same code, in all five.
  - The order of the messages, and their "did you mean" suggestions, are the same in all five.
- **Every implementation words its diagnostics like the reference, word for word.** The shared
  fixtures now hold, beside each diagnostic's code and position, what it says — the message,
  the hint and the did-you-mean — for every one of the 2,163 shared configs, the broken ones below
  included, and all five are checked against them. The ports differed on 24 to 46 of the
  hand-written ones: a missing suggestion, a list sorted where the
  reference keeps declaration order, a sentence worded another way. Along the way they now also
  report what the reference reports for: two pool members with one name (`TDC032`), a `<gen>`
  directly in a `<pool>` (`TDC010`), a `<map>` inside a `<case>` (`TDC013`), a paired
  `<gen>…</gen>` (checked like `<gen …/>`), and a row built-in such as `_count` as a parent
  (accepted).
- **The shared diagnostics now include 1,422 broken configs, and all five agree on every one.**
  Each hand-written case is broken twice more, with two different seeds, each time in one small
  way — a typo in an attribute or a tag, a
  dropped or stray attribute, a nonsense value, an element doubled, dropped or moved — and the
  result is a fixed, generated part of the shared fixtures (`npm run diagnostics:mutations`).
  Matching them closed what the hand-written cases had missed: a self-closing
  `<sequence name="A"/>` is refused (`TDC036`) everywhere; the `TDC216` warnings for a value a
  column never produces (`if="G == Male"`, a `<map>` key, `<case is="M,F">` written with a comma,
  `parent="G.Male"`) are given by all five; `include=`/`exclude=` on a number (`TDC087`), a
  formula's `expr=` and `decimals=` (`TDC294`) and `lengths=` without `repeat=` (`TDC198`) are
  checked everywhere; and the checks inside one `<env>`, one `<gen>` and one `<data>` run in the
  same order, so several mistakes in one config are listed the same way by all five.
- **Python: `check` is much faster on an unknown template path.** Its did-you-mean compared the
  path with every pack address in full, about 30 seconds for one typo; it now stops measuring a
  candidate that can no longer win, with the same answer.
- **Python: `check` no longer crashes on a `<data/>` in a `<sequence>`.** It stopped with
  `'DataSelfClosedContext' object has no attribute 'dataContent'`; the other four call the
  config valid, and now so does Python.
- **A condition may read a per-row pool's `Lines._length` and `Lines.qty`.** `check` refused
  `<line if="Lines._length > 0">` with `TDC215` ("not a declared sequence"), so the run never
  started, while a formula reading the same name passed. It looked for a sequence called
  `Lines`; the pool publishes `Lines._length` and its fields, not `Lines` itself. Now a whole
  name the run publishes is accepted in a condition.

## [0.5.1] — 2026-12-03

### Changed

- **A date measured from another column, and a template whose address reads another column,
  stream.** Before, a config holding either went to the in-memory engine. Its memory grew
  with the row count, so a config with a chain of dates stopped at a few million rows when
  memory ran out. Now each reads only its own row, and its draw is keyed by the row. Such a
  config runs on the streaming engine in bounded memory, and `--jobs` splits it.
- **The values of four constructs change once, with the same seed.** These four:
  - a date offset with a ranged `plus=` (`plus="1..30d"`);
  - a template whose address interpolates a field (`value="person.${{G}}.firstName"`);
  - `uniq="true"` on a simple sequence;
  - a file row link `row=`, with or without `weight=`.

  They drew from one stream shared by the whole config, in declaration order. So a ranged
  offset added above any of them moved its values, and the in-memory engine printed a plain
  `row=` link differently from the other two engines. Now each draws from a stream of its
  own, keyed by the column and, where it can be, by the row. Ranges, shares and uniqueness
  are unchanged; only which values are drawn differs. A fixed `plus="7d"` and a distance
  read from a column draw nothing and are unchanged.

### Added

- **A pool for every row: `<pool per="row">`.** A pool was built once for the whole run, with
  a fixed number of members, so a record could not own a list of records: an order's lines, a
  patient's visits, a customer's addresses. Two `repeat=` columns beside each other drew their
  lengths separately and fell out of step. Now `per="row"` builds the pool again for every
  row, with that row's own number of members: `count="3"`, `count="1..4"`, or a column
  declared above. Everything a pool may hold works over the row's members, including
  references to other pools, formulas and dates. A member may also read the columns of its own
  row. The row prints its members with `<line each>` or `<group each>`, reads a field as a list
  (`${{Lines.qty}}`) and counts them with `${{Lines._length}}`. In Parquet a field is a list
  column. New diagnostics: `TDC317` (`per=` that is not `row`), `TDC318` (a `count=` that is
  not a number of members for one row), `TDC319` (a per-row pool named by a reference),
  `TDC320` (a field named like a row column above the pool) and `TDC321` (a list field read
  outside an `each` over the pool).
- **`uniq="true"` on a pool reference inside a pool.** Before, it was refused (`TDC218`). Now
  it draws the referenced records without replacement, so an order never holds one product
  twice and four doctors get four different offices.
- **The list functions read a list column directly.** Before, a `repeat=` column reached an
  expression as its joined text: `sum(Prices)` added up one string, `count(Prices)` was 1,
  and `at(Prices, 0)` was `TDC260`. Now `sum`, `mean`, `median`, `stddev`, `count`, `at`,
  `join`, `min` and `max` read a `repeat=` column or a per-row pool's field as its elements,
  with no `split()`. Every other function still reads the text, so `len(Prices)` is unchanged.

### Fixed

- **A date measured from a walked axis keeps the time the axis stepped to.** Before, in the
  Rust, Java and C# packages, `of=` read a walked source (`order="sequential"`) by its printed
  text, so a source stepping by hours with `format="YYYY-MM-DD"` put every date measured from
  it at midnight. The npm and Python packages measured from the date the axis produced, which
  is what the date page describes. Now all five do.
- **`local=` on a date with `of=` chooses the language it prints in.** Before, it was accepted
  and ignored in all five, and the offset printed in the language of the `<env>`. Now it
  works as on any other date; without it the offset still prints in the `<env>` language.
- **A date that leaves the years 1 to 9999 stops the run with an error.** Before, an offset
  past either edge printed `0000-12-02`, `00-1-11-29` or `10002-06-10`, the Python package
  landed a day away from the others below year 1, and the C# package stopped with a .NET
  message that named no column. An endless walk past 9999 printed `10000-01-01`. Now an offset
  that lands outside the years 1 to 9999 is refused with its column and row, and an endless
  walk that would pass them is refused with its `from=` and `step=`. A bound written in year
  0, such as `from="0000-01-01"`, is `TDC151` in all five: before, the Rust and Java packages
  printed `0000-…` dates from it and the C# package stopped on a .NET message even under
  `check`. The start of a walk with no end (`from=` with `order="sequential"` and no `to=`)
  is checked the same way: before, `check` passed `from="2026-13-01"` in the Python, Rust and
  Java packages, and the run then stopped with no code or position.
- **A run-time error inside `<compute>` names the column and the row:**
  `compute ("Total") on row 2: <at>: index 1 is out of range and no default is set`. Before,
  the line gave only the second half, and a config with several `<compute>` columns had to be
  searched by hand. `check` cannot catch these, because they depend on what the row drew.
- **`repeat=` on a pool reference, a running total, a `stat`, a formula or a date offset
  explains itself.** Before, `TDC015` gave the note written for `mask=` and `case=`, which
  pointed at `${{Total|mask:x}}`. Now it says that the generator publishes one value per row,
  so there is no list to build, and for a pool where a list in one cell comes from instead.
- **`mask=`, `case=`, `missing=`, `repeat=` and `anomaly=` on a `formula` are refused in all
  five (`TDC015`).** Before, the npm and Python packages refused them, and the Rust, Java and
  C# packages called the config valid and then ignored them, so `mask="x"` printed the whole
  number. Apply the formatting where the value is printed instead: `${{F|mask:x}}`.

## [0.5.0] — 2026-11-25

### Changed

- **The `secret=` signature covers the method and the path:**
  `HMAC-SHA256(secret, method \n path \n timestamp \n seed \n count \n offset \n total \n body)`.
  Without them a request signed for one path of a service was accepted, unchanged, at any
  other path of the same service holding the same secret. `method` is `POST`; `path` is the
  path and query as they go on the request line — what Node calls `req.url`. The host and port
  stay out, since proxies change them. A service that verifies signatures must add the two
  lines and answers every old-format request with 401, so this is a format change, as in 0.4.0.

  TDC now writes the path in one form before sending (`%7e` → `~`, `'` → `%27`, a space →
  `%20`, an empty `?` dropped) and sends that, because the five HTTP clients each changed it
  differently on the way: .NET decoded `%41`, fetch encoded `'` in a query, curl resolved
  `/../`. A `src` with a `.` or `..` segment is refused (`TDC066`). The new form and the new
  signature are pinned in `fixtures/cross-language/http-vectors.json`.

- **The npm package needs Node.js 22.22.2 or newer, or 24.15 or newer; Node 20 is dropped.** Node
  20 reached its end of life on 30 April 2026 and a dependency of `tdcv2 init` already requires
  the newer lines. The other four packages are unaffected. CI tests Node 22 and 24.

- **A column an `http` sends as `in=` is drawn once per row — in all five, same bytes.** A batch
  reads its input for `batch=` rows ahead of the line that prints them, and the column drew each
  of those rows again when the line got there: the password a service hashed was generated twice.
  The input column now keeps the rows of the batch being written and of the ones on the wire.
  200,000 hashed rows: Python 12.2 s → 7.5 s, TypeScript about 3.7 s → 3.1 s.

## [0.4.1] — 2026-11-19

### Fixed

- **`parent=` on a `formula` or a date offset filters the column — in all five, on every
  engine.** The four columns computed from other columns skipped the parent filter, so
  `<sequence name="F" parent="Status.paid"><gen type="formula" …/>` came out on every row,
  `stat count` over it counted every row (1,000 instead of 700), and `check` called the config
  valid. The rows the parent did not pick are now empty, as in any other column. A ranged date
  offset still draws on every row, so the picked rows keep the dates they had.
- **`stat` with `op="sum"`, `min` or `max` no longer comes out empty when the last cell is
  blank — in all five.** The three are read off the running total, and a cell `missing=`
  blanked holds an empty string: when it was the column's last cell, the total was empty on
  every row while `count` beside it was right, exit 0. They now run over the present cells
  only.
- **An escape `regex` and `advanced_regex` do not know is refused instead of becoming its
  letter — in all five.** `\x41` printed `x41`, and `\bINV-\d{6}\b` copied from a validator
  printed `bINV-123456b` on every row after a clean `check`. `\xHH` and `\uHHHH` are now the
  character with that code, in a pattern and inside a class. `\b`, `\B`, `\A`, `\Z`, `\z` and
  `\G` are `TDC097` (`TDC130` in `advanced_regex`): a generated value has nothing around it to
  assert. Any other backslash-letter is `TDC097` too.
- **A `<mix>`'s `flag=` column can be named by `parent=`, `of=` and a formula — in all five.**
  The reference treated it as a sequence of its own; the four ports let an `if=` read it and
  refused the rest (`TDC035`, `TDC240`), so `parent="Bad.true"` checked clean in one language
  and failed in four. A `stat` count over the flag counts every row, since every row has one;
  the mix page shows how to count the anomalies instead.
- **Distributions, timeseries and SVG patterns print the same digits in all five.** Their
  generators sampled with the host's `exp`, `log`, `pow`, `cos` and friends, which differ in the
  last bit between V8, the C library and the JVM: `lognormal` at `decimals="10"` gave three
  different files across the five, and `pareto`, `weibull`, `gamma` and `timeseries` drifted the
  same way. They compute through TdcMath now, as formulas already did, and degrees become radians
  with one rounding everywhere. A shared case at magnitudes near 10^7, where the tenth decimal is
  the double's binary tail, holds every family to the last printed digit. Values at the usual 2–4
  decimals did not change in any fixture or documentation example.
- **Hard Unicode pads and changes case the same in all five.** `<pad>` in TypeScript measured
  UTF-16 units, so `😀ab` padded to 8 got one star fewer than in the ports and than `<length>`
  beside it said; it counts characters now. C# lowercased a word-final `Σ` as `σ` instead of `ς`
  and left `İ` alone, and its `<capitalize>`/`<title>` did not take the full mapping (`ﬁne`
  stayed `ﬁne`, not `FIne`); all three follow the other four now, through every route to a case
  change.
- **Russian short months after a day number take the in-date form — in all five.** `D MMM`
  wrote `15 май 26` and `15 июнь 26` beside `15 янв. 26`: four months used the standalone
  abbreviation. After a day `MMM` now takes CLDR's format abbreviations (`мар.`, `мая`, `июн.`,
  `июл.`), the way `MMMM` already took `15 марта`; `MMM` with no day before it is unchanged.
- **A value that rounds to zero prints as `0.00`, never `-0.00` — in all five.** `-0.001` with
  `decimals="2"` printed `-0.00` in four of the five (JavaScript's `toFixed` keeps the input's
  sign) and `0.00` in Java, so the five disagreed; `-0.00` also compared unequal to `0.00` and
  sorted apart from it. A negative value that does not round to zero keeps its sign.

- **A project with its own packs no longer pays seconds to list the bundled ones — Python and
  Rust.** With one `--data-path` or a `pack add`, the list of pack files was merged by checking
  each path against everything listed before it: over the store's 33,000 files that was five
  seconds of CPU in Python before a template typo could be reported. It is a set now; Java, C#
  and TypeScript already did this.

- **Python's command line splits a large run across processes without being told.** Without
  `--jobs` it ran one process, while the other four took the cores and the guide said "you set
  nothing" — so the slowest of the five a row at a time was the only one that never split a run
  by itself. It now uses one process per core bar one for a splittable run of 100,000 rows or
  more: 500,000 rows of two regex columns went from 49 s to 7.5 s, same bytes. A config that
  calls a service still runs as one process unless `--jobs` says otherwise, as in the reference.
  The count is cut to fit half the machine's memory, charging each process for the `src=` files
  it parses again — the reference's rule — and an explicit `--jobs` that had to be cut says so.
- **TypeScript budgets a worker at what a long run holds, not what it starts with.** The plan that
  keeps a parallel run inside half the machine charged each worker 120 MB, measured at start-up;
  a worker that has drawn a few hundred thousand rows sits near 600 MB, because V8 keeps a heap's
  garbage while memory is free. Eleven workers measured 6.7 GB while the plan counted 1.3 GB. It
  charges 600 MB now, so a machine with less memory gets fewer workers instead of a run that
  swaps.

### Added

- **`TDC315`: `parent=` on a `running` total, a `stat`, or a formula that reads `prev()`.** They
  read the rows around this one, so "only the rows the parent picked" could mean two different
  columns; they used to ignore the filter in silence. Put `parent=` on the column they read —
  both skip an empty cell — or, for `prev()`, write the condition into the expression.
- **`TDC316`: `decimals=` on a `number` range or a `timeseries` must be a whole number from 0 to 10.** A range's `decimals="17"` stopped the run in three implementations and printed in Rust
  and C# — two different binary tails of a double; a timeseries took any count. A distribution
  holds the same limit under `TDC089`.

### Changed

- **The streaming engine stops redoing work on every row — in all five, same bytes.** It drew
  one value at a time and, for each, parsed the `regex` or `advanced_regex` pattern and the
  `number` range again; and a column read twice on one row (by the line and by an `if=`) was
  drawn twice. A pattern is now parsed once and a column keeps its last row's answer. Measured
  on 500,000 rows of two regex columns and an `if=` reading one, in one thread: Python 107 s →
  49 s, TypeScript 11.1 s → 6.7 s, C# 5.9 s → 1.8 s, Rust 4.8 s → 2.1 s, Java 3.5 s → 1.6 s.
  Every file came out byte-identical.

### Documentation

- **`--jobs` in Rust and memory per worker in TypeScript.** The large-outputs guide said the
  streaming engine splits across `--jobs` in all five; Rust runs on one thread and ignores the
  number, as its `--help` says. The guide now says so, and explains why a parallel TypeScript
  run shows about 0.7 GB per worker: each worker is a JavaScript engine with its own heap.

## [0.4.0] — 2026-11-09

### Changed

- **`http` sends a column in batches — in all five.** A column is cut into `batch=` rows (10,000
  by default) and sent one request per batch, numbered by the run's row: `X-TDC-Count` is the
  batch's size, and two new headers say where it sits — `X-TDC-Offset`, the row it starts at, and
  `X-TDC-Total`, the run's length. The whole column used to go in one request, so the 64 MB reply
  cap was the cap of the run: about a million hashes. `timeout`
  and `on_error` now apply to one batch, an error names its rows (`(rows 10000–19999)`), and
  `parallel=` lets several batches be on the wire at once (default 1). `batch=` and `parallel=`
  must be whole numbers above zero (`TDC313`).
- **A source service must send `X-TDC-Offset` back** once a run takes more than one batch. A
  source decides each value from its row; one that ignores the offset would answer every batch
  with rows 0, 1, 2… again, so a reply without the echo stops the run, even under
  `on_error="empty"`. A handler (`in=`) needs no echo, and a run of one batch is unchanged.
- **The `secret=` signature covers the batch's offset and the run's length:**
  `HMAC-SHA256(secret, timestamp \n seed \n count \n offset \n total \n body)`. A service that
  verifies signatures must add the two lines — this is the change that makes the release 0.4.0.
  `fixtures/cross-language/http-vectors.json` holds the new canonical signature.
- **A config with `http` streams.** It ran on the in-memory engine, which held the whole column;
  the streaming engines now read it batch by batch, with the next batch requested while one is
  written. 1,100,000 rows of hashes in all five: every hash on its row, 110 requests, memory
  flat (3,300,000 rows on the reference: 913 MB against 890 MB at 1,100,000, which is the
  engine's own floor). A gigabyte — 13,600,000 rows, 1,360 requests — runs in all five, every
  hash checked against its password. Without an explicit `--jobs` a config that calls a service runs as one
  process; with one, the seams between workers fall on batch boundaries and no worker reads
  ahead past its own rows, so the service is asked for each batch once.
- **`uniq="true"` on an `http` sequence of its own is a check.** It was `TDC218`. The run reads
  every answer before the first row is written — by an external sort, so memory holds a sort
  buffer, not the column — and stops at the first repeat, naming both rows. A blank answer is
  exempt. The answers are kept in a temporary file meanwhile, so the service is asked for each
  batch once. `TDC218` still refuses `uniq` on a compound with an `http` field or on an `http`
  part beside a literal: an answer can be neither drawn again nor moved.

### Added

- **`TDC314`: an `http` column cannot be a member of `<uniq>` or `<distinct>`**, directly or
  inside a `<mix>`/`<switch>` case. See the two fixes below for why.

### Fixed

- **A column that reads an `http` answer reads it — in all five.** `if="Hash == ''"`, a
  `<switch>` on the answer or a `<data>` printing it saw an empty string, because the answers
  were filled in after every other column had been built. `check` called such a config valid and
  the run exited 0. The build now waits for the service where the column is built.
- **`http` inside a `<mix>` or `<switch>` case, an `if=` branch or a compound's field prints
  its answer** instead of an empty cell, and **`parent=` on an `http` sequence blanks the rows
  the parent does not hold** instead of being ignored. `X-TDC-Seed` for such a column is derived
  from the name the reader wrote (`Name`, `Name.field`), never from an internal branch name.
- **An `http` column in a `<uniq>` group no longer lands on other rows.** The group moved its
  answers between rows like drawn values: 197 of 200 hashes beside their password column ended
  up on another row, exit 0. It is `TDC314` now; put the group around the columns the service
  reads and the `http` column follows them.
- **An `http` column in a `<distinct>` group no longer repeats its request.** The repair asked
  for another value up to a thousand times per row, and every attempt was the same request. It
  is `TDC314` too.

## [0.3.7] — 2026-11-04

### Added

- **A value can be quoted with `'` — in all five.** `value='say "hi"'` and
  `if='City == "New York"'` hold a `"` as written; nothing inside a value is escaped, so the
  other kind of quote is the only way to write one, and a double-quoted value still holds a `'`.
  It works in every tag, `<data>` and `<map>` included, and in a paired `<data pair='x'>`.
  `tdcv2 format` keeps the quote a value was written with, and writes a closing
  `</data pair='…'>` in single quotes when the pair holds a `"` — it used to write a file that
  no longer parsed. The editor support reads both: highlighting, completion inside
  `type='…'`, go-to-definition and rename through `name='…'` and `parent='…'`. A single quote
  was a `TDC001` until now, so no file that ran before reads differently. Asked for by Studio,
  which had been writing a typed `"` as `&quot;` — six characters in the data.

### Fixed

- **Parquet types a field reference by the field it reads — in all five.** `${{Dept.id}}`, where
  `Dept` is a pool reference and `id` an `increment`, came out as a `string` column: the writer
  looked the dotted name up as a sequence and found none. It now steps through the pool into its
  members, through any number of links (`${{Dept.region.code}}`), and into a compound sequence's
  named field (`${{Address.zip}}`).
- **A Parquet column the config can leave empty is nullable instead of fatal.** `parent=` on a
  number, or a `<gen if>` with no fallback branch, was typed `REQUIRED`, and the run stopped on
  the first empty row with "empty value in a required column" — on a config that prints
  perfectly well as text. A `parent=` on a pool reference blanks its fields the same way. Such
  columns are now `OPTIONAL`, and the empty rows are `null`. A declared `type=` keeps its rule:
  without `|null`, an empty value is still an error.
- **A `timeseries` or `pattern` inside a `<mix>` case or under `parent=` keeps the run's time
  axis — in all five, on every engine.** It was read at the slot the subset was dealt, which is a
  position in a shuffled order, so a wave inside `<mix percent="99,1">` came out scrambled even on
  the rows where only the first case fired. Row 7 now reads the series at 7 whichever branch
  produced it, and a drawn curve is stretched over the whole run. Both engines erred the same way,
  which is why no fixture noticed; one does now. Counters are unchanged on purpose: inside a
  subset they number `1..N` in the order the seed picks, as `counters.mdx` explains.
- **`missing_as` keeps a Parquet column as text.** `missing="0.5" missing_as="NULL"` on a number
  was typed `int64`, and the first missing row stopped the run on `"NULL" is not an integer`. The
  word is what the cell holds, so the column is `string`, as with `mask` and `case`.
- **`uniq` inside a `<pool>` is sized by the pool — in all five.** `TDC299` read the run's
  `count`, so a pool of 1,000 records with a `uniq` field warned about 48 MB on a 200,000-row
  run. The pool is built once, before the first row, so its own `count` is what the column holds:
  no warning there, and a 200,000-member pool warns even on a ten-row run. Found by the article
  agent.
- **`if=` or `default=` on a `<case>` is refused in all five — `TDC128`.** Neither attribute is
  read: a `<mix>` deals its cases by share and a `<switch>` picks one by its `is=` key, so
  `<case if="Age < 18">` handed out cases at random while looking like if/elif/else. The
  TypeScript reference has refused both since the trap was found; Python, Rust, Java and C#
  accepted them in silence, so a config checked there failed `check` in TypeScript. Four shared
  cases, checked to fail on the old ports.
- **`tdcv2 big.tdc | head` ends quietly in TypeScript and Python.** `head` closes the pipe after
  its lines; the next write failed with EPIPE, and both printed the error and exited 1, as if the
  run had broken. They now stop at once and exit 0, as Rust, Java and C# already did.

### Changed

- **A `<gen if>` sequence takes the type its branches agree on in Parquet**, by the rule a
  `<mix>` already followed: every branch an integer → `int64`, any disagreement → `string`.

## [0.3.6] — 2026-10-25

### Added

- **`<line each="Pool">` prints a pool record by record — in all five.** One line per record,
  in pool order, with every field read as `${{Pool.field}}` and a field drawn from another pool
  one level down (`${{Doctors.dept.name}}`). A lookup table now comes out of the same config as
  the rows whose foreign keys point at it, and a JSON document with several tables is several
  pools and several `each` lines — no new tag. A pool printed only this way counts as read, so
  it raises no `TDC231`.
- **The walked name carries the line's positions: `Orders._item`, `Orders._first`,
  `Orders._last` — on a list and on a pool.** They count the lines actually PRINTED, after the
  line's `if=` has dropped what it drops, so `<data if="!Orders._last">,</data>` puts a comma
  between elements and never after the last one, whatever the filter removed. They replace the
  `_count` arithmetic the report's JSON recipe needed. The line's own `if=` cannot read them
  (`TDC215`): they are counted after it decides.
- **The `json` interpolation filter.** `${{X | json}}` writes the value as a JSON string —
  quotes added, `"`, `\` and control characters escaped, every other character as written — and
  an empty value as `null`. `${{X | json:;}}` reads the value as a list joined with `;` and
  writes an array of trimmed strings, `[]` when empty. Written by hand in every implementation,
  because their JSON libraries disagree about what to escape. `json:` with nothing after the
  colon is `TDC273`.
- **`plus=` reads the distance from a column — in all five.** `<gen type="date" of="Start"
plus="Length m">` ends each appointment its own length after its start: the name is read row
  by row, in the unit after it (`s`, `m`, `h`, `d`, `w`, `mo`, `y`; a bare name means days, as a
  bare number does), a leading minus measures backwards, and a pool reference's field works
  (`Room.turnover m`). It replaces the three formulas and a `<switch>` that computing the end of an
  appointment used to take. The column must be declared above and hold one number per
  row (`TDC240`); an empty cell leaves the date empty; a cell that is not a whole number stops
  the run with the row named, since rounding `1.5` hours would put a wrong time in a cell that
  looks right. Nothing is drawn, so no other column moves.
- **`<group>` — several lines as one unit, in all five.** `<group each="Depts">` prints the lines
  and groups inside it once per element of a list or record of a pool, with that element in
  scope for every one of them, so a record of several lines can be written at all, and a nested
  document is a group inside a group: each department, then — through
  `<group each="Doctors" if="Doctors.dept.id == Depts.id">` — its own doctors, then its closing
  bracket. Each level counts its own positions, so `Doctors._last` starts over in every
  department and the commas fall where JSON needs them. Without `each`, `<group if="…">` keeps or
  drops all its lines at once instead of the same condition copied onto each — the hospital
  config repeated one on 120 lines (C10). A group lives in `<block>` or a fixture; a typed column
  inside one is `TDC209`, and its `if=` cannot read its own positions (`TDC215`). Inside
  `<compute>`, `<group>` keeps its other meaning, grouping digits.
- **`TDC312` (warning): `| json` on a list without its separator, or with another one.** Both
  print a file that parses — the whole list as one string, or a one-element array — so the
  mistake would surface only in whatever reads it. Checked for a sequence, a pool field, and the
  same field read through a reference or on an `each` line; a list joined with `|`, `}` or
  whitespace, which `json:` cannot name, is told to pick another separator.

- **Health identifiers: the US NPI, Germany's KVNR and LANR, France's RPPS and FINESS, Brazil's
  CNS.** `usa.docs.npi` is the 10-digit National Provider Identifier with its Luhn digit over the
  80840 prefix; `germany.docs.kvnr` the insurance number on the health card (letter as 01-26,
  weights 1-2, digit sums, mod 10); `germany.docs.lanr` the lifelong doctor number (4-9 weights,
  then a specialty group 01-69, pinnable as `specialty="28"`); `france.docs.rpps` the health
  professional number and `france.docs.finess` the establishment number (both Luhn);
  `brazil.docs.cns` the SUS card in its definitive form (a valid PIS, then the Ministry of
  Health mod-11 digit). Each was checked against numbers from its own source — the CMS worked
  example and 400 real NPPES records, the KVNR guideline example, the KBV pseudo numbers, the
  ANS examples and a real hospital's FINESS, ANVISA's CNS examples — and 20,000 of each passed an
  independent validator.
- **`usa.phoneAreaCode` and `canada.phoneAreaCode`: every geographic area code in service**, 372
  in the 50 states and DC and 55 in Canada, from the NANPA database of 17 October 2026.

### Changed

- **The `if=` of an `each` line is asked of every element, in all five.** It used to be asked
  once per row, before the line was walked, so it could keep or drop the whole line and nothing
  else; naming the walked list read the whole joined list. Now it decides element by element,
  with the element in scope — `<line each="Orders" if="Orders > 5000">` prints the large orders
  only. A condition naming only the row's other columns gives the same output as before.

- **`usa.phone` and `canada.phone` draw a real area code.** Every US number used to be
  `+1 202 555 …` and every Canadian one `+1 613 555 …`; now the area code is any one in service
  and the line is 555-0100 to 555-0199, the only numbers North America keeps reserved for fiction
  — 37,200 distinct US numbers instead of 10,000, and none of them, unlike the old range, a
  working service such as 555-1212. `area=` and `line=` pin either part. `common.phone.e164`
  builds its North American numbers the same way.
- **Country names in the pack registry read as names.** `tdcv2 pack list` and the picker said
  "Usa (country)", "Uae", "Dr Congo" and "Antigua And Barbuda"; they now say United States, United
  Arab Emirates, DR Congo, Antigua and Barbuda.

### Fixed

- **A pack's `<valid>` redrew a `text` base under a fixed stream in Rust and C#.** The redraw
  was keyed by the body's seed and the sequence name, which answers the same on every attempt, so
  a `text` base drew one value a hundred times: a pack whose guard rejected that value failed
  outright, and one with a second base redrew only the other and landed elsewhere than the
  reference — 11 of the 38 shipped packs with a `<valid>`, the ISO 6346 container code and
  Slovenia's postal code among them. Every base is now redrawn off the shared prng, then every
  derived value recomputed on that row (Rust recomputed it from row 0), and the fuse's message is
  the reference's. Pinned in `cases/rare-paths.json`.
- **A pack nested in a whole-column pack body was seeded from the run, not the body, in Rust's
  streaming engines.** Indonesia's NPWP16 declares a share, so its body is built over the column,
  and for an individual it is the NIK, a second pack; its keyed draws — the woman's +40 on the
  day of birth — landed on other rows than in the other four. Found by running every generator of
  every bundle through all five. Pinned in `cases/rare-paths.json`.
- **An `if=` on a `<data>` inside an `each` line was asked once per ROW in Python, Rust, Java and
  C#.** The reference asks it once per element, with the element in scope, so `<data if="Tags ==
b">` held on the line printing `b` there and never in the ports, which compared the whole
  joined list. All five now share one implementation of the `each` line per language, used by
  both engines.
- **A fixture line walking a list ignored the list's separator in Python and Java, and in the
  streaming engines of Rust and C#.** `<before>`, `<after>` and the other fixtures were handed
  no list information, so a list joined with `;` came out as one element and `_item_id` took a
  different stride. Pinned in `cases/structure.json`.
- **Fixture lines were never checked, and their `if=` was never read — in all five.** A
  `${{Missing}}` in a `<before>` was printed as written, a condition that does not parse passed
  `check`, and `<before><line if="…">` printed the line whatever the condition said. Fixture lines
  and groups are now checked as the block's are (`TDC193`, `TDC100`, `TDC215`, filters, `each=`),
  after every sequence is declared, and a fixture line's `if=` is read on the row the fixture
  stands beside. A pool printed only in a fixture counts as read (no `TDC231`). Python, Rust,
  Java and C# also refused nothing inside a fixture line: a `<gen>` or `<mix>` there is now
  `TDC131` in all five, as it was in the reference.
- **`_item` and `_item_id` were accepted outside `each=` by Python, Rust, Java and C#.** On a line
  that walks nothing, in its conditions, or in a formula, they resolve to nothing, and the four
  printed `${{_item}}` as written; the reference refused them (`TDC193`, `TDC215`, `TDC240`). All
  five refuse them now, and accept them on any line or group that walks a list.
- **A known tag written straight into a fixture was "an unknown child" in TypeScript and Rust.**
  `<before><gen …/></before>` got `TDC131`, the code for a tag nobody has heard of; Python, Java
  and C# said `TDC013`, a construct this language knows in the wrong place, with where it
  belongs. All five say `TDC013` now, and an invented tag stays `TDC131`. Pinned in
  `diagnostics/structure.json`.
- **`each=` naming neither a sequence nor a pool was accepted by Python, Rust, Java and C#.** The
  line printed nothing at all, in silence; the reference has always refused it as `TDC206`, and
  now all five do.

### Documentation

- **An AI Agents section, in all three languages.** Four pages on
  [`tdcv2-agents`](https://github.com/NickLiapin/tdcv2-agents), the skill and MCP server that
  let a coding agent write and run TDC configs: what each part does and which to choose, the
  Claude Code plugin, the skill and the server in Codex, Cursor, VS Code, Gemini CLI and any
  other MCP client, and what the agent does with a request. The Claude Code commands and the
  server were run — the plugin installed, updated and removed in an isolated Claude Code, the
  server driven over MCP through check, generate and peek; for the other clients, each command
  and file format comes from that client's own documentation. The plugin's version comes from `webdoc/src/data/agents.json`
  through two new build tokens, and `scripts/release.mjs` warns when npm serves a newer one.

## [0.3.5] — 2026-10-17

### Added

- **`tdcv2 check` says which engine will run the config, and why — in all five.** A second line
  after "is valid", or after the warnings, such as
  `tdcv2: runs on engine 1 (in memory): uniq="true" on "Code"`. `--brief` leaves
  the line out, since other programs read that format line by line.
- **A run asked to use engine 3 says when engine 1 runs it instead.** On a config the lazy path
  cannot build — a running total, a statistic, a simple `uniq`, a `parent` with no value — a forced
  `--engine 3` has always handed the run to the in-memory engine without a word, so a memory
  reading taken under it was quietly one of engine 1. It now prints a note on stderr:
  `tdcv2: note: engine 3 cannot build this config, so engine 1 (in memory) runs it: …`.

### Fixed

- **A column reading a member of a `<uniq>` or `<distinct>` group saw the value from before the
  group settled — on the in-memory engine, in all five, and in every pool.** The in-memory engine
  built every column first and settled the groups after: a `<uniq>` rearranged its members and a
  `<distinct>` repaired a colliding one, but a pool lookup, a formula or any other column that had
  read the member was already built from the old value. Nothing said so. Reported from a real
  config: a pool lookup filtered on a `<uniq>` member printed a day other than the one it looked
  up on 4,898 of 5,000 rows, and on 49,954 of 50,000 in a hospital schedule. One `uniq="true"`
  anywhere routes a config to that engine, so it reached far more configs than the ones that asked
  for it — and a pool is always built by it, so a `<uniq>` group inside a `<pool>` was wrong on
  every engine. A group now settles the moment its last member is built: members sit together
  inside their group's tag and a column reads only what is declared above it, so every reader sees
  the settled value, as the streaming engines always had. Both draw from keyed streams, so no
  other column's values move. Pinned in `fixtures/cross-language/cases/group-readers.json`: a pool
  lookup, a formula and a chain of two over a `<uniq>` member, a formula and a pool lookup over a
  `<distinct>` member, and a `<uniq>` group inside a pool, each held by an `<assert>`.

- **A condition could not read a field of a nested pool record, in all five.** A record drawn from
  a pool that holds another pool's record publishes paths like `D.room.dept.dep_id`, and a formula
  or the output read them fine — but in an `<assert>` or an `if=` every such path was refused as
  `TDC215`, "not a field of D", with a field list that named it. Only the first link (`D.room`) was
  looked up, so even two links failed. The whole path is checked now, and a misspelt link is still
  `TDC215`, with the full path as the suggestion. Pinned in `diagnostics/nested-paths.json` (paths
  one to three links deep in `each=` and `if=`, a typo at the end and in the middle) and in
  `cases/nested-paths.json`, where an `if=` and an `<assert>` read the three-link path at run time.

- **A `repeat` over a plain pack was drawn element by element on the in-memory engine of the
  TypeScript and Python implementations, and a `distinct` one inside a pool refused to run.** A
  plain list — a pack such as `medical.allergy` or a file without `weight=` — is laid out in equal
  shares on engines 2 and 3, and the Rust, Java and C# in-memory engines did the same. The
  TypeScript and Python in-memory engines drew each element instead, so `repeat="2"` over a plain
  pack printed different lists on engine 1 than on engines 2 and 3 of the same implementation. In
  a pool, where the build is not narrowed to one row first, a `distinct` repeat of a plain pack
  was refused as asking for more values than exist. Both now lay a plain list out like the other
  three. Pinned in `cases/generators.json` (a repeat over a plain pack on engine 1 equals engines
  2 and 3) and `cases/pool.json` (a `distinct` repeat of a plain pack inside a pool).

- **Each element of a `repeat` was built without its row or its own stream, in all five.** A
  `repeat` over a generator pack — `common.internet.email`, any pack whose body is a small config —
  seeded the pack body alike for every element of every row. A list inside the body, laid out
  over its one row, then gave the same value each time: in TypeScript and Python every address
  landed on one domain word, and in Rust, Java and C# the whole address repeated down the column.
  Python's, Java's and C#'s streaming engines were wrong the same way. A `repeat` over a
  distribution whose parameter names a sibling column (`lambda="Rate"`) read the first row's value
  on every row in TypeScript and C#, and was refused as not a number in Java and Rust. Every
  element is now built for its row and on its `#e{k}` stream, as the TypeScript streaming engine
  always built it. Pinned in `cases/generators.json` on engine 1, and in `engines.json`.

- **A `filter=` written inside a pool was checked against the wrong names, and in Rust, Java and
  C# not checked at all.** A pool's members read each other and nothing from the run, but the
  check looked the other side of a filter up among the run's names. In the reference a field
  beside the reference — `filter="dept_no == want"` with `want` a field of the same pool — was
  read as the word "want" and refused as a filter that can never match (TDC225), on a config that
  ran. Rust, Java and C# skipped a reference inside a pool entirely: no TDC224 for a pool that does
  not exist, no TDC226 for a field it has not got, no TDC232, no TDC225. Now, in all five, a
  filter inside a pool reads that pool's fields, and one at the top level reads the run's — the
  ports used to count every pool's fields as the run's, and passed a top-level filter that the
  run then refused. Two neighbours fixed on the way: the reference refused a pool field named
  like a run column declared above the pool as a duplicate (TDC032), and Python reported the pair
  as ambiguous (TDC232); a pool's fields are its own. Pinned in `diagnostics/pool-scope.json`.

- **`--engine 3` on a config only engine 1 can build exited 1 past 100,000 rows, in Java and
  C#.** At that size a run splits itself into threads and hands each one the engine it was asked
  for; engine 3's refusal reached every worker with nothing to fall back to, and the message
  blamed a "forced streaming engine" nobody had asked for. Four rows of the same config ran. The
  choice is now made before the run, the same way in all five, so such a run stays on one thread
  on engine 1. The routers of Python, Rust, Java and C# also learned the two rules only the
  reference had — a column derived from other rows and a `parent` with no value — which they
  used to discover at run time. Pinned in `cli.json`, with a 120,000-row run.

- **February 29 became March 1 in the reference.** Every date it parsed was built on the
  placeholder year 1900, which has no February 29, and the real year was set after the day had
  rolled over — so `from="2024-02-29"` printed 2024-03-01, and an offset measured from a leap day
  started a day late. The four ports kept the day. Found by a hospital config whose bookings for
  appointments on 2024-02-29 came out a day off. Pinned in `cases/dates.json`.
- **`<switch on="D.field">` and `of="D.field"` on a pool record did not run in Python, Rust, Java
  or C#.** The subject of a `<switch>` and the source of a date offset were looked up among plain
  names only, so a field of a record drawn from a pool was refused as TDC134 or TDC240 on a config
  the reference ran; inside a pool, Rust, Java and C# did not publish such a record's fields at
  all. Pinned in `cases/pool.json`.
- **`repeat=` inside a `<switch>` branch or a `<mix>` case was ignored by the in-memory engine of
  Python, Rust, Java and C#.** It printed one value a row where the list was asked for — on their
  engine 1 only, and on every engine inside a pool, since pools are built in memory. A hospital's
  chronic conditions came out one per patient. The branch now repeats as a sequence does. Pinned in
  `cases/mix-switch.json` on engine 1 and in a pool.

## [0.3.4] — 2026-10-16

### Added

- **`tdcv2 init --no-examples` writes the config and nothing else, in all five.** A project
  `init` also leaves three runnable examples in `tdcv2-examples/`, which is right for a person who
  typed `init` and wrong for a caller that runs it on their behalf — an AI agent that needs a pack
  store halfway through "200 customers from France" left a folder in the user's project that
  nobody asked for. With the flag, the project holds `tdcv2.config.json` and `tdcv2-packs/` and
  nothing more. `tdcv2 init --help` lists the flag, so a caller can find out from the help whether
  the engine in front of it has one, and leave it off for an older engine that would refuse it.
  Pinned in `cli.json`: the help line, and a run that must leave no `tdcv2-examples/` behind.

- **`check` warns about three configs that ran clean and came out wrong, in all five.** Each one
  passed `check`, ran without a word, and produced data that was not what the config's author
  meant — found by the agent building the MCP server, which watches models write configs and
  saw all three habits:
  - **`TDC309` — an `<env>` with no `seed=`.** Two runs, two different files, so a config handed
    to somebody else does not give them the data its author saw. A run already printed the seed
    it drew; `check` and the editor now say it before anything is run. A run given `--seed` (or
    the library's `seed` option) drops the warning, since that seed fixes the file, and a plain
    run leaves it out in favour of its own line, which carries the seed to repeat it with.
  - **`TDC310` — `mm` in a date format with no hour.** `mm` is minutes, while `%m` and a
    hand-written `yyyy-mm-dd` mean the month: `format="YYYY-mm-DD"` printed `2025-00-24` on
    every row.
    A format with minutes and neither an hour nor a second beside them is now named, with `MM`
    as the fix; `HH:mm` and `mm:ss` are left alone, and so is a bracketed `[mm]`.
  - **`TDC311` — an XML entity inside `<data>`.** TDC expands no entities, so
    `{&quot;a&quot;: 1}` reached the output exactly so and was not JSON. `<data>` takes `"`, `<`,
    `>` and `&` as they are; the warning names the entities it found. A warning rather than an
    error, because a config writing HTML may want `&amp;` in its output.

  All three are warnings: `check` still exits 0. Pinned in
  `fixtures/cross-language/diagnostics/silent-traps.json` — eighteen cases, the shapes that must
  stay quiet among them — and in `cli.json` for what `check`, a run and a run with `--seed`
  print.

### Fixed

- **`format=` on a date measured from another was never checked, in all five.** A date drawn
  with `from=`/`to=` had its format validated, and a date placed with `of=`/`plus=` prints
  through the same `format=` and had nothing: `format="YYY"` printed `25Y` on every row while
  `check` called the file valid. It gets the same check now — `TDC152` for a token that is not
  one, and the new `TDC310` beside it.

## [0.3.3] — 2026-09-29

### Added

<!-- covers: uniq over an advanced_regex pattern -->

- **`uniq="true"` takes an `advanced_regex` pattern, and its weighted shares stay exact.**

  ```xml
  <sequence name="Plate" uniq="true">
      <gen type="advanced_regex" value="(?%{60:77;40:78})[A-Z]{2}[0-9]{3}"/>
  </sequence>
  ```

  Measured at 1 000 rows: exactly 600 plates start `77` and 400 start `78`, as without `uniq`,
  and all 1 000 differ. A weighted choice is a promise about the COLUMN and uniqueness a promise
  about every row, so the column is dealt first, share by share, and a value that repeats is
  drawn again along the branches its row was dealt. No share moves by a single row; rows whose
  values already differed are left exactly as dealt.

  That changes the question "is there room?". `(?%{70:RU;30:US})-[0-9]{3}` can make 2 000 strings
  — exactly as many as 2 000 rows ask for — and its RU share needs 1 400 of the 1 000 that start
  `RU-`. A check on the pattern alone would pass and then stall. So each share is counted along
  its own branches, and a share that cannot fill its rows is refused before anything is redrawn:
  "the 70% (branch 1 of 2) share … is 1400 rows, and it can make at most 1000 different
  strings". A nested share is named by both branches it took.

  A conditional that reads a weighted group keeps agreeing with it after a redraw — the group is
  dealt, so the branch that reads it is too. Where a weighted choice stands under a repeat, an `|`
  or a conditional, a row's branches also depend on its free draws; a redraw that wanders onto
  different branches is thrown away rather than moving a share, the share is counted with the
  pattern's whole count, and one that runs dry is reported after a run of repeats.

  Weighted choices are told apart by identity, never by value. In Python and Java a node compares
  equal to another written the same way — a dataclass, a record whose branch list compares by
  content — and `(x(?%{50:a;50:b})|y(?%{50:a;50:b}))` would let a redraw carry an x row to the y
  side. A shared case pins exactly that pattern, and it was checked by putting value equality back
  in both: the case failed in both. Rust nodes have no equality to misuse, and C# records compare
  their branch lists by reference; in those two the case was checked by removing the identity
  test altogether, and it failed there too.

  Pinned five ways: the whole-pattern count for ten advanced patterns in `regex-space.json`;
  seven shared cases for the exact sequence of redraws — shares, a whole space, a conditional, a
  nested choice, a choice inside `{2}`, a choice under `|` where redraws stray, and the twins —
  and four refusals in `cli.json`.

<!-- covers: uniq over a regex pattern -->

- **`uniq="true"` takes a `regex` pattern.** A plate number, an invoice code, an order ID —
  anything a pattern describes and no two records may share:

  ```xml
  <sequence name="Plate" uniq="true">
      <gen type="regex" value="[A-Z]{2}-[0-9]{4}"/>
  </sequence>
  ```

  It used to be refused as "its values cannot be enumerated", and the reason was never true.
  Nothing is enumerated for a plain integer range either — the draw is simply taken again when
  it repeats. What uniqueness needs from a source is its SIZE, so that a count it cannot meet
  is refused before drawing rather than discovered after, and a `regex` pattern has one: `*`,
  `+` and `{n,}` are not allowed, so every pattern is finite. Its size is counted over the parse
  tree — a class counts its characters, a sequence multiplies, `|` adds, `{m,n}` adds every
  length it allows — so `[A-Z]{2}-[0-9]{4}` is 26² · 10⁴ = 6 760 000, and asking for more is
  refused naming both numbers.

  A pattern whose length varies runs out of its short forms first, because `{2,10}` picks each
  of its nine lengths one time in nine. Measured: `[0-9]{2,10}` asked for 200 000 unique values
  gives out all hundred two-digit strings and all thousand three-digit ones, and leans longer
  after that. Without `uniq` the same 200 000 rows held only 140 535 different values — the
  hundred two-digit strings had been drawn 22 413 times.

  The count is exact for what identifiers are made of and an upper bound otherwise:
  `(a|ab)(c|bc)` reaches `abc` two ways and is counted twice. So the drawing also watches for a
  run of repeats, and a request that outruns the strings that really exist stops with the reason
  instead of looping — after at least 100 000 in a row, and twenty times the expected wait for a
  fresh value near the end, so that asking for every one of the million strings of `[0-9]{6}`
  still finishes. `advanced_regex` stays refused: its weighted branches need a different count.

  Pinned five ways: every counting rule in `fixtures/cross-language/regex-space.json`, the exact
  sequence of redraws in four shared cases — one of them all hundred strings of `[0-9]{2}`, where
  nearly every late draw is a repeat — and both refusals in `cli.json`.

### Fixed

- **A `formula` or a date offset inside a `<case>` works, and nothing derived passes `check`
  only to break the run.** A `<gen>` can stand in six places: as a whole `<sequence>`, as one of
  its `if=` branches or the fallback after them, inside a `<case>` (of a `<mix>` or a `<switch>`,
  at any depth), as a part of a composed sequence, or as a field. Only the first was built right
  for the derived types. Measured before this release, on all five implementations:

  ```
  D=2020-03-05 C=1975-09-23      a date offset in a <case>, of="D" plus="1d"
  ```

  `of=` and `plus=` were dropped without a word and an unrelated date was drawn — a plausible
  value in a column that looked right. `formula`, `running` and `stat` stopped the run with
  `gen type "formula" not yet supported` after `check` had called the config valid (the C#
  command line crashed with a stack trace; Python computed a formula on one engine and failed on
  the other). A `<gen type="pool">` as the fallback branch or a composed part printed
  `${{Ref.field}}` as literal text on every row.

  Now the rule follows how much of the run each construct reads:
  - **`formula` and a date offset read only their own row**, so a branch can hold them: a
    `<case>`, an `if=` branch, the fallback. Each row the branch holds is computed from that row,
    `_count` is the row's own number, and an empty column read leaves the part empty. A formula
    streams there as it does at the top level; a date offset is the in-memory engine's, as it
    already was — engine 2 refuses it by name and auto-routing never sends it there. A ranged
    `plus=` draws from the row's own stream, so a row keeps its step however the branch split
    changes. Built over the whole run and picked from, the in-memory engine now computes only
    the rows a branch keeps, so `Y / X` in a `<default>` that never sees `X = 0` runs on every
    engine instead of refusing a division nobody asked for.
  - **`running`, `stat` and a formula that reads `prev()` are whole columns**, so they must be a
    `<sequence>` of their own: `TDC295` now refuses them in a `<case>`, as a fallback, a part or a
    field, not only under `if=`.
  - **None of the derived types is a part or a field of a record** — its parts are drawn and
    rearranged together, and a computed value moved to another row no longer describes it
    (`TDC295`). A pool reference, which publishes a whole member, is refused in every place but a
    sequence of its own (`TDC268`).

  Pinned five ways: fifteen rendering cases in `fixtures/cross-language/cases/branch-derived.json`
  under `mode="memory"` (so the in-memory engine is held to them too, with engines 2 and 3 in
  `engines.json`), including a `<default>`, a multi-key case, a nested `<switch>`, a fallback
  branch and an `if=` branch whose other rows would divide by zero; and thirty placement
  diagnostics — every place a derived type or a pool reference can stand, in
  `diagnostics/derived-place.json`, `derived-columns.json` and `pool.json`.

- **A statistic over a column of words is refused instead of printing `NaN`.** `op="mean"`,
  `median` and `stddev` over text parsed each cell as a double and wrote `NaN` on every row with
  exit 0 — in four of the five; Python refused in its runtime's own words ("could not convert
  string to float"). `sum`, `min` and `max` already refused through the running total, in that
  total's words. Every op but `count` now refuses the same way, in the statistic's own words:

  ```text
  stat ("S"): column "T" holds "abc", which is not a number, so op="mean" has nothing to compute
  ```

  A number is what the running total reads as one — digits, an optional sign and fraction — so
  `1e3` is refused by `mean` exactly as it always was by `sum`; `count` still counts any cell.
  Pinned in `cli.json` (`mean` and `sum`) and `cases/stat.json` (`count`).

- **A run that fails no longer destroys the file it was writing to.** With `-o out.csv`, a
  failed run truncated an existing `out.csv` to nothing in four of the five and deleted it in
  the fifth — the previous, successful run's output gone — and with nothing there before, four
  left an empty file behind, so "the file appeared" looked like success. The output is now
  written as `out.csv.partial` beside the destination and renamed over it only when the run
  finishes; a failure removes the partial file and leaves the destination byte for byte. The same
  holds for Parquet, which one implementation already did this way, and for the parallel
  writers. A symbolic link stays a link (its target is written), and a destination that cannot
  be replaced by a rename — `-o /dev/stdout`, a device — is written in place as before. Pinned in
  `cli.json` for text, Parquet and a parallel `--jobs` run, with a new `absent` key the five
  harnesses now read; the edges a config cannot reach — a link stays a link, a failure halfway
  through a write takes its partial file with it — by unit tests in all five.

- **A misspelled attribute on a `<compute>` tag is refused (`TDC015`), as it is on `<gen>`.**
  Nothing checked these names, and one letter changed the output without a word:
  `<join sep="-">` gives `a-b-c`, `<join seperator="-">` gave `abc`. Of sixteen attributes
  misspelled one letter at a time, nine passed `check` and eight of those produced a different
  file; the other seven were refused for the wrong reason, pointing at the tag that needed the
  missing value rather than the one that lost it. Each tag now accepts exactly what it reads
  (`comment=` is accepted everywhere), the refusal lands on the misspelled attribute with the
  nearest real name, and the downstream echo is gone — `<int val="7"/>` is no longer reported
  as `<int v="">`. Measured against all 665 `<compute>` blocks in the packs, the docs and the
  tests before being switched on: no refusal of a working config. Pinned in
  `diagnostics/compute-attributes.json`.

- **A `<compute>` part that would be thrown away, or that the run cannot execute, is refused
  before the run.** A slot holds one value and the evaluator keeps the last, so a second value
  replaced the first in silence: `<result><str v="a"/><str v="b"/></result>` printed `b`, and
  `<upper>` over `a` and `b` printed `B`. `<test>` asked only its first predicate and
  `<is_digit>` read only its first child, so a second one was never looked at. Six more shapes
  passed `check` and stopped the run with a message naming no file, no line and no code: an
  empty slot, an empty `<test>`, an `<is_digit>` with nothing to ask, `<when>` or `<test>`
  outside the `<choose>` that reads them, `<let>` where a value is read, and `<data>` or `<map>`
  inside `<compute>`. Each now has a code (`TDC189` for the dropped part, `TDC183`, `TDC187`,
  `TDC181`, `TDC180`) on the tag it concerns. None of the 688 `<compute>` blocks in the packs,
  the docs and the tests is refused. Pinned in `diagnostics/compute-one-value.json`.

- **A failing `<assert each=>` stops every reader of the run, not only the text.** `toArray`,
  `toColumns`, `iterate` and `getAt` handed back the rows that failed it without a word in four
  of the five — `that=` was checked while the run was prepared, `each=` only in the loop that
  writes text — so a config that looked verified, read the way test code reads it, verified
  nothing. Each reader now refuses with the same message: the whole-run readers check every
  row, `iterate` each row just before handing it over, `getAt` the row it returns. Rust, which
  makes the whole run when the object is created, already refused at creation. Pinned in
  `api.json` for all five; reported by the agent building the MCP server.

- **`check --brief` names the column the full report names, and keeps "did you mean".** The
  brief line printed the column counted from 0 while the full report counted from 1, so the
  two forms of one diagnostic disagreed by one; and it dropped the near name, the part that
  fixes a typo on the first try. The line is now

  ```text
  CODE line:col message :: hint :: help: did you mean "…"?
  ```

  — the near name last and labelled, so a reader that took the hint as the second field still
  does. A program that read the column and added one itself must stop adding it. Pinned in
  `cli.json` for all five.

- **`check` refuses a `uniq="true"` draw that the run would refuse (`TDC218`).** A unique
  value is drawn without replacement, which needs every possible value listed up front; the run
  refused a draw from anything else, and `check` had called the config valid. The commonest is
  the first thing anybody asks of test data — a unique email over `common.internet.email`, a
  pack that composes each address — and the same held for a builtin date template, a date
  range, a `timeseries`, a text list with `percent=` and a number that is not a plain integer
  range. `check` now asks the run's own question, so the two cannot disagree, and the hint
  shows the way out: build the value around a counter. A compound's fields and an env-level
  `<uniq>` group, which rearrange instead of drawing, are untouched. Pinned in
  `diagnostics/uniq-draw.json`; reported by the agent building the MCP server.

- **`tdcv2 pack` goes through the proxy the environment names, in all five.** Node's `fetch`
  and Java's `HttpClient` read no proxy variable, so behind a proxy — a corporate network, a CI
  runner, an agent's sandbox — `pack add` went straight for the registry and failed, the
  TypeScript CLI with two words, `fetch failed`, and the Java one with `(null)`, while npm and
  curl worked on the same machine. All five now apply one rule, the one curl and npm use:
  `https_proxy`/`HTTPS_PROXY` (or `http_proxy`/`HTTP_PROXY` for an `http` address), then
  `all_proxy`/`ALL_PROXY`, minus the hosts in `no_proxy`/`NO_PROXY`; a proxy without a scheme is
  `http://`; a user and password in it are sent and never printed. A failure names the address,
  the proxy it went through and the variable that chose it, and what the network answered. The
  proxy is handed to curl, urllib and .NET explicitly rather than left to each one's own reading,
  so the five cannot choose differently. Verified through a live proxy that demands credentials,
  listing and installing a real pack; pinned in `cli.json` with eight offline cases and a new
  `env` key. Reported by the agent building the MCP server.

### Changed

- **A plain `formula` or a date offset may carry `if=`.** `TDC295` refused both, together with
  the constructs that really are whole columns. They read only their own row, so an `if=` branch
  is a branch like any other: `<gen if="X > 0" type="formula" expr="Y / X"/>` beside a fallback
  now runs, and computes only the rows it wins. `running`, `stat` and a formula that reads
  `prev()` stay refused.

## [0.3.2] — 2026-09-22

### Fixed

<!-- covers: dotnet tool roll forward -->

- **`dotnet tool install --global Tdcv2.Cli` installed a command that would not start.** The
  tool is built for `net6.0`, and a .NET EXECUTABLE rolls forward only within its own major
  version by default — so a machine carrying .NET 8 or 9 and not .NET 6 answered `tdcv2` with
  "You must install or update .NET to run this application". .NET 6 left support in November
  2024, which makes that most machines. The tool now declares `RollForward=LatestMajor` and
  runs on whatever newer runtime is there.

  The library is unaffected and always was: a `net6.0` library is consumable by a newer app
  already. Only the executable had to ask.

  Found by `npm run verify:published`, which shipped hours earlier in 0.3.1 and installs all
  five from the registries the way a stranger does. It went red on its first run — on a runner
  that had only .NET 8, which is the point of running it somewhere that is not the machine the
  release was cut on.

## [0.3.1] — 2026-09-21

### Added

<!-- covers: interpolation inside a case body -->

- **A `<data>` inside a `<case>` can read the row it is on.** The data-pack page said
  interpolating other fields inside a case "isn't supported yet"; what it actually did was
  worse than unsupported. The seven characters `${{City}}` reached the output verbatim, on
  every engine, with `check` calling the config valid — and not only in a pack, but in any
  config at all.

  ```xml
  <sequence name="City"><gen type="text" value="Alpha,Beta,Gamma"/></sequence>
  <mix name="S" percent="60">
    <case><data>${{City}} North</data></case>
    <case><data>${{City|upper}} South</data></case>
  </mix>
  ```

  `${{Name}}` there now resolves the way it does in an output line, filters included,
  reading the row the case is being built for. It rides the seam a nested `<switch>`
  already reads its subject through, so both engines answer the same question the same way
  — verified byte for byte on the in-memory and the streaming path in all five.

  That is a different thing from a `<gen type="template">` beside it: the generator draws a
  NEW value, while a reference keeps the record coherent with what the row already holds.

  **A name nobody declared is now refused** with the `TDC193` a `<line>` has always given.
  It could not be checked where the tag is walked — a case body may name a column declared
  BELOW it, and mid-walk that column does not exist yet — so the node is put aside and
  answered once every declaration is known, exactly as an `if=` expression is, with the
  complaint spliced back where the tag stood. None of the 884 bundled packs was affected.

<!-- covers: repeat with order=sequential, TDC307 -->

- **A row can hold several values walked in order — a fixed `repeat=` beside
  `order="sequential"`.** The combination was refused (`TDC254`) with the refusal itself
  saying the feature "can be built afterwards, against fixtures, like every other feature
  here". This is that.

  ```xml
  <sequence name="Step"><gen type="text" value="created,paid,shipped,delivered" repeat="4" order="sequential"/></sequence>
  ```

  Element k of row r takes source value `r × N + k`: the walk carries ON across rows
  rather than restarting. Four steps over a list of four is therefore the whole list on
  every row — a record's entire lifecycle in one sequence, unrolled with `each=`, where
  before it took a hand-written `<mix>` of legal paths. Over a shorter list the rows
  differ: `value="a,b,c" repeat="2"` gives `a,b`, then `c,a`, then `b,c`.

  **Carrying on is what makes it a generalisation rather than a second meaning.** At
  `repeat="1"` the column is exactly what `order="sequential"` alone has always produced;
  a walk that restarted per row would make the same spelling mean something new. Two
  fixtures sit next to each other to pin that — the same list, one with `repeat="1"` and
  one without — and a third pins the part a single row cannot show, that row 1 continues
  where row 0 left off.

  What the engines used to do, and why the refusal was right: engine 1 gave the row four
  elements that were all the SAME value and never advanced; engines 2 and 3 dropped the
  repeat entirely and emitted one walking value. `check` called that config valid.

  Still refused, each for a reason of its own rather than for lack of work:
  - **A ranged `repeat="2..5"`** (`TDC254`) — a walk advances by a fixed number of values
    per row, and a row whose length comes from the length quota has none. Row 5 would
    start wherever rows 0 to 4 happened to leave off, which is what every engine here is
    built not to do.
  - **A walked `date` with any `repeat=`** (`TDC254`) — it carries an instant beside its
    text, and a row holding several dates has no single one to give `of=` and `plus=`.
    That failure would be quiet, which is worse than wrong.
  - **`distinct="true"`** (`TDC307`, new) — it draws without replacement, and a walked row
    draws nothing at all: its values are decided by its position.

  `cycle="false"` now says which element of which row ran out, rather than naming a row
  number that was really a position in the walk.

<!-- covers: per-row assertions, TDC306 -->

- **`<assert each="…">` — the per-row assertion the page had been calling a different
  feature.** `that=` states a property of the finished run and reads whole-run values once;
  `each=` states one every row must have, and is answered on every row:

  ```xml
  <assert each="Amount > 0" says="every amount is positive"/>
  ```

  That exact config used to be REFUSED — `"Amount" is not the same on every row` — and the
  refusal was right: read once, it would have checked row 0 and called the run verified.
  What was missing was somewhere for the claim to go. The refusal now names it.

  It rides the seams that already exist: the `if=` expression language, over the scope
  `if=` itself gets — this row's columns and the row built-ins — and the row loop both
  engines share, so a per-row assertion means the same thing and costs the same whether the
  run is held in memory or streamed. Unlike `that=`, it needs no `<gen type="stat">` column,
  so a config carrying one still streams.

  **It stops at the first failing row and names it**, with the value that broke it:

  ```text
  tdcv2: assert failed on row 16: a fee is never negative
    Fee >= 0   with Fee = -3
  ```

  Stopping rather than counting is the honest promise: on a streaming engine the rows before
  it are already on disk, so "checks the whole file, then reports" is not something every
  engine could keep. Rows are checked in order, each before it is written, so the row named
  is always the first.

  That is also why a config with an `each=` assertion **runs single-threaded**. Workers each
  own a range and would each stop at their own first failure, so the row a reader is shown
  would be whichever thread reached one — measured, the same config and seed named row 50001
  on one run and 150004 on the next. It now joins `uniq="true"` as a reason `--jobs` says it
  cannot split and carries on with one thread; the default path and `--jobs 1` were already
  deterministic and are unchanged.

  Refused rather than guessed at: `that=` and `each=` on one tag (`TDC306`) — they are
  checked a different number of times, and a reader could not tell which of the two the
  sentence in `says=` describes. `says=` stays required for both.

<!-- covers: regex named groups and conditionals -->

- **The `regex` generator learned named groups and conditionals** — the last two rows in
  its "what's not allowed" table that said "not implemented yet" rather than giving a
  reason:

  ```xml
  <gen type="regex" value="(?<area>0[1-9]{2})?(?(area)-|8 )[0-9]{4}"/>
  ```

  The area code is optional; where it appears a `-` follows it, and where it does not the
  row begins `8 ` instead. `(?<name>…)` names a group, `\k<name>` repeats it, and
  `(?(name)yes|no)` — or `(?(1)yes|no)` — asks whether that group produced anything.

  A pattern could already repeat a group with `\1`, but it could not react to one, so a
  separator that belongs to an optional part meant two configs or a `<switch>`.

  **The conditional draws nothing.** It reads a decision the group already made, so a
  pattern that gains one keeps every other value in its column: the named-group fixture
  prints `BY-BY`, `NC-NC`, `EE-EE` beside the plain `[A-Z]{2}-\d{3}` fixture's `BY-546`,
  `NC-665`, `EE-623` — the same draws, from the same seed.

  Refused rather than half-honoured, all as `TDC097`: two groups under one name (a
  reference would be a coin toss between them, settled by whichever the parser recorded
  last) — caught where the name is written, so a repeat nested inside its own group is
  caught too; a name that is not a name; `\k<name>` or a conditional naming a group
  declared LATER, which has produced nothing and could never be taken; a third branch in
  a conditional, since a choice inside a branch has a spelling of its own —
  `(?(area)(?:x|y)|z)`.

  `(?<=…)` and `(?<!…)` stay lookbehind rather than becoming a group named `=`, and
  `\k` outside `\k<…>` is now an error instead of a literal `k`.

<!-- covers: parquet map columns -->

- **Parquet can write a `MAP` column — `type="{}int64"`.** The typed-output page had
  carried `MAP` under "not yet supported" since the format landed.

  ```xml
  <data name="gauges" type="{}int64|null">cpu:${{Cpu}},mem:${{Mem}}</data>
  ```

  reaches a reader as `MAP<STRING, INT64>`, so `gauges['cpu']` is a query rather than a
  string somebody has to pull apart, and a `missing=` behind a value arrives as a real
  `null` inside the map. Two independent readers confirm it: pyarrow types the column
  `map<string, int64>`, DuckDB queries through it.

  **The key is always text.** Parquet forbids a null key, the cell arrives as text
  anyway, and a second type parameter would double the syntax to buy a conversion nobody
  asked for — so `{}T` reads "a map from text to T" and there is nothing else to decide.
  `|null` binds to the VALUE, exactly as it binds to a list's element. The key is
  everything before the first `:`, so a value may hold colons and a key may not; an empty
  cell is an empty map.

  Three cells are refused rather than guessed at, because each would leave a map quietly
  missing an entry: a piece with no `:` at all, an empty key, and a key repeated inside
  one row (readers disagree about which of the two wins, and some drop that row's map
  entirely).

  Writing it broke the "one declared column is one leaf" assumption in all five writers:
  a map is two leaves under a repeated group, each with its own chunk, statistics and
  `ColumnOrder` entry, and the footer had to start addressing chunks by `path_in_schema`
  rather than by column. Twelve hand-computed repetition/definition level cases and a
  shared fixture hold it, and the five produce byte-identical files.

  Still not built, and now said plainly on the page instead of bundled in with `MAP`:
  lists of lists (`[][]int64`), which would need a second separator.

<!-- covers: pack manifest -->

- **A pack folder can describe itself — `_pack.json`, and `tdcv2 pack info` to read it
  back.** The last of the pack format's "not yet built" notes.

  A folder of packs was all content and no provenance: the lists and generators said
  what they produced and nothing about where they came from. Fine while the only packs
  are the bundled ones; not fine the moment somebody hands you a folder and asks whether
  the data you built from it may be shipped.

  ```json
  {
    "name": "Acme internal packs",
    "version": "1.2.0",
    "license": "MIT",
    "author": "Acme Data Team",
    "homepage": "https://acme.example/packs",
    "description": "Product codes and internal identifiers."
  }
  ```

  Every field optional, and **nothing here reaches the generated data** — the same seed
  gives the same bytes whether the file is there or not. Looked for in each configured
  data path and each folder one level inside it: the two shapes a manifest takes ("this
  whole folder is my pack", "this locale inside came from somewhere of its own"), and no
  deeper, because a single list of city names has no answer of its own to who wrote it.

  A broken manifest is **an error in `pack info` and silence in a run**, and the
  difference is what the file can reach. Reading it is the whole of that command's job,
  and a licence its author wrote that nobody can read is worse than one nobody wrote;
  a generation, meanwhile, never reads the file at all, so stopping one over it would be
  blocking work on a field the work does not depend on. Keys TDC does not know are kept
  quietly, so a folder written for a newer version still works.

  Seven shared CLI cases pin it, so the five implementations print the same thing.

<!-- covers: advanced_regex named groups and conditionals -->

- **`advanced_regex` learned named groups and conditionals** — the two constructs its
  own page had been describing as "planned, not yet implemented":

  ```text
  (?<sex>(?%{50:male;50:female}))/(?if{sex=male:Mr;sex=female:Ms})
  ```

  Every other construct in that generator decides a value from randomness alone, which
  is why a pattern could describe a postcode or an identifier but never a title that
  agrees with a sex chosen two characters earlier. Cross-field logic meant abandoning
  `advanced_regex` and rebuilding the column as a `<switch>`.

  A branch is a full `advanced_regex` expression, so weighted choices and further
  conditionals nest inside one. Branches are tried in the order written and the first
  match wins; `*` is the branch that matches everything else. A row that matches NO
  branch produces nothing at all for that part — deliberate, because the pattern said
  nothing about that value and quietly taking the first branch would pair the wrong
  things in a file that otherwise looks right.

  The conditional READS the weighted choice and does not disturb it: over 200 rows
  `(?%{70:RU;20:US;10:DE})` still comes out exactly 140 / 40 / 20, with each row's
  second half following from its own first half.

  Refused rather than half-honoured: a conditional reading a group declared LATER in
  the pattern (built left to right, so that group has produced nothing and the branch
  could never be taken); two groups under one name; a branch with no `name=value` test.
  `(?<=…)` and `(?<!…)` stay lookbehind rather than becoming a group named `=`.

<!-- covers: timeseries seasonalities and AR noise, TDC304, TDC305 -->

- **Several seasonal waves at once, and noise that remembers — the two things the
  timeseries page promised and did not have.** `period`, `amplitude` and `peak_at` each
  take a list now, one entry per wave, and the waves sum: `period="7,365"
amplitude="120,400" peak_at="5,182"` is a weekly season and a yearly one on one column.
  A single wave is byte-identical to what it was.

  `noise_correlation="0.9"` makes the jitter sticky — the AR(1) model, where a row that
  reads high is followed by another that reads high. It matters because code tested only
  against independent noise has never met the case it actually fails on.

  The textbook AR(1) is a recurrence, `e(t) = φ·e(t−1) + z(t)`, which a seekable engine
  cannot evaluate: row 900,000 would have to replay 900,000 rows. Written out it is a
  weighted sum of the past innovations whose weights fall off geometrically, so the noise
  is DEFINED as that sum over a fixed 64-row window and evaluated directly — the same
  terms in the same order on both engines, and any row computable on its own. The sum is
  normalised by its own weight vector, so every row has the same spread and the first
  rows of a column are not quieter than the rest. Measured: autocorrelation `φ^h` at lag
  h, spread unchanged by `φ`, and all three engines byte-identical on a million rows with
  `φ=0.9` — including the parallel workers, which start mid-run.

  Cost, measured: 64 draws a row would have been forty times the price of plain noise
  (13.9 µs against 0.32). Keeping the window's draws in a ring makes it one draw a row —
  0.35 µs, or +9% on a whole million-row run.

  Two shapes refused rather than guessed at: seasonal lists whose lengths disagree, or a
  `0` among several periods (`TDC304`); a correlation outside −1..1 or with no `noise=`
  beside it (`TDC305`).

<!-- covers: missing_when, TDC303 -->

- **`missing_when="…"` — MAR and MNAR, not just MCAR.** `missing="p"` blanked values
  without regard to anything else, which is one of the three ways real data goes missing
  and the least useful: the holes carry no signal, so nothing can be learnt from them.
  The new attribute is a condition — the same expression language `if=` speaks — deciding
  which rows are **eligible** at all, while `missing="p"` still decides how often an
  eligible row goes blank:

  ```xml
  <gen … missing="0.4" missing_when="Age < 30"/>          <!-- MAR:  another column -->
  <gen … missing="0.5" missing_when="_value > 150000"/>   <!-- MNAR: the value itself -->
  ```

  `_value` is the value this generator produced for the row — a name the language
  provides, like `_count` and `_last` — and it is the value **after** `anomaly=` has run,
  because that is what the row would have carried. So `anomaly_flag` and the blank agree:
  a blanked cell has no spike left to label.

  Three things the shape refuses rather than guesses at, each `TDC303`: an empty
  condition, a condition with no `missing=` rate beside it, and `missing_when` on a
  `repeat=` cell (which holds several values on one row while the condition asks about
  one). A name that looks like a column and is not takes the road every other condition
  takes and is reported as `TDC215`.

  The condition is evaluated per row against the same column reader both engines already
  use, so a streamed run and an in-memory one produce the same file. Four cross-language
  fixtures pin that pair — the inline-built types (a timeseries, a counter) took their
  blanking draw off a keyed stream that skipped the condition entirely, and blanked every
  row.

### Fixed

<!-- covers: pack picker escape key pushback -->

- **Pressing Esc in the `tdcv2 pack` picker did nothing, and then ate your next keystroke.** A
  terminal sends one byte for Escape — and the same byte starts every arrow key, so the only way
  to tell them apart is whether anything followed. Python, Java and Rust found out by READING the
  next byte, and when it turned out not to be `[`, they threw it away. On a real terminal that
  read blocks, so Escape appeared dead until you pressed something else, and what you pressed
  then vanished: Esc to leave the search box, then Down, and you left the search box but the
  cursor never moved.

  The byte is handed back now — reading it was the question, not a decision to consume it — so
  nothing is ever lost. Java does better still and never reads it: `InputStream.available()`
  answers "is anything waiting" outright, so Escape lands the moment you press it. C# was right
  all along for the same reason, `Console.KeyAvailable`, and TypeScript never had the problem
  because Node's readline gives up waiting after half a second. Rust has no way to ask — its
  standard library has no such call and the crate takes no dependencies — so there Escape still
  waits for the next keypress, and no longer swallows it.

  Two vectors in `fixtures/cross-language/pack-picker-keys.json` pin the handing back, and the
  search run in `pack-picker-screens.json` now presses Escape in the MIDDLE of the script — the
  one key no run could contain before — and all five draw the same screens.

<!-- covers: pack picker ascii group glyph -->

- **In the `tdcv2 pack` picker's ASCII mode, the cursor and "you can open this" were the same
  character.** A row you could step into was drawn `> > Choose what I need` — the first `>` the
  cursor, the second the mark saying the row leads somewhere, and nothing telling you which was
  which. On a terminal that can do Unicode they have always been different glyphs (`❯` and `»`);
  it was only the ASCII fallback, which is what the old Windows console and `TDCV2_ASCII` get,
  where they collided. The mark is now `+`, the character an ASCII tree has always used for a
  node that opens: `> + Choose what I need`. The `[+]` on an installed pack is bracketed and
  never appears in the same list.

  One character in five files, and the shared screen fixture checked all five against each other
  in a single pass — which is what it is for.

<!-- covers: pack picker escape sequence decoding -->

- **The `tdcv2 pack` picker typed a `~` into its own search box when you pressed Delete.** A
  terminal cannot say "the user pressed Page Up" — it sends bytes, and the page keys arrive as
  `ESC [ number ~`. Java, Rust and C# read on to that closing `~` only for the four numbers they
  recognised: Home, End, Page Up and Page Down. Delete (`ESC[3~`) and Insert (`ESC[2~`) answered
  `unknown` and left the `~` unread, and the next turn of the picker's loop took that `~` for a
  keystroke and put it in the filter. Python consumed it — its guard was any digit — but all
  four then looked only at the FIRST digit, which made F5 (`ESC[15~`) a Home key everywhere.

  All four now read a numbered sequence through to whatever byte ends it and name the whole
  number, so an unknown key consumes exactly its own bytes and nothing more, and a modifier held
  on an arrow (`ESC[1;5A`, ctrl+up) is that arrow instead of a read that swallowed the stream
  hunting for a `~` that was never coming.

  Only TypeScript was never affected: it decodes through Node's readline and never sees a raw
  byte. C# looked like it did not either — it asks `Console.ReadKey` first — but .NET hands back
  a bare escape whenever the terminal database cannot name the whole sequence, and the hand-written
  fallback behind that is where the same four numbers were spelled out. The vectors in
  `fixtures/cross-language/pack-picker-keys.json` are read by the three that decode from a stream;
  C#'s decoder reads the console directly and has no stream to be handed.

<!-- covers: pack picker map projection rounding -->

- **The `tdcv2 pack` picker put a country's spark in different places in different
  implementations.** The map lights a pixel where each chosen pack's country actually is, and
  the column is `round(…)` — a word the five languages do not agree on. Python breaks a tie to
  the EVEN number; Rust and C# break it away from zero; TypeScript and Java round half up. The
  expression lands on a tie constantly: at a 60-column map Belarus, Ireland, New Zealand,
  Suriname, Uruguay and Zambia all give exactly x.5, and Python drew every one of them a column
  to the left of the other four — **58 (country, map size) pairs among the 198 points that
  ship**. Below zero it was the other way: a point on the frame's western edge gave -1 in Rust
  and C# and 0 elsewhere, so the pixel was lit in three implementations and not in two.

  All five now spell `floor(x + 0.5)` out rather than saying `round`, and the map's geometry —
  the fitted size for a terminal, the rasterised continents, and where a point lands — is pinned
  in `fixtures/cross-language/pack-picker.json`, checked by every implementation and by
  `verify:derived`. The picker was about 5,600 lines with no test in any language, the largest
  untested surface in the project; the five copies of the continent outlines were identical when
  this was written, measured coordinate by coordinate, with nothing standing between them and a
  quiet edit.

<!-- covers: rust streaming distinct repair over a repeating member -->

- **Rust's streaming engines rebuilt one element where a repeating cell has several.** A
  `<distinct>` member carrying `repeat=` is rebuilt from scratch when it collides with a
  sibling, and that rebuild asked for ONE value and handed it back as the whole cell. A
  repaired row came out holding one element while every other row held two:

  ```
  <distinct> over two repeat="2" members
  Rust, engines 2 and 3    a,a / a
  everywhere else          a,a / a,b
  ```

  The four other implementations rebuild the whole cell, lengths and all, and were right.
  Found by a case written to reach the per-row repeat layout — the layout every large run
  with `repeat=` takes and no test had ever executed.

<!-- covers: advanced_regex named backreference -->

- **`advanced_regex` swallowed `\k<name>` and printed it as text.** The escape reached no
  branch of its own, so it fell to the rule that an unknown escape is the character itself —
  the backslash was dropped and `k<a>` went to the output as three ordinary characters:

  ```
  regex           (?<a>[A-Z]{2})-\k<a>   →   RI-RI
  advanced_regex  (?<a>[A-Z]{2})-\k<a>   →   RI-k<a>
  ```

  Not an unsupported feature but a silent wrong answer, which is the worst kind in a data
  generator: the value looks plausible, passes every format check, and reaches the file.
  Every other construct `advanced_regex` cannot do is refused by name, and a numbered `\1`
  already worked — the named form was the one thing that failed quietly. A name no group
  declares was swallowed the same way: `X\k<zzz>Y` printed `Xk<zzz>Y` where `regex` refuses.

  All five behaved identically, so nothing had drifted apart; they were wrong together, and
  are fixed together. `\k<name>` now repeats the named group and refuses a name whose group
  has not closed, exactly as in `regex`. The rule it fell through is deliberate and is left
  alone — `\q` is still `q` in both generators.

<!-- covers: a build condition naming a column declared below it -->

- **A condition on a `<gen>` naming a column declared BELOW it was answered differently by
  the two engines.** All five implementations agreed with each other, and the engines did
  not — from one seed, five rows:

  ```xml
  <sequence name="A"><gen type="text" value="x,y" if="B == p"/></sequence>
  <sequence name="B"><gen type="text" value="p,q"/></sequence>
  ```

  | mode     | rows                                                                |
  | :------- | :------------------------------------------------------------------ |
  | `memory` | `\|q` `\|p` `\|p` `\|q` `\|p` — `A` is empty on every row           |
  | `disk`   | `\|q` `y\|p` `y\|p` `\|q` `y\|p` — `A` resolves wherever `B` is `p` |

  Both answers were defensible, which is why neither could stay. The condition is resolved
  while `A` is being built: the in-memory engine has not built `B` yet and reads it as
  empty, so the branch never fires; the lazy registry builds `B` on demand, so it fires for
  real. `missing_when=` rides the same seam and diverged the same way.

  Such a config is now refused — `TDC308` — instead of producing one of two answers
  depending on the engine. It is the rule `<switch on=>` has always enforced, and the one
  `TDC240` enforces for `running` and `stat`. A condition read once the row is finished —
  `<data if=>`, `<line if=>`, `<assert that=>` — may still name any column, and a shared
  case says so, because a port that applied the order rule everywhere would refuse configs
  that work.

<!-- covers: advanced_regex nested duplicate group name -->

- **`advanced_regex` refused two groups under one name only when they were written side
  by side.** `(?<a>x)(?<a>y)` was an error and the nested `(?<a>(?<a>x))` was not, because
  the check read the map of names that a group joins when it CLOSES: the inner group
  closed first, the outer one then overwrote its entry, and which of the two
  `(?if{a=…})` read was settled by parse order rather than by the pattern.

  The name is now checked where it is **written**, so both spellings are refused with the
  same `TDC130` — and both are pinned in the shared fixtures, since one being refused
  while the other was accepted is exactly the kind of difference no single test noticed.
  Found while giving the plain `regex` generator the same construct, which was built with
  the corrected rule from the start.

### Changed

<!-- covers: stream refusal remedy -->

- **The stream refusal now names `mode="disk"` rather than the in-memory engine.** One
  sentence refuses seven shapes — a `uniq` column, a pool reference under `parent=`, a
  weighted `advanced_regex` choice, a percentage inside `<default>`, and the rest — and it
  ended "run without `mode="stream"` (the in-memory engine handles it)". True, and for one
  shape actively poor advice: a `uniq` on a compound sequence is handled by the exact
  on-disk engine with **bounded** memory, so sending the reader to the in-memory engine
  swaps a bounded run for one whose memory follows `count`. `mode="disk"` lets the router
  choose, which is right for every shape the sentence refuses — checked one at a time, not
  assumed.

  The near-identical refusal in the exact-uniq repair is deliberately untouched: there the
  on-disk engine has already given up, and the in-memory engine really is the only way
  through.

### Documentation

<!-- covers: writing-your-own stale promise -->

- **A shipped feature was still listed as "not yet".** `Writing your own packs` closed with
  "**Address auto-completion** in the editor, driven by the header descriptions — next up",
  which shipped some time ago — and the neighbouring page said so in as many words, so two
  pages of ours disagreed and the misleading one was the first a pack author reaches. It
  now states the truth, with the consequence that matters to somebody writing a header:
  the description is what a person completing that address will read beside it.

<!-- covers: quick api findable -->

- **The Quick API page is called Quick API, and it comes right after Installation.** The
  words "Quick API" appeared **nowhere** on the documentation site — not in a heading, not
  in the sidebar, not in the body of its own page — while three of the five package READMEs
  used exactly that name and sent the reader to the site for details. The page existed, at
  `core-concepts/quick-api`, titled "One value at a time", fifth in a section that is
  collapsed by default. Searching the site for the name it is known by returned nothing.

  It is now the second page of Getting Started, between installing the thing and writing a
  config — which is also where it belongs by argument, not only by findability. Half the
  people who arrive want one surname on one line of one test, and meeting a config file
  first tells them the tool is heavier than it is. The route through a config is one link
  at the foot of the page, where somebody who now wants values that agree with each other
  will go looking for it.

### Added

<!-- covers: number single value and list -->

- **`<gen type="number">` takes a single number and a list of numbers, not only a range.**
  `value="45"`, `value="10,20,35"` and any mix — `value="0,10..20,99"`, brackets optional
  throughout — alongside the `MIN..MAX` and `[a..b],[c..d]` it already took. Leading zeros
  set the width for a single value exactly as they do for a range, so `value="007"` is
  three characters wide.

  It was a generator of RANGES before, and that is a smaller thing than it sounds. There
  was no way to say "always 50" or "one of these numbers", so both had to be written as
  `<gen type="text" value="50"/>` — a list of strings that happen to look numeric. That is
  how arithmetic ended up on the text generator: `anomaly=` has to work where the numbers
  are, the numbers had nowhere else to live, and once a number is one item of a string list
  the only check left is "does this parse as a number", which is inspection rather than
  typing.

  The cost of that shows in one measurement. `value="hello,50,error,20"` with
  `anomaly="0.5"` passes the inspection, because the list does contain numbers — and then
  over 4,000 rows it delivers **1,026 spikes where 2,000 were asked for**, 25.7% against
  the declared 50%. The words can never be multiplied, so the effective rate is the
  declared rate times the share of the list that is numeric, and nothing says so. On the
  numeric generator the same 4,000 rows measure 10.2% and 50.1% for `0.1` and `0.5`,
  because every value is a number by construction and the promise has nothing to break on.

  Purely additive: both new forms were errors before, so no config that runs today changes
  by a byte — verified on the range forms. `text` keeps everything it has, deliberately;
  our own documentation shipped that example and people will have copied it. `TDC081` now
  names all four shapes instead of only the two it used to accept.

## [0.3.0] — 2026-09-01

### Added

<!-- covers: nine locale packs -->

- **Nine languages, and the locale catalogue reaches 95: Traditional Chinese, Sindhi,
  Bambara, Swati, Tetum, West Frisian, Uzbek in Cyrillic, Montenegrin and Breton.** Around
  220 lists each — names, addresses, companies, food, work, the coherent folders that keep a
  city inside its own region — with a date table beside them so months and weekdays come out
  in the language the names came out in.

  Traditional Chinese ships at the plain `zh` address rather than at `zh-tw`, and that is a
  decision rather than a shortcut: fallback takes exactly one step to the base language, so
  `zh-tw`, `zh-hk` and `zh-mo` all reach `zh` and none of them reaches another variant. One
  pack therefore closes three locales. Its content is Taiwanese where the three differ —
  陳 and 林 lead the surnames, 棒球 leads the sports, the courts are 地方法院 — and a
  Simplified character anywhere in it is a build failure.

  Two guards were written for this wave and both earned it. `check-locale-script.mjs` reads
  every pack against the script its language actually uses; it caught a Latin word sitting in
  a Chinese given-name list. The Sindhi half of it had to learn the language first: a draft
  that banned `ک` as "the Urdu letter" was wrong — Sindhi uses `ک` and `ڪ` contrastively,
  ڪير "who" against کير "milk" — and a ban on a letter is a ban on every word that contains
  it, so the guard was making the vocabulary worse, not cleaner.
  `check-pack-date-locale.mjs` requires every locale pack to reach a date table, which is what
  stops a language shipping with English months.

<!-- covers: pack date locales -->

- **A data pack's `DATE_LOCALE.json` is read — `local="ka"` renders Georgian months instead of
  silently falling back to English.** Seventy locales ship the file beside their name lists, and
  the engine never opened one: names came out Georgian, dates came out English, and the warning
  claimed the pack "ships no date translations" while the translations sat in the pack. All five
  implementations load the file now, the moment the packs are visible: months (including the
  in-a-date form every shipped file carries — `15 იანვარს`), weekdays, and the `L`/`LL` layouts,
  with `LLL`/`LLLL` taken from the file when it writes them and derived otherwise — `LL` plus
  the time, the weekday in front, because a derived long form in the right language beats the
  fully English date these locales rendered before. The twenty-four built-in locales always win,
  so their bytes do not move; the packs only fill the gap. `local=` on the `<gen>` reaches the
  pack words exactly as the env's does, `TDC153` accepts what the packs actually know, and
  `TDC272` warns only for a locale that truly carries no date words — Bambara, not Afrikaans.

<!-- covers: every country on earth -->

- **The last twenty-five, and the country list is complete: every one of the world's 195
  sovereign states now ships a pack.** Andorra, Antigua and Barbuda, Bahamas, Barbados, Belize,
  Brunei, Dominica, Fiji, Grenada, Guyana, Kiribati, Marshall Islands, Micronesia, Nauru, Palau,
  Saint Kitts and Nevis, Saint Lucia, Saint Vincent and the Grenadines, Samoa, Seychelles,
  Solomon Islands, Suriname, Tonga, Tuvalu, Vanuatu — 198 packs including Macau, Puerto Rico,
  Taiwan and the delegating `europe`. The two guards written after the last wave's defects paid
  for themselves immediately: twenty-five packs, both structural checks green on the first run.
  Every one of the 225 addresses renders in all five implementations to one checksum, and
  `tuvalu.zip` — a country of 11,000 people on 26 square kilometres — was unpacked into an empty
  store and rendered from nothing else.

  Small countries are where the facts are. Nauru's national sport is Australian rules football
  and it had no commercial bank at all between 2006 and 2015. Kiribati moved the international
  date line east in 1995 so the whole country would share one day. Samoa skipped 30 December
  2011 entirely, crossing the line the other way. Andorra's two heads of state are the President
  of France and a Spanish bishop, an arrangement running since 1278. Brunei's football club
  plays in Singapore's league. Suriname is the only Dutch-speaking state in the Americas, and
  drives on the left because the British held it briefly. Tuvalu's largest revenue source for
  years was leasing the `.tv` domain. Dominica is not the Dominican Republic, and the pack says
  so in its first line, because address data conflates them constantly.

<!-- covers: two country-pack guards -->

- **Two guards, written because a sample check missed two real defects.** The twelve packs of
  the last wave were verified by rendering a few addresses each, they all rendered, and both of
  these were sitting there anyway. Twelve packs had no `vehicle/plate.txt` — one of the seven
  files 145 of the 153 older packs all ship — because the file was simply forgotten twelve times
  and no address that was tested touched it. And `malawi/phone.txt` listed seventeen operator
  prefixes summing to 98, which the engine refuses at render time with a message naming the sum
  and not the file: the pack built, bundled, shipped and installed cleanly, and would have failed
  for whoever used that address first. Rendering EVERY address of all twenty-one new packs in one
  config found it in a second. Both are fixed, and both now have a check that fails:
  `check-country-core.mjs` holds the core seven with named exceptions and a reason each
  (city-states have no city list; `europe` is a delegating generator), and
  `check-pack-percents.mjs` sums every complete share list. The second guard was wrong on its
  first draft — it flagged two correct Malayalam packs, because a `<mix>` may name fewer shares
  than it has cases and the last takes the remainder. The rule was checked against the engine
  both ways round before the guard was allowed to encode it. Both run in `npm run
packs:generated`.

<!-- covers: twelve small country packs -->

- **Twelve more: Central African Republic, Liberia, Eritrea, Gambia, Jamaica, Botswana, Namibia,
  Lesotho, Eswatini, Mauritius, Trinidad and Tobago, Montenegro.** 170 of the world's 195
  sovereign states now ship, and the twenty-five still missing hold 6.5 million people between
  them — **99.92% of the world's population is covered**. The small countries turned out to be
  where the interesting facts live. Liberia and Lesotho run two currencies at once, the second
  being someone else's: US dollars in Monrovia, South African rand in Maseru, both legal tender
  beside the national note. Montenegro uses the euro without being in the eurozone, unilaterally
  since 2002, with no ECB seat and no seigniorage. The Gambia's capital is not its largest city
  and is outnumbered ten to one by Serrekunda next door. Eritrea has no university at all — the
  University of Asmara was closed in 2006 and dispersed into colleges — and one state mobile
  operator. Mauritius and Trinidad ship the most religiously plural holiday calendars in the
  corpus, Hindu, Muslim, Christian and Chinese festivals side by side as national holidays,
  because both populations were assembled by indenture. Eswatini was Swaziland until 2018, and
  every dataset spanning that year holds both names for one country. Registry, bundle manifest
  with map geography for all 173 country packs, README counts and docs catalogue updated;
  `montenegro.zip` was unpacked into an empty store and rendered from nothing else. Identical
  bytes from all five implementations.

<!-- covers: five more country packs -->

- **Five more, same rule: North Korea, Burundi, South Sudan, Papua New Guinea, Sierra Leone.**
  Another 69 million people, taking country coverage past **99.5% of the world's population**
  at 161 packs. Each one carries a fact its data cannot be read without. South Sudan's state
  map was rewritten twice — ten states became twenty-eight in 2015, thirty-two in 2017, then
  back to ten in 2020 — so any dataset from those years names states that no longer exist and
  no clean mapping brings them back. Burundi's capital moved from Bujumbura to Gitega in 2019,
  and its eighteen provinces become five in 2025. Papua New Guinea has roughly 840 living
  languages in ten million people, an eighth of the world's total, which is why that pack ships
  a `language` list and why modelling a PNG person's language as one value compresses something
  enormous. Sierra Leone redenominated the leone in 2022 by dropping three zeros, so a price
  series across that year holds amounts a thousand times apart with nothing in the data to say
  which unit is meant. The North Korea pack says plainly in its own descriptions that it records
  what is externally documented rather than a gazetteer, because for that country the honest
  position is the only defensible one. Registry, bundle manifest with map geography, README
  counts and the docs catalogue all updated; `papua_new_guinea.zip` was unpacked into an empty
  store and rendered from nothing else. Identical bytes from all five implementations.

<!-- covers: four country packs -->

- **Four country packs written: Ethiopia, Afghanistan, Malawi, Zambia.** Chosen by population
  rather than by alphabet — between them they hold 210 million of the 319 million people the
  country corpus was missing, so country coverage goes from 96.1% to **98.7% of the world's
  population** while the pack count moves only from 152 to 156. Each carries what a country
  pack is for: its own subdivisions (Ethiopia's regions are the post-2020 set, so SNNPR is gone
  and Sidama is there; Afghanistan's 34 provinces; Malawi's 28 districts; Zambia's 10), cities,
  universities, banks, public holidays, football clubs, operator-accurate phone numbers, licence
  plates, and the identity and tax numbers a record needs — Ethiopia's 12-digit Fayda and
  10-digit TIN, Afghanistan's volume-page-record tazkira, Malawi's 8-character national ID,
  Zambia's `123456/78/1` NRC with the district code in the middle. Registered in
  `CANONICAL_COUNTRIES`, in `bundles.json` with map geography so the picker can place them, and
  verified the way shipping has to be verified: the bundles were built, `ethiopia.zip` was
  unpacked into an empty store, and a run reading nothing but that store rendered Ethiopian
  cities, banks and phone numbers. All five implementations produce identical bytes from all
  four packs.

<!-- covers: variant locale fallback -->

- **`local="en-gb"` renders British-shaped English instead of refusing — a regional variant now
  defers to its base language.** Thirty-six variant folders — `en-gb pt-br es-mx de-at fr-ca
ar-sa nl-be…` — were canonical locales in every sense the project uses the word: canonical
  codes, `_locale.json`, names the date layer knows. What they never had was data, so the most
  natural thing in the world to write was answered with "template path has no data for locale
  en-gb" and a note listing 82 other locales that never once mentioned `en`. A variant now
  answers for itself where it ships something and defers to its base language everywhere else,
  which is the rule RFC 4647 lookup and moment's own `en-gb` → `en` already follow. Two
  consequences worth stating: a variant pack only ever has to carry its DIFFERENCES — drop
  `en-gb/geo/city.txt` in and British cities win while every other address still comes from
  `en` — and dates take the same step, so `de-at` reads `März` where it used to read `March`.
  Exactly one step, never a chain and never as far as English: `zh-tw` reaches `zh`, which
  ships nothing, and still refuses, because handing Traditional readers Simplified data would
  be worse than the refusal. Twenty-seven of the thirty-six variants have a base with data and
  work from this release; nine (`zh-hk zh-mo zh-tw gom-deva gom-latn oc-lnc tl-ph tzm-latn
x-pseudo`) do not, and say so. No working config changes by a byte — only refused ones start
  answering.

<!-- covers: coherent children complete -->

- **A coherent child folder can no longer promise a value it has no file for.** `jv/geo` listed
  73 countries and shipped 44 children, so a Javanese run drawing `Suriah` died partway through
  with "resolved to unknown address" — not at check time, not on row one, but on whatever row
  happened to draw it. The 29 missing Javanese triples (capital, currency, ISO code) are
  written, and `ru/geo` gained the five countries — Бангладеш, Пакистан, Нигерия, Сингапур,
  Новая Зеландия — whose children no parent value could reach. All 58 locales carrying that
  folder now match exactly. `data/scripts/check-coherent-children.mjs` runs in `npm run
packs:generated` and walks all 607 coherent folders, so the next one is caught before it
  ships rather than by a user's half-finished file.

<!-- covers: medical diagnosis expansion -->

- **The medical lists grew until the demo's 8,000,000 rows exist — in every one of the 86
  languages.** The English pack's `medical/diagnosis.txt` went 78→180, `diagnosisMale.txt`
  20→30, `diagnosisFemale.txt` 26→36, all real, common, clinically plain conditions. The
  binding constraint was never the combination count (~200M) but the DRAW under Census
  weights: the most common male first name takes 3.15% of 4,000,000 male rows — 126,000
  copies, each needing a distinct (surname, diagnosis) partner — against 98,000 partners the
  old lists offered. At 210 male-visible diagnoses the demo renders 8,000,000 rows, each one
  verified distinct. Then the same 180/30/36 set was translated into the other 85 locales,
  line for line in the reference's order — from Swedish to Uyghur — so the capacity holds in
  whatever language the config asks for. `diagnosisByAncestry/` (12 ancestry groups) already
  shipped everywhere and is untouched.

<!-- covers: svg shape primitives -->

- **`<rect>`, `<circle>` and `<ellipse>` are read from an SVG — as the docs always promised.**
  They were not: a file holding only them was refused with "the SVG has no `<path>`… to read a
  curve from", and next to a `<path>` they were silently dropped — draw in Figma and shapes
  vanish without a word, which is the worse half. All three read now as the closed outlines
  they draw: a rounded `<rect>` follows its corner arcs (`rx`/`ry` per the SVG spec, a missing
  one copying the other, both clamped to half a side) and a `<circle>`/`<ellipse>` is two
  half-turns of the same endpoint-parametrized arc the path reader has always used, so all five
  implementations produce identical points.

  One rule tells the shapes apart, now stated in the docs. Reading a single LINE, the
  primitives count as furniture — a chart export's frame is a `<rect>` and its background
  another, and "the widest shape" must not hand the graph to the frame — so anything actually
  drawn outranks them, and a file holding ONLY primitives reads the widest of them. In a BAND
  every shape counts, because the drawing is the region. `<polygon>` was always read and is
  now in the docs beside the rest. Found by a reader checking the docs against the engine,
  which is the second time that method has paid.

<!-- covers: pack body seed, engine 3 whole-column packs -->

- **Engine 3 builds a share-declaring data pack itself instead of handing the run to the
  in-memory engine — and a determinism bug goes with it.** Twelve shipped full-name packs
  (`hu.person.male.fullName` and its kind) declare a share inside their own body. The streaming
  path refused them, so `--engine 3` quietly became engine 1 for any config that used one.

  The cause was one missing argument. The pack-generator call ran the body without a `seed`, so
  the body's own sequences keyed their draws off the empty string and took their tie-breaks from
  the shared sequential prng. Three things followed. The body could not be planned over a column
  at all, which is what the refusal was about. Two different packs, and the same pack in two
  columns, drew alike — the address and the column never entered the key. And **the values
  MOVED when an unrelated sequence was added to the config**: `x,y,z` at 50/30/20 under seed
  `s` came out `y y x x y y …` alone and `x y x x x y …` behind a `<uniq>`, because the
  neighbour had advanced the shared stream. Same seed, same pack, same count.

  A pack body now gets a seed and a stream identity like every other sequence, and the
  streaming builder runs the body itself at the COLUMN's count — the share is apportioned over
  the column and each row mapped into it, exactly as a top-level `percent=` has always been. All
  three engines produce the same rows; `hu.person.male.fullName` gives six distinct names where
  a per-row plan would have given six copies of the largest share.

  The ROW is part of the body's seed when the body is built for one row, and that is not a
  detail: a pack that does NOT need the whole column is built per row, and handed a column-wide
  seed at count 1 the body's own exact-layout machinery plans one slot and gives it to one value.
  Without the row salt `usa.finance.aba_routing` came out as six numbers all starting `27`.

  **Byte change, once:** any config drawing from a pack whose body declares a share, or from one
  whose body computes (`usa.finance.aba_routing`), produces different values for the same seed.
  Two shared cases and one runtime fixture moved with it.

  **And the router had to be told.** Removing the streaming refusal was not enough: every
  implementation's router still sent a config naming such a pack to the in-memory engine, so the
  run landed on the engine that holds the whole table anyway and the new lazy path was never
  reached. Measured on a 5,000,000-row `hu.person.male.fullName` column: the in-memory engine
  wanted **2 GB** and died under a 512 MB cap, while the streaming path finished the same run
  **inside 512 MB**. The rule is gone from all five.

  Verified at size, with the heap capped rather than measured: 70,000,000 rows of an env-level
  `<uniq>` — a 1.0 GB file — inside a **1 GB** heap in 137 seconds, every one of the 70,000,000
  rows distinct. And the two together, `<uniq>` beside a weighted pack, 5,000,000 rows inside
  **512 MB**.

  One shape stays with the in-memory engine: a body carrying its own `<valid>`, where rejecting
  a row and redrawing it is a whole-column decision with no lazy form yet.

<!-- covers: engine 3 named refuses -->

- **`--engine 3` no longer runs engine 1 behind your back.** Naming an engine says WHICH engine
  to run, so quietly running another hides exactly what the author asked to be told — the rule
  the streaming engine has followed all along, written in its own source. Engine 3 was never
  wired to it, and the gap was not theoretical: on a `<uniq>` too tight for engine 3's bounded
  repair, `--engine 3` and `--engine 1` wrote **byte-identical files**, while the same config
  inside the cap wrote different ones. Anyone measuring engine 3 on a tight config was measuring
  engine 1. It happened three times in one day to the person who wrote the fallback.

  A named engine 3 now refuses, and the sentence says what to do: remove the engine choice and a
  uniq this tight goes to the in-memory engine — which is what was happening anyway.
  `mode="disk"` describes a COST rather than naming an engine, so a config that says that still
  falls back and still gets its rows. Both halves are pinned by shared cases.

  Narrow on purpose: only the repair cap refuses. A shape the lazy path cannot express at all —
  a weighted pack generator, say — means engine 3 never got to run the config, and covering that
  is what engine 3 IS. Writing the refusal too broadly failed tests in three implementations,
  which is how the line came to be drawn where it is.

  Fixed alongside: `IN_MEMORY_FALLBACK_MAX_ROWS` was **declared in all four ports and used in
  none**. Past 20,000,000 rows the reference refuses rather than falling back, because there the
  fallback is not a fallback — it is half an hour of materialising, out of memory, nothing
  written. The four now do the same.

  The three API docs that promised "refuses rather than falling back" were telling the truth
  about `--engine 2` and not about `--engine 3`; all five now state the rule and the exception.

<!-- covers: TDC170 empty pack -->

- **A data pack that lists nothing is refused by name instead of crashing four of the five
  implementations.** A pack file with a header and no lines under it parses perfectly well and
  yields an empty list. Nothing downstream expects one: the generator picks
  `values[floor(random × length)]`. The reference had always said
  `data-pack address "pl.empty.list" (…/list.txt) has no values`; Python raised `IndexError`,
  Rust panicked on a subtract overflow, Java and C# went out of bounds — and none of the four
  named the file, so the author was left with a stack trace and a folder to search by hand.

  All four now say the reference's sentence, word for word, and `exists()` in each of them
  knows the difference between "no such address" and "that address found a file that lists
  nothing" — reporting the second as a misspelling would send the reader hunting for a typo
  while the real file sits next to them.

  The same mistake made a different way is fixed with it: a `generator:` pack whose body is
  missing. All four used to answer `pack generator body has no <gen> tag:` — true, and useless.
  No code, no address, no file, so the author had a folder to search by hand. They now say what
  the reference says: `generator "pl.gen.thing" (…/thing.tdc) has an empty body`.

  Found because `TDC170` was the last diagnostic `audit:fixtures` still excused as "needs a
  malformed data-pack file on disk". A `cli.json` case carries its own files and always could.
  The exemption was not documenting a limitation, it was hiding a four-way crash — which is
  what the note above that list already said every exemption eventually does. The list is
  empty now.

<!-- covers: uniq repair cap early stop -->

- **A `<uniq>` too tight for the bounded repair gives up sooner, and stops guessing at a
  number it no longer knows.** The scan that confirms which rows really repeat used to walk
  every candidate group before anyone looked at the repair cap — on a config that misses the
  cap by two orders of magnitude (1,618,803 rows needing repair against a cap of 20,000) that
  was 1,298,015 groups and **6.79 seconds** spent learning something already settled after the
  first twenty thousand. It now stops there: **0.078 seconds**.

  What it gives up is the exact figure, so the refusal says `more than 20000 rows couldn't be
placed` rather than naming a total it stopped counting. A number quietly reading 20,001 where
  the truth is 1,618,803 is worse than no number — it invites someone to widen a column by a
  little. Below a million rows there is no fingerprint scan and the count stays exact, so the
  sentence people usually see is unchanged.

<!-- covers: uniq deal stock heap -->

- **A large `<uniq>` run is more than twice as fast, and every byte of its output is where it
  was.** The deal that assembles the rows wants, for each group, "the values with the most
  stock left, ties to the one that appeared first". It got that by walking the WHOLE value
  pool and sorting it — once per group. At 30,000 values and 30,000 groups that is a sort of
  thirty thousand entries, thirty thousand times.

  Measured on a 6,000,000-row `<uniq>` whose repair pool held 179,133 rows over 30,000 values:
  **44 of the run's 85 seconds**, growing with the product of the two. The partner scan
  everyone suspected — including three earlier passes over this code — cost 2 seconds, and the
  disk ledger 6.

  It now draws from a lazy binary heap: same comparator, same ties, same values to the same
  rows. The deal went from 46 seconds to 2.4 and the whole run from 88 to 40 in the reference;
  in Python the deal alone went from 7.01 s to 0.13 s on 20,000 rows over 4,000 values, a
  factor of 54.

  Byte-identity is the point, not a bonus: which value a row draws IS the dataset, so a faster
  deal that deals differently would be a different product for every user holding a seed. All
  five implementations carry the change, and all five agree with the shared fixtures.

<!-- covers: rust cargo fmt gate -->

- **Rust is formatted by `cargo fmt`, and CI now says so.** It was the only one of the five
  implementations whose formatter nothing ever ran, and 55 places had drifted from it — all
  mechanical. Reformatted once and wired into the five-ways runner beside the hook that runs
  Python's ruff, for the reason already written above that hook: a gate nobody runs is not a
  gate.

<!-- covers: progress uniq-repair -->

- **`--progress` gained a fourth phase, `uniq-repair`, and it turned out to be the biggest
  one — which is how the entry below came to be written.** Measured on a 6,000,000-row
  `<uniq>` over 900,000,000 possible pairs: hashing every tuple took 13 s, sorting the piles
  3 s, writing the rows 18 s — and 50 to 62 s sat between the last `uniq-sort` and the first
  `render`, reporting nothing at all. More than the other three phases together, and
  indistinguishable from a hang. (It is 7 s now. The phase stays: the repair's size follows
  the collisions rather than `count`, so a tight enough config can still spend real time
  there, and a watcher should be told which part it is spending.)

  That stretch is the repair: verifying the candidate groups the fingerprints turned up, then
  rearranging the rows that really do repeat. It now reports, in all five implementations,
  from BEFORE the first deal — the deal alone is seconds on a large pool, and a watcher that
  only heard from the sweep loop would sit on a stale `uniq-sort` throughout it.

  Watching it also says where the time is NOT. Verifying the candidate groups — the part that
  looked expensive — took a tenth of a second for 19,851 groups. Practically all of it is the
  rearrangement that follows, and almost all of THAT is its first pass over a pool of 179,133
  rows.

  One trap worth writing down, because it caught this measurement twice: a config dense enough
  to blow the repair cap throws and falls back to the in-memory engine, and every second the
  repair spent is then thrown away with it. Timing that run measures the fallback. The numbers
  above are from a run that stays inside the cap.

- **A phase's numbers now only ever RISE, and a phase ends at its own total.** Two defects
  that only showed up once the repair had a phase to report under.

  The repair is several steps with different units — candidate groups to check, pool rows to
  prepare, then a deal repeated per sweep. Each reported its own count against its own total,
  so the counter restarted at zero every time a step ended: a bar drawn from `uniq-repair`
  jumped backwards two or three times per run, which reads as a bug rather than as progress.
  The steps are now added up on one growing scale — each declares its size, the phase's total
  grows to hold it — so the total is what the repair has taken on so far rather than a figure
  known in advance.

  And `render` stopped one report short of its own total in Python, Java, C# and Rust, because
  the loop reports every half-percent and the last partial slice never triggered one. A bar
  built on it sat at 99.5% for however long the tail took, indistinguishable from a stall. All
  four now close the phase.

  The guarantee is a promise to whoever draws a bar, so all five implementations test it:
  within a phase neither the count nor the scale goes backwards, and the phase closes full.

<!-- covers: uniq compound -->

- **A compound `uniq="true"` gets the fingerprint carrier it was supposed to have.** Every
  other shape of uniq moved to 13-byte fingerprints and a disk ledger; this one quietly did
  not, because the builder called the arranger with **no options at all** — no fingerprint
  buckets, so the tuples still went through the older text external sort, and no progress
  callback, so a long run of it reported nothing and looked hung. The four ports passed both
  through, which made this the reference lagging its own ports rather than leading them.

  Measured on 1,200,000 rows: 19 s → 15 s, all four phases now reported, byte-identical to
  Java before and after. Nothing about the data changed — the fingerprint path verifies every
  candidate against the true tuples, so it finds the same duplicates the text sort found.

<!-- covers: uniq jobs -->

- **An env-level `<uniq>` group splits across `--jobs` in all five.** It ran on one thread
  in Python, Java and C# — not because splitting was unsafe, but because those three asked
  "is this engine 2?" and every `uniq` routes to engine 3. The rule is now the reference's:
  anything but the in-memory engine splits, EXCEPT `uniq="true"` on a sequence, which
  rearranges the generators inside one compound column and cannot be reproduced by a worker
  resolving a row on its own.

  What makes it safe is that the arrangement is decided ONCE. Working out which rows a group
  moves where is a pass over every row to find the collisions and a second to learn which
  tuples are taken; a worker repeating it would be correct and slow, which is the failure
  that hides. The coordinator does it and hands the answer down — in memory where the workers
  are threads, as JSON where they are processes.

  Measured on 3,000,000 rows: Java 10.2 s → 6.9 s, C# 21.4 s → 17.5 s, Python 184 s → 109 s,
  every file byte-identical to the single-threaded one and to the reference. Rust is out of
  this by construction: it accepts `--jobs` and ignores it, so every run there is
  single-threaded already.

<!-- covers: gauss clamp lerp hash noise prev -->

- **`prev(Column, initial)` and `<env mode="sequential">` — a column that reads its
  own past.** Every other function answers from one row; this one reads `Column` from
  the row before, and gives `initial` on the first.

  ```xml
  <env count="3600" seed="p001" mode="sequential">
    <sequence name="RR">
      <gen type="formula" decimals="3"
           expr="clamp(prev(RR, 700) + (hash(_count, 3) - 0.5) * 180, 350, 1400)"/>
    </sequence>
  </env>
  ```

  It takes the column NAME, unevaluated — writing `RR` anywhere else in that expression
  gives THIS row's value, which is the one thing `prev` exists to look past — and it
  returns the same raw text a bare column reference gives, so the two cannot disagree
  about a comparison.

  The mode is the price. `mode="sequential"` promises that row N is computed after row
  N−1, which only the in-memory engine keeps: the streaming engine resolves ANY row in
  O(1) without touching the one before it, and that is its whole design. So the mode
  forces engine 1, the run is held in memory, and only a config that asked for it pays.

  Three refusals, all by name: `prev()` without the mode; `prev()` inside an `if=`,
  which is a per-row choice the engine may take in any order; and `mode="sequential"`
  beside `engine="2"` or `engine="3"`, which names BOTH attributes rather than telling
  a config to add the mode it already has.

  Not refused, and verified rather than assumed: `percent=`, `uniq` and `distinct` all
  work beside it. Columns register in declaration order, which is the order `prev()`
  already depends on.

  **`mode="sequential"` is not `order="sequential"`.** The `order=` attribute walks one
  generator's values in the order written; the `mode=` attribute is about the whole run.

- **The run as columns, in all five.** `toColumns()` / `to_columns()` /
  `ToColumns()` returns each column as the language's own array of doubles —
  `Float64Array`, `double[]`, `Vec<f64>`, `array('d')` — and as text otherwise.

  A column is numeric only when EVERY cell in it is a finite number. All-or-nothing
  on purpose: an array of doubles cannot hold "no value", and filling the gaps with
  NaN would put a number nobody generated where a `parent=` filter deliberately left
  nothing. A caller who wants another container — numpy, a Span — converts the one
  they get; nothing here stands in the way.

- **`noise(t, scale, salt)` — smooth drift.** A value drawn fresh every `scale`
  rows and eased between, which is what a wandering baseline actually is:

  ```xml
  <sequence name="Drift"><gen type="formula" expr="0.3 * (noise(_count, 300, 7) - 0.5)"/></sequence>
  ```

  Three modulated sine waves cannot do this. Measured over 4,096 samples, the
  sines put 74.6 per cent of their power into three frequency bins where this
  puts 51.5 — the improvement is real and it grows with the number of octaves,
  so one pair of scales is a floor rather than the whole benefit.

  At a lattice point the value is EXACTLY `hash` there, because the easing
  interpolates with `a * (1 - u) + b * u`; a cell boundary is therefore
  continuous to the last bit, not to within an ulp. The midpoint of a cell is
  the plain average of its ends. A `scale` of zero divides by zero and gives
  NaN, the same answer `sqrt(-1)` gives here.

- **`hash(n, salt)` in `expr=` — a repeatable value in [0, 1) from a pair of
  numbers.** The replacement for the shader trick a config writes when it wants a
  different random coefficient for every row N:

  ```xml
  <sequence name="Amp"><gen type="formula" expr="1.4 * (0.94 + 0.12 * hash(N, 12.9))"/></sequence>
  ```

  The trick it replaces — `sin(N * 12.9898) * 43758.5453`, minus its floor — is
  safe here, because TDC computes its own `sin` and five implementations agree on
  it. What it costs is two transcendental calls a row, an opaque listing, and a
  distribution that is an accident rather than a design.

  It is cyrb128 + sfc32, the PRNG the rest of TDC already runs on, keyed by the
  IEEE-754 BIT PATTERNS of the two arguments rather than their decimal spellings —
  because the shortest decimal form of a double is not the same string in every
  language, while those 64 bits are pinned by the standard. Different salts are
  independent streams over the same n.

  Measured before shipping: over 100 salts of 50,000 draws each, the chi-square
  median is 18.3 against a theoretical 18.3, four of the hundred exceed the 5 per
  cent critical value where five are expected, and two salts over the same n
  correlate at −0.004.

- **`gauss(x, c, w)`, `clamp(x, lo, hi)` and `lerp(a, b, t)` in `expr=`.** Three
  compositions of arithmetic that was already there, asked for by a project generating
  synthetic ECGs, where the same bell was written out nine times per config:

  ```xml
  <sequence name="R"><gen type="formula" expr="Amp * gauss(Phase, 320, Width)"/></sequence>
  ```

  `gauss` squares with a multiplication rather than `pow`, which is exact under IEEE-754
  where `pow` is not — so it is both cheaper and, measured over 300 random triples,
  bit-identical to the `exp(-pow(…, 2))` it replaces. A config that switches to it keeps
  its bytes.

  `clamp` is `min(max(x, lo), hi)`, so handing the bounds over backwards lets the CEILING
  win rather than raising: a host's own clamp throws there, and a generator that stops
  mid-run over a swapped pair is worse than one that answers.

  `lerp` is `a * (1 - t) + b * t`, not `a + (b - a) * t`. The two differ in floating
  point and only the first lands exactly on both endpoints — over 200,000 random pairs
  the naive spelling misses `b` at t=1 in 41 per cent of them. `t` outside [0, 1]
  extrapolates.

### Fixed

<!-- covers: TDC302 -->

- **A `<distinct>` or `<uniq>` group over `<pool>` references was accepted without a word and
  did nothing.** Two sequences drawing from the same pool, wrapped in a group that promises
  they differ: 2,000 rows came out byte for byte identical to the same config with no group at
  all, and 265 of them handed one row the same doctor twice. It was found while checking the
  examples in a guide — the case that guide opens with.

  Three things had to be true at once for the silence. A reference registers its `Ref.field`
  columns and no column of its own, because a member is a record rather than a value; the
  repair filtered its members by "is there a column with this name", so both references fell
  out and a group of zero members was skipped; and the compound check asks whether a sequence
  is STRUCTURALLY compound — more than one `<gen>`, or named ones — which a single unnamed
  reference is not.

  The repair now runs at PICK time instead of over finished columns, and that is what lets one
  implementation serve all three engines: a member pick is a pure, seekable function of the
  row, so the streaming engines replay a row's group without a column existing anywhere.
  Byte-identical on engines 1, 2 and 3. A collision is not retried blindly either — the
  candidate set is known, so the member is redrawn uniformly from the candidates that row has
  not already given away, which either succeeds or proves nothing was left. That is also why
  it composes with `filter=`: the candidates a filter leaves are the candidates the repair
  draws from, so both promises hold at once.

  **`TDC302`** refuses the three shapes such a group cannot mean, each of which was also
  silently doing nothing: a reference beside an ordinary sequence (a record and a string have
  no field to be compared on), references to two different pools (satisfied without changing
  anything, since a member of one is never a member of another), and more references than the
  pool has members (no arrangement exists).

<!-- covers: broken pack reported once, at the value that asked -->

- **A pack file that resolves but cannot be used is ONE error, at the `value="…"` that asked —
  in all five implementations, whichever way the file is broken.** Three faces of one mistake,
  four different answers before this. An empty list: the reference said it twice — TDC170 from
  the eager scan pointing at 1:1, the top of the config, plus a TDC071 "unknown template path"
  for an address plainly on disk — where the four ports, probing lazily, said one true sentence
  at the value. The reference now registers the address as _resolved but unusable_ and the
  validator says the sentence where the ports say it; a broken pack nobody references stays
  silent, as it always has in the four. A generator body that does not PARSE was worse: the
  reference alone named it properly; Java and C# answered `pack generator did not parse:` with
  no code, no address, no file; Python dumped a raw `SyntaxProblem(...)` repr; and Rust called
  it an **unknown path** — its streaming engine's entry points rediscovered the bundled packs
  and silently dropped the project's `--data-path`/config layers, so the user's own file "did
  not exist". The layers now ride into the stream engine, the grammar is checked where the
  file is loaded (once per address, cached), and all five say
  `error[TDC170]: generator "addr" (file): <the parser's own words>` at the value. The parser
  text is each grammar's own voice and deliberately unpinned; the code, address, file and
  caret are the contract, held by a new shared CLI fixture.

<!-- covers: named engine under --jobs -->

- **`--engine 3 --jobs N` kept the named-engine promise only at N=1.** Naming an engine is a
  promise about refusals: a `<uniq>` too tight for engine 3's bounded repair refuses under
  `--engine 3` instead of quietly running the in-memory engine — single-threaded, it did.
  The parallel coordinator renders the plan, the scan and every worker itself, and it rendered
  all of them with `mode="disk"`, dropping the FORCED selection on the floor. In the reference
  the repair refusal then took exact-disk's silent in-memory fallback in the coordinator and
  in each worker at once: `--engine 3 --jobs 2` wrote engine 1's bytes and exited 0, and at
  8,000,000 medical rows that silence was a 16 GB engine-1 run dying on the default 4 GB heap
  — reported as "engine 3 runs out of memory" when engine 3 never ran. Found by exactly that
  report. Java and C# lost only the wording (their parallel plan surfaced the streaming advice
  about a `mode="stream"` nobody wrote); Python and Rust were right all along. The forced
  engine now travels into every render the parallel run makes, the refusal fires in the
  coordinator before a single worker is spawned, and a shared CLI fixture pins the sentence in
  all five, `--jobs` or not. The auto-routed path (`mode="disk"`, no engine named) is
  byte-identical to before.

<!-- covers: coordinator in-memory fallback -->

- **Same config, same seed: three implementations produced data and two produced an error —
  the worst divergence class there is, and it lived in the parallel coordinators.** When
  `mode="disk"` auto-routes to engine 3 and the bounded repair cannot arrange the run, the
  in-memory engine is the documented answer (`disk` promises a cost, not an engine). The
  single-threaded paths of all five kept that promise, byte-identically — verified on the
  1,000,000-row medical demo before fixing anything. The parallel paths did not. Java's and
  C#'s coordinators had no fallback at all, so `tdcv2 medical.tdc -o out` above their
  auto-parallel threshold surfaced the raw streaming refusal while TypeScript, Python and Rust
  wrote 92,970,648 identical bytes from the same command. The reference had the opposite
  disease: its coordinator took the fallback in the planning render AND in every worker —
  twelve whole in-memory tables at once, ~6 GB where one costs two, and at 8,000,000 rows a
  certain out-of-memory death. Now every coordinator does the same one thing: the planning
  render asks for the repair refusal typed, catches it, and renders the run single-threaded
  through the very door `--jobs 1` uses. All five produce identical bytes with no flags at
  1,000,000 rows; the reference's peak memory dropped ~3× there; `--engine 3` still refuses by
  name; and a second shared CLI fixture pins the fallback's own proof — engine 1's capacity
  sentence, identical in five languages, from a `--jobs 2` run.

- **A `<uniq>` refusal reported ONE block's ceiling against the WHOLE run's count.** A
  `<switch>` in a group cuts the rows into blocks by its subject, and each block is arranged
  on its own; the refusal fired inside that loop, so on a two-subject group the number it
  carried was half the truth. Measured: a shape that renders 23 rows was refused at 24 saying
  "at most 11" — 11 being what one of its two blocks holds — and the medical demo config was
  refused at 8,000,000 saying "at most 3,914,577" when its actual reach is 7,905,584. A figure
  below what the config demonstrably produces sends the reader off to widen data that was
  never the problem. Every block is now measured before any is refused, and the figure is the
  sum over the blocks — within one row of the largest count that renders.

<!-- covers: uniq cost linear -->

- **A large `<uniq>` group costs linear time now, certified against the numbers that said
  otherwise.** The medical demo config — four members, two switch blocks, weighted name packs —
  measured 232 s at 4,000,000 rows and 1,207 s at 6,000,000 on the in-memory engine, a curve
  bending hard well below the data's ceiling. Re-measured after the exact layouts and the global
  deal: 43 s and 69 s, with 1M/2M/3M at 12/23/34 s — five points on a straight 11–12 s per
  million. No arranger code was touched to get this; the superlinear part was the swap-repair,
  which only runs when the builder leaves duplicate rows, and the builder only left duplicates
  because per-row draws handed it noisy multisets. Probed directly at 500,000 rows over
  zipf-weighted 1000×1000×98 columns: the builder now reaches 500,000 distinct on its own,
  repair work zero, in half a second. The repair stays, for the genuinely tight shapes — it
  just has nothing to do on the wide ones.

<!-- covers: uniq deal global walk -->

- **The last trace of the seed lottery is gone: an odd count near a group's ceiling collects
  on every seed.** The tie-break above cured the ties and left the non-ties. An odd count cuts
  the blocks 13/12, so every value's remainder favours the bigger block — .6 against .4, no tie
  for the room rule to break — and block 0 filled after four values again: the fifth landed
  `[1,4]`, the block of 12 reached 11 of its rows, and `count="25"` was refused saying "at most
  24" on most seeds. The deal now works in two global phases: floors first (the floors of one
  block can never exceed its size, because one block's exact shares sum to the size itself),
  then every leftover unit handed out from ONE list of claims sorted by remainder — a walk that
  distributes exactly each block's deficit, so no block can be starved by arrival order.
  Measured on the documented shape, 232 runs — every count 2–30 on eight seeds: every one
  renders its full complement of distinct, subject-coherent rows, and 31 is refused by all. The
  top edge is a clean line now, and the docs section explaining why it was ragged is gone,
  replaced by the sentence it always wanted to say: the seed decides which arrangement you get,
  never whether one exists.

<!-- covers: uniq deal tie-break -->

- **Whether a tight `<uniq>` collected used to depend on the seed. It no longer does.**
  Measured on one shape at `count="24"`: four seeds of eight collected and four refused —
  same config, same data, a coin flip. The deal that spreads a free column across a
  `<switch>`'s blocks gave every remainder tie to block 0, and equal blocks make every
  remainder a tie: earlier values dropped their odd copy into block 0 until it filled, and
  the last value landed `[1,4]` where a fair split is `[2,3]` — the difference between a
  group that collects and one refused. Ties now break by the most room left, which is
  self-balancing: each odd copy shrinks the room that attracted it, so the next tie goes the
  other way. Every seed now reaches that shape's true ceiling of 30 and every seed refuses 31. What remains, and is documented rather than hidden: a tight ODD count can still fall
  one row short on some seeds, because an odd run splits the blocks 13/12 and a fair share
  of 2.6 rows has to round somewhere.

<!-- covers: svg vertical edge step -->

- **A vertical edge in a pattern SVG became a wedge as long as the flat stretch before it.**
  The envelope measured one value per position, so a cliff poured its whole height into its
  one x, and the interpolation to the PREVIOUS vertex — for a long flat stretch, its far end —
  turned the cliff into a ramp. Measured on a car silhouette: the flat ground ahead of the car
  spread 0..23 from the very first row, where the drawing holds one exact value. The envelope
  now takes two limits per position, approaching from the left and leaving to the right; where
  they differ the curve carries two points at one x — a step. The flat stretch is exact to the
  last row before the edge, the band starts exactly at it, and a vertical segment belongs to
  neither limit because its span IS the jump between them.

<!-- covers: TDC E13, `+` on two decimal columns -->

- **Adding two fractional columns CONCATENATED them in Python, Java, C# and Rust.** `A=1.5`,
  `B=2.25`, `C = "A + B"` gave `3.7500` in TypeScript and **`1.52.25`** in the other four, with
  `decimals=` ignored along with the arithmetic. Referencing a plain `number` column was fine
  everywhere, so it showed only when a formula added other formulas — which is the shape every
  real signal has. The `signals-from-formulas` guide's ECG config sums seven addends into one
  millivolt column, and on four of five implementations that column printed the seven numbers
  glued end to end for all 2500 rows.

  All four had inherited a JavaScript escape hatch — "add if one side is ALREADY a number,
  otherwise join" — and a column value never IS a number: every column is text. So `+` fell
  through to joining. The reference had already been fixed and carried a comment recording the
  same symptom (`10.00 + 5.00` giving `"10.005.00"`); the fix was never carried across. `+` was
  also the only operator with the hole — `-`, `*`, `/` and `%` all convert first, and were
  always right, which is why nothing else exposed it.

  Now all five ask whether both sides READ as numbers, and add when they do. Joining is left to
  genuine text, the one case the escape hatch was meant for: `"a" + "b"` is still `ab`.

  **Byte change:** any config where a formula adds columns holding fractional numbers now
  produces their sum in Python, Java, C# and Rust, where it produced their digits run together.
  TypeScript is unchanged.

- **One shared percent-mask checker, three questions.** A `<mix>` mask is checked against its
  `<case>` children, a `text` mask against its value list, and everything else is about the
  numbers written in the mask — and the ports had one sentence for all three, so two of the three
  answered a question nobody asked. Told apart by the code now, as the reference tells them apart
  by the site.

- `TDC294` said "needs `expr=…`" where the reference says what is missing — "does not say what to
  compute". Java's `TDC130` printed `70.0` for a pattern that asks for `70`, the same
  double-formatting slip as `TDC123`. Rust listed the types an attribute belongs to in table
  order and offered `data` as something a fixture takes — it passes there, because it has a
  complaint of its own, but it is not a child a fixture accepts.

- **Two more notes served two mistakes each.** A `<mix>` percent mask is checked against its
  `<case>` children and a number's against its value list, and both got "filled positions split
  the remaining percent" — an answer to the second question only, so a reader with too many mix
  percentages was told about positions that are not there. And `TDC098` gave the whole
  sixteen-name alphabet list to someone who had written BOTH `value=` and `alphabet=` and simply
  needs to drop one.

- **`percent=` on a `<switch>` was reported as a spelling mistake.** The table of attributes
  written on the wrong tag was consulted for a `<gen>` and not for anything else, so the reader
  got "Attributes of `<switch>`: comment, name, on" and had to work out for themselves that
  shares belong to a `<mix>`. Rust's `TDC013` also carried only half its note — where the tag
  SHOULD go, without what this parent WILL take.

- **A pack folder was searched for `src=` files in Rust and C#.** It is a pack SOURCE, and it
  was registered as a data root as well — so a `src="x.txt"` the config's own folder does not
  hold went looking inside `data/packs`, and a mistyped path could quietly find a pack file.
  Packs are addressed by `template value=`; `src=` is a file path, and the two are separate now,
  as they are in the reference. A file named by `--data-path` is still found in all five.

- **Two refusals named a path the config never mentions.** Python and Rust RESOLVED the config's
  own folder, which follows symlinks: a file written as `/tmp/x.csv` was reported as
  `/private/tmp/x.csv`. Both make the path absolute and stop there now.

- **A `<data>` written straight into a fixture was reported as an unknown child.** The tag is
  known; the PLACEMENT is what is wrong, and the renderer only walks `<line>` children, so the
  text was dropped. The reference says so — "`<data>` directly inside `<before>` renders nothing"
  — and shows the wrapping. All four ports now do, and an invented tag in a fixture is still
  refused as an unknown child.

- **One note served two different mistakes in `TDC100`.** The reference checks the NESTING before
  it parses, so a condition nested past the ceiling and a condition that will not parse get
  different advice. In the ports both arrive as one parser error and shared one hint, so a reader
  with a malformed `if=` was told their parentheses look generated. Told apart now by what the
  parser said.

- Twelve more sentences, and one more list whose order was the answer.

- **The last five "did you mean" lines.** `TDC215` on a bare word, `TDC216` on a value a
  sequence never produces, `TDC101` on an operator the little language does not have, `TDC262`
  on a statistic that is not one, and `TDC015` on a misspelled `<gen>` attribute all knew the
  near name and did not say it. The candidate list has to be in a settled ORDER to do it: `seed`
  is two edits from both `sd` and `read`, and an unordered set handed back whichever the hash
  put first, so Java answered `sd` where every other implementation answers `read`.

  `TDC015` deliberately says nothing when the attribute has a sentence of its own: `count=` is
  not a misspelling of anything, and offering `case` beside an explanation of where `count=`
  belongs is two answers to one question.

- **A pack's parameters were listed in the wrong order, at the source.** `parameter_names`
  returned a SET in Python, Rust and C#, so a pack declaring `user` then `domain` was reported
  as "domain, user" — a reader matching the note against the pack body read down a different
  list than the one in front of them. All three keep declaration order now, and the three
  `<switch>` refusals say what to write rather than what the attribute means.

- **Fifteen more diagnostics say what the reference says**, and two of them were lists whose
  ORDER is the answer: the generator types printed sorted, so the six a reader is shown opened
  with `advanced_regex` where the reference opens with `text` — the common types first is the
  point of the list. `TDC072` had the same shape for a pack's parameters. The rest are sentences
  that told less: `TDC036` left out what to write for a percentage distribution, `TDC031` and
  `TDC033` did not name the builtins, `TDC035` said "move it above" without saying that forward
  references and cycles are unsupported, `TDC132` did not say where to declare the construct,
  `TDC030`, `TDC032`, `TDC040`, `TDC041`, `TDC082`, `TDC083`, `TDC096`, `TDC003`.

- **`TDC194` offered column types the engine refuses.** The ports listed `uint8`, `uint16`,
  `uint32`, `uint64`, `float`, `float16` and `enum` among the types a `<data type=…>` takes;
  every implementation refuses all seven. The reference's list is the true one and all four now
  print it.

- **`TDC217` said "the `en` pack ships it" whatever the pack.** True and narrow: a path may live
  in eighty-six locales, and naming one told a reader to write `local="en"` when the locale they
  wanted was there all along. All four now name the locales that DO have it, the way the
  reference does — measured on `person.lastName` under `local="zh"`: "It exists in: af, ar, az,
  be, bg, bn, … (82 more)".

- **Java printed `120.0` where the config wrote `120`.** `TDC123` and `TDC089` built their
  message with Java's own `double` printing, so the refusal about a number named a number the
  reader had not typed. Both go through the shared number-to-text now, which is what every other
  value in the language already uses.

- Seven more sentences: `TDC198`, `TDC130`, `TDC097`, `TDC191`, `TDC071`, `TDC121` and `TDC084`.

- **Ten more diagnostics say what the reference says.** Each was a sentence that told the reader
  less: `TDC098` named one alphabet where the reference names eight and shows both spellings,
  `TDC070` offered one template path where the reference offers three, `TDC153` explained WHY a
  date locale has to be translated instead of naming the ones that are, `TDC204` gave half the
  rule for `repeat=` on a counter, `TDC211` named `percent=` without saying what `weight=` reads,
  `TDC014` left out what a self-closing `<env/>` actually discards. Rust's alphabet list also
  came out of a sorted map, so the eight a reader is shown opened with `arabic.letters` where
  every other implementation opens with `latin.lower` — the order is the answer on a list that
  gets cut, so it is written down now rather than inherited from the container.

- **Two more refusals printed their own source instead of their advice.** Python's `TDC280` —
  the one diagnostic about writing a date range two ways — gave the note
  `+ repr(HINT_SPELL) +`: a triple-quoted string that was meant to be a concatenation, so the
  characters reached the user verbatim and the complaint carried no advice at all. And Rust's
  `TDC021` doubled its braces as if a plain string were a format one, advising
  `inject="${{{{%}}}}"` and `inject="%{{%}}%"` — two patterns that would not do what the sentence
  says. Both now read as they were meant to.

- `TDC212` told the reader to "name the value column too" where the reference names both
  attributes: `column="name" weight="count"`.

- **Rust's list of expression functions was eight names short of what Rust runs.** The refusal
  for an unknown function names the ones that exist, and `at`, `count`, `join`, `mean`, `median`,
  `split`, `stddev` and `sum` were implemented and left off it — so the message offered a smaller
  language than the one running, and a reader looking for `count` in the list concluded it does
  not exist. Java and C# had all sixty-one and printed them in map order, where the reference
  prints them sorted; a reader scans an alphabetical list and reads sixty-one of anything else.

- **`<switch on="P.gone">` said the subject was unknown when `P` is declared right above it.**
  Same shape as the dotted-reference fix: a dot with a KNOWN root is a field mistake, and the
  reference says which field and lists the ones that exist. All four ports now do.

- Five more sentences brought to the reference's: `TDC005` (the version refusal named the
  library, not TDC, and told the reader to lower the version attribute rather than update),
  `TDC050`, `TDC131` twice (a `<data>` in a fixture body, a `<gen>` in a `<line>` — the
  reference's version links to the page that explains it), and `TDC257`, whose near name was
  glued to the front of the note instead of standing on its own line.

- **The four ports never said "did you mean".** The reference prints the near name on its own
  `help:` line above the note — the one part of a diagnostic a reader can act on without reading
  anything else — and the ports had no field for it. Some left it out; some folded it into the
  front of the hint, where it read as part of the explanation. All four now carry a `suggestion`,
  render it as `help:`, and compute the near name the way the reference does: a case-only
  difference always wins, and a distance past three — or past about half the typo's length — is
  a different word rather than a slip, where saying "did you mean" is worse than saying nothing.

- **A formula's refusal called the formula "a parameter".** `TDC240` on an `expr=` said "a
  parameter reads a column that already exists" in all four ports, because one routine serves
  both `expr=` and the distribution parameters. The note is the half a reader acts on, so it has
  to be about the thing in front of them: a formula now reads "a formula is computed from columns
  that already exist", as the reference has it.

- **`TDC193` gave one answer to three different mistakes.** `${{P.gone}}` where `P` is a compound
  said "is not a declared sequence" — sending the reader to `<env>` to declare a `P` that is
  declared right there. The reference separates them: a known root with fields gets "is not a
  field of P" and the list of the fields it does have; a known root with none gets "P has no
  fields" and the reason (only a compound or composed `<sequence>` has any); an unknown root
  keeps the original. All four now do. The field list is in DECLARATION order, which cost Python,
  Rust and C# a companion list — their name stores are sets, and a set has no order to lend a
  message.

- **A refusal printed its own template instead of its sentence.** `A[0] == 1` in an `if=` gave
  `computed member access is not supported in {article} {label}` in Rust and C# — the two braces
  reaching the user as literal text because the message was written as a plain string where the
  reference builds it from the site. It now says "in an if expression", like the other three.

- **The four ports' diagnostics said the same things in different words, and some said less.**
  The shared contract pins the CODE and the position, so 383 cases could match while the sentence
  a reader actually acts on drifted. Measured against the reference across those cases: 12–18
  differing MESSAGES and 101–113 differing notes per port. Three groups closed here, and each was
  information rather than phrasing:
  - `TDC015` had one generic sentence for every unknown attribute. The reference keeps a table of
    the ones that are not typos at all — `count=` on a `<gen>` is `<env count=>` or `repeat=`,
    `flag=` belongs to a `<mix>`, `parent=` to the `<sequence>`, `phase=` is spelled `peak_at=`,
    `percent=` on a `<switch>` splits nothing. All four now carry it, so the message says where
    the attribute belongs instead of telling the reader to check a spelling that was never wrong.
  - `TDC010`/`TDC013` printed allowed-child lists three different ways ("Allowed children: …",
    "Allowed inside <X>: …") and none of the ports truncated a long one — a fifteen-name `<env>`
    list buried the name being looked for. One wording, and the reference's six-then-"(N more)"
    cut, in all four. The reference's `<pool>` list gained `data`, which every implementation
    accepts and none of them named.
  - `TDC061` said "paths are relative to the config file's own folder", which is advice; the
    reference names the paths it actually TRIED, which is an answer. A reader whose `--data-path`
    was not picked up cannot tell those apart. All four now list the candidates in search order.

- **Nine diagnostics said what was wrong and nothing about what to do, in all four ports.** The
  reference explains a parse failure with the sentence that matters — "the document did not
  parse, so the structural and semantic checks were skipped; fix this first, anything they
  reported would be describing the torn tree" — and the ports printed the bare complaint. A
  reader with one unclosed tag saw a single error and took it for the whole story; the validator
  had never run. `TDC180` was the same shape: "unknown compute tag" with no list of the tags a
  `<compute>` does take, on the one diagnostic whose whole job is to point at it. Measured across
  the 383 shared cases: 9 note-less diagnostics in each of Python, Rust, Java and C#, now 0.

- **`TDC196` was written, documented twice, and never the code anyone saw.** `repeat=` or
  `separator=` on a `<mix>` produced two refusals: the generic `TDC015: <mix> has no "repeat"
attribute` FIRST, and `TDC196` — the one written for the case — second. Only the first is read,
  and the first says "typo": it sends the reader hunting for the correct spelling of an attribute
  a `<mix>` is never going to have, when what they need is the sentence `TDC196` carries — a mix
  picks one BRANCH, so there is no list for `repeat=` to make. The generic pass now stays quiet
  about an attribute that has a check of its own. One diagnostic, the useful one, in all five.

- **A `<mix percent>` inside a pack generator: five implementations, three answers.** It is a
  documented shape — `data-packs/writing-your-own` documents it under "Exact percentages inside a
  generator" — and two shipped packs use it. **Python, Java and C# emitted the pack's own
  interpolation placeholder as data**: `${{p}}` on every row, exit 0, `check` valid. Their pack
  parsers collected only `<sequence>` children, and a standalone `<mix name="…">` is a SEQUENCE
  declared beside the others, exactly as it is in a config; skipped, it left the `${{p}}` in the
  output template with nothing to resolve against. And **Rust disagreed with the reference**
  wherever a `<gen type="template">` sat inside a `<case>`.

  Rust's cause was its own: a pack body is built by a nested engine with its own seed —
  `{run seed}|{column}` — but the columns it produces are handed back to the outer engine to
  evaluate, because a nested engine cannot be kept alive beside its parent there. So everything
  the body decided at BUILD time was keyed correctly and everything it left until VALUE time was
  keyed by the outer seed, which is no seed of the body's at all. Measured: the values did not
  change when the column was renamed, and were the same six a plain config gives. The seed now
  travels with the columns. The memory engine had the second half of it — a pack-body `<mix>`
  built with no stream, and under a key missing the `#switch` suffix the streaming engine spells.

  Fixing the parsers then exposed a crash the placeholder had been hiding: with a `<mix>` finally
  reaching them, Python, Java and C# took `--engine 1` down with a raw stack trace
  (`AssertionError`, `NullPointerException`, `NullReferenceException`) because their pack-body
  materialisers had no branch for one. All three have it now.

  Seven pack shapes across five implementations and three engines: all five agree everywhere.

- **An interpolated template address threw away the pack's weights, in all five.**
  `value="person.${{Sex}}.firstName"` — TDC's parent→child-by-name, the whole point of the
  coherent-data guide — drew UNIFORMLY in TypeScript and handed every row the SAME value in
  Python, Rust, Java and C#. Six rows of the guide's own shape came out `Mary James James Mary
James Mary`: `Mary` and `James` are the heaviest lines of the two weighted files. 389 shipped
  pack files declare `weighted: true`, so any of them behind an interpolated address hit this.
  Nothing warned; `check` said valid; every run exited 0.

  The same file read by a FIXED address was exact to the row — 400 rows of a 100/50/25/10 pack
  gave 216/108/54/22 — which is what made the fault hard to see: the page's own showroom example
  (`common.vehicle.model.${{Brand}}`) reads UNWEIGHTED model lists, so all five agreed on it.

  Two different causes, one symptom. The four ports sent the resolved address through the generic
  build at a count of ONE, where the exact-quota layout planned a single slot and gave it to the
  largest share — the failure the router's own comment describes, still live on this path. The
  reference took a different route and simply dropped the shares.

  An address that is not known until the row is has no column to lay a quota over, but the
  shares are still the shares: all five now draw per row WITH them. Measured on the same 400
  rows: 217/102/60/21 against the quota's 216/108/54/22, identical in all five.

  **Byte change:** any config whose interpolated template address lands on a weighted pack.
  An unweighted one is unaffected.

- **The formula page's own headline example was refused by all four ports.**
  `expr="BMI > 25 ? over : normal"` ran in TypeScript and was refused with `TDC240: "normal" in
expr= is not a sequence declared above this one` in Python, Rust, Java and C# — on the English,
  Russian and Spanish copies of the page, and on any config that labels a row.

  A formula is arithmetic whose answer is printed, so a name in one is normally a column and a
  name that is not a column is a typo. Two places are the exception, and they are the same two
  `if=` has: the right-hand side of a COMPARISON may be a bare word (`Gender == Male`), and so
  may both branches of a TERNARY — which is how a formula writes a LABEL instead of a number, and
  how a training set gets its target column. The four ports collected every identifier in the
  tree, so the labels read as undeclared columns.

  Two more holes came out of the same walk in Python, in the other direction: it descended by
  guessed FIELD NAMES, and this parser's nodes are not the reference's — a unary holds `operand`
  and not `argument`, a dotted reference is a leaf with no child node at all. `-Typo` and
  `Person.Age * 2` therefore walked through a green `check` and died at run time with "the
  expression has no number as its answer", which names neither the column nor the typo. All five
  now match on node TYPE, which cannot drift out of step with the parser the way a list of
  attribute names did.

- **`local=` on a `<gen>` was ignored by Python, Java and C#, and the column came out a
  CONSTANT.** `<gen type="template" value="person.lastName" local="de"/>` gave
  Voigt/Riedel/Winkelmann in TypeScript and Rust, and `Smith Smith Smith` in the other three.
  Not merely the wrong language: `Smith` is the heaviest line of the weighted ENGLISH file, so
  a config that asked for German surnames got one English surname repeated down the column,
  exit 0, and `check` calling it valid.

  Those three read the run's locale where the address was resolved, never the generator's own.
  It showed on some locales and not others because the WEIGHTED path resolved the address for
  itself and was always right: every locale whose `person/lastName.txt` declares
  `weighted: true` (`ru`, `uk`, `nl`, `sv`, `ja`, `en`) worked, and every locale without one
  (`de`, `fr`, `es`, `it`, `pl`, `pt`, `ar`) fell back to English. All twelve now agree across
  the five.

  The same attribute was missing from the VALIDATOR in all four ports, which is why the failure
  was silent rather than loud: `check` asked about the env locale, so it validated a different
  config than the one about to run. `local="zh"` on a path `zh` does not ship passed `check`
  and the run then died with a raw "unknown template path" out of the pack reader — a message
  that reads as a typo for a path that is spelled correctly. All five now raise `TDC217` before
  a row is generated. A unique draw (`<uniq>`) over a `local=`-pinned list enumerated the wrong
  file in the same three, and is fixed with it.

  In Java the raw message also named a Java object identity
  (`PackSource$Layered@2812cbfa`) where the other four name a directory: the layered pack
  source had no `toString()`.

  **Byte change:** any config using `local=` on a `<gen>` whose target pack is not weighted now
  draws from the locale it names, in Python, Java and C#.

- **The five-way documentation audit refused to run for two reasons of its own making.** It
  compares each build against its sources, and for C# it compared the ENGINE's sources against
  the COMMAND LINE's assembly — a file that an engine edit never rebuilds, so an up-to-date C#
  build reported as stale (measured: CLI 13:59, engine 14:32, the edit 14:31). It also walked
  `bin/` and `obj/` as if they were sources, so running `dotnet test` — which builds Debug, and
  writes into `obj/` — left every later Release build looking older than its own "sources".
  Running the tests disabled the audit. It now compares against the engine assembly the CLI
  actually loads, and skips build output when reading source times.

### Changed

<!-- covers: auto-parallelism threshold -->

- **A run splits across workers at three million rows, not at a hundred thousand — the old
  threshold was thirty times too low and cost memory to go slower.** Measured on a
  twelve-core machine, two short columns, `/usr/bin/time -l`:

  |      rows |       default before |          `--jobs 1` |
  | --------: | -------------------: | ------------------: |
  | 1,000,000 |     8.38 s / 2897 MB | **4.29 s / 701 MB** |
  | 2,000,000 |     9.06 s / 3701 MB | **7.04 s / 701 MB** |
  | 4,000,000 | **7.21 s** / 4970 MB |    13.09 s / 712 MB |

  The row that explains the rest is the third: the default on four million rows finished
  FASTER than the default on two million. Starting eleven workers, writing their temporary
  files and stitching the pieces back in order costs a few seconds whatever the run's size, so
  below a few million the whole job drowns in that fixed price. The crossover sits near three
  million on a light config and earlier on a heavy one, where each row carries more real work
  against the same fixed cost.

  One constant cannot be right for every config, and this one is chosen deliberately in favour
  of memory: a heavy config between 300,000 and 3,000,000 rows now runs single-threaded,
  roughly half again slower and about five times lighter. A slow run still finishes; a run
  that decided it wanted 5 GB on a laptop does not. `--jobs N` is unchanged and still overrides
  the decision, and the number of workers has never changed a single byte of the output.

- **`--jobs` says what it costs.** The help called it a pure speed knob, which was half true:
  the output is identical at any job count, but the price is not — a million rows took 0.7 GB
  at `--jobs 1` and 2.9 GB across eleven workers. The four implementations that thread now say
  so, and name `--jobs 1` as the way to trade wall time for memory.

<!-- covers: human-readable sizes -->

- **Sizes are printed in a unit that fits them: `2.9 KB`, `146 KB`, `20.5 GB` — never
  `0.0 MB`.** Every shipped pack is smaller than a quarter of a megabyte, so a catalogue
  printed in megabytes to one decimal collapsed 294 packs into three strings: `0.0 MB` for
  194 of them, `0.1 MB` for 53, `0.2 MB` for the last 47. A size that cannot tell two packs
  apart is not a size, and `0.0` is worse than useless — it reads as "nothing" where the
  honest answer is "three kilobytes". `pack list`, `pack add`, the download line, the
  interactive picker and the `TDC200`/`TDC201` memory warnings — which said `20981 MB` where
  they meant 20.5 GB — all read from one formatter now: whole bytes below a kilobyte, one
  decimal below a hundred of a unit, whole numbers above it.

  Making the number real found a divergence the old precision had been covering. The shared
  CLI fixture compares `pack list` byte for byte across the five, and with a true size in that
  line Java disagreed: its runner built the demo archive deflated at 198 bytes while the other
  four wrote 182. The implementations were already apart; `0.0 MB` was a wide enough bucket to
  hold both. All five now write the same 182 bytes.

<!-- covers: uniq deal across switch blocks -->

- **A free column in a `<uniq>` group is dealt across the `<switch>`'s blocks before anything
  is arranged inside them.** The cut used to hand each block whichever values happened to fall
  there: measured on a group of four over 29 rows, the male block came out `[7,3,4]` where an
  even deal is `[5,5,4]`, and that was the difference between 13 achievable tuples and 14 —
  the run was refused for want of data it had. Each value is now split over the blocks in
  proportion to their sizes, largest remainder first, clamped to the room a block has left.
  The multiset is untouched — the same values in the same numbers, only distributed — so every
  declared `percent=` survives exactly; the subject column and any switched column stay where
  they are, or the deal would put a male first name on a female row. Measured ceilings rose
  across every shape that has one: two subjects 7→12, three 11→18, four 20→32, a long free
  list 24→30, a switched mix 27→30. Swept 11 shapes × 6 seeds × counts 2–80: 1,207 runs, not
  one row out of place. A `<uniq>` group with a `<switch>` arranges differently than before —
  same values, same shares, different rows for a pinned seed.

<!-- covers: plain pack and file exact layout -->

- **A plain data pack and a plain file list are laid out in exact equal shares over the
  column, the way a plain text list always was.** They drew per row, uniform — ±√N noise in
  every value's count — and inside a `<uniq>` that noise decided whether the run collects: a
  pack column that refused at 12 rows saying "at most 10" collects all 12 once the counts are
  even. The weighted cousins (`percent=`, `weight=`, a weighted pack) were already exact;
  this closes the gap for the unweighted ones, with one mechanism and one arrangement on all
  three engines — engine 1 and the streaming pair now byte-agree on such columns where they
  used to differ. Three escapes, each measured into place: a ONE-ROW build keeps its keyed
  pick (a layout planned over one row hands its single slot to one value — a `<mix>` branch's
  whole 40,000 rows came out as one diagnosis); a quantile read keeps its per-row draw,
  because it is a distribution rather than a bag; and a pack BODY's inner sequences keep
  their picks in the in-memory engine, matching the reference, which gives bodies no stream
  identity at all. Every config drawing a plain pack or file list produces different bytes
  for the same seed — the beta window is what such a change is for.

<!-- covers: TDC299 -->

- **`TDC299` no longer explains its warning with a mechanism that only fits one shape of
  `uniq`.** It said the whole column stays in memory and "the run cannot stream: the config
  runs on the in-memory engine whatever `mode=` asks for". That is true of a single drawn
  column, which is what it was written for. It is not true of the other two: the router sends
  a compound `uniq` and a `uniq` counter to the exact on-disk engine, measured.

  The number was never the problem, and the fix does not touch it. A `uniq` counter at
  4,000,000 rows measured 940 MB against the 954 MB the warning predicts, and a compound
  `uniq` at 2,400,000 rows measured 851 MB against 572 MB predicted — so if anything it
  UNDERSTATES. The warning now says what is true of all three: the memory follows `count` on
  every engine, because the cost belongs to the promise rather than to one engine, and a
  single drawn column pays twice by being pinned to memory as well. Five implementations,
  the error reference in three languages.

<!-- covers: uniq engines -->

- **Uniqueness at scale: the disk engines carry uniq tuples as fingerprints.** On runs
  of a million rows and up, engines 2 and 3 hunt duplicates through 13-byte hash
  records instead of tuple text: routed into piles by the hash (equal tuples always
  land together), sorted as packed integers, matching groups verified against the
  true tuples, and the sorted piles kept on disk to answer the repair's "is this
  tuple taken?" by binary search. No in-memory structure over the run — measured:
  20 GB and 194,011,420 rows, every one distinct, single-threaded, 84 minutes, with
  the heap CAPPED at 1 GB. Below a million rows the exact text path runs unchanged,
  so small configs keep their bytes.

  The repair's collision cap now grows with the run (a thousandth of the rows,
  floored at the old 20,000) — collisions grow as the square of the run, so a flat
  cap doomed every sufficiently large one. And past 20 million rows a tripped cap
  refuses with a sentence instead of falling back to the in-memory engine, which
  cannot hold such a table and used to die half an hour later with nothing written.

- **Engines agree per engine, not across engines.** The rule is now: one seed + one
  engine = the same bytes on every machine and in every language. BETWEEN engines
  equality is not required — the engine is chosen deterministically from the config,
  so two machines always pick the same one; requiring it only held the disk engines
  down to what the in-memory engine could do. Every entry in `engines.json` is now
  checked in all five: the `aheadOfPorts` marks that let the ports skip the ones the
  reference could do alone are gone, because there is nothing left for them to skip.

- **An env-level `<uniq>` streams — in all five.** The disk engines no longer refuse
  it: each member is its own seekable column, so the tuples are checked and the few
  colliding rows rearranged without holding the run. A `<switch>` member is arranged
  one block at a time, so a value only ever lands on a row that was allowed to hold
  it. Verified on a 1,200,000-row group through the fingerprint path: the five write
  the same bytes, and every row is distinct.

  A group too tight for the bounded repair says so in one sentence — the same
  sentence everywhere — instead of quietly holding the whole table. `uniq="true"` on
  a single sequence is still refused in stream mode: that rearranges the gens inside
  one compound column, which no per-row resolver reproduces.

- **A run can be asked what it is doing.** `--progress` writes `<output>.progress`
  beside the output: one small JSON object, rewritten in place about once a second,
  naming the phase (`uniq-scan`, `uniq-sort`, `render`), the rows done and the
  percent, and closing with `done` and the wall-clock seconds. Written atomically, so
  a poller never reads half a JSON; the file's mtime is the heartbeat — not moving
  for minutes means the process is gone, whatever the content says.

  The same channel is on the library in every implementation (`onProgress`,
  `on_progress`, `OnProgress`, `ProgressHook`).

  A run split across workers is counted whole: every worker reports the rows it has
  written and the coordinator adds them up, so the percent is the file's and not one
  worker's. That is the case that matters — above a hundred thousand rows TDC splits
  the run by itself, so a channel that only worked single-threaded would have been
  silent exactly when it was needed. Python's workers are separate PROCESSES, where a
  callback cannot reach: each shard keeps its count in one small file and the parent
  adds them up on a watcher thread, beside the pipe reading rather than instead of it
  — a parent that polled instead of draining would deadlock the moment a shard filled
  its stderr buffer.

  Parquet output reports too, once per row group of fifty thousand rows — coarser
  than the text path because a row group is the unit that writer works in. Watching
  that percent is what showed the Rust implementation walking every row twice for a
  Parquet file, and then holding both the whole run and the whole encoded file while
  it did. It now encodes straight off the engine and writes each page out as it is
  made: 60,000,000 rows and a 375 MB file finish inside 30 MB of memory, where the
  cost used to follow the size of the output.

  A phase's LAST report is always written, throttle or not. Forty-four piles can finish
  inside one second, and the once-a-second throttle then dropped every report after the
  first, leaving the file saying "1 of 44" long after the run had moved on.

<!-- covers: uniq arrangement -->

- **A `uniq` group arranges its rows differently — the same data, laid out another way.**
  A config with `uniq="true"` or an env-level `<uniq>` still produces the same values in
  the same proportions, every column still keeps the exact multiset it drew, and every
  row-tuple is still distinct. Which row gets which value changed. A run pinned to
  specific bytes from a given seed will see a different file; a run that asserts on the
  distribution, the uniqueness, or the set of values will not.

  The old arrangement was built by handing each group of rows values in proportion to
  what the column had left. That repeats a value inside a group as soon as one value
  dominates — and rows in a group already agree on every earlier column, so a repeat
  there is a duplicate row. The duplicates were then undone by a repair whose cost is
  quadratic in how many it is handed, while duplicates themselves grow as the square of
  the row count. The two together are cubic, which is why this was not a slow run but a
  stalled one: a 4,000,000-row config spent three and a half hours without writing a
  byte.

  Giving each group as many DISTINCT values as the column still has in stock costs
  nothing in exactness — the multiset is fixed either way, and this only chooses which
  row gets which value — and it hands the repair nothing to do. The same 4,000,000-row
  config now finishes in 67 seconds, and 1,600,000 rows went from 549 seconds to 39.

## [0.2.2] — 2026-08-15

### Added

<!-- covers: formula expr TDC294 TDC295 TDC296 -->

- **`<gen type="formula" expr="…">` — a column computed from the other columns of its
  own row.** The expression language was already there and already agreed bit for bit
  across five implementations; it could only ever answer a yes/no, and the value behind
  the answer was thrown away. A formula keeps it.

  ```xml
  <sequence name="BMI"><gen type="formula" expr="Weight / pow(Height / 100, 2)" decimals="1"/></sequence>
  ```

  It reads its OWN row and nothing else, which is why — unlike `running` and `stat` — it
  **streams**: row nine million is computed from row nine million. `decimals=` rounds the
  answer; without it the value prints in full, and a whole number stays whole. A source
  cell that is empty makes the answer empty, because a cell a `parent=` filter switched
  off is not a zero.

  A ternary makes a formula produce a LABEL rather than a number —
  `expr="Age > 65 ? senior : adult"` — which is how a training set gets its target column.

  `check` refuses what cannot mean anything: a formula without `expr=` (TDC294), a derived
  column carrying `if=` (TDC295, shared with `running`, `stat` and a date offset — all
  four are built once for the whole column, not chosen per row), and a derived column
  inside a `<uniq>` or `<distinct>` group (TDC296, because a group rearranges finished
  columns and a computed value moved to another row stops describing that row).

<!-- covers: read sample TDC297 -->

- **`read="quantile"` — a file of measurements read as a distribution rather than as a bag
  of values.** An ordinary read picks one of the file's values, which is right for
  something countable and wrong for a measurement: a thousand recorded amounts stretched
  to a million rows give back those thousand values with nothing between them — a comb the
  real data never had.

  ```xml
  <gen type="file" src="amounts.txt" read="quantile"/>
  ```

  The file is sorted once and treated as a ruler; a row lands anywhere on it and
  interpolates between two neighbours. The resolution follows the mass rather than the
  range, a repeated value keeps its share as an atom, and nothing outside the observed
  range is invented. The answer is written with as many decimal places as the source used.

  `sample="exact"` sweeps the distribution instead of drawing from it: row _i_ takes the
  point at `(permute(i) + 0.5) / count`, so over the run the column reproduces the sample
  with **no sampling noise at all** — measured across 99 quantiles, a worst deviation of
  0.0000%. Both forms cost one uniform per row and stream.

  TDC297 refuses the readings that ask for two things at once — `weight=`, `row=` or
  `order="sequential"` beside a quantile read, and a `sample=` with no distribution to
  sample.

<!-- covers: lengths -->

- **`lengths=` gives a `repeat` fan-out a declared shape.** Without it every length is
  equally likely — and exactly so, since the lengths are a whole-run quota — which is the
  wrong shape for every real one-to-many relationship.

  ```xml
  <gen type="number" value="1..9" repeat="1..6" lengths="40,25,15,10,7,3" separator=";"/>
  ```

  One share per possible length, `min` first, summing to 100. A count that does not match
  the range is refused rather than repaired: five shares for six lengths is a config whose
  author is thinking of a different range.

<!-- covers: TDC240 -->

- **A distribution parameter may be an expression over the columns beside it.**
  `lambda="Traffic * 0.1"` is an intensity driven by another column; `sd="0.1 + 0.5 *
_count"` is a sensor that grows noisier as the run goes on.

  This is allowed where a per-row `repeat=` is not, and the reason is exact: how many
  uniform draws a row spends depends on WHICH distribution, never on its parameters. The
  parameter changes the value the draws become, not their number — so the row stays
  computable without its predecessors, and the feature streams.

  A parameter that reads an empty cell spends its uniforms and writes an empty cell, so
  blanking one row cannot slide the rest of the column. TDC240 — already the complaint for
  `running`, `stat` and `of=` — now also catches a parameter or an `expr=` naming a column
  that is not there or is declared BELOW: a forward reference used to make the two engines
  disagree, and one config would have meant two datasets.

<!-- covers: read parquet -->

- **A quantile column is typed in Parquet instead of falling back to text.** `read="quantile"`
  refuses a file that is not numeric, so the column is a number **by construction** — the same
  kind of fact about the generator that types every other inferred column. `decimals="0"` gives
  an `INT64`; without it the precision comes from the source and may be fractional, so the
  answer is a `DOUBLE`, which holds every value such a column can produce.

<!-- covers: fit TDC300 -->

- **`fit="low..high"` on `<gen type="pattern">` — where a drawing read from `src=` lands
  on the value axis.** A file carries a shape and nothing else: not its units, not its
  origin, not even which way is up, and `viewBox` cannot rescue that because an editor
  crops it to the artwork on export. So the placement is declared in the config, where
  `check` can see it: the drawing's own lowest and highest point become the two numbers
  you write. Absent, the drawing fills `y_range`. Refused beside `points=`/`upper=`/
  `lower=` (`TDC300`), whose numbers already carry the 0..100 board. Under
  `mode="density"` it follows the axis `y_range` follows — the drawing's width — because
  it substitutes for `y_range` in the mapping and cannot drift from it.

  Two defects fell out of it, both in the vector path. A single-stroke SVG had been
  measured with the 0..100 board against another tool's raw user units, so a stroke at
  `y=20` in a 4000-unit drawing came out flat on the floor, and adding a second stroke
  moved it to the ceiling. And a typed corridor normalised against its own ink in all
  four ports while the reference used the board, so a band drawn low came out stretched
  across the whole range; every shared corridor case happened to touch 0 and 100, so
  nothing caught it. A case that does not now pins all five.

<!-- covers: TDC301 percent -->

- **`TDC301` — a share list that leaves a declared value at 0%.** A `percent=` shorter
  than `value=` is legal on purpose: what is left over goes to the positions nobody
  wrote, so `value="a,b,c" percent="30,40"` gives `c` the remaining 30. When the written
  shares already total 100 there is nothing left, and a value the config names can never
  be drawn — `percent="50,50"` over 300 rows came out 150 `a`, 150 `b`, no `c`, and
  `check` called it valid. A warning rather than a refusal, because the run is well
  defined and `percent="100"` is a fair way to say "only the first for now". A zero
  written out — `percent="50,0,50"` — is taken at its word and reported by nothing.

### Changed

<!-- covers: TDC299 TDC236 -->

- **The `uniq` memory warning is `TDC299`, not `TDC236`.** One code was doing two unrelated
  jobs: a pool that reads a pool declared below it (an **error**, since 0.1.x) and a `uniq`
  column past 100,000 rows (a **warning**, added later onto the same number). The errors
  reference carried two rows under one code, and a CI rule filtering on `TDC236` could not
  tell "this config is refused" from "this run will hold the column in RAM" — nor could it
  silence the second without silencing the first. The warning moved, because the pool error
  had the number first. A filter that named `TDC236` for the memory note needs updating; a
  filter that named it for the pool error is unaffected.

### Fixed

<!-- covers: TDC021 inject -->

- **`inject=` with two holes substituted nothing, and said nothing.** `<env
inject="[%]-[%]">` with `<data>[Id]-[Id]</data>` printed `[Id]-[Id]` — accepted by five
  implementations, substituted by none. A `%` is a hole only where it has text on BOTH
  sides, which is what the renderer's own `(.+)%(.+)` asks for; there is one of them, and
  `TDC021` now counts. Several, and the renderer reads the rightmost while the others
  survive as a literal `%` the text does not contain. `inject="%{%}%"` stays legal, and
  that is the point of counting holes rather than per-cent signs: three `%`, one hole.

- **Only one of the expression language's four homes was checked.** The expressions page opens
  with "four homes, all reading the same way" — `if=`, `filter=`, `expr=` and a distribution
  parameter — and promises that a written-out mistake is caught by `tdcv2 check` before a row
  exists. Only `if=` was ever handed to the checker. The same misspelled function passed a
  green `check` in the other three and killed the run with a bare `unknown function "…"`: no
  code, no line, the exact string the function list exists to prevent.

  All four now go through one checker, which names the site it is complaining about — `in an
expr= expression`, `in a mean= parameter`. The `if=` wording is untouched, because the docs
  quote it. Fixed in all five, with three shared diagnostic cases.

- **Pinning a pack parameter a `<valid>` guard reads threw the pin away.** A caller parameter
  replaces a local sequence with a constant — the documented way to drive a pack — but the
  reject-and-retry loop redrew it anyway in Python, Rust, C# and Java. A config asking for a
  particular base got values with nothing to do with it and no word of complaint: the pinned
  run and the unpinned run produced the same numbers. The pin is now honoured everywhere.

  With the pin honoured, a value the guard rejects can never be redrawn into a valid one, so
  the answer is fixed before the first attempt. Where it used to be 100 futile redraws per row
  followed by an error naming no parameter and no value, it is now immediate and says which
  parameter, which value, and what to do about it.

- **`plus=` on a date with no `of=` was accepted and dropped.** `plus=` belongs to the offset
  and nothing else reads it, so `<gen type="date" from="…" to="…" plus="3d"/>` passed `check`
  and produced ordinary drawn dates. "Shift this column by three days" is the natural
  misreading of it, and the date generator already refuses `step=` and `weekdays=` on a drawn
  date for exactly that reason. It is now TDC264, the mirror of the `of=` without `plus=`
  refusal, in all five.

- **A fractional counter worked only in the reference, and even there it could not be written
  as Parquet.** `<gen type="decrement" value="9.99" step="0.50"/>` — the example on the
  counters page — printed `9.99 / 9.49 / 8.99` from TypeScript and was refused outright by all
  four ports, each insisting on a whole number. And in the reference the column was still
  inferred `int64`, so the same config that printed perfectly as text died on the first row
  with `"9.99" is not an integer (int64)`.

  A whole counter still runs on integer arithmetic, exact however far it goes; a fractional
  one now uses the floating point the reference uses and is written the same way, so all five
  agree digit for digit — including `0.30000000000000004`, which the new shared case pins
  deliberately. The value is the start plus `step * i` rather than `i` additions, so the error
  cannot accumulate down the column. Parquet infers `double` when either `value=` or `step=`
  is fractional.

- **An inline generator's `anomaly_flag` column did not exist on the streaming engines in any
  of the four ports.** `<gen type="timeseries" … anomaly_flag="IsOut"/>` on engine 2 or 3 left
  `${{IsOut}}` in the output as its own literal text: the column was never built. The types
  built inline — a counter, a timeseries, a drawn pattern, a sequential list or date — never
  route through the per-row builder, so the flag they would otherwise inherit from it has to
  be attached explicitly, and four implementations attached nothing.

  Found while fixing the blanked-cell rule below, not by either audit: no shared case had ever
  put `anomaly_flag` on an inline type and run it through a streaming engine. The flag now
  also answers what the reference answers — a spike replaces a NUMBER, so a selected word is
  left as it was and its label is `false`.

- **`anomaly_flag` said `true` beside cells `missing=` had blanked.** The flag is the ground
  truth an outlier detector is scored against, and the anomalies page promises the flag and
  the spike "can never disagree" — while recommending exactly this pairing. A blanked cell
  has no spike to agree with, so on a `0.5`/`0.5` config a third of the rows carried
  "outlier" next to nothing at all: a silently mislabelled training set. The flag now
  follows the outcome, in all five and on all three engines.

  The identity test the in-memory builder used to notice a blanked row could never fire —
  `applyMissing` blanks in place and hands back the same array — so the neighbouring rule
  that clears a blanked date's instant was inert too. Both now compare against a snapshot.

- **`--data-path` was the LOWEST-priority root for `@data/…` files, not the highest.** Its
  own `--help` and the installing-packs page both promise the opposite. The list is
  assembled low to high because the pack loader needs it that way — a later root shadows an
  earlier one — but a file lookup takes the first readable candidate, so the flag lost to
  the project config every time. `--data-path ./private-data` to shadow a checked-in fixture
  exited 0 and generated from the checked-in file, silently. Fixed in all five; the pack
  loader's order is untouched.

- **A bare `parent="Name"` wrote a zero-byte file at exactly 100,000 rows.** At that count a
  run parallelises itself, and each worker carries a FORCED streaming engine. The streaming
  builder refuses a valueless `parent=` — it narrows a column to the rows where the parent
  produced anything, which needs the parent's finished column — and a refusal is only a
  fallback on the single-threaded path. So the hierarchical-dependencies page's own example
  wrote 99,999 rows and exited 0, then wrote nothing and exited 1 at 100,000. `check` called
  it valid at both sizes.

  The shape is now decided in the static router, beside the switch-percent rule that was
  fixed for exactly this reason, so the serial and the parallel path see one answer.
  `--jobs` is again what the documentation promises: only about speed. TypeScript-only —
  it is the one implementation that parallelises without being asked.

- **Four ports wrote `pattern`, `running`, `stat` and `formula` columns as TEXT in Parquet.**
  The reference inferred all four from the generator; Python, Rust, C# and Java did not, so the
  same config gave a `DOUBLE` from one implementation and the string `29.2` from another —
  exactly the loss typed output exists to prevent. The six pinned Parquet fixtures never
  exercised an inferred derived type, which is why it went unseen; two new shared cases pin
  these types and the quantile rule, so all five now write byte-identical files.

- **C#: `decimals=` rounded a tie to the even digit instead of away from zero.** The
  helper was .NET's `"F"` format, whose comment claimed it rounded away from zero. It does
  not. Rare on a drawn column and common on a swept one, where it put a wrong number in
  one cell in twenty. The digits of the double are now expanded exactly before the
  rounding decision, so a value that merely prints like a tie is told apart from one that
  is one.

## [0.2.1] — 2026-08-11

### Added

<!-- covers: distinct -->

- **`distinct="true"` on a repeating generator draws the row's values without
  replacement, so one cell cannot hold the same value twice.** A double first name was
  the case that asked for it: `Jesus Jesus Gonzales` is not a name.

  ```xml
  <gen name="First" type="template" value="person.male.firstName"
       repeat="2" separator=" " distinct="true"/>
  ```

  Duplicates inside a cell remain the default and are usually right — two readings of
  `40`, two of the same item in a cart. This is the opt-out, and it works on every
  generator type that can carry `repeat`: a listed column draws its pool down, while a
  number, a date or a regex has no pool and redraws on a fresh sub-stream instead.

  It has a price, and the price is why `percent` is refused beside it. Ordinarily a
  listed column lays its values out across the whole run as an exact quota, which is
  what makes `percent` land on the nose; a row that must not repeat itself has to
  **choose** instead, so under `distinct` the column's overall frequencies become
  approximate. A weighted data pack still leans on its frequent values — common names
  stay common — it simply no longer lands on an exact count. For proportions over list
  LENGTHS, put them on a `<mix>` or `<switch>` outside, with `repeat` on the generator
  inside.

  Rows stay independent, so streaming and `--jobs` are unaffected: `--jobs 1` and
  `--jobs 7` produce byte-identical files.

  Four refusals, each provable rather than guessed: `TDC289` (a value that is neither
  `true` nor `false`), `TDC290` (`distinct` with no `repeat` — one value cannot repeat
  itself), `TDC291` (`percent` and `distinct` together), `TDC292` (more different values
  asked for than the list can offer). The last is reported before the run where the pool
  is in the config — `type="text"`, a whole-number range, a one-character `symbol` set —
  and at run time where it is not, since a pack file or a CSV column is only read while
  generating. Either way it is a refusal, never a quietly shorter cell.

<!-- covers: secret -->

- **`secret=` on a `<gen type="http">` signs each request, so a service can tell TDC from
  anyone else who can reach the port.** The secret is the key, never the message: two
  headers travel with the request and the key itself does not.

  ```
  X-TDC-Timestamp: 1786000000
  X-TDC-Signature: hex(HMAC-SHA256(secret, timestamp \n seed \n count \n body))
  ```

  Everything that decides the answer is inside the signature, so a changed body, count,
  seed or minute produces a different one, and the timestamp is what makes a captured
  request useless tomorrow — how strict that window is stays the service's decision. All
  five implementations produce the same 64 hex digits for the same request, so one service
  accepts requests from any of them. Three spellings, and only the literal is remarked on:
  `env:NAME` and `file:PATH` keep the key out of the config, a literal works and warns
  (TDC284), and `secret=""` is an error because signing with nothing produces a signature
  anyone could forge. The engine sends its REAL clock rather than the run's `--now`, or a
  config pinned to a past date would be refused by every service that checks.

- **`X-TDC-Input: N` travels with every `http` request that carries `in=`, and says how many
  input lines the body holds.** It closes an ambiguity that reached services as a wrong
  answer: `in=` naming a column of one empty value sends an empty body, which is byte for
  byte what a pure source sends, so the service invented a value where it had been asked
  to process one — measured `city=[] handled=[68784219]`. A service that ignores the
  header reads the body exactly as before, which is what makes the addition safe for
  services already written.

### Changed

<!-- covers: TDC293 -->

- **BREAKING — `<gen type="pattern">` now requires `y_range`, and it scales the drawing's
  CANVAS rather than its ink.** A drawing carries no units of its own: the same curve
  leaves one tool running 0..100, another 0..480, a third 0..10002345345. Without a
  declared axis every answer was a guess about somebody's export settings, so a config
  without `y_range` is refused before the run with **TDC293** rather than quietly given
  the raw coordinates.

  What it scales changed with it. The old rule measured the drawn ink — the lowest point
  became the minimum, the highest the maximum — which threw the drawing's amplitude away:
  a ripple of ten units and a mountain across the whole board produced **identical**
  numbers, and a flat line, having nothing to divide by, collapsed to the floor. A
  horizontal line drawn halfway up came out as zeros.

  The canvas is now the scale: the image frame for a PNG or SVG, and for a typed-in
  drawing a percentage board of 0..100 that only ever GROWS to hold what was drawn
  outside it. A flat line at 50 is therefore the middle of whatever range it is asked in,
  and a drawing exported at 0..10002345345 is measured against itself and still lands
  inside the range with its proportions intact.

  ```
  points="0,50 100,50"   y_range="0..100"  ->   50
                         y_range="0..200"  ->  100
                         y_range="-5..5"   ->    0
  ```

  **To upgrade:** add `y_range` wherever it is missing, and redraw typed-in points on a
  0..100 board. `check` names every place that needs it.

- **BREAKING — a row reads where its line CROSSES the drawing, never an average of the
  slice around it.** A row used to own a window, and whenever a drawn vertex fell inside
  that window the row returned the window's mean instead of the crossing. Which rule a row
  used depended on where the vertices happened to land, so neighbouring rows of one
  drawing were computed by different laws and nothing in the picture said which was which.
  A row standing on a stretch running 49.58 → 49.68 — flat to the eye, 50 by the ruler —
  came out as 52, because its window reached back into a slope it was not standing on.

  Ten rows are ten readings. A peak that falls between two of them is the consequence of
  asking for ten, not a lost measurement: draw in more detail, or ask for more rows. What
  is gained is that you can look at your own drawing beforehand and say what will come
  out.

- **`interp="step"` reaches its last drawn point.** A staircase holds each point's value in
  the band to its RIGHT, and the last point has no band — the drawing ends there — so it
  was written in the config and absent from every row, while `linear` and `smooth` both
  reported it at the right edge. All three modes now agree there, on the last thing you
  drew. Exactly one row moves: the last.

<!-- covers: === !== -->

- **`===` and `!==` now ask whether both sides print the same CHARACTERS.** They used to be the
  host language's identity test — "same type and same value" — which is a fine question in
  a language with types and a meaningless one here, because every column TDC produces is
  text and the only things that are not are the literals you write. Measured with `N` a
  column holding `1`, `N === 1` was false for every number on every row, and `N !== 1` true
  for the same reason. `check` passed, the run finished, the tagged rows were simply
  absent. Between two columns the operator already compared text, so this changes nothing
  there; against a number it now answers. `==` is unchanged and still asks whether both
  sides are the same NUMBER.

### Fixed

- **Rust handed out `_item_id` lanes in alphabetical order instead of declaration order.**
  Two repeating sequences share one child table, so each gets its own slice of every card's
  key block; Rust walked a map sorted by NAME while the other four walk the config. With
  `zebra` written first and `alpha` second, the reference produced `Z 1 Z 2 A 3 A 4 A 5` and
  Rust produced `Z 4 Z 5 A 1 A 2 A 3`. Renaming a sequence moved every id in the child
  table — the kind of thing found downstream, in a foreign key that no longer joins. Present
  since 0.2.0. A shared fixture now pins it, named so that alphabetical and declaration
  order disagree.

<!-- covers: secret anomaly_flag group filter parent value mode interp spread decimals percent inject member -->

- **`<member name="…"/>` is gone.** It sat in the allowed-children list of an env-level `<uniq>` /
  `<distinct>` in all five implementations and was read by none of them: the name let it past
  the unknown-child check, the group then wrapped no sequences, and the author was handed
  TDC221 — a warning about the symptom, for a tag that does nothing. It was never designed,
  appears in no page of the documentation and in no fixture. It is now refused as TDC010, like
  any other invented tag.

- **Removing it exposed a wider hole.** The children of an env-level group were checked by the
  REFERENCE alone: the four ports each declared the list and never read it, so any invented tag
  inside `<uniq>` or `<distinct>` was accepted in silence. Measured with `<banana/>`: TDC010 in
  TypeScript, nothing at all in Python, Rust, Java and C#. All five now report the same code at
  the same position, and two shared cases hold both.

- **Rust left an `inject` marker unsubstituted where the other four implementations replaced it —
  the same config, different data, and nothing said.** `inject="%{%}%"` holds three `%` and the
  slot is the MIDDLE one, the rightmost that still leaves text on both sides. The reference
  finds it by backtracking inside `(.+)%(.+)`; Rust took the last `%` with `rfind`, found
  nothing after it, and gave up, so every `%{Name}%` reached the output verbatim. Measured
  before the fix: four printed `1`, Rust printed `%{Id}%`. A shared case pins it, and it fails
  in Rust with the fix reverted.

- **The reference counted a `text` option list one way and drew from it another, so a legal
  config could not be written.** `value="a,,b"` is three options — measured over 300 rows, 100
  `a`, 100 `b` and 100 empty — but the validator dropped the empty one before counting and
  refused the documented `percent="30,40,30"` beside it as _"3 entries but value has 2"_. The
  four ports accepted it all along; only TypeScript refused. It now splits exactly as the
  generator does, the shares come out 90/120/90, and a genuine mismatch (two options, three
  shares) is still TDC051.

- **Documentation that measurement contradicted, in all three languages.** Nothing here changes what
  the engine does; each entry is a page that described it wrongly.
  - The expression reference showed a refusal for an out-of-range integer LITERAL. There is
    none, and there must not be: `1 / 0 > 100000000000000000000` is how a config says "bigger
    than any whole number we hold", and a shared case has pinned it since the maths layer was
    written. What IS refused is an arithmetic RESULT past the domain, and only at run time —
    both operands sit inside it, so `check` has nothing to prove. Three new shared cases record
    the boundary from both sides, including that
    `10000000000000000000 == 10000000000000000001` is **true**, both literals having rounded to
    the same double.
  - `errors.mdx` counted **nine** warnings and listed nine; there are eleven — TDC272 and
    TDC284 were missing, and the same page already labels TDC272 a warning further down.
  - `pools/filter.mdx` said the empty-filter refusal is a run-time one "and it cannot be
    otherwise". Where the contradiction is provable from the config, `check` refuses it as
    TDC225 without running anything, which `errors.mdx` states correctly.
  - `mix.mdx` and `switch.mdx` still taught that a share below one row fails invisibly. TDC251
    warns on exactly that, twice on `mix.mdx`'s own example, naming the arithmetic.

- **`check` answered "would this run?" everywhere except one generator.** A drawing's `mode=`,
  `interp=`, `spread=` and `decimals=` were read only at render time, so `check` called
  `mode="banana"` valid and exited 0, and the run then refused it with a bare sentence
  carrying no TDC code — in the one command the docs sell for CI. TDC285 now checks all four
  before the run in all five implementations, and the validator calls the GENERATOR's own
  parsers rather than repeating their rules: a second copy of "linear, smooth or step" is a
  second thing to keep in step, and drifting apart is the failure being closed.

- **The two numbers a service recomputes were pinned by value in one or two implementations
  and nowhere else.** The signature lived in Rust and C#; the derived `X-TDC-Seed` lived in
  Rust alone; Python's http generator had no tests at all. A port could have computed
  something entirely different and four suites would still have been green — the failure
  would have surfaced as 401s in a user's own service rather than as a red test here.
  `fixtures/cross-language/http-vectors.json` now holds eight signature vectors and six
  derived seeds, and all five read it. The vectors differ from the canonical request in one
  field each, so an implementation that dropped a field from the signed message matches the
  first and fails the rest.

- **`timeout=` on a `<gen type="http">` was seconds in four implementations and milliseconds
  in the fifth.** The generator's page says seconds, and TypeScript, Java, C# and Rust all
  multiply by 1000; Python did not. So the documented default, written out:

  ```
  timeout="30"   ->  four: gives up after 30s
                     Python: "did not answer within 30ms", in 0.185s
  ```

  Python's own default was 10s where the other four use 30s, so a config that set nothing
  disagreed as well. Underneath sat a second divergence: nobody validated the attribute at
  all — four fell back to the default in silence, Python threw at run time with no code and
  no source line. `TDC069` now refuses a `timeout=` that is not a positive number of seconds
  in all five, before the run, which closes the silence and the divergence together.

- **A blank `value=""` meant six different things across the five implementations, and one of
  them invented data.** Every per-type check asked only whether the attribute NODE was there,
  so blank text walked past a guard meant to catch a missing list and each generator then
  improvised its own answer:

  ```
  <gen type="number" value=""/>      reference refused, four ports printed 4 2 8
  <gen type="text" value=""/>        reference printed empty cells, four ports refused
  <gen type="increment" value=""/>   reference counted 0 1 2, four ports refused
  ```

  A written attribute is written, not absent. All five now refuse a blank one with the code
  that type already had — TDC050, TDC070, TDC081, TDC090, TDC095, TDC098, TDC128, TDC244 —
  and the reference's template case moved from TDC071 to TDC070, since a blank address is no
  address rather than an unknown one. The line is drawn where the engines already agreed:
  `value=","` is two options that both happen to be empty and `value="()"` is a pattern that
  matches the empty string; both name something to draw from, both stay legal, and two shared
  cases pin that they do.

- **`anomaly_flag=` on a `<gen>` that is only one PART of its sequence minted no column at
  all, while `check` called the config valid and the anomaly fired.** A second `<gen>`, a
  `<data>` literal, or a `name=` that turns the gen into a field is enough — the values
  came out perturbed and `${{NAME}}` reached the output as its own literal text on every
  row, so the ground truth the author asked for was simply absent. The boundary was
  measured across five shapes: a lone gen and `<gen if=…>` branches mint the column, the
  other three do not. TDC283 now refuses exactly those three, with the same reasoning
  TDC246 already applies to a `<gen>` inside a `<case>`.

- **`group:` put the separator inside the fraction of a decimal number.** Chunking ran over
  the whole string from the right, blind to the decimal point, so a money column came out
  `1 970 .30` — a number in no locale, from a config `check` called valid. The integer
  part is now grouped and the fraction left alone (`1234567.89` → `1 234 567.89`, the sign
  outside), and everything that is not exactly a decimal keeps the plain right-to-left
  chunking `group:4` was written for: a card number is still `4111 1111 1111 1111`. One
  function serves both the `group:` filter and the `<group>` compute tag, so both are
  fixed.

- **A `<pool>` member's `if=` was checked against the RUN's names rather than the pool's, in
  the four ports.** Naming an env column passed `check` and was then constant-false on every
  member — the table is built before any row exists — so the guarded column came out empty
  on every row. TDC215 now refuses it in all five; reading a SIBLING field of the same pool
  stays valid, which is the other direction of the same scope.

- **`order="sequential"` on only some members of a `row=` link had a refusal in all five and
  no shared case behind it.** TDC282 has one now, and the diagnostic surface is fully
  covered again.

- **A pool `filter=` that matched nobody named the failing filter and the row number, and —
  on the general expression path — nothing about the row itself, leaving the author unable
  to tell a pool missing a member from a filter comparing against the wrong thing.** The
  bucketed `field == Column` path had named the value all along. Both now say it:
  `no member satisfies filter="price < Budget" for row 1 (Budget="1")`. The names are
  recorded during the scan rather than parsed back out of the expression, so what the
  message reports is exactly what the filter read.

- **The qualified spelling of a pool filter fell off the bucketed fast path and scanned every
  member.** `Doctors.clinic == Clinic` is what TDC232 tells the author to write when a name
  is both a member field and a row column — and following that advice cost, measured on
  40,000 rows over a pool of 2,000:

  ```
  Doctors.clinic == Clinic    108.08 s
  clinic == Clinic             0.05 s
  ```

  A name may now carry dots on either side and the pool's own prefix is stripped before
  the field lookup, so both spellings reach the same bucket. A bare word on the right still
  declines the fast path, which is what keeps `filter="clinic == North"` working.

<!-- covers: range -->

- **Two spellings of the same date range on one `<gen>`: one silently won and the rest were
  discarded.** `value=`, the `from`/`to` pair and `range=` are three ways to say one thing, and
  the generator read them in that order and stopped:

  ```
  value="2020-05-05" from="1990-01-01" to="1990-12-31"   ->  1990-05-11
  value="today" from="1990-01-01" to="1990-12-31"        ->  2026-08-08
  ```

  The page already said to use only one; nothing enforced it. TDC280 now does.

- **A reversed range was quietly swapped.** The draw took the min and max of the two ends, so
  `from="2020-01-01" to="2010-01-01"` produced perfectly plausible dates from a range nobody
  wrote. `plus="10..3d"` has been refused as a typo rather than swapped since it was written;
  this is the same typo, and TDC281 refuses it the same way.

<!-- covers: column weight -->

- **A blank cell in a file column silently deleted its row from the values.** The row left the
  pool entirely, so the file's own proportions stopped being the run's — measured on a
  three-person CSV with one empty email, 60 rows came out 28 / 32 between the other two and
  no sign of the third at all. It is now refused, and the message names the value row. The
  weighted path already refused the same shape one column over, with the reason written
  out: a value that vanished because one cell in an export was blank is discovered far too
  late. It was doing exactly that to the value itself.

<!-- covers: anomaly anomaly_factor -->

- **An `anomaly=` spike broke the shape of the column it was in.** The value had already been
  rendered — zero-padded to `length=`, or fixed to `decimals=` places — and the spike
  multiplied the raw number and re-stringified it, discarding both:

  ```
  length="5"    00014 00046 00053 …   and then   117
  decimals="2"  85.66 40.97 11.52 …   and then   6.445
  ```

  So a column of fixed-width identifiers stopped being fixed width on exactly the rows a
  test is about to exercise, and a column declared with `decimals` — typed a float in
  Parquet — carried a value with a place the declared type never promised. A spike now
  keeps the same decimal places and the same padded width. The padding only ever adds, so
  an outlier that genuinely outgrew the width keeps its extra digits.

<!-- covers: decimals first_zero -->

- **Three number attributes were accepted and then discarded inside the generator**, each
  leaving a column that looks right:

  ```
  <gen type="number" length="4" decimals="2"/>               ->  4566
  <gen type="number" value="1..9" length="3" decimals="2"/>  ->  3.78
  <gen type="number" value="0..5" length="3" first_zero="false"/>  ->  005 002 003
  ```

  Without a range there is nothing to round — the generator makes a digit string, an
  identifier (TDC277). Beside a range, `decimals` wins and `length` is the one dropped,
  because a fractional value has no integer width to pad to (TDC278). And
  `first_zero="false"` over a range whose largest value is one digit redrew a hundred times
  per row and then emitted the leading zero anyway (TDC279) — the attribute honoured on no
  row at all. All three are now refused, and only where the range and the width prove it.

<!-- covers: from to format precision oldest youngest length include exclude decimals distribution regex_max_length mode -->

- **Thirteen real attributes were accepted on generator types that never read them, and the
  column came out wrong without a word.** `from`/`to` were the worst of them — they are the
  natural way to write a numeric range, they are real attributes, and a number generator has
  never read either:

  ```
  <gen type="number" from="1000" to="9999"/>   ->  3 4 4 6
  ```

  Four-digit ids asked for, single digits produced, `check` calling the config valid. The same
  silence covered `format`, `precision`, `oldest` and `youngest` outside a date; `length`,
  `include` and `exclude` outside a number or a symbol; `decimals` outside the four generators
  that produce a number; `distribution` outside a number; `regex_max_length` outside the two
  regex generators; and `mode` outside a pattern. TDC015 now names the owner for every one of
  them.

  The ownership table was measured, not read off the switch: every (type, attribute) pair was
  rendered with and without the attribute and the outputs compared, then confirmed against the
  generator sources. `percent` is deliberately still unowned — only `text` and `number` read it
  as a share of their own values, but the engine routes any generator carrying it through the
  share machinery, so owning the name would refuse configs that work today.

<!-- covers: == != -->

- **A column of amounts failed its own equality test.** `Total == 100` was false while
  `Total > 99` was true, because 100 is a whole number and `100.00` is not, so the two
  never met. The ordering operators had always read the column as a hundred; only equality
  disagreed, and said nothing.

<!-- covers: if -->

- **A whole number written in a condition was false at zero in three implementations and true
  in two, so `if="1 - 1"` answered differently depending on which one ran it.** It is false
  everywhere now, like the double beside it. Text is unaffected: `""` and `"false"` are
  false, and every other text — `"0"` included — is true.

<!-- covers: filter -->

- **A pool filter refused a config its own twin accepted.** `field == Column` is bucketed
  rather than evaluated, and the bucket was keyed by raw text where `==` compares whole
  numbers. On a pool holding `01,02,03` against a column producing `1,2,3`,
  `filter="code == Want"` was refused by TDC225 as unmatchable, while
  `filter="code == Want && 1 == 1"` — the same question with one term that changes nothing
  — matched every row.

<!-- covers: --jobs -->

- **A parallel run silently disagreed with a single-threaded one.** The coordinator built its
  workers from the COMMAND LINE rather than from the resolved config, so three things were
  dropped on the way in: the config's own `local=` (the locale flag's default `en` won
  instead), every installed data pack (the worker fell back to the bundled set), and the
  config file's directory (a relative `src=` and the project config's `dataPaths` stopped
  resolving). No diagnostic, and no flag needed to trigger it — parallelism turns itself on
  above 100,000 rows, so the same file came out in a different language one row past the
  threshold. Both the text and the Parquet parallel paths carried the defect; the four ports
  build their workers from the config and never had it.

<!-- covers: TDC267 -->

- **`uniq="true"` on a simple sequence silently discarded `mask=`, `case=`, `missing=`,
  `missing_as=`, `repeat=`, `separator=` and `anomaly=` on its `<gen>`.** A draw without
  replacement produces the column directly and never reaches the layer that rewrites
  values, so a masked column came out unmasked and a `missing="1"` column came out
  complete — with `check` reporting the config valid. The combination is now refused by
  TDC267, which names the attribute. Applying them instead would have broken the promise
  from the other side: a mask maps two distinct draws onto the same characters.

- **`uniq="True"` was a silent no-op.** The engine compared the raw attribute against the
  lowercase literal while the validator lowercased it first, so a capitalised value passed
  validation as a uniqueness promise and then drew with replacement. Every other boolean
  attribute in the DSL is read case-insensitively; `uniq` now is too, in all five.

<!-- covers: distinct -->

- **A `<switch>` member of an env-level `<distinct>` came out blank on the rows where it
  collided, on every engine and with no diagnostic.** The redraw was given no row, so it could
  not tell which branch the subject had selected and returned the empty string — which the
  caller then accepted as a value different from all the others and wrote into the cell. It
  now redraws inside the branch the row belongs to: a `<case is="p">` row comes back with
  another p value. The function's own comment had claimed the switch case was handled.

<!-- covers: TDC268 -->

- **`if=` on a `<gen type="pool">` is refused by TDC268 instead of leaking.** A `<gen>` carrying
  `if=` becomes a conditional branch, and the pool resolver only recognises a plain
  `<gen type="pool">` — so the reference registered no `Ref.field` column at all and
  `${{Ref.name}}` reached the output as its own literal text, on EVERY row including the ones
  the condition selected, from a config `check` had called valid. Refused rather than
  implemented: leaving a row without a member is what `parent=` already does, and a
  conditional reference would have to answer what `${{Ref.field}}` means on a row that took
  the other branch. The pool pages now document `parent=` for that job.

<!-- covers: anomaly_flag -->

- **`anomaly_flag` recorded the per-row SELECTION rather than the outcome.** `anomaly=`
  multiplies a NUMBER and leaves anything else alone, so a `type="template"` column of
  surnames was selected like any other and then left untouched — and came out flagged
  `true` beside an ordinary name, while the page promised the flag and the spike "can never
  disagree". Worse than a wrong number: the flag is training data for an anomaly detector,
  and every such row teaches it something false. It now records what happened.

- **On the streaming and exact-on-disk engines of Python, Rust, C# and Java, a column whose
  values are apportioned exactly — `type="text"`, a weighted file column, a weighted pack —
  published NO `anomaly_flag` column at all, so `${{Flag}}` reached the output as its own
  literal text while the in-memory engine rendered it correctly.** Found by the shared case
  written for the entry above. The value and the anomaly draw are both functions of the row
  on that path, so the flag is now computed there like everything else.

<!-- covers: TDC269 -->

- **`if=` on a `<gen>` inside a `<case>` is refused by TDC269.** A case body is several parts
  JOINED into one value, so a condition on one part has no answer to give: if it were false,
  the part would have to become something, and there is no honest candidate. It used to be
  accepted and ignored, so `<gen if="K == p">` inside a case put its value on EVERY row —
  including the ones the condition excluded — from a config `check` had called valid. The
  branch already carries its own condition, `<case if="…">`, which is the question the shape
  does raise; the same reasoning as TDC246 beside it.

<!-- covers: TDC270 -->

- **A second `<env>` or a second `<block>` under `<tdc>` is refused by TDC270.** Both are read
  by taking the FIRST of their kind, so a second one was dropped whole — every sequence it
  declared, every line it laid out — and the run finished looking healthy while half the
  config had produced nothing. `check` called such a document valid. The same silent discard
  TDC014 already refuses for the self-closing spelling, one level up.

<!-- covers: TDC271 -->

- **`percent=` beside `order="sequential"` is refused by TDC271.** Walking the list in order
  gives row `r` element `r mod N` — a rule about POSITION, which leaves no room for a rule
  about SHARE. The engine ignored the percentage outright and said nothing:
  `percent="98,1,1"` over a hundred rows came out 34 / 33 / 33 from a config `check` had
  called valid. Both `type="text"` and `type="file"` walk a list, and both dropped it.

<!-- covers: TDC272 -->

- **`<env local="af">` with a date now warns (TDC272) instead of quietly rendering it in
  English.** The same value is an ERROR on `<gen type="date" local="af">` (TDC153) and was a
  silent downgrade here — an asymmetry the user could not see. Refusing it on `<env>` would
  be wrong: a locale can be a perfectly good source of names and still ship no month names,
  and refusing would forbid the Afrikaans name pack because Afrikaans dates are missing. The
  warning fires only when the format actually reads the locale, so `format="YYYY-MM-DD"`
  stays silent while a missing `format=` does not — the default `L` is a layout the locale
  chooses.

<!-- covers: TDC273, TDC274, TDC275 -->

- **The ARGUMENT of an interpolation filter is checked.** The filter NAME has been checked
  since TDC192 and a mask pattern since TDC199/TDC256; everything after the colon reached
  the renderer unread. The renderer is lenient by design — one bad row must not abort a
  million-row run — so `group:abc`, `group:0`, `compact:1`, `compact:99` and `slice:abc`
  all passed the value through untouched, `slice:5,2` emptied the column, and `trim:junk`
  ignored the argument. Every one of them said nothing. TDC273 names an argument the filter
  cannot use, TDC274 an argument on a filter that reads none, TDC275 a `replace` with
  nothing to look for. Not refused, deliberately: `group` and `compact` with no argument at
  all (both have a documented default), `csv:;` (the delimiter is accepted and ignored on
  purpose), and a negative `slice` index — only a from/to pair of the SAME sign can be
  proven empty, and a refusal has to be a proof.

<!-- covers: TDC276 -->

- **A pinned pack parameter of the wrong width is refused (TDC276) instead of breaking the
  run or the data.** `<gen type="template" value="usa.finance.aba_routing" prefix="12345"/>`
  passed `check` and then aborted with `<at>: index 8 is out of range and no default is
set` — a message naming no file, no line and no code. `tail="678"` passed `check`, said
  nothing at all, and wrote `326784`: six digits, and not a routing number. These packs
  compute a check digit over a FIXED layout, so a wider or narrower part does not shift
  the layout, it breaks it.

  Only reported where the width is a fact read off the pack's own body — an alternation
  whose items are all the same length, a regex with an exact count, a zero-padded range —
  which covers 305 parameters across 173 bundled packs, the whole check-digit family. A
  parameter whose own generator varies in width (a name, a word list) has no proven width
  and stays silent, because a refusal has to be a proof. The reference reads the width off
  the parsed spec and the four ports scan the body; the two were diffed across every
  bundled pack and agree on all 173.

- **A pack parameter that shares a name with another generator's attribute is no longer
  refused.** `<gen type="template" value="common.payment.card.pan" base="4111111111111"/>`
  was answered with `TDC015: <gen> does not read "base" — it belongs to type="running",
type="timeseries"`. The pack declares `<sequence name="base">`, the ENGINE was already
  handing `base=` to it, and only the validator objected — on 39 packs, every one that
  builds a value around a pinned prefix, which is the whole check-digit family (ISBN13,
  IMEI, ICCID, IBAN, EAN13, card PANs…).

  The line between "an attribute the engine reads" and "a parameter the pack may claim"
  is now taken from the engine's own `RESERVED_TEMPLATE_ATTRS` rather than restated in
  the validator, so the two cannot drift apart again. `order=` and `cycle=` are reserved
  and stay refused; everything else goes to the pack-parameter check, which has the
  registry in hand.

  The same mistake printed TWO errors for a name the pack does NOT declare — the
  ownership one, naming the wrong reason, beside the TDC072 that names the right one.
  Now one. Fixing that exposed a second divergence the shared cases had not covered: the
  four ports were skipping the pack-parameter check for the union of EVERY generator's
  attributes, so `points=` on a pack that does not declare it went unreported once the
  ownership check stopped guessing. All five now skip the same twenty wrapper names, and
  three shared cases pin it.

- **A data pack can no longer ship a parameter nobody can set.** A pack's parameters ARE its
  sequence names, and a handful of names are read by the ENGINE off the calling `<gen>`
  first — `local=` is the locale override, `order=`/`case=`/`mask=` are wrappers around
  whatever the pack produces. A `<sequence>` called one of those works fine inside the
  pack and can never be set from outside, so the reference table generated from the pack
  bodies listed a parameter that does not exist.

  34 shipped packs were in that state. `common.internet.email` declared `local`, so the
  documented `local="bob"` chose a LOCALE instead of the address's local part; 32
  street-name packs declared `type`, which cannot even be written twice on one tag; and
  `france.docs.nir` declared `order`. All three were renamed — `user`, `kind`, `serial` —
  and the output of every one of the 34 is byte-identical, because a pack's internal
  sequence name reaches nothing outside the pack. The rename was verified that way before
  it was kept.

  Loading such a pack is now an error in all five implementations, with a shared CLI case
  pinning it, so the state cannot come back.

### Documentation

- **The Python binding page's first example did not run.** It called `to_string()`,
  `iterate()`, `to_array()` and `get_at()` — four names Python does not have, because
  Python spells them `str(data)`, `for row in data`, `data.to_list()` and `data[3]`. The
  capabilities were never missing, only the page. It survived because the documentation
  checker runs the `.tdc` configs in the docs and not the language snippets; a Python test
  now runs every call the page shows, so a rename fails the build. The other four binding
  pages were checked the same way and were already correct.

- **`ink_threshold` was documented backwards, which made the value the page prescribed a
  no-op.** A pixel is ink when it is at or DARKER than the cutoff, so raising it takes in
  faint gray and lowering it keeps only near-black. Measured on the page's own figure:
  `0.3` produces exactly the default's output, `0.8` picks up the gray stroke. The figure
  caption underneath had been right all along.

- **Six behaviours the engine had never written down: the 64-level nesting cap behind
  TDC001; `distribution="zipf"` refusing an `n` above 10 000 000; `missing_as=` being
  reshaped by `mask=` and `case=` like any other value; `local=` working per generator as
  well as per run; the `csv` filter accepting a delimiter it deliberately ignores; and
  what the object API costs — `getAt(index)` is one row's work at any index (2 ms against
  `toArray()`'s 210 ms on 200 000 rows).**

### Fixed

- **`mask=`, `case=`, `missing=`, `repeat=` and `anomaly=` on `<gen type="running">` and
  `<gen type="stat">` are refused (TDC015) instead of accepted and ignored.** Both resolve
  before the formatting layer — they read a column that already exists and publish the
  number as it stands — so all five sat there doing nothing while `check` called the
  config valid. Measured: `mask="x"` turns `33` into `3` on a `number` and leaves `77`
  alone on a `running`.

  Refused rather than implemented, because the answer already exists one step later and
  is better: the interpolation filter runs where the value is PRINTED, so
  `${{Total|mask:x}}` gives `7` today. Implementing the attributes would also have to
  invent a meaning for `repeat=` on a value that is one per row by definition, and for
  `anomaly=` on a running total, which stops being the total the moment it is multiplied.
  Three shared cases pin it, including one that checks the same wrappers still work on a
  plain `number`.

- **`order=` and `cycle=` were presented as attributes of any generator.** They are read by
  the three that have an order to walk — `text`, `file` and `date` — and refused (TDC015)
  everywhere else, which is what the engine has done all along. Checked against ten
  generator types; the pages now say which three.

- **A predicate written where a value belongs — `<result><greater_than>…</greater_than>` —
  passed `check` and then died mid-run with `unknown compute tag <greater_than>`: no code,
  no line, no file.** The four predicates are compute tags, so the unknown-tag check waved
  them through wherever they appeared, and the errors reference had been claiming TDC180
  caught this all along. It does now, in all five, with a hint that shows the `<choose>`
  wrapper. Pinned by a shared case.

- **Four claims in the reference that the engine does not make.** `TDC183` said `<add>` and
  `<subtract>` "take exactly two operands" — only `<divide>` and `<mod>` are binary; the
  other three are variadic, and `<add>` over nothing is `0`. `TDC125` listed three allowed
  children of `<case>`; there are four, and the fourth, `<switch>`, has its own error code
  next to it. The same `row` key across files of different lengths does link them, and
  proportionally — an 8-line file's line 8 pairs with a 4-line file's line 4 — where the
  page said it does not link them at all. And the pool "declare the reference above the
  one that filters" rule is a readability habit, not something the engine enforces:
  swapping the two produces identical output and passes `check`, because the pool tables
  are built before any row is drawn.

- **The error transcripts are checked now.** `docs:examples` runs the examples that pair a
  complete `<tdc>…</tdc>` with their output; a transcript showing an ERROR almost never
  has that shape — the config above it is a fragment, or the block is a terminal session
  — so the error transcripts were the one part of the site nothing checked, and they
  rotted quietly. `docs:diagnostics` reads every diagnostic the documentation quotes and
  matches it, by code and by wording, against messages the engine actually emits: the
  corpus comes from RUNNING all 287 shared diagnostic cases, with the message templates
  read out of the source as a fallback for codes no case covers.

  It found six stale transcripts across the three languages. `TDC014` printed a sentence
  the engine had replaced (`<env> must not be self-closing` for `<env/> cannot be
self-closing — its attributes and children would be ignored`); `TDC101` still showed
  `%` being refused, which stopped being true when `%` became the Euclidean remainder;
  `TDC207` and both `TDC062` lines were a rewrite behind; and one page printed
  `suggestion:` where the engine writes `help:`. It also found a message quoted on the
  pools page with no shared case behind it, so `TDC236` now has one.

- **The catalogue counts are generated, not written.** "108 sets today: `common`, ten
  languages, and 97 countries" was a release behind — the answer had become 109 and 98,
  and it is a sentence nobody thinks to revisit when a country pack lands, because the
  pack does not live anywhere near the page. The build already substituted the version
  this way, for exactly this reason; it now substitutes the counts too, read from
  `data/bundles.json`. The page states no number, it asks for one.

- **The postal-code count on the template page said 48; counting the country packs that
  ship a postal-code address gives 46.** The sentence now names the address names it
  counted (`zip`, `postalCode`, `eircode`, `cep`, `cap`, `cpa`), so the number can be
  reproduced instead of trusted.

- **The performance page said "the figures stand for 0.1.5" while the engine shipped 0.2.0.**
  It now says plainly that the numbers were measured on 0.1.4/0.1.5 and have not been
  re-measured since, and which part of them — the shape, not the absolute seconds — is
  the part to trust.

- **Nine more transcripts re-run and replaced with what the engine prints.** The two `uniq`
  infeasibility messages and the parent-declaration-order error were in retired formats
  (`uniq: …`, `tdc: …`, `Error: …`) that no version prints any more; the
  `--count 5 --seed alt` run on the first-run page, both name runs on the configuration
  page (English and Russian), the seeded Russian surname on the quick-API page and the
  TypeScript object-output block had all drifted with the data packs. The walked date
  axis was documented as ending at `start + count × step`, one step past its last row —
  the line above it, `row i is start + i × step`, had been right all along.

  Each was verified by running its own config, not by editing to taste: a blanket
  substitution of the quick-API surname reached two blocks it should not have, and
  `docs:examples` failed on one of them, which is the whole reason that check exists.

- **The `accumulate=` transcript paired two different draws, so the arithmetic it invited
  you to check did not hold: `792.47` on the left against `459.93` on the right, and
  `792.47 + 325.07` nowhere near the `1277.62` beside it.** A reader who checked it would
  conclude `accumulate` was broken; the engine was fine, the transcript was two runs
  spliced. Re-run as one pair, every subtotal now verifies.

- **The regex page promised that `seed="demo"` alone reproduces its strings.** Two things
  decide a draw — the seed **and the sequence's name** — because each column draws from
  its own derived stream, which is what keeps adding a column from shifting the ones
  beside it. The same pattern under `<sequence name="Phone">` and under
  `<sequence name="V">` gives different values on one seed, so a reader copying a pattern
  off the page and getting different strings was seeing the design, not a bug. The page
  says so now.

- **Parquet: the footer now declares `column_orders`, so the column statistics can actually
  be used.** The min/max bounds were written and correct; the format says a reader must
  ignore them until `FileMetaData.column_orders` declares the sort order, and parquet-mr
  (Spark, Hive, Impala) drops BYTE_ARRAY bounds outright without it. So every row group
  was decoded in full — exactly what the statistics exist to avoid. Nine bytes of footer
  per column, and all five implementations write the same ones: verified byte-identical
  across TypeScript, Python, Rust, C# and Java, and the golden file re-read in pyarrow
  (an independent reader) to confirm the rows, the NULL, the anomaly flags, the decimals
  and the dates all survive.

- **Parquet: `<gen type="http">` with `-o out.parquet` wrote the TEXT rendering under a
  `.parquet` name and exited 0.** An http config can only be prepared asynchronously — the
  service call IS the preparation — and the CLI's async path ignored the file extension
  entirely. The extension now chooses the container on both paths. TypeScript only: the
  four ports call their services synchronously and were already writing Parquet here.
  Checked by generating the same config in all five and comparing bytes.

### Documentation

- **The exact-shares promise now carries the one thing that breaks it: `missing=` on the same
  generator.** The quota is laid over the whole column first and blanks are applied without
  regard to which value a cell holds, so `percent="90,10" missing="0.5"` gives about
  450 / 50 / 500 blank — the RATIO survives, the absolute counts do not. No ordering could
  fix it: exactly 100 `fail` rows AND half the file blank would make `fail` 20% of the
  surviving values, not the 10% asked for. The two requests are inconsistent, so the page
  says which one `missing=` wins.

<!-- covers: abs, round, floor, ceil, trunc, min, max -->

- **`abs`, `round`, `floor`, `ceil`, `trunc`, `min` and `max` in `if=` and `filter=` kept
  the exact answer only up to 2^53.** Arithmetic already carried a whole number as one, so
  `9007199254740993 - 1` was right, but handing that number to `round` — which for a whole
  number is the number itself — pushed it through a double and gave back
  `9007199254740992`. All five implementations agreed on the wrong answer, so no test
  caught it; a shared case now pins the exact one.

### Documentation

- **The whole-number table in the expression reference now lists the rounding and selection
  functions, which stay whole like `+ - *` do, and the `%` caution names the negative
  DIVISOR — `7 % -3` is 1 here and −2 in Python, the one place Euclidean and floored
  disagree that the old text did not cover.**

## [0.2.0] — 2026-08-07

The first release since the expression language, the walked date axis and four new
constructs. One version across npm, PyPI, crates.io, Maven Central and NuGet, and every
item below holds in all five implementations.

### Added

- **The expression language grew from comparisons to a language.** `if=` now takes `%`,
  arithmetic on the row counters (`_count` and `_total` are numbers, not text), function
  calls — `abs`, `ceil`, `floor`, `max`, `min`, `round`, `trunc` — membership (`Country in
[US, CA, MX]`), string predicates and the ternary. `TDC101` shows what is available when
  a name is not.
  <!-- covers: TDC257-TDC261, contains, starts_with, ends_with, lower, is_empty, pow, cbrt, log10 -->

- **`TdcMath` — the transcendentals are computed by TDC rather than by the host.** `sqrt`,
  `exp`, `log`, the trigonometric and hyperbolic functions and their inverses, `erf`,
  `erfc`, `gamma`, `lgamma`, `expm1`, `log1p`, `log2`, `hypot`, `sign`. Every host language
  rounds these slightly differently, and one last-bit difference turns a comparison into a
  different row, so TDC computes them itself and all five agree bit for bit.
  <!-- covers: acos, acosh, asin, asinh, atan, atan2, atanh, cos, cosh, sin, sinh, tan, tanh, degrees, radians, beta, digamma, zeta -->

- **Whole numbers stay whole past 2^53.** The expression language works in a signed 64-bit
  integer domain, so `9007199254740993 == 9007199254740992` is false and their difference
  is 1. On doubles both answers were wrong, and wrong in silence.

- **`<gen type="stat">` — one number for the whole run, on every row.** `op=` is `sum`,
  `mean`, `median`, `min`, `max`, `count` or `stddev`, over a column declared above it.
  "Is this row above average" cannot be asked any other way: the average is not knowable
  until the last row exists, so the statistic has to be a column of its own. It draws
  nothing, so adding one leaves every other column exactly where it was.
  <!-- covers: TDC262 -->

- **A date measured from another date — `of=` and `plus=`.** The interval in almost every
  real record: admitted and discharged, ordered and shipped, issued and expires.
  `plus="3..10d"` draws a fresh gap per row, `plus="7d"` is the same distance every row,
  and both bounds may be negative to measure backwards. The offset reads the source
  column's VALUE, not the text in the cell, so a source rendered as `MMMM D` — which throws
  the year away — still offsets correctly, and a month lands on the last day of February
  rather than 30 days later.
  <!-- covers: TDC264 -->

- **A date range can be WALKED, not only drawn.** `order="sequential"` marches down the
  calendar; `step=` takes one notation (`15m`, `1h30m`, `3mo`); `weekdays="mon..fri"` keeps
  only some days; and with no upper bound the axis grows with the run.
  <!-- covers: TDC247-TDC250 -->

- **`<split>` in the compute layer — a string to a list.** The inverse of `<join>`, and the
  fourth way to get a list. A `repeat=` column arrives at an expression as its joined text;
  until now there was no way to read it back apart, so "sum quantity × price over the items
  of this order" was unwritable.

- **`at()` and lists inside one row.** An expression can reach the n-th element of a list a
  row carries, and the mistakes it used to answer with an empty column — a non-list, a
  negative or fractional index — are now named.

- **`<assert that="…" says="…"/>` — a config that checks its own output.** A statement about
  the whole run, in `<env>` beside `<uniq>` and `<distinct>`. What is worth asserting is the
  property the config does NOT state: you write `percent="70"`, a `parent=` filter and a
  condition stack up, and the share that reaches the file is 42 percent with nothing to say
  so. If the condition holds nothing happens; if not, the run stops with the author's own
  sentence and exit code 1, before a line is written. Every name it reads must be the same
  on every row, or a per-row column would be read at row 0 and the run called verified.
  <!-- covers: TDC265, TDC266 -->

- **`peak_at` on `timeseries` — which row the wave is highest on.** "Warmer in July" is now
  writable; before, the peak sat a quarter period in and could not be moved.
  <!-- covers: TDC252, TDC253 -->

- **Fixtures interpolate.** `${{Name}}` in `<before>`, `<after>` and their siblings expands,
  in the reference as it already did in the four ports.
  <!-- covers: TDC263 -->

- **`check --brief` — one line per diagnostic**, for a tool rather than a person. It also
  made three faults visible that the full report had been hiding.

### Fixed

- **A `uniq` group asked for more rows than its values can make now says so before
  allocating.** The check existed and its message was right, but it ran over the finished
  columns — so two lists of ten values and `count="1000000000"` died in the allocator with a
  heap dump, and `count="5000000000"` with `Invalid array length`. Exactly where the warning
  is worth most, since the alternative is an eight-hour run that was never going to succeed.
  The ceiling is now computed from the specs, before a single column is built, and it only
  ever answers "definitely impossible".

- **An offset from a WALKED source (`order="sequential"`) came out empty, in silence.** A
  walked date returns from a different branch of the builder than a drawn one, and that
  branch was not filling the instant the column keeps beside its text. The safety net closes
  the whole class: the instants are attached only when every applicable row filled one.

- **A conditional `<gen>` drew off the wrong stream and lost its `anomaly_flag` column.**
  TDC246 refuses the flag inside a `<case>`, where it never meant anything.

- **Five silent answers became refusals**, each of which used to produce a column that
  looked fine: a `<mask>` with no pattern (TDC256), `decimals=` alongside
  `include=`/`exclude=`, `repeat=` with `order="sequential"` (where the three engines
  disagreed), a `<gen>` attribute nothing reads (TDC015 now catches it per generator type),
  and a closing tag that does not name the element it opened.
  <!-- covers: TDC254, TDC255, TDC256 -->

- **TDC251 — a `percent` share that asks for less than one whole row.** Ten percent of five
  rows is half a record, the engine rounded it away, and the column read like one nobody had
  written.

- **An invented tag is refused wherever it appears, in one wording**, and `<gen></gen>` is
  the same generator as `<gen/>`.

- **TDC071 names the paths that exist** instead of only saying the one you wrote does not,
  and TDC250 no longer claims a calendar step fixes the weekday — it does not.

- **Three misleading answers found by the Studio agent**: a fixture body that renders
  nothing now says so, `<delimiter_line>` sits between the lines an `each=` produced rather
  than between the elements, and a name that fails to interpolate is reported as the cause
  rather than as a range.

- **The npm package told CommonJS callers a lie the runtime then refused.** `exports` and
  `types` promised type definitions for `require()`, while the module is ESM-only. `attw
--pack` is green on all four resolutions now, and the CJS type IS the message.

### Data

- **The Chinese pack was on the wrong axis** — filed as a locale when its content is a
  country — so nobody could reach it. Now `countries/china` (15 files) and `zh-cn` (4).
- **`uk` (Ukrainian) gains its person and date core**, with masculine and feminine surnames
  and patronymics parallel line for line.
- The person paths ship in ten locales rather than two.

## [0.1.7] — 2026-08-04

### Fixed (Java packaging)

- **The Java library made every consumer download the ANTLR compiler.** Gradle's `antlr`
  plugin quietly puts the code generator on the runtime classpath, so the published POM
  asked for `org.antlr:antlr4` and, behind it, ICU4J — about 34 MB of build tooling to run
  a parser generated at our build time. The executable jar carried the same cargo: 16.68 MB,
  of which 1.49 MB was ours. Now: the POM names `antlr4-runtime` alone, and the jar is
  1.24 MB. The other four implementations were checked and were already clean — each names
  its runtime dependency by hand, which is why only the one with a plugin doing it silently
  went wrong.

### This release changes what a config produces

Two kinds of config come out different from the same `seed`. Neither is a
regression: both were wrong before and are right now. If you compare a fresh run
against a snapshot taken on 0.1.6, expect a diff.

- **Any config with a `percent` inside a `<switch>` branch.** The share was
  apportioned over the whole run and the values that landed on rows belonging to
  another branch were dropped. It is a quota over the branch now, so the values
  and the rows they sit on both move.
- **Any config with `local="ru"`.** The Russian name lists were filled out to the
  scale of the English ones and the feminine forms are derived rather than
  listed, so the names drawn from them differ.

### Added

- **A `<switch>` may be written inside a `<case>`.** A branch can hold a whole second
  lookup, which is what a value that depends on two fields needs — a national id whose
  shape depends on the sex, and for one sex only, on the region. Writing that before took
  one sequence per combination plus an expression to choose between them.

  `<case>` is shared by `<mix>` and `<switch>`, so the nested form works under both: the
  mix decides whether a record is an invoice, the switch decides which tax it names.

  The nested form takes no `name` — it contributes its value to the branch around it and
  nothing can interpolate it, so a name would name nothing (`TDC245`). It partitions only
  the rows of the branch it sits in, and `<default>` covers the rows of THAT BRANCH which
  matched no inner key. A share inside a nested branch is exact, and routes the config to
  the in-memory engine, because a nested branch covers an intersection of two partitions
  that the streaming engines cannot number a row at a time.

### Fixed

- **Python and Rust never validated the body of a `<switch>` branch.** Anything written
  inside `<case>` or `<default>` of a switch went unchecked in those two, so a config the
  reference rejected ran there. Found by making all five agree on the nested form.

### Fixed

- **A percentage inside a `<switch>` branch was a quota over the whole run, not over the
  branch.** A `<mix percent="20,80">` inside `<case is="Male">` handed out its 20% over
  every row and dropped the values that landed on a row belonging to another branch.
  Measured over 100 runs of 10 rows split 5/5: 0, 1 or 2 survivors, and 23 runs with
  none, where the config asked for one man in five. It was not randomness — it was an
  exact share over the wrong denominator, which is worse, because it looks like a
  working feature.

  A branch now draws over the rows that chose it. A branch keyed on a single value gets
  the same subset `parent="Gender.Male"` already gets, so it still streams. A share
  inside a multi-key branch (`is="US|CA|MX"`) or inside `<default>` covers a union of
  subsets, or what every other branch left behind, and neither can be numbered one row at
  a time — those configs are routed to the in-memory engine, where the share is exact.
  Measured on 200,000 rows: 45,000 of an exact 45,000, where it used to read 44,999.

  **This changes output.** Any config with a percentage inside a `<switch>` branch
  produces different bytes from the same seed.

- **`--jobs` could kill a run the same config survived single-threaded.** A worker is
  handed a forced streaming engine and has nowhere to fall back to, so a refusal reached
  while building was fatal there and merely a fallback everywhere else. The engine for
  such a config is now decided before the run starts, where every path sees the same
  answer.

## [0.1.6] — 2026-08-03

### Fixed

- **The Rust crate on crates.io carried no data packs.** 0.1.5 went out without the
  starter set embedded, so `cargo install tdcv2` produced a binary that answered every
  `type="template"` with "no data packs found" — a release that cannot generate a name.
  Nothing in the engine was wrong: the packs live once at the repository root and are
  copied into the crate before packaging, because a published crate has nothing above
  it. npm does that copy in its `prepack` hook; Cargo has no such hook, so the step is
  manual, and it was skipped.

  0.1.5 is yanked from crates.io. This release carries the 489 embedded files, verified
  by unpacking the crate outside the repository, building it cold and running it.

  The four other implementations were unaffected — same version, same bytes, checked
  from their registries — but they are republished at 0.1.6 so one number keeps meaning
  one contract.

### Added

- **`./release-check.sh` — one command that decides whether publishing would be honest.**
  Every existing check reads the working tree; not one of them packages an artefact, so
  all of them were green while the crate above was broken. The one check that would have
  caught it was written after this same bug happened once before, and was wired into
  nothing. It now runs here, along with the version agreement, the five suites, the
  documentation audit and the other three artefacts.

## [0.1.5] — 2026-08-03

### Fixed

- **A running total failed on Rust and worked on the other four.** The router picks an engine
  from the config; the streaming engine then discovers, while building its resolvers, that
  this particular config needs the whole column after all. A running total is the plain case —
  row 900 000 000 IS the sum of everything before it. Four implementations answered that
  refusal by building the run in memory; Rust let it escape, so `tdcv2 ledger.tdc` — the exact
  config on the running-total documentation page — failed there and nowhere else.

  Rust now recovers in its engine dispatch, and the file-writing path removes its half-written
  output before handing the run back to be built the ordinary way. A config that NAMES its
  engine still gets the refusal: `engine="2"` and `mode="stream"` are requests to be told, not
  requests to be helped.

  Python had the recovery in its facade only, and its shared-case harness dispatched for itself
  without it — so the library and the contract harness disagreed about what one config
  produces. Dispatch now lives in one place and both call it.

  Nothing caught this because all three shared running-total cases pinned `mode="memory"`, so
  no case ever reached the router. The new one writes what a reader writes.

- **`uniq` on a number refused for a reason it did not name.** The check blocks five
  attributes — `decimals=`, `distribution=`, `include=`, `exclude=` and `first_zero=` — and
  the message listed four. `first_zero=` is the missing one and the one people reach for, since
  it is how a number gets a fixed width. The reader set it, was refused, and read a list of
  four attributes they had not used. `length=` stays out of the list because it does not
  block: `value="100000..999999"` is already six digits wide.

- **Running off the end of a source named the wrong number.** With
  `order="sequential" cycle="false"`, a run longer than its source stops rather than looping
  back and duplicating rows. But the message printed the row it stopped at as if it were the
  requested size: a config asking for `count="6"` over a four-line file was told "only 4 values
  for 5 rows". It now names the row that ran out, which is true on the streaming path as well —
  that one resolves a row at a time and does not know the run's length there.

- **Rust: `-o` on the streaming engine held the whole run.** The engine produced rows one at
  a time, but every way out of it assembled the complete output as one string, and writing to
  a file then copied that string again. Measured on the published 0.1.4 across four sizes,
  memory grew straight in line with the row count — 9 MB, 57 MB, 266 MB, **1051 MB** from
  10 000 to 2 000 000 rows — where C# stayed at 50 MB throughout and Python at 32 MB. It also
  made Rust's streaming engine slower than its own in-memory one, which is backwards.

  It now renders into the file a row at a time: **4 MB at every size**, from ten thousand rows
  to two million. Nothing about the output changed — the bytes match the previous release, the
  other four implementations, and Rust's own stdout path, all on the same digest.

  This was a known deviation rather than a surprise: a comment in the command line described
  it and the memory preflight was written to be honest about it. The benchmark supplied what
  the comment could not, which is what it costs. That preflight no longer needs the exception.

## [0.1.4] — 2026-08-03

### Fixed

- **One rule for where the packs come from, in all five implementations.** A config that
  lived outside a checkout read Polish names in TypeScript, Rust and C# and was told
  `pl.person.lastName` did not exist in Python and Java — the same config, five
  implementations, two answers. Three different rules were in play: three implementations
  walked up from their own location looking for `data/packs`, two did not look at all, and
  only two honoured `TDCV2_PACKS`.

  All five now ask the same three questions in the same order: `TDCV2_PACKS` if it names a
  folder, then the TDC source checkout this build came from, then the starter set inside the
  package. The middle step no longer settles for any folder called `data/packs` — it has to
  be recognisably this repository — so a folder of yours that shares the name can never be
  picked up by accident. [Installing packs](docs/data-packs/installing-packs.md) states the
  rule; a test in each implementation holds it.

- **`uniq=` and `order=` inside a data pack are refused instead of ignored.** Both describe
  the whole column — which values may repeat across rows, in what order they come out — and
  a pack is asked for one value per row, so it has neither the row count nor the other rows
  to answer with. All five accepted them and did nothing, which costs a pack author more
  time than any error: the file says what they meant and the output does not do it.

  `<distinct>` is untouched. It reads like a sibling of `uniq=` and is not one — it
  constrains fields against each other _within_ one row, which a pack can answer on its own,
  and five shipped full-name packs use it to keep a person's two surnames from matching.

- **A `<mix>` inside a pack's `<sequence>` is refused instead of leaking into the data.**
  A config refuses this with TDC013 — distribution is a construct of its own, declared beside
  the sequences rather than inside one — but a pack body had no such check. The reference was
  the worst of the five here: it emitted the interpolation as eight literal characters, so
  `${{p.m}}` landed in the output and the run looked like it had worked. All five now refuse
  it with the same message.

- **A data pack can no longer reach the network, or the filesystem, in four of five.** A
  pack body may only use generators that produce a value on their own — `text`, `number`,
  `regex`, `advanced_regex`, `symbol`, `date`, `increment`, `decrement`, plus `template`
  inside a `<sequence>`. The reference had always refused the rest by name; the four ports
  had no such check, so a pack containing `<gen type="http">` exited **0 with an empty
  line** — the worst shape a failure can take.

  The check walks the parse tree rather than the built model, so a `<gen>` hidden inside a
  `<mix>` is found too — which the model-walking version would have missed in the ports.

  Two smaller refusals came with it, also missing in the four: a single-`<gen>` body is held
  to the eight primitive types and the message names them, and a `<gen>` with no `type=`
  is told exactly that. All four previously answered the second one with an internal "is
  not ported yet", and C# threw an unhandled exception with a stack trace.

- **Two files claiming one address are refused in all five.** The extension is not part of
  an address, so `thing.txt` and `thing.tdc` in one folder are the same address. The
  reference had always said so; the four ports quietly read the `.txt` and left the other
  file dead weight its author could not see.

### Removed

- **`src="pkg:…"` on the file and pattern generators.** It read a data file out of
  an installed npm package. `node_modules` is npm's folder and nothing outside the
  JavaScript runtime has it, so this was the one `src` form that worked in
  TypeScript and failed in the other four implementations — against the promise
  that one config produces one result everywhere.

  Nothing used it: no data pack, no example, no shared fixture, and the package
  the documentation named as its example was never published. Getting data out of
  someone else's package is what data packs are for, and those work in all five.

  A config that still writes `pkg:@scope/name/file.txt` now treats it as an
  ordinary file name and stops with the usual unreadable-source error, the same
  way the four ports have always answered it.

## [0.1.3] — 2026-08-02

All five implementations released together at one version number.

### Added

- **The quick API now exists in all five implementations.** It was TypeScript-only,
  which is why the npm landing page could show a way of working the other four
  could not: `tdc.person.lastName()` — one call, one value, no config.

  The shape follows what each language can actually do, and only the shape
  differs:

  ```python
  tdc.person.lastName()                      # Python  — attribute access
  ```

  ```csharp
  tdc.person.lastName();                     // C#      — dynamic
  ```

  ```java
  tdc.get("person.lastName");                // Java    — the address as a string
  ```

  ```rust
  tdc.get("person.lastName")?;               // Rust    — the address as a string
  ```

  Java and Rust take the address as a string on purpose. The other shape —
  `tdc.person().last_name()` — needs a generated method per address, and a
  generated surface can only ever cover the packs shipped in the artefact. Most
  packs are downloaded at runtime, so `tdc.lang().ru()` would simply not exist for
  the pack a user had just installed, while `get("ru.person.lastName")` works the
  moment the download finishes.

  Underneath they are one implementation, not five: the same synthesised config,
  the same 512-row batch, the same `#`-derived seed for the batch after it. The
  same seed and address therefore give the same value everywhere.

- **`quick-vectors.json`** — the shared fixture that holds them to it. One of its
  cases deliberately draws 600 values, because everything below 512 comes out of a
  single underlying run: two implementations can agree on all of that while
  disagreeing completely about what happens when the run is exhausted. Generated
  by `npm run fixtures:quick`, checked by `npm run check`, read by all five test
  suites.

- **`DataPacks.addresses()` / `AddressList()` / `addressList()` / `address_list()`**
  — every address the packs can answer to. The quick API needs the whole list to
  say "did you mean", not a yes-or-no about one.

### Fixed

- **Pack parameters worked only in the reference; they work in all five now.** A
  pack whose body declares a named sequence lets a caller override it —
  `<gen type="template" value="common.internet.email" domain="example.test"/>`
  replaces the pack's own `domain` sequence with that constant. TypeScript read
  the pack's declared parameter names and allowed the attribute; Python, Java, C#
  and Rust had no such notion and refused the whole config with `TDC015`, so the
  same `.tdc` file ran in one implementation and failed in four. Nothing in the
  shared fixtures covered it, which is why it survived.

  The override draws nothing, so the rest of the pack body's stream is exactly
  where it would otherwise be — checked by putting a parameterised column and an
  un-parameterised one side by side and comparing all five outputs byte for byte.

- **Two holes in the reference's own check, found while closing the gap.**

  A parameter aimed at a plain LIST pack was accepted in silence:
  `<gen type="template" value="person.lastName" domain="x"/>` did nothing at all
  and said nothing, which is indistinguishable from a typo — the exact failure
  `TDC072` exists to catch. A list has no parameters, and now says so.

  And only ABSOLUTE addresses were checked. A bare `person.lastName` is read
  against the active locale, exactly as the engine reads it, so every
  locale-relative address went unchecked — the same mistake was caught on
  `common.…` and waved through one line later. Both now behave the same way in
  all five, with three shared diagnostic cases and a runtime fixture holding them
  there.

- **The DSL version ceiling was tied to the package version, in one
  implementation only.** `<tdc version="0.1.3">` ran under TypeScript and was
  refused with `TDC005` by Python, Java, C# and Rust — the same config, five
  implementations, two answers. A package version moves for a fixed message or a
  rewritten README; the language does not, so every patch release quietly raised
  the reference's ceiling while the ports stayed where the DSL actually was.

  The two are separate now. The ceiling is `0.1.0` in all five — the current
  dialect — and rises only when the DSL gains something a previous runtime could
  not have understood, in all five at once. Two shared diagnostic cases say so if
  one is forgotten.

- **The Rust crate shipped without any data at all.** It found packs by walking
  up from the build directory looking for `data/packs` — which works in a
  checkout and cannot work in `~/.cargo/registry`, where a published crate has
  nothing above it. Packaged as it stood, `cargo install tdcv2` produced a binary
  that answered every `type="template"` with "no data packs found", while all 32
  test binaries were green: every test runs inside the repository.

  The starter set is compiled into the binary now — the same `common`, `en` and
  USA the other four carry, 489 files, and the crate is 0.5 MB against a 10 MB
  limit. A folder on disk still wins, so a downloaded pack shadows it.

  `rust/scripts/verify-crate.mjs` is the guard: it packages the crate, unpacks it
  OUTSIDE the repository, builds it there, and compares three pack-backed columns
  against the TypeScript reference. No in-repo test can see this class of bug.

### Changed

- **Every package now carries a version and the metadata to publish it.** The C#
  project had no `PackageId`, version, licence or description at all, so there was
  nothing for NuGet to show. Rust was at `0.1.0` and Java at `0.1.0-SNAPSHOT`,
  which Maven Central does not accept.

## [0.1.2] — 2026-08-02

Published to npm and, as the first release there, to PyPI.

### Added

- **The quick API now exists in Python too** — `from tdcv2 import tdc`, then
  `tdc.person.lastName()`. It was TypeScript-only, which made the npm landing
  page show a way of working the PyPI page could not.

  ```python
  from tdcv2 import tdc

  tdc.person.male.firstName()      # Robert
  tdc.country.usa.docs.ssn()       # 699209702
  tdc.person.lastName.many(5)      # five of them
  tdc.gen.number("18..80")         # '66'
  ```

  Not a second implementation of the idea: the same synthesised config, the same
  512-row batch, the same derived seed for the batch after that. So the same seed
  and address give the same value in both, and a test pins six of them plus the
  values either side of the batch boundary — the one place two implementations
  would drift. `seed()` and `locale()` return a new object rather than mutating
  a global, so two tests can hold two seeds at once.

  A missing pack says which pack and how to install it, as TypeScript now does.
  Python decides that structurally — nothing under the first segment, but the
  rest of the address resolves elsewhere — rather than from a table of locale
  codes, so it holds for packs that do not exist yet.

- **`DataPacks.addresses()`** — every address the packs can answer to. The quick
  API needs the whole list to say "did you mean", not a yes-or-no about one.

- **The Python implementation is published to PyPI** as `tdcv2`. Equal version
  numbers mean the same engine: the five are held to one contract by
  `fixtures/cross-language/`, so `tdcv2 0.1.2` from PyPI and `tdcv2 0.1.2` from
  npm produce the same bytes. Verified by running one config through both CLIs
  and comparing the sha256. The numbers need not move in lockstep — a library
  feature in one implementation moves only that one.

### Fixed

- **`tdcv2 --version` in Python reported a hand-written constant.** It was a
  second copy of the number in `pyproject.toml` and agreed with nothing but
  itself, which is the bug the TypeScript smoke test had and shipped with. It
  reads the installed distribution's metadata now, and a test compares the two.

### Changed

- **The Python README is a landing page rather than a checkout guide.** PyPI
  renders it as the project's front page, and it opened with `node
scripts/generate-parsers.mjs` and an editable install — instructions for
  someone who cloned the repository, shown to someone who just ran `pip
install`. Its relative links to `../docs/` would have 404'd on pypi.org as
  well. Checkout instructions are still there, under their own heading at the
  end.
- **Package metadata written for discovery**, matching what npm carries: a
  description that says what the thing does, 25 keywords, trove classifiers, and
  project URLs for the documentation, the source and the changelog.

### Fixed

- **A missing pack now says it is missing, instead of proposing another
  language.** npm ships a starter set — `common`, `en`, `usa` — and the registry
  carries the other hundred-odd, so `tdc.lang.ru.person.lastName()` on a fresh
  install has no `ru` to draw from. It answered `unknown address
"ru.person.lastName" (locale "en"). Did you mean "en.person.lastName"?`, which
  suggests English to someone who asked for Russian and reads like the address
  was a typo. When the leading segment names a real pack that is not reachable,
  the message now names the pack and the command that installs it. A typo inside
  an installed pack still gets the nearest address, as before.

## [0.1.1] — 2026-08-02

### Changed

- **The npm landing page now shows both ways of using TDC.** npm renders the
  README out of the published tarball, so 0.1.0's page could only show what
  0.1.0 shipped with. The page opens on a fork — reach for a value
  (`tdc.person.lastName()`) or describe a dataset (a config) — because these are
  two tools sharing one set of data and a reader has to see both.
- **Package metadata written for discovery.** A description that says what the
  thing does rather than what it is called, and 27 keywords covering the terms
  people actually search: `mock-data`, `fake-data-generator`, `synthetic-data`,
  `deterministic`, `fixtures`, `faker`, and the output formats.

### Fixed

- **A smoke test that was not testing what its name said.** It claimed to check
  `VERSION` against `package.json` and compared it to the literal `'0.1.0'`, so
  it agreed with itself and nothing else: `npm version` moved `package.json`
  while the test stayed green and `tdcv2 --version` reported the old number. It
  reads `package.json` now.

## [0.1.0] — 2026-08-02

First public release, to npm. Everything below shipped in it.

### Fixed

- **The four ports accepted eight attributes on a `<gen>` that the reference
  refuses.** `seed`, `engine`, `version` and `inject` belong to `<env>` or
  `<tdc>`, `uniq` to `<sequence>`, `is` to `<case>`, `on` to `<switch>`, `v` to
  `<tdc>`; each port kept ONE flat union of every attribute name in the language
  and judged a generator against it. The same config was valid in four
  implementations and refused in the fifth. Found by diffing the five lists after
  the fix below; a shared diagnostic case pins it now. Rust also reported the
  attributes of one tag in alphabetical rather than document order — its map is
  sorted — so two bad attributes came back to front.

- **Autocomplete offered less than the validator accepts.** The editor's attribute
  map was a hand-written copy of the validator's and had drifted: `<pool>` was
  missing entirely, `<gen>` was short 34 names, and `<line>`, `<case>`, `<data>`,
  `<mix>` and `<env>` each lacked one or more. Among the missing were `order` and
  `cycle` — the only two attributes the engine gives to `text` and `file` alone —
  so narrowing the list by `type=` had nothing to narrow with, and `<gen
type="text">` and `<gen type="number">` offered nearly the same thing. The map
  is derived from the validator now, and a test compares the two in both
  directions. Reported by the Studio agent, who measured it against a live server.

- **`parent=` on a `<gen>` was accepted and did nothing.** It is read on
  `<sequence>` and `<mix>`; on a `<gen>` nothing read it, so a config that plainly
  said "only build this where `a == A`" produced the value on every row with
  nothing said. Now `TDC015`, with a hint naming the tag that reads it. Deriving
  the completion map turned up a second of the same kind: `percent=` on a
  `<switch>`, which picks its case from `on=` and has no split to describe.

- **`TDC241`: two pools under one name.** The second replaced the first in
  silence, and the only sign was a `TDC193` in the block about a field that "does
  not exist" — the wrong place to look. `<sequence>` has said this since `TDC032`.

- **The ANTLR parser was regenerated on every test run.** `antlr-ng` rewrites
  `src/generated/*.ts` unconditionally — same bytes, new timestamp — and it ran
  from `prebuild`, `pretest` and `pretypecheck`. That made `tsc --incremental`
  re-emit the largest generated files after every run, and made "is `dist` older
  than `src`?" answer yes about a build minutes old. Regeneration is now
  conditional on the grammar's own timestamp (`npm run generate:force` overrides).

### Added

- **`accumulate=` — a running total across a `repeat` list.** A cell holding
  `100, 150, 150` becomes `100, 250, 400`. That is the shape most "I need a running
  total" questions actually have: a receipt's subtotal, the elapsed time of a session,
  the odometer over the legs of a trip.

  ```xml
  <gen type="number" value="150..900" decimals="2" repeat="3" separator=", " accumulate="sum"/>
  ```

  `sum`, `min` and `max`. The accumulation lives inside ONE record, so it costs nothing:
  rows stay independent, and streaming, parallel workers and `getAt` are untouched. The
  arithmetic runs on scaled integers, never floating point, so `19.99 + 0.01` is `20.00`
  in all five implementations. `min` and `max` return an element that already exists, so
  a value drawn as `007` stays `007`; an empty element (from `missing=`) passes over the
  accumulator instead of counting as a zero. `TDC237` when there is no list to
  accumulate, `TDC238` for an operation that is not one of the three.

- **`<gen type="running">` — a total that carries down the column.** An account balance
  after each transaction, a meter that only goes up, the largest load seen so far.

  ```xml
  <sequence name="Op"><gen type="number" value="-400..500"/></sequence>
  <sequence name="Balance"><gen type="running" of="Op" accumulate="sum" base="1000"/></sequence>
  ```

  `of=` names the column to accumulate and `reset=` splits it into segments — one
  balance per account rather than one per run — and both must be declared above the
  total (`TDC240`), the same rule `parent=` has. `base=` is the opening value and joins
  the decimal scale, so an opening `1000.00` widens the whole column to two decimals.
  A running total draws nothing, so adding one leaves every other column where it was.
  `TDC239` when it does not say what or how to accumulate.

  This is the one construct that cannot be computed from a row index, so the streaming
  engines refuse it by name and the router sends the config to the in-memory engine.
  The limit is per config: a run without a running total still streams.

- **`<pool>` — a row can reference a whole record.** A pool is a small table built once
  before the rows; a sequence draws one whole member from it, and the fields are read
  as `${{Ref.field}}`. Two thousand patients seen by thirty doctors, with the doctor's
  first name, last name and room always belonging to the same doctor.

  ```xml
  <pool name="Doctors" count="30">
      <sequence name="lastName"><gen type="template" value="person.lastName"/></sequence>
      <sequence name="room"><gen type="number" value="100..199"/></sequence>
  </pool>

  <sequence name="Seen"><gen type="pool" value="Doctors"/></sequence>
  ```

  A pool is a miniature `<env>`: its body takes the same children the top level takes —
  `<sequence>`, `<mix>`, `<switch>`, `<uniq>`, `<distinct>`, `if=`, `parent=` — with the
  member count in place of the row count. One pick per row per reference, so a first
  name and a last name read in the same row always belong to the same member.

  `filter=` narrows the members a row may draw from, and takes a full expression:
  `filter="clinic == Clinic"`, `filter="price <= Budget"`. It differs from `if=` by
  result — `if=` false leaves the cell empty, `filter=` substitutes a matching member and
  never produces an empty cell.

  **Pools link to each other.** A member of one pool can hold a whole member of
  another declared above it, so a doctor belongs to a clinic and the clinic's own
  fields travel with him: `${{Seen.at.city}}`. And because a reference's fields are
  columns like any other, a `filter=` can name them — a nurse drawn from the clinic
  the row's doctor works at. Declaration order is the whole cycle check: a cycle
  cannot be written down.

  New diagnostics: `TDC222`–`TDC224`, `TDC226`, `TDC229`, `TDC230`, `TDC232`,
  `TDC236` (a pool drawing from a pool below it, or from itself), and the memory
  ceiling `TDC234` (warn over 100,000 members) / `TDC235` (refuse over 1,000,000).
  Documented in its own section, [Pools](webdoc/docs/pools/overview.mdx).
  All five implementations agree on the shared fixtures.

- **A `<sequence>` can compose its own value.** A body that is not all named `<gen>`s
  concatenates its unnamed `<gen>`s and the `<data>` literals between them, in
  declaration order, into `${{Name}}`; a named `<gen>` stays a field beside it. One
  value, so it goes into a card or a Parquet column as it stands — nothing to join at
  the output.

  ```xml
  <sequence name="FullName">
      <gen type="template" value="person.male.firstName"/>
      <data> </data>
      <gen type="template" value="person.lastName"/>
  </sequence>
  ```

  Purely additive: every body this gives a meaning to was `TDC110` before, so no
  config that used to render renders differently. It closes two silent failures — a
  `<data>` inside a `<sequence>` used to be dropped with no diagnostic at all, and
  `${{Name}}` on a body with several gens reached the output as a literal marker.

- **A named `<data>` is a constant field, and the only one that costs no draw.**
  `<data name="source">import-2026</data>` registers `Name.source` on every record.
  The equivalent `<gen type="text" value="import-2026"/>` yields the same value and
  still takes one draw per row, so dropping it into a config someone already uses
  shifts every column declared after it. A shared case pins the difference by
  rendering the same config with and without the constant and expecting identical
  bytes for the columns around it.

- **Rust joins the family, and C# reads drawings.** The Rust crate is now a complete
  implementation — the CLI, all three engines, Parquet, the registry client and
  `<gen type="http">` — held to the same contract as the other four: 111 shared cases,
  109 diagnostics, 47 CLI cases and 6 SHA256-pinned Parquet files. It takes no crate
  dependencies, so PNG, DEFLATE, SHA-256, Thrift and Snappy are written out; HTTPS
  shells out to `curl`, and says how to install it when there is none.

  With it, `<gen type="pattern" src="sketch.png">` — a curve read from a drawing —
  landed in Rust and in C#, which were the two implementations still refusing it. All
  five now read the same PNG or SVG into the same numbers.

- **The pack picker is in all five now.** `tdcv2 pack` on a terminal opened the
  full-screen picker — continent map, search, basket, review — in TypeScript, Python and
  Java, while C# and Rust printed the list. Both have it, drawing the same screens from
  the same registry geography.

  Rust reaches raw input the way Java does, by shelling out to `stty`, because the
  standard library has no API for it and the crate takes no dependencies; C# needs
  neither, since .NET reads a keystroke on its own. It does not decode the whole escape
  sequence on every terminal, though — measured, not assumed: a probe reports `Escape`
  and then `B` for a down arrow where the terminal database is missing — so the picker
  decodes what arrives instead of trusting the runtime, and is navigable either way.

  Verified frame by frame against the reference through a pseudo-terminal: seven
  journeys through the screens, and every drawn screen byte-identical including the
  colours of the map.

### Fixed

- **A run with no seed was not random in the ports, and the message said it was.** The
  reference invents a seed when neither `--seed` nor `<env seed=…>` supplies one, so a
  seedless run is a fresh sample and the seed printed beside it is the way back to that
  sample. C#, Python, Java and Rust left the seed empty instead: every seedless run
  produced the _same_ bytes, while the command line reported

  ```
  no seed specified — using random seed "". Re-run with --seed "" to reproduce this exact output.
  ```

  Two bugs in one sentence — the behaviour differed from the reference, and the advice
  reproduced nothing. All four now invent a seed and use it, shaped like the reference's
  `String(Math.random())` so the value looks the same whichever implementation printed
  it. Each has a test that two seedless runs differ and that the reported seed replays
  the first.

- **A composed value made only of literals was empty on the streaming engines.** A body
  whose every `<gen>` is named, with a bare `<data>` beside them, is composed — the
  literals are its value. Engine 1 said so and engines 2 and 3 returned an empty cell,
  because a streaming composed cell decided "is this row inside the parent's filter?"
  by asking its unnamed parts, and here there are none. A named field is asked instead,
  which draws for exactly the rows the sequence applies to. Two shared cases pin it:
  the value, and the fact that constant does not mean unconditional.

- **A name inside `if=` that names nothing was never caught** (`TDC215`), and it failed in
  both directions at once. `if="Ready"` where nothing is called Ready reads as the literal
  text `"Ready"`, which is not empty, so the branch fired on **every** row; `if="Ready ==
'x'"` equals nothing, so it fired on **none**. Both silently, in `<gen if=>`, `<line
if=>` and `<data if=>` alike, and `tdcv2 check` called the config valid. Nothing lands
  in the output to show for it — unlike a bad `${{…}}`, which at least leaves its marker —
  so the data looks right and the wrong branch was simply always taken.

  The check is positional, because an unknown name is otherwise a feature: `if="Gender ==
Male"` compares against the bare word `Male`, and the documentation is written that way
  throughout. The whole condition, the left of a comparison and anything arithmetic are
  names; the right of a comparison is left alone, since `A == B` is a value comparison when
  B is declared and a bare word when it is not. A dotted root must exist, and where the
  root is a compound the tail must be one of its fields — on a plain sequence the tail is a
  value (`Gender.Male`), which the config cannot be asked about.

- **A run with only warnings no longer reports itself as aborted.** The summary line said
  `aborted: 1 warning` when nothing had been aborted — the config was accepted, the data
  written, the exit code 0. It now says `1 warning`, and keeps `aborted:` for the case
  where something actually stopped.

- **A typo in the VALUE after the dot is now said out loud** (`TDC216`), where the config
  says outright what a sequence produces. `if="Gender.Mail"` makes a branch nothing can
  ever take, and nothing said so.

  Narrow on purpose. It applies only to a body that is one unnamed `<gen type="text"
value="a,b,c">` with no `case=`, `mask=` or `repeat=` — because those rewrite the value
  before the comparison sees it (`case="upper"` turns `Male` into `MALE`, `mask="xxxx"`
  turns `Female` into `Fema`), and a check against the written word would then be wrong in
  both directions at once. 13 of 615 text generators in the corpus carry one, and those are
  simply left alone.

  A **warning**, not an error, and the corpus decided that: a test in this repo narrows a
  list to `value="Man" percent="100"` on purpose and keeps the branch for `Woman`. That
  config works, so refusing it would be wrong — but the dead branch is still worth saying.

- **A conditional `<gen>`'s own `if=` was only checked by the reference.** All four ports
  walked past it, so an unsupported operator there was silent in everything but
  TypeScript.

- **A dotted reference was only checked up to the dot.** `${{Typo}}` was caught;
  `${{Person.frstName}}`, where `Person` exists and the field does not, reached the
  output verbatim — the exact failure `TDC193` was written to stop, and the more likely
  typo of the two, since the sequence name is right there in `<env>` while the field
  names are the ones you invent yourself. The whole reference is now checked, and the
  message names the field and lists the ones that do exist. A `<mix>`, a `<switch>` and
  a built-in have no fields at all, so any dot on one is refused.

  Found from the studio side, and the fix had a trap in it: the constant field added by
  a named `<data>` was registered nowhere, so comparing the full name would have raised
  a **false** error on a feature that shipped days earlier. Constants are registered
  first, and a shared case pins the half that must never fire.

  The four ports had been stricter than the reference here all along — nothing in the
  shared corpus had ever exercised the difference.

- **`parent=` on a compound sequence is refused before the run** (`TDC214`). It used to
  pass `tdcv2 check` and then die mid-generation with "unknown parent", naming a
  sequence declared right above. A parent selects rows by the value it produced, and a
  compound is a group of fields that produces none — so the message now says that
  instead of sending the reader after a name that is not the problem.

- **`<switch on="Seq.field">` blamed the sequence for a bad field.** `TDC134` now names
  the field, and lists the ones the sequence has.

- **The reference let two mistakes through that every port caught.** A drawing named
  by `src=` was never checked for existence, so a missing picture surfaced on row one
  of the run rather than at `check` time; and a `<gen type="file">` with `row=` but no
  `src=` reported only the missing `src`, hiding the missing `column` until the next
  run. Both are shared cases now, so the five cannot drift apart there again.

- **The ports underlined one character where the reference underlines the whole
  mistake.** Java, Python, C# and Rust printed a single `^` at the start column; they
  now cover the value inside its quotes, or the element with its children, exactly as
  the reference does on all 115 carets the shared fixtures produce.

- **CLI: piped stdout silently dropped most of the data.** `tdcv2 big.tdc | gzip`
  produced ~36% of the rows and still exited 0, because `fs.writeSync` short-writes
  to a non-blocking pipe and the return value was discarded. Every write to a
  caller-supplied descriptor now loops until fully drained (`src/output/write-all.ts`).
- **`uniq` refused satisfiable configs** and reported an invented, count-dependent
  capacity. It now redraws an unlucky sample (only where it previously threw, so
  working configs are unchanged) and, for quota-fixed draws, explains that the share
  is the limit. See `docs/decisions/2026-07-23-uniq-redraw.md`.
- **`uniq` + `percent` could hang.** The swap-repair copied its tally map on every
  candidate swap (cubic in the row count); 19,000 rows never finished. Now four
  in-place deltas — 278s → 2s, output byte-identical.

### Changed

- **`TDC110` is retired.** The body it complained about — an unnamed `<gen>` beside a
  named one — is the one people were trying to write, and now composes. The row stays
  in the errors table marked retired so the code is never reused for something else.
- **A `<data>` inside a `<sequence>` reads `name` and `comment` only.** Anything else,
  a `type=` above all, is `TDC015` rather than silently dropped; an output type belongs
  on the `<data>` in the `<line>`, where the column is actually emitted.
- **Validation is strict: config errors stop the run.** `TDC010`, `TDC015`, `TDC031`,
  `TDC124`, `TDC125`, `TDC194`, `TDC202` were warnings that let generation proceed with
  silently-wrong output; they are now errors. The only non-fatal diagnostics left are
  `TDC136` (a skippable malformed `<map>` row) and `TDC200` (a memory advisory). See
  `docs/decisions/2026-07-23-validation-is-strict.md`.
- **`TDC015` now catches a real attribute on the wrong generator** (e.g. `min`/`max` on
  a plain number, `range` on a number, `order` on a range-based type), and the two
  pack-less builtin templates (`person.b_day`, `date.range`).

#### Documentation

- Completed the error-code reference (15 previously-undocumented codes, a `<compute>`
  section, second meanings of `TDC072`/`TDC098`) and fixed examples that were broken or
  contradicted the engine (`usa.card.visa`, misplaced `<before>`, the `pair` and
  `TDC004` examples, the missing-data drop count).
- Fixed the determinism page: added the per-engine caveat and corrected the false
  "prefix" claim for weighted `template` packs.
- Russian docs: stopped the page that told users `location.country` errors under `ru`
  (it works), localized eight examples that showed Cyrillic from `en` configs, fixed the
  SQL-escaping example and stale weighted-pack numbers, and added `i18n/ru/code.json` so
  the site chrome renders in Russian.
- Added `docs/decisions/` (recorded engineering decisions) and `DEPENDENCIES.md`.

- Added a unified project gap audit and active roadmap, superseding the
  completed practical development plan.
- Added a current practical development plan that prioritizes external
  file/CSV data sources, row-linked data, data packs, CLI usability, scenario
  docs, streaming proof, and cross-language fixtures.
- Synced the Russian library API reference with the current direct-generator
  facade, including global preset domains, country document helpers, and
  business/tax/bank helper groups.
- Added a dedicated Russian direct preset route reference that maps every
  public `tdc.gen.*` helper route to its preset registry path.
- Documented the direct preset route metadata maintenance workflow so new
  preset registry paths stay synchronized with `tdc.gen.*` helpers.

#### TypeScript library internals

- Memory preflight can now distinguish materialized text output from streaming
  output, and the CLI uses the streaming estimate.
- Split direct generator facade types and preset-domain builders into
  `src/lib/direct/*`, keeping the public `tdc.gen.*` API unchanged while
  reducing `gen.ts` orchestration complexity.
- Direct preset facade builders now generate their nested helper trees from
  route metadata instead of maintaining separate manual object literals.
- Direct preset route metadata now lives in `src/lib/direct/preset-routes.ts`,
  separate from facade tree construction.
- Exposed internal direct preset route metadata for `tdc.gen.*` helper
  synchronization, including route names, preset paths, and explicit default
  attrs.

### Added

#### TypeScript generators

- Added a shared data-source resolver for file-backed generators, including
  config-relative paths, `dataPaths`, `@data/...` aliases, and
  `pkg:package/path` package lookups.
- CSV-backed `<gen type="file">` now supports row-linked fields via
  `row="key"` in sequence context, preserving coherent multi-column records
  across compound or separate sequences.
- `<gen type="file">` now supports CSV column sources via `column`, optional
  `header`, and optional `delimiter`, while keeping the existing text-list mode
  unchanged.

#### Russian user documentation

- Added a streaming and large-output guide covering `toString()`,
  `toIterator()`, `toStream()`, `writeFile()`, CLI output, object output, and
  `preflight({ output: "streaming" })`.
- Added scenario-driven recipe documentation for CSV customers, SQL inserts,
  external lists, CSV columns with row links, and direct generator usage.
- Added a CLI guide covering package installation, `tdc <input.tdc>`, output
  files, `--data-path`, and exit codes.
- Added a data-source resolver guide and documented `baseDir`, `dataPaths`,
  `@data/...`, and `pkg:...` file source forms.
- Documented row-linked CSV file generation with the new `row` attribute.
- Documented CSV-column usage for `<gen type="file">`, including the new
  `column`, `header`, and `delimiter` attributes.

#### TypeScript test coverage

- Added shared cross-language determinism fixtures for PRNG, Hamilton
  distribution, and byte-exact runtime rendering, plus TypeScript coverage that
  reads the implementation-neutral fixture files directly.
- Added large-output streaming proof coverage for materialized vs streaming
  memory estimates, lazy `toIterator()` chunks, `toStream()`, and `writeFile()`
  using the iterator path.
- Added a documentation smoke test that extracts XML configs from Russian
  recipe pages and renders them through the public `TDC` facade.
- Added CLI coverage for npm-bin symlink detection, `--data-path`, `--name=value`
  options, and stricter argument errors.
- Added sequence, renderer, and validator coverage for row-linked CSV-backed
  `<gen type="file">` fields.
- Added generator, renderer, sequence, and validator coverage for CSV-backed
  `<gen type="file">` sources.
- Added public direct preset helper smoke coverage that resolves every
  `tdc.gen.*` helper from route metadata and invokes the real facade.
- Added a documentation guard that keeps the direct preset route reference
  aligned with `DIRECT_PRESET_ROUTES`.
- Added a type-level guard that verifies every direct preset metadata route is
  present on the public `TdcGenFacade` type.
- Added public direct-generator API type smoke tests that import from the
  package entrypoint and verify exported facade, attribute, and generator
  alias types.
- Added direct preset facade guard tests to keep helper methods synchronized
  with the preset registry and explicit attr-forwarding behavior.
- Added preset registry integrity guard tests for path/source-map alignment,
  public resolver sync, registry path naming, and default preset callability.

#### TypeScript library API — object output and direct generators

- `TDC` now supports object output via `toArray()`, `iterate()`, and
  `getAt(index)`, exposing materialized `<sequence>` values as plain
  JavaScript records while ignoring text-output wrappers.
- `TDC.toStream()` now exposes text output as a Node.js `Readable` stream for
  `tdc.toStream().pipe(...)` workflows.
- Simple sequences become scalar object properties, compound sequences become
  nested objects, and parent-filtered sequences use `undefined` on rows where
  the value does not apply.
- Added `createGen({ seed, locale, now })`, a faker-like direct generator
  facade for small one-off values without a DSL document.
- Added the ready-to-use `gen` facade plus direct helpers such as
  `gen.num(...)`, `gen.person.firstName(...)`, `gen.woman.firstName()`,
  `gen.internet.email(...)`, `gen.id.uuid()`, `gen.regex(...)`, and
  `gen.date(...)`.
- Added the lowercase `tdc` facade so callers can use the intended
  `tdc.gen.*` style and create seeded facades with `tdc.createGen(...)`.
- Direct generator facades now support `withSeed(seed)` and
  `forRecord(scope, index)` for independent, reproducible one-off values
  without advancing the parent facade's PRNG state.
- Direct generator facades now expose common global preset domains directly:
  `phone.*`, `finance.*`, `payment.cardPan`, `product.*`, `book.*`,
  `periodical.issn`, `device.*`, `logistics.containerIso6346`,
  `security.*`, `vehicle.vin`, `system.semver`, `git.sha`, and `docs.mrz.*`.
- Direct generator facades now expose country-specific preset domains directly:
  `docs.<country>.*`, `tax.<country>.*`, `bank.ru.*`, and
  `finance.us.abaRouting`, using camelCase method names for snake_case preset
  paths.
- Direct `preset(...)` calls and their helper aliases now validate preset
  attributes before generation and report the same errors as the DSL validator.
- Russian user docs now include a library API page covering text output,
  object output, and direct generator calls.

#### DSL runtime — preset generators

- `<gen type="preset" value="..."/>` adds a separate algorithmic generator
  layer for common reusable identifiers and safe synthetic technical values.
- Initial preset paths: `id.uuid`, `id.ulid`, `id.nanoid`, `id.object_id`,
  `internet.email`, `internet.username`, `internet.domain`, `internet.ipv4`,
  `internet.ipv6`, `internet.mac`, `system.semver`, and `git.sha`.
- Structured preset paths now include `tax.br.cpf`, `tax.br.cnpj`,
  `docs.es.dni`, `docs.es.nie`, and `vehicle.vin`, including check
  digit/letter generation.
- Country preset coverage now includes `docs.us.ssn`, `tax.us.ein`,
  `docs.ca.sin`, `docs.pl.pesel`, `tax.pl.nip`, `docs.ru.snils`,
  `tax.ru.inn_org`, `tax.ru.inn_person`, and `docs.uk.nino`.
- Americas business/tax preset coverage now includes `tax.us.itin`,
  `finance.us.aba_routing`, `tax.ca.bn`, `tax.ca.program_account`,
  `tax.mx.rfc`, `tax.mx.rfc_person`, and `tax.mx.rfc_org`.
- Latin America preset coverage now includes `docs.ar.dni`, `tax.ar.cuit`,
  `tax.ar.cuil`, `docs.cl.run`, `tax.cl.rut`, `docs.co.cc`, and
  `tax.co.nit`.
- Latin America preset coverage now also includes `docs.pe.dni`, `tax.pe.ruc`,
  `docs.uy.ci`, `tax.uy.rut`, `docs.py.ci`, and `tax.py.ruc`.
- Latin America preset coverage now adds Ecuador, Venezuela, Dominican
  Republic, Costa Rica, Panama, Guatemala, El Salvador, Bolivia, Honduras, and
  Nicaragua country presets, including checksum-backed EC/VE/DO/SV generators
  and structural Central America document/tax formats.
- Russian business/finance preset coverage now includes `tax.ru.ogrn`,
  `tax.ru.ogrnip`, `tax.ru.kpp`, `bank.ru.bik`, `bank.ru.account`, and
  `bank.ru.correspondent_account`.
- EU business/tax preset coverage now includes `tax.eu.vat`, `tax.de.vat`,
  `tax.fr.siren`, `tax.fr.vat`, `tax.it.vat`, `tax.es.cif`, `tax.es.vat`,
  and `tax.pl.vat`.
- `tax.eu.vat` now covers all current EU VAT prefixes (`AT`, `BE`, `BG`,
  `CY`, `CZ`, `DE`, `DK`, `EE`, `EL`, `ES`, `FI`, `FR`, `HR`, `HU`, `IE`,
  `IT`, `LT`, `LU`, `LV`, `MT`, `NL`, `PL`, `PT`, `RO`, `SE`, `SI`, `SK`)
  with matching country-specific `tax.xx.vat` paths.
- Global standards preset coverage now includes `finance.iban`, `finance.bic`,
  `payment.card.pan`, `product.ean13`, `product.upc_a`, `product.gtin14`,
  `book.isbn10`, `book.isbn13`, `periodical.issn`, `device.imei`,
  `device.iccid`, `logistics.container_iso6346`, `docs.mrz.passport_td3`,
  and `docs.mrz.id_td1`.
- Utility preset coverage now includes `internet.slug`, `internet.url`,
  `phone.e164`, country phone aliases, `security.api_key`, `security.otp`,
  `security.totp_secret`, `security.jwt`, and hash-shaped security values.
- Presets work both inside `<sequence>` and inline inside `<line>`.
- `internet.email` defaults to safe synthetic domains and supports an explicit
  `domain` override; `id.nanoid`, `internet.username`, and `internet.email`
  support bounded `length`.
- `tax.br.cpf` and `tax.br.cnpj` support `format="raw|formatted"`;
  `docs.es.nie` supports `prefix="X|Y|Z"`.
- New country preset attrs include `format="raw|formatted"` for maskable IDs,
  `prefix` for SIN/NINO/EIN/NIE, `suffix` for NINO, `sex` for PESEL, and
  `tax_office` for Russian INN generators.
- Russian business/finance preset attrs include `year`, `reason`, `serial`,
  `region`, `rkc`, `participant`, `bik`, and `currency`.
- EU business/tax preset attrs include `country`, `siren`, and `entity`.
- Americas business/tax preset attrs include `group`, `bn`, `program`,
  `reference`, `kind`, and `date`.
- Utility preset attrs include `scheme`, `path`, `algorithm`, and phone
  `format="e164|raw|formatted"`.
- Latin America preset attrs include `dni`, `body`, `branch`, and `kind`, plus
  reused `prefix`, `length`, and `format`.
- Expanded Latin America preset attrs include `ci`, `establishment`,
  `province`, `class`, and `suffix` for country-specific structures.
- Validator diagnostics now cover missing, unknown, and malformed preset
  declarations, including typo suggestions for known preset paths.
- Russian user docs now include a dedicated `presets.md` reference page.

#### DSL runtime — Unicode alphabets

- `<gen type="symbol" alphabet="..." length="..."/>` now generates
  fixed-length Unicode strings from named alphabets.
- Initial named alphabets include Latin, ASCII/fullwidth digits, Russian
  Cyrillic with `Ё/ё`, Greek, Hebrew, Arabic, Japanese Hiragana/Katakana,
  basic CJK unified ideographs, and roman numeral letters.
- `type="regex"` and `type="advanced_regex"` now support named alphabet
  escapes such as `\a{kana.hiragana}` and `\a{cyrillic.ru.letters}`, both as
  standalone atoms and inside character classes.
- Regex character-class ranges already work for BMP Unicode ranges such as
  `[а-я]`, `[א-ת]`, and `[ぁ-ゖ]`; named alphabets are now the recommended
  user-facing syntax when the set needs stable documentation or extra symbols.
- Shared preset character helpers now pick by Unicode code point rather than
  UTF-16 code unit, so non-BMP alphabets are not split into surrogate halves.
- Russian user docs now describe `type="symbol"`, the `alphabet` attribute,
  and the shared named-alphabet syntax for regex generators.

#### DSL runtime — date generator

- Added a portable TDC date runtime with strict date/datetime parsing, UTC
  calendar arithmetic, `en`/`ru` locale data, and Moment-like output tokens
  without depending on moment.js.
- Added `<gen type="date" .../>` for random date ranges, datetime ranges,
  fixed `today` / `now` values, and `birth` mode with `oldest` / `youngest`
  age bounds.
- Date generation supports `value="START..END"`, `range="START..END"`,
  `from="..." to="..."`, `precision="day|second|millisecond"`, and
  `format` tokens such as `YYYY-MM-DD`, `DD.MM.YYYY`, `L`, `LL`, and
  `YYYY-MM-DDTHH:mm:ss.SSS`.
- Legacy templates `person.b_day` and `date.range` now use the new TDC date
  runtime internally while keeping their public template paths.
- Date validation now catches calendar-invalid dates such as `2024.02.30`,
  malformed ranges, invalid age bounds, unknown date locales, bad precision
  values, and unterminated format literals.
- Removed the TypeScript implementation's runtime dependency on moment.js.

### Changed

#### TypeScript internals — preset module layout

- Preset implementation is now split by domain under `typescript/src/presets`:
  technical/global helpers, global standards, country packages, shared utility
  functions, and thin registry aggregators. Public `<gen type="preset">` paths
  are unchanged.

#### DSL runtime — advanced regex generator

- `<gen type="advanced_regex" value="..."/>` adds a separate experimental
  generator track without changing the stable `type="regex"` behavior.
- Advanced Regex supports the finite regex subset plus TDC weighted-choice
  syntax such as `(?%{70:RU;20:US;10:DE})`.
- Weighted-choice branches are recursive advanced-regex patterns, so nested
  weighted choices such as `(?%{50:A(?%{80:X;20:Y});50:B})` materialize exact
  percentages inside the subset that reached the branch.
- Weighted choices are supported only in sequence contexts, where a known
  `count` allows Hamilton-exact distribution and deterministic shuffle. Inline
  `advanced_regex` is accepted only when it contains no weighted choices.
- Russian user docs and vision notes now document the Advanced Regex track,
  sequence-only percent semantics, and the planned path toward named captures
  and conditionals.
- Advanced Regex tests now cover the finite-regex core, capture/backreference
  links, nested weighted choices, parent-filtered subsets, switch-case subsets,
  malformed patterns, and user-facing validation diagnostics.

#### DSL runtime — finite regex generator

- `<gen type="regex" value="..."/>` now generates strings from a finite,
  AST-parsed regex subset without external runtime dependencies.
- Supported regex constructs include literals, escaped literals, character
  classes, shorthand classes (`\d`, `\w`, `\s` and inverse forms), dot
  wildcard, alternation, capturing and non-capturing groups, bounded
  quantifiers (`?`, `{n}`, `{n,m}`), and backreferences to already generated
  groups.
- Unbounded constructs (`*`, `+`, `{n,}`), lookarounds, named captures,
  conditional groups, multiline escapes, and Unicode property classes are
  rejected by validation.
- `<tdc regex_max_length="N">` defines the global regex safety limit; local
  `<gen type="regex" regex_max_length="N"/>` overrides it per generator. The
  default limit is `32`.
- Regex generators work in sequences, compound sequence fields, switch cases,
  and inline `<line>` rendering.
- Russian user docs and vision notes now describe the finite-regex contract
  and implementation plan.
- Russian user docs now include a dedicated finite regex language reference
  page alongside the Advanced Regex reference.
- The Advanced Regex reference now explains the difference from ordinary
  `regex`, sequence-only weighted-choice semantics, parent-filter behavior,
  and practical examples.

#### DSL runtime — extended number generators

- `<gen type="number" length="N" [first_zero="true|false"]/>` now
  generates fixed-length digit strings without requiring a numeric
  range, so very large numeric-looking identifiers are generated as
  text instead of JavaScript numbers.
- `<gen type="number"/>` now defaults to one random digit, and
  `<gen type="number" value="bit"/>` generates `0`/`1`.
- Numeric ranges preserve width when the bounds encode leading zeros,
  e.g. `value="0000..9999"` can emit `0034`.
- Numeric ranges now use `MIN..MAX` as their only range separator,
  including negative bounds, e.g. `value="-500..-200"`.
- `length` now supports ranges and grouped distributions such as
  `length="2-10"` and `length="2,10-12" percent="85,15"`.
- `<gen type="number" value="[MIN..MAX],[MIN..MAX]"/>` now supports
  multi-range selection. The generator chooses a declared range
  uniformly, then chooses a value uniformly inside that range.
- Number validation now accepts length-only mode, validates multi-range
  syntax, and rejects the pre-release `value="MIN-MAX"` spelling.
- Russian user docs now describe number digit-string mode and
  multi-range mode.

#### DSL runtime — document version compatibility

- `<tdc version="...">` and short `<tdc v="...">` now declare the DSL
  version required by a config file.
- The validator rejects documents whose declared version is newer than
  the current TypeScript runtime version, preventing old binaries from
  silently processing newer DSL dialects.
- Invalid version strings and documents that declare both `version` and
  `v` now produce stable validator diagnostics.
- Russian user docs now describe root document version compatibility.

#### DSL runtime — presentation switch/case

- `<switch>` / `<case>` now works inside `<line>` and nested inside
  `<case>`, choosing exactly distributed cases with the same percent-mask
  and Hamilton logic as `type="text"`.
- `<switch>` / `<case>` now also works as a scalar `<sequence>` source.
  Sequence cases can compose values from `<data>`, `<gen>`, and nested
  `<switch>` blocks; `parent` filters are applied before switch
  percentages.
- Nested switch percentages inside sequence cases are computed against
  the subset that selected the parent case.
- Switch cases can contain `<data>`, inline `<gen>`, and nested
  `<switch>` blocks.
- Validator diagnostics now cover empty switches and invalid switch
  percent masks, plus ambiguous sequence roots that mix direct `<gen>`
  and `<switch>`.
- Russian user docs now include `<switch>` and `<case>`.

#### DSL runtime — inline numeric generators

- Inline `<gen>` inside `<line>` now supports `type="number"`,
  `type="increment"`, and `type="decrement"` in addition to `file` and
  `template`.
- Inline counter generators keep independent per-tag state and advance
  only when their own `<gen>` is actually rendered.
- `number` generator range parsing now supports negative lower bounds
  such as `value="-5..5"`, matching the documented syntax.

#### DSL runtime — paired data and percent masks

- `<data pair="X">...</data pair="X">` now supports literal nested
  `</data>` text inside raw data blocks. Pair values are checked for
  duplicate use and mismatched close tags are reported as parser
  diagnostics.
- `percent` on `<gen type="text">` now accepts the short mask forms
  from the vision docs: `42`, `,58`, `,10,10`, `,,25,,`, and trailing
  masks such as `46,`. Empty positions split the remaining percentage
  equally before Hamilton distribution runs.
- User documentation, playground notes, and grammar notes were updated
  to describe the implemented behavior.

#### Phase 6, Weeks 13-16 — TDC class + CLI + 0.1.0 version bump

- `typescript/src/lib/tdc.ts` — `TDC` class facade described in
  `docs/vision/17-library-api.md`. Constructor takes either
  `configFile` or `configString` plus optional `seed`/`count`/
  `locale`/`now` overrides; terminal methods are `toString()`,
  `writeFile(path)`, and `toIterator()` (generator yielding one row
  per line). Eager parsing, lazy rendering, reusable per-instance.
- `typescript/src/cli/main.ts` — minimal CLI (`tdc <input.xml>
[--seed ...] [--count ...] [--locale ...] [-o <out>]`), wired via
  `package.json` `bin` so `npm install` gives users the `tdc`
  command. Exits 0 on success, 2 on usage error, 1 on runtime error.
- `package.json` version bumped to 0.1.0 (the first publishable
  shape). `VERSION` constant in `src/index.ts` kept in sync.
- Public API re-exports `TDC`, `TdcOptions`, `evaluateIf`, and the
  number/increment/decrement generators alongside prior phases.

#### Phase 5, Weeks 11-12 — Expressions, number, counters

- `typescript/src/expr/evaluate.ts` — `evaluateIf(expr, registry,
iteration)` parses `if`-attribute expressions once (caches by
  source), then walks the AST per iteration. Supports `==`, `!=`,
  `<`, `>`, `<=`, `>=`, `&&`, `||`, `!`, and the arithmetic
  operators. Unknown identifiers are treated as bare string literals
  so `if="Gender == Male"` works without quoting.
- `jsep` 1.x added as a runtime dependency — minimal parser, no
  transitive deps.
- `typescript/src/generators/number.ts` — `<gen type="number"
value="MIN..MAX" [length="N"] [first_zero="true|false"]/>`, uniform
  integer with optional zero-padding and first-digit-non-zero retry.
- `typescript/src/generators/counter.ts` — `<gen type="increment"
[value="N"] [step="M"]/>` and `<gen type="decrement" ...>`.
  Seed-independent (positional), so counters advance for every row
  regardless of `if` filters.
- Processor gates `<line if="...">` and `<gen if="..."/>` on the
  result of the expression; filtered lines don't emit and their
  between-line delimiters don't emit either.
- Sequence engine dispatches `number`, `increment`, and `decrement`
  types alongside text / file / template.
- `fixtures/tdc_conditional_demo.xml` — 20 rows, age gate at 18,
  counter-backed UID column with visible gaps where the filter
  rejected a row.

#### Phase 4, Weeks 9-10 — Sequence engine with parent-child dependency

- `typescript/src/sequence/` — types, extraction, and build of
  `<sequence>` declarations inside `<env>`. `parent="Name.Value"`
  dot-notation restricts a child sequence to rows where the parent
  produced the literal value; bare `parent="Name"` applies to rows
  where the parent produced any value. Percentages inside child
  `<gen>` evaluate over the constrained subset.
- `buildSequences()` seeds the registry with the built-in `_count`
  (1-based iteration index) and processes user sequences in
  declaration order; unresolved parents throw with a clear message.
- Processor integration: `extractSequenceSpecs` + `buildSequences`
  run immediately after env-config extraction and before the main
  render loop. Interpolation of `${{SequenceName}}` references is
  served from the same registry. Filtered-out rows interpolate to
  the empty string.
- `fixtures/tdc_sequence_demo.xml` — Gender 42/58, ProstateIssue
  (Male only, 20/80), BreastIssue (Female only, 15/85). Baseline
  locks in exact per-value counts within each subset and the
  "opposite column empty" contract.

#### Phase 3, Weeks 7-8 — End-to-end MVP

- `typescript/src/templates/` — stock locale data and path resolver.
  Data is the verbatim 17 string arrays from the 2022-2024 prototype's
  `Templates.ts`, exported to `/data/templates.json`. Resolver maps
  dotted paths (`person.male.firstName`, `person.female.diagnosis`,
  `person.gender`, `location.country`, `person.b_day`, `date.range`)
  to per-cell value factories; matches the prototype's list-combination
  semantics (`*.lastName` concatenates with `*_common_last_name`,
  `*.diagnosis` concatenates with `*_common_diagnosis`).
- `typescript/src/generators/date.ts` — `person.b_day` and `date.range`
  template sources using `moment.js` for format-string fidelity with
  the prototype. Registered into the template resolver at module load.
- `typescript/src/processor/` — the render pipeline.
  - `walk.ts` exposes typed helpers over the ANTLR parse tree
    (`elementKind`, `extractAttrs` with quote stripping,
    `extractDataText`, `findChildElement`).
  - `render.ts` is the main entry point: extracts `<env>` config
    (`count`, `seed`, `inject`, `local`), materializes fixture blocks
    (`<before>`, `<after>`, `<before_block>`, `<after_block>`,
    `<delimiter_block>`, `<before_line>`, `<after_line>`,
    `<delimiter_line>`), iterates over `<block>`'s lines for each of
    `count` cards, dispatches `<gen type="...">` to the appropriate
    source (`template` via resolver, `file` via `fileUniform`), and
    applies inject-configurable interpolation for `${{_count}}`.
    Newline placement and ordering match the prototype exactly.
- `fixtures/expected-tdc_*.out` — byte-exact reference outputs for the
  five canonical fixtures, captured from the prototype with a fixed
  `now = 2026-04-23T12:00:00Z`. These are the cross-language
  bit-identical contract the Python and Java implementations must
  honour.
- `moment` added as a runtime dependency (temporary — swap to `Intl` /
  `Temporal` tracked for post-v1 when a conscious break of byte
  compatibility is acceptable).
- Coverage after Phase 3: 117/117 tests green, 98.77% statements,
  84.81% branches, 100% functions.

#### Phase 2, Weeks 4-6 — PRNG, distribution, and first generators

- `typescript/src/prng/` — deterministic pseudo-random number generator.
  - `cyrb128(seed)` hashes the seed string into four 32-bit unsigned
    integers; `sfc32(a,b,c,d)` turns that state into a zero-arg
    `() => number` producing floats in `[0, 1)`. `createPrng(seed)`
    composes the two. Algorithm ported verbatim from the 2022-2024
    prototype; test file locks six seeds × ten values as GOLDEN_VECTORS
    so backwards compatibility is a single commit away from being
    detected.
  - `randomInt(prng, min, max)`, `randomPick(prng, arr)`, and
    `shuffle(prng, arr)` — stateless utilities over a supplied PRNG.
    Fisher-Yates `shuffle` returns a fresh array without mutating the
    input. Golden-vector tests against the prototype for all three.
- `typescript/src/distribution/` — Hamilton largest-remainder method
  for exact percentage distribution.
  - `distributeByPercent({count, values, percents, prng})` returns a
    materialized + shuffled array whose per-value counts exactly
    match the requested percentages.
  - `computeCountsPerValue(...)` exposes the raw counts without
    materialization for use by future engine code.
  - Bit-identical golden vectors for (count=100, [M,W], [42,58]) on
    the fixture seed and two other representative cases.
- `typescript/src/generators/` — first two generator kinds, matching
  what the fixtures use.
  - Shared `Generator = (count, prng) => readonly string[]` contract:
    a generator materializes its sequence's per-cell values in one
    call, so the future sequence engine stays simple.
  - `textWithPercents(values, percents)` — Hamilton-distributed text
    generator.
  - `textUniform(values)` — independent uniform-random picks per cell.
  - `fileUniform(path, loader?)` — eager list-file load then uniform
    random picks. Loader is injectable so callers can substitute
    in-memory / HTTP / npm-pack sources without touching the
    generator.
  - `loadListFile(path)` — filesystem reader (one trimmed non-empty
    line per entry, CRLF-tolerant).
  - Throws on empty input lists rather than producing `undefined` cells.
- Public API re-exports in `typescript/src/index.ts` now expose
  `createPrng`, `cyrb128`, `sfc32`, `randomInt`, `randomPick`,
  `shuffle`, `distributeByPercent`, `computeCountsPerValue`,
  `textUniform`, `textWithPercents`, `fileUniform`, `loadListFile`,
  and the `Generator` / `DistributeOptions` types.
- Coverage after Phase 2: 98.54% statements, 93.33% branches, 100%
  functions across all modules. 80/80 tests passing.

#### Phase 1, Weeks 2-3 — Parser milestone

- ANTLR4 grammar for the TDC DSL, split into
  `grammar/TDCLexer.g4` (lexer with dedicated `DATA_MODE` for raw-text
  `<data>` semantics via pushMode/popMode) and `grammar/TDCParser.g4`
  (parser using the shared token vocabulary).
- TypeScript parser pipeline at `typescript/src/parser/`: `parse()`
  returning `{ tree, diagnostics }`, and `parseStrict()` throwing
  `TdcParseError` on any diagnostic. Both share a single
  `DiagnosticCollector` wired to both lexer and parser so all errors
  end up in one ordered collection with `line`/`column`/`source` info.
- Toolchain: `antlr4ng` 3.0.16 (runtime) and `antlr-ng` 1.0.10
  (generator) — pure-TypeScript ports with no Java requirement for the
  generator, consistent with the minimum-dependency policy in
  `docs/vision/16-portability.md`. The same `.g4` grammar files will
  drive future Python and Java implementations via `antlr-ng`'s other
  language targets.
- `npm run generate` invokes `antlr-ng` to produce
  `src/generated/{TDCLexer,TDCParser,TDCParserListener}.ts`; runs
  automatically as a `prebuild`/`pretest`/`pretypecheck` step so
  downstream checks never operate on stale or missing generated code.
  Generated code is gitignored.
- Test coverage: all 5 canonical fixtures
  (`tdc_csv.xml`, `tdc_json.xml`, `tdc_sql.xml`, `tdc_markdown.xml`,
  `tdc_txt.xml`) parse successfully via `parseStrict`. 23/23 tests
  green; coverage 98.4% statements / 83.3% branches / 100% functions.

### Changed

- `typescript/tsconfig.json` no longer enables `noUnusedLocals`,
  `noUnusedParameters`, or `verbatimModuleSyntax`. These would flag the
  ANTLR-generated code under `src/generated/`, which we cannot modify.
  ESLint still enforces `@typescript-eslint/no-unused-vars` on
  hand-written code (generated code is in the ESLint ignore list), so
  the check is preserved — just relocated to the tool that can scope it.
- `eslint.config.mjs` test-file override pattern changed from
  `test/**/*.ts` to `**/test/**/*.ts` so it applies whether ESLint is
  invoked from the `typescript/` workspace directly or from the repo
  root (as `lint-staged` does during pre-commit).

#### Phase 1, Week 1 — TypeScript scaffold and tooling

- npm workspaces at repo root with `typescript/` as the first workspace
  member; husky v9 + lint-staged as root dev-dependencies.
- Repo-root `.editorconfig` for consistent editor behavior across languages.
- TypeScript workspace (`typescript/`) scaffolded with:
  - TypeScript 5.6 in strict mode plus extra-strict options
    (`noUncheckedIndexedAccess`, `exactOptionalPropertyTypes`,
    `noImplicitOverride`, etc.)
  - Vitest 2.1 for testing with v8 coverage (80% threshold floor)
  - ESLint 9 flat config via typescript-eslint 8.6 strictTypeChecked +
    stylisticTypeChecked + eslint-config-prettier
  - `max-lines: 1000` rule per engineering discipline spec
  - `no-explicit-any` as error, `explicit-module-boundary-types` as warn
  - Prettier 3.3 with project conventions
  - Separate `tsconfig.build.json` for production output
  - Smoke test (2 tests) verifying package exports a semver-shaped
    `VERSION` constant
- Husky pre-commit hook that runs lint-staged on touched files
- GitHub Actions workflow (`typescript-ci.yml`) with matrix on Node 20.x
  and 22.x: typecheck, lint, format:check, test with coverage, build,
  plus a separate gitleaks secret-scan job

#### Initial project structure

- Language-agnostic `docs/`, `grammar/`, `fixtures/`, `data/` directories,
  and self-contained per-language directories (`typescript/`, `python/`,
  `java/`).
- Full project specification and design documentation in `docs/vision/`
  (22 markdown files), migrated from the brainstorming phase.
- Regression test fixtures (`fixtures/*.xml`) from the 2022-2024 prototype,
  covering 5 canonical output formats: CSV, JSON, SQL, Markdown, plain text.
- Shared data files (`data/firstName.txt`, `data/lastName.txt`,
  `data/eng.json`) — portable word lists usable by all language
  implementations via the `type="file"` generator.
- Agent onboarding entry points: `CLAUDE.md` and `AGENTS.md` at repo root,
  directing new AI agents or developers to `docs/vision/START_HERE.md`.
- MIT license.
- Root-level `.gitignore` covering common artifacts across all planned
  language ecosystems.
