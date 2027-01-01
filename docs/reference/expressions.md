<a name="top"></a>

**English** · [Русский](../ru/reference/expressions.md#top) · [Español](../es/reference/expressions.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/reference/expressions)**

← Previous: [Error codes](./errors.md#top) · **[Contents](../README.md#top)** · Next: [Comparison and truth](./comparison.md#top) →

---

# Expressions

One small language, read the same way everywhere it is used:

| Where             | It answers                                                                       |
| :---------------- | :------------------------------------------------------------------------------- |
| `if=`             | whether a `<gen>`, a `<data>`, a `<line>`, or a `<group>` takes part in this row  |
| `filter=`         | which members of a [pool](../pools/filter.md#top) this row may draw from             |
| `missing_when=`   | on which rows a value [may go missing](../guides/missing-data.md#top)                |
| `renew=`          | on which rows a [pool](../pools/per-group.md#top) is built anew                      |
| `that=` and `each=` of an `<assert>` | whether a [check on the data](../constructs/self-checking.md#top) holds |
| `expr=`           | the VALUE of a [`formula`](../generators/formula.md#top) column                      |
| a distribution parameter | the value of `mean`, `sd`, `lambda` … [on this row](../guides/statistical-distributions.md#a-parameter-can-follow-another-column) |

The last two keep the value the expression gives; all the others read it as a yes or no. Same
operators, same functions, same names for the same columns — which is what stops
a condition and a computed column from coming to mean different things by the same words.

```xml
<sequence name="Zone">
  <gen if="Country in [US, CA, MX]" type="text" value="NAFTA"/>
  <gen if="Country in [FR, DE]"     type="text" value="EU"/>
  <gen                              type="text" value="ROW"/>
</sequence>
<sequence name="Handling">
  <gen if="Weight > 20"      type="text" value="freight"/>
  <gen if="_count % 2 == 0"  type="text" value="courier-even"/>
  <gen                       type="text" value="parcel"/>
</sequence>
```

`tdcv2 shipping.tdc`

```
US NAFTA 2kg parcel
FR EU 14kg courier-even
CA NAFTA 7kg parcel
DE EU 30kg freight
MX NAFTA 5kg parcel
JP ROW 22kg freight
```

The last `<gen>` in each sequence has no `if=`, so it catches whatever the conditions above
did not — the same shape as an `else`.

## Values

| You write         | It means                                                                 |
| :---------------- | :----------------------------------------------------------------------- |
| `Country`         | the value that sequence produced on this row                             |
| `Person.Email`    | a field of a [compound sequence](../core-concepts/sequences.md#top)         |
| `Gender.Male`     | "is Gender currently Male?" — the same reading as `parent="Gender.Male"` |
| `Male`            | a **bare word**: a name that is no sequence is its own text              |
| `42`, `1.5`       | a number                                                                 |
| `'text'`          | a quoted string, when the text has spaces or looks like a name           |
| `_count`, `_last` | a [built-in](builtins.md#top) — the row number, the last-row flag           |

Inside quotes `\t` is a tab, `\n` a line break and `\'` the quote itself, so
`count(split(Row, '\t'))` counts the cells of a tab-separated line.

A number is written in the digits 0 to 9: `42`, `1.5`, `.5`, `-2`, `+2`, `1e6`. `0x1F` is not
one, in an expression or in any attribute that takes a number. A name may hold letters of any
script, digits, `_` and `$`, and may not start with a digit. The values of a list and of a
function are separated by commas, one between every two: `['US' 'CA']` and `max(1 2)` are
refused (`TDC100`, and `TDC294` in `expr=`).

A bare word is what lets `Gender == Male` be written without quotes. It also means a **typo
is compared as a word and matches nothing**, so `check` looks for typos:

- An unknown name on the left (`Gendr == Male`) or an unknown field (`Person.Emial`) is an
  error, [TDC215](errors.md#top).
- A word the column never produces (`Gender == Mal`, `Gender.Mal`) is a warning,
  [TDC216](errors.md#top), and the run goes on with a branch that no row takes.
- For a column drawn from a pack or a file, the config does not list the values, so a
  misspelled word is not reported.
- A word one slip away from a column's name (`Pirce` beside a column `Price`) is a warning,
  [TDC330](errors.md#top). If the word itself is meant, put it in quotes: `'Pirce'`.
- A word that is the name of a column is that column. In an `if=` or a `missing_when=` that
  decides a value, the column has to be declared above it, or it is an error,
  [TDC308](errors.md#top). In quotes it is the word: `Tier == 'Gold'` beside a column `Gold`.

## Whole numbers

A double holds every integer up to 2⁵³ and then starts skipping, so an expression built on
doubles alone answers this way:

`what a double says about two different numbers`

```
9007199254740993 == 9007199254740992   true
9007199254740993 -  9007199254740992   0
```

Both wrong, and wrong without a word — which for a data generator is the worst kind of wrong,
because the run finishes and the file looks fine. So an operand that IS a whole number is
carried as one, and only becomes a double when something asks it to:

| | |
| :--- | :--- |
| a literal without a point or an exponent | stays whole |
| a column whose value reads as digits | compares as whole against another whole |
| `+ - * %` on two whole numbers | stay whole |
| `abs` `round` `floor` `ceil` `trunc` on a whole number | stay whole — rounding a whole number is that number, whatever its size |
| `min` `max` `sum` while every argument is whole | stay whole |
| `/` | **always** floating point — division is not closed over the whole numbers |
| anything handed to `sqrt`, `log`, `sin`… | becomes a double, because those have no exact answer to give |

The domain is signed 64-bit, the same as the [compute layer](compute.md#top) — the widest integer
all five implementations hold natively. An arithmetic RESULT past it is a refusal, in the same
words compute uses, rather than a quiet slide back into floating point:

`tdcv2 ledger.tdc`

```
tdcv2: integer overflow: 9223372036854775808 is outside the signed 64-bit range
```

The refusal comes from the run, not from `check`: both operands are inside the domain and only
the answer is not, so there is nothing for the validator to prove.

A LITERAL wider than the domain is a different thing, and it is a double. `1 / 0 >
100000000000000000000` is how you write "bigger than any whole number we hold", and it works;
the price is that two literals that round to the same double compare equal, so
`10000000000000000000 == 10000000000000000001` is **true**. Write such a value as text if you
mean an identifier rather than a number.

One edge worth knowing: −2⁶³ can be reached by arithmetic but not written as a literal, since
`-9223372036854775808` is a minus sign applied to a magnitude one past the largest positive.

## Fractions

Numbers of up to fifteen digits are counted as they are written: `0.1 + 0.2` is `0.3`, and
`100 * 1.1 > 110` is false. That holds for `+ - * / %`, for comparisons, for `pow` with a whole
exponent, and for `sum`, `mean`, `median` and `stddev`. A number with more digits, such as `1 / 3` or
`sqrt(2)`, is a double of about sixteen digits, and so is what is computed from it.

A fraction is printed with the shortest digits that read back as the same number. An exponent appears
only from `1e+21` up and below `1e-6`. `decimals=` on the [formula](../generators/formula.md#top) rounds
the number that would be printed, a half away from zero: `56.025` becomes `56.03`.

A text column takes part in arithmetic when its text is a number: `42`, `.5`, `1e3`, `0x10`. Text such
as `1,5` or `1 000` is not one.

## Operators

| Group      | Operators                        |
| :--------- | :------------------------------- |
| comparison | `== != === !== < > <= >=`        |
| logic      | `&& \|\| !`                      |
| arithmetic | `+ - * / %`                      |
| membership | `in`                             |
| choice     | `a ? b : c`                      |

`&&` and `||` stop as soon as the answer is known: after a false left side of `&&`, or a true
one of `||`, the right side is not computed. So `N > 0 && 10 % N == 0` is safe on a row where
`N` is 0.

`+` **adds** whenever both sides read as numbers, and every column reads as text, so
`Price + Delivery` on two decimal columns is arithmetic and not a joined string. It
concatenates only when a side is genuinely not a number — `'a' + 'b'` is `ab`. To join
values deliberately, put them next to each other where they are printed:
`${{First}} ${{Last}}`.

`==` asks whether both sides are the same **number**; `===` asks whether they print the same
**characters**. Every column is text, so the two questions are genuinely different — see
[Comparison and truth](comparison.md#top), which also settles what counts as true for a bare
`if="Flag"`.

> [!CAUTION]
> **`%` is Euclidean, and that is not what your language does**
>
> `-3 % 2` is **1** here. JavaScript, Java, C# and Rust all answer −1; Python answers 1.
>
> A negative DIVISOR is where Python parts company too: `7 % -3` is **1** here and −2 there.
> The result never carries a sign — it is always in `0 … |divisor| - 1`.
>
> The reason is not taste. The [compute layer](compute.md#top) already had `<mod>` and already
> answered 1, so a `%` that borrowed the host convention would make one engine give two
> different answers to the same question depending on which layer you reached for.

`in` takes a list on its right. A single quoted value or a column there works as `==`. A
`[…]` list anywhere else raises [TDC259](errors.md#top). Comparison inside it is as loose as `==`, so a text column against a
list of numeric words still matches.

```xml
<gen if="Country in [US, CA, MX]" .../>   <!-- instead of three == joined by || -->
```

An expression can be as long as you need: a sum, a row of `||` and a ladder of
`A ? 1 : B ? 2 : 3` have no limit on the number of their parts. Nesting has one, 32 levels, and
past it `check` reports [TDC100](errors.md#top). A level is a bracket, the middle of `A ? … : B`, and
every sign after the first in a row of them, as in `!!A`.

## Functions

| Function                   | Takes  | Gives                                            |
| :------------------------- | :----- | :----------------------------------------------- |
| `abs(x)`                   | 1      | magnitude                                        |
| `ceil(x)` `floor(x)`       | 1      | up / down to a whole number                      |
| `trunc(x)`                 | 1      | toward zero — `trunc(-7.5)` is −7, `floor` is −8 |
| `round(x)`                 | 1      | nearest, a half **away from zero**               |
| `min(…)` `max(…)`          | 1 or more | smallest / largest                            |
| `len(s)`                   | 1      | how many characters                              |
| `is_empty(s)`              | 1      | whether the text is empty — [asked of a column](../generators/formula.md#top), it does not blank the formula |
| `starts_with(s, p)`        | 2      | prefix test                                      |
| `ends_with(s, p)`          | 2      | suffix test                                      |
| `contains(s, p)`           | 2      | substring test                                   |
| `lower(s)` `upper(s)`      | 1      | case                                             |
| `split(s, sep)`            | 2      | text cut into a list — see [Lists inside one row](#lists-inside-one-row) |
| `join(list, sep)`          | 2      | a list back into text                            |
| `count(list)`              | 1      | how many elements                                |
| `at(list, i)`              | 2      | the i-th element, counting from **zero**         |
| `sum(list)`                | 1      | the total — stays whole while every element is   |
| `mean(list)` `median(list)`| 1      | average, and middle value                        |
| `stddev(list)`             | 1      | **population** standard deviation, divided by n  |
| `sqrt(x)`                  | 1      | square root                                      |
| `pow(x, y)`                | 2      | x raised to y                                    |
| `exp(x)`                   | 1      | e raised to x                                    |
| `log(x)` `log10(x)`        | 1      | natural / base-10 logarithm                      |
| `sin(x)` `cos(x)` `tan(x)` | 1      | circular functions, in **radians**               |
| `asin(x)` `acos(x)` `atan(x)` | 1   | their inverses, giving radians                   |
| `atan2(y, x)`              | 2      | the angle of the point (x, y), over (−π, π]      |
| `sinh(x)` `cosh(x)` `tanh(x)` | 1   | hyperbolic functions                             |
| `cbrt(x)`                  | 1      | cube root — works on negatives, unlike `pow`     |
| `expm1(x)` `log1p(x)`      | 1      | eˣ−1 and log(1+x), kept accurate near zero       |
| `log2(x)`                  | 1      | base-2 logarithm — exact on a power of two       |
| `asinh(x)` `acosh(x)` `atanh(x)` | 1 | inverse hyperbolic functions                     |
| `hypot(x, y)`              | 2      | vector length, without overflowing on the way    |
| `hash(n, salt)`            | 2      | a repeatable value in [0, 1) from a pair of numbers |
| `noise(t, scale, salt)`    | 3      | smooth drift: a fresh value every `scale` rows, eased between |
| `gauss(x, c, w)`           | 3      | bell centred on c: `exp(-((x - c) / w)²)`        |
| `clamp(x, lo, hi)`         | 3      | x held inside [lo, hi]; lo > hi means the ceiling wins |
| `lerp(a, b, t)`            | 3      | t of the way from a to b; exact at both ends, extrapolates outside |
| `sign(x)`                  | 1      | −1, 0 or 1                                       |
| `erf(x)` `erfc(x)`         | 1      | the error function and its complement            |
| `gamma(x)` `lgamma(x)`     | 1      | Γ(x), and log \|Γ(x)\| for when Γ overflows       |
| `beta(a, b)`               | 2      | Γ(a)Γ(b)/Γ(a+b)                                  |
| `digamma(x)`               | 1      | ψ(x), the derivative of log Γ                    |
| `zeta(s)`                  | 1      | the Riemann zeta function, for real s            |
| `degrees(x)` `radians(x)`  | 1      | between the two ways of writing an angle         |
| `prev(Column, initial)`    | 2      | that column one row back — needs `mode="sequential"`, see below |

The operators — comparisons, the logical connectives and arithmetic — give the double nearest to
the exact answer, so the five implementations cannot disagree about them. The
FUNCTIONS in the table above are the ones TDC computes itself, which is why each carries an
accuracy bound rather than a promise of exactness.

> [!NOTE]
> **Two rules worth knowing before you rely on them**
>
> **`round` sends a half away from zero.** `round(0.5)` is 1 and `round(-0.5)` is −1.
> JavaScript rounds a half toward +∞, Python rounds to even, Java rounds half up: three hosts,
> three answers, none symmetric. TDC states its own so a column of negatives behaves like a
> column of positives.
>
> **`len` counts code points.** `len("😀")` is 1, not the 2 that UTF-16 would give — but a
> family emoji built from several code points counts as several. Grapheme clusters would be
> the human answer and need a Unicode segmentation table that not every implementation can
> carry, so the portable unit wins. `len("10")` is 2: a string function reads its argument as
> text, never as a number.

## Repeatable randomness, and shapes to put it in

Five of the functions above exist for one job: building a value that VARIES the way real
data varies, without drawing at random. Each is a plain calculation on its arguments, so
the same arguments always give the same answer, in every implementation.

### `hash(n, salt)` — a repeatable value in [0, 1) from a pair of numbers

The one to reach for when every row wants its own coefficient:

```xml
<tdc><env count="5" seed="w">
  <sequence name="N"><gen type="increment" value="1"/></sequence>
  <sequence name="Amp"><gen type="formula" decimals="4"
       expr="1.4 * (0.94 + 0.12 * hash(N, 12.9))"/></sequence>
</env><block><line><data>${{N}},${{Amp}}</data></line></block></tdc>
```

```
1,1.3862
2,1.4128
3,1.4559
4,1.4518
5,1.4734
```

`salt` is what makes two columns of the same row differ: `hash(N, 1)` and `hash(N, 2)` are
unrelated sequences, so one row can carry several independent coefficients without a
second seed.

It replaces the shader trick — `sin(n * 12.9898) * 43758.5453`, minus its floor — that
config writers reach for. That trick is safe HERE, because TDC computes its own `sin` and
the five implementations agree on it to the last bit. What it costs is two transcendental
calls a row, which are computed in software, and a line nobody can read. `hash` is integer
arithmetic and says what it is.

### `noise(t, scale, salt)` — smooth drift

A fresh value every `scale` rows, eased between. This is what a wandering baseline
actually is, and three modulated sine waves cannot do it: measured over 4,096 samples, the
sines put 74.6 per cent of their power into three frequency bins where this puts 51.5.

```xml
<sequence name="Drift"><gen type="formula" expr="0.3 * (noise(_count, 300, 7) - 0.5)"/></sequence>
```

Two properties worth relying on, both exact rather than approximate:

- **At a lattice point the value IS `hash` there.** `noise(k * scale, scale, salt)` equals
  `hash(k, salt)` — the same bits, not the same to within an ulp — because the easing
  interpolates with `a * (1 - u) + b * u`. A cell boundary is therefore continuous.
- **The midpoint of a cell is the plain average of its ends.**

A `scale` of zero divides by zero and gives NaN, the same answer `sqrt(-1)` gives here. In
a column that is refused by name rather than printed, because a file full of `NaN` nobody
was warned about is worse than a run that stops.

### `gauss(x, c, w)` — a bell centred on `c`

`exp(-((x - c) / w)²)`: 1 at the centre, falling away on both sides, `w` sets the width.

```xml
<tdc><env count="7" seed="w">
  <sequence name="X"><gen type="increment" value="1"/></sequence>
  <sequence name="G"><gen type="formula" decimals="4" expr="gauss(X, 4, 1.5)"/></sequence>
</env><block><line><data>${{X}},${{G}}</data></line></block></tdc>
```

```
1,0.0183
2,0.1690
3,0.6412
4,1.0000
5,0.6412
6,0.1690
7,0.0183
```

Not a probability density — it is not scaled to integrate to one. It is the SHAPE, for
multiplying something else by.

### `clamp(x, lo, hi)` — hold a value inside a range

The guard rail on anything that accumulates. **If `lo` is greater than `hi`, the ceiling
wins**: `clamp(x, 9, 2)` is 2 for every `x`. The order matters and is stated rather than
left to whichever comparison the implementation happens to make first — the reference and
its four ports disagreed about it once, and a shared fixture is what caught it.

### `lerp(a, b, t)` — `t` of the way from `a` to `b`

**Exact at both ends**: `lerp(10, 20, 0)` is exactly 10 and `lerp(10, 20, 1)` is exactly
20. That is the reason it exists rather than being written out by hand: the natural
spelling `a + (b - a) * t` misses `b` at `t = 1` in 41 per cent of 200,000 random pairs,
because the subtraction loses low bits the addition cannot put back. This computes
`a * (1 - t) + b * t`, which cannot.

Outside [0, 1] it extrapolates rather than refusing — `lerp(10, 20, 2)` is 30 — because a
value that ran past its range is usually the caller's arithmetic, not a mistake, and
`clamp` is right there for when it is.

## A column that reads its own past

Every function above answers from ONE row. `prev(Column, initial)` is the exception: it
reads `Column` from the row before this one. On the first row, and after a row where `Column`
came out empty, it gives `initial` instead. That is what a random walk needs — each row is the previous row plus a step —
and what no expression could say before.

```xml
<env count="3600" seed="p001" mode="sequential">
  <sequence name="RR">
    <gen type="formula" decimals="3"
         expr="clamp(prev(RR, 700) + (hash(_count, 3) - 0.5) * 180, 350, 1400)"/>
  </sequence>
</env>
```

`prev` takes the column NAME, unevaluated. Writing `RR` anywhere else in that expression
would give you THIS row's value, which is the one thing `prev` exists to look past.

**It needs `mode="sequential"` on `<env>`, and says so if you forget.** The mode is a
promise that row N is computed after row N−1. Without it the engine is free to resolve any
row without touching the one before — that is how it streams a run larger than memory —
so `prev()` would be reading a row that does not exist yet.

> [!CAUTION]
> **`mode="sequential"` and `order="sequential"` are different things**
>
> `order="sequential"` on a `<gen>` walks that generator's values in the order they are
> written, instead of drawing at random. It is about ONE column's values.
>
> `mode="sequential"` on `<env>` is about the whole RUN: rows are computed one after another.
> The words match; the subjects do not.

What the mode costs, and what it refuses:

- The run is held in memory (engine 1), and the column-at-a-time optimisations are off.
  That is the honest price of a column that reads its own past, and only a config that
  asked for it pays.
- `mode="sequential"` together with `engine="2"` or `engine="3"` is refused, naming both
  attributes. Those engines resolve any row without the one before it — that is their
  design — so the two cannot both be honoured.
- `prev()` inside an `if=` is refused as well (`TDC331`), and so is `prev()` inside a `filter=`, an
  assert or a distribution parameter — a condition is answered per row, and the engine answering it may take the rows in
  any order. The refusal says so rather than pointing at `mode="sequential"`, which in this
  case is already there. Compute the lookback in a `<gen type="formula">` and test that
  column instead.

Everything else still works beside it: `percent=`, `uniq` and `distinct` are unaffected,
because columns are registered in declaration order and that is the same order `prev()`
depends on.

## Lists inside one row

A sequence with `repeat=` puts several values in one field, joined by its `separator=`. Printed,
and compared with `==`, the field is that joined text. The list functions read it as a list
instead: `sum`, `mean`, `median`, `stddev`, `count`, `at`, `join`, `min` and `max`, handed the
column by name, get its elements. The fields of a [per-row pool](../pools/per-row.md#top) read the
same way.

An empty list has a `count` and a `sum` of `0`. It has no `mean`, `median`, `stddev`, `min` or `max`, so
those leave the cell empty, and a condition on them is false.

A list stays a list wherever it comes from: a field of a compound sequence
(`count(P.tags)`), an `if=` branch, a `<mix>` or a `<switch>`, a pool. And you can ask about it
in any expression: `expr=`, `if=`, `filter=`, `missing_when=`, `renew=`, an `<assert>`, a
distribution parameter.

```xml
<sequence name="Prices">
  <gen type="number" value="10..200" repeat="3" separator=","/>
</sequence>
<sequence name="Basket">
  <gen if="sum(Prices) > 300" type="text" value="large"/>
  <gen type="text" value="ordinary"/>
</sequence>
```

A column may hold a list on some rows only. A single value is a list of one element, and an
empty cell is an empty list:

```xml
<tdc>
  <env count="4" seed="demo" local="en">
    <sequence name="Kind"><gen type="text" value="retail,bulk"/></sequence>
    <sequence name="Qty">
      <gen if="Kind == 'bulk'" type="number" value="10..90" repeat="2..4" separator=";"/>
      <gen type="number" value="1..9"/>
    </sequence>
    <sequence name="N"><gen type="formula" expr="count(Qty)"/></sequence>
    <sequence name="Sum"><gen type="formula" expr="sum(Qty)"/></sequence>
  </env>
  <block><line><data>${{Kind}} | ${{Qty}} | ${{N}} | ${{Sum}}</data></line></block>
</tdc>
```

`tdcv2 qty.tdc`

```
bulk | 69;87;34;77 | 4 | 267
bulk | 72;89;79 | 3 | 240
retail | 9 | 1 | 9
bulk | 80;62 | 2 | 142
```

One exception: over a column that never holds a list, a formula keeps
[its own rule](../generators/formula.md#an-empty-source-makes-an-empty-answer), and an empty cell
leaves `count(N)` empty too. In a condition `count(N) == 0` is true there.

A value glued together from several parts is text, even when one of the parts is a list. To
count its elements, give that part a name: `count(P.tags)`, not `count(P)`.

Every other function and every operator still sees the text: `len(Prices)` counts its
characters, separators included. `split` is for text that is not a list column, such as
`split(Code, '-')`.

`min` and `max` read lists and single values in any order: `max(Prices)`, `max(1, 9, 4)` and
`max(Prices, 100)` all work, and a list counts by its elements. When one of the values is text,
such as `n/a`, there is no answer: a formula stops the run and names the column, and a condition
is false. An empty separator cuts into single characters, the same unit `len` counts, so
`count(split(s, ''))` and `len(s)` never disagree.

> [!NOTE]
> **`at` counts from zero, and refuses an index that is not one**
>
> `at(list, 0)` is the first element. **Past the end is empty text** — deliberately, because
> `repeat="1..4"` makes rows of different lengths on purpose, and asking for the third element
> of a two-element row is a real question with an empty answer. Use `count(list)` to ask
> first.
>
> Everything else is refused rather than answered with that same empty string: a negative
> index, a fractional one, an index that is not a number, and a subject that is not a list:
>
> ```xml
> <gen if="at(Code, 1) > 100" …/>     <!-- refused: TDC260 — Code holds one value -->
> <gen if="at(Prices, 1) > 100" …/>   <!-- Prices is a repeat= list: its second element -->
> ```
>
> `Code` holds one value per row, so the first line asks for the second element of something
> that has no elements. Written-out mistakes are caught by `tdcv2 check` before a row exists; an
> index worked out at run time — `at(list, _count - 1)` — is checked as the row is built.

## Why TDC computes its own transcendentals

IEEE-754 gives `+ - * /` and `sqrt` exactly one legal answer each, so every language agrees
about them. It says nothing about `sin`, `cos`, `exp`, `log` or `pow` — each libm picks its
own algorithm — and the gap is measurable, not theoretical:

| | `tan(1)` |
| :--- | :--- |
| Node | `3ff8eb245cbee3a6` |
| Python | `3ff8eb245cbee3a5` |

Sixteen of seventy-seven sampled values disagree somewhere across the five implementations.
In a `timeseries` that never shows, because every number is rounded to a decimal string
before it becomes output — the last bit dies on the way out. A comparison has no rounding
step, so that bit becomes a different row, and a different file, on a tool whose whole
promise is that five implementations produce the same bytes.

So TDC computes these itself, the way it already computes its own random numbers rather than
trusting each language's. Every one lands within **4 ulp** of the true value, whatever the size
of the argument. And, far more importantly, all of them land on the **same** double in all five.
Matching any particular libm is not the goal and could not be: the libms do not match each
other.

The bounds are checked rather than claimed, on a grid of points for each function. The ends of
an interval are where it matters: a series truncated two terms early is invisible in the middle
of an interval and thirteen ulp out at the edge, which is exactly the bug the check was
written after.

Most are closer than that: `gamma`, `beta` and `zeta` stay within 1 ulp, `pow`, `erf`, `lgamma`
and `digamma` within 2, `erfc` within 3. The size of an angle costs nothing either:
`sin(1000000000)` is as close as `sin(1)`.

```xml
<sequence name="Month"><gen type="increment" value="1"/></sequence>
<sequence name="Load">
  <gen if="cos(Month / 2) > 0.5"  type="text" value="peak"/>
  <gen if="cos(Month / 2) < -0.5" type="text" value="trough"/>
  <gen                            type="text" value="normal"/>
</sequence>
<sequence name="Tier">
  <gen if="pow(2, Month) > 100" type="text" value="large"/>
  <gen                          type="text" value="small"/>
</sequence>
```

`tdcv2 seasonal.tdc`

```
1 peak small
2 peak small
3 normal small
4 normal small
5 trough small
6 trough small
7 trough large
8 trough large
```

That file was run through all five implementations and produced those bytes in every one.

Two things follow from computing them rather than borrowing them. `pow` rounds once, at the end,
so a whole answer comes out whole: `pow(10, 3)` is exactly 1000 rather than 999.9999999999998,
and `pow(100, 0.5)` is exactly 10. A config comparing against a round number would have noticed.
And the circular functions take **radians**, with no degree variant: one convention, stated once.

### The pair that exists because subtraction loses things

`expm1` and `log1p` are not shorthands for `exp(x) - 1` and `log(1 + x)`. They are those
expressions computed so that the answer survives:

`near zero, the definitions return nothing`

```
expm1(1e-20)   1e-20        exp(1e-20) - 1     0
log1p(1e-20)   1e-20        log(1 + 1e-20)     0
```

The second column is not a rounding error — it is the whole answer, gone. `1 + 1e-20` IS 1 as a
double, so the logarithm never sees the argument at all; and `exp(1e-20)` is 1.0000…, so the
subtraction cancels every digit that mattered. `asinh` and `atanh` are built on `log1p` for the
same reason, and inherit the accuracy.

`hypot` avoids the mirror-image problem at the other end of the range: `sqrt(x² + y²)` overflows
to infinity for x = 10²⁰⁰, though the answer is perfectly representable. And `log2` separates the
exponent before taking any logarithm, so `log2(8)` is 3 rather than 2.9999999999999996.

### The one place 4 ulp does not hold

Between two negative whole numbers, `lgamma` and `digamma` cross zero at points that are not
doubles. For the few doubles nearest such a point the answer is smaller than 10⁻¹³, and it is
right to about 10⁻²⁸ rather than to 4 ulp. The zeros of `lgamma` at 1 and at 2 come out exactly
zero.

## What is deliberately absent

**The mathematics a data generator has no business carrying.** `besselj`, `bessely`, `airy`,
`elliptic_k`, `elliptic_e` and `polygamma` are refused by name rather than guessed at:

`tdcv2 check seasonal.tdc`

```
error[TDC257]: besselj() is not available yet in an if expression
```

Note what it does NOT say: "did you mean `beta`?" Edit distance would have offered exactly
that, and the two name entirely different functions. A name on this list is answered with
the reason instead.

Each of these is a project rather than a function, and none has ever plausibly belonged in a
row predicate. They stay on the list so that a person who reaches for one gets an answer
rather than "unknown function".

**Loops and recursion.** The engine is chosen from the config before a row is generated,
[`preflight()`](../guides/large-outputs.md#top) estimates memory before the run, and `--jobs`
splits rows across workers. All three need to know the work per row without doing it. A loop
breaks all three, and what people reach for a loop to express — "is this row even?" — is
`%`.

**Bitwise operators.** `_count & 1` is `_count % 2` written for a machine. They parse, so
the message can name them, and then they are refused.

## When an expression is not enough

A [`<compute>` sequence](compute.md#top) has integer division, remainders, string surgery,
encodings and checksums. It produces a value like any other sequence, and `if=` then compares
that:

```xml
<sequence name="Checksum">
  <compute><result><mod><to_number><field name="Account"/></to_number><int v="97"/></mod></result></compute>
</sequence>
<sequence name="Flag">
  <gen if="Checksum == 0" type="text" value="divisible"/>
  <gen type="text" value="."/>
</sequence>
```

## The config is XML-shaped, but it is not XML

TDC does not expand entities, so `&lt;` is four literal characters rather than `<`. Write the
raw character:

```xml
<gen if="Weight > 20" .../>      <!-- yes -->
<gen if="Weight &gt; 20" .../>   <!-- no: TDC100, the entity is four characters -->
```

---

← Previous: [Error codes](./errors.md#top) · **[Contents](../README.md#top)** · Next: [Comparison and truth](./comparison.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/reference/expressions)**
