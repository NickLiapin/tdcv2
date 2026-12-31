<a name="top"></a>

**English** · [Русский](../ru/constructs/unique-values.md#top) · [Español](../es/constructs/unique-values.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/constructs/unique-values)**

← Previous: [One row per element (each)](./relational-tables.md#top) · **[Contents](../README.md#top)** · Next: [Self-checking configs (assert)](./self-checking.md#top) →

---

# Unique values

Real datasets have two different "no duplicates" rules, and TDC gives you a separate
tool for each:

| Mechanism    | Scope    | Meaning                                             |
| :----------- | :------- | :-------------------------------------------------- |
| `<distinct>` | one row  | fields **don't equal each other** within a row      |
| `uniq`       | all rows | the **combination of fields** is unique across rows |

Think of them as the same idea on two axes. `<distinct>` works **horizontally** —
inside a single row, so you never get `John John` or "born in Paris, lives in Paris".
`uniq` works **vertically** — down the whole dataset, so the same
`(first, last)` pair never appears twice. Use either, or both in one config on
**different** fields. On the same fields they are refused (`TDC267`): `uniq` rearranges
the finished columns and knows nothing about which pairings the `<distinct>` repair
ruled out, so it would undo the repair.

> [!NOTE]
> **Example outputs are illustrative**
>
> The values below are what a typical run produces. Exact draws can differ by core
> version and `seed` — what stays fixed is the **structure** each tool guarantees
> (no in-row collisions for `<distinct>`, no repeated combinations for `uniq`).

![](../img/guides/distinct-uniq.svg)

*How often each combination of two fields came out. Across: the first field; down: the second.*

- **A** — with distinct, over 60 rows: the diagonal is empty, because a row can never repeat a value across its fields
- **B** — with uniq, over 6 rows: no cell is ever above 1, because a combination can never repeat across rows — the empty cells are combinations this run simply didn't reach

## `<distinct>` — different within a row

Two [`<gen>`](../generators/overview.md#top) fields that draw from the **same** list
run independently, so sooner or later some row hits the same value twice. Here two
symptoms of one patient both come from a short four-item list, so the clashes show up
immediately:

```xml
<sequence name="Case">
    <gen name="S1" type="text" value="Fever,Cough,Headache,Nausea"/>
    <gen name="S2" type="text" value="Fever,Cough,Headache,Nausea"/>
</sequence>
...
<data>${{Case.S1}}, ${{Case.S2}}</data>
```

`tdcv2 case.tdc (8 rows)`

```
Cough, Headache
Fever, Fever
Nausea, Cough
Headache, Nausea
Headache, Cough
Nausea, Headache
Cough, Cough
Headache, Nausea
```

Rows 2 and 7 are `Fever, Fever` and `Cough, Cough` — not a patient with two
complaints, but a patient with one complaint written down twice.

**The fix.** Wrap both fields in `<distinct>` — everything else stays the same,
even the `seed`:

```xml
<sequence name="Case">
    <distinct>
        <gen name="S1" type="text" value="Fever,Cough,Headache,Nausea"/>
        <gen name="S2" type="text" value="Fever,Cough,Headache,Nausea"/>
    </distinct>
</sequence>
```

`tdcv2 case.tdc (8 rows)`

```
Cough, Headache
Fever, Cough
Nausea, Fever
Headache, Nausea
Headache, Cough
Nausea, Headache
Cough, Nausea
Headache, Cough
```

No row holds one symptom twice now. Row 2 traded its second `Fever` for the `Cough` of row 3, and
row 7 traded its second `Cough` for the `Nausea` of row 8. The other rows are **byte-for-byte the
same**. A trade creates no new values, so the second column holds each symptom exactly as many times
as before.

### Two levels

`<distinct>` works in two places, with the same rule at both: **the direct children
of `<distinct>` produce different values in each row.**

**1. Inside a [`<sequence>`](../core-concepts/sequences.md#top)** — it wraps the
`<gen name="…">` fields. Read it as "A ≠ B", here over the real symptom list from the
[data pack](../data-packs/overview.md#top):

```xml
<sequence name="Case">
    <distinct>
        <gen name="A" type="template" value="medical.symptom"/>
        <gen name="B" type="template" value="medical.symptom"/>
    </distinct>
</sequence>
```

`tdcv2 case.tdc (6 rows)`

```
Constipation + Skin Rash
Confusion + Constipation
Itching + Swelling
Sneezing + Fever
Cramping + Sneezing
Itching + Runny Nose
```

Both fields pull from the same pool, yet the two values in each row always differ.

**2. Inside [`<env>`](../core-concepts/configuration.md#top)** — it wraps whole
`<sequence>` blocks. A classic case is "country of birth" versus "country of
residence": two independent picks from the same country list occasionally land on
the same country in one row.

```xml
<env count="100" seed="s">
    <distinct>
        <sequence name="Birth"><gen type="template" value="location.country"/></sequence>
        <sequence name="Live"><gen type="template" value="location.country"/></sequence>
    </distinct>
</env>
```

`tdcv2 migration.tdc (6 rows) — Birth -> Live`

```
Cape Verde -> Micronesia, Federal States of
Reunion Island -> Barbados
Japan -> Egypt
Eritrea -> Christmas Island
Sao Tome and Principe -> Liberia
Chad -> Palau
```

Now the birth country and the residence country in a single row never match.

### How it works, and the details

Members that take their values from a list (a `text` list, a data pack, a file, the cases of a
[`<mix>`](mix.md#top)) are **dealt together**. Where one row would get the same text twice, it trades a
value with a row nearby. A trade only moves values, so every
[`percent`](../generators/text.md#top) stays exact in every member.

A member that holds no share, such as a number, a date, or a pattern, is **drawn again** until it
differs. Beside a list, it is the one that gives way. The output for a given `seed` doesn't change,
in the in-memory engine and in streaming alike.

Details worth knowing:

- **Values are compared, not sources.** If two fields read from different files but
  happen to produce the same word, `<distinct>` still keeps them apart.
- **Groups are independent.** A `<distinct>` for first and middle names and a
  separate one for something else don't interfere with each other; you can have as
  many as you like.
- **A blank is not a value.** Two empty cells on one row are allowed, wherever they came from,
  and so is the text of `missing_as=`. A `<uniq>` group is different: there a blank counts as a
  value.
- **Fields outside `<distinct>`** carry no constraint at all.
- **Every `<gen>` inside it needs a `name=`.** `<distinct>` finds the values of a row by the names
  of their fields, so a `<gen>` without one is the error `TDC343`. So is a `<distinct>` around
  `<gen if="…">` branches: one branch writes the value of a row, and there is nothing to compare.
- **A list that's too short fails cleanly.** If a list has fewer distinct values
  than the number of fields that must differ (say, one word for two fields), TDC
  raises a clear error instead of looping forever.
- **A member with one value keeps it.** A [`<switch>`](switch.md#top) whose cases are plain text gives
  the same value every time. The other members make way for it, wherever it is written.
- **Two configs can't keep every share.** One text is asked for on more rows than there are, or a member
  stands on rows that only the run can tell, such as `if="Age > 60"`. The values still differ in
  every row, and `check` warns with `TDC345`. See
  [When a share can't be kept](../guides/distinct.md#when-a-share-cant-be-kept).
- **At the `<env>` level the group takes single-value sequences only** — a plain
  `<gen>`, a [`<mix>`](mix.md#top) or a [`<switch>`](switch.md#top). A compound (multi-field)
  sequence there is rejected with error `TDC129`.

## `uniq` — the combination never repeats

`uniq="true"` on a **compound** [`<sequence>`](../core-concepts/sequences.md#top) means
the combination of **all** its fields never repeats anywhere in the dataset.
`(James, Miller)` and `(James, Davis)` are fine; two `(James, Miller)` rows are not.

On a **simple** sequence — one unnamed `<gen>` — `uniq="true"` means the value itself
never repeats: the draw runs **without replacement**. A weighted pack keeps its meaning
(frequent names are more likely to make the cut), but nothing appears twice. When the
source holds fewer distinct values than there are records, the run refuses up front and
names both numbers — never a quiet repeat. Supported sources: `text` value lists,
`template` packs, `file` columns, plain integer ranges (`value="1..100000"`) and
[`regex`](../generators/regex.md#top) and [`advanced_regex`](../generators/advanced-regex.md#top)
patterns, which are finite and so can be counted — an `advanced_regex` pattern keeps its weighted
shares exact, and each share has to have room for its own rows; `increment`/`decrement` are
unique by construction. A generator whose values cannot be counted (`date`, …) is refused with a
message saying exactly that.

```xml
<sequence name="Person" uniq="true">
    <gen name="first" type="template" value="person.male.firstName"/>
    <gen name="last"  type="template" value="person.lastName"/>
</sequence>

<block>
    <line><data>${{Person.first}} ${{Person.last}}</data></line>
</block>
```

No `(first, last)` pair repeats. With 200 first names and 500 last names there are
up to 100,000 unique pairs; ask for more and you get an honest error up front
(see below).

### Before / after, on a tiny set

Two fields with tiny sets — `first ∈ {Ann, Bob}` and `last ∈ {Fox, Lee}` — give only
4 possible pairs. Ask for 4 rows.

**Without `uniq`** (each field random on its own):

```xml
<sequence name="P">
    <gen name="first" type="text" value="Ann,Bob"/>
    <gen name="last"  type="text" value="Fox,Lee"/>
</sequence>
<block><line><data>${{P.first}} ${{P.last}}</data></line></block>
```

`tdcv2 p.tdc (4 rows, counted)`

```
Ann Fox   2
Bob Lee   2
```

The combinations **repeat**: `Ann Fox` and `Bob Lee` each came up twice, while
`Ann Lee` and `Bob Fox` never appeared. Randomness knows nothing about uniqueness.

**With `uniq="true"`** (same config, one attribute added):

```xml
<sequence name="P" uniq="true">
    <gen name="first" type="text" value="Ann,Bob"/>
    <gen name="last"  type="text" value="Fox,Lee"/>
</sequence>
```

`tdcv2 p.tdc (4 rows, counted)`

```
Ann Fox   1
Ann Lee   1
Bob Fox   1
Bob Lee   1
```

All 4 pairs, once each, no repeats.

### Proportions are preserved

A value that comes from a list only **moves** between rows; the engine never changes how many
of each there are. So a [`percent`](../generators/text.md#top) list stays exact —
uniqueness and an exact distribution can coexist. `percent="70,30"` still splits
70/30 even while every combination stays unique.

A [`number`](../generators/number.md#top), a [`date`](../generators/date.md#top) or a pattern holds no
share. Where a combination repeats, the later row draws that field again until the combination is
new, and no other row changes. A number with several lengths stays in the length its row was given,
so the shares of `length=` stay exact too, and a column with [`repeat="1..3"`](multiple-values.md#top)
keeps the number of values in each row. When a list stands beside a number in one `<case>`, only the
number is drawn again and the value from the list stays. A pattern with a
[weighted choice](../generators/advanced-regex.md#weighted-choice), such as `(?%{70:RU;30:US})-[0-9]`,
keeps the branch its row was given, and only the digit is drawn again. A
[data pack](../data-packs/writing-your-own.md#top) that keeps shares inside works the same way: the parts
with a share stay, and the numbers, dates, and patterns beside them are drawn again. An empty cell stays empty, and a number with
`anomaly_flag=` is never drawn again, because the flag beside it tells about the first draw.

### `uniq` changes with `count`

A short run in TDC is the beginning of a long one: the first 100 rows of a 1,000-row run are
the 100-row run. A unique **combination** is one of the exceptions, by definition. Whether a
combination may appear depends on every other row, so TDC lays the unique columns out
across the whole run at once, and a different `count` gives a different arrangement. Here
is the `P` sequence from above with a third first name and a third last name (`Cid`,
`Ray`), on `seed="demo"`:

`tdcv2 u.tdc  —  count=4 and count=8`

```
count=4:   Ann Ray | Cid Ray | Bob Lee | Bob Fox
count=8:   Bob Lee | Cid Lee | Ann Lee | Cid Ray | Bob Ray | Ann Ray | Bob Fox | Cid Fox
```

Debug the format and the fields on a small run; do not expect its rows to open the big
one. `uniq="true"` on a single column keeps to the general rule: a longer run only adds rows
at the end. Only an [`advanced_regex`](../generators/advanced-regex.md#top) column can change
there too. See [Determinism & proportions](../core-concepts/determinism.md#a-long-run-starts-with-the-short-one).

### The feasibility check — before generation

Before rendering, TDC works out whether `count` unique combinations are even
possible from your data. If not, you get an error **immediately**, not hours in:

`tdcv2 big.tdc`

```
tdcv2: uniq "Person" is infeasible — its data supports at most 5000 distinct rows,
but 10000 were requested. Widen a column's values or lower count.
```

The tiny set makes the same point. Only 4 pairs exist; ask for `count="5"` and TDC
doesn't churn away at it — it says so right away:

`tdcv2 p5.tdc`

```
tdcv2: uniq "P" is infeasible — its data supports at most 4 distinct rows,
but 5 were requested. Widen a column's values or lower count.
```

For a `<uniq>` group of lists and ranges, [`tdcv2 check`](../reference/cli.md#tdcv2-check) makes
the same calculation without running the config (`TDC341`).

> [!NOTE]
> **Keep a comfortable margin**
>
> The maximum number of unique combinations is bounded by the product of the number of
> **distinct** values in each field. [`text`](../generators/text.md#top) lists without `percent` are
> dealt in equal shares and a [`number`](../generators/number.md#top) range is drawn again where it has
> to be, so they reach that maximum. An uneven `percent` lowers it: the frequent value runs out of
> partners first. So do lengths that are dealt, such as `repeat="1..3"` or `length="1,3"`: a third of the
> rows may hold one value only, and short values run out first. With either, keep a comfortable margin:
> many more possible combinations than `count`.
>
> Keep one for a number with a `distribution=` as well. When nearly every combination is used, each
> number is needed about equally often, so they are dealt evenly and the curve is lost.

## `<uniq>` — across separate sequences

When the fields live in **different** sequences, wrap them in `<uniq>…</uniq>` — the
**combination of those sequences' values** becomes unique across all rows:

```xml
<uniq>
    <sequence name="First"><gen type="template" value="person.male.firstName"/></sequence>
    <sequence name="Last"><gen type="template" value="person.lastName"/></sequence>
</uniq>
<block><line><data>${{First}} ${{Last}}</data></line></block>
```

Only single-value sequences (a plain [`<gen>`](../generators/overview.md#top), a
`<mix>` or a `<switch>`) can go in the group; a compound sequence can't.

A blank is a value here. When `parent=`, `if=` or a `<switch>` with no matching `<case>` leaves
one member empty on a row, `Ann` beside a blank may still appear only once. The empty cell stays
on its row, and the other members move. A row where every member is blank is not compared.

#### A `<switch>` in the group cuts it into blocks

A switched value answers the subject of its own row: a male first name belongs on
a male row and nowhere else. So a group holding a `<switch>` is split by that
subject — male rows trade among themselves, female rows among themselves — and
the group's reach is the sum of what each block can hold, not the product of
every column.

The other members are free to move anywhere, and they are **dealt across the
blocks in proportion to their sizes** before anything is arranged inside them. That matters
more than it sounds. Inside a group, a `text` list is laid out in exact shares over the
whole column; the cut then hands one block whichever values happened to fall there. On
one shape the male block came out with seven of one value, three of another and
four of a third, where an even deal is five, five and four — and that was the
difference between refusing a run and rendering it.

The multiset is never touched, only distributed, so every `percent=` you declared
survives exactly. The switched column and the subject the blocks were cut by stay in their
block. A column that reads nothing else may take a value from any row of the run.

A `<switch>` is not the only column that follows its row. A pack address with a column in it, a
distribution's parameter, a formula, a `filter=`, `of=` and a `missing_when=` do too. Such a value
trades places only among the rows that agree on what it was drawn from, so a name chosen for Spain
never lands on a row that says France. When those rows cannot make enough different combinations,
the run stops and says how many there are.

Some columns never move: the members of a `row=` link, a list with `order="sequential"`, a
counter, a `timeseries` and a `pattern`. The free columns beside them do the moving.

#### How far a group reaches

Inside a group the lists are laid out in exact shares over the whole run — a text, pack or file
list alike — and the deal that spreads a free column across a `<switch>`'s blocks hands its leftover
units out globally, so no block can be starved of a value. A number, a date or a pattern is drawn
again where a record repeats. When every list has equal shares, the result is a clean edge: with two
subjects, three names each, and five shared values, **every count up to the ceiling of 30 renders,
from every seed, and every count above it is refused**. Three names beside the range `1..9` make 27
combinations, and every count up to 27 renders.

An uneven `percent` brings the ceiling down, because the frequent value of the list runs out of
partners first. With `percent="60,20,20"` on those three names the frequent one has nine numbers to
stand beside, so it can fill nine rows at most, and the largest run is 15 rows.

The refusal says what the data allowed:

`tdcv2 tight.tdc`

```
tdcv2: uniq: group "G × F × L" cannot produce 31 unique combinations — the values
drawn for these sequences allow at most 30 distinct rows. Add more values to a
member (more distinct names, wider ranges…) or lower the count.
```

The figure is the reach of the **whole group** — the blocks a `<switch>` cut it
into, added up. For lists with equal shares and for ranges beside them it is exactly the
largest count that renders; otherwise it is an upper bound. If a count is refused, the fix is
more values in a member: more distinct names, wider ranges.

> [!NOTE]
> **Not a "unique id"**
>
> This is about the uniqueness of a **combination of fields**, not a counter. For a
> running number, use [`increment`](../generators/counters.md#top).

### Making a _joined_ value unique

`uniq` is a property of a **draw**. A sequence whose value is
[computed](../compute/overview.md#top), or picked per row by `if=`, isn't drawn from a
pool — there is nothing to take without replacement — so `uniq=` on it is refused
with [`TDC218`](../reference/errors.md#top) rather than quietly ignored.

Put `uniq` on the parts instead, and glue them together in the output:

```xml
<uniq>
    <sequence name="Area"><gen type="number" value="900..999"/></sequence>
    <sequence name="Group"><gen type="number" value="1..99" length="2" first_zero="true"/></sequence>
    <sequence name="Serial"><gen type="number" value="1..9999" length="4" first_zero="true"/></sequence>
</uniq>
<block><line><data>${{Area}}${{Group}}${{Serial}}</data></line></block>
```

Every row's `(Area, Group, Serial)` triple is unique, and because each part is a
**fixed width** — 3, 2 and 4 digits — the nine-digit string can be split back into the
triple exactly one way. A unique triple is therefore a unique string.

That last sentence is the whole trick, and it is also its limit. If a part's width
varied, two different triples could join into the same string: `9|15…` and `91|5…`
read alike once the boundary is gone.

## Large volumes

Which engine runs `uniq`, and so how much memory it takes, depends on how you wrote it:

- **`uniq="true"` on a [counter](../generators/counters.md#top)** streams. A counter does not
  repeat itself, so there is nothing to remember, and memory does not grow.
- **`uniq="true"` on a compound sequence of `text` lists, or an env-level `<uniq>` group**
  goes to the exact on-disk engine: it lays out each column, then **checks the tuples and
  repairs any collisions**. Memory stays bounded while repeats are few.
- **`uniq="true"` on a single drawn column** — the common case — draws without
  replacement, which needs the pool and the values already taken. That is the in-memory
  engine, so memory grows with `count` and the run is bounded by RAM. The same engine takes a
  compound sequence with any other kind of field (a number, a date, a pack) or with
  `parent=`, and a `<uniq>` group over references to a pool.

[Which engine runs your config](../guides/large-outputs.md#which-engine-runs-your-config)
has the full routing.

> [!CAUTION]
> **Exact `uniq` on a huge output costs time, and repeats are what costs the most**
>
> The check goes over every row, and then every repeat has to be repaired. The closer `count`
> comes to the number of combinations your values can make, the more repeats there are and the
> longer the run takes. With few of them `uniq` is practical at gigabyte scale; the measured
> times are in [Performance](../guides/performance.md#uniqueness-at-gigabyte-scale).
>
> If a run is too slow, **give the columns more values**: longer lists, wider ranges, one more
> column in the group. If you only need something that never repeats, take a
> [counter](../generators/counters.md#top): it is unique **by construction** and costs nothing.

The `mode="memory"` escape hatch (the small in-RAM engine) supports every form of `uniq`
too — exact, but bounded by RAM. See **[Large outputs](../guides/large-outputs.md#top)**.

## See also

- **[Sequences](../core-concepts/sequences.md#top)** — compound sequences and fields,
  the structures `uniq` and `<distinct>` operate on.
- **[Determinism & proportions](../core-concepts/determinism.md#top)** — why a short run is
  the beginning of a long one, and why `uniq` is the exception.

---

← Previous: [One row per element (each)](./relational-tables.md#top) · **[Contents](../README.md#top)** · Next: [Self-checking configs (assert)](./self-checking.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/constructs/unique-values)**
