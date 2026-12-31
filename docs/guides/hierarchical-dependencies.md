<a name="top"></a>

**English** · [Русский](../ru/guides/hierarchical-dependencies.md#top) · [Español](../es/guides/hierarchical-dependencies.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/guides/hierarchical-dependencies)**

← Previous: [A pack read line by line](../compute/walkthrough.md#top) · **[Contents](../README.md#top)** · Next: [Coherent & relational data](./coherent-data.md#top) →

---

# Hierarchical dependencies

An ordinary fake-data library fills every field independently. TDC ties
[sequences](../core-concepts/sequences.md#top) together in a **parent → child**
relationship: a child's values are generated **only on the rows where the parent took a
given value**, and any percentages inside the child are measured against the size of that
**filtered subset**, not against the whole `count`.

That is what lets one declarative config model a real dependent distribution: male names
only for men, a diagnosis that follows from sex, children with no spouse.

> [!NOTE]
> Example outputs below are illustrative. The exact _values_ a generator emits can
> change from one core version or seed to the next; what the feature guarantees is the
> **counts** and the **structural rules** — which rows get filled and which stay empty.

![](../img/guides/parent-child.svg)

*40 real rows. The parent takes A or B; each parent value has its own child alphabet, and no row ever mixes them.*

- **drawn** — rows where the parent chose A — the child below is always 1, 2, or 3
- **alt** — rows where the parent chose B — the child below is always 7 or 8

## The problem: independent fields make impossible pairs

To see why [`parent`](../reference/attributes.md#top) matters, look at what happens
**without** it. Two [`text`](../generators/text.md#top) sequences, country and city,
declared independently:

```xml
<env count="8" seed="demo">
    <sequence name="Country"><gen type="text" value="Russia,France" percent="50,50"/></sequence>
    <sequence name="City"><gen type="text" value="Moscow,Paris" percent="50,50"/></sequence>
</env>
<block><line><data>${{Country}}: ${{City}}</data></line></block>
```

`tdcv2 demo.tdc`

```
Russia: Moscow
France: Moscow
Russia: Paris
France: Paris
France: Moscow
Russia: Paris
Russia: Moscow
France: Paris
```

Each field rolls its own dice. Rows 2, 3, 5 and 6 are the problem: **France: Moscow
and Russia: Paris** — Moscow in France, Paris in Russia. For a test that checks that
the city belongs to its country, that data is garbage, and the more rows you generate,
the more impossible pairs you get.

## The fix: `parent`

Give each country its own city generator, filtered with `parent="Country.Value"`.
Now a city is chosen **only** on the rows where the country matches:

```xml
<env count="8" seed="demo">
    <sequence name="Country"><gen type="text" value="Russia,France" percent="50,50"/></sequence>
    <sequence name="CityRU" parent="Country.Russia"><gen type="text" value="Moscow,Kazan"/></sequence>
    <sequence name="CityFR" parent="Country.France"><gen type="text" value="Paris,Lyon"/></sequence>
</env>
<block><line><data>${{Country}}: ${{CityRU}}${{CityFR}}</data></line></block>
```

`tdcv2 demo.tdc`

```
Russia: Moscow
France: Lyon
Russia: Kazan
France: Lyon
France: Lyon
Russia: Moscow
Russia: Kazan
France: Paris
```

The `Country` column is unchanged (same [`seed`](../core-concepts/determinism.md#top)),
but now the city always fits: Russia gets only `Moscow`/`Kazan`, France only
`Paris`/`Lyon`. The impossible pairs are gone. On any given row exactly one of the two
city generators is active and the other is empty, so `${{CityRU}}${{CityFR}}` yields a
single city.

## How it works

1. Declare the **parent** with a distribution
   ([`text`](../generators/text.md#top) with [`percent`](../generators/text.md#top),
   [`template`](../generators/template.md#top), or any type).
2. Declare the **child** with
   [`parent="Parent.Value"`](../reference/attributes.md#top).
3. The child materializes **only on rows where `Parent == Value`**. On every other row
   its value is undefined — an empty string in
   [interpolation](../core-concepts/output-formatting.md#top).
4. Any percentages inside the child are measured against the number of **active**
   rows — the filtered subset.

> [!NOTE]
> **The value compared is the one the parent DREW**
>
>
> `parent="Parent.Value"` is answered before the
> [formatting layer](../guides/masks-and-case.md#top) runs, so it compares against the value
> the parent's generator produced — not the one the row prints. A parent written
> `<gen type="text" value="alpha,beta" case="upper"/>` prints `ALPHA`, and the child that
> follows it must still say `parent="Kind.alpha"`. The printed spelling matches no row, and TDC
> warns about it:
>
> ```text
> warning[TDC216]: "Kind" never produces "ALPHA", so this sequence is drawn on no row
> help: did you mean "alpha"?
> note: "Kind" draws: alpha, beta. parent= compares the value drawn, before case= or mask= changes how it prints.
> ```
>
> The same holds for `mask=`, `missing=`, and `anomaly=`: the child looks at the value from
> before them.
>
> A column in an env-level [`<uniq>` or `<distinct>`](../constructs/unique-values.md#top) group is
> the exception. The group can replace the drawn value, so a child declared below the group
> follows the value the group left in the row.
>
> The same exception applies inside [`<pool per="Day">`](../pools/per-group.md#top). One table
> serves every row that prints the same day, so `parent="Day.…"` looks at the printed value.
>

## Names by gender

The classic case: men need male names, women need female names. One shared name
generator can't do it — it doesn't know the row's gender. Two name generators, each
under its own `parent`, can:

```xml
<env count="8" seed="users">
    <sequence name="Gender"><gen type="text" value="Male,Female" percent="60,40"/></sequence>
    <sequence name="MaleName" parent="Gender.Male"><gen type="template" value="person.male.firstName"/></sequence>
    <sequence name="FemaleName" parent="Gender.Female"><gen type="template" value="person.female.firstName"/></sequence>
</env>
<block><line><data>${{Gender}}: ${{MaleName}}${{FemaleName}}</data></line></block>
```

`tdcv2 demo.tdc`

```
Female: Therese
Female: Tanya
Male: Louis
Male: William
Male: Wyatt
Male: Zachary
Female: Betty
Male: Joseph
```

- `Gender` at `count="8"` yields 5 `Male` + 3 `Female`. A 60/40 split is exact in every 10
  rows, 6 + 4, and eight rows are a part of such a ten — see
  [`percent`](../core-concepts/determinism.md#top).
- `MaleName` is filled **only** on male rows (the `person.male.firstName` template
  draws from the male dictionary); on female rows it's empty.
- `FemaleName` works symmetrically: it's filled only on female rows.
- Concatenating `${{MaleName}}${{FemaleName}}` leaves exactly one name per row, and it
  always matches the gender — never `Male: Patricia`.

## Probability within a subset

"30% of them are fans" — 30% of **whom**? If only Russians can be fans and you take
30% of everyone, the real share of Russian fans comes out halved. Put the
[`percent`](../generators/text.md#top) on the child and it applies to the filtered rows:

```xml
<env count="200" seed="demo">
    <sequence name="Country"><gen type="text" value="RU,US" percent="50,50"/></sequence>
    <sequence name="FootballFan" parent="Country.RU"><gen type="text" value="Yes,No" percent="30,70"/></sequence>
</env>
<block><line><data>${{Country}} -> [${{FootballFan}}]</data></line></block>
```

`tdcv2 demo.tdc  (first 10 rows)`

```
RU -> [No]
US -> []
RU -> [No]
US -> []
US -> []
RU -> [No]
RU -> [No]
US -> []
RU -> [Yes]
US -> []
```

<!-- doc-check: 200 rows, 30 lines match /Yes/ -->
<!-- doc-check: 200 rows, 70 lines match /No/ -->
<!-- doc-check: 100 rows, 15 lines match /Yes/ -->
<!-- doc-check: 100 rows, 35 lines match /No/ -->

On US rows `FootballFan` is empty — the generator never fires there. Counting all 200
rows, column by column:

| What                            | Result             |
| :------------------------------ | :----------------- |
| `Country`                       | 100 RU + 100 US    |
| `FootballFan` among **RU** rows | 30 `Yes` + 70 `No` |
| `FootballFan` among **US** rows | 100 empty          |

The 30/70 split was measured against the **100** RU rows — "30% of Russians are fans",
not "30% of all 200 rows" (which would be 60 `Yes`). The split is exact in every 10 RU
rows, so it holds in a short run too: at `count="100"` there are 50 RU rows, and they are
exactly 15 `Yes` + 35 `No`.

### Variation — a different split, same subset

Change nothing but the child's percentages, to `percent="50,50"`:

```xml
<sequence name="FootballFan" parent="Country.RU"><gen type="text" value="Yes,No" percent="50,50"/></sequence>
```

`tdcv2 demo.tdc  (counts over 200 rows)`

```
FootballFan among RU rows:  50 Yes + 50 No
FootballFan among US rows:  100 empty
```

You now get exactly **50 `Yes` + 50 `No`** among the same 100 RU rows — half of the
subset, not half of `count`. The US rows stay empty. This is why the percentage lives
on the child: it always scales to the parent-filtered slice.

## Declaration order

A parent **must** be declared before its child in the document. Declare them the other
way around and rendering fails immediately:

```xml
<env count="8" seed="demo">
    <sequence name="City" parent="Country.Russia"><gen type="text" value="Moscow,Kazan"/></sequence>
    <sequence name="Country"><gen type="text" value="Russia,France" percent="50,50"/></sequence>
</env>
```

`tdcv2 demo.tdc`

```
error[TDC035]: parent sequence "Country" is not declared before this sequence
 --> demo.tdc:3:35
  |
3 |     <sequence name="City" parent="Country.Russia">…
  |                                   ^^^^^^^^^^^^^^
  |
note: Parent sequences must be declared earlier in the same <env>. Forward references and cycles are not supported.
```

The error names the offending line and column. Cyclic dependencies and forward
references aren't supported — the dependency graph is resolved top to bottom, so
parents always come first.

## `parent` without a value

`parent="Parent"` — with **no dot and no value** — means "any row where the parent has
a value at all", regardless of _which_ value. You rarely need it at the first level (a
top-level parent always has a value), but it's the right tool for deeper chains, where
a mid-level sequence is itself filtered and you want a grandchild only where that
mid-level one fired.

Here `Country` picks the US rows, `USCity` fills only those rows, and `USZip` should
appear wherever there **is** a US city, no matter which one — so it uses the valueless
form:

```xml
<env count="8" seed="demo">
    <sequence name="Country"><gen type="text" value="US,UK" percent="50,50"/></sequence>
    <sequence name="USCity" parent="Country.US"><gen type="text" value="New York,Chicago"/></sequence>
    <sequence name="USZip" parent="USCity"><gen type="regex" value="[0-9]{5}"/></sequence>
</env>
<block><line><data>${{Country}} | ${{USCity}} ${{USZip}}</data></line></block>
```

`tdcv2 demo.tdc`

```
US | New York 78249
UK |
US | New York 57932
UK |
UK |
US | Chicago 53976
US | New York 41341
UK |
```

`USZip` fires on every US row and nowhere else — `parent="USCity.New York"` would have
restricted it to New York alone. The valueless form says "inherit the parent's
filter, don't add my own", which is exactly what you want for a field that hangs off
whatever the parent produced.

> [!CAUTION]
> **`missing=` on the parent does not stop the child**
>
>
> "Any row where the parent has a value at all" is read as **any row the parent's own
> filter let through** — not as "any row where the parent came out non-empty". A parent
> that blanks some of its rows with [`missing=`](../guides/anomalies.md#top) still counts
> those rows as its own, so the child fills them:
>
> ```
> P=[]  C=[child]
> P=[b] C=[child]
> P=[]  C=[child]
> ```
>
> If the child must disappear together with the blanks, say so with a condition —
> `if="P !== ''"` is true exactly when `P` produced something — rather than relying on the
> valueless `parent=`. A bare `if="P"` is not the same test: it is also false where `P` holds the
> word `false`.
>

## Interaction with `if`

[`if` expressions](../reference/attributes.md#top) evaluate against the current row's
values. On a filtered-out row the child's value is undefined, which counts as empty —
and empty is false. So a condition on a child column automatically excludes the rows
where that child never fired, without an explicit parent check:

```xml
<env count="10" seed="demo">
    <sequence name="Country"><gen type="text" value="RU,US" percent="50,50"/></sequence>
    <sequence name="FootballFan" parent="Country.RU"><gen type="text" value="Yes,No" percent="30,70"/></sequence>
</env>
<block><line>
    <data>${{Country}} ${{FootballFan}}</data>
    <data if="FootballFan == Yes"> BUY</data>
</line></block>
```

`tdcv2 demo.tdc`

```
RU No
US
RU No
US
US
RU No
RU No
US
RU Yes BUY
US
```

The ` BUY` tag is printed only where `FootballFan == Yes`. US rows have an empty
`FootballFan`, which the comparison reads as false, so they come out without it — and you
never had to write `Country == RU` in the condition.

### A sequence with `if=` branches under a parent

`parent=` and [`if=` branches](../core-concepts/sequences.md#a-conditional-sequence) work
together: the parent decides which rows get a value, the branches decide which value. A row
outside the parent's rows takes no branch, not even the one without a condition:

```xml
<env count="6" seed="demo">
    <sequence name="Country"><gen type="text" value="RU,US" percent="50,50"/></sequence>
    <sequence name="Region" parent="Country.RU">
        <gen if="_count % 2 == 0" type="text" value="North"/>
        <gen type="text" value="South"/>
    </sequence>
</env>
<block><line><data>${{Country}} ${{Region}}</data></line></block>
```

`tdcv2 demo.tdc`

```
RU South
US
RU South
US
US
RU North
```

## A tree in the data, not in the config

`parent` relates one **sequence** to another. A different job comes up almost as often:
a record that points at _another record of the same kind_. An employee whose manager is
an employee, a comment replying to a comment, a category inside a category.

That is a column, not a construct — and the whole difficulty is one word: **cycles**. A
manager chain that loops will hang whatever renders it, and no amount of redrawing fixes
it, because the problem is in the shape rather than in any one value.

The fix is arithmetic, and it needs nothing new. Point every record at a **lower id than
its own**:

```xml
<env count="10" seed="tree" local="en">
    <sequence name="Id"><gen type="increment" value="1"/></sequence>
    <sequence name="Back"><gen type="number" value="1..4"/></sequence>
    <sequence name="ParentId"><compute><result>
        <choose>
            <when>
                <test><less_than><subtract><to_number><field name="Id"/></to_number><to_number><field name="Back"/></to_number></subtract><int v="1"/></less_than></test>
                <then>
                    <choose>
                        <when><test><equals><to_number><field name="Id"/></to_number><int v="1"/></equals></test><then><int v="0"/></then></when>
                        <otherwise><int v="1"/></otherwise>
                    </choose>
                </then>
            </when>
            <otherwise><subtract><to_number><field name="Id"/></to_number><to_number><field name="Back"/></to_number></subtract></otherwise>
        </choose>
    </result></compute></sequence>
    <sequence name="Author"><gen type="template" value="person.lastName"/></sequence>
</env>
<block>
    <line><data>${{Id}},${{ParentId}},${{Author}}</data></line>
</block>
```

`tdcv2 tree.tdc`

```
1,0,Thomas
2,1,Castro
3,1,Martinez
4,1,Patrick
5,3,Arnold
6,5,Enriquez
7,5,Ramirez
8,7,Wood
9,7,Bowers
10,7,Franklin
```

Read it as `id, parent_id, author`. `Back` is how far up the tree this record attaches —
one to four rows above itself — and the two `<choose>` branches handle the top of the
file: record 1 gets `0`, the root, and anything that would reach past it attaches to the
root instead.

What that guarantees, by construction rather than by luck:

- **No cycles.** Every arrow points at a smaller number, so following them always ends.
- **One root.** Only record 1 has no parent.
- **A live shape.** Record 1 has three children here and record 2 has none, because
  `Back` is drawn per row. Widen it to `1..20` for a flat, wide tree; narrow it to `1..2`
  for a deep, thin one.

The same column works for an org chart, a threaded comment tree, a bill of materials, or
nested categories. What the records _say_ is a separate question — comment text is just
[`text.paragraph`](../generators/template.md#top) and does not have to make conversational
sense for the tree to be a valid tree.

## See also

- **[Sequences](../core-concepts/sequences.md#top)** and
  [`parent`](../reference/attributes.md#top) — the mechanics behind the filter.
- **[Determinism & proportions](../core-concepts/determinism.md#top)** — how
  [`seed`](../core-concepts/determinism.md#top) keeps a run reproducible, and where
  [`percent`](../core-concepts/determinism.md#top) is exact.
- **[Coherent & relational data](coherent-data.md#top)** — parent → child by name lookup.

---

← Previous: [A pack read line by line](../compute/walkthrough.md#top) · **[Contents](../README.md#top)** · Next: [Coherent & relational data](./coherent-data.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/guides/hierarchical-dependencies)**
