<a name="top"></a>

**English** · [Русский](../ru/guides/distinct.md#top) · [Español](../es/guides/distinct.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/guides/distinct)**

← Previous: [Coherent & relational data](./coherent-data.md#top) · **[Contents](../README.md#top)** · Next: [Reading files & CSV](./files-and-csv.md#top) →

---

# The `<distinct>` tag

**Use it when** two fields in the same row draw from the same pool and must not land
on the same value — two symptoms for one patient, because nobody presents with _fever
and fever_; a country of birth and a country of residence that shouldn't be identical.
`<distinct>` says one thing: _its direct children must differ from each other within a
row._

This is a **horizontal** rule — it looks across the fields of a single row. Its
vertical twin is [`uniq`](../constructs/unique-values.md#top), which keeps the **whole row**
from repeating anywhere in the dataset. Use either one, or both in one config on
**different** fields — on the same fields the combination is refused (`TDC267`).

> [!NOTE]
> **Example outputs are illustrative**
>
> The exact draws below are what a typical run produces, and they can change with the
> core version and the `seed`. What never changes is the **structure** `<distinct>`
> guarantees — no two children of a group are ever equal within a row.

![](../img/guides/distinct-uniq.svg)

*How often each combination of two fields came up. Across the top: the first field; down the side: the second.*

- **A** — with distinct, over 60 rows: the diagonal is empty, because a row can never repeat a value across its fields
- **B** — with uniq, over 6 rows: no cell is ever above 1, because a combination can never repeat across rows — the empty cells are combinations this run simply never reached

## The problem: two fields collide

Take two fields that read from the **same** list. The two
[`<gen>`](../generators/overview.md#top) fields run independently, so sooner or later
some row draws the same word twice. Here both fields use a short four-value list,
so the collisions show up right away:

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

## The fix: wrap the fields

Wrap both fields in `<distinct>`. Everything else stays the same — same
generators, same list, even the same `seed`:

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

**The payoff.** No row holds one symptom twice now. Row 2 traded its second `Fever` for the `Cough` of row 3, and
row 7 traded its second `Cough` for the `Nausea` of row 8. The other rows are **byte-for-byte the
same**. A trade creates no new values, so the second column holds each symptom exactly as many times
as before.

## Two levels

`<distinct>` works in two places, with **the same rule in both**: the direct children
of `<distinct>` produce different values in each row. All that changes is what counts
as a "child".

### 1. Inside a `<sequence>` — it wraps `<gen>` fields

Here `<distinct>` sits inside a
[`<sequence>`](../core-concepts/sequences.md#top) and wraps the `<gen name="…">`
fields. Read it as "A ≠ B". This one draws from the real symptom list in the
[data pack](../data-packs/overview.md#top) instead of a hand-written list of four:

```xml
<sequence name="Case">
    <distinct>
        <gen name="A" type="template" value="medical.symptom"/>
        <gen name="B" type="template" value="medical.symptom"/>
    </distinct>
</sequence>
```

`tdcv2 case.tdc (6 rows) — A + B`

```
Constipation + Skin Rash
Confusion + Constipation
Itching + Swelling
Sneezing + Fever
Cramping + Sneezing
Itching + Runny Nose
```

**Why here:** both fields pull from the same
[`template`](../generators/template.md#top) pool, yet the two values in each row always
differ. This is the everyday case — two attributes of one entity that share a source
but must not coincide. A value can still repeat _down_ a column (`Itching`
shows up in rows 3 and 6): `<distinct>` looks across a row, never down the dataset.

### 2. Inside `<env>` — it wraps whole `<sequence>` blocks

At the top level, `<distinct>` sits inside
[`<env>`](../core-concepts/configuration.md#top) and wraps entire `<sequence>`
blocks. The classic example is country of birth versus country of residence: two
independent picks from the same country list will occasionally come out identical in
one row.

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
Cape Verde             -> Micronesia, Federal States of
Reunion Island         -> Barbados
Japan                  -> Egypt
Eritrea                -> Christmas Island
Sao Tome and Principe  -> Liberia
Chad                   -> Palau
```

**Why here:** the two values now live in separate sequences, so no single sequence can
compare them — the group has to sit one level up, in `<env>`. Within any one row, the
birth country and the country of residence never match.

## How it works

Members that take their values from a list are **dealt together**: a `text` list, a
[data pack](../data-packs/overview.md#top), a file, the cases of a [`<mix>`](../constructs/mix.md#top).
Where one row would get the same text twice, it trades a value with a row nearby. A trade only moves
values, so every [`percent`](../generators/text.md#top) stays exact in every member, and so do the
weights of a pack:

```xml
<sequence name="Case">
    <distinct>
        <gen name="A" type="text" value="Fever,Cough,Headache" percent="50,30,20"/>
        <gen name="B" type="text" value="Fever,Cough,Headache" percent="50,30,20"/>
    </distinct>
</sequence>
```

Over 1,000 rows each column holds 500 `Fever`, 300 `Cough`, and 200 `Headache`, and no row holds one of
them twice.

A member that holds no share, such as a number, a date, or a pattern, is **drawn again** until it
differs. Beside a list, it is the one that gives way. A member that can print one value only, such as a
[`<switch>`](../constructs/switch.md#top) branch with plain text, keeps it, and the others make way. You
don't have to think about the order in which you write the members. When one `<case>` holds a list
beside a number, only the number is drawn again. In a pattern with a
[weighted choice](../generators/advanced-regex.md#weighted-choice), such as `(?%{70:RU;30:US})-[0-9]`,
the country stays, and only the digit is drawn again. A
[data pack](../data-packs/writing-your-own.md#top) that keeps shares inside works the same way: the parts
with a share stay, and the numbers, dates, and patterns beside them are drawn again.

The same goes for a member that stands on some of the rows only:

```xml
<sequence name="Sex"><gen type="text" value="F,M" percent="60,40"/></sequence>
<distinct>
    <switch name="Known" on="Sex">
        <case is="F"><data>Anemia</data></case>
        <default><data>Gout</data></default>
    </switch>
    <sequence name="Suspected">
        <gen type="text" value="Anemia,Gout,Asthma" percent="20,30,50"/>
    </sequence>
</distinct>
```

Over 1,000 rows `Known` is `Anemia` on the 600 rows of `F` and `Gout` on the other 400. `Suspected` still
holds 200 `Anemia`, 300 `Gout`, and 500 `Asthma`: every `Anemia` stands on a row of `M`, and every `Gout`
on a row of `F`.

The output for a given `seed` doesn't change. It is the same in the in-memory engine and in streaming
mode — see [Large outputs](large-outputs.md#top).

## Details and gotchas

A few rules worth keeping in mind:

### Values are compared, not sources

`<distinct>` looks at the produced **string**, not where it came from. If two
fields read from different files but happen to emit the same word, they still
count as a collision, and the group keeps them apart.

### Groups are independent

You can have several `<distinct>` blocks, and they don't interfere with each other. A
group for the two symptoms and a separate group for, say, two phone numbers each
enforce their own rule, with no cross-talk.

```xml
<sequence name="Case">
    <distinct>
        <gen name="A" type="template" value="medical.symptom"/>
        <gen name="B" type="template" value="medical.symptom"/>
    </distinct>
    <distinct>
        <gen name="HomePhone" type="regex" value="\+1 \([0-9]{3}\) [0-9]{3}-[0-9]{4}"/>
        <gen name="CellPhone" type="regex" value="\+1 \([0-9]{3}\) [0-9]{3}-[0-9]{4}"/>
    </distinct>
</sequence>
```

**Why:** each group scopes its own constraint. The two symptoms can never equal each
other, and neither can the home and cell numbers — but a symptom is free to match a
phone number that happens to render the same way, because the two groups can't see
each other.

### Fields outside `<distinct>` keep no constraint

Only the direct children of a `<distinct>` group are constrained. Any field left
outside the group is generated normally and is free to repeat a value that one of the
distinct fields produced.

### When a share can't be kept

In two configs a share moves. The values still differ in every row, and
[`check`](../reference/errors.md#top) warns with `TDC345`:

- **A text with no room.** A row can hold a text once, so between the members the shares of one text may
  add up to 100%. Ask for `Fever` on 60% of the rows in one member and on 50% in another, and one row in
  ten has to break a share. The member written first keeps its own, and the other one is drawn again on
  those rows. The rows of one branch have the same limit: in the example above, `Suspected` can hold
  `Anemia` on 40% of the rows at most, because `Known` prints it on the other 60%.
- **Rows that only the run can tell.** The rows of a [`parent=`](hierarchical-dependencies.md#top), an `if=`,
  or a `<switch>` are known in advance when they follow the values of a list, like `Sex` above. When they
  follow a number, a date, or a pattern, such as `if="Age > 60"`, they aren't, and that member is dealt
  apart from the ones on other rows. Where the two meet, one is drawn again, and its share moves. Give
  both the same `parent=` or `if=`, and they are dealt together.

### Too few values fails cleanly

If a list holds fewer distinct values than the number of fields that must differ — say
one word for two fields — the constraint is impossible to satisfy. Rather than looping
forever, TDC gives up after 1,000 attempts at a row and says so. Unlike `uniq`, which
proves feasibility before generating, this one trips during the run — quickly, but not
before it starts:

`tdcv2 person.tdc`

```
tdcv2: stream mode: <distinct> in sequence "Person": could not find a value
for field "B" different from the others after 1000 attempts — its source
likely has too few distinct values.
```

**Why:** an impossible request should fail loudly rather than hang. What differs from
[`uniq`](../constructs/unique-values.md#top) is the timing: `uniq` proves the whole column
feasible before generating, while `<distinct>` finds out on the first row it cannot
satisfy.

### At the `<env>` level, groups take single-value sequences only

A `<distinct>` inside `<env>` can wrap only **single-value** sequences — a plain
[`<gen>`](../generators/overview.md#top), with or without `<data>` text around it, a `<mix>`, or
a `<switch>`. A compound
(multi-field) sequence has no single value to compare, so putting one in the group is
rejected with error `TDC129`:

`tdcv2 migration.tdc`

```
error[TDC129]: <sequence name="Person"> inside a config-level <distinct> must produce a single value
note: A <distinct> around sequences uses one value per sequence. Use a simple
<gen> or a <switch> sequence, not a compound (multi-field) one.
```

**Why:** the horizontal rule needs one value per child to compare. Inside a sequence,
wrap the `<gen>` fields directly (the level-1 form above); at the `<env>` level, keep
each grouped sequence down to a single value.

### Two references to one `<pool>` — compared by RECORD, not by value

A `<gen type="pool">` sequence is the exception, and the case the group is most often
written for: two people drawn from the same pool who must not be the same person.

A reference holds a whole member, so there is no value to compare — the group compares
**which member the row took** instead. Put the references in the group and no row hands
two of them the same record:

```xml
<pool name="Doctors" count="6">
  <sequence name="name" uniq="true"><gen type="text" value="Adams,Brooks,Chase,Dunn,Ellis,Frost"/></sequence>
</pool>
<distinct>
  <sequence name="Duty"><gen type="pool" value="Doctors"/></sequence>
  <sequence name="Seen"><gen type="pool" value="Doctors"/></sequence>
</distinct>
```

`tdcv2 clinic.tdc (6 rows, seed=clinic)`

```
on duty: Chase | seen by: Frost
on duty: Adams | seen by: Ellis
on duty: Adams | seen by: Chase
on duty: Brooks | seen by: Adams
on duty: Frost | seen by: Ellis
on duty: Dunn | seen by: Ellis
```

The comparison is by identity, not by name: two members that happened to share a field
would still be two different records, and the group keeps them apart on that basis.

It composes with `filter=`. The filter decides which members this row may have; the group
then hands each reference a different one of those. Both promises hold at once. A filter may
also read another reference of the same group, if that one is declared above it:
`filter="dept == Lead.dept"` gives the row a second person from the department of the first.

Three shapes are refused with `TDC302`, because none of them can mean anything:

- a reference beside an ordinary sequence — one holds a record and the other a string,
  and there is no field the comparison would be about;
- references to two **different** pools — a doctor is never the same record as a ward, so
  the group would be satisfied without doing anything;
- more references than the pool has members — no arrangement exists.

`<uniq>` at the `<env>` level works over references the same way, one axis over: no two
**rows** take the same combination of members. A row that repeats an earlier one is given
other members, always ones its own `filter=` accepts. A pool of 6 offers 36 ordered pairs,
so 36 rows get all of them and a run of 37 is refused. With filters there are fewer pairs,
and the message says how many rows they are enough for.

To find a repeat, `<uniq>` has to compare every row with all the others. So this one shape
runs on the in-memory engine, the way a running total does; `<distinct>` is settled per row
and streams normally.

## `<distinct>` vs. `uniq` at a glance

| Mechanism    | Axis       | Scope    | Meaning                                        |
| :----------- | :--------- | :------- | :--------------------------------------------- |
| `<distinct>` | horizontal | one row  | fields **don't equal each other** within a row |
| `uniq`       | vertical   | all rows | the **combination of fields** never repeats    |

They solve different problems, and one config may use both — on **different** fields.
Put them on the same fields and `check` refuses it with `TDC267`: `uniq` rearranges the
finished columns without knowing which pairings the repair ruled out, so the repair is
undone. For the vertical rule, see [Unique values](../constructs/unique-values.md#top).

## May contain

| Tag                                            | Where               | What it holds              |
| :--------------------------------------------- | :------------------ | :------------------------- |
| [`<gen/>`](../generators/overview.md#top)         | inside `<sequence>` | Fields that must differ    |
| [`<sequence>`](../core-concepts/sequences.md#top) | inside `<env>`      | Sequences that must differ |
| [`<mix>`](../constructs/mix.md#top)               | inside `<env>`      | A named mix that must differ from the rest |
| [`<switch>`](../constructs/switch.md#top)         | inside `<env>`      | A named switch that must differ from the rest |

## See also

- **[Unique values](../constructs/unique-values.md#top)** — `uniq`, the vertical twin: whole rows
  that never repeat across the dataset.
- **[Sequences](../core-concepts/sequences.md#top)** — compound sequences and fields,
  the structures `<distinct>` operates on.
- **[Determinism & proportions](../core-concepts/determinism.md#top)** — why a fixed
  `seed` reproduces the same output, and what an exact share means.

---

← Previous: [Coherent & relational data](./coherent-data.md#top) · **[Contents](../README.md#top)** · Next: [Reading files & CSV](./files-and-csv.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/guides/distinct)**
