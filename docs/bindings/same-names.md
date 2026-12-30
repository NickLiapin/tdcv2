<a name="top"></a>

**English** · [Русский](../ru/bindings/same-names.md#top) · [Español](../es/bindings/same-names.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/bindings/same-names)**

← Previous: [Rust](./rust.md#top) · **[Contents](../README.md#top)**

---

# The same names everywhere

The five packages are one library with five front ends, and the object a finished run
hands back answers to the **same names in all of them** — spelled each language's own
way, meaning exactly the same thing.

This matters more here than a local habit would. Nobody reads this library on its own:
it is read beside the generator, and the example you are copying was as likely written
in another language as in yours. A reader crossing between them should not have to
translate the method names on the way.

| What it gives you            | TypeScript    | Python         | Java          | C#            | Rust           |
| ---------------------------- | ------------- | -------------- | ------------- | ------------- | -------------- |
| The whole run as text        | `toString()`  | `to_string()`  | `toString()`  | `ToString()`  | `to_string()`  |
| Every record, materialised   | `toArray()`   | `to_array()`   | `toArray()`   | `ToArray()`   | `to_array()`   |
| Every record, one at a time  | `iterate()`   | `iterate()`    | `iterate()`   | `Iterate()`   | `iterate()`    |
| One record by position       | `getAt(i)`    | `get_at(i)`    | `getAt(i)`    | `GetAt(i)`    | `get_at(i)`    |
| The run as columns, not rows | `toColumns()` | `to_columns()` | `toColumns()` | `ToColumns()` | `to_columns()` |
| Written to a file            | `writeFile()` | `write_file()` | `writeFile()` | `WriteFile()` | `write_file()` |
| The seed actually used       | `seedInfo()`  | `seed_info()`  | `seedInfo()`  | `SeedInfo`    | `seed_info()`  |
| What the run will cost       | `preflight()` | `preflight()`  | `preflight()` | `Preflight()` | `preflight(…)` |
| How many records it produces | `count()`     | `count`        | `count()`     | `Count`       | `count()`      |

Three cells do not carry the parentheses across. `count` reads a number the config already
fixed rather than computing anything, so Python and C# expose it the way those languages
expose a read — as a property, written without `()` — and C# exposes `SeedInfo` the same way.
Everything else is a method. Written `data.count()` in Python it raises `TypeError: 'int'
object is not callable`; written `data.count` it answers.

`preflight` needs an argument in Rust: whether the whole output will be held as one string. A
Rust `Tdc` is also the finished run, so to learn the cost before paying it, ask the plan — see
[Rust](rust.md#a-run-bigger-than-memory).

## The fields of a sequence, as one object

A record is flat in Python, Java, C# and Rust: a field of a compound sequence is read by its
full name, `Address.city`. When you want the whole address, ask the record for its nested
form. TypeScript gives every record nested.

| Language   | Nested record                        |
| ---------- | ------------------------------------ |
| Python     | `row.nested()`                       |
| Java       | `row.nested()`                       |
| C#         | `row.Nested()`                       |
| Rust       | `row.nested()`                       |
| TypeScript | `toArray()`, `iterate()`, `getAt(i)` |

A sequence can also print a value of its own and hold a named part beside it, as `AgeGroup`
does when it prints `Minor` and carries `<data name="scheme">`. The value keeps the name, and
the part stays under its full one: `AgeGroup` and `AgeGroup.scheme`.

## Your language's own spelling still works

Each package also has names of its own, and every one of them works. None of them is
deprecated.

| Also valid       | Where      |
| ---------------- | ---------- |
| `str(tdc)`       | Python     |
| `len(tdc)`       | Python     |
| `tdc[3]`         | Python     |
| `for row in tdc` | Python     |
| `to_list`        | Python     |
| `toList`         | Java       |
| `Rows`           | C#         |
| `this[int]`      | C#         |
| `rows`           | Rust       |
| `row`            | Rust       |
| `seed`           | Rust       |
| `Display`        | Rust       |
| `effectiveCount` | TypeScript |

So `data.to_list()` and `data.to_array()` are the same call in Python, and you should
write whichever reads better where you are. The table above is the one you can rely on
being there in **all five**.

> [!NOTE]
> **This is checked, not promised**
>
> `fixtures/cross-language/api.json` holds the table, and all five test suites read it.
> TypeScript, Python, Java and C# ask by reflection whether the member exists; Rust has no
> reflection, so its test names each one in code — the calls do not compile if a name goes
> missing — and compares its list against the same file.

---

← Previous: [Rust](./rust.md#top) · **[Contents](../README.md#top)**

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/bindings/same-names)**
