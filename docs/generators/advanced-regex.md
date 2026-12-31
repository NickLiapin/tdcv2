<a name="top"></a>

**English** · [Русский](../ru/generators/advanced-regex.md#top) · [Español](../es/generators/advanced-regex.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/generators/advanced-regex)**

← Previous: [Regex](./regex.md#top) · **[Contents](../README.md#top)** · Next: [Increment & Decrement](./counters.md#top) →

---

# The `advanced_regex` generator

**Use it when** you need everything [`regex`](regex.md#top) does, but the shape of the
string itself carries a **statistical distribution** of variants — say, exactly 70%
of the codes start with `RU`, 20% with `US`, 10% with `DE`.

Plain [`regex`](regex.md#top) picks an alternation `(RU|US|DE)` **randomly**, so the
split only comes out right on average. `advanced_regex` adds **weighted choice**,
which lays the variants out in **exact** counts in every 100 rows.

```xml
<gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{6}"/>
```

`advanced_regex` extends `regex`: the ordinary
[`type="regex"`](regex.md#top) generator stays stable and TDC-neutral, while
`advanced_regex` layers TDC-specific power on top of the same finite, portable
engine. It adds two constructs: **weighted choice**, `(?%{…})`, and a
[condition on a named group](#making-one-part-follow-another--if), `(?if{…})`. The rest
of the language is inherited from [Regex](regex.md#top), except that the `(?if{…})` form
replaces regex's own conditional `(?(name)yes|no)`, which is refused here (`TDC130`).

## Why you need it

Without weighted choice, "70% `RU`, 20% `US`, 10% `DE`, each followed by six random
digits" would take several sequences or a [`<mix>`](../reference/tags.md#distributions-and-choice)
to express. With `advanced_regex` it collapses into a single generator. It's a
natural fit for:

- codes for countries, branches, regions, or customer tiers
- test identifiers that must vary in structure but hold fixed proportions
- document numbers where one part of the string has to repeat another
- synthetic data where the **shares** matter as much as the values
- AI-generated `.tdc` files, where an agent finds it easier to emit one compact
  pattern than a tree of sequences

Example outputs below are illustrative — exact rows depend on the seed and can shift
slightly between core versions — but the **counts** a distribution promises are
exact.

## Weighted choice

The construct is:

```text
(?%{PERCENT:BRANCH;PERCENT:BRANCH;...})
```

Piece by piece:

```text
(?%{   70:RU   ;   20:US   ;   10:DE   })
 │      │  │        │  │        │  │     │
 │      │  branch   │  branch   │  branch│
 │      percent     percent     percent  │
 └── start of weighted choice            ┘
```

The rules:

- percentages must be numbers, and they must be **non-negative**
- the percentages must **sum to 100**
- a branch may be empty
- a branch is itself a full `advanced_regex` expression, so branches nest, up to
  32 groups deep
- `;`, `}`, and `:` are the control characters — [escape them](#escaping-inside-a-weighted-choice)
  if a branch needs them literally

## Exact proportions, by default

This is the headline: weighted choice promises **exact** percentages (exactly 70 of
every 100 rows, not "about 70"), and TDC delivers them **out of the box** — you switch
nothing on.

The branches are dealt in windows of rows, the same way as
[`percent` on `text`](text.md#exact-proportions-with-percent): every 100 rows that
reach the choice hold exactly 70 / 20 / 10, in shuffled order. A row's branch never
depends on `count`, so a 10-row run is exactly the start of a 1,000-row run. Shares in
whole tens are already exact in every 10 rows: 250 rows give exactly 175 / 50 / 25.

To count the rows that reach each choice, the engine works through the column in row
order and builds the **whole column at once**. It does this automatically the moment a
`(?%{…})` appears in the pattern — even under the default `disk` mode. All you supply is
the pattern.

```xml
<env count="100" seed="countries">
  <sequence name="CountryCode">
    <gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{2}"/>
  </sequence>
</env>
```

Count the prefixes across all 100 rows — exactly 70/20/10:

`tdcv2 countries.tdc (100 rows, by prefix)`

```
RU   70
US   20
DE   10
```

> [!NOTE]
> **The cost of exactness is memory**
>
> To measure the split exactly, a weighted-choice column is built entirely in RAM.
> Fine for small and medium sets. If you need exact shares while **streaming** (O(1)
> memory, any output size), [`<mix percent>`](../reference/tags.md#distributions-and-choice)
> and [`<gen type="text" percent="…">`](text.md#exact-proportions-with-percent) give
> exact proportions in a stream, without holding the whole column. And if you
> _manually_ force the pure streaming engine (`mode="stream"` on `<env>`, an attribute-only
> legacy alias, or `--engine 2` on the command line — `--mode stream` is not a thing), TDC
> won't silently ruin the percentages — it can't count them one row at a time, so it
> refuses with a clear error. Drop the override and it's exact again.

## The weights really move the distribution

The percentages are not decoration — they are the actual makeup of the column. Take
one pattern, `(?%{…})-[0-9]{2}` at `count="1000"`, change **only the weights**, and
count the prefixes:

```xml
<gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{2}"/>  <!-- variant 1 -->
<gen type="advanced_regex" value="(?%{34:RU;33:US;33:DE})-[0-9]{2}"/>  <!-- variant 2 -->
<gen type="advanced_regex" value="(?%{10:RU;10:US;80:DE})-[0-9]{2}"/>  <!-- variant 3 -->
```

`tdcv2 weights.tdc (1000 rows, by prefix)`

```
weights          RU     US     DE
70 / 20 / 10     700    200    100
34 / 33 / 33     340    330    330
10 / 10 / 80     100    100    800
```

Over 1000 rows the counts reproduce the weights exactly. Change the weights and the
makeup of the column changes with them.

## `regex` vs `advanced_regex`

| Capability                               | `regex` | `advanced_regex` |
| :--------------------------------------- | :------ | :--------------- |
| Generate a string from a pattern         | yes     | yes              |
| Character classes                        | yes     | yes              |
| Named Unicode alphabets                  | yes     | yes              |
| Groups and backreferences                | yes     | yes              |
| Length cap via `regex_max_length`        | yes     | yes              |
| **Exact percentages inside the pattern** | no      | **yes**          |
| **Nest weighted variants**               | no      | **yes**          |
| **A condition on a named group, `(?if{…})`** | no      | **yes**          |
| Weighted choice in the output block      | no      | no               |

The difference is easiest to see side by side. Plain [`regex`](regex.md#top) picks each
character freely — the shape is fixed, the shares are not:

```xml
<gen type="regex" value="[A-Z]{2}[0-9]{6}"/>
```

`tdcv2 plain.tdc`

```
FZ399441
YH481897
LR586083
YA900972
WT831899
```

`advanced_regex` keeps the same kind of code but pins the prefix shares — 70% `RU`,
20% `US`, 10% `DE` in every 100 rows:

```xml
<gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{6}"/>
```

`tdcv2 coded.tdc (first 8 of 100 rows)`

```
RU-441627
RU-476822
RU-948319
US-450875
RU-398584
RU-131212
RU-418648
RU-830959
```

In short: use `regex` for a string of a given form; use `advanced_regex` when the
form itself carries a statistical distribution.

## It inherits the whole regex language

The finite constructs of [`regex`](regex.md#top) work here too — literals, escapes,
character classes, ranges, named alphabets `\a{…}`, `\d`/`\w`/`\s` and their
inverses, `.`, alternation, groups, backreferences, bounded quantifiers, and the
[`regex_max_length`](../reference/attributes.md#top) cap. The one exception is the
conditional `(?(name)yes|no)`: write it as [`(?if{…})`](#making-one-part-follow-another--if).
A simple weighted split over plain Latin codes:

```xml
<gen type="advanced_regex" value="(?%{70:[A-Z]{2};30:[A-Z]{3}})-[0-9]{4}"/>
```

`tdcv2 mixed.tdc`

```
FZY-9944
YH-4818
LRG-8608
YA-9009
WTR-3189
BB-9487
DB-6071
```

**Unicode demo.** Because the branches accept
[named alphabets](symbol.md#named-alphabets-with-alphabet), you can hold exact
shares across scripts. Here 70% of the codes take a Cyrillic prefix and 30% take a
Latin one — a deliberate Unicode/localization example, showing that the exact-percentage
machinery is script-agnostic. Ten rows hold exactly 7 Cyrillic prefixes and 3 Latin ones:

```xml
<gen type="advanced_regex" value="(?%{70:\a{cyrillic.ru.upper}{2};30:\a{latin.upper}{2}})-[0-9]{4}"/>
```

`tdcv2 unicode.tdc (count=10)`

```
FZ-3994
ЮИ-4818
LR-5860
ЮА-9009
WT-8318
ВВ-9487
ДБ-6071
КЗ-0379
ЕЦ-1956
ЮН-7712
```

## Nested weighted choice

Because branches are full expressions, weighted choices nest — and the inner split
is computed **inside the subset** that reached the outer branch:

```xml
<gen type="advanced_regex" value="(?%{50:A(?%{80:X;20:Y});50:B})"/>
```

At `count="200"`:

`tdcv2 nested.tdc (200 rows)`

```
AX   80
AY   20
B   100
```

80% of the 100 `A` rows gives 80 `AX`; the other 20% gives 20 `AY`. The inner split is
exact in every 10 rows that reach it: at `count="100"` 50 rows do, and they split
40 / 10. This
"percentages within a subset" behavior matches TDC's
[sequence-hierarchy](../core-concepts/sequences.md#top) philosophy exactly.

## Several weighted choices in one pattern

```xml
<gen type="advanced_regex" value="(?%{60:M;40:F})-(?%{25:00;75:99})"/>
```

Each choice keeps its own count, over the same set of rows. At `count="100"`:

`tdcv2 two.tdc (100 rows)`

```
M-99   45
F-99   30
M-00   15
F-00   10
```

Add up each part and both are exact: `M` = 45 + 15 = 60 and `F` = 30 + 10 = 40
(60/40); `99` = 45 + 30 = 75 and `00` = 15 + 10 = 25 (75/25). Two independent picks,
each laid out by the same exact-percentage method.

## With a `parent` filter

`advanced_regex` lives inside the normal sequence-dependency model. If the sequence
is filtered by [`parent`](../core-concepts/sequences.md#dependent-sequences-parent), the
percentages count **only within the filtered subset**:

```xml
<sequence name="Gender">
    <gen type="text" value="M,F" percent="50,50"/>
</sequence>

<sequence name="MaleCode" parent="Gender.M">
    <gen type="advanced_regex" value="M-(?%{40:A;60:B})-[0-9]{2}"/>
</sequence>
```

At `count="200"` (100 men):

`tdcv2 parent.tdc (200 rows)`

```
F     100    (MaleCode empty)
M-A    40
M-B    60
```

The 40/60 split is measured against the **100 filtered rows**, not the full 200, and it
is exact in every 10 of them.

## Captures and backreferences

A backreference repeats a group that was already generated. This works exactly as in
plain [`regex`](regex.md#top) — the first three digits are echoed at the end:

```xml
<gen type="advanced_regex" value="([0-9]{3})-[A-Z]{2}-\1"/>
```

`tdcv2 backref.tdc`

```
299-YZ-299
929-UE-929
462-VR-462
905-BC-905
876-JF-876
```

**A weighted branch can be captured** and repeated with `\1` — the captured part is
echoed verbatim and the percentages still hold. At `count="100"`:

```xml
<gen type="advanced_regex" value="((?%{25:AB;75:CD}))-\1"/>
```

`tdcv2 branch-capture.tdc (100 rows)`

```
AB-AB   25
CD-CD   75
```

The captured pair is repeated literally, and the 25/75 split survives.

**A capture made before a weighted choice** can be used inside a branch. Here a 50/50
choice either repeats the captured two letters or prints the fixed `XX` (`count="8"`):

```xml
<gen type="advanced_regex" value="([A-W]{2})-(?%{50:\1;50:XX})"/>
```

`tdcv2 capture-in-branch.tdc`

```
EW-XX
VG-VG
KP-XX
WA-WA
TR-XX
BB-BB
DA-XX
HG-HG
```

**A backreference can live inside a branch.** Where the `(A[0-9])` branch was taken,
`\1` repeats its capture; where the `B` branch was taken, there is no capture, so
`\1` comes out empty (`count="20"`):

```xml
<gen type="advanced_regex" value="(?%{40:(A[0-9]);60:B})-\1"/>
```

`tdcv2 optional-capture.tdc`

```
B-
A5-A5
B-
A5-A5
B-
A4-A4
B-
```

It isn't a full `if`, but it's already a useful logical link: one part of a string
can depend on an already-generated group.

## Escaping inside a weighted choice

`;`, `}` and `:` are the control characters of a weighted choice. To use them as
literal text in a branch, escape them (`count="6"`):

```xml
<gen type="advanced_regex" value="(?%{50:A\;\}\:;50:B})"/>
```

`tdcv2 escape.tdc`

```
B
A;}:
B
A;}:
B
A;}:
```

The branch `A\;\}\:` prints the literal `A;}:`, and the branch `B` prints just `B`.

## Where weighted choice works

Weighted choice deals its branches over the rows that reach it, in row order, so it
works everywhere a `<gen>` can appear:

- inside a [`<sequence>`](../core-concepts/sequences.md#top) — over every row, or over a
  `parent` subset
- inside a `<case>` of a [`<mix>`](../reference/tags.md#distributions-and-choice) —
  over the rows of that case

Both are valid:

```xml
<sequence name="CountryCode">
    <gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{2}"/>
</sequence>

<mix name="Country" percent="50,50">
    <case><gen type="advanced_regex" value="(?%{70:RU;30:US})"/></case>
    <case><data>-</data></case>
</mix>
```

There are **no generators in the output block** — a
[`<line>`](../core-concepts/output-formatting.md#top) only formats — so weighted choice
never lands there. To print one, declare it as a sequence and interpolate it with
`${{Name}}`:

```xml
<tdc>
    <env count="100" seed="demo" inject="${{%}}">
        <sequence name="Code">
            <gen type="advanced_regex" value="(?%{70:A;30:B})-[0-9]{4}"/>
        </sequence>
    </env>
    <block>
        <line><data>code=${{Code}}</data></line>
    </block>
</tdc>
```

The first few rows, with the 100-row run splitting exactly 70 `A` / 30 `B`:

`tdcv2 code.tdc (first rows of 100)`

```
code=A-1270
code=B-3982
code=A-7621
code=A-1633
code=A-3561
code=A-4173
```

The row order is shuffled deterministically by `seed`; the totals are exact in every
10 rows.

## Practical examples

**Customer code by segment** — `count="1000"`, count the prefixes:

```xml
<gen type="advanced_regex" value="(?%{80:REG;15:VIP;5:TEST})-[A-Z]{2}[0-9]{4}"/>
```

`tdcv2 segment.tdc (1000 rows, by prefix)`

```
REG    800
VIP    150
TEST    50
```

**Document with a repeating block** — the first three digits and the last three
digits always match, while the middle splits 60% `A` / 40% `B` (`count="100"`):

```xml
<gen type="advanced_regex" value="([0-9]{3})-(?%{60:A;40:B})-\1"/>
```

`tdcv2 doc.tdc (first rows of 100)`

```
924-B-924
419-B-419
788-A-788
692-B-692
```

**Short vs long technical codes** — 85% short, 15% long (`count="100"`):

```xml
<gen type="advanced_regex" value="(?%{85:[A-Z]{2}[0-9]{2};15:[A-Z]{4}[0-9]{8}})"/>
```

`tdcv2 codes.tdc (100 rows, by length)`

```
length  4    85    (AB42)
length 12    15    (ABCD12345678)
```

## `<mix>` or `advanced_regex`?

Both do exact percentages, for different jobs.

Use [`<mix>`](../reference/tags.md#distributions-and-choice) when the branches have
**different structure** — each with its own generators and its own literal text (and
`<mix percent>` gives exact shares while **streaming**, without holding the column in
memory):

```xml
<mix name="Kind" percent="70,30">
    <case><data>{"type":"regular"}</data></case>
    <case><data>{"type":"vip","bonus":true}</data></case>
</mix>
```

Use `advanced_regex` when the whole thing fits in one pattern (exact by default; the
column is built in RAM — for very large outputs prefer `<mix percent>`):

```xml
<gen type="advanced_regex" value="(?%{70:REG;30:VIP})-[0-9]{6}"/>
```

## Invalid patterns

```xml
<gen type="advanced_regex" value="(?%{70:A;20:B})"/>   <!-- sums to 90, needs 100 -->
<gen type="advanced_regex" value="[a-z]+"/>            <!-- unbounded, as in plain regex -->
```

Both are rejected before generation. Here's the error for the second one:

`tdcv2 bad.tdc`

```
error[TDC130]: invalid advanced_regex generator pattern: advanced_regex: unbounded "+" quantifier is not allowed; use "{1,n}" at offset 5
```

## Naming a group — `(?<name>…)`

A group can carry a name as well as a number:

```text
(?<sex>(?%{50:male;50:female}))
```

That is an ordinary capturing group — `\1` still reads it — with a label. The label
exists so that something LATER in the pattern can ask what this group produced,
which is what the next section is for.

`\k<name>` repeats the group by that name, exactly as in [`regex`](regex.md#top), and it
is the same group `\1` repeats:

```xml
<gen type="advanced_regex" value="(?<c>(?%{50:AB;50:CD}))-\k<c>"/>
```

The name must belong to a group that has already **closed** — the rule `\1` and
`(?if{…})` both follow, since a group further along has produced nothing to repeat.

Names start with a letter or `_` and hold letters, digits and `_`. Two groups
cannot share one name: `(?if{sex=…})` would then be a coin toss between them. That
holds when one of the two sits inside the other, as well as side by side.

## Making one part follow another — `(?if{…})`

**Use it when** two parts of the same value have to agree. Everything else in this
generator decides a value from randomness alone: enough for a postcode or an
identifier, but not for a title that matches a sex chosen two characters earlier.
When the choice depends on another column, use a [`<switch>`](../reference/tags.md#top)
instead.

```xml
<gen type="advanced_regex" value="(?<sex>(?%{50:male;50:female}))/(?if{sex=male:Mr;sex=female:Ms})"/>
```

`tdcv2 titles.tdc (count=8, seed=titles)`

```
male/Mr
female/Ms
male/Mr
male/Mr
male/Mr
female/Ms
female/Ms
male/Mr
```

Every row agrees with itself. `male` is never followed by `Ms`.

### How it reads

`(?if{name=value:branch;name=value:branch})`. Branches are separated by `;`, and
each is `what to test` then `:` then `what to produce`. They are tried **in the
order written** and the **first match wins**.

A branch is a full `advanced_regex` expression, so weighted choices and further
conditionals nest inside it:

```xml
<gen type="advanced_regex" value="(?<country>(?%{60:RU;30:US;10:DE}))-(?if{country=RU:[0-9]{3};country=US:[A-Z]{3};*:[A-Z]{2}[0-9]})"/>
```

`tdcv2 plates.tdc (count=10, seed=plates)`

```
RU-415
RU-420
DE-NU6
RU-771
US-LEJ
RU-554
RU-302
US-DMD
RU-956
US-MAB
```

`*` is the branch that matches **everything else** — the `DE` rows here. Without
one, a row that matches no branch produces **nothing at all** for that part:

```text
(?<c>(?%{50:a;50:b}))-(?if{c=zzz:NEVER})     →  a-   b-   a-   b- …
```

That is deliberate. The pattern said nothing about what an `a` row should produce,
and quietly falling back to the first branch would pair the wrong things in a file
that otherwise looks right. Write a `*` branch to say what you meant.

### What it will not do

- **Read a group declared later.** The pattern is built left to right, so a group
  further along has produced nothing to compare against and the branch could never
  be taken. Refused, rather than left to produce empty halves.
- **Read anything but a named group** — not another column, not `${{…}}`. For
  cross-column logic use [`<switch>`](../reference/tags.md#top) or a
  [`parent`](../core-concepts/sequences.md#dependent-sequences-parent) filter;
  this is for parts of ONE value.
- **Compare anything but plain text.** The test is `name=value`, an exact match
  against what the group produced. A value cannot contain `:` — that is where the
  branch begins.

### It leaves the quota exact

The conditional reads the weighted choice; it does not disturb it. Over 200 rows
`(?<c>(?%{70:RU;20:US;10:DE}))` still gives exactly 140, 40 and 20 — and each row's
second half follows from its own first half.

## Unique values — `uniq="true"`

`uniq="true"` gives every row a different string, and the exact shares stay exact:

```xml
<sequence name="Plate" uniq="true">
    <gen type="advanced_regex" value="(?%{60:77;40:78})[A-Z]{2}[0-9]{3}"/>
</sequence>
```

Sixty percent of the plates start `77` and forty percent `78`, exactly as without `uniq`, and no
two plates are the same. The column is dealt first, share by share; a plate that repeats is then
drawn again **along the same branches**, so a `77` row stays a `77` row and no share moves by a
single row.

A pattern in a [`<distinct>`](../guides/distinct.md#top) or a [`<uniq>`](../constructs/unique-values.md#top)
group is drawn again the same way: its row keeps the branches it was dealt, and only the rest of the
text changes.

That makes "is there room?" a question for every share, not only for the pattern. Each share is
counted along its own branches — `(?%{70:RU;30:US})-[0-9]{3}` can make 2 000 strings, and at
2 000 rows its RU share needs 1 400 of the 1 000 that start `RU-`. The run is refused before
anything is redrawn, naming the share by its percentage and both numbers. A share cannot borrow
from another without stopping being exact.

A conditional that reads a weighted group keeps agreeing with it: the group is dealt, so the
branch that reads it is the same after a redraw. Where a weighted choice stands under a repeat,
an `|` or a conditional, a row's branches depend on its free draws too, and a redraw that wanders
onto different branches is thrown away rather than moving a share. Its share then cannot be
counted on its own, so the pattern's whole count stands in, and a share that runs dry is reported
after a long run of repeats instead of up front.

## See also

- **[Regex](regex.md#top)** — the finite constructs this page inherits.
- **[Symbol](symbol.md#named-alphabets-with-alphabet)** — the named alphabets
  (`\a{name}`).
- [`regex_max_length`](../reference/attributes.md#top) in the attribute reference.
- [`<mix>`](../reference/tags.md#distributions-and-choice) — exact percentages
  across structurally different branches.

---

← Previous: [Regex](./regex.md#top) · **[Contents](../README.md#top)** · Next: [Increment & Decrement](./counters.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/generators/advanced-regex)**
