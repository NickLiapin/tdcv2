//! Checks a config before it runs, and reports what is wrong by stable code.
//!
//! This exists because "the same config produces the same data everywhere" is
//! only half a promise if one implementation accepts what another refuses. A
//! config that runs in Rust and fails in TypeScript is a portability bug even
//! when no value was ever wrong.
//!
//! The grammar is deliberately permissive — it lets any element nest anywhere —
//! so every rule about *where* a tag may live is owned here rather than by the
//! parser. That keeps the grammar shared and small while the rules stay
//! readable.
//!
//! Codes and their meanings come from the reference. Nothing is invented here: a
//! rule that exists in one implementation and not the other is exactly the
//! divergence this file is meant to prevent.

mod companions;
mod compute_check;
mod distinct_shares;
mod dynamic_params;
mod expr_reads;
mod list_names;
mod ordering;
mod pool_reads;
mod read_above;
mod row_links;
mod run_agrees;
mod tables;

pub use run_agrees::named_engine_refuses;
use run_agrees::{laid_out_on_disk, position_names, quoted_text, why_held};

use crate::expr::match_key::match_key;
use crate::format::whitespace::{self, Trimmed};
use crate::model::RowPoolCount;
use crate::sequence::pool;
use crate::sequence::row_pool;

use std::collections::{BTreeMap, BTreeSet};

use crate::date;
use crate::date::calendar;
use crate::distribution::percent_mask;
use crate::errors::Diagnostic;
use crate::expr;
use crate::expr::chain::{arms_of, chain_of, each_node, Operator};
use crate::format::{interpolate, mask, transforms};
use crate::generators::{
    accumulate, advanced_regex, counter, file, imperfections, number, regex, repeat, stat,
};
use crate::numbers;
use crate::output::column_type::ColumnType;
use crate::packs::pack_body::ENGINE_ATTRIBUTES;
use crate::packs::{template_paths, DataPacks};
use crate::stats::{dist_params, distribution};
use crate::unicode;

use expr_reads::{Verdict, VisibleNames};

/// A tag's attributes, unquoted and by name.
type Attrs = std::collections::BTreeMap<String, String>;
use crate::parser::ast::{constant_field_name, is_gen, Document, Element, Kind};
use crate::parser::config_builder::{DEFAULT_COUNT, DEFAULT_INJECT};
use crate::parser::lexer::Pos;

const TOKENS_HINT: &str =
    "Use Moment-like tokens such as YYYY-MM-DD, DD.MM.YYYY, L, LL, or bracket literals [text].";

/// The document versions this runtime understands.
const SUPPORTED_VERSION: &str = "0.1.0";

/// The code a run takes back: a seed given from outside fixes the file, and a run
/// without one prints the seed it drew. `check` and an editor are where it is shown.
pub const NO_SEED_CODE: &str = "TDC309";

pub fn validate(document: &Document) -> Vec<Diagnostic> {
    validate_with(document, None)
}

/// The same, with the packs a template address resolves against.
pub fn validate_with(document: &Document, packs: Option<DataPacks>) -> Vec<Diagnostic> {
    validate_in(document, packs, None)
}

/// The same again, plus the folder a relative `src=` resolves from — the config
/// file's own, not whatever directory the program was started in.
pub fn validate_in(
    document: &Document,
    packs: Option<DataPacks>,
    base_dir: Option<&str>,
) -> Vec<Diagnostic> {
    walk(document, packs.as_ref(), base_dir, Asked::default())
}

/// What the caller asks of the run, over what the config says.
#[derive(Clone, Copy, Debug, Default)]
pub struct Asked<'a> {
    /// The row count the run will ACTUALLY use, `--count`.
    ///
    /// Several warnings are arithmetic over the count — a share that rounds to less
    /// than one record, a `uniq` column too wide to hold — and one computed over the
    /// declared value while the run uses another is describing a run that is not
    /// happening. Measured before this existed: `--count 1000` on a `count="3"`
    /// config warned about 3 rows and generated 1000, and the mirror image said
    /// nothing at all about a run that really did ask for 0.99 of a record.
    pub count: Option<i64>,
    /// `--locale`, which the run takes instead of `<env local="…">`. Without it a config was checked
    /// against one language and rendered in another: refused for a name list the run would never
    /// open, or passed and then stopped at the first row.
    pub locale: Option<&'a str>,
    /// The project's own, from `tdcv2.config.json`, for a config that names none.
    pub default_locale: Option<&'a str>,
}

/// The same again for a run about to start, over the very packs it will draw from.
///
/// They come back with the verdict, so the folders are read once.
pub fn validate_run(
    document: &Document,
    packs: DataPacks,
    base_dir: Option<&str>,
    asked: Asked<'_>,
) -> (Vec<Diagnostic>, DataPacks) {
    let diagnostics = walk(document, Some(&packs), base_dir, asked);
    (diagnostics, packs)
}

/// The same for the body of a pack, written out as a config: the packs are the ones it came from.
pub(crate) fn check_body(document: &Document, packs: &DataPacks, locale: &str) -> Vec<Diagnostic> {
    let asked = Asked {
        locale: Some(locale),
        ..Asked::default()
    };
    walk(document, Some(packs), None, asked)
}

fn walk(
    document: &Document,
    packs: Option<&DataPacks>,
    base_dir: Option<&str>,
    asked: Asked<'_>,
) -> Vec<Diagnostic> {
    let locale = asked.locale.or(asked.default_locale).unwrap_or("en");
    let mut v = Validator {
        packs,
        base_dir: base_dir.map(str::to_string),
        document_max_length: regex::DEFAULT_MAX_LENGTH,
        count_override: asked.count,
        rows: i64::from(DEFAULT_COUNT),
        locale: locale.to_string(),
        locale_overridden: asked.locale.is_some(),
        ..Validator::default()
    };
    v.run(document);

    // What is wrong with the pack folders themselves: a file the scan read and could not place.
    if let Some(packs) = v.packs {
        v.diagnostics.extend(packs.header_warnings());
    }
    v.diagnostics
}

#[derive(Default)]
struct Validator<'p> {
    diagnostics: Vec<Diagnostic>,
    /// The sequences declared BEFORE the one being walked, without their fields — what the
    /// subject of a `<switch>` inside a `<case>` may name. The declaration-order rules of the
    /// derived columns read [`Validator::declared_above_listing`] instead.
    declared_order: Vec<String>,
    /// The sequence being walked right now, if it has a name.
    ///
    /// The declared lists deliberately exclude it — that is what makes "declared above"
    /// mean what it says — so a check needing to know whose column this is cannot read
    /// it there. `prev()` needs exactly that.
    current_sequence: Option<String>,
    locale: String,
    /// The caller asked for that locale, so the config's own does not change it.
    locale_overridden: bool,
    /// The run length from `<env count="…">`. Needed by checks whose answer
    /// depends on SIZE rather than shape — a `uniq` column costs nothing at a
    /// hundred rows and gigabytes at ten million.
    env_count: i64,
    /// How many rows the run makes, whoever says so: `--count`, `<env count=>` or
    /// neither.
    rows: i64,
    /// `<env mode="sequential">`, the one mode `prev()` works in.
    sequential: bool,
    /// Whether `<env>` names the in-memory engine, by mode or by number.
    in_memory: bool,
    /// `--count`, when the caller has one. See [`Asked`].
    count_override: Option<i64>,
    /// The packs a template address is looked up in, when the caller has them.
    /// Absent means addresses are taken on trust — a check that cannot be made
    /// is better skipped than guessed.
    packs: Option<&'p DataPacks>,
    /// Where a relative `src=` resolves from — the config file's own folder.
    base_dir: Option<String>,
    document_max_length: i32,
    /// Every sequence name the config declares — what an interpolation may refer
    /// to.
    declared_names: BTreeSet<String>,
    /// Dotted field names in DECLARATION order — `P.zeta`, `P.alpha`, not sorted.
    ///
    /// `declared_names` is a set, and a set has no order to lend a message. The reference lists
    /// a compound's fields the way the config writes them, so a reader matching the note against
    /// the `<sequence>` above reads down the same list; sorted, `zeta, alpha` came back as
    /// `alpha, zeta` and stopped being that list.
    declared_fields: Vec<String>,
    /// Of those, the ones declared at the TOP level — which is what a `filter=`
    /// compares against. A pool's members share no namespace with the run's.
    env_names: BTreeSet<String>,
    /// Field names per `<pool>`, and the sequences that draw a whole member.
    pool_fields: BTreeMap<String, Vec<String>>,
    /// The keys of `pool_fields` in the order the pools are declared — the order a note lists
    /// them in and a near name is looked for in.
    pool_order: Vec<String>,
    /// While a sequence's gens are walked: its name as a message prints it, and the field
    /// names seen so far — a second gen under one of them is TDC111, said where it stands.
    sequence_fields: Option<(String, BTreeSet<String>)>,
    /// Of those fields, the ones whose value list the config writes down — TDC225.
    pool_field_values: BTreeMap<String, BTreeMap<String, Vec<String>>>,
    /// Every pool a `<gen type="pool">` names, gathered before the walk — TDC231.
    pools_read: BTreeSet<String>,
    /// The pools a `<line each="Pool">` prints, read as surely as a `<gen type="pool">`
    /// reads one (TDC231).
    each_pools: BTreeSet<String>,
    /// Every list by the path `${{…}}` names it with, and its separator — TDC312.
    list_separators: BTreeMap<String, String>,
    /// The names the `<line>` being checked publishes — a walked pool's fields and the walked
    /// name's positions — and, while a deferred condition is checked, the names its line gave
    /// it. Both are whole paths whose root need not be a sequence: `Doctors.dept.id`.
    line_names: BTreeSet<String>,
    expression_extra: BTreeSet<String>,
    /// The positions the condition being checked may not read — see
    /// [`Validator::withheld_positions`].
    expression_withheld: BTreeSet<String>,
    /// Set while a `<gen type="template">` is walked whose address was not looked up — none
    /// written, one built per row, or one that does not resolve: what it takes is then
    /// unknowable, so its parameters and dates are not judged.
    template_unresolved: bool,
    /// `<env inject="…">` names a marker other than `${{%}}`: a `${{…}}` in a `<data>` is then
    /// literal text, and its names and filters are nobody's to judge.
    custom_inject: bool,
    /// What the walk knows of the names so far.
    name_facts: NameFacts,
    /// Every `if=` seen, where its complaint belongs in the report, and the
    /// builtins in scope there.
    ///
    /// The names cannot be checked as the walk passes: an expression may name a
    /// sequence declared BELOW it, and the run resolves that happily, so
    /// checking mid-walk would invent errors on configs that work.
    pending_expressions: Vec<(
        usize,
        String,
        Pos,
        bool,
        Option<PoolScope>,
        Option<&'static str>,
        Option<DeclaredAbove>,
        BTreeSet<String>,
        BTreeSet<String>,
        &'static str,
    )>,
    /// Every `<data>` written inside a `<case>`, held back until every name is known: only then is
    /// a name declared BELOW the case told apart from one nobody declared.
    pending_case_data: Vec<(usize, String, Pos, read_above::Scope)>,
    /// While a put-aside `<data>` of a pool's `<case>` is checked: the names it may read, in the
    /// order they were declared — what a near name is looked for in.
    case_scope: Option<Vec<String>>,
    /// The names the expression being walked right now may see, where they are
    /// NOT the run's. A `<pool>` member reads its own pool and nothing else: the
    /// table is built before any row exists, so a condition naming an env column
    /// is constant-false on every member. `None` is every expression outside a
    /// pool.
    expr_scope: Option<PoolScope>,
    /// Every name the expression being checked may read, in the order the reference lists them:
    /// declaration order, then the builtins, then what the language provides for this expression
    /// alone. What a "did you mean" picks from — a sorted set broke ties by the alphabet, and named
    /// a different column than the reference whenever two were equally near.
    expression_candidates: Vec<String>,
    /// The names declared ABOVE the expression being walked, when it is a
    /// condition that decides a column while that column is BUILT — `<gen if=>`
    /// and `missing_when=`.
    ///
    /// Naming a column declared below it was answered differently by the two
    /// engines, and both answers were defensible: the in-memory engine has not
    /// built that column yet, so the condition is constant-false, while the lazy
    /// registry builds it on demand and the condition resolves for real.
    /// Measured over five rows from one seed, so the config is refused instead
    /// (TDC308) — the rule `<switch on=>` has always enforced. `None` is a
    /// condition read once the row is finished (`<data if=>`, `<line if=>`,
    /// `<assert that=>`), where any column may be named.
    declared_above: Option<DeclaredAbove>,
    /// The columns of the run a member of a pool built in the row cannot see, as they are declared
    /// below the pool: named so, and not as names nobody declared.
    below_pool: Vec<String>,
    /// Which of the names not built yet the expression being checked was told about: once each.
    told_not_built: BTreeSet<String>,
    /// The pools built in the row that read every column above them, and not the key of a group.
    row_reading_pools: BTreeSet<String>,
    /// Every name declared so far, in the order the reference declares them, with the `<pool>`
    /// it belongs to (`None` for the run's own). What the TDC308 hint lists — see
    /// [`DeclaredAbove::listing`].
    declared_listing: Vec<(String, Option<String>)>,
    /// What is asked about a `filter=` once every name is known, and where its complaint belongs in
    /// the report.
    pending_filters: Vec<(usize, Pos, FilterQuestion)>,
    /// Per pool, the records its members may read: a compound or a pool reference among them, and
    /// for a per-row pool those of the row's columns above it. A pool's own facts are put away
    /// where it closes, and a condition written inside it is checked after that.
    pool_records: BTreeMap<String, BTreeSet<String>>,
    /// Per pool, those of its members that draw a member of another pool.
    member_references: BTreeMap<String, BTreeSet<String>>,
    /// Every `<gen>` carrying a `row=`, wherever it sits. A link is checked
    /// once the whole `<env>` has been walked because its members are free to
    /// live in different sequences — the case a per-sequence check misses.
    row_link_gens: Vec<row_links::Member>,
    /// The pools built again for every row (`per="row"`), by name, gathered before the walk so
    /// every check sees them — see [`RowPoolInfo`].
    row_pools: BTreeMap<String, RowPoolInfo>,
    /// While a per-row pool is walked: the row's columns declared above it, which its members
    /// may read besides their own fields.
    row_columns: Option<Vec<String>>,
    /// The `<pool>` whose member is being walked, if any.
    current_pool: Option<String>,
    /// Names that can hold a list, which the list functions read as elements, so `at()` may take
    /// them without `split()` (TDC260) — see [`list_names`].
    list_columns: BTreeSet<String>,
    /// The same lists, told apart by where the walk stands.
    lists: list_names::ListNames,
    /// The columns that print dates, and whether they can be compared (TDC344).
    date_columns: ordering::DateColumns,
}

/// What is asked about a `filter=` once every name is known.
enum FilterQuestion {
    /// Is this name, read in the filter, declared below it, or one of these records read as if it
    /// were a value?
    Reads(read_above::FilterRead, read_above::Scope, BTreeSet<String>),
    /// Can `field == other` pass at all?
    Matches(FieldEquals),
}

/// A `field == other` filter over the members of `pool`.
struct FieldEquals {
    expression: String,
    pool: String,
    field: String,
    other: String,
    /// The names of the pool the filter is written inside, which are the only ones it reads there.
    enclosing: Option<PoolScope>,
    /// `other` stood in quotes, which makes it a word whatever the columns are called.
    quoted: bool,
}

/// What the walk knows of the names it has passed.
///
/// It is kept under the name, and a pool's names are its own: the run's are put aside while a pool
/// is walked. Past the pool, `color` drawn from "red,blue" inside it refused `parent="color.3"` on
/// the run's own `color`, a number.
#[derive(Default, Clone)]
struct NameFacts {
    /// Sequences that draw a whole member from a pool — records, not values.
    pool_references: BTreeSet<String>,
    /// Those and the compounds: every `<gen>` named, so the sequence is a group
    /// of fields and produces no value of its own. Which is what `parent=`
    /// filters on.
    valueless_names: BTreeSet<String>,
    /// Sequences whose produced values are plainly the list in their `value=`.
    ///
    /// Which is what lets `if="Gender.Mail"` be caught: the dot on a plain
    /// sequence asks about a VALUE, and here the values are known. Only recorded
    /// where nothing rewrites them — see [`finite_text_values`].
    finite_values: BTreeMap<String, Vec<String>>,
    /// The same, for what a sequence DRAWS before `case=` or `mask=` reshapes the cell:
    /// `parent="Kind.alpha"` is a question about the draw.
    drawn_values: BTreeMap<String, Vec<String>>,
}

/// What a condition that decides a column while it is BUILT may read: the names declared above it.
#[derive(Default, Clone)]
struct DeclaredAbove {
    /// The names, for the check itself.
    names: BTreeSet<String>,
    /// The same names as the hint lists them: in declaration order, a body's fields before the
    /// sequence that holds them, a per-row pool's columns where the pool closes, and nothing
    /// from another pool. The set has no order to lend a message; sorted, the list stopped
    /// reading down the config the way the reader does.
    listing: Vec<String>,
}

/// Where the run's names stood when a pool's members began, so they can be put back when it
/// ends: everything the members declare — their names, their fields, a reference's `Ref.field` —
/// is the pool's, and the run reads a pool through `Ref.field` and its own published columns.
struct PoolWalk {
    pool: String,
    names: BTreeSet<String>,
    fields: Vec<String>,
    order: Vec<String>,
    declared: Vec<String>,
    /// The members' names so far: a second one under a name is TDC032.
    members: BTreeSet<String>,
}

/// A condition being read: where its complaints go, and the names its place gives it.
struct ConditionSite<'a> {
    each: bool,
    provided: BTreeSet<String>,
    site: expr_reads::Site<'a>,
}

/// What an expression written inside a `<pool>` may read: the pool's own names, and for a per-row
/// pool the row's columns declared above it. The pool's names are read once the walk is done, so a
/// condition on a member below is told so, not that there is no such name.
#[derive(Clone)]
struct PoolScope {
    pool: String,
    row_columns: Vec<String>,
}

/// The row's view of one per-row pool, for the checks that run after it is declared.
#[derive(Default, Clone)]
struct RowPoolInfo {
    /// Every field, dotted ones included: `qty`, `product.sku`.
    fields: Vec<String>,
    /// Fields that can be a list on one member (`repeat=`) — a list of lists outside `each`.
    list_fields: BTreeSet<String>,
    /// Shared by a group of rows (`per="Day"`, `renew=`) rather than built per row. Such a pool
    /// may be drawn from by a `<gen type="pool">` below it, and has `_renewed`.
    group: bool,
}

/// The gens that draw a sequence's value: its own, and those inside a `<distinct>` wrapper.
/// Whether any of them carries `if=` is what makes the sequence conditional, and two checks
/// on its `<data>` children are scoped by that answer.
fn sequence_gens(open: &Element) -> Vec<&Element> {
    open.children
        .iter()
        .flat_map(|c| {
            if c.kind == Kind::OpenClose && c.name == "distinct" {
                c.children.iter().filter(|g| is_gen(g)).collect::<Vec<_>>()
            } else if is_gen(c) {
                vec![c]
            } else {
                Vec::new()
            }
        })
        .collect()
}

/// True for a `<pool>` element that declares how long it lives: `per=` or `renew=`.
fn is_row_pool_node(node: &Element) -> bool {
    node.kind == Kind::OpenClose
        && node.name == "pool"
        && (node.attr("per").is_some() || node.attr("renew").is_some())
}

/// True for a `<pool>` shared by a group of rows rather than built per row.
fn is_group_pool_node(node: &Element) -> bool {
    let per = node.attr_value("per").unwrap_or("").trimmed();
    node.attr("renew").is_some() || (!per.is_empty() && per != "row")
}

/// The row's columns a pool with a lifetime may read: every column declared above it, except
/// under `per="Day"`, where a table is shared by rows that differ in everything but Day — so its
/// members see Day alone. A Day that is not declared above leaves nothing; TDC317 says why.
fn visible_row_columns(pool: &Element, declared: &[String]) -> Vec<String> {
    match group_column(pool) {
        Some(per) => declared.iter().filter(|c| *c == per).cloned().collect(),
        None => declared.to_vec(),
    }
}

/// The column a `per="Day"` pool shares its table by; `None` for `per="row"` and `renew=`.
fn group_column(pool: &Element) -> Option<&str> {
    let per = pool.attr_value("per").unwrap_or("").trimmed();
    (pool.attr("renew").is_none() && !per.is_empty() && per != "row").then_some(per)
}

/// Every `<gen>` inside an element, at any depth.
fn gens_within(element: &Element) -> Vec<&Element> {
    let mut out = Vec::new();
    for child in &element.children {
        if is_gen(child) {
            out.push(child);
        }
        out.extend(gens_within(child));
    }
    out
}

/// The `format=` of the date column `name`, when it leaves out the year or a part of the date.
fn half_printed_date<'a>(env: &'a Element, name: &str) -> Option<&'a str> {
    let sequence = env.children.iter().find(|child| {
        child.kind == Kind::OpenClose
            && child.name == "sequence"
            && child.attr_value("name").map(whitespace::trim) == Some(name)
    })?;
    // A value put together from several parts is text, and is read as text.
    let gens = gens_within(sequence);
    let [gen] = gens.as_slice() else {
        return None;
    };
    let format = gen.attr_value("format").unwrap_or("").trimmed();
    let half = gen.attr_value("type") == Some("date")
        && !format.is_empty()
        && date::format::printed_parts(format) == 0;
    (half && !has_data_literal(sequence)).then_some(format)
}

/// Is this a counter's `type=`?
fn is_counter_type(gen_type: Option<&str>) -> bool {
    matches!(gen_type, Some("increment" | "decrement"))
}

/// Is the sequence's own value a counter? It never repeats, so `uniq` on it holds no column: no
/// row has to remember what another one printed.
fn draws_counter(sequence: &Element) -> bool {
    let mut drawn = sequence
        .children
        .iter()
        .filter(|child| child.kind != Kind::Data && child.attr("name").is_none());
    match (drawn.next(), drawn.next()) {
        (Some(only), None) => is_counter_type(only.attr_value("type")),
        _ => false,
    }
}

/// The way out for a `uniq="true"` value that has no list to draw from.
const COUNTER_HINT: &str = "A counter never repeats, so build the value around one instead of \
     asking for uniq=: <sequence name=\"Email\"><data>user</data><gen type=\"increment\"/><data>\
     @example.test</data></sequence>. Or draw from something that lists its values \u{2014} a \
     text list, a value-list pack, a file column, a plain integer range, a regex.";

/// The locales that ship this path, sorted — what the refusal offers instead of guessing.
/// "The `en` pack ships it" was true and narrow: a path may live in eighty-six locales, and
/// naming one told a reader to write local="en" when the locale they wanted was there all along.
fn locales_having(packs: &crate::packs::DataPacks, path: &str) -> Vec<String> {
    let mut found: std::collections::BTreeSet<String> = std::collections::BTreeSet::new();
    for address in packs.address_list() {
        if let Some(dot) = address.find('.') {
            if dot > 0 && &address[dot + 1..] == path {
                found.insert(address[..dot].to_string());
            }
        }
    }
    found.into_iter().collect()
}

/// A list of allowed names, truncated the way the reference truncates every long one.
///
/// Six then "… (N more)". Printed in full, a fifteen-name list buries the one the reader is
/// scanning for, and each implementation cut it at a different place — or not at all.
fn candidates(names: &[&str]) -> String {
    candidates_max(names, 6)
}

/// The generators that read an attribute, each the way a config writes it.
///
/// Sorted: the table's own order is the order it was written in, which is no order to a reader
/// scanning for a type.
fn generators(types: &[&str]) -> String {
    let quoted: Vec<String> = sorted(types)
        .iter()
        .map(|name| format!("type=\"{name}\""))
        .collect();
    let names: Vec<&str> = quoted.iter().map(String::as_str).collect();
    candidates(&names)
}

/// The same, cut at a caller-chosen length — the reference shows three template paths and eight
/// alphabets where six is its usual.
fn candidates_max(names: &[&str], most: usize) -> String {
    if names.len() <= most {
        return names.join(", ");
    }
    format!(
        "{}, … ({} more)",
        names[..most].join(", "),
        names.len() - most
    )
}

/// Why `repeat=` cannot sit on a generator that publishes one value per row.
///
/// Kept apart from the formatting-layer note the other wrappers get: that one ends by pointing
/// at `${{Total|mask:x}}`, which answers `mask=` and is no answer to someone asking for a list.
fn repeat_note(gen_type: &str, value: Option<&str>, measures_from: bool) -> String {
    if gen_type == "pool" {
        let pool = match value.map_or("", whitespace::trim) {
            "" => "Products",
            named => named,
        };
        return format!(
            "a type=\"pool\" reference draws one member of \"{pool}\" per row — a whole record — \
             so there is no list for repeat= to build. A list in one cell is repeat= on a \
             generator that draws values, such as type=\"text\" or type=\"regex\"; to print \
             every member of the pool, iterate it with <line each=\"{pool}\">."
        );
    }
    if measures_from {
        return "a date measured from another column with of= has one date per row, measured \
                from that row's source, so there is no list for repeat= to build."
            .to_string();
    }
    format!(
        "a type=\"{gen_type}\" generator publishes one value per row, computed from columns that \
         already exist, so there is no list for repeat= to build."
    )
}

/// Attributes whose refusal has a SENTENCE of its own, keyed by tag and name.
///
/// The generic complaint — check the spelling — is right about a typo and useless about a word
/// written in the wrong place, which is what these are. `count=` on a `<gen>` is not a
/// misspelling of anything; it is `<env count=>` or `repeat=`, and saying so is the difference
/// between a reader fixing it and a reader hunting for a spelling that was never wrong.
fn misplaced(tag: &str, name: &str) -> Option<&'static str> {
    match (tag, name) {
        (tag, "if") if tables::LINE_HOLDERS.contains(&tag) => {
            Some("if= belongs on a <line>: <line if=\"…\">. This tag only holds the lines.")
        }
        (tag, "each") if tables::LINE_HOLDERS.contains(&tag) => {
            Some("each= belongs on a <line> or a <group> inside: <line each=\"…\">.")
        }
        ("gen", "parent") => Some(
            "parent= selects which rows a whole <sequence> or <mix> builds on; move it there. \
             A <gen> inside one is already filtered by it.",
        ),
        // Not a misplacement but the same failure: a word readers reach for that the language
        // spells differently. The nearest accepted string to `phase` is `case`, which sends
        // someone shifting a seasonal wave off to look at branching.
        ("gen", "phase") => Some(
            "A seasonal wave is shifted with peak_at=, which names the ROW the wave peaks on, \
             counted from 0, rather than an angle: peak_at=\"181\" over period=\"365\" puts the \
             peak at the first of July.",
        ),
        // `count` belongs to <env> (rows in the run) and to <pool> (members in the table). On a
        // <gen> nothing reads it, and it looks exactly like a way to ask for several values —
        // which is `repeat=`.
        ("gen", "count") => Some(
            "count= is the size of the run on <env> and the size of the table on <pool>. For \
             several values in ONE row use repeat=.",
        ),
        // `flag` names the ground-truth column of a <mix>. The nearest thing on a <gen> is
        // anomaly_flag=, and someone reaching for `flag` there wants it.
        ("gen", "flag") => Some(
            "flag= names the branch-recording column of a <mix>. The <gen> equivalent is \
             anomaly_flag=, which records which rows were made outliers.",
        ),
        ("switch", "percent") => Some(
            "percent= splits rows between the branches of a <mix>. A <switch> chooses its case \
             from the value of on=, so there is nothing here to split.",
        ),
        _ => None,
    }
}

/// The generic complaint, for an attribute with no sentence of its own.
const UNKNOWN_GEN_ATTR: &str =
    "Check the spelling, or see the attributes reference for what a generator takes.";

/// Attributes the closed-tag pass must stay quiet about, because a check of their own already
/// refuses them with a code that says more. Listed here rather than added to the tag's attribute
/// set: they are NOT attributes of the tag, they are attributes with a better complaint.
const HAS_ITS_OWN_REFUSAL: &[&str] = &["mix:repeat", "mix:separator"];

impl Validator<'_> {
    /// One invented tag, one answer — wherever it turns up.
    ///
    /// Containers used to differ twice over: five said nothing at all, and the
    /// ones that did spoke in three wordings. The CODES stay as they are (they
    /// are published), but the note is what a reader acts on, so it is built
    /// here for every container alike.
    fn unknown_child(&mut self, parent: &str, name: &str, code: &str, allowed: &[&str], at: Pos) {
        let mut names: Vec<&str> = allowed.to_vec();
        names.sort_unstable();
        self.unknown_child_among(parent, name, code, allowed, &names, at);
    }

    /// The same, with the near name looked for among `near` in the order given: the reference
    /// looks in the sorted list for most containers and in the declared one for a few, and the
    /// first candidate at the smallest distance wins.
    fn unknown_child_among(
        &mut self,
        parent: &str,
        name: &str,
        code: &str,
        allowed: &[&str],
        near: &[&str],
        at: Pos,
    ) {
        // Sorted, because the four other implementations sort and a reader scanning
        // for a name finds it faster in a list that has an order.
        let mut names: Vec<&str> = allowed.to_vec();
        names.sort_unstable();
        let hint = format!("Allowed inside <{parent}>: {}.", candidates(&names));
        let near: Vec<String> = near.iter().map(|n| (*n).to_string()).collect();
        let near = crate::errors::closest_match(name, &near);
        let suggestion = if near.is_empty() {
            String::new()
        } else {
            format!("did you mean \"<{near}>\"?")
        };
        self.diagnostics.push(
            Diagnostic::error(
                code,
                format!("unknown child of <{parent}>: \"<{name}>\""),
                &hint,
                at,
            )
            .suggesting(suggestion),
        );
    }

    /// Report every child of `el` that is not on `allowed`.
    ///
    /// TDC013 means "a tag this language knows, in the wrong place" and TDC010
    /// "a tag nobody has heard of", so the sentence follows the code rather than
    /// the call site — otherwise a reader gets one code and the other's wording.
    fn check_contained(&mut self, el: &Element, parent: &str, code: &str, allowed: &[&str]) {
        self.check_contained_shown(el, parent, code, allowed, allowed);
    }

    /// `allowed` is what PASSES; `shown` is what the note offers.
    ///
    /// They differ where a tag has a complaint of its own — a `<data>` in a fixture is refused
    /// by its own diagnostic, so it must not be reported here AND must not be offered as
    /// something a fixture takes.
    fn check_contained_shown(
        &mut self,
        el: &Element,
        parent: &str,
        code: &str,
        allowed: &[&str],
        shown: &[&str],
    ) {
        let bad: Vec<(String, Pos)> = el
            .children
            .iter()
            .filter(|c| !allowed.contains(&c.name.as_str()) && c.name != "comment")
            .map(|c| (c.name.clone(), c.pos))
            .collect();
        for (name, pos) in bad {
            if code == "TDC013" {
                self.misplaced_child(&name, parent, shown, pos);
            } else {
                self.unknown_child(parent, &name, code, shown, pos);
            }
        }
    }

    /// A tag this language knows, in a parent that does not take it: where it SHOULD go, then
    /// what this parent WILL take — the second half is the one a reader acts on.
    fn misplaced_child(&mut self, name: &str, parent: &str, allowed: &[&str], at: Pos) {
        let mut names: Vec<&str> = allowed.to_vec();
        names.sort_unstable();
        let takes = format!("Allowed inside <{parent}>: {}.", candidates(&names));
        let hint = match tables::PLACEMENT_HINTS.iter().find(|(k, _)| *k == name) {
            Some((_, belongs)) => format!("{belongs} {takes}"),
            None => takes,
        };
        self.error(
            "TDC013",
            format!("<{name}> is not allowed directly inside <{parent}>"),
            &hint,
            at,
        );
    }

    fn error(&mut self, code: &str, message: String, hint: &str, at: Pos) {
        self.diagnostics
            .push(Diagnostic::error(code, message, hint, at));
    }

    /// The same complaint, carrying the near name on its own `help:` line.
    fn error_near(&mut self, code: &str, message: String, hint: &str, at: Pos, near: &str) {
        self.diagnostics.push(
            Diagnostic::error(code, message, hint, at)
                .suggesting(crate::errors::did_you_mean(near)),
        );
    }

    fn warn(&mut self, code: &str, message: String, hint: &str, at: Pos) {
        self.diagnostics
            .push(Diagnostic::warning(code, message, hint, at));
    }

    /// The same warning, carrying the near name on its own `help:` line.
    fn warn_near(&mut self, code: &str, message: String, hint: &str, at: Pos, near: &str) {
        self.diagnostics.push(
            Diagnostic::warning(code, message, hint, at)
                .suggesting(crate::errors::did_you_mean(near)),
        );
    }

    fn run(&mut self, document: &Document) {
        let Some(tdc) = document
            .elements
            .iter()
            .find(|el| el.kind == Kind::OpenClose && el.name == "tdc")
        else {
            self.error(
                "TDC001",
                "document has no <tdc> root element".to_string(),
                "Wrap your configuration in a single <tdc>…</tdc> root tag.",
                Pos { line: 1, column: 0 },
            );
            return;
        };

        self.check_version(tdc);
        self.check_regex_max_length(tdc);
        self.document_max_length = regex::parse_max_length(tdc.attr_value("regex_max_length"))
            .unwrap_or(regex::DEFAULT_MAX_LENGTH);

        self.check_one_tdc(document, tdc);
        self.check_one_env_one_block(tdc);
        // The first of each written with a body: a self-closing one in front of it is TDC014.
        let first_open = |name: &str| {
            tdc.children
                .iter()
                .find(|c| c.kind == Kind::OpenClose && c.name == name)
        };
        let env = first_open("env");
        let block = first_open("block");
        if block.is_none() {
            self.error(
                "TDC002",
                "<tdc> has no <block> child — nothing to render".to_string(),
                "<block> describes the layout of each generated card. Add a <block>…</block> \
                 inside <tdc>.",
                tdc.pos,
            );
        }

        self.check_tdc_children(tdc);
        // One pass over the whole document, ahead of everything below: an attribute the
        // engine never reads is a silent no-op, and a near-miss spelling produces plausible,
        // wrong data. The reference reports these first, wherever the tag stands.
        self.check_all_unknown_attrs(&tdc.children, false);
        self.check_closed_tag_attrs("tdc", tdc);
        if let Some(env) = env {
            self.check_env_engine(env);
        }
        // Printed anywhere in the output: a lookup table printed once in <before> is read too.
        self.each_pools = each_pools(block);
        for fixture in env.map(|e| e.children.as_slice()).unwrap_or_default() {
            if fixture.kind == Kind::OpenClose && is_fixture_tag(&fixture.name) {
                self.each_pools.extend(each_pools(Some(fixture)));
            }
        }
        self.list_separators = list_separators(env);
        if let Some(env) = env {
            self.check_env(env);
            self.check_fixtures(env);
        }
        if let Some(block) = block {
            self.check_block(block);
        }

        // Two second passes, pools before expressions. Both splice their
        // complaints back at the position the attribute was found, so the report
        // still reads top to bottom; running the pool pass first is what makes
        // the two independent — an expression's recorded position is relative to
        // the walk, and re-splicing it after another pass has inserted would need
        // that pass's shifts as well.
        self.run_pending_filters();

        // Now that every name is known, the expressions can be checked — and
        // each complaint goes back where its attribute was, so the report stays
        // in source order.
        let pending = std::mem::take(&mut self.pending_expressions);
        let mut shift = 0usize;
        for (at_index, condition, pos, each, scope, extra, above, published, withheld, attribute) in
            pending
        {
            let before = self.diagnostics.len();
            self.told_not_built.clear();
            self.below_pool = scope
                .as_ref()
                .filter(|scope| self.row_reading_pools.contains(&scope.pool))
                .map(|scope| {
                    read_above::columns_beside(&scope.pool, &self.declared_above_listing())
                })
                .unwrap_or_default();
            // `extra` is provided by the language rather than declared, so it is never "below".
            self.declared_above = above.map(|mut above| {
                if let Some(name) = extra {
                    above.names.insert(name.to_string());
                }
                above
            });
            // The pool's records are its own. What the run's columns produce says nothing here.
            let run_facts = scope.as_ref().map(|scope| {
                let facts = NameFacts {
                    valueless_names: self
                        .pool_records
                        .get(&scope.pool)
                        .cloned()
                        .unwrap_or_default(),
                    ..NameFacts::default()
                };
                std::mem::replace(&mut self.name_facts, facts)
            });
            // The row's columns first, then the pool's own names in the order they were declared.
            let scoped: Option<Vec<String>> = scope.map(|scope| {
                let mut names = scope.row_columns;
                names.extend(
                    self.declared_listing
                        .iter()
                        .filter(|(_, pool)| pool.as_deref() == Some(scope.pool.as_str()))
                        .map(|(name, _)| name.clone()),
                );
                names
            });
            let mut candidates = scoped
                .clone()
                .unwrap_or_else(|| self.declared_above_listing());
            candidates.extend(ROW_BUILTINS.iter().map(|b| (*b).to_string()));
            candidates.extend(extra.map(str::to_string));
            candidates.extend(published.iter().cloned());
            self.expression_candidates = candidates;
            let outer = scoped.map(|names| {
                std::mem::replace(&mut self.declared_names, names.into_iter().collect())
            });
            let added = extra.is_some_and(|name| self.declared_names.insert(name.to_string()));
            // What the line publishes joins the run's names for this one expression.
            let published_added: Vec<String> = published
                .iter()
                .filter(|name| self.declared_names.insert((*name).clone()))
                .cloned()
                .collect();
            self.expression_extra = published;
            self.expression_withheld = withheld;
            self.check_expression_names(
                &condition,
                each,
                extra,
                expr_reads::Site { attribute, at: pos },
            );
            self.expression_extra = BTreeSet::new();
            self.expression_withheld = BTreeSet::new();
            self.expression_candidates = Vec::new();
            for name in published_added {
                self.declared_names.remove(&name);
            }
            if added {
                if let Some(name) = extra {
                    self.declared_names.remove(name);
                }
            }
            if let Some(names) = outer {
                self.declared_names = names;
            }
            if let Some(facts) = run_facts {
                self.name_facts = facts;
            }
            self.declared_above = None;
            self.below_pool.clear();
            let found: Vec<Diagnostic> = self.diagnostics.split_off(before);
            let count = found.len();
            for (offset, diagnostic) in found.into_iter().enumerate() {
                self.diagnostics
                    .insert(at_index + shift + offset, diagnostic);
            }
            shift += count;
        }

        self.run_pending_case_data();

        // Last, over the whole document in order: an entity prints the same
        // wherever a <data> stands, so the pass does not care where that is.
        self.check_data_entities(tdc);

        // Asked of a config that is right in every other way: it reads the columns as the run
        // does.
        if let Some(env) = env.filter(|_| !crate::errors::has_errors(&self.diagnostics)) {
            self.check_uniq_groups_fit(document, env);
            let inject = env.attr_value("inject").unwrap_or(DEFAULT_INJECT);
            for found in distinct_shares::check(env, inject) {
                self.warn("TDC345", found.message, &found.hint, found.group.pos);
            }
        }
    }

    /// An XML entity inside `<data>`: printed as written, because TDC expands none.
    ///
    /// `<data>` holds raw text — `"`, `<`, `>` and `&` all go in as they are — so an
    /// entity there is almost always the XML habit of the person writing it, and
    /// `{&quot;a` is not JSON. A warning and not an error: a config that writes HTML
    /// may want `&amp;` in its output and get exactly that. Only XML's own five and
    /// numeric references are looked for — the ones that habit produces. One warning
    /// per `<data>`, in document order, wherever it stands.
    fn check_data_entities(&mut self, element: &Element) {
        if element.kind == Kind::Data {
            let found = entities_in(&element.text);
            if !found.is_empty() {
                self.warn(
                    "TDC311",
                    format!(
                        "{} in <data> reaches the output as written — TDC expands no entities",
                        found.join(", ")
                    ),
                    "Write the character itself — <data> takes \" < > & ' as they are, so \
                     &quot; is just \". If the entity is what the output should hold — HTML, \
                     say — leave it and ignore this.",
                    element.pos,
                );
            }
        }
        for child in &element.children {
            self.check_data_entities(child);
        }
    }

    /// `<tdc>` holds `<env>` and `<block>`, and a self-closing spelling of either
    /// is refused rather than honoured in part.
    ///
    /// `<env count="3" seed="demo"/>` parses, and then every attribute on it is
    /// discarded: the run silently falls back to a default count on a random
    /// seed. Half-honouring it is worse than refusing it.
    /// Both containers are read by taking the FIRST of their kind, so a second one is dropped
    /// whole — every sequence it declares, every line it lays out — and the run finishes looking
    /// healthy while half the config produced nothing. The same silent discard TDC014 refuses for
    /// the self-closing spelling, one level up. Reported on the SECOND one, whichever way it is
    /// written: the first is what runs, so the second is the surprise. Asked before anything
    /// else about the root's children, as the reference asks it.
    fn check_one_env_one_block(&mut self, tdc: &Element) {
        let mut seen: BTreeMap<String, usize> = BTreeMap::new();
        for child in &tdc.children {
            let name = child.name.clone();
            if !matches!(child.kind, Kind::OpenClose | Kind::SelfClosing)
                || (name != "env" && name != "block")
            {
                continue;
            }
            let count = seen.entry(name.clone()).or_insert(0);
            *count += 1;
            if *count > 1 {
                self.error(
                    "TDC270",
                    format!(
                        "<tdc> holds more than one <{name}> — only the first is read, and this \
                         one is discarded whole"
                    ),
                    if name == "env" {
                        "Every sequence declared here would be missing at render time. Move them \
                         into the first <env>."
                    } else {
                        "Every line laid out here would be missing from the output. Move them \
                         into the first <block>, or use <line if=\"\u{2026}\"> to switch \
                         layouts per row."
                    },
                    child.pos,
                );
            }
        }
    }

    fn check_tdc_children(&mut self, tdc: &Element) {
        for child in &tdc.children {
            let name = child.name.clone();
            if child.kind == Kind::SelfClosing {
                if name == "env" || name == "block" {
                    self.error(
                        "TDC014",
                        format!(
                            "<{name}/> cannot be self-closing — its attributes and children would \
                             be ignored"
                        ),
                        &format!(
                            "Write <{name}> … </{name}>. A self-closing <{name}/> silently \
                             discards count, seed and everything inside."
                        ),
                        child.pos,
                    );
                    continue;
                }
                self.misplaced_at_tdc(&name, child.pos);
                continue;
            }
            if !tables::TDC_CHILDREN.contains(&name.as_str()) {
                self.misplaced_at_tdc(&name, child.pos);
            }
        }
    }

    // ── document ─────────────────────────────────────────────────────────────

    fn check_version(&mut self, tdc: &Element) {
        let version = tdc.attr_value("version").map(str::to_string);
        let short = tdc.attr_value("v").map(str::to_string);

        if version.is_some() && short.is_some() {
            self.error(
                "TDC003",
                "<tdc> declares both \"version\" and \"v\"".to_string(),
                "Use one root version attribute. Prefer the canonical form: <tdc version=\"0.1.0\">.",
                tdc.pos,
            );
            return;
        }

        let Some(raw) = version.clone().or(short) else {
            return;
        };
        let key = if version.is_some() { "version" } else { "v" };

        // Any dot-separated numeric version: "0.1", "0.1.0", "1.2.3". Insisting
        // on exactly two parts would reject the version this runtime itself
        // declares.
        if !is_version_text(raw.trimmed()) {
            self.error(
                "TDC004",
                format!("invalid TDC document version \"{raw}\""),
                "Use dot-separated numeric versions, e.g. \"0.1\", \"0.1.0\", or \"1.2.3\".",
                tdc.at(key),
            );
            return;
        }

        // A document from the future may use tags this runtime has never heard
        // of, and rendering it as best we can would produce data that is quietly
        // missing whatever it did not understand.
        if compare_versions(&raw, SUPPORTED_VERSION) > 0 {
            self.error(
                "TDC005",
                format!(
                    "TDC document version \"{raw}\" is newer than this runtime \
                     ({SUPPORTED_VERSION})"
                ),
                "Update TDC before processing this file; newer DSL features may not exist \
                 in this runtime.",
                tdc.at(key),
            );
        }
    }

    fn check_regex_max_length(&mut self, tdc: &Element) {
        let Some(raw) = tdc.attr_value("regex_max_length").map(str::to_string) else {
            return;
        };
        if raw.trimmed().parse::<i32>().is_ok_and(|v| v > 0) {
            return;
        }
        self.error(
            "TDC096",
            format!("regex_max_length must be a positive integer, got \"{raw}\""),
            "Use a positive integer, e.g. regex_max_length=\"64\".",
            tdc.at("regex_max_length"),
        );
    }

    // ── env ──────────────────────────────────────────────────────────────────

    /// `uniq` over many rows holds the whole column in memory — say so first.
    ///
    /// A `<pool>` has warned since TDC234; `uniq` does the same thing and said
    /// nothing. 250 bytes a value is MEASURED — peak RSS against row count, the
    /// slope over an eight-fold range; the table is in the TypeScript reference,
    /// `typescript/src/validator/uniq-memory.ts`.
    fn check_uniq_memory(
        &mut self,
        open: &Element,
        named: Option<&str>,
        count: i64,
        in_pool: bool,
    ) {
        const BYTES_PER_VALUE: i64 = 250;
        const WARN_ROWS: i64 = 100_000;
        if open
            .attr_value("uniq")
            .map(whitespace::trim)
            .map(str::to_lowercase)
            .as_deref()
            != Some("true")
        {
            return;
        }
        // A compound of text lists is laid out on disk and holds no column, so it is worth a word
        // only when <env> asks for the in-memory engine by name.
        let on_disk = !in_pool && laid_out_on_disk(open);
        if count < WARN_ROWS || (on_disk && !self.in_memory) {
            return;
        }
        let bytes = count * BYTES_PER_VALUE;
        let mb = bytes as f64 / 1024.0 / 1024.0;
        let size = if mb >= 1024.0 {
            format!("{:.1} GB", mb / 1024.0)
        } else {
            format!("{} MB", Self::grouped(mb.round() as i64))
        };
        self.warn(
            "TDC299",
            format!(
                "uniq on \"{}\" costs about {} at {} {}",
                named.unwrap_or("?"),
                size,
                Self::grouped(count),
                if in_pool {
                    "pool members — memory that follows the pool's count"
                } else {
                    "rows — memory that follows the row count"
                }
            ),
            &why_held(in_pool, on_disk),
            open.pos,
        );
    }

    /// A `percent` share that asks for less than one whole row.
    ///
    /// `percent` is an exact quota over the rows that reach it, not a chance
    /// rolled per row. Ten percent of a five-row subset asks for HALF a record,
    /// and half a record cannot be emitted — so the branch produces one or none
    /// and the seed alone decides which. The engine rounds and says nothing,
    /// which is how a column that came out empty reads as a config that was
    /// never written rather than one that rounded away.
    ///
    /// The denominator is knowable for the shapes people write: `count` at the
    /// top of `<env>`, `count` x a parent's share, or `count` x the share a
    /// `<switch>` branch matches. Where the subject writes no shares of its own
    /// this stays SILENT — a check that guessed would fire on working configs
    /// and be turned off.
    fn check_small_shares(&mut self, env: &Element) {
        if self.env_count <= 0 {
            return;
        }
        let mut shares: BTreeMap<String, BTreeMap<String, f64>> = BTreeMap::new();

        for child in &env.children {
            match child.name.as_str() {
                "sequence" => self.read_sequence_shares(child, &mut shares),
                "mix" => {
                    let rows = self.rows_of(child.attr_value("parent"), &shares);
                    self.report_thin(child, branch_count(child), rows);
                }
                "switch" => self.read_switch_shares(child, &shares),
                _ => {}
            }
        }
    }

    /// Record what a sequence's values are worth, and check its own share.
    fn read_sequence_shares(
        &mut self,
        seq: &Element,
        shares: &mut BTreeMap<String, BTreeMap<String, f64>>,
    ) {
        let rows = self.rows_of(seq.attr_value("parent"), shares);

        let gens: Vec<&Element> = seq.children.iter().filter(|c| c.name == "gen").collect();
        if gens.len() != 1 {
            return;
        }
        let gen = gens[0];
        if gen.attr_value("type") != Some("text") {
            return;
        }

        let values: Vec<&str> = gen
            .attr_value("value")
            .unwrap_or("")
            .split(',')
            .map(whitespace::trim)
            .filter(|v| !v.is_empty())
            .collect();
        let Some(mask) = gen.attr_value("percent") else {
            return;
        };
        if values.is_empty() {
            return;
        }
        let Some(percents) = safe_expand(mask, values.len()) else {
            return;
        };

        if let (Some(name), Some(_)) = (seq.attr_value("name"), rows) {
            let mut table = BTreeMap::new();
            for (value, percent) in values.iter().zip(percents.iter()) {
                table.insert((*value).to_string(), percent / 100.0);
            }
            shares.insert(name.to_string(), table);
        }

        self.report_thin(gen, values.len(), rows);
    }

    /// Each `<case is="X">`, with the rows that value takes.
    fn read_switch_shares(
        &mut self,
        switch: &Element,
        shares: &BTreeMap<String, BTreeMap<String, f64>>,
    ) {
        let Some(table) = switch.attr_value("on").and_then(|on| shares.get(on)) else {
            return;
        };

        for case in switch.children_named("case") {
            let Some(is) = case.attr_value("is") else {
                continue;
            };
            // `is="US|CA"` matches either, so the branch takes both their shares.
            let mut fraction = 0.0;
            let mut known = true;
            for key in is.split('|').map(whitespace::trim) {
                match table.get(key) {
                    Some(share) => fraction += share,
                    None => known = false,
                }
            }
            if !known {
                continue;
            }
            let rows = self.env_count as f64 * fraction;
            for inner in case.children_named("mix") {
                self.report_thin(inner, branch_count(inner), Some(rows));
            }
        }
    }

    /// Rows reaching something with this `parent`, or `None` when unresolvable.
    fn rows_of(
        &self,
        parent: Option<&str>,
        shares: &BTreeMap<String, BTreeMap<String, f64>>,
    ) -> Option<f64> {
        let Some(parent) = parent.map(whitespace::trim).filter(|p| !p.is_empty()) else {
            return Some(self.env_count as f64);
        };
        let at = parent.find('.')?;
        let share = shares.get(&parent[..at])?.get(&parent[at + 1..])?;
        Some(self.env_count as f64 * share)
    }

    /// Report the smallest share that asks for less than a row, once per element.
    fn report_thin(&mut self, el: &Element, branches: usize, rows: Option<f64>) {
        let Some(rows) = rows.filter(|r| *r > 0.0) else {
            return;
        };
        if branches == 0 {
            return;
        }
        let Some(mask) = el.attr_value("percent") else {
            return;
        };
        // `repeat=` plans the quota over ELEMENTS, not rows: three per row over
        // four rows is twelve draws, and `repeat="1..3"` does not even fix how
        // many. Rows is the wrong denominator here, so say nothing.
        if !el.attr_value("repeat").unwrap_or("").trimmed().is_empty() {
            return;
        }
        let Some(percents) = safe_expand(mask, branches) else {
            return;
        };

        let mut worst: Option<f64> = None;
        for percent in percents {
            if percent <= 0.0 {
                continue; // a zero share asks for nothing on purpose
            }
            if percent / 100.0 * rows >= 1.0 {
                continue;
            }
            if worst.is_none_or(|w| percent < w) {
                worst = Some(percent);
            }
        }
        let Some(worst) = worst else {
            return;
        };

        self.warn(
            "TDC251",
            format!(
                "percent=\"{}\" over {} rows asks for {} records — fewer than one, so the \
                 seed decides how many appear",
                two_places(worst),
                two_places(rows),
                two_places(worst / 100.0 * rows)
            ),
            "Shares are exact in every full window of rows — 100 for whole-number percents — \
             and a shorter run is dealt evenly from that window. A share below one row may still \
             come out zero times or more than once. Raise the share, or raise count= to a whole \
             window.",
            el.pos,
        );
    }

    fn check_env(&mut self, env: &Element) {
        // As written, because the run looks for ` de ` too.
        if let Some(local) = env.attr_value("local") {
            if !self.locale_overridden {
                self.locale = local.to_string();
            }
        }

        // The override is applied after the declared value is read, because the declared
        // one still has to parse — an override does not excuse `count="x"`.
        let declared_count = self.read_env_count(env);
        if let Some(n) = self.count_override.or(declared_count) {
            self.env_count = n;
            self.rows = n;
        }

        if let Some(inject) = env.attr_value("inject").map(str::to_string) {
            self.custom_inject = inject != DEFAULT_INJECT;
            if self.custom_inject {
                self.list_separators.clear();
            }
            if let Some(fault) = interpolate::inject_fault(&inject) {
                // PLAIN strings, not format ones: `{{` is two literal braces here, not an
                // escape. Doubled as if it were, the advice printed `inject="${{{{%}}}}"`
                // and `inject="%{{%}}%"` — patterns that would not do what the sentence says.
                let hint = if fault.ends_with("never match") {
                    "The `%` is where the sequence name goes, and it needs an opening and a \
                     closing part around it: inject=\"${{%}}\", inject=\"[%]\", \
                     inject=\"%{%}%\"."
                } else {
                    "A `%` is the hole where the sequence name goes, and there is one of them. \
                     The engine reads the rightmost, so the others stay as a literal `%` in the \
                     wrapper and your text would have to contain one to match. Write a single \
                     hole — inject=\"[%]\" — and repeat the name in the <data> instead: \
                     <data>[Id]-[Id]</data>. inject=\"%{%}%\" is fine, because only its \
                     middle `%` has text on both sides."
                };
                self.error("TDC021", fault, hint, env.at("inject"));
            }
        }

        // No seed=: a file that will not come out the same twice. A warning,
        // because fresh data every run is sometimes the point; a run with a seed
        // from outside, or one that prints the seed it drew, takes it back (see
        // `Tdc` and the command line). Placed after inject= and before the shares,
        // the order the reference reports them in.
        // An empty one is no seed either.
        let seed = env.attr_value("seed");
        if seed.map_or(true, str::is_empty) {
            let which = if seed.is_none() { "no" } else { "an empty" };
            self.warn(
                NO_SEED_CODE,
                format!("<env> has {which} seed=, so every run draws a different file"),
                "Add seed=\"…\" — any text will do — and this config gives the same bytes on \
                 every run, in all five implementations. Leave it out only when fresh data \
                 each time is the point.",
                Pos {
                    line: env.pos.line,
                    column: env.pos.column + 1,
                },
            );
        }

        // A share below one whole row: its own pass, because the denominator of a
        // <mix> in a switch branch belongs to the switch and not to the walk below.
        self.check_small_shares(env);

        // Pools first, and only their shape: a reference may stand above the
        // pool it names, and complaining about an unknown field in that case
        // would report a problem the author does not have.
        self.collect_pool_fields(env);
        self.collect_row_pools(env);
        self.collect_pool_field_values(env);
        self.collect_pool_references(env);
        self.pools_read.extend(self.each_pools.iter().cloned());
        let mut pools_above: Vec<String> = Vec::new();

        let mut names: BTreeSet<String> = BTreeSet::new();
        let mut declared: Vec<String> = Vec::new();
        self.declared_order.clear();
        self.declared_listing.clear();
        // A pool's members are ITS columns, not the run's. They see each other while the pool is
        // walked, and are taken back when it ends: left in, `${{m}}` and `if="m == 'q'"` outside
        // the pool passed as if the run had a column `m`, and TDC240 offered `m` as declared above.
        let mut pool_walk: Option<PoolWalk> = None;
        let mut run_facts = NameFacts::default();

        for declaration in declarations(env) {
            let leaves_pool = pool_walk.as_ref().is_some_and(|walk| {
                declaration.row_pool.is_some()
                    || declaration.run_pool.is_some()
                    || declaration.pool.as_ref() != Some(&walk.pool)
            });
            if leaves_pool {
                if let Some(walk) = pool_walk.take() {
                    self.end_pool_walk(walk, &mut declared);
                }
            }
            if let (Some(pool), None, None, None) = (
                &declaration.pool,
                &declaration.row_pool,
                &declaration.run_pool,
                &pool_walk,
            ) {
                // What a member may not read is put away for the walk rather than left in sight.
                // A formula, a <switch on=>, an of=, a parent= and a <compute> all ask these
                // lists what is declared, so expr="Price + 1" naming a column no member can see
                // was a valid config — and the run read the name as a word and printed `Price1`.
                // Only if= was ever told the difference.
                let visible = self.row_columns.clone().unwrap_or_default();
                let fields = visible
                    .iter()
                    .filter(|name| self.declared_fields.contains(name))
                    .cloned()
                    .collect();
                pool_walk = Some(PoolWalk {
                    pool: pool.clone(),
                    names: std::mem::replace(
                        &mut self.declared_names,
                        visible.iter().cloned().collect(),
                    ),
                    fields: std::mem::replace(&mut self.declared_fields, fields),
                    order: std::mem::replace(&mut self.declared_order, visible.clone()),
                    declared: std::mem::replace(&mut declared, visible),
                    members: BTreeSet::new(),
                });
            }
            if let Some(pool) = declaration.stray {
                // Said where it stands among the members, as the reference walks them.
                self.stray_in_pool(declaration.element, pool);
                continue;
            }
            // What declares nothing is checked where it stands, so the report reads top to
            // bottom as the reference's does.
            match declaration.in_place {
                Some(InPlace::EnvChild) => {
                    // The run's own scope: whatever the walk passed before is behind it.
                    self.expr_scope = None;
                    self.current_pool = None;
                    self.check_env_child(declaration.element);
                    continue;
                }
                Some(InPlace::GroupOpens { in_pool }) => {
                    self.open_group(env, declaration.element, in_pool);
                    continue;
                }
                Some(InPlace::SelfClosingSequence) => {
                    self.self_closing_sequence(declaration.element);
                    continue;
                }
                None => {}
            }
            match declaration.row_pool {
                Some(RowPoolEdge::Opens) => {
                    // The row's own names declared so far — what a per-row pool's `count=` may
                    // name and its members may read. Another pool's members are not among them.
                    self.current_pool = None;
                    let row_columns = self.declared_above_listing();
                    run_facts = self.name_facts.clone();
                    self.open_row_pool(env, declaration.element, &row_columns);
                    self.open_pool(declaration.element, &pools_above);
                    continue;
                }
                Some(RowPoolEdge::Closes) => {
                    self.put_records_away(declaration.element);
                    self.name_facts = std::mem::take(&mut run_facts);
                    self.close_row_pool(declaration.element);
                    self.close_pool(declaration.element, &mut pools_above);
                    continue;
                }
                None => {}
            }
            match declaration.run_pool {
                Some(RowPoolEdge::Opens) => {
                    self.current_pool = None;
                    run_facts = std::mem::take(&mut self.name_facts);
                    self.open_pool(declaration.element, &pools_above);
                    continue;
                }
                Some(RowPoolEdge::Closes) => {
                    self.put_records_away(declaration.element);
                    self.name_facts = std::mem::take(&mut run_facts);
                    self.close_pool(declaration.element, &mut pools_above);
                    continue;
                }
                None => {}
            }
            self.current_pool = declaration.pool.clone();
            let tag = declaration.name.clone();
            if let Some(group) = declaration.wrapped_in_group.filter(|_| tag == "sequence") {
                self.check_env_group_member(declaration.element, group);
            }
            let in_pool = declaration.pool.is_some();
            // Every expression deferred while this declaration is walked is a
            // pool member's or the run's, and the two see different names. A member of a
            // per-row pool is built inside a row, so it also sees the row's columns above it.
            self.expr_scope = declaration.pool.as_ref().map(|pool| PoolScope {
                pool: pool.clone(),
                row_columns: self.row_columns.clone().unwrap_or_default(),
            });
            let open = declaration.element;
            let name = open.attr_value("name").map(str::to_string);
            // As it is written, spaces and all: the run looks for exactly that.
            let named = name.as_deref().filter(|n| !n.trimmed().is_empty());

            // A pool's members are its own columns, so one may share a name with a column of the
            // run; only another member of the same pool is a duplicate. Asked first, as the
            // reference asks it.
            let duplicate = named.is_some_and(|n| {
                if in_pool {
                    pool_walk
                        .as_mut()
                        .is_some_and(|walk| !walk.members.insert(n.to_string()))
                } else {
                    !names.insert(n.to_string())
                }
            });
            match named {
                None => self.error(
                    "TDC030",
                    format!("<{tag}> is missing a required \"name\" attribute"),
                    &format!(
                        "Every {tag} needs a unique name for interpolation, e.g. <{tag} \
                         name=\"Gender\">."
                    ),
                    open.pos,
                ),
                Some(n) if duplicate => self.error(
                    "TDC032",
                    format!("duplicate sequence name \"{n}\""),
                    "Each <sequence>/<mix> must declare a unique name; rename or remove the duplicate.",
                    open.at("name"),
                ),
                Some(n) if is_builtin(n) => self.error(
                    "TDC033",
                    format!("sequence name \"{n}\" collides with a builtin"),
                    &format!("Builtins: {}. Pick a different name.", BUILTINS.join(", ")),
                    open.at("name"),
                ),
                // The leading underscore is the engine's namespace. Letting a
                // config into it means a future builtin would silently shadow
                // somebody's column.
                Some(n) if n.starts_with('_') => self.error(
                    "TDC031",
                    format!("sequence name \"{n}\" starts with \"_\" — reserved for builtins"),
                    "Builtin names: _count, _first, _item, _item_id, _last, _total. User sequences should avoid the leading underscore.",
                    open.at("name"),
                ),
                Some(_) => {}
            }

            // Declaration order decides who can filter whom: a parent must
            // already exist, because the rows it selects are what the child is
            // built over. An empty parent= names nothing (TDC034), and a blank one
            // names a sequence called " " that nobody declared (TDC035) — both
            // used to pass as if the attribute were absent.
            if let Some(parent) = open.attr_value("parent").map(str::to_string) {
                let parent_name = match parent.find('.') {
                    Some(dot) => &parent[..dot],
                    None => parent.as_str(),
                };
                // `parent="Gender."` asks for a row whose Gender is nothing at all, which no row
                // is: the column came out blank from top to bottom. A dot promises a value.
                let no_value = parent.find('.') == Some(parent.len().wrapping_sub(1));
                if parent_name.is_empty() || no_value {
                    self.error(
                        "TDC034",
                        format!("invalid parent reference \"{parent}\""),
                        "Syntax: parent=\"ParentName\" or parent=\"ParentName.Value\".",
                        open.at("parent"),
                    );
                } else if !self.known(parent_name) {
                    // A row builtin is a parent like any declared column: every row has one.
                    let mut known = self.declared_above_listing();
                    known.extend(ROW_BUILTINS.iter().map(|b| (*b).to_string()));
                    self.error_near(
                        "TDC035",
                        format!(
                            "parent sequence \"{parent_name}\" is not declared before this \
                             sequence"
                        ),
                        "Parent sequences must be declared earlier in the same <env>. Forward references and cycles are not supported.",
                        open.at("parent"),
                        &crate::errors::closest_match(parent_name, &known),
                    );
                } else {
                    // `parent="Gender.Male"` where Gender produces M and F: the child is drawn
                    // on no row, a column of blanks. A parent written with `case="upper"` is
                    // compared by what it drew, so the printed spelling lands here too. The same
                    // question `if="Gender.Male"` warns about, in the same words.
                    let wanted = parent.find('.').map_or("", |dot| &parent[dot + 1..]);
                    if let Some(values) = self.name_facts.drawn_values.get(parent_name).cloned() {
                        if !wanted.is_empty() && !values.iter().any(|v| v == wanted) {
                            let listed = values.join(", ");
                            let hint = if self.name_facts.finite_values.contains_key(parent_name) {
                                format!("\"{parent_name}\" produces: {listed}.")
                            } else {
                                format!(
                                    "\"{parent_name}\" draws: {listed}. parent= compares the \
                                     value drawn, before case= or mask= changes how it prints."
                                )
                            };
                            self.warn_near(
                                "TDC216",
                                format!(
                                    "\"{parent_name}\" never produces \"{wanted}\", so this \
                                     sequence is drawn on no row"
                                ),
                                &hint,
                                open.at("parent"),
                                &crate::errors::closest_match(wanted, &values),
                            );
                        }
                    }
                    self.check_parent_on_whole_column(open, &parent);
                }
                if !parent_name.is_empty()
                    && !no_value
                    && declared.iter().any(|d| d == parent_name)
                    && self.name_facts.valueless_names.contains(parent_name)
                {
                    // A parent selects rows by the VALUE it produced. A compound
                    // is a group of fields and produces none, so no row can ever
                    // match — the run used to discover that and report the parent
                    // as unknown, sending the reader after a name that is right
                    // there.
                    self.error(
                        "TDC214",
                        format!(
                            "compound sequence \"{parent_name}\" has no value of its own to \
                             filter on"
                        ),
                        &format!(
                            "A parent is chosen by the value it produced, e.g. \
                             parent=\"Gender.Male\". \"{parent_name}\" is a group of fields and \
                             produces none — name one of its fields, or a sequence that has a \
                             single value."
                        ),
                        open.at("parent"),
                    );
                }
            }

            match tag.as_str() {
                "switch" => self.check_switch(open, true),
                "mix" => self.check_mix(open, true),
                "sequence" => {
                    self.check_boolean_attr(open, "uniq", any_case_boolean);
                    // Size, not shape: what this column will COST at this run length.
                    // Inside a <pool> the column is the pool's, built once before the run:
                    // it holds the pool's count of values, whatever the run's count is.
                    let size = match declaration.pool.as_deref() {
                        Some(pool) => pool_size(env, pool),
                        None => Some(self.env_count),
                    };
                    if let Some(size) = size.filter(|_| !draws_counter(open)) {
                        self.check_uniq_memory(open, named, size, in_pool);
                    }
                    self.check_sequence_body(open, named, declaration.wrapped_in_group.is_some());
                }
                _ => {}
            }

            // Whose column the gens below belong to. Set BEFORE they are walked and
            // cleared after, because `declared_order` gains this name only afterwards —
            // that ordering is what makes "declared above" mean what it says.
            let outer_sequence = self.current_sequence.take();
            self.current_sequence = named.map(str::to_string);
            let shape = (tag == "sequence").then(|| sequence_shape(open));
            // A body with if= branches declares its constant fields BEFORE its branches are
            // checked, as the reference does: a branch's condition may read them, and they are
            // what "Declared above" lists for it.
            if let (Some(n), Some("conditional")) = (named, shape) {
                for field in open.children.iter().filter_map(constant_field_name) {
                    let field = format!("{n}.{field}");
                    self.declared_names.insert(field.clone());
                    self.declared_fields.push(field.clone());
                    self.list_declared(field);
                }
            }
            self.sequence_fields = (tag == "sequence" && shape != Some("conditional"))
                .then(|| (named.unwrap_or("?").to_string(), BTreeSet::new()));
            // A <mix> or a <switch> checks the generators of its branches where each stands,
            // as the reference walks them (`check_case_body`).
            if tag != "mix" && tag != "switch" {
                for inner in &open.children {
                    self.check_gens_in(inner, shape);
                }
            }
            self.sequence_fields = None;
            self.current_sequence = outer_sequence;
            if tag == "sequence" {
                let size = match declaration.pool.as_deref() {
                    Some(pool) => pool_size(env, pool).unwrap_or(0),
                    None => self.rows,
                };
                self.check_walk_is_long_enough(open, size, in_pool);
            }
            if shape == Some("conditional") {
                self.uniq_on_branches(open, named);
            }

            if let Some(n) = named {
                // The reference declares a body's own names before the sequence holding them.
                // (A body with no name has no listing of its own: its gens' flags were listed
                // where each gen was checked — see `check_anomaly_flag`.)
                for own in body_listing(open, n) {
                    self.list_declared(own);
                }
                self.list_declared(n.to_string());
                declared.push(n.to_string());
                self.declared_order.push(n.to_string());
                self.declared_names.insert(n.to_string());
                if let Some(pool) = declaration.pool.as_deref().filter(|_| in_pool) {
                    // A reference inside a pool is checked like one at the top level — it was
                    // skipped entirely: no TDC224, TDC226, TDC232 or TDC225 inside a pool —
                    // and its fields are names the pool's own members may read, such as the
                    // subject of a `<switch on="payer.payer_no">`.
                    self.check_pool_references_in_pool(open, n, pool);
                }
                if !in_pool {
                    self.env_names.insert(n.to_string());
                    self.register_pool_reference(open, n);
                    // A pool reference draws no column of its own — it hands the row a
                    // whole member from a table built before the run — so there is
                    // nothing to take without replacement.
                    if open.children.iter().any(|c| {
                        c.name == "gen" && c.attr("type").map(|a| a.value()) == Some("pool")
                    }) {
                        self.uniq_unsupported(
                            open,
                            Some(n),
                            "it draws a whole member from a <pool> rather than a column of its own, so there is nothing to draw without replacement — put uniq= on a <sequence> inside the <pool> to make the members distinct",
                        );
                    }
                }
                // A compound's fields are referenced as Name.Field, and a flag
                // column is a name too. Fields inside a <distinct> wrapper are
                // ordinary fields, so they count as well. A named <data> is a constant
                // field only beside a <gen> — a body with none has no fields at all — and
                // a body with if= branches declared its constants before its branches.
                let branches = sequence_shape(open) == "conditional";
                let constants = !branches && !sequence_gens(open).is_empty();
                self.collect_field_names(open, n, branches, constants);
                for key in ["flag", "anomaly_flag"] {
                    if let Some(extra) = open
                        .attr_value(key)
                        .filter(|v| !v.trimmed().is_empty())
                        .map(str::to_string)
                    {
                        // A <mix>'s flag is a sequence in its own right, as in the
                        // reference: parent=, of= and a formula may name it. It used
                        // to be visible to an if= alone (TDC035 / TDC240 here).
                        if key == "flag" && tag == "mix" && !declared.contains(&extra) {
                            declared.push(extra.clone());
                            self.declared_order.push(extra.clone());
                        }
                        self.list_declared(extra.clone());
                        self.declared_names.insert(extra);
                    }
                }
            }
        }
        if let Some(walk) = pool_walk.take() {
            self.end_pool_walk(walk, &mut declared);
        }
        // Once, at the end: a `row=` link is free to span sequences, so its
        // members are only all in view now.
        let members = std::mem::take(&mut self.row_link_gens);
        for problem in row_links::check(&members) {
            let at = problem.gen.at(problem.attr);
            self.error(problem.code, problem.message, problem.hint, at);
        }
        self.expr_scope = None;
        self.current_pool = None;
    }

    /// The run's names as they were before a pool's members were walked — see `PoolWalk`.
    fn end_pool_walk(&mut self, walk: PoolWalk, declared: &mut Vec<String>) {
        self.declared_names = walk.names;
        self.declared_fields = walk.fields;
        self.declared_order = walk.order;
        *declared = walk.declared;
    }

    /// `1000000` → `1,000,000`. The message names a size a person has to read.
    fn grouped(value: i64) -> String {
        let digits = value.to_string();
        let mut out = String::new();
        for (i, ch) in digits.chars().enumerate() {
            if i > 0 && (digits.len() - i) % 3 == 0 {
                out.push(',');
            }
            out.push(ch);
        }
        out
    }

    /// Field names per pool, gathered before the members are walked.
    ///
    /// A pre-pass rather than a running tally, so a reference is understood
    /// wherever it stands. A validator that only reported "unknown field" for a
    /// pool written at the bottom of the file would report the wrong problem.
    fn collect_pool_fields(&mut self, env: &Element) {
        for child in &env.children {
            if child.kind != Kind::OpenClose || child.name != "pool" {
                continue;
            }
            let Some(name) = child.attr_value("name") else {
                continue;
            };
            let mut fields: Vec<String> = Vec::new();
            for member in &child.children {
                if member.kind != Kind::OpenClose {
                    continue;
                }
                match member.name.as_str() {
                    "sequence" | "mix" | "switch" => {
                        add_member_fields(&mut fields, member, &self.pool_fields);
                    }
                    "uniq" | "distinct" => {
                        for wrapped in &member.children {
                            if wrapped.kind == Kind::OpenClose {
                                add_member_fields(&mut fields, wrapped, &self.pool_fields);
                            }
                        }
                    }
                    _ => {}
                }
            }
            if !self.pool_fields.contains_key(name) {
                self.pool_order.push(name.to_string());
            }
            self.pool_fields.insert(name.to_string(), fields);
        }
    }

    /// The values each pool field can hold, where the config says them outright.
    ///
    /// A member whose body is one unnamed `<gen type="text" value="A,B">`
    /// produces nothing but `A` and `B`, so the set recorded here is a SUPERSET
    /// of what the built pool will hold — a pool of two members drawn from three
    /// values holds at most two of them. That direction is what TDC225 needs: a
    /// value outside the superset can match no member, whatever the draw.
    fn collect_pool_field_values(&mut self, env: &Element) {
        for child in &env.children {
            if child.kind != Kind::OpenClose || child.name != "pool" {
                continue;
            }
            let Some(name) = child.attr_value("name") else {
                continue;
            };
            let mut fields: BTreeMap<String, Vec<String>> = BTreeMap::new();
            for member in pool_member_nodes(child) {
                let Some(field) = member.attr_value("name") else {
                    continue;
                };
                if let Some(values) = literal_text_values(member) {
                    fields.insert(field.to_string(), values);
                }
            }
            self.pool_field_values.insert(name.to_string(), fields);
        }
    }

    /// Every pool named by a `<gen type="pool" value="…">`, anywhere under `<env>`.
    ///
    /// Collected in one descent rather than tallied during the walk, because a
    /// reference may stand above the pool it names and TDC231 has to know about
    /// it by the time that pool is reached.
    fn collect_pool_references(&mut self, node: &Element) {
        for child in &node.children {
            if child.name == "gen" {
                if child.attr_value("type") == Some("pool") {
                    self.pools_read.insert(
                        child
                            .attr_value("value")
                            .unwrap_or("")
                            .trimmed()
                            .to_string(),
                    );
                }
                continue;
            }
            if child.kind == Kind::OpenClose {
                self.collect_pool_references(child);
            }
        }
    }

    /// A pool nobody draws from.
    ///
    /// A warning rather than an error, on the same reasoning as TDC234: the
    /// config runs, and every row is exactly what it would have been. What it
    /// costs is the build — a pool is computed in full before the first row and
    /// held in memory for the whole run — so an unread `count="50000"` is paid
    /// for and thrown away. It is also the shape a rename leaves behind, where
    /// the reference points at a new pool and the old one sits there looking
    /// deliberate.
    fn check_pool_is_read(&mut self, pool: &Element) {
        let Some(name) = pool.attr_value("name").filter(|n| !n.trimmed().is_empty()) else {
            return;
        };
        if self.pools_read.contains(name) {
            return;
        }
        let name = name.to_string();
        self.warn(
            "TDC231",
            format!("pool \"{name}\" is never drawn from"),
            &format!(
                "A pool is built in full before the first row and kept in memory for the \
                 whole run, so an unread one costs its members for nothing. Read it with \
                 <gen type=\"pool\" value=\"{name}\"/>, or remove it."
            ),
            pool.pos,
        );
    }

    /// The per-row pools of an `<env>` and every name that can hold a list, gathered before the
    /// walk so every check sees them.
    fn collect_row_pools(&mut self, env: &Element) {
        self.lists = list_names::ListNames::of(env);
        for child in &env.children {
            if !is_row_pool_node(child) {
                continue;
            }
            let name = child.attr_value("name").unwrap_or("").trimmed().to_string();
            if name.is_empty() {
                continue;
            }
            let info = RowPoolInfo {
                fields: self.pool_fields.get(&name).cloned().unwrap_or_default(),
                list_fields: self.lists.of_pool(&name),
                group: is_group_pool_node(child),
            };
            self.row_pools.insert(name, info);
        }
        self.list_columns = self.lists.anywhere(&self.row_pools);
        self.date_columns = ordering::DateColumns::of(env, &self.locale);
    }

    /// Where a pool with a lifetime opens in the walk: its `per=`, `renew=` and `count=`, and its
    /// members' names against the row's columns declared above it.
    fn open_row_pool(&mut self, env: &Element, pool: &Element, declared: &[String]) {
        let pool_name = pool.attr_value("name").unwrap_or("").to_string();
        let row_columns = visible_row_columns(pool, declared);
        if group_column(pool).is_none() {
            self.row_reading_pools
                .insert(pool_name.trimmed().to_string());
        }
        // A renew= condition decides which table a row gets, so it may read only what is built
        // before the pool — the rule `<gen if=>` follows, with the same code for a name below.
        // Read against the run's names: whatever scope the declaration before set is not this
        // condition's.
        if let Some(condition) = pool
            .attr_value("renew")
            .map(whitespace::trim)
            .filter(|c| !c.is_empty())
        {
            self.expr_scope = None;
            self.current_pool = None;
            let at = pool.at("renew");
            self.check_expression_at(condition, at, "renew= expression", "a");
            self.defer_build_condition(condition.to_string(), at, None, "renew");
        }
        // TDC320. Inside the pool both are readable, so `Id` would be the member's field in one
        // expression and the row's column in the reader's head. Refused rather than resolved by
        // a precedence rule nobody reads.
        for member in pool_member_nodes(pool) {
            let field = member
                .attr_value("name")
                .unwrap_or("")
                .trimmed()
                .to_string();
            if field.is_empty() || !row_columns.contains(&field) {
                continue;
            }
            self.error(
                "TDC320",
                format!("\"{field}\" in per-row pool \"{pool_name}\" is also a column of the row"),
                &format!(
                    "Inside the pool a name that is not one of its fields reads the row's \
                     column, so \"{field}\" would mean two things. Rename the field."
                ),
                member.at("name"),
            );
        }
        self.check_measured_key(env, pool);
        // Its lifetime is read with the pool's own attributes, in `check_pool`.
        self.row_columns = Some(row_columns);
        self.read_key_as_printed(pool);
    }

    /// TDC240: a member of a `per="Day"` pool measures a date from a Day that prints no whole date.
    ///
    /// The rows of one Day share the table because they print the same Day, so the members measure
    /// from what it prints. `DD.MM` prints alike on the same day of two years, and there is no one
    /// date behind it.
    fn check_measured_key(&mut self, env: &Element, pool: &Element) {
        let Some(per) = group_column(pool) else {
            return;
        };
        let Some(format) = half_printed_date(env, per) else {
            return;
        };
        for gen in pool_member_nodes(pool).into_iter().flat_map(gens_within) {
            if gen.attr_value("type") != Some("date")
                || gen.attr_value("of").map(whitespace::trim) != Some(per)
            {
                continue;
            }
            self.error(
                "TDC240",
                format!(
                    "of=\"{per}\" measures from a date that format=\"{format}\" does not print whole"
                ),
                &format!(
                    "Every row that prints the same {per} shares this pool's table, so a member \
                     measures from what {per} prints. Print the year in four digits, the month and \
                     the day: format=\"YYYY-MM-DD\"."
                ),
                gen.at("of"),
            );
        }
    }

    /// Inside a `per="Day"` pool `parent="Day.…"` is asked about the Day the rows share, which is
    /// the one they print, so TDC216 has to look at the printed values there — and stays silent
    /// when they are not known.
    fn read_key_as_printed(&mut self, pool: &Element) {
        let Some(per) = group_column(pool) else {
            return;
        };
        if self.name_facts.drawn_values.remove(per).is_none() {
            return;
        }
        if let Some(printed) = self.name_facts.finite_values.get(per) {
            self.name_facts
                .drawn_values
                .insert(per.to_string(), printed.clone());
        }
    }

    /// `per=`, `renew=` and `count=` of a pool that lives per row or per group.
    ///
    /// A run-wide pool's count is "how big is the table"; a per-row pool's is "how many members
    /// does THIS row get", so it reads differently: zero is allowed, a range draws per row, and a
    /// column declared above can say it row by row. Anything else is TDC318 — a count that cannot
    /// be read is a pool that cannot be built.
    fn check_row_pool_lifetime(&mut self, pool: &Element, row_columns: &[String]) {
        let per = pool.attr_value("per");
        let renew = pool.attr_value("renew");
        if per.is_some() && renew.is_some() {
            self.error(
                "TDC322",
                "per= and renew= give one pool two lifetimes".to_string(),
                "per=\"Day\" shares one table among the rows that hold the same Day; renew=\"…\" \
                 starts a new table on every row where the condition holds. Keep the one you mean.",
                pool.at("renew"),
            );
            return;
        }
        if renew.is_some_and(|r| r.trimmed().is_empty()) {
            self.error(
                "TDC323",
                "renew= has no condition".to_string(),
                "renew= takes a condition, as if= does: renew=\"Event == 'restock'\" starts a new \
                 table on every row where it holds, and the first row always starts one.",
                pool.at("renew"),
            );
            return;
        }
        let key = per.unwrap_or("").trimmed().to_string();
        if per.is_some() && key != "row" && !row_columns.contains(&key) {
            let message = if key.is_empty() || !row_pool::plain_name(&key) {
                format!("per=\"{key}\" is not how long a pool can live")
            } else {
                format!("per=\"{key}\" names no column declared above the pool")
            };
            self.error(
                "TDC317",
                message,
                "Without per= a pool is built once for the whole run. per=\"row\" builds it again \
                 for every row; per=\"Day\", with Day a column declared above, builds one table \
                 for every value of Day and shares it among the rows that hold it.",
                pool.at("per"),
            );
            return;
        }
        let raw = pool.attr_value("count").unwrap_or("").to_string();
        let count = row_pool::parse_count(Some(&raw));
        // A table shared by every row with the same Day has no one row to read its size from.
        if let (true, Some(RowPoolCount::Column(column))) = (per.is_some() && key != "row", &count)
        {
            self.error(
                "TDC318",
                format!(
                    "count=\"{raw}\" reads a column, and a pool per value of {key} has no one row \
                     to read it on"
                ),
                &format!(
                    "Every row holding the same {key} shares the table, and they need not agree \
                     on {column}. Give the size as a number, count=\"3\", or a range drawn per \
                     value, count=\"1..4\"."
                ),
                pool.at("count"),
            );
            return;
        }
        let readable = match &count {
            Some(RowPoolCount::Column(column)) => row_columns.contains(column),
            Some(_) => true,
            None => false,
        };
        if readable {
            return;
        }
        let message = if matches!(count, Some(RowPoolCount::Column(_))) {
            format!("count=\"{raw}\" names no column declared above the pool")
        } else {
            format!("count=\"{raw}\" is not a number of members for one row")
        };
        self.error(
            "TDC318",
            message,
            &format!(
                "A per-row pool takes count=\"3\", count=\"1..4\" (the smaller bound first) or the \
                 name of a column declared above it, whose whole number sizes each row \u{2014} \
                 from 0 to {}.",
                Self::grouped(row_pool::ROW_POOL_MAX_MEMBERS as i64)
            ),
            pool.at("count"),
        );
    }

    /// Where a per-row pool closes: from here on the row reads it by its fields and its length.
    /// Those names are declared as the run's own, which is how a later per-row pool sees them.
    fn close_row_pool(&mut self, pool: &Element) {
        self.row_columns = None;
        let name = pool.attr_value("name").unwrap_or("").trimmed().to_string();
        let Some(info) = self.row_pools.get(&name) else {
            return;
        };
        let mut published: Vec<String> = info
            .fields
            .iter()
            .map(|field| format!("{name}.{field}"))
            .collect();
        published.push(format!("{name}._length"));
        // Whether this row starts a new group — a group pool's alone.
        if info.group {
            published.push(format!("{name}._renewed"));
        }
        for column in &published {
            self.declared_names.insert(column.clone());
            self.declared_order.push(column.clone());
            // The run's names from here on, not the pool's.
            self.declared_listing.push((column.clone(), None));
        }
    }

    /// TDC321: a list field of a per-row pool read outside an `each` over that pool.
    ///
    /// `Lines.qty` outside `each` is the list of every member's qty. When `tags` is itself a
    /// list on a member, `Lines.tags` would be a list of lists, and a line has no way to print
    /// one. Inside `each="Lines"` it is one member's list, which prints like any other.
    fn check_row_pool_list_refs(&mut self, text: &str, walked: &[String], at: Pos) {
        if self.row_pools.is_empty() {
            return;
        }
        for body in interpolations(text) {
            let reference = body.split('|').next().unwrap_or("").trimmed().to_string();
            let Some((pool, field)) = reference.split_once('.') else {
                continue;
            };
            let listed = self
                .row_pools
                .get(pool)
                .is_some_and(|info| info.list_fields.contains(field));
            if !listed || walked.iter().any(|w| w == pool) {
                continue;
            }
            self.error(
                "TDC321",
                format!(
                    "${{{{{reference}}}}} can be a list on one member of \"{pool}\", so outside \
                     an each over the pool it is a list of lists"
                ),
                &format!("Print it inside <line each=\"{pool}\">, where it is one member's list."),
                at,
            );
        }
    }

    /// The names readable where the walk stands: in a pool its own members above this one, and — in
    /// a pool with a lifetime — the row's columns above the pool; otherwise the run's. `but` is a
    /// sequence to leave out with its fields.
    fn names_here(&self, but: Option<&str>) -> read_above::Scope {
        let own = |name: &str| {
            but.and_then(|but| name.strip_prefix(but))
                .is_some_and(|rest| rest.is_empty() || rest.starts_with('.'))
        };
        let above = self
            .names_above()
            .filter(|name| !own(name))
            .map(str::to_string)
            .collect();
        let pool = self.current_pool.clone().map(|pool| {
            let mut names = self.row_columns.clone().unwrap_or_default();
            names.extend(self.pool_fields.get(&pool).into_iter().flatten().cloned());
            (pool, names)
        });
        let reads_row = self
            .current_pool
            .as_ref()
            .is_some_and(|pool| self.row_reading_pools.contains(pool));
        read_above::Scope {
            above,
            pool,
            reads_row,
        }
    }

    /// TDC240 when `name`, read in `place`, is declared but not built yet. Asked once the walk is
    /// over.
    fn read_below(
        &self,
        name: &str,
        scope: &read_above::Scope,
        place: &str,
        at: Pos,
    ) -> Option<Diagnostic> {
        let below = read_above::declared_below(name, scope, &self.declared_above_listing())?;
        let hint = if read_above::is_below_pool(&below, scope) {
            read_above::move_above_pool(&below)
        } else if scope.above.is_empty() {
            "It is read while this column is being built, so the column it names has to come first."
                .to_string()
        } else {
            Self::declared_above_note(&scope.above)
        };
        let message = format!("\"{below}\" in {place} is not a sequence declared above this one");
        Some(Diagnostic::error("TDC240", message, &hint, at))
    }

    /// The `${{…}}` of every `<data>` inside a `<case>`, spliced back where the tag stood, so the
    /// report reads top to bottom.
    ///
    /// A case is built with its column, so a name declared below it is refused as surely as one
    /// nobody declared: the in-memory engine printed the braces. Inside a `<pool>` the names are
    /// the pool's own.
    fn run_pending_case_data(&mut self) {
        let mut shift = 0usize;
        for (at_index, text, pos, scope) in std::mem::take(&mut self.pending_case_data) {
            let before = self.diagnostics.len();
            self.check_case_data_names(&text, pos, &scope);
            let names = if self.custom_inject {
                Vec::new()
            } else {
                read_above::address_columns(&text)
            };
            // A plain word reads no column, and the list of every name is long.
            let everything = if names.is_empty() {
                Vec::new()
            } else {
                read_above::names_around(&scope, &self.declared_above_listing())
            };
            for name in names.iter().filter(|name| everything.contains(name)) {
                let below = self.read_below(name, &scope, "<data>", pos);
                self.diagnostics.extend(below);
            }
            let found = self.diagnostics.split_off(before);
            let count = found.len();
            let at = at_index + shift;
            self.diagnostics.splice(at..at, found);
            shift += count;
        }
    }

    /// The names of one such `<data>`: a pool's own, where it stands in one.
    fn check_case_data_names(&mut self, text: &str, pos: Pos, scope: &read_above::Scope) {
        let Some((pool, _)) = &scope.pool else {
            self.check_interpolation_refs(text, pos);
            return;
        };
        let names = read_above::names_around(scope, &self.declared_above_listing());
        let references = self.member_references.get(pool).cloned();
        let fields = names.iter().filter(|name| name.contains('.')).cloned();
        let run = (
            std::mem::replace(&mut self.declared_names, names.iter().cloned().collect()),
            std::mem::replace(&mut self.declared_fields, fields.collect()),
            std::mem::replace(
                &mut self.name_facts.pool_references,
                references.unwrap_or_default(),
            ),
        );
        self.case_scope = Some(names);
        self.check_interpolation_refs(text, pos);
        self.case_scope = None;
        self.declared_names = run.0;
        self.declared_fields = run.1;
        self.name_facts.pool_references = run.2;
    }

    /// The put-aside filters, decided now that every column is known.
    fn run_pending_filters(&mut self) {
        let mut shift = 0usize;
        for (at_index, pos, question) in std::mem::take(&mut self.pending_filters) {
            let problem = match &question {
                FilterQuestion::Reads(read, scope, records) => self
                    .read_below(&read.name, scope, "filter=", pos)
                    .or_else(|| self.filter_read(read, scope, records, pos)),
                FilterQuestion::Matches(filter) => self.never_matches(filter, pos),
            };
            if let Some(problem) = problem {
                self.diagnostics.insert(at_index + shift, problem);
                shift += 1;
            }
        }
    }

    /// TDC215 for a name a `filter=` reads as if it were a value, when it is a record, a field no
    /// record has or a whole pool.
    fn filter_read(
        &self,
        read: &read_above::FilterRead,
        scope: &read_above::Scope,
        records: &BTreeSet<String>,
        at: Pos,
    ) -> Option<Diagnostic> {
        let listed = read.listed;
        let read = expr_reads::Read {
            text: read.name.clone(),
            beside: None,
            matched: false,
        };
        if read.text == read.root() && !listed {
            return None; // a bare word may be meant as text
        }
        let site = expr_reads::Site {
            attribute: "filter",
            at,
        };
        let visible = VisibleNames {
            declared: &scope.above,
            records,
            finite_values: &BTreeMap::new(),
        };
        match expr_reads::judge(&read, &visible, site) {
            Verdict::Settled => None,
            Verdict::Refused(complaint) => Some(complaint),
            Verdict::Open => pool_reads::judge(&read, listed, &self.pool_tables(), site),
        }
    }

    /// TDC225: a `field == other` filter no member can pass, or `None`.
    ///
    /// What can be said before a single value exists: the member's field and the other side of the
    /// `==` each draw from a set the config writes down, and when those two sets do not overlap the
    /// filter can never match — not on some row, on every row. The run already refuses that, on row
    /// one, after building the pool; saying it at check time costs nothing and names both lists.
    ///
    /// Only DISJOINT sets are reported. A value that is merely rare is a refusal waiting for the
    /// row that draws it, and reporting it here would also refuse `percent="100,0"`, which never
    /// draws that value at all.
    fn never_matches(&self, filter: &FieldEquals, pos: Pos) -> Option<Diagnostic> {
        let FieldEquals {
            expression,
            pool,
            field,
            other,
            enclosing,
            quoted,
        } = filter;
        let field_values = self
            .pool_field_values
            .get(pool)
            .and_then(|by_field| by_field.get(field))
            .filter(|values| !values.is_empty())?;
        // A name no sequence has is a bare word, and the expression language reads a bare word as
        // its own text — that is how `filter="clinic == North"` says "northern only". So it is a
        // set of exactly one value.
        //
        // Inside a pool the names are the pool's own; at the top level they are the run's, which a
        // pool's fields are not. Read among every name, a field of a pool was a column wherever the
        // filter stood.
        let (is_column, column_values) = match enclosing {
            // A per-row pool's member reads a column of its row like any filter at the top.
            Some(own) if own.row_columns.contains(other) => {
                (true, self.name_facts.finite_values.get(other))
            }
            Some(own) => (
                self.pool_fields
                    .get(&own.pool)
                    .is_some_and(|f| f.contains(other)),
                self.pool_field_values
                    .get(&own.pool)
                    .and_then(|f| f.get(other)),
            ),
            None => {
                let pool_only = self.pool_fields.values().any(|f| f.contains(other));
                (
                    self.env_names.contains(other)
                        || (self.declared_names.contains(other) && !pool_only),
                    self.name_facts.finite_values.get(other),
                )
            }
        };
        // Declared below the pool, which is what TDC240 says about it.
        let below = |own: &PoolScope| {
            self.row_reading_pools.contains(&own.pool) && self.declared_names.contains(other)
        };
        if !is_column && !quoted && enclosing.as_ref().is_some_and(below) {
            return None;
        }
        // In quotes it is a word whatever the columns are called.
        let is_column = is_column && !quoted;
        let other_values = if is_column {
            column_values.filter(|values| !values.is_empty())?.clone()
        } else {
            vec![other.clone()]
        };
        // Compared the way `==` compares two texts, so the check cannot refuse a config the run
        // would have answered. Raw text refused `code == Want` where the members hold 01,02,03 and
        // the column produces 1,2,3 — the same question written with one extra term matched every
        // row.
        let field_keys: BTreeSet<String> = field_values.iter().map(|v| match_key(v)).collect();
        if other_values
            .iter()
            .any(|v| field_keys.contains(&match_key(v)))
        {
            return None;
        }

        let message = if is_column {
            format!(
                "filter=\"{expression}\" can never match — no value \"{other}\" produces is a \
                 \"{field}\" any member of pool \"{pool}\" could hold"
            )
        } else {
            format!(
                "filter=\"{expression}\" can never match — no member of pool \"{pool}\" holds \
                 \"{field}\" = \"{other}\""
            )
        };
        let produced = if is_column {
            format!("\"{other}\" produces: {}. ", other_values.join(", "))
        } else {
            String::new()
        };
        let hint = format!(
            "\"{field}\" is drawn from: {}. {produced}A filter narrows the members a row may draw \
             from, and every row would be left with none.",
            field_values.join(", ")
        );
        Some(Diagnostic::error("TDC225", message, &hint, pos))
    }

    /// A member that draws from another pool may only name a pool declared ABOVE.
    ///
    /// The engine builds pools in declaration order, so this is not a style rule:
    /// a pool named below has no table yet when this one is computed, and a pool
    /// naming itself never would. Both used to pass validation and produce a
    /// member with no fields, which surfaced far away as "not a field of R" —
    /// blaming the line that reads for a mistake made in the declaration.
    ///
    /// Declaration order is also the entire cycle check: a cycle cannot be
    /// written down, so there is nothing to detect.
    /// A pool's own checks, said where it stands: its attributes, what it may hold, and the
    /// pools its members may draw from — only those ALREADY seen, which makes a cycle
    /// unwritable.
    fn open_pool(&mut self, pool: &Element, above: &[String]) {
        self.check_pool(pool);
        self.check_pool_member_refs(pool, above);
    }

    /// Keeps the records of a pool that closes, for the conditions put aside inside it.
    fn put_records_away(&mut self, pool: &Element) {
        if let Some(name) = pool.attr_value("name") {
            let records = std::mem::take(&mut self.name_facts.valueless_names);
            self.pool_records.insert(name.to_string(), records);
        }
    }

    /// The pools built once for the run: tables, of which no row has a column.
    fn pool_tables(&self) -> Vec<&str> {
        self.pool_fields
            .keys()
            .map(String::as_str)
            .filter(|name| !self.row_pools.contains_key(*name))
            .collect()
    }

    /// After a pool's members: a second pool under one name, and a table nobody reads.
    fn close_pool(&mut self, pool: &Element, above: &mut Vec<String>) {
        if let Some(name) = pool.attr_value("name") {
            if above.iter().any(|p| p == name) {
                // The second pool quietly replaced the first, and the only sign was a TDC193
                // in the block about a field that "does not exist" — the wrong place to look.
                self.error(
                    "TDC241",
                    format!("duplicate pool name \"{name}\""),
                    "A pool is reached by name, so two of them cannot share one. Rename or remove \
                     the second.",
                    pool.pos,
                );
            } else {
                above.push(name.to_string());
            }
        }
        // A per-row pool is read through its fields and `each`, and only its own row's members
        // are ever in memory: there is no unread table to warn about.
        if !is_row_pool_node(pool) {
            self.check_pool_is_read(pool);
        }
    }

    /// A child of a `<pool>` that is not a member. A `<data>` is misplaced: a pool publishes
    /// NAMED fields, so a tag with no name has nothing to address it by. Anything else is a tag
    /// a pool does not hold.
    fn stray_in_pool(&mut self, child: &Element, parent: &str) {
        if child.kind == Kind::Data {
            self.misplaced_child("data", parent, &tables::POOL_CHILDREN, child.pos);
        } else {
            self.unknown_child(
                parent,
                &child.name,
                "TDC010",
                &tables::POOL_CHILDREN,
                child.pos,
            );
        }
    }

    fn check_pool_member_refs(&mut self, pool: &Element, above: &[String]) {
        let pool_name = pool.attr_value("name").unwrap_or_default().to_string();
        for member in pool_member_nodes(pool) {
            let Some(target) = member_pool_ref(member) else {
                continue;
            };
            if above.iter().any(|p| p == &target) {
                continue;
            }
            let itself = target == pool_name;
            let message = if itself {
                format!("pool \"{pool_name}\" draws from itself")
            } else {
                format!(
                    "pool \"{pool_name}\" draws from \"{target}\", which is not declared above it"
                )
            };
            let hint = if itself {
                "A pool is built before its own members exist, so there is nothing to draw. That \
                 order is also why a cycle between pools cannot be written down."
                    .to_string()
            } else {
                format!(
                    "Pools are built in declaration order, so a pool can only read the pools \
                     above it. Move \"{target}\" above \"{pool_name}\". That order is also why a \
                     cycle between pools cannot be written down."
                )
            };
            self.error("TDC236", message, &hint, member.pos);
        }
    }

    /// A `<pool>`'s own attributes and the tags that cannot live in one (TDC230).
    ///
    /// What is inside a legal child is NOT checked here — the pool's members go
    /// through the same checks the top level gets, which is the whole point of
    /// the construct — and a tag a pool does not hold is reported where it stands
    /// among them (`stray_in_pool`).
    fn check_pool(&mut self, node: &Element) {
        let name = node.attr_value("name").map(|s| s.trimmed()).unwrap_or("");
        if name.is_empty() {
            self.error(
                "TDC222",
                "<pool> has no name".to_string(),
                "A pool is read by name: <pool name=\"Doctors\" count=\"30\">, then \
                 <gen type=\"pool\" value=\"Doctors\"/>.",
                node.pos,
            );
        }
        let raw = node.attr_value("count").map(|s| s.trimmed()).unwrap_or("");
        if is_row_pool_node(node) {
            // A per-row pool's count is how many members ONE row gets, and it may name a column
            // declared above — the row's columns `open_row_pool` gathered.
            let row_columns = self.row_columns.clone().unwrap_or_default();
            self.check_row_pool_lifetime(node, &row_columns);
        } else if raw.is_empty() {
            let shown = if name.is_empty() {
                String::new()
            } else {
                format!(" name=\"{name}\"")
            };
            self.error(
                "TDC222",
                format!("<pool{shown}> has no count"),
                "count is how many members the table holds — thirty doctors for two thousand \
                 patients: count=\"30\".",
                node.pos,
            );
        } else {
            match raw.parse::<i64>() {
                Ok(count) if count >= 1 => {
                    if count > pool::POOL_MAX_MEMBERS {
                        self.error(
                            "TDC235",
                            format!(
                                "<pool> holds {} members — more than the {} a pool may hold",
                                Self::grouped(count),
                                Self::grouped(pool::POOL_MAX_MEMBERS)
                            ),
                            "A pool is kept in memory for the whole run (measured: ~320 bytes a \
                             member with four fields), so this would cost hundreds of megabytes \
                             before the first row. If you meant the number of ROWS, that is count \
                             on <env>.",
                            node.pos,
                        );
                    } else if count > pool::POOL_WARN_MEMBERS {
                        self.warn(
                            "TDC234",
                            format!(
                                "<pool> holds {} members and stays in memory for the whole run",
                                Self::grouped(count)
                            ),
                            "Measured at ~320 bytes a member with four fields — 100,000 members \
                             cost about 29 MB. It works; it is worth being deliberate about. If \
                             you meant the number of ROWS, that is count on <env>.",
                            node.pos,
                        );
                    }
                }
                _ => self.error(
                    "TDC223",
                    format!("<pool> count \"{raw}\" is not a whole number of members"),
                    "Use a whole number of at least 1 — a pool of nothing has no member to hand \
                     out.",
                    node.pos,
                ),
            }
        }

        for child in &node.children {
            if !matches!(child.kind, Kind::OpenClose | Kind::SelfClosing) {
                continue;
            }
            let Some(reason) = forbidden_in_pool(&child.name) else {
                continue;
            };
            self.error(
                "TDC230",
                format!("<{}> cannot live inside a <pool>", child.name),
                &format!("{reason}."),
                child.pos,
            );
        }
    }

    /// TDC319: a `<gen type="pool">` drawing from a per-row pool. True when it was refused.
    ///
    /// Not "unknown pool": it is declared, and saying otherwise would send the reader looking for
    /// a typo. It is the row's own list, with no single member for a reference to take.
    ///
    /// A pool shared by a group of rows IS drawn from — by a row below it. Above it, TDC324: the
    /// table is built inside the run, row by row. Inside a pool, TDC319 again: a pool's members
    /// are drawn before the rows they would read a group from exist, or — inside another pool
    /// with a lifetime — from tables of their own; there is no group there. Said where the
    /// member stands, as the reference walks them.
    fn drawn_from_a_row_pool(&mut self, gen: &Element, pool_name: &str, in_pool: bool) -> bool {
        let Some(info) = self.row_pools.get(pool_name) else {
            return false;
        };
        if info.group {
            if in_pool {
                self.error(
                    "TDC319",
                    format!(
                        "<gen type=\"pool\"> inside a pool draws from \"{pool_name}\", which is \
                         shared by a group of rows"
                    ),
                    &format!(
                        "A group pool's table belongs to the rows of a group, and a pool's members \
                         are not rows. Draw from \"{pool_name}\" in a <sequence> of the row, \
                         declared below it."
                    ),
                    gen.pos,
                );
                return true;
            }
            if self
                .declared_names
                .contains(&format!("{pool_name}._length"))
            {
                return false;
            }
            self.error(
                "TDC324",
                format!(
                    "<gen type=\"pool\"> draws from \"{pool_name}\", which is declared below it"
                ),
                &format!(
                    "A pool shared by a group of rows is built inside the run, row by row, so a \
                     column reads it only after it: move <pool name=\"{pool_name}\"> above this \
                     sequence."
                ),
                gen.pos,
            );
            return true;
        }
        self.error(
            "TDC319",
            format!("<gen type=\"pool\"> draws from \"{pool_name}\", which is built per row"),
            &format!(
                "A per-row pool belongs to its row whole. Read its fields as \
                 ${{{{{pool_name}.field}}}}, count its members with ${{{{{pool_name}._length}}}}, \
                 or print them one per line with <line each=\"{pool_name}\">."
            ),
            gen.pos,
        );
        true
    }

    /// TDC224: a `<gen type="pool">` naming no declared pool. The pools are listed, and the
    /// near one offered, in the order they are declared.
    fn undeclared_pool(&mut self, gen: &Element, pool_name: &str) {
        let declared = self.pool_order.clone();
        let hint = if declared.is_empty() {
            "Declare it first: <pool name=\"…\" count=\"…\"> inside the same <env>.".to_string()
        } else {
            format!("Declared pools: {}.", declared.join(", "))
        };
        self.error_near(
            "TDC224",
            format!("<gen type=\"pool\"> draws from \"{pool_name}\", which is not a declared pool"),
            &hint,
            gen.pos,
            &crate::errors::closest_match(pool_name, &declared),
        );
    }

    /// Publish `Ref.field` for a `<gen type="pool">`, and check what it names.
    fn register_pool_reference(&mut self, sequence: &Element, name: &str) {
        for child in &sequence.children {
            if child.name != "gen" || child.attr_value("type") != Some("pool") {
                continue;
            }
            let pool_name = child.attr_value("value").map(|s| s.trimmed()).unwrap_or("");
            if self.drawn_from_a_row_pool(child, pool_name, false) {
                continue;
            }
            let Some(fields) = self.pool_fields.get(pool_name).cloned() else {
                self.undeclared_pool(child, pool_name);
                continue;
            };
            self.check_pool_filter(child, name, pool_name, &fields, None);
            for field in &fields {
                self.declared_names.insert(format!("{name}.{field}"));
                self.declared_fields.push(format!("{name}.{field}"));
                self.list_declared(format!("{name}.{field}"));
                // Declared above whatever follows, like the reference itself:
                // `of="ADay.ddate"` measures from a field of a record drawn a few columns up.
                self.declared_order.push(format!("{name}.{field}"));
            }
            // The reference itself is a record, not a value: nothing to print.
            self.name_facts.valueless_names.insert(name.to_string());
            self.name_facts.pool_references.insert(name.to_string());
        }
    }

    /// A `<gen type="pool">` inside a pool: the pool it names, and its filter, read against the
    /// enclosing pool's own fields.
    fn check_pool_references_in_pool(&mut self, sequence: &Element, name: &str, enclosing: &str) {
        for child in &sequence.children {
            if child.name != "gen" || child.attr_value("type") != Some("pool") {
                continue;
            }
            let pool_name = child.attr_value("value").map(|s| s.trimmed()).unwrap_or("");
            if self.drawn_from_a_row_pool(child, pool_name, true) {
                continue;
            }
            let Some(fields) = self.pool_fields.get(pool_name).cloned() else {
                self.undeclared_pool(child, pool_name);
                continue;
            };
            self.check_pool_filter(child, name, pool_name, &fields, Some(enclosing));
            self.name_facts.valueless_names.insert(name.to_string());
            self.member_references
                .entry(enclosing.to_string())
                .or_default()
                .insert(name.to_string());
            for field in &fields {
                self.declared_names.insert(format!("{name}.{field}"));
                self.declared_fields.push(format!("{name}.{field}"));
                self.declared_order.push(format!("{name}.{field}"));
                self.list_declared(format!("{name}.{field}"));
            }
        }
    }

    /// What `filter=` may name.
    ///
    /// A qualified `Pool.field` says exactly what it means, so a field the pool
    /// has not got is a certain mistake. An UNQUALIFIED unknown name is left
    /// alone: the expression language reads a bare word as a string literal,
    /// which is how `filter="c == North"` says "northern only".
    fn check_pool_filter(
        &mut self,
        gen: &Element,
        owner: &str,
        pool_name: &str,
        fields: &[String],
        enclosing: Option<&str>,
    ) {
        let Some(expression) = gen.attr_value("filter") else {
            return;
        };
        if expression.trimmed().is_empty() {
            return;
        }

        // The little language itself. The name checks below are about THIS pool's fields and
        // say nothing about whether the expression is runnable at all.
        self.check_expression_at(expression, gen.at("filter"), "filter= expression", "a");

        for (qualifier, field) in dotted_names(expression) {
            if qualifier != pool_name || fields.iter().any(|f| f == &field) {
                continue;
            }
            self.error(
                "TDC226",
                format!(
                    "filter= reads \"{qualifier}.{field}\", but pool \"{pool_name}\" has no \
                     field \"{field}\""
                ),
                &if fields.is_empty() {
                    format!("Pool \"{pool_name}\" declares no fields.")
                } else {
                    format!("Fields of \"{pool_name}\": {}.", fields.join(", "))
                },
                gen.pos,
            );
        }
        // The columns a filter can also mean: the run's, or — written inside a pool — that
        // pool's own fields, the only names its members read.
        let visible: BTreeSet<String> = match enclosing {
            Some(pool) => self
                .pool_fields
                .get(pool)
                .cloned()
                .unwrap_or_default()
                .into_iter()
                .collect(),
            None => self.env_names.clone(),
        };
        let mut seen: BTreeSet<String> = BTreeSet::new();
        for word in plain_names(expression) {
            if !seen.insert(word.clone()) {
                continue;
            }
            if !fields.iter().any(|f| f == &word) || !visible.contains(&word) {
                continue;
            }
            self.error(
                "TDC232",
                format!(
                    "\"{word}\" in filter= is both a field of pool \"{pool_name}\" and a \
                     sequence — which one is meant is not decidable"
                ),
                &format!(
                    "Rename one of them. Qualifying one side (\"{pool_name}.{word}\") does not \
                     help: the other \"{word}\" still reads as the member's field, so the test \
                     would compare a value with itself."
                ),
                gen.pos,
            );
        }

        // The reference's own name is not above itself: a filter reading the member it is choosing
        // has no answer.
        let here = self.names_here(Some(owner));
        for read in read_above::filter_reads(expression, pool_name, fields) {
            self.pending_filters.push((
                self.diagnostics.len(),
                gen.at("filter"),
                FilterQuestion::Reads(read, here.clone(), self.name_facts.valueless_names.clone()),
            ));
        }

        // `field == Something` — the one filter shape a check can decide,
        // recognised the same way the engine's fast path recognises it, by
        // looking at the text rather than a parsed tree, so what the reader sees
        // and what is checked are the same thing.
        let sides: Vec<&str> = expression.split("==").collect();
        if sides.len() != 2 {
            return;
        }
        let left = sides[0].trimmed();
        let right = sides[1].trimmed();
        let equals = |field: &str, other: &str, quoted: bool| {
            FilterQuestion::Matches(FieldEquals {
                expression: expression.trimmed().to_string(),
                pool: pool_name.to_string(),
                field: field.to_string(),
                other: other.to_string(),
                enclosing: enclosing.map(|pool| PoolScope {
                    pool: pool.to_string(),
                    row_columns: self.row_columns.clone().unwrap_or_default(),
                }),
                quoted,
            })
        };
        // `dept == 'North'` is `dept == North` with the word marked as one. Only the bare
        // spelling was read here, so a filter that could never match passed the check and stopped
        // the run.
        for (field, literal) in [(left, quoted_text(right)), (right, quoted_text(left))] {
            let Some(literal) = literal.filter(|_| fields.iter().any(|f| f == field)) else {
                continue;
            };
            let question = equals(field, literal, true);
            self.pending_filters
                .push((self.diagnostics.len(), gen.pos, question));
            return;
        }
        if !is_plain_name(left) || !is_plain_name(right) {
            return;
        }
        let left_is_field = fields.iter().any(|f| f == left);
        let right_is_field = fields.iter().any(|f| f == right);
        // Both sides a field compares the candidate with itself, which is a
        // different mistake and not one this check can speak to.
        if left_is_field == right_is_field {
            return;
        }
        let (field, other) = if left_is_field {
            (left, right)
        } else {
            (right, left)
        };
        let question = equals(field, other, false);
        self.pending_filters
            .push((self.diagnostics.len(), gen.pos, question));
    }

    /// A group of fewer than two sequences constrains nothing.
    ///
    /// It used to be dropped in silence: `check` called the config valid and
    /// the run drew repeats anyway. A warning rather than an error — the config
    /// still runs, it just does not do what it was written for.
    /// TDC221: a group with fewer than two members constrains nothing.
    ///
    /// A self-closing member is counted too. It is an error in its own right (TDC036 — it can
    /// hold no `<gen>`), and counting it keeps THIS message honest: "wraps no sequences" in
    /// front of two `<sequence>` tags reads as a lie and sends the author looking in the wrong
    /// place.
    fn check_group_size(&mut self, group: &Element) {
        let tag = group.name.clone();
        let members = group
            .children
            .iter()
            .filter(|c| {
                matches!(c.kind, Kind::OpenClose | Kind::SelfClosing)
                    && (c.name == "sequence" || c.name == "mix" || c.name == "switch")
            })
            .count();
        if members >= 2 {
            return;
        }
        let counted = if members == 0 {
            "no sequences"
        } else {
            "one sequence"
        };
        let hint = if tag == "uniq" {
            "Put at least two <sequence> members in it, or drop the wrapper and write \
             uniq=\"true\" on the one sequence — that draws without replacement."
        } else {
            "Put at least two <sequence> members in it, or drop the wrapper: there is \
             nothing for a single value to differ from."
        };
        self.warn(
            "TDC221",
            format!(
                "<{tag}> wraps {counted} — a group constrains its members against each \
                 other, so it does nothing here"
            ),
            hint,
            group.pos,
        );
    }

    /// A `<uniq>`/`<distinct>` about to have its members walked: what is said of the group as
    /// a whole comes first, in the reference's order. Inside a pool only its size is judged.
    fn open_group(&mut self, env: &Element, group: &Element, in_pool: bool) {
        let tag = group.name.clone();
        if in_pool {
            self.check_group_size(group);
            return;
        }
        // Every stranger here is TDC010, a `<gen>` included: a group's members are whole
        // columns, and the placement note for a `<gen>` belongs to a container that could
        // hold one.
        self.check_contained(group, &tag, "TDC010", &tables::ENV_GROUP_CHILDREN);
        self.check_group_size(group);
        for member in &group.children {
            if member.kind == Kind::OpenClose && member.name == "sequence" {
                self.check_group_derived_member(member, &tag);
            }
        }
        for member in &group.children {
            if member.kind == Kind::OpenClose
                && matches!(member.name.as_str(), "sequence" | "mix" | "switch")
            {
                self.check_group_http_member(member, &tag);
            }
        }
        self.check_group_members_on_group_pools(group);
        self.check_group_pool_members(env, group);
    }

    /// TDC036: a `<sequence name="X"/>` written with no body at all. It looks like it declares
    /// a column and declares nothing: a self-closing tag cannot hold the `<gen>` that says how
    /// values are produced.
    fn self_closing_sequence(&mut self, sequence: &Element) {
        let name = sequence.attr_value("name").unwrap_or("?").to_string();
        self.error(
            "TDC036",
            format!("<sequence name=\"{name}\"> has no <gen> child"),
            "A sequence needs at least one <gen type=\"…\"/> describing how values are \
             produced. For a percentage distribution use a standalone <mix name=\"…\"> in \
             <env>.",
            sequence.pos,
        );
    }

    /// An `<env>` child that declares nothing, checked where it stands.
    fn check_env_child(&mut self, child: &Element) {
        if child.kind == Kind::SelfClosing && child.name == "sequence" {
            self.self_closing_sequence(child);
            return;
        }
        if child.name == "assert" {
            self.check_assert_body(child);
            self.check_assert(child);
            return;
        }
        if child.kind == Kind::OpenClose && is_fixture_tag(&child.name) {
            // A fixture holds text and <line>s. Anything else was ignored in silence.
            self.check_fixture_children(child);
            return;
        }
        self.check_child(child, "env", &tables::ENV_CHILDREN);
    }

    /// A member of an env-level group has to produce one value per row.
    ///
    /// The constraint is stated between sequences, so a compound has no single
    /// value to compare or to make unique. Refusing is the only honest answer:
    /// silently using its first field would enforce something the config did not
    /// ask for.
    fn check_env_group_member(&mut self, sequence: &Element, tag: &str) {
        let gens: Vec<&Element> = sequence.children.iter().filter(|c| is_gen(c)).collect();
        let named = gens.iter().filter(|g| g.attr("name").is_some()).count();

        if named > 0 || gens.len() > 1 {
            let name = sequence.attr_value("name").unwrap_or("?").to_string();
            self.error(
                "TDC129",
                format!(
                    "<sequence name=\"{name}\"> inside a config-level <{tag}> must produce a \
                     single value"
                ),
                &format!(
                    "A <{tag}> around sequences uses one value per sequence. Use a simple <gen> or \
                     a <switch> sequence, not a compound (multi-field) one."
                ),
                sequence.pos,
            );
        }
    }

    /// TDC325: a `<uniq>` or `<distinct>` member that draws from a pool shared by a group of
    /// rows.
    ///
    /// Such a group compares which member each row took out of ONE table, and a group pool has
    /// one per group: there is no one set of members to draw from without replacement.
    fn check_group_members_on_group_pools(&mut self, wrapper: &Element) {
        {
            for member in &wrapper.children {
                if member.kind != Kind::OpenClose || member.name != "sequence" {
                    continue;
                }
                let Some(pool) = member
                    .children
                    .iter()
                    .find(|c| c.name == "gen" && c.attr_value("type") == Some("pool"))
                    .map(|gen| gen.attr_value("value").unwrap_or("").trimmed().to_string())
                else {
                    continue;
                };
                if !self.row_pools.get(&pool).is_some_and(|info| info.group) {
                    continue;
                }
                let name = member.attr_value("name").unwrap_or("?").to_string();
                self.error(
                    "TDC325",
                    format!(
                        "<{}> holds <sequence name=\"{name}\">, which draws from \"{pool}\", a \
                         pool shared by a group of rows",
                        wrapper.name
                    ),
                    "The rows of one group draw from the same table and the rows of another from \
                     a different one, so there is no one set of members to draw from without \
                     replacement. To keep a group's members apart, write uniq=\"true\" on a member \
                     inside the pool.",
                    member.pos,
                );
            }
        }
    }

    /// A group whose members draw from a `<pool>`.
    ///
    /// The group's promise is kept by member IDENTITY here — no two of them hand
    /// one row the same member — because a record has no value of its own to
    /// compare. That works, and these are the three shapes it cannot mean:
    ///
    ///   * a reference beside an ordinary sequence: one holds a record and the
    ///     other a string, and there is no field the comparison would be about;
    ///   * references to two DIFFERENT pools: a doctor is never the same record
    ///     as a ward, so the group would be satisfied without doing anything;
    ///   * more references than the pool has members: no arrangement exists.
    ///
    /// All three used to be accepted and then do nothing at all.
    fn check_group_pool_members(&mut self, env: &Element, group: &Element) {
        let mut counts: BTreeMap<String, usize> = BTreeMap::new();
        for child in &env.children {
            if child.kind != Kind::OpenClose || child.name != "pool" {
                continue;
            }
            if let (Some(name), Some(raw)) = (child.attr_value("name"), child.attr_value("count")) {
                if let Ok(n) = raw.trimmed().parse::<usize>() {
                    if n > 0 {
                        counts.insert(name.to_string(), n);
                    }
                }
            }
        }

        for wrapper in [group] {
            let tag = wrapper.name.clone();
            let mut pooled: Vec<(String, String)> = Vec::new();
            let mut plain: Vec<(String, Pos)> = Vec::new();
            for member in &wrapper.children {
                if member.kind != Kind::OpenClose || member.name != "sequence" {
                    continue;
                }
                let name = member.attr_value("name").unwrap_or("?").to_string();
                let gens: Vec<&Element> = member.children.iter().filter(|c| is_gen(c)).collect();
                let pool = match gens.as_slice() {
                    [one] if one.attr_value("type") == Some("pool") => {
                        Some(one.attr_value("value").unwrap_or("").trimmed().to_string())
                    }
                    _ => None,
                };
                match pool {
                    Some(pool) => pooled.push((name, pool)),
                    None => plain.push((name, member.pos)),
                }
            }
            if pooled.is_empty() {
                continue;
            }

            if let Some((plain_name, pos)) = plain.first().cloned() {
                let (ref_name, ref_pool) = pooled[0].clone();
                self.error(
                    "TDC302",
                    format!(
                        "<{tag}> mixes <sequence name=\"{plain_name}\">, which draws a value, \
                         with <sequence name=\"{ref_name}\">, which draws a whole member of \
                         pool \"{ref_pool}\" — there is nothing the two can be compared on"
                    ),
                    &format!(
                        "A <{tag}> over pool references compares WHICH MEMBER each row took; \
                         over ordinary sequences it compares the value. One group does one of \
                         the two. To keep a value away from a member's field, filter instead: \
                         <gen type=\"pool\" filter=\"field != Other\"/>."
                    ),
                    pos,
                );
                continue;
            }

            // In the order the references first name them, as the reference lists them.
            let mut unique: Vec<&str> = Vec::new();
            for (_, pool) in &pooled {
                if !unique.contains(&pool.as_str()) {
                    unique.push(pool.as_str());
                }
            }
            if unique.len() > 1 {
                let names = unique.join(", ");
                self.error(
                    "TDC302",
                    format!(
                        "<{tag}> holds references to {} different pools ({names}) — a member of \
                         one is never a member of another, so the group would be satisfied \
                         without changing anything",
                        unique.len()
                    ),
                    "Group the references that draw from the SAME pool. Two pools cannot collide.",
                    wrapper.pos,
                );
                continue;
            }

            let pool = pooled[0].1.clone();
            if let Some(available) = counts.get(&pool) {
                if *available < pooled.len() {
                    self.error(
                        "TDC302",
                        format!(
                            "<{tag}> puts {} references on pool \"{pool}\", which has {available} \
                             members — one row cannot give each of them a different one",
                            pooled.len()
                        ),
                        &format!(
                            "Raise count= on <pool name=\"{pool}\"> to at least {}, or take a \
                             reference out of the group.",
                            pooled.len()
                        ),
                        wrapper.pos,
                    );
                }
            }
        }
    }

    /// A `<uniq>` or `<distinct>` member that calls a web service — TDC314.
    ///
    /// `<uniq>` MOVES values between rows, and a service's answer belongs to the row it
    /// was asked for: measured on the reference, 197 of 200 hashes beside their password
    /// column landed on another row. `<distinct>` asks for another value, and a service
    /// answers each row once, so every retry was the same request again. Anywhere inside
    /// the member counts.
    fn check_group_http_member(&mut self, member: &Element, tag: &str) {
        let Some(gen) = first_http_gen(member) else {
            return;
        };
        let name = member.attr_value("name").unwrap_or("?").to_string();
        let why = if tag == "uniq" {
            "the group moves values between rows, and an answer belongs to the row it was asked for"
        } else {
            "the group asks for another value, and a service answers each row once"
        };
        self.error(
            "TDC314",
            format!(
                "<{} name=\"{name}\"> calls a web service (type=\"http\"), which cannot be a \
                 member of <{tag}>: {why}",
                member.name
            ),
            &format!(
                "Put the <{tag}> around the columns the service reads (in=) and leave the http \
                 column outside it \u{2014} it follows its inputs. To require the answers \
                 themselves to differ, write uniq=\"true\" on the http sequence: the run checks \
                 them and stops at the first repeat."
            ),
            gen.pos,
        );
    }

    /// A DERIVED column inside a `<uniq>` or `<distinct>` group.
    ///
    /// A group is a rearrangement: it keeps every member's multiset of values and permutes
    /// the columns until each record is unique. Sound for drawn columns — a draw means the
    /// same wherever it lands — and destructive for a derived one, whose value is a
    /// statement ABOUT the row it was computed for. Measured on the reference, `<uniq>` over
    /// `A` (1..5) and `F = A * 10` gave `2|20  3|20  3|30  2|30  5|50`: two rows of five
    /// saying that ten times three is twenty, with `check` calling the config valid.
    ///
    /// A `<compute>` is the same case from the other side — `f(x)` is `f(x)`, so it has no
    /// pool to draw from and no column of its own to rearrange.
    fn check_group_derived_member(&mut self, sequence: &Element, tag: &str) {
        let name = sequence.attr_value("name").unwrap_or("?").to_string();
        for child in &sequence.children {
            if child.kind == Kind::OpenClose && child.name == "compute" {
                self.error(
                    "TDC296",
                    format!(
                        "<sequence name=\"{name}\"> holds a <compute>, which cannot be a member \
                         of <{tag}>: it derives its value from other columns, so it has nothing \
                         of its own to rearrange and cannot keep the group's promise"
                    ),
                    &format!(
                        "Put the <{tag}> around the <gen> sequences the <compute> READS. Its \
                         value follows them, so arranging the inputs arranges the result."
                    ),
                    child.pos,
                );
                return;
            }
            if !is_gen(child) {
                continue;
            }
            let attrs = child.attr_map();
            let gen_type = attrs.get("type").map(String::as_str);
            if !is_derived(gen_type, &attrs) {
                continue;
            }
            let described = match gen_type {
                Some("date") => "a date measured from another column (of=)".to_string(),
                Some(other) => format!("a type=\"{other}\" column"),
                None => "a computed column".to_string(),
            };
            self.error(
                "TDC296",
                format!(
                    "<sequence name=\"{name}\"> holds {described}, which cannot be a member of \
                     <{tag}>: the group rearranges finished columns, and a computed value moved \
                     to another row no longer describes that row"
                ),
                &format!(
                    "Put the {tag} group around the columns this one READS, and leave the \
                     computed column outside it. It follows whatever the group arranges, so it \
                     stays true row by row."
                ),
                child.pos,
            );
            return;
        }
    }

    /// `expr=` is what a formula IS, and every name in it must be a column declared above.
    fn check_formula(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>, place: &str) {
        if gen_type != Some("formula") {
            return;
        }
        let source = attrs.get("expr").map(|s| s.trimmed()).unwrap_or("");
        if source.is_empty() {
            self.error(
                "TDC294",
                "<gen type=\"formula\"> does not say what to compute".to_string(),
                "Add expr=\"…\" — the arithmetic this column is, written the way an if= condition is written: expr=\"0.75 * Height - 58\".",
                // An ABSENT attribute has no value to underline, so the tag is the
                // target — as for every other missing-attribute refusal. Pointing at
                // type= put the caret on the one thing written correctly.
                gen.pos,
            );
            return;
        }
        // Before the parser gets a chance to blame the "&": a config is XML-SHAPED and not XML,
        // so `&amp;&amp;` is five literal characters, and a parse error pointing at a character
        // the author never typed explains nothing.
        if let Some((found, means)) = xml_entity(source) {
            self.error(
                "TDC294",
                format!(
                    "expr=\"{source}\": nothing is expanded here, so \"{found}\" is {} literal \
                     characters, not \"{means}\"",
                    found.len()
                ),
                &format!(
                    "Write {means} directly — TDC reads the characters as typed, and the raw \
                     character is what the expression parser reads."
                ),
                gen.at("expr"),
            );
            return;
        }
        // What does not parse at all is no expression. Two side by side, or one nested past
        // the ceiling, ARE read — and refused below in the words every expression gets.
        if let Err(e) = expr::parse(source) {
            let message = e.message();
            if message != expr::NOT_ONE_EXPRESSION && !message.contains("nests deeper than") {
                self.error(
                    "TDC294",
                    format!("expr=\"{source}\" is not an expression: {message}"),
                    "The same little language as if= — see the expressions reference.",
                    gen.at("expr"),
                );
                return;
            }
        }
        if let Err(e) = crate::generators::formula::decimals_of(attrs) {
            self.error(
                "TDC294",
                e.message().to_string(),
                "decimals= rounds the answer. Without it the value prints in full.",
                gen.at("decimals"),
            );
        }
        self.check_param_names(gen, "expr", source, place);
    }

    /// A derived column in a place it cannot mean anything.
    ///
    /// `running`, `stat` and a formula that reads `prev()` are WHOLE columns — the rows before
    /// this one, or all of them — so they must be a `<sequence>` of their own. A plain formula
    /// and a date offset read only their own row, so a branch (a `<case>`, an `if=` branch) can
    /// hold them. None of the four is a part or a field of a record: a record's parts are drawn
    /// and rearranged together, and a computed value moved to another row no longer describes
    /// it.
    fn check_derived_place(
        &mut self,
        gen: &Element,
        attrs: &Attrs,
        gen_type: Option<&str>,
        place: &'static str,
    ) {
        if place == "sequence" {
            return;
        }
        if !is_derived(gen_type, attrs) {
            return;
        }
        let whole_run = matches!(gen_type, Some("running" | "stat"))
            || (gen_type == Some("formula")
                && expr::parse(attrs.get("expr").map(String::as_str).unwrap_or(""))
                    .is_ok_and(|parsed| calls_prev(&parsed)));
        let in_record = place == "part" || place == "field";
        if !whole_run && !in_record {
            return;
        }
        let carries_if = attrs.contains_key("if");
        let at = if place == "branch" && carries_if {
            gen.at("if")
        } else {
            gen.at("type")
        };
        let described = gen_type.unwrap_or("");
        let what = if described == "date" {
            "a date measured from another column (of=)".to_string()
        } else if described == "formula" && whole_run {
            "a type=\"formula\" column that reads prev()".to_string()
        } else {
            format!("a type=\"{described}\" column")
        };
        let where_ = if place == "branch" && carries_if {
            "carry if="
        } else {
            place_where(place)
        };
        let (message, hint) = if whole_run {
            (
                format!("{what} is built for the whole run, so it cannot {where_}"),
                if place == "branch" && carries_if {
                    "It reads other columns in declaration order and produces one column, not a \
                     value chosen per row. Put the condition where the value is USED \u{2014} \
                     `<data if=\"\u{2026}\">` \u{2014} or compute the column unconditionally \
                     and branch on it afterwards."
                } else {
                    "It reads other columns in declaration order and produces one column. Declare \
                     it as a <sequence> of its own, above this one, and use it here by name \
                     \u{2014} ${{Total}} in a <data>, or Total inside a formula."
                },
            )
        } else {
            (
                format!("{what} is computed from other columns, so it cannot {where_}"),
                "Declare it as a <sequence> of its own and put it into the record where the \
                 record is printed: <data>ID-${{Total}}</data>.",
            )
        };
        self.error("TDC295", message, hint, at);
    }

    /// `read="quantile"` — the file as a sorted sample rather than a bag of values.
    ///
    /// Everything refused here asks for TWO readings of one file at once. `weight=` says the
    /// shares live in a second column; `read="quantile"` says the values ARE the
    /// distribution. `row=` links several columns to one LINE, and a quantile answer is a
    /// point between two of them. `order="sequential"` walks the list in order, which a
    /// distribution has no notion of.
    fn check_quantile_read(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("file") {
            return;
        }
        let read = attrs.get("read").map(|s| s.trimmed()).unwrap_or("");
        let sample = attrs.get("sample").map(|s| s.trimmed()).unwrap_or("");

        if attrs.contains_key("read") && read != "quantile" {
            self.error(
                "TDC297",
                format!(
                    "read=\"{read}\" is not a way of reading a file \u{2014} the only one is \
                     \"quantile\""
                ),
                "Leave read= off to pick one of the file's values at random, or write \
                 read=\"quantile\" to read the file as a sorted sample and land anywhere on it.",
                gen.at("read"),
            );
            return;
        }

        if attrs.contains_key("sample") && sample != "exact" {
            self.error(
                "TDC297",
                format!(
                    "sample=\"{sample}\" is not a sampling mode \u{2014} the only one is \"exact\""
                ),
                "Leave sample= off to draw from the distribution row by row, or write \
                 sample=\"exact\" to sweep it evenly so the run reproduces the sample with no \
                 sampling noise.",
                gen.at("sample"),
            );
        }

        if attrs.contains_key("sample") && read != "quantile" {
            self.error(
                "TDC297",
                "sample= only means something beside read=\"quantile\"".to_string(),
                "It chooses between drawing from the distribution and sweeping it evenly, and a \
                 file read as a plain list of values has no distribution to sweep.",
                gen.at("sample"),
            );
        }

        if read != "quantile" {
            return;
        }

        self.check_decimals_attr(gen, attrs);

        for (name, why, hint) in [
            (
                "weight",
                "weight= puts the shares in a COLUMN beside the values, and read=\"quantile\" \
                 says the values are the distribution themselves \u{2014} how often one appears \
                 in the file IS its share",
                "Keep one of the two readings. A countable value — a city, a status, a number of orders — wants weight= and its exact quota; a measured one wants the quantile read, which also fills in the values \
                 between the observations.",
            ),
            (
                "row",
                "row= links several columns to one LINE of the file, and a quantile answer is \
                 not a line: it is a point between two of them",
                "To keep a record together, read the file as lines with row= and leave read= \
                 off.",
            ),
        ] {
            if attrs.get(name).map(|s| s.trimmed()).unwrap_or("").is_empty() {
                continue;
            }
            self.error(
                "TDC297",
                format!("{name}= cannot be combined with read=\"quantile\": {why}"),
                hint,
                gen.at(name),
            );
        }

        if attrs.get("order").map(|s| s.trimmed()) == Some("sequential") {
            self.error(
                "TDC297",
                "order=\"sequential\" cannot be combined with read=\"quantile\"".to_string(),
                "Walking a list in order and sampling a distribution are different jobs: one \
                 hands out the file's lines one after another, the other says where on the \
                 sorted sample a row lands.",
                gen.at("order"),
            );
        }
    }

    /// TDC328: `repeat=` beside a reading of the file that hands each row exactly ONE value.
    ///
    /// `read="quantile" sample="exact"` deals each row one stratum of the distribution, which is
    /// how the column comes to cover it evenly; `row=` gives each row one line of the file, and
    /// every field on the link reads that same line. A repeating cell asks for several values,
    /// and neither reading has a second one to give. Left to the engines, the in-memory one
    /// repeated the single answer (or stopped on a link with an internal error) while the
    /// streaming ones dropped `repeat=` — three different columns from one config. It points at
    /// `repeat=` because the reading is what the author chose the file for; a drawn quantile and
    /// an unlinked file both repeat fine.
    fn check_one_value_reading_repeat(
        &mut self,
        gen: &Element,
        attrs: &Attrs,
        gen_type: Option<&str>,
    ) {
        if gen_type != Some("file") {
            return;
        }
        let repeat = attrs.get("repeat").map(|s| s.trimmed()).unwrap_or("");
        if repeat.is_empty() {
            return;
        }
        let exact = attrs.get("read").map(|s| s.trimmed()) == Some("quantile")
            && attrs.get("sample").map(|s| s.trimmed()) == Some("exact");
        if exact {
            self.error(
                "TDC328",
                format!("repeat=\"{repeat}\" cannot be combined with read=\"quantile\" sample=\"exact\""),
                "sample=\"exact\" deals each row one stratum of the distribution, so the column \
                 covers it evenly; a row holding several values has no stratum of its own for \
                 each. Drop sample=\"exact\" to draw every value from the distribution, or drop \
                 repeat=.",
                gen.at("repeat"),
            );
        }
        if !attrs
            .get("row")
            .map(|s| s.trimmed())
            .unwrap_or("")
            .is_empty()
        {
            self.error(
                "TDC328",
                format!("repeat=\"{repeat}\" cannot be combined with row="),
                "row= gives each row one line of the file, and every field on the link reads \
                 that same line; a cell holding several values has no single line to share. Drop \
                 repeat= to keep the record together, or drop row= to repeat this column on its \
                 own.",
                gen.at("repeat"),
            );
        }
    }

    /// Register `Name.Field` for every field, wherever in the sequence body it
    /// sits.
    ///
    /// `branches` is a body with `if=` branches, which has one value and no gen fields: a name
    /// on a branch is refused (TDC015) and declares nothing, so `${{T.x}}` is refused too, as a
    /// field `T` does not have. Its named `<data>` constants are fields as in any body.
    fn collect_field_names(
        &mut self,
        element: &Element,
        name: &str,
        branches: bool,
        constants: bool,
    ) {
        for child in &element.children {
            if is_gen(child) {
                if let Some(field) = child
                    .attr_value("name")
                    .filter(|f| !branches && !f.trimmed().is_empty())
                {
                    self.declared_names.insert(format!("{name}.{field}"));
                    self.declared_fields.push(format!("{name}.{field}"));
                }
                // anomaly_flag= sits on the <gen>, not on the <sequence>, and
                // names a real column — referencing it must not read as a typo
                // for a sequence nobody declared.
                if let Some(flag) = child
                    .attr_value("anomaly_flag")
                    .filter(|f| !f.trimmed().is_empty())
                {
                    self.declared_names.insert(flag.to_string());
                }
                continue;
            }
            // A named `<data>` is a field too — a constant one. It is not a
            // `<gen>`, so the arm above never sees it, and without this a
            // reference to a constant reads as a typo. Declared under the name the
            // builder registers its column by, trimmed.
            if child.name == "data" {
                if let Some(field) = constant_field_name(child).filter(|_| constants) {
                    self.declared_names.insert(format!("{name}.{field}"));
                    self.declared_fields.push(format!("{name}.{field}"));
                }
                continue;
            }
            if child.kind == Kind::OpenClose && child.name == "distinct" {
                self.collect_field_names(child, name, branches, constants);
            }
        }
    }

    /// A sequence must actually produce something, and a compound must name its
    /// fields.
    fn check_sequence_body(&mut self, open: &Element, name: Option<&str>, in_group: bool) {
        let mut gens: Vec<&Element> = Vec::new();
        let mut has_compute = false;
        let mut compute_el = None;
        for child in &open.children {
            if is_gen(child) {
                gens.push(child);
            } else if child.kind == Kind::OpenClose {
                if child.name == "compute" {
                    has_compute = true;
                    compute_el = Some(child);
                } else if child.name == "distinct" {
                    for g in &child.children {
                        if is_gen(g) {
                            gens.push(g);
                        }
                    }
                }
            }
        }

        if has_compute && !gens.is_empty() {
            // One <sequence>, two producers. The engine cannot honour both, and the five
            // implementations did not even agree on which one to drop — same config,
            // different data. Refuse instead.
            let pos = compute_el.map_or(open.pos, |c| c.pos);
            self.error(
                "TDC219",
                format!(
                    "<compute> cannot sit beside a <gen> in <sequence name=\"{}\"> \u{2014} \
                     one of the two would be dropped",
                    name.unwrap_or("?")
                ),
                "A sequence either DERIVES its value with <compute> or DRAWS it with <gen>. \
                 Move the <compute> into its own <sequence> and read the drawn one from it \
                 with <field name=\"\u{2026}\"/>.",
                pos,
            );
        }

        if has_compute && gens.is_empty() {
            // The tree's own errors first, as the reference reports them. Beside a <gen> it is
            // not checked at all: TDC219 refuses the pair, and a complaint about the inside of
            // a <compute> that has to move anyway is a second refusal for one mistake. A
            // sequence that only derives is judged by its tree and nothing else, as in the
            // reference: the checks below are about what a body DRAWS.
            self.check_compute_body(open);
            self.uniq_unsupported(
                open,
                name,
                "<compute> processes the values it reads rather than drawing any of its own, \
                 so it cannot promise uniqueness",
            );
            return;
        }

        // A <sequence> holds only <gen> (optionally wrapped in <distinct>). A construct that
        // lives elsewhere is a placement mistake, and saying so beats letting it fall through
        // to a confusing "no <gen>", which names a symptom rather than the cause. One pass in
        // document order, as the reference reports them.
        let mut misplaced = 0;
        for child in &open.children {
            let tag = child.name.as_str();
            if tag == "distinct" || tag == "uniq" {
                // Allowed here, but its own body was never looked at — the gens inside were
                // collected and everything else dropped on the floor.
                self.check_contained(child, tag, "TDC010", &tables::DISTINCT_CHILDREN);
                continue;
            }
            if tables::SEQUENCE_CHILDREN.contains(&tag) || tag == "comment" {
                continue;
            }
            if tables::PLACEMENT_HINTS.iter().any(|(k, _)| *k == tag) {
                self.misplaced_child(tag, "sequence", &tables::SEQUENCE_CHILDREN, child.pos);
            } else {
                // Used to pass in SILENCE: the config validated, exit 0, and the run went
                // ahead as if the tag had done something.
                self.unknown_child(
                    "sequence",
                    tag,
                    "TDC010",
                    &tables::SEQUENCE_CHILDREN,
                    child.pos,
                );
            }
            misplaced += 1;
        }

        if gens.is_empty() && !has_compute && misplaced == 0 {
            self.error(
                "TDC036",
                format!(
                    "<sequence name=\"{}\"> has no <gen> child",
                    name.unwrap_or("?")
                ),
                "A sequence needs at least one <gen type=\"…\"/> describing how values are produced. For a percentage distribution use a standalone <mix name=\"…\"> in <env>.",
                open.pos,
            );
            return;
        }

        // Conditional first, exactly as the reference orders it: gens carrying
        // `if` are branches, and a branch has no need of a name. Its uniq= refusal
        // waits for the branches' own errors — see `uniq_on_branches`.
        if gens.iter().any(|g| g.attr("if").is_some()) {
            // Text beside the branches is reported before anything about the branches.
            self.check_conditional_sequence_data(open);
            self.check_branch_names(&gens);
            self.distinct_names(open, true);
            return;
        }

        // What the body's `<data>`s say about themselves comes before the uniq= checks,
        // as the reference reports it.
        self.check_sequence_data_attrs(open);
        self.check_sequence_data_interpolation(open);
        self.uniq_on_composed(open, name, &gens);
        self.uniq_draw(open, name, &gens);
        self.uniq_drops_gen_attrs(open, name, &gens);
        self.uniq_with_distinct(open, name);
        self.distinct_names(open, false);

        // Three readings, and the body says which: every gen named is a compound
        // (several columns, no value of its own), one unnamed gen alone is a
        // simple sequence, and anything else COMPOSES — the unnamed gens and the
        // literals concatenate into the sequence's own value while the named
        // ones stay fields beside it. None of the three is an error, so the only
        // thing left to check is that two fields do not share a name.
        // A repeated name is refused where that gen stands, in the walk over the gens.
        let mut field_names: BTreeSet<String> = BTreeSet::new();
        for gen in &gens {
            if let Some(field) = gen.attr_value("name").filter(|f| !f.trimmed().is_empty()) {
                field_names.insert(field.to_string());
            }
        }

        // Compound: every gen named, and no literal to compose with. Recorded so
        // a later `parent=` naming this sequence can be refused before the run
        // rather than during it.
        let composes = has_data_literal(open);
        if !gens.is_empty() && field_names.len() == gens.len() && !composes {
            if let Some(n) = name {
                self.name_facts.valueless_names.insert(n.to_string());
            }
        }

        let simple = gens.len() == 1 && field_names.is_empty() && !composes;
        if simple {
            if let Some(n) = name {
                let printed = finite_text_values(gens[0]);
                // A `<distinct>` or `<uniq>` rearranges its members' finished cells, so a child
                // of one compares what the cell prints, not what was drawn.
                let drawn = if in_group {
                    printed.clone()
                } else {
                    listed_text_values(gens[0], &["repeat"])
                };
                if let Some(values) = printed {
                    self.name_facts.finite_values.insert(n.to_string(), values);
                }
                if let Some(values) = drawn {
                    self.name_facts.drawn_values.insert(n.to_string(), values);
                }
            }
        }
    }

    /// `<distinct>` inside a `uniq="true"` sequence.
    ///
    /// They are documented as independent and they are not. `<distinct>` repairs
    /// a row so its fields differ; `uniq` afterwards rearranges the whole columns
    /// and knows nothing about which pairings the repair ruled out. Measured on
    /// twelve rows over exactly twelve legal distinct pairs, the run still
    /// produced `s,s` and `q,q`.
    fn uniq_with_distinct(&mut self, open: &Element, name: Option<&str>) {
        let declared = open.attr("uniq").map(|a| a.value()).unwrap_or("");
        if !declared.trimmed().eq_ignore_ascii_case("true") {
            return;
        }
        if !open.children.iter().any(|c| c.name == "distinct") {
            return;
        }
        self.error(
            "TDC267",
            format!(
                "uniq=\"true\" on <sequence name=\"{}\"> cannot be combined with <distinct>: \
                 the uniq arrangement rearranges the finished columns and does not know which \
                 pairings <distinct> ruled out, so the repair is undone",
                name.unwrap_or("?")
            ),
            "Keep one of the two. <distinct> is about a single record (its fields differ); uniq= \
             is about the whole column (no record repeats). For both at once, give each field \
             its own <sequence>, wrap them in <uniq>\u{2026}</uniq>, and put the <distinct> at \
             env level.",
            open.at("uniq"),
        );
    }

    /// TDC343: a `<distinct>` in a sequence whose `<gen>`s have no names.
    ///
    /// The repair finds the values of a row by the names of their fields. Without names there was
    /// nothing to compare, and `<distinct><gen/><gen/></distinct>` printed `11` and `22` in
    /// silence. Around `<gen if="…">` branches there is nothing to compare either: one branch
    /// writes a row.
    fn distinct_names(&mut self, open: &Element, branches: bool) {
        for group in open.children.iter().filter(|c| c.name == "distinct") {
            let unnamed = group.children.iter().find(|gen| {
                gen.name == "gen" && gen.attr("name").map_or(true, |a| a.value().is_empty())
            });
            let Some(unnamed) = unnamed else {
                continue;
            };
            let (at, message, hint) = if branches {
                (
                    group.pos,
                    "<distinct> around <gen if=\"…\"> branches has nothing to compare: one \
                     branch writes the value of a row",
                    "Take the <distinct> away. To keep two values of a row apart, give each its \
                     own <sequence> and wrap the two in a <distinct> in <env>.",
                )
            } else {
                (
                    unnamed.pos,
                    "a <gen> without a name= inside <distinct> is compared with nothing: \
                     <distinct> finds the values of a row by the names of their fields",
                    "Name every <gen> in the <distinct> and print the fields where they belong: \
                     ${{Seq.first}} ${{Seq.second}}.",
                )
            };
            self.error("TDC343", message.to_string(), hint, at);
        }
    }

    /// `uniq="true"` on a composed value that joins two or more DRAWN parts.
    ///
    /// One drawn part plus constants is fine and honoured: appending a constant
    /// cannot make two different draws collide. Two drawn parts have no fixed
    /// widths, so a unique set of parts is not a unique join — `9` + `15` and
    /// `91` + `5` are the same three characters.
    fn uniq_on_composed(&mut self, open: &Element, name: Option<&str>, gens: &[&Element]) {
        let declared = open.attr("uniq").map(|a| a.value()).unwrap_or("");
        if !declared.trimmed().eq_ignore_ascii_case("true") {
            return;
        }
        let drawn = gens.iter().filter(|g| g.attr("name").is_none()).count();
        if drawn < 2 {
            return;
        }
        self.error(
            "TDC220",
            format!(
                "uniq=\"true\" cannot be honoured on <sequence name=\"{}\">: its value joins \
                 {drawn} drawn parts, and a unique set of parts is not a unique join when the \
                 parts have no fixed width",
                name.unwrap_or("?")
            ),
            "Give each part its own <sequence> and wrap them in <uniq>\u{2026}</uniq>, with a \
             fixed width per part (length= plus first_zero=\"true\" on a number). Then the join \
             can be split back one way only, so a unique combination is a unique result.",
            open.at("uniq"),
        );
    }

    /// Attributes that reach the value AFTER it is drawn, and so cannot survive
    /// a draw without replacement. Each can make two distinct draws print the
    /// same text — a mask hides the digits that told them apart, `case` folds
    /// `ab` and `AB` together, `missing` writes the same blank on many rows,
    /// `repeat` turns the cell into a list.
    const DROPPED_BY_UNIQ: [&'static str; 10] = [
        "mask",
        "case",
        "missing",
        "missing_as",
        "missing_when",
        "repeat",
        "separator",
        "distinct",
        "anomaly",
        "anomaly_flag",
    ];

    /// `uniq="true"` on a simple sequence whose `<gen>` also asks for formatting.
    ///
    /// The uniq path produces the column directly and never reaches the pipeline
    /// that applies these attributes, so they used to vanish in silence.
    /// Applying them instead would break the promise the other way round. So the
    /// combination is refused, and the attribute is named.
    ///
    /// `increment` and `decrement` are exempt: unique by construction, they keep
    /// their ordinary build and their formatting runs as it does anywhere else.
    fn uniq_drops_gen_attrs(&mut self, open: &Element, name: Option<&str>, gens: &[&Element]) {
        let declared = open.attr("uniq").map(|a| a.value()).unwrap_or("");
        if !declared.trimmed().eq_ignore_ascii_case("true") {
            return;
        }
        // Every <gen> the uniq construction replaces: the ONE unnamed gen of a
        // simple sequence, or ALL the fields of a compound one. Looking only at
        // the simple shape missed the case that mattered — a compound carrying
        // missing="0.4" produced ZERO blanks over twelve rows.
        // A literal beside the one gen makes the body composed, and then that gen is a part:
        // the draw without replacement takes the part and the formatting runs on it as usual.
        let simple = gens.len() == 1 && !has_data_literal(open) && gens[0].attr("name").is_none();
        let members: Vec<&&Element> = if simple {
            gens.iter().collect()
        } else {
            gens.iter().filter(|g| g.attr("name").is_some()).collect()
        };
        if members.is_empty() {
            return;
        }
        let mut asked: Vec<&str> = Vec::new();
        for gen in &members {
            let kind = gen.attr("type").map(|a| a.value()).unwrap_or("");
            if kind == "increment" || kind == "decrement" {
                continue;
            }
            for a in Self::DROPPED_BY_UNIQ {
                if gen.attr(a).is_some() && !asked.contains(&a) {
                    asked.push(a);
                }
            }
        }
        if asked.is_empty() {
            return;
        }
        let listed = asked
            .iter()
            .map(|a| format!("{a}="))
            .collect::<Vec<_>>()
            .join(", ");
        self.error(
            "TDC267",
            format!(
                "uniq=\"true\" on <sequence name=\"{}\"> cannot be combined with {listed} on \
                 its <gen>: a draw without replacement produces the values directly, so nothing \
                 that rewrites them afterwards runs",
                name.unwrap_or("?")
            ),
            "Two ways out. Drop the attribute if the uniqueness is what you wanted \u{2014} or \
             drop uniq= and keep the formatting, since a masked, blanked or repeated column \
             cannot be unique as text anyway: a mask maps different values onto the same \
             characters.",
            open.at("uniq"),
        );
    }

    /// `uniq="true"` where the value is not DRAWN, so there is no pool to take from.
    ///
    /// Uniqueness is a property of a draw — without replacement on a simple
    /// sequence, a rearrangement of the columns on a compound one. A computed
    /// result and a conditional pick are neither, so the attribute could only be
    /// ignored, and it used to be in silence: the config claimed the column was
    /// unique and the data disagreed without a word.
    fn uniq_unsupported(&mut self, open: &Element, name: Option<&str>, why: &str) {
        self.uniq_unsupported_with(
            open,
            name,
            why,
            "Put uniq= on the sequences this one reads, or wrap them in <uniq>…</uniq> so their \
             combination is unique across records. When the parts have fixed widths, a unique \
             combination means a unique result.",
        );
    }

    fn uniq_unsupported_with(&mut self, open: &Element, name: Option<&str>, why: &str, hint: &str) {
        let declared = open.attr("uniq").map(|a| a.value()).unwrap_or("");
        if !declared.trimmed().eq_ignore_ascii_case("true") {
            return;
        }
        self.error(
            "TDC218",
            format!(
                "uniq=\"true\" is not allowed on <sequence name=\"{}\">: {why}",
                name.unwrap_or("?")
            ),
            hint,
            open.at("uniq"),
        );
    }

    /// `uniq="true"` where the value IS drawn, from something with no list to
    /// draw from.
    ///
    /// `check` called these valid and the run refused them, so a tool that
    /// validates and then runs learnt only at the second step. The commonest is
    /// the first thing anybody asks of test data: a unique email over
    /// `common.internet.email`, a pack that composes each address. The reason
    /// is asked of the same function the run asks. Judged only where the run
    /// takes that path — exactly one drawn (unnamed) part; a compound's fields
    /// are rearranged instead.
    fn uniq_draw(&mut self, open: &Element, name: Option<&str>, gens: &[&Element]) {
        let declared = open.attr("uniq").map(|a| a.value()).unwrap_or("");
        if !declared.trimmed().eq_ignore_ascii_case("true") {
            return;
        }
        // On an http column alone uniq is a CHECK of the answers (engine::http_uniq). Beside a
        // literal it would be a draw again, and in a compound it rearranges the fields between
        // rows \u{2014} and a service's answer can be neither drawn nor moved.
        if gens.iter().any(|g| g.attr_value("type") == Some("http")) {
            // Only a `<data>` that adds something counts: a constant field, or text. An empty
            // `<data/>` adds nothing, as everywhere else.
            let literal = open.children.iter().any(|c| {
                c.kind == Kind::Data && (constant_field_name(c).is_some() || !c.text.is_empty())
            });
            if gens.len() != 1 || literal {
                self.uniq_unsupported_with(
                    open,
                    name,
                    "it holds a service's answer (type=\"http\"), which can be neither drawn \
                     again nor moved to another row",
                    "Write uniq=\"true\" on an http sequence of its own \u{2014} the run then \
                     checks every answer and stops at the first repeat \u{2014} and build the \
                     composed value from it.",
                );
            }
            return;
        }
        let drawn: Vec<&&Element> = gens.iter().filter(|g| g.attr("name").is_none()).collect();
        let [gen] = drawn.as_slice() else {
            return;
        };
        let attrs = gen.attr_map();
        // Inside a pool a reference takes a member for each MEMBER of this pool, and uniq= makes
        // those different from one another: an order whose lines never repeat a product. The
        // draw is without replacement over the referenced pool's members, so there is something
        // to draw. A filter would narrow that per member, and is not combined with it.
        if attrs.get("type").map(String::as_str) == Some("pool") && self.current_pool.is_some() {
            if !attrs.get("filter").map_or("", |f| f.trimmed()).is_empty() {
                self.uniq_unsupported(
                    open,
                    name,
                    "it draws without replacement from the whole pool, and filter= would narrow \
                     each draw to different members",
                );
            }
            return;
        }
        // A step written as nothing is no number, which TDC090 says; here it moves nothing.
        let step = attrs.get("step").map_or("1", |step| step.trimmed());
        let still = step.is_empty() || step.parse::<f64>().is_ok_and(|step| step == 0.0);
        if is_counter_type(attrs.get("type").map(String::as_str)) && still {
            self.uniq_unsupported_with(
                open,
                name,
                "a counter with step=\"0\" gives every row the same number",
                "Give the counter a step other than zero, or drop uniq=.",
            );
            return;
        }
        let spec = crate::model::config::Gen::new(
            attrs.get("type").cloned().unwrap_or_default(),
            attrs.clone(),
        );
        let mut reason = crate::engine::uniq_simple::unsupported(&spec);
        let address = attrs.get("value").map_or("", String::as_str);
        if reason.is_none() && spec.gen_type == "template" && address.contains("${{") {
            self.uniq_unsupported_with(
                open,
                name,
                "the pack it draws from is named by another column, so the rows draw from \
                 different lists and there is no one list to draw without replacement",
                "Wrap the sequences whose combination must not repeat in <uniq>…</uniq>: the \
                 group keeps each value on a row that names its pack.",
            );
            return;
        }
        if reason.is_none() && spec.gen_type == "template" {
            let path = attrs.get("value").map(|v| v.trimmed()).unwrap_or("");
            let locale = attrs
                .get("local")
                .map_or_else(|| self.locale.clone(), |l| l.to_string());
            let generator = crate::engine::uniq_simple::is_generator_template(path)
                || self.packs.as_ref().is_some_and(|packs| {
                    packs
                        .find(&packs.resolve(path, &locale))
                        .is_some_and(|entry| entry.is_generator())
                });
            if generator {
                reason = Some(format!(
                    "template \"{path}\" is a generator \u{2014} it composes each value when \
                     asked instead of listing them, so there are no values to draw without \
                     replacement"
                ));
            }
        }
        if let Some(why) = reason {
            self.uniq_unsupported_with(open, name, &why, COUNTER_HINT);
        }
    }

    /// TDC015: a `<data>` inside a `<sequence>` reads `name` and nothing else.
    ///
    /// Not in a conditional sequence, as the reference scopes it: there a literal `<data>` is
    /// refused whole by TDC327, and its `type=` reported on top would send the reader to fix
    /// an attribute on an element that has to go. A named one there is a constant field and
    /// gets this check from `check_conditional_sequence_data`.
    fn check_sequence_data_attrs(&mut self, open: &Element) {
        if sequence_gens(open).iter().any(|g| g.attr("if").is_some()) {
            return;
        }
        for child in &open.children {
            if child.kind == Kind::Data {
                self.check_data_attrs(child);
            }
        }
    }

    /// TDC218: `uniq="true"` on a sequence with `<gen if="…">` branches.
    ///
    /// Reported after the branches themselves are checked, as the reference does: a branch's own
    /// error — an unknown type, a condition naming nothing — comes first, then the refusal.
    fn uniq_on_branches(&mut self, open: &Element, name: Option<&str>) {
        self.uniq_unsupported(
            open,
            name,
            "its value is picked per row from <gen if=\"…\"> branches rather than drawn as one \
             pool, so it cannot promise uniqueness",
        );
    }

    /// TDC015 for one `<data>` inside a `<sequence>`: every attribute but `name` and `comment`.
    ///
    /// It is a literal, or — with a name — a constant field. An output type
    /// belongs on the `<data>` in the `<line>`, where the column is actually
    /// emitted; dropping one here is the silent loss this whole reading was
    /// introduced to end.
    fn check_data_attrs(&mut self, data: &Element) {
        for attr in &data.attrs {
            if attr.name == "name" || attr.name == "comment" {
                continue;
            }
            self.error(
                "TDC015",
                format!(
                    "<data> inside <sequence> does not read \"{}\" — it is ignored",
                    attr.name
                ),
                "Inside a <sequence> a <data> is a literal or, with name=\"…\", a constant \
                 field. Output types belong on the <data> in the <line>.",
                attr.at(),
            );
        }
    }

    /// A `<data>` inside a `<case>` is a piece of the branch's text and reads no attribute.
    ///
    /// `if=` there printed the text on every row, whatever the condition said, and `name=` and
    /// `type=` made no column.
    fn check_case_data_attrs(&mut self, data: &Element) {
        for attr in &data.attrs {
            if !matches!(attr.name.as_str(), "if" | "name" | "type") {
                continue;
            }
            self.error(
                "TDC015",
                format!(
                    "<data> inside <case> does not read \"{}\" — it is ignored",
                    attr.name
                ),
                "Inside a <case> a <data> is a piece of the branch's text, printed on every row \
                 the branch is taken. For a piece that depends on the row, give it a <sequence> of \
                 its own and name it here: <data>${{Name}}</data>.",
                attr.at(),
            );
        }
    }

    /// TDC327: a `<data>` literal beside `<gen if="…">` branches.
    ///
    /// A sequence with `if=` branches picks ONE branch per row, and its value is what that
    /// branch draws. Text written beside the branches belongs to none of them: the engine
    /// dropped it and `check` said nothing, so `<data>X-</data>` in front of the branches
    /// simply never appeared. No config writes it, so it is refused rather than given a
    /// meaning nobody asked for.
    ///
    /// A NAMED `<data>` is not text beside the branches: it is a constant field of the
    /// sequence, as in any other body, and is checked as one.
    fn check_conditional_sequence_data(&mut self, open: &Element) {
        for child in &open.children {
            if child.kind != Kind::Data {
                continue;
            }
            // A named `<data>` is a constant field, of this body as of any other: it is read
            // as `${{Name.field}}` and never was part of the value. It answers to the rules
            // every constant field does.
            if constant_field_name(child).is_some() {
                self.check_data_attrs(child);
                self.check_data_interpolation(child);
                continue;
            }
            self.error(
                "TDC327",
                "<data> cannot stand beside <gen if=\"…\"> branches — it belongs to none of them"
                    .to_string(),
                "A sequence with if= branches picks one branch per row, and its value is what \
                 that branch draws, so text beside the branches would never appear. Put the \
                 text in the <line> that prints the value (<data>X-${{Name}}</data>), build the \
                 value in a <compute> sequence, or give each branch its own text with a <mix> \
                 or a <switch>. A <data name=\"…\"> may stand here: it is a constant field, \
                 read as ${{Name.field}}.",
                child.pos,
            );
        }
    }

    /// TDC326: `${{…}}` in a `<data>` inside a `<sequence>`.
    ///
    /// The same tag reads two ways. In a `<line>` its text is output, and `${{Name}}` is
    /// filled in with the row's value. In a `<sequence>` it is part of the value — the space
    /// between a first name and a last name, or a constant field — and every character of it
    /// is text, the braces included. Someone who moves `<data>${{FirstName}}.</data>` from a
    /// line into a sequence to build an email gets `${{FirstName}}.42@mail.com` in the data,
    /// and `check` used to call that valid. A warning, not an error: the run does what the
    /// config says; it is the config that does not say what was meant.
    ///
    /// Scoped as the reference scopes it: only a sequence that DRAWS — at least one `<gen>`
    /// (a `<distinct>` one counts) and no `<gen if=…>` branch. A compute-only or a
    /// conditional sequence never reaches this check there, so it must not here either.
    fn check_sequence_data_interpolation(&mut self, open: &Element) {
        let gens = sequence_gens(open);
        if gens.is_empty() || gens.iter().any(|g| g.attr("if").is_some()) {
            return;
        }
        for child in &open.children {
            if child.kind == Kind::Data {
                self.check_data_interpolation(child);
            }
        }
    }

    /// TDC015: a `name=` on a `<gen>` in a sequence with `<gen if="…">` branches.
    ///
    /// Such a sequence has one value — what the branch that fired drew — and no field per
    /// branch, so the name did nothing while `check` called the config valid. Reported as
    /// the attribute it is, one the generator does not read here.
    fn check_branch_names(&mut self, gens: &[&Element]) {
        for gen in gens {
            let Some(attr) = gen.attr("name") else {
                continue;
            };
            self.error(
                "TDC015",
                "a <gen> beside if= branches takes no name — the sequence has one value, not \
                 fields"
                    .to_string(),
                "A sequence with if= branches picks one branch per row, and its value is what \
                 that branch draws: read it as ${{Name}}. Remove name=. For several columns per \
                 row, use one conditional sequence per column, or a <data name=\"…\"> beside the \
                 branches for a constant one.",
                attr.at(),
            );
        }
    }

    /// TDC326 for one `<data>` inside a `<sequence>`: its text holds `${{`.
    fn check_data_interpolation(&mut self, data: &Element) {
        if !data.text.contains("${{") {
            return;
        }
        self.warn(
            "TDC326",
            "${{…}} in a <data> inside a <sequence> is not filled in — it is printed as written"
                .to_string(),
            "Inside a <sequence>, <data> is fixed text that becomes part of the value, and all \
             of it is text: the braces too. ${{Name}} is filled in in the <data> of a <line> or \
             of a <case>, not here. To build a value from another column, use a <compute> \
             sequence, or write the parts side by side in the <line>: \
             <data>${{FirstName}}.${{N}}@mail.com</data>.",
            data.pos,
        );
    }

    /// A stray tag at document level.
    ///
    /// Two different mistakes, two different fixes — the same split every other container
    /// makes. A construct this language KNOWS is in the wrong place and needs moving (TDC013,
    /// with where it belongs); a tag nobody has heard of is a typo (TDC010). This walk used to
    /// call both unknown, so a `<sequence>` written at document level was reported as a tag
    /// that does not exist.
    fn misplaced_at_tdc(&mut self, name: &str, pos: Pos) {
        if tables::PLACEMENT_HINTS.iter().any(|(k, _)| *k == name) {
            self.misplaced_child(name, "tdc", &tables::TDC_CHILDREN, pos);
        } else {
            self.unknown_child_among(
                "tdc",
                name,
                "TDC010",
                &tables::TDC_CHILDREN,
                &tables::TDC_CHILDREN,
                pos,
            );
        }
    }

    fn check_child(&mut self, child: &Element, parent_name: &str, allowed: &[&str]) {
        {
            if allowed.contains(&child.name.as_str()) {
                return;
            }
            // Two different mistakes, and two different fixes. A construct this
            // language knows is in the wrong place and needs moving; a tag nobody
            // has heard of is a typo and needs correcting. One code for both
            // would tell the author neither.
            match tables::PLACEMENT_HINTS
                .iter()
                .find(|(k, _)| *k == child.name)
            {
                // TWO halves, and the second is the one a reader acts on: where this tag
                // SHOULD go, then what this parent WILL take. Carrying only the first left
                // someone told a <gen> belongs in a <sequence> and not what an <env> holds.
                Some(_) => self.misplaced_child(&child.name, parent_name, allowed, child.pos),
                None => self.unknown_child_among(
                    parent_name,
                    &child.name,
                    "TDC010",
                    allowed,
                    allowed,
                    child.pos,
                ),
            }
        }
    }

    /// Every attribute in the document that its tag does not take, in document order.
    ///
    /// A single pass rather than a call at each site the walk visits: a tag reached by a path
    /// nobody thought to hook would keep its silence. `<group>` is two tags — lines repeated
    /// together, and digits grouped inside a `<compute>`, whose attributes the compute check
    /// reads — so only the first is judged here.
    fn check_all_unknown_attrs(&mut self, elements: &[Element], inside_compute: bool) {
        for element in elements {
            match element.kind {
                Kind::Map => {
                    self.check_closed_tag_attrs("map", element);
                    continue;
                }
                Kind::Data => {
                    self.check_closed_tag_attrs("data", element);
                    continue;
                }
                Kind::OpenClose | Kind::SelfClosing => {}
            }
            let tag = element.name.as_str();
            let compute = inside_compute || tag == "compute";
            if tag == "gen" {
                let attrs = element.attr_map();
                let gen_type = attrs
                    .get("type")
                    .map(String::as_str)
                    .map(whitespace::trim)
                    .filter(|t| !t.is_empty());
                self.check_gen_attributes(element, &attrs, gen_type);
            } else if !(compute && tag == "group") {
                self.check_closed_tag_attrs(tag, element);
            }
            if element.kind == Kind::OpenClose {
                self.check_all_unknown_attrs(&element.children, compute);
            }
        }
    }

    fn check_closed_tag_attrs(&mut self, tag: &str, element: &Element) {
        let Some(known) = tables::lookup(&tables::CLOSED_TAG_ATTRIBUTES, tag) else {
            return;
        };
        // Document order, as written: the attribute map is sorted by name.
        let written: Vec<String> = element.attrs.iter().map(|a| a.name.clone()).collect();
        for key in written {
            if !known.contains(&key.as_str()) {
                // An attribute with a check of its OWN is not also an unknown one. `repeat=` on
                // a <mix> has TDC196, which says the useful thing -- a mix picks one BRANCH, so
                // there is no list for repeat= to make -- and this pass reported TDC015 ahead
                // of it. Both were emitted; only the first is read, and the first says "typo",
                // sending someone to look for the correct spelling of an attribute a <mix> is
                // never going to have.
                if HAS_ITS_OWN_REFUSAL.contains(&format!("{tag}:{key}").as_str()) {
                    continue;
                }
                // An attribute written on the wrong TAG has a sentence of its own too, not only one written on a <gen>: `percent=` on a <switch> is not a misspelling, and "Attributes of <switch>: comment, name, on" leaves the reader to work out that shares belong to a <mix>.
                let names = sorted(known);
                let refs: Vec<&str> = names.iter().map(String::as_str).collect();
                let generic = format!("Attributes of <{tag}>: {}.", candidates(&refs));
                // No near name beside a sentence of its own: it would be a second answer.
                let near = match misplaced(tag, &key) {
                    Some(_) => String::new(),
                    None => {
                        let known: Vec<String> = known.iter().map(|k| (*k).to_string()).collect();
                        crate::errors::closest_match(&key, &known)
                    }
                };
                self.error_near(
                    "TDC015",
                    format!("<{tag}> has no \"{key}\" attribute"),
                    misplaced(tag, &key).unwrap_or(&generic),
                    element.at(&key),
                    &near,
                );
            }
        }
    }

    // ── gen ──────────────────────────────────────────────────────────────────

    /// Into a sequence body, so a `<gen>` inside a `<distinct>` is checked too.
    ///
    /// `shape` is what the enclosing `<sequence>` is — see `sequence_shape`. It decides the gen's
    /// PLACE, which is what the placement rules (TDC295, TDC268) read; a `<gen>` inside a `<case>`
    /// or a `<default>` is checked by `check_case_body`, in the place `case`.
    fn check_gens_in(&mut self, element: &Element, shape: Option<&'static str>) {
        if is_gen(element) {
            // Two fields under one name: refused where the second stands, and the second is
            // not checked as a field it cannot be.
            if let Some(field) = element
                .attr_value("name")
                .filter(|f| !f.trimmed().is_empty())
            {
                if let Some((sequence, seen)) = self.sequence_fields.as_mut() {
                    if !seen.insert(field.to_string()) {
                        let sequence = sequence.clone();
                        self.error(
                            "TDC111",
                            format!(
                                "duplicate field name \"{field}\" inside compound <sequence \
                                 name=\"{sequence}\">"
                            ),
                            "Each <gen name=\"…\"> within a compound sequence must have a \
                             unique name.",
                            element.at("name"),
                        );
                        return;
                    }
                }
            }
            self.check_gen(element, gen_place(shape, element));
            return;
        }
        // A branch of a <mix> or a <switch> checks its generators where it stands
        // (`check_case_body`); anywhere else it is misplaced, and its body is not read.
        if element.kind == Kind::OpenClose && element.name != "case" && element.name != "default" {
            for inner in &element.children {
                self.check_gens_in(inner, shape);
            }
        }
    }

    fn check_gen(&mut self, gen: &Element, place: &'static str) {
        // The paired form has a body, and everything but `<data>` in it was ignored.
        if gen.kind == Kind::OpenClose {
            self.check_contained(gen, "gen", "TDC010", &tables::GEN_CHILDREN);
        }
        if !gen.attr_value("row").unwrap_or("").trimmed().is_empty() {
            self.row_link_gens.push(row_links::Member {
                table: self.current_pool.clone(),
                gen: gen.clone(),
            });
        }
        let attrs = gen.attr_map();
        // As it is written: the run knows `text`, not ` text `.
        let gen_type = attrs
            .get("type")
            .map(String::as_str)
            .filter(|t| !t.trimmed().is_empty());

        // In the reference's order: what applies to every type first, then the type itself,
        // then what the type reads, and the gen's conditions last — a gen's own mistakes are
        // reported before the condition that decides when it is drawn.
        self.check_repeat(gen, &attrs, gen_type);
        self.check_weight(gen, &attrs, gen_type);
        self.check_mask(gen, &attrs);
        self.check_imperfections(gen, &attrs, gen_type);
        self.check_pool_ref_place(gen, &attrs, place);

        match gen_type {
            None => self.error(
                "TDC040",
                "<gen> is missing a required \"type\" attribute".to_string(),
                "Allowed types: text, file, template, number, regex, advanced_regex, … (11 more).",
                gen.pos,
            ),
            Some(t) if !tables::GEN_TYPES.contains(&t) => {
                let types: Vec<String> = tables::GEN_TYPE_ORDER
                    .iter()
                    .map(|t| (*t).to_string())
                    .collect();
                self.error_near(
                    "TDC041",
                    format!("unknown gen type \"{t}\""),
                    &format!("Allowed types: {}.", candidates(&tables::GEN_TYPE_ORDER)),
                    gen.at("type"),
                    &crate::errors::closest_match(t, &types),
                );
                // Nothing else about a generator nobody has heard of can be judged: what it
                // reads, and when it is drawn, are both questions about a type.
                return;
            }
            Some(_) => {}
        }

        self.check_case_and_order(gen, &attrs);
        self.check_anomaly_flag(gen, place);
        // `if=` on a `<gen>` inside a `<case>` — accepted by the grammar, read by nothing. A case
        // body is several parts JOINED into one value, so a condition on one part has no answer
        // to give: if it were false, the part would have to become something, and there is no
        // honest candidate. Nor can the branch carry it: a `<mix>` picks its case by share and a
        // `<switch>` by key (TDC128). It used to be accepted and ignored, so the value appeared
        // on EVERY row.
        if place == "case" && gen.attr_value("if").is_some() {
            self.error(
                "TDC269",
                "if= is not read on a <gen> inside a <case>: a case body is several parts \
                 joined, so a condition on one part has no value to fall back to"
                    .to_string(),
                "Move the <gen> into a <sequence> of its own, above this one, where a false \
                 condition falls through to the next <gen>, and name it in the case: \
                 <data>${{Name}}</data>.",
                gen.at("if"),
            );
        }
        self.check_sequential_repeat(gen, &attrs);

        // Before the per-type checks, and INSTEAD of them when it fires: a value
        // holding ${{…}} is not the value its generator will try to parse, so
        // letting the generator also complain would put a wrong explanation
        // beside the right one.
        if self.check_attr_interpolation(gen, &attrs, gen_type) {
            return;
        }

        // Where a derived column stands comes before what it says, as the reference reports it:
        // a running total that cannot be a field is moved before its of= is worth fixing.
        self.check_derived_place(gen, &attrs, gen_type, place);
        self.template_unresolved = false;
        // What a list read in order cannot honour comes first, as the reference asks it — and a
        // file read the wrong way is a mistake about the READING, so it is said before the
        // source path is resolved: "no such file" first would send the reader the wrong way.
        self.check_sequential_drops_percent(gen, &attrs, gen_type);
        self.check_quantile_read(gen, &attrs, gen_type);
        self.check_one_value_reading_repeat(gen, &attrs, gen_type);
        self.check_required_value(gen, &attrs, gen_type);
        self.check_number(gen, &attrs, gen_type);
        self.check_regexes(gen, &attrs, gen_type);
        self.check_symbol(gen, &attrs, gen_type);
        self.check_date(gen, &attrs, gen_type);
        self.check_timeseries(gen, &attrs, gen_type);
        // An address that was not looked up says nothing about what it takes.
        if gen_type == Some("template") && !self.template_unresolved {
            self.check_template_params(gen, &attrs);
        }
        self.check_source(gen, &attrs, gen_type);
        self.check_http(gen, &attrs, gen_type);
        self.check_running(gen, &attrs, gen_type);
        self.check_stat(gen, &attrs, gen_type);
        self.check_formula(gen, &attrs, gen_type, place);
        self.check_prev_in_pool(gen, &attrs, gen_type, place);
        self.check_counter(gen, &attrs, gen_type);
        self.check_date_templates(gen, &attrs, gen_type);

        // A conditional gen carries `if` as its branch condition, and a plain one
        // may have one too. An expression here is an expression like any other:
        // left unchecked, a branch that can never be taken looks exactly like a
        // branch nobody happened to hit.
        if let Some(condition) = gen.attr_value("if").map(str::to_string) {
            self.check_if_expression(&condition, gen.at("if"));
            self.defer_build_condition(condition, gen.at("if"), None, "if");
        }
        // `missing_when=` is a condition like any other, so it takes the same road: syntax
        // now, names in the deferred pass, with `_value` — the value being hidden — as a
        // name of its own for this one expression.
        if let Some(when) = attrs
            .get("missing_when")
            .map(|w| w.trimmed().to_string())
            .filter(|w| !w.is_empty())
        {
            let at = gen.at("missing_when");
            self.check_if_expression(&when, at);
            self.defer_build_condition(
                when,
                at,
                Some(crate::generators::imperfections::MISSING_VALUE_NAME),
                "missing_when",
            );
        }
    }

    /// TDC271: `order="sequential"` gives row r element `r mod N` — a rule about POSITION,
    /// which leaves no room for a rule about SHARE. The engine ignores the percent outright, and
    /// nothing told the user: percent="98,1,1" over a hundred rows came out 34/33/33 from a
    /// config `check` had called valid.
    fn check_sequential_drops_percent(
        &mut self,
        gen: &Element,
        attrs: &Attrs,
        gen_type: Option<&str>,
    ) {
        if !matches!(gen_type, Some("text") | Some("file"))
            || attrs.get("order").map(|o| o.trimmed()) != Some("sequential")
        {
            return;
        }
        if let Some(percent) = attrs.get("percent") {
            self.error(
                "TDC271",
                format!(
                    "percent=\"{percent}\" is not read beside order=\"sequential\": walking the \
                     list in order fixes which value each row gets, so there is no share left to \
                     apportion"
                ),
                "Drop order=\"sequential\" to have the shares apportioned exactly, or drop \
                 percent= and take the values in the order they are written \u{2014} each one as \
                 often as the others.",
                gen.at("percent"),
            );
        }
    }

    /// TDC268: a `<gen type="pool">` anywhere but as the whole of its own `<sequence>`.
    fn check_pool_ref_place(&mut self, gen: &Element, attrs: &Attrs, place: &str) {
        if attrs.get("type").map(String::as_str) != Some("pool") {
            return;
        }
        // A pool reference publishes a whole MEMBER, and a `<gen>` carrying `if` becomes a
        // conditional branch the pool resolver does not recognise — so no `Ref.field` column
        // was registered and `${{Ref.name}}` reached the output as its own literal text, on
        // every row including the ones the condition selected.
        if gen.attr_value("if").is_some() {
            self.error(
                "TDC268",
                "if= is not supported on <gen type=\"pool\">: the reference publishes a \
                 whole MEMBER, and a conditional one would register no fields at all"
                    .to_string(),
                "To leave some rows without a member, use parent=\"\u{2026}\" \u{2014} it \
                 masks the reference the same way it masks any other sequence, and the \
                 fields come out empty on the rows it excludes.",
                gen.at("if"),
            );
        } else if place != "sequence" {
            // Every other place a `<gen>` can stand has the same hole: the fallback after the
            // if= branches and a part of a composed sequence printed the marker too, and inside
            // a `<case>` or as a field the run stopped after a clean `check`.
            self.error(
                "TDC268",
                format!(
                    "<gen type=\"pool\"> publishes a whole MEMBER as Ref.field columns, so it \
                     cannot {}",
                    place_where(place)
                ),
                "Draw the member in a <sequence> of its own \u{2014} <sequence name=\"Doc\"><gen \
                 type=\"pool\" value=\"Doctors\"/></sequence> \u{2014} and read its fields where \
                 they are needed: ${{Doc.name}}.",
                gen.at("type"),
            );
        }
    }

    /// Everything a running total cannot do without.
    ///
    /// Two things have to hold before the engine sees it, and neither is
    /// discoverable from the row it stands on: it has to say WHAT to accumulate
    /// and HOW, and the column it reads has to be declared ABOVE it — the same
    /// rule `parent=` follows, and for the same reason.
    fn check_running(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("running") {
            return;
        }
        if attrs
            .get("of")
            .map(|s| s.trimmed())
            .unwrap_or("")
            .is_empty()
        {
            self.error(
                "TDC239",
                "<gen type=\"running\"> does not say what to accumulate".to_string(),
                "Name the column it adds up: of=\"Delta\". A running total reads another \
                 sequence — it draws nothing of its own.",
                gen.pos,
            );
        }
        if attrs
            .get("accumulate")
            .map(|s| s.trimmed())
            .unwrap_or("")
            .is_empty()
        {
            self.error(
                "TDC239",
                "<gen type=\"running\"> does not say how to accumulate".to_string(),
                &format!(
                    "Add accumulate=\"…\" — one of: {}.",
                    accumulate::OPS.join(", ")
                ),
                gen.pos,
            );
        }
        if let Some(base) = attrs.get("base") {
            if !base.trimmed().is_empty() && !accumulate::is_number_text(base) {
                self.error(
                    "TDC090",
                    format!("invalid base \"{base}\" — expected a number"),
                    "",
                    gen.at("base"),
                );
            }
        }
        // `of=` and `reset=` both read a column, so both take the rule. Reported
        // separately: naming the wrong one would send the reader to the wrong
        // attribute.
        for name in ["of", "reset"] {
            let value = attrs.get(name).map(|s| s.trimmed()).unwrap_or("");
            if value.is_empty() || self.names_above().any(|n| n == value) {
                continue;
            }
            let declared = self.declared_above_listing();
            let hint = if declared.is_empty() {
                "A running total is built from a column that already exists, so the column it \
                 reads has to come first."
                    .to_string()
            } else {
                Self::declared_above_note(&declared)
            };
            self.error_near(
                "TDC240",
                format!("{name}=\"{value}\" is not a sequence declared above this one"),
                &hint,
                gen.at(name),
                &crate::errors::closest_match(value, &declared),
            );
        }
    }

    /// Everything a statistic cannot do without.
    ///
    /// The same two things a running total needs, for the same two reasons: it
    /// has to say WHAT to summarise and WHICH statistic, and the column it reads
    /// has to be declared ABOVE it. The declaration-order complaint is TDC240,
    /// shared with `running` on purpose — the same rule with the same fix.
    fn check_stat(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("stat") {
            return;
        }
        let of = attrs.get("of").map(|s| s.trimmed()).unwrap_or("");
        if of.is_empty() {
            self.error(
                "TDC262",
                "<gen type=\"stat\"> does not say what to summarise".to_string(),
                "Name the column it reads: of=\"Price\". A statistic reads another sequence — \
                 it draws nothing of its own.",
                gen.pos,
            );
        }
        let raw_op = attrs
            .get("op")
            .map(|s| s.trimmed())
            .unwrap_or("")
            .to_string();
        if raw_op.is_empty() {
            self.error(
                "TDC262",
                "<gen type=\"stat\"> does not say which statistic".to_string(),
                &format!("Add op=\"…\" — one of: {}.", stat::OPS.join(", ")),
                gen.pos,
            );
        } else if let Err(message) = stat::parse_op(attrs) {
            let raw = attrs.get("op").map(|s| s.trimmed()).unwrap_or("");
            let ops: Vec<String> = stat::OPS.iter().map(|o| (*o).to_string()).collect();
            self.error_near(
                "TDC262",
                message,
                &format!("One of: {}.", stat::OPS.join(", ")),
                gen.at("op"),
                &crate::errors::closest_match(raw, &ops),
            );
        }
        if let Err(message) = stat::parse_decimals(attrs) {
            self.error(
                "TDC262",
                message,
                "decimals= rounds the answer. A mean, a median and a standard deviation are \
                 ratios and print in full without it; sum, min and max keep the exact scale of \
                 the column.",
                gen.at("decimals"),
            );
        }
        if !of.is_empty() && !self.names_above().any(|n| n == of) {
            let declared = self.declared_above_listing();
            let hint = if declared.is_empty() {
                "A statistic is built from a column that already exists, so the column it reads \
                 has to come first."
                    .to_string()
            } else {
                Self::declared_above_note(&declared)
            };
            self.error_near(
                "TDC240",
                format!("of=\"{of}\" is not a sequence declared above this one"),
                &hint,
                gen.at("of"),
                &crate::errors::closest_match(of, &declared),
            );
        }
    }

    /// Everything a date offset needs said, and nothing that contradicts it.
    ///
    /// `of=` is what turns a date generator from a DRAW into an OFFSET, and the
    /// two are configured by different attributes entirely. That makes the
    /// mistakes here silent ones by nature: a `from=` written beside an `of=`
    /// looks like it bounds the result and does nothing at all, because the
    /// result is wherever the source plus the offset lands.
    ///
    /// The declaration-order complaint is TDC240, shared with `running` and
    /// `stat` — the same rule with the same fix.
    fn check_date_offset(&mut self, gen: &Element, attrs: &Attrs) {
        let of = attrs
            .get("of")
            .map(|s| s.trimmed())
            .unwrap_or("")
            .to_string();
        let plus = attrs
            .get("plus")
            .map(|s| s.trimmed())
            .unwrap_or("")
            .to_string();
        if plus.is_empty() {
            self.error(
                "TDC264",
                format!("<gen type=\"date\" of=\"{of}\"> does not say how far from it"),
                &format!(
                    "Add plus=\"…\" — {}. A range is drawn per row, so plus=\"3..10d\" is the \
                     length of the stay; a single value is the same distance on every row.",
                    calendar::OFFSET_SYNTAX
                ),
                gen.pos,
            );
        } else {
            let by_column = calendar::parse_offset(Some(&plus))
                .is_err()
                .then(|| calendar::parse_column_offset(Some(&plus)))
                .flatten();
            match calendar::parse_offset(Some(&plus)) {
                Ok(_) => {}
                Err(_) if by_column.is_some() => {
                    if let Some(by) = &by_column {
                        self.check_distance_column(gen, &by.column, &plus);
                    }
                }
                Err(calendar::OffsetError::Order) => self.error(
                    "TDC264",
                    format!(
                        "plus=\"{plus}\" counts down, not up — the low bound is above the high one"
                    ),
                    "Write the smaller number first. To measure BACKWARDS, make both negative: \
                     plus=\"-10..-3d\".",
                    gen.at("plus"),
                ),
                Err(_) => self.error(
                    "TDC264",
                    format!("plus=\"{plus}\" is not an offset"),
                    &format!(
                        "One of: {}. A bare number, or a bare column name, means days.",
                        calendar::OFFSET_SYNTAX
                    ),
                    gen.at("plus"),
                ),
            }
        }

        // Attributes that place a date generator's OWN draw, and so say nothing
        // once `of=` has placed it relative to another column. Listed by name
        // because ignoring them is exactly the failure this exists to prevent.
        for name in [
            "value",
            "from",
            "to",
            "range",
            "oldest",
            "youngest",
            "precision",
            "order",
            "step",
            "weekdays",
        ] {
            if !attrs.contains_key(name) {
                continue;
            }
            self.error(
                "TDC264",
                format!("{name}= is not read when the date is measured from of=\"{of}\""),
                &format!(
                    "An offset lands wherever {of} plus the offset lands — {name}= would have to \
                     contradict that to mean anything. Drop it, or drop of= and bound the draw \
                     itself."
                ),
                gen.at(name),
            );
        }

        // A `repeat=` source is a LIST in one cell, and an offset measures from a
        // DATE. The run said so in the worst possible words — it quoted the joined
        // text and blamed the format, sending the reader to look for a `format=`
        // mistake that was never there. The cause is the repetition, so name it.
        if self.is_list_here(&of) {
            self.error(
                "TDC240",
                format!(
                    "of=\"{of}\" repeats, so each cell holds a LIST of dates rather than one date"
                ),
                "An offset measures from a single date. Drop repeat= on that column, or measure \
                 from one that does not repeat.",
                gen.at("of"),
            );
        }

        // So is a field of a pool the row builds, with one member as with ten. The
        // run read the first member's TEXT when there was one, and a date printed
        // without its time was measured from midnight.
        if self.is_row_pool_field(&of) {
            let field = of.split_once('.').map_or("", |(_, field)| field);
            let hint = format!(
                "Measure it inside the pool, where a member reads one date: <gen type=\"date\" \
                 of=\"{field}\" plus=\"…\"/>."
            );
            self.error(
                "TDC240",
                format!(
                    "of=\"{of}\" is a field of a pool the row builds, so each cell holds a LIST of \
                     dates rather than one date"
                ),
                &hint,
                gen.at("of"),
            );
        }

        if !of.is_empty() && !self.names_above().any(|n| n == of) {
            let declared = self.declared_above_listing();
            let hint = if declared.is_empty() {
                "A date is measured from a column that already exists, so the column it reads \
                 has to come first."
                    .to_string()
            } else {
                Self::declared_above_note(&declared)
            };
            self.error_near(
                "TDC240",
                format!("of=\"{of}\" is not a sequence declared above this one"),
                &hint,
                gen.at("of"),
                &crate::errors::closest_match(&of, &declared),
            );
        }

        // An offset prints through format= exactly as a drawn date does, and went
        // unchecked: format="YYY" printed 25Y on every row of a file `check` passed.
        self.check_date_format(gen, attrs);
    }

    /// Is `name` a list, read from the declaration being walked?
    fn is_list_here(&self, name: &str) -> bool {
        let sees_row = self.row_columns.is_some();
        let pool = self.current_pool.as_deref();
        self.lists.in_reach(name, pool, sees_row)
    }

    /// Is `name` a field, declared above, of a pool built inside the rows?
    fn is_row_pool_field(&self, name: &str) -> bool {
        name.split_once('.').is_some_and(|(pool, field)| {
            self.row_pools
                .get(pool)
                .is_some_and(|info| info.fields.iter().any(|f| f == field))
        }) && self.names_above().any(|n| n == name)
    }

    /// `plus="Dur m"` reads a column, and the same two rules hold for it as for
    /// `of=`: it has to exist ABOVE this one, since the offset is built in
    /// declaration order, and it has to hold one number per row rather than a
    /// `repeat=` list. Both are TDC240, as they are for `of=`.
    fn check_distance_column(&mut self, gen: &Element, column: &str, plus: &str) {
        if self.is_list_here(column) {
            self.error(
                "TDC240",
                format!(
                    "plus=\"{plus}\" reads \"{column}\", which repeats — each cell holds a LIST of numbers"
                ),
                "A distance is one number per row. Drop repeat= on that column, or read another \
                 one.",
                gen.at("plus"),
            );
            return;
        }
        if self.is_row_pool_field(column) {
            self.error(
                "TDC240",
                format!(
                    "plus=\"{plus}\" reads \"{column}\", a field of a pool the row builds — each cell \
                     holds a LIST of numbers"
                ),
                "A distance is one number per row. Read a column of the row, or measure inside the \
                 pool, where a member reads one number.",
                gen.at("plus"),
            );
            return;
        }
        if self.names_above().any(|n| n == column) {
            return;
        }
        let declared = self.declared_above_listing();
        let mut hint = "plus= with a name reads how far from that column, row by row, so the \
                        column has to come first. A number is read as itself: plus=\"20m\"."
            .to_string();
        if !declared.is_empty() {
            hint.push(' ');
            hint.push_str(&Self::declared_above_note(&declared));
        }
        self.error_near(
            "TDC240",
            format!(
                "plus=\"{plus}\" reads \"{column}\", which is not a sequence declared above this one"
            ),
            &hint,
            gen.at("plus"),
            &crate::errors::closest_match(column, &declared),
        );
    }

    /// `${{Name}}` written into an attribute that does not read it.
    ///
    /// Interpolation reaches exactly two places: the TEXT inside a `<line>`'s `<data>`, and
    /// `<gen type="template" value=>`, where a path may be finished by another
    /// column. Everywhere else the braces are eight literal characters — and the
    /// generator that receives them complains about whatever it happens to be
    /// parsing: an invalid number range, an invalid date, a bad quantifier, an
    /// unknown alphabet — while `type="text"` said nothing at all and emitted the
    /// braces. Five messages and one silence for one mistake, none naming it.
    ///
    /// Deliberately blind to WHICH attribute: a list of "attributes that do not
    /// interpolate" would be every attribute but one, and would have to be kept
    /// in step with every generator added later.
    fn check_attr_interpolation(
        &mut self,
        gen: &Element,
        attrs: &Attrs,
        gen_type: Option<&str>,
    ) -> bool {
        let mut found = false;
        let offenders: Vec<String> = attrs
            .keys()
            .filter(|name| attrs.get(name.as_str()).is_some_and(|v| v.contains("${{")))
            // The one place it works: a pack path finished by another column,
            // which is the documented idiom for linked pairs.
            .filter(|name| !(name.as_str() == "value" && gen_type == Some("template")))
            .cloned()
            .collect();
        for name in offenders {
            self.error(
                "TDC263",
                format!("${{{{…}}}} in {name}= is not expanded — the braces are literal text here"),
                "Interpolation reaches the text inside the <data> of a <line>, a <case> or a \
                 <default>, and <gen type=\"template\" value=>. To make one column depend on \
                 another, read it in an if= condition, or build the value in a <compute> \
                 sequence.",
                gen.at(&name),
            );
            found = true;
        }
        found
    }

    /// The `http` generator: everything knowable before the run.
    ///
    /// A missing endpoint, an address that is not a URL, an `in=` naming nothing.
    /// The transport failures — the service down, slow or wrong — cannot be known
    /// until the run and are reported then; these can, and a run that calls a
    /// service is the most expensive kind to discover a typo in.
    fn check_http(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("http") {
            return;
        }

        match attrs
            .get("src")
            .map(|s| s.trimmed())
            .filter(|s| !s.is_empty())
        {
            None => self.error(
                "TDC065",
                "<gen type=\"http\"> requires a \"src\" attribute".to_string(),
                "Point it at the service, e.g. src=\"http://127.0.0.1:5566/gen\".",
                gen.at("src"),
            ),
            Some(src) if !is_http_url(src) => self.error(
                "TDC066",
                format!("invalid http src \"{src}\" — must be an http:// or https:// URL"),
                "e.g. src=\"http://127.0.0.1:5566/gen\" or src=\"https://svc.example.com/gen\".",
                gen.at("src"),
            ),
            // The path is signed, so it must reach the service exactly as TDC
            // signed it — and a `.` or `..` segment does not: some HTTP clients
            // resolve it on the way, others send it as written. See
            // generators/http_target.rs.
            Some(src) => {
                if let Some(dot) = crate::generators::http_target::dot_segment_of(src) {
                    self.error(
                        "TDC066",
                        format!("invalid http src \"{src}\" — the path has a \"{dot}\" segment"),
                        "Write the path the service sees: \"http://host/a/../b\" is \
                         \"http://host/b\". The path is signed exactly as written, so it cannot \
                         be left to the HTTP client to resolve.",
                        gen.at("src"),
                    );
                }
            }
        }

        if let Some(name) = attrs.get("in").map(|v| v.trimmed().to_string()) {
            if !self.declared_names.contains(&name) {
                self.error(
                    "TDC067",
                    format!("in=\"{name}\" does not name a sequence declared before this one"),
                    "The value sent per row comes from an earlier <sequence>; declare it above.",
                    gen.at("in"),
                );
            }
        }

        if let Some(on_error) = attrs.get("on_error") {
            if on_error != "fail" && on_error != "empty" {
                self.error(
                    "TDC068",
                    format!("invalid on_error \"{on_error}\" — expected \"fail\" or \"empty\""),
                    "fail (default) stops the run; empty blanks the cell and continues.",
                    gen.at("on_error"),
                );
            }
        }

        // `timeout=` is SECONDS. Left unchecked, the five implementations
        // disagreed twice: four fell back to the default in silence, Python
        // threw at run time — and Python read the attribute as milliseconds,
        // so the documented `timeout="30"` gave up after 30ms.
        if let Some(timeout) = attrs.get("timeout") {
            let ok = timeout
                .trimmed()
                .parse::<f64>()
                .is_ok_and(|v| v.is_finite() && v > 0.0);
            if !ok {
                self.error(
                    "TDC069",
                    format!(
                        "invalid timeout \"{}\" — expected a positive number of seconds",
                        timeout.trimmed()
                    ),
                    "timeout=\"30\" waits thirty seconds for one answer. Omit it for the default of 30.",
                    gen.at("timeout"),
                );
            }
        }

        // `batch=` / `parallel=` — how the column is cut into requests, and how
        // many may be on the wire at once. Whole numbers above zero: a batch of
        // 2.5 rows or of none is a config asking for something no request can be.
        for (name, hint) in [
            (
                "batch",
                "batch=\"10000\" sends ten thousand rows per request. Omit it for the default of 10000.",
            ),
            (
                "parallel",
                "parallel=\"4\" lets four requests be on the wire at once. Omit it for one at a time.",
            ),
        ] {
            let Some(raw) = attrs.get(name) else { continue };
            let text = raw.trimmed();
            // 2^53 - 1: the largest whole number the reference reads exactly.
            let ok = !text.is_empty()
                && text.bytes().all(|b| b.is_ascii_digit())
                && text
                    .parse::<u64>()
                    .is_ok_and(|n| n > 0 && n <= 9_007_199_254_740_991);
            if !ok {
                self.error(
                    "TDC313",
                    format!("invalid {name} \"{text}\" — expected a whole number above zero"),
                    hint,
                    gen.at(name),
                );
            }
        }

        // `secret=` is the key a request is signed with. Three spellings, and
        // only the literal is worth saying anything about: a config travels into
        // version control, and the secret would travel with it. A warning rather
        // than an error, because a service on 127.0.0.1 for an afternoon is a
        // real use and refusing it would only teach people to write it somewhere
        // worse.
        if let Some(secret) = attrs.get("secret") {
            let raw = secret.trimmed();
            if raw.is_empty() {
                self.error(
                    "TDC284",
                    "secret=\"\" has no key to sign with".to_string(),
                    "Name where the key lives: secret=\"env:TDC_HTTP_SECRET\" or \
                     secret=\"file:~/.tdc/service.key\". Remove the attribute to send the \
                     request unsigned.",
                    gen.at("secret"),
                );
            } else if !raw.starts_with("env:") && !raw.starts_with("file:") {
                self.warn(
                    "TDC284",
                    "secret= is written into the config, so it travels wherever the config does"
                        .to_string(),
                    "A config goes into version control and the key goes with it. \
                     secret=\"env:TDC_HTTP_SECRET\" reads it from the environment, \
                     secret=\"file:~/.tdc/service.key\" from a file the repository does not hold.",
                    gen.at("secret"),
                );
            }
        }
    }

    /// `missing_when="…"` — the condition that turns MCAR into MAR or MNAR.
    ///
    /// Only the STRUCTURAL mistakes are caught here. The expression itself takes the road
    /// every other condition takes: the parser now, the deferred name pass afterwards, which
    /// raises TDC215 when a word that looks like a column is not one. A second name check
    /// written here would have been the easy thing and the wrong one — `if="Tier == hi"`
    /// proves a bare word is a legal literal, and a rule invented here would refuse configs
    /// the language accepts everywhere else.
    fn check_missing_when(&mut self, gen: &Element, attrs: &Attrs) {
        let Some(raw) = attrs.get("missing_when") else {
            return;
        };
        let at = gen.at("missing_when");
        let expression = raw.trimmed();

        if expression.is_empty() {
            self.error(
                "TDC303",
                "missing_when=\"\" is empty — it decides which rows may go missing".to_string(),
                "Give it a condition (missing_when=\"Age < 30\"), or drop it: without one every \
                 row is eligible, which is MCAR.",
                at,
            );
            return;
        }

        if trim_to_none(attrs.get("missing")).is_none() {
            self.error(
                "TDC303",
                "missing_when= without missing= — nothing can go missing, so the condition \
                 decides nothing"
                    .to_string(),
                "Add the rate the eligible rows go missing at: missing=\"0.4\".",
                at,
            );
        } else if trim_to_none(attrs.get("repeat")).is_some() {
            // A repeated cell holds SEVERAL values on one row, and the condition asks about
            // one. Both readings are defensible — test each element, or test the row — so the
            // combination is refused rather than guessed at. It used to be accepted and ignored.
            self.error(
                "TDC303",
                "missing_when= is not read on a <gen> with repeat= — a repeated cell holds \
                 several values, and the condition asks about one"
                    .to_string(),
                "Drop repeat=, or drop missing_when= and use plain missing=\"p\", which does \
                 apply to every element of the cell.",
                at,
            );
        }

        // Refused or not, the condition is still one: its syntax and its names are checked
        // as any other's — at the end of the gen, after everything the gen itself says.
    }

    /// `missing="p"` and `anomaly="p"`: a probability, and something to spend it on.
    ///
    /// Both were parsed only where they are used, deep in the sequence builder,
    /// so `check` called a config valid and the run then stopped on
    /// `anomaly="10x"`. A check that passes what the very next command refuses is
    /// worse than no check. The generator keeps its own parse as a backstop, for
    /// callers who build a gen through the library without validating.
    ///
    /// The second half is a request that would be honoured and still do nothing.
    /// An anomaly multiplies the selected value by `anomaly_factor`, so a
    /// `value=` list with no number anywhere in it has nothing to perturb and ten
    /// rows come back ordinary with no sign that 30% of them were meant to be
    /// outliers. Only a `type="text"` list is judged: it is the only source whose
    /// whole candidate set is written in the config.
    fn check_imperfections(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        self.check_missing_when(gen, attrs);

        for key in ["anomaly", "missing"] {
            let Some(raw) = trim_to_none(attrs.get(key)) else {
                continue;
            };
            if is_probability(raw) {
                continue;
            }
            self.error(
                "TDC242",
                format!("{key}=\"{raw}\" is not a probability — it must be a number in [0, 1]"),
                if key == "anomaly" {
                    "It is the share of values turned into outliers: anomaly=\"0.05\" spikes \
                     one value in twenty."
                } else {
                    "It is the share of values blanked: missing=\"0.1\" empties one value in ten."
                },
                gen.at(key),
            );
        }

        self.check_factor_of_one(gen, attrs);

        let Some(raw) = attrs.get("anomaly").map(String::as_str) else {
            return;
        };
        if !is_probability(raw) || raw.parse::<f64>().unwrap_or(0.0) == 0.0 {
            return;
        }
        if ordering::prints_no_number(attrs) {
            let format = attrs.get("format").map_or("L", String::as_str);
            self.error(
                "TDC243",
                format!(
                    "anomaly=\"{raw}\" has nothing to perturb — a date printed as \"{format}\" is \
                     not a number"
                ),
                "An anomaly multiplies a number by anomaly_factor, so a date comes back \
                 unchanged. For dates far from the others, give a <mix> a second range, or drop \
                 anomaly=.",
                gen.at("anomaly"),
            );
            return;
        }
        if gen_type != Some("text") {
            return;
        }
        let Some(listed) = trim_to_none(attrs.get("value")) else {
            return;
        };
        // The engine's own question, not a host parser's: `0x10`, `1e3` and `+7` read as
        // numbers to `parse::<f64>` but an anomaly leaves them alone, so a list of them has
        // nothing to perturb either.
        if listed
            .split(',')
            .any(|piece| imperfections::is_spikeable(piece.trimmed()))
        {
            return;
        }
        self.error(
            "TDC243",
            format!(
                "anomaly=\"{raw}\" has nothing to perturb — no value in \"{listed}\" is a number"
            ),
            "An anomaly multiplies a numeric value by anomaly_factor, so a list of words comes \
             back unchanged. Put the anomaly on a numeric generator, or drop it.",
            gen.at("anomaly"),
        );
    }

    /// `anomaly_factor="1"` multiplies every spiked value by one, so no value moves and the
    /// `anomaly_flag` column is `false` on every row: a column that looks dirtied and is not. A
    /// warning, not an error — the config runs, it just does nothing. Only 1 is named. Zero and a
    /// negative factor move every value but 0, so they are real anomalies however odd they look.
    /// The factor is read as a plain decimal, the one number shape all five implementations
    /// agree on, so `1`, `1.0` and `01` are named and nothing that only one host's parser calls 1
    /// is. Checked whether or not `anomaly=` is there, as the reference checks it.
    fn check_factor_of_one(&mut self, gen: &Element, attrs: &Attrs) {
        let Some(raw) = attrs.get("anomaly_factor") else {
            return;
        };
        let factor = raw.trimmed();
        if !factor.is_empty() && !all_numbers(&[factor.to_string()]) {
            self.error(
                "TDC090",
                format!("invalid anomaly_factor \"{raw}\" — expected a number"),
                "",
                gen.at("anomaly_factor"),
            );
            return;
        }
        if !imperfections::is_spikeable(factor) || factor.parse::<f64>() != Ok(1.0) {
            return;
        }
        self.warn(
            "TDC329",
            format!("anomaly_factor=\"{raw}\" leaves every value as it was"),
            "A spike multiplies the value by anomaly_factor, so a factor of 1 changes nothing \
             and anomaly_flag is false on every row. Use a factor other than 1, or drop anomaly=.",
            gen.at("anomaly_factor"),
        );
    }

    /// `anomaly_flag="NAME"` — the ground-truth column naming which rows were made outliers.
    ///
    /// Inside a `<case>` it is TDC246, refused where the case body is walked. The same shape one
    /// level out: a sequence mints the column only where this gen IS the sequence's value. A
    /// `name=` makes it a FIELD and a second part makes it one piece of a joined string, and in
    /// both the engine minted nothing while `check` called the config valid — the values came
    /// out perturbed, and `${{NAME}}` reached the output as its own literal text. Anywhere else
    /// the flag needs a name, and an `anomaly=` on the same `<gen>` to have anything to record.
    /// Reported per gen, after the anomaly's own value, as the reference reports it.
    fn check_anomaly_flag(&mut self, gen: &Element, place: &str) {
        let Some(raw) = gen.attr_value("anomaly_flag") else {
            return;
        };
        let flag = raw.trimmed();
        // Declared even when refused below, so `${{NAME}}` does not raise TDC193 on top of the
        // real error and send the reader after the wrong thing — and declared where the gen is
        // checked, whether or not its sequence has a name. A named sequence lists its body's
        // names with its fields (`body_listing`); anything else lists the flag here.
        if !flag.is_empty() {
            self.declared_names.insert(flag.to_string());
            if self.current_sequence.is_none() {
                self.list_declared(flag.to_string());
            }
        }
        // `anomaly_flag="NAME"` mints a ground-truth column beside a sequence's value. A case
        // body is a CONCATENATION of parts, so a flag written on one part describes that part
        // rather than the row, and there is no honest column to mint. `<mix flag="NAME">` asks
        // the same question where it has an answer. Until this check the attribute was
        // accepted here and did nothing, and the only sign was `${{NAME}}` reaching the data as
        // literal characters.
        if place == "case" {
            self.error(
                "TDC246",
                format!("anomaly_flag=\"{flag}\" is not read on a <gen> inside a <case>"),
                "A case body is several parts joined, so a flag on one part does not describe the \
                 row. Put flag=\"NAME\" on the <mix> instead, or move the <gen> into a <sequence> \
                 of its own.",
                gen.at("anomaly_flag"),
            );
            return;
        }
        if place == "part" || place == "field" {
            self.error(
                "TDC283",
                format!(
                    "anomaly_flag=\"{flag}\" is not read on a <gen> that is one part of its \
                     <sequence>"
                ),
                "The flag records which ROWS were made outliers, and a sequence built from \
                 several parts has no row-level column to put it in. Move this <gen> into a \
                 <sequence> of its own \u{2014} that also gives you the value as its own \
                 column.",
                gen.at("anomaly_flag"),
            );
            return;
        }
        if flag.is_empty() {
            self.error(
                "TDC193",
                "anomaly_flag must name the ground-truth column, e.g. anomaly_flag=\"IsOutlier\""
                    .to_string(),
                "",
                gen.at("anomaly_flag"),
            );
            return;
        }
        if gen.attr_value("anomaly").unwrap_or("").trimmed().is_empty() {
            self.error(
                "TDC193",
                format!(
                    "anomaly_flag=\"{flag}\" has no \"anomaly\" on the same <gen> \u{2014} \
                     nothing to flag"
                ),
                "Add anomaly=\"p\" (a share, 0..1) to inject outliers, or remove \
                 anomaly_flag.",
                gen.at("anomaly_flag"),
            );
        }
    }

    /// `fit="low..high"` — where a drawing read from a FILE lands on the value
    /// axis.
    ///
    /// A file carries a shape and nothing else, so its own lowest and highest
    /// point are the only two things that can be measured; `fit=` says what they
    /// become. Typed points already carry a board, so the two spellings cannot
    /// both be right about the same drawing.
    fn check_fit(&mut self, gen: &Element, attrs: &Attrs) {
        let Some(raw) = trim_to_none(attrs.get("fit")) else {
            return;
        };
        let at = gen.at("fit");

        let drawn: Vec<&str> = ["points", "upper", "lower"]
            .into_iter()
            .filter(|name| trim_to_none(attrs.get(*name)).is_some())
            .collect();
        if !drawn.is_empty() {
            let listed = drawn
                .iter()
                .map(|name| format!("{name}="))
                .collect::<Vec<_>>()
                .join(" and ");
            self.error(
                "TDC300",
                format!("fit= is not read beside {listed} — those points already carry a board"),
                "A typed point is a percentage of the 0..100 board, so 80 already means 80% of \
                 y_range and there is nothing left for fit= to place. fit= is for a drawing read \
                 from src=, whose numbers are in some other tool's units. Drop one of the two.",
                at,
            );
            return;
        }

        let parts: Vec<&str> = raw.split("..").collect();
        let bounds = if parts.len() == 2 {
            match (
                parts[0].trimmed().parse::<f64>(),
                parts[1].trimmed().parse::<f64>(),
            ) {
                (Ok(a), Ok(b)) if a.is_finite() && b.is_finite() => Some((a, b)),
                _ => None,
            }
        } else {
            None
        };
        let Some((low, high)) = bounds else {
            self.error(
                "TDC300",
                format!("fit=\"{raw}\" is not a band"),
                "Write fit=\"low..high\" with two numbers — the values the drawing's lowest and \
                 highest point become. Omit it entirely to have the drawing fill y_range.",
                at,
            );
            return;
        };
        if low > high {
            self.error(
                "TDC300",
                format!("fit=\"{raw}\" counts down — the low bound is above the high one"),
                "Write the smaller number first. Turning the drawing upside down is a different \
                 request, and it is not what this attribute does.",
                at,
            );
            return;
        }
        // An unreadable y_range has its own complaint.
        let y_range = attrs.get("y_range").map_or("", |v| v.trimmed());
        let Ok(axis) = crate::pattern::read_y_range(y_range) else {
            return;
        };
        if low >= axis[0].min(axis[1]) && high <= axis[0].max(axis[1]) {
            return;
        }
        self.error(
            "TDC300",
            format!("fit=\"{raw}\" goes outside y_range=\"{y_range}\""),
            "fit= places the drawing on the value axis, and y_range= is that axis: nothing \
             leaves it. Keep both ends of fit= inside y_range, or widen y_range.",
            at,
        );
    }

    /// Two drawings on one gen.
    ///
    /// `upper=`/`lower=` was read before `points=`, and `points=` before `src=`, so the
    /// second one was drawn, exported, typed in — and left out without a word.
    fn check_one_drawing(&mut self, gen: &Element, attrs: &Attrs) {
        let given = |name: &str| trim_to_none(attrs.get(name)).is_some();
        let mut drawings: Vec<String> = Vec::new();
        if given("points") {
            drawings.push("points=".to_string());
        }
        let edges: Vec<String> = ["upper", "lower"]
            .into_iter()
            .filter(|name| given(name))
            .map(|name| format!("{name}="))
            .collect();
        if !edges.is_empty() {
            drawings.push(edges.join("/"));
        }
        if given("src") {
            drawings.push("src=".to_string());
        }
        if drawings.len() < 2 {
            return;
        }
        let last = drawings.pop().unwrap_or_default();
        self.error(
            "TDC244",
            format!(
                "<gen type=\"pattern\"> carries {} and {last} — a pattern reads one drawing",
                drawings.join(", ")
            ),
            "Keep one: points= for a line, upper= with an optional lower= for a band, or src= \
             for a drawing in a file.",
            gen.pos,
        );
    }

    /// What the generator said about one drawing attribute, said by `check` in the same words.
    fn refused_drawing(&mut self, gen: &Element, name: &str, message: &str) {
        self.error(
            "TDC285",
            message.to_string(),
            "Every drawing attribute is checked before the run, so `check` and the run agree.",
            gen.at(name),
        );
    }

    /// A `src=` that names a file nobody can read.
    ///
    /// Checked before the run rather than during it: a missing file discovered
    /// on row one of a million-row job has already cost whatever the job cost.
    fn check_source(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("file") && gen_type != Some("pattern") {
            return;
        }
        let before = self.diagnostics.len();
        if gen_type == Some("pattern") {
            self.check_fit(gen, attrs);
            self.check_one_drawing(gen, attrs);
        }
        // `y_range=` is the value axis a drawing is brought into, and a drawing
        // has no scale of its own. The generator refuses without it, but a
        // refusal at run time is not enough: a config that passes `check` and
        // then dies is the exact defect this validator exists to close.
        if gen_type == Some("pattern") && trim_to_none(attrs.get("y_range")).is_none() {
            self.error(
                "TDC293",
                "<gen type=\"pattern\"> needs y_range — a drawing has no scale of its own"
                    .to_string(),
                "y_range=\"min..max\" is the value axis the picture is brought into: its floor \
                 is the minimum, its top is the maximum, and nothing leaves the range. Without \
                 it the drawing would be measured against its own ink, so a flat line halfway \
                 up would come out at the floor. Write y_range=\"0..100\" for a percentage \
                 canvas, or the units you actually mean.",
                gen.pos,
            );
        }
        // `src=` is one of three ways to hand a drawing a shape, so its absence
        // is only a mistake when the other two are absent too — the drawing
        // equivalent of a regex with no pattern, which TDC095 and TDC128 have
        // always caught before the run.
        if gen_type == Some("pattern")
            && ["points", "src", "upper"]
                .iter()
                .all(|key| trim_to_none(attrs.get(*key)).is_none())
        {
            self.error(
                "TDC244",
                "<gen type=\"pattern\"> has nothing to draw from".to_string(),
                "Give it a shape: points=\"0,0 1,5 2,3\", src=\"curve.svg\" (or a PNG), or \
                 upper=\"…\" with an optional lower=\"…\" for a band.",
                gen.pos,
            );
            return;
        }
        // The drawing attributes whose value is a fixed word, a number or a list of points. They
        // used to be read only by the generator, so `check` called mode="banana" valid and the run
        // then refused it with a bare sentence and no code. The GENERATOR's own readers are called
        // here rather than their rules repeated: a second copy is a second thing to keep in step,
        // and drifting apart is exactly the failure being closed.
        if gen_type == Some("pattern") {
            // The three that carry a DRAWING go through the same reader the run uses, so a
            // `;` that becomes one curve and points with no width are caught before the run.
            for name in [
                "points",
                "upper",
                "lower",
                "mode",
                "interp",
                "spread",
                "ink_threshold",
                "decimals",
                "y_range",
            ] {
                let Some(raw) = attrs.get(name) else { continue };
                // A blank y_range is TDC293: the axis is missing, not misspelt.
                if name == "y_range" && raw.trimmed().is_empty() {
                    continue;
                }
                let problem = match name {
                    "points" | "upper" | "lower" => crate::pattern::points(raw)
                        .and_then(|pts| {
                            crate::pattern::curve::Curve::of(
                                &pts,
                                None,
                                0,
                                None,
                                crate::pattern::curve::Interp::Linear,
                            )
                        })
                        .err(),
                    "mode" => crate::pattern::read_mode(raw).err(),
                    "interp" => crate::pattern::read_interp(raw).err(),
                    "spread" => {
                        let density = attrs
                            .get("mode")
                            .is_some_and(|m| m.trimmed().to_lowercase() == "density");
                        crate::pattern::read_spread(raw)
                            .and_then(|spread| {
                                if density {
                                    crate::pattern::refuse_spread_in_density(spread)
                                } else {
                                    Ok(())
                                }
                            })
                            .err()
                    }
                    "ink_threshold" => crate::pattern::read_ink_threshold(raw).err(),
                    "y_range" => crate::pattern::read_y_range(raw).err(),
                    _ => crate::pattern::read_decimals(raw).err(),
                };
                if let Some(err) = problem {
                    self.refused_drawing(gen, name, &err.to_string());
                }
            }
        }

        // Read only where the file is, so on a plain list `header="maybe"` stopped the run alone.
        let header_known = gen_type != Some("file")
            || self.check_boolean_attr(gen, "header", file::is_header_word);

        let Some(src) = trim_to_none(attrs.get("src")) else {
            return;
        };
        let roots = self.data_roots();

        // The same resolution the generator itself performs, or the validator
        // would refuse a config the run would have handled — an @data/ source
        // above all.
        // An `@data/` source with no data folder to look in has no candidate at all, and
        // is refused as the reference refuses it: a file that cannot be read, from nowhere.
        let raw_src = attrs.get("src").map_or("", String::as_str);
        let path = file::resolve(src, self.base_dir.as_deref(), &roots).unwrap_or_default();
        if path.is_empty() || !std::path::Path::new(&path).is_file() {
            self.error(
                "TDC061",
                format!("cannot read file \"{raw_src}\""),
                &file::format_attempts(&file::attempts(src, self.base_dir.as_deref(), &roots)),
                gen.at("src"),
            );
            return;
        }

        if gen_type == Some("pattern") {
            // Read it as the run will, once nothing else is wrong with the gen: a picture with
            // no ink and an interlaced PNG are refused only by looking inside.
            if self.diagnostics.len() == before {
                if let Err(e) =
                    crate::pattern::PatternGen::of(attrs, self.base_dir.as_deref(), &roots)
                {
                    self.refused_drawing(gen, "src", &e.to_string());
                }
            }
            return;
        }

        if !attrs.contains_key("column") || !header_known {
            return;
        }
        // A column that names nothing in the file: caught by loading it, which is
        // the only way to know, and cheap next to discovering it a million rows
        // in.
        if let Err(e) = file::load(attrs, self.base_dir.as_deref(), &roots) {
            self.error(
                "TDC062",
                e.message().to_string(),
                "For CSV files, use a header name like column=\"email\" or a 1-based index like \
                 column=\"2\".",
                gen.at("column"),
            );
        }
    }

    /// The folders a file source may name. Absent packs mean none were
    /// configured.
    fn data_roots(&self) -> Vec<String> {
        self.packs
            .as_ref()
            .map(|p| p.data_roots().to_vec())
            .unwrap_or_default()
    }

    /// A `mask=` that does not parse. Caught here rather than on the first row.
    fn check_mask(&mut self, gen: &Element, attrs: &Attrs) {
        let Some(pattern) = attrs.get("mask") else {
            return;
        };
        if let Err(e) = mask::check(pattern) {
            self.error(
                "TDC199",
                e.message().to_string(),
                "Indices are 0-based; ranges use \"..\", e.g. mask=\"x[0..3]\" or \
                 mask=\"w[-1], w[0]\".",
                gen.at("mask"),
            );
        }
    }

    /// Every attribute is spelled right AND read by this generator.
    ///
    /// An ignored attribute is a request the config made and silently did not
    /// get, which is indistinguishable from a typo — and the data comes out
    /// looking fine either way, which is what makes it worth stopping for.
    ///
    /// Run over the whole document before anything else, as the reference runs it: an
    /// attribute the engine never reads is reported ahead of every other complaint.
    fn check_gen_attributes(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type == Some("template") {
            self.check_builtin_template_attrs(gen);
            // A pack's parameters are open-ended, so the "is this a known name"
            // half cannot run here — but which type reads `order=` does not
            // depend on the pack, and that half is why `order=` and `parent=`
            // sat on a template generator doing nothing.
            let written: Vec<String> = gen.attrs.iter().map(|a| a.name.clone()).collect();
            for name in &written {
                if let Some(why) = misplaced("gen", name) {
                    self.ignored(gen, name, why);
                } else if let Some(owners) = tables::lookup(&tables::ATTRIBUTE_OWNERS, name)
                    .filter(|_| ENGINE_ATTRIBUTES.contains(&name.as_str()))
                {
                    // A name the pack may claim is the pack's business, and the
                    // pack-parameter check judges it with the registry in hand.
                    // The line is drawn by what the ENGINE reads before the pack
                    // runs; everything else is handed to the pack as an override.
                    if !owners.contains(&"template") {
                        let belongs = generators(owners);
                        self.ignored(
                            gen,
                            name,
                            &format!(
                                "\"{name}\" belongs to {belongs} — a type=\"template\" \
                                 generator ignores it."
                            ),
                        );
                    } else {
                        self.say_unread(gen, name, gen_type, attrs);
                    }
                } else {
                    self.say_unread(gen, name, gen_type, attrs);
                }
            }
            return;
        }

        let has_distribution = attrs
            .get("distribution")
            .is_some_and(|d| !d.trimmed().is_empty());

        // Document order, not the map's. `attrs` is a BTreeMap, so iterating it
        // sorts the names alphabetically and a config with two bad attributes
        // reported them back to front — the reference reads them as written, and
        // so does every other implementation.
        let written: Vec<String> = gen.attrs.iter().map(|a| a.name.clone()).collect();
        // A misspelled attribute, said below, may be the very one another waits for.
        let misspelled = written
            .iter()
            .any(|name| !tables::GEN_ATTRS.contains(&name.as_str()));
        for name in &written {
            if !tables::GEN_ATTRS.contains(&name.as_str()) {
                self.ignored(
                    gen,
                    name,
                    misplaced("gen", name).unwrap_or(UNKNOWN_GEN_ATTR),
                );
                continue;
            }

            // `cycle` says what happens when a WALK runs out. Without a walk
            // there is nothing to run out of: the generator draws, and a draw
            // never ends.
            if name == "cycle" && attrs.get("order").map(|v| v.trimmed()) != Some("sequential") {
                self.ignored(
                    gen,
                    name,
                    "cycle= says what happens when order=\"sequential\" reaches the end of its \
                     source. Without order=\"sequential\" the generator draws, and a draw never \
                     runs out.",
                );
                continue;
            }

            // A distribution parameter with no distribution asked for shapes
            // nothing.
            if tables::DISTRIBUTION_PARAMS.contains(&name.as_str()) && !has_distribution {
                self.ignored(
                    gen,
                    name,
                    &format!(
                        "\"{name}\" is a parameter of a named distribution — add \
                         distribution=\"…\" for it to mean anything. To bound a plain number, put \
                         the range in value=\"10..20\"."
                    ),
                );
                continue;
            }

            // A date measured from another column is the fourth member of the
            // derived family, and it was the one nobody added. `running`, `stat`
            // and `formula` are keyed by TYPE below, which a date offset cannot
            // be: it is `type="date"` plus `of=`, and a plain `type="date"` reads
            // every one of these correctly. So it is keyed on `of=` instead.
            //
            // Measured over six rows, each byte-identical to the plain run: mask=,
            // case=, missing=, missing_as=, anomaly= with its factor, repeat= and
            // percent= all did nothing while `check` called the config valid.
            if gen_type == Some("date")
                && attrs.get("of").map(|v| v.trimmed()).unwrap_or("") != ""
                && tables::OFFSET_WRAPPERS_NOT_READ.contains(&name.as_str())
            {
                let why = if name == "repeat" {
                    repeat_note("date", attrs.get("value").map(String::as_str), true)
                } else {
                    "a date measured from another column with of= is built in declaration \
                     order, before the formatting layer runs — the same place a running \
                     total is built. Apply it where the value is printed instead: \
                     ${{Later|mask:x}}, ${{Later|upper}}."
                        .to_string()
                };
                self.ignored(gen, name, &why);
                continue;
            }

            // A wrapper the type never puts its value through. Separate from the
            // ownership table because the name IS a general wrapper — it works
            // on almost every type, and these two resolve before the layer that
            // applies it.
            if let Some(t) = gen_type {
                if tables::lookup(&tables::WRAPPERS_NOT_READ, t)
                    .is_some_and(|names| names.contains(&name.as_str()))
                {
                    // A pool reference is the odd one here: it hands the row a whole
                    // MEMBER, not a number. The note said "its number" because the
                    // sentence was written for `running` and `stat` and then templated
                    // over the type name.
                    let held = if t == "pool" {
                        "the member it drew"
                    } else {
                        "its number"
                    };
                    let why = if name == "repeat" {
                        repeat_note(t, attrs.get("value").map(String::as_str), false)
                    } else {
                        format!(
                            "a type=\"{t}\" generator publishes {held} as it stands — the \
                             formatting layer does not run for it. Apply it where the value is \
                             printed instead: ${{{{Total|mask:x}}}}, ${{{{Total|upper}}}}."
                        )
                    };
                    self.ignored(gen, name, &why);
                    continue;
                }
            }

            let owners = if name == "range" {
                Some(&tables::RANGE_OWNERS[..])
            } else {
                tables::lookup(&tables::ATTRIBUTE_OWNERS, name)
            };
            if let (Some(owners), Some(t)) = (owners, gen_type) {
                if !owners.contains(&t) {
                    let belongs = generators(owners);
                    self.ignored(
                        gen,
                        name,
                        &format!(
                            "\"{name}\" belongs to {belongs} — a type=\"{t}\" generator ignores it."
                        ),
                    );
                    continue;
                }
            }
            if !misspelled {
                self.say_unread(gen, name, gen_type, attrs);
            }
        }
    }

    /// Report `name` when nobody reads it beside the attributes this `<gen>` has.
    fn say_unread(&mut self, gen: &Element, name: &str, gen_type: Option<&str>, attrs: &Attrs) {
        if let Some((message, hint)) = companions::unread(name, gen_type, attrs) {
            self.error("TDC015", message, hint, gen.at(name));
        }
    }

    /// The two pack-less template paths, against their own closed parameter sets.
    ///
    /// A pack declares its own parameters and is judged with the registry in
    /// hand; these two are backed by no pack, so nothing else checks them.
    /// TDC071, answered with what the loaded packs hold beside the path — a country pack names
    /// its own subdivisions, so the leaf a reader guesses (`province`) is often `state` there.
    /// The namespace is searched first: across every pack the nearest string to
    /// `usa.geo.province` is `cuba.geo.province`, a real path in the wrong country.
    fn unknown_template_path(
        &mut self,
        gen: &Element,
        value: &str,
        path: &str,
        addresses: &[String],
    ) {
        // Every path a config may write: the canonical shapes, the addresses themselves, and
        // their locale-free shapes — each once, in the order first met.
        let mut paths: Vec<String> = Vec::new();
        let mut seen: BTreeSet<String> = BTreeSet::new();
        let mut add = |candidate: String| {
            if seen.insert(candidate.clone()) {
                paths.push(candidate);
            }
        };
        for known in template_paths::CANONICAL {
            add(known.to_string());
        }
        for address in addresses {
            add(address.clone());
            if let Some(dot) = address.find('.').filter(|&dot| dot > 0) {
                add(address[dot + 1..].to_string());
            }
        }
        let siblings: Vec<String> = match path.rfind('.').filter(|&dot| dot > 0) {
            Some(dot) => {
                let namespace = &path[..=dot];
                let mut found: Vec<String> = paths
                    .iter()
                    .filter(|c| c.as_str() != path && c.starts_with(namespace))
                    .cloned()
                    .collect();
                found.sort();
                found
            }
            None => Vec::new(),
        };
        let (near, hint) = if siblings.is_empty() {
            (
                crate::errors::closest_match(path, &paths),
                format!("Known paths: {}.", candidates(&template_paths::CANONICAL)),
            )
        } else {
            let listed: Vec<&str> = siblings.iter().map(String::as_str).collect();
            (
                crate::errors::closest_match(path, &siblings),
                format!("Beside it: {}.", candidates(&listed)),
            )
        };
        self.error_near(
            "TDC071",
            format!("unknown template path \"{value}\""),
            &hint,
            gen.at("value"),
            &near,
        );
    }

    fn check_builtin_template_attrs(&mut self, gen: &Element) {
        // No value= at all is TDC070's to report.
        let Some(path) = gen.attr_value("value") else {
            return;
        };
        let Some(params) = tables::lookup(&tables::BUILTIN_TEMPLATE_PARAMS, path) else {
            return;
        };
        let mut allowed: Vec<String> = params.iter().map(|p| (*p).to_string()).collect();
        allowed.extend(tables::TEMPLATE_WRAPPERS.iter().map(|w| (*w).to_string()));
        let why = format!("Parameters of \"{path}\": {}.", sorted(params).join(", "));
        let written: Vec<String> = gen.attrs.iter().map(|a| a.name.clone()).collect();
        for name in &written {
            if allowed.contains(name) {
                continue;
            }
            self.ignored_among(gen, name, &why, &allowed);
        }
    }

    /// A template's parameters, judged against its pack — in the walk, where the reference
    /// judges them, and not in the pass over every attribute: they are the pack's to decide.
    fn check_template_params(&mut self, gen: &Element, attrs: &Attrs) {
        let path = attrs
            .get("value")
            .map(|v| v.trimmed().to_string())
            .unwrap_or_default();
        if tables::lookup(&tables::BUILTIN_TEMPLATE_PARAMS, &path).is_some() {
            return;
        }
        if self.check_pack_params(gen, &path) {
            return;
        }
        for name in attrs.keys() {
            if !tables::GEN_ATTRS.contains(&name.as_str()) {
                self.ignored(
                    gen,
                    name,
                    misplaced("gen", name).unwrap_or(UNKNOWN_GEN_ATTR),
                );
            }
        }
    }

    /// Attributes on a template `<gen>` that the target pack CAN act on.
    ///
    /// A pack whose body declares `<sequence name="domain">` accepts
    /// `domain="…"` from the caller, and the engine replaces that sequence with
    /// the constant. So the attribute is neither a typo nor ignored — refusing
    /// it, as this used to, made a config that runs in the reference fail here.
    ///
    /// Returns false — leaving the ordinary check to run — when nothing is known
    /// about the pack: an unresolvable address, or no registry at all. Guessing
    /// there would produce exactly the false errors this must not create.
    fn check_pack_params(&mut self, gen: &Element, path: &str) -> bool {
        if path.is_empty() {
            return false;
        }
        // In the locale the pack is picked in: the <gen>'s own `local=`, or the run's.
        let locale = gen.attr_value("local").unwrap_or(&self.locale).to_string();
        let Some(packs) = self.packs.as_ref() else {
            return false;
        };
        let Some(declared) = packs.parameter_names(path, &locale) else {
            return false;
        };

        let widths = packs.parameter_widths(path, &locale);
        self.judge_params(gen, path, &declared, &widths);
        true
    }

    /// The same for an address with a column in it, asked of every pack it can name.
    fn check_dynamic_params(&mut self, gen: &Element, path: &str) {
        // Asking a pack for its parameters opens its file, so only for an attribute that has to
        // be one.
        let engine_reads = |name: &str| ENGINE_ATTRIBUTES.contains(&name);
        if gen.attrs.iter().all(|a| engine_reads(&a.name)) {
            return;
        }
        let locale = gen.attr_value("local").unwrap_or(&self.locale);
        let packs = self.packs.as_ref();
        if let Some(taken) = packs.and_then(|p| dynamic_params::taken(p, path, locale)) {
            self.judge_params(gen, path, &taken.declared, &taken.widths);
        }
    }

    fn judge_params(
        &mut self,
        gen: &Element,
        path: &str,
        declared: &[String],
        widths: &BTreeMap<String, usize>,
    ) {
        // A parameter the pack DOES accept, pinned to a value of the wrong width.
        //
        // The packs that carry a check digit compute it over a fixed layout, so a
        // wrong-width value does not shift the layout — it breaks it. Measured on
        // `usa.finance.aba_routing`, whose own `prefix` is 2 characters:
        // `prefix="12345"` aborted the run with `<at>: index 8 is out of range`,
        // naming no file, line or code, and `tail="678"` said nothing at all and
        // wrote a six-digit number that is not a routing number. `check` passed on
        // both. Only reported where the width is a FACT read off the pack's own body.
        // One pass in the order the attributes are written, as the reference reads them: a
        // width and a stranger on the same `<gen>` are reported top to bottom, not by kind.
        let written: Vec<(String, String)> = gen
            .attrs
            .iter()
            .map(|a| (a.name.clone(), a.value().to_string()))
            .collect();
        for (name, value) in written {
            // What the ENGINE reads off any template <gen>, or refuses on all of them under a rule
            // of its own, is no parameter of the pack's. Everything else has to be one the pack
            // declares.
            if ENGINE_ATTRIBUTES.contains(&name.as_str()) {
                continue;
            }
            let at = gen.at(&name);
            if declared.contains(&name) {
                let Some(&want) = widths.get(name.as_str()) else {
                    continue;
                };
                let got = value.chars().count();
                if got != want {
                    self.error(
                        "TDC276",
                        format!(
                            "\"{name}\" is pinned to {got} characters, and \"{path}\" builds \
                             its value around a {name}= of exactly {want}"
                        ),
                        &format!(
                            "A pinned parameter replaces the pack's own value, and this pack \
                             has a fixed layout — a check digit is computed over the whole of \
                             it. Use a {name}= of {want} characters, or drop it and let the pack \
                             draw its own."
                        ),
                        at,
                    );
                }
                continue;
            }
            let hint = if declared.is_empty() {
                format!(
                    "This generator takes no parameters — it produces a fixed shape. \
                     Value passed: \"{value}\"."
                )
            } else {
                let names: Vec<&str> = declared.iter().map(String::as_str).collect();
                format!("Parameters of this generator: {}.", candidates(&names))
            };
            let near = crate::errors::closest_match(&name, declared);
            self.error_near(
                "TDC072",
                format!("\"{name}\" is not a parameter of \"{path}\" — it would be ignored"),
                &hint,
                at,
                &near,
            );
        }
    }

    fn ignored(&mut self, gen: &Element, name: &str, why: &str) {
        let known: Vec<String> = tables::GEN_ATTRS.iter().map(|a| (*a).to_string()).collect();
        self.ignored_among(gen, name, why, &known);
    }

    /// The same, with the near name looked for among `candidates`.
    fn ignored_among(&mut self, gen: &Element, name: &str, why: &str, candidates: &[String]) {
        // No near name when the attribute has a sentence of its OWN: `count=` is not a
        // misspelling of anything, and offering `case` beside an explanation of where count=
        // belongs is two answers to one question.
        let (near, why) = match misplaced("gen", name) {
            Some(sentence) => (String::new(), sentence),
            None => (crate::errors::closest_match(name, candidates), why),
        };
        self.error_near(
            "TDC015",
            format!("<gen> has no \"{name}\" attribute"),
            why,
            gen.at(name),
            if near == name { "" } else { &near },
        );
    }

    fn check_required_value(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        let value = attrs.get("value").map(String::as_str);
        let missing = blank(value);
        match gen_type {
            Some("text") => {
                if missing {
                    self.error(
                        "TDC050",
                        "<gen type=\"text\"> requires a \"value\" attribute".to_string(),
                        "Provide comma-separated values, e.g. value=\"Male,Female\".",
                        gen.pos,
                    );
                    return;
                }
                // Split exactly as the generator does: `value="a,,b"` really is three options.
                if let Some(percent) = attrs.get("percent") {
                    let raw = value.unwrap_or("");
                    self.check_percent_mask(
                        percent,
                        split_count(raw),
                        ["TDC051", "TDC052", "TDC053"],
                        gen.at("percent"),
                    );
                    if percent_mask::expand(percent, split_count(raw)).is_ok() {
                        self.warn_inferred_zeros(percent, raw, gen.at("percent"));
                    }
                }
            }
            Some("file") => {
                if blank(attrs.get("src")) {
                    self.error(
                        "TDC060",
                        "<gen type=\"file\"> requires a \"src\" attribute".to_string(),
                        "Provide the path to a UTF-8 text file with one value per line.",
                        gen.pos,
                    );
                }
                let has_row = attrs.get("row").is_some_and(|r| !r.trimmed().is_empty());
                if has_row && blank(attrs.get("column")) {
                    self.error(
                        "TDC064",
                        "row-linked file generators require a CSV \"column\" attribute".to_string(),
                        "Use column=\"name\" or column=\"2\" together with row=\"sharedKey\".",
                        gen.at("row"),
                    );
                }
            }
            Some("template") => {
                if missing {
                    self.error(
                        "TDC070",
                        "<gen type=\"template\"> requires a \"value\" attribute".to_string(),
                        &format!(
                            "Use a known template path, e.g. {}.",
                            candidates_max(&template_paths::CANONICAL, 3)
                        ),
                        gen.pos,
                    );
                    self.template_unresolved = true;
                    return;
                }
                // An address that names a field is not known until the row is, so
                // there is nothing to look up here but the columns it is made of and what its
                // packs take.
                let value = value.expect("checked above");
                if value.contains("${{") {
                    self.check_address_names(gen, value);
                    self.check_dynamic_params(gen, value);
                    self.template_unresolved = true;
                    return;
                }
                // Both as written: ` de ` names no folder, and the run would look for one.
                let path = value;
                if template_paths::BUILTIN.contains(&path) {
                    return;
                }
                let Some(packs) = &self.packs else {
                    return;
                };
                // `local=` on the <gen> picks the pack, so it decides which locale this
                // check asks about. Reading only the env locale validated a DIFFERENT
                // config than the one that would run: `local="zh"` on a path zh does not
                // ship passed `check`, and the run then died with a raw "unknown template
                // path" from inside the pack reader.
                let locale = gen.attr_value("local").unwrap_or(&self.locale).to_string();
                // The address resolves; whether the file behind it is usable, and every pack that
                // file draws from, is a separate question, and one worth answering now. A pack a
                // user wrote themselves is exactly the kind that is malformed, and finding out on
                // the first row wastes the run.
                if packs.exists(path, &locale) {
                    if let Some(fault) = packs.fault(path, &locale, &self.locale) {
                        self.error("TDC170", fault, "", gen.at("value"));
                        self.template_unresolved = true;
                    }
                    return;
                }
                let addresses = packs.address_list();
                // Known when the canonical shapes hold it, a pack holds it exactly, or some
                // locale or country ships it under its own name.
                let shipped = |address: &String| {
                    address
                        .find('.')
                        .is_some_and(|dot| dot > 0 && &address[dot + 1..] == path)
                };
                let known = template_paths::CANONICAL.contains(&path)
                    || addresses.iter().any(|a| a == path)
                    || addresses.iter().any(shipped);
                if !known {
                    let addresses = addresses.to_vec();
                    self.unknown_template_path(gen, value, path, &addresses);
                    self.template_unresolved = true;
                    return;
                }
                // The path is real and only missing DATA for this locale. Said as its own code
                // because "unknown template path" reads as a typo and sends the reader hunting
                // for one that is not there. A variant inherits from its base language at
                // render time, so what the run will serve is accepted.
                let havers = locales_having(packs, path);
                let served = crate::packs::locale_steps(&locale)
                    .iter()
                    .any(|step| havers.contains(step));
                if !havers.is_empty() && !addresses.iter().any(|a| a == path) && !served {
                    let listed: Vec<&str> = havers.iter().map(String::as_str).collect();
                    self.error(
                        "TDC217",
                        format!("template path \"{value}\" has no data for locale \"{locale}\""),
                        &format!(
                            "It exists in: {}. Set local=\"…\" on this <gen> or on <env>, or \
                             choose a path your locale ships.",
                            candidates(&listed)
                        ),
                        gen.at("value"),
                    );
                }
            }
            Some("regex") => {
                if missing {
                    self.error(
                        "TDC095",
                        "<gen type=\"regex\"> requires a \"value\" attribute".to_string(),
                        "Provide a finite regex pattern, e.g. value=\"[A-Z]{2}[0-9]{6}\".",
                        gen.pos,
                    );
                }
            }
            Some("advanced_regex") => {
                if missing {
                    self.error(
                        "TDC128",
                        "<gen type=\"advanced_regex\"> requires a \"value\" attribute".to_string(),
                        "Provide a finite advanced regex pattern, e.g. value=\"(?%{70:RU;30:US})-[0-9]{6}\".",
                        gen.pos,
                    );
                }
            }
            // Nothing else has a single required attribute.
            _ => {}
        }
    }

    /// Every column an expression-valued distribution parameter names must be declared
    /// ABOVE it.
    ///
    /// The same rule `formula`, `running` and `of=` follow, and for a sharper reason than
    /// a typo: a FORWARD reference makes the two engines disagree — the streaming registry
    /// answers it and the in-memory one does not — so one config would mean two datasets.
    /// TDC240 is shared with them on purpose; it is the same complaint about the same
    /// thing.
    fn check_param_names(&mut self, gen: &Element, param: &str, source: &str, place: &str) {
        // The little language itself. The name loop below is about which COLUMNS a parameter
        // reads and says nothing about whether the expression is one the evaluator can run.
        let article = if param.starts_with(['a', 'e', 'i', 'o', 'u']) {
            "an"
        } else {
            "a"
        };
        let kind = if param == "expr" {
            "expression"
        } else {
            "parameter"
        };
        self.check_expression_at(source, gen.at(param), &format!("{param}= {kind}"), article);

        let Ok(parsed) = expr::parse(source) else {
            return; // Not an expression at all — TDC089 reports it.
        };
        // `prev(RR, 700)` may name THIS column, and only there. Referring to your own
        // column in an ordinary formula is meaningless — the value being computed is the
        // one you are asking for — which is what the rule below refuses. Reading your own
        // PREVIOUS row is the opposite: a random walk, a Markov chain, an autoregression,
        // and the whole reason `mode="sequential"` exists.
        let mut own_prev = BTreeSet::new();
        collect_prev_targets(&parsed, &mut own_prev);
        // Inside a branch or a record TDC295 has the whole story, whatever the mode.
        if param == "expr" && !self.sequential && place == "sequence" && calls_prev(&parsed) {
            self.error(
                "TDC331",
                expr::evaluate::PREV_NEEDS_ORDER.to_string(),
                "",
                gen.at(param),
            );
        }
        let declared = self.declared_above_listing();
        let visible = VisibleNames {
            declared: &declared,
            records: &self.name_facts.valueless_names,
            finite_values: &self.name_facts.finite_values,
        };
        let site = expr_reads::Site {
            attribute: param,
            at: gen.at(param),
        };
        let reads = expr_reads::reads_of(&parsed);
        let mut found = Vec::new();
        let mut reported = BTreeSet::new();
        for read in &reads.names {
            let name = read.root();
            if is_row_builtin(name)
                || (self.current_sequence.as_deref() == Some(name) && own_prev.contains(name))
            {
                continue;
            }
            match expr_reads::judge(read, &visible, site) {
                Verdict::Settled => continue,
                Verdict::Refused(complaint) => {
                    found.push(complaint);
                    continue;
                }
                Verdict::Open => {}
            }
            if declared.iter().any(|d| d == name) || !reported.insert(name.to_string()) {
                continue;
            }
            let hint = if !declared.is_empty() {
                Self::declared_above_note(&declared)
            } else if param == "expr" {
                // The sentence follows what this attribute IS. `expr=` is the formula itself,
                // and calling it "a parameter" described something else entirely — the note is
                // the half a reader acts on, so it has to be about the thing in front of them.
                "A formula is computed from columns that already exist, so the columns it reads \
                 have to come first."
                    .to_string()
            } else {
                "A parameter reads columns that already exist, so the columns it reads have to \
                 come first."
                    .to_string()
            };
            found.push(
                Diagnostic::error(
                    "TDC240",
                    format!("\"{name}\" in {param}= is not a sequence declared above this one"),
                    &hint,
                    gen.at(param),
                )
                .suggesting(crate::errors::did_you_mean(
                    &crate::errors::closest_match(name, &declared),
                )),
            );
        }
        found.extend(
            reads
                .words
                .iter()
                .filter_map(|word| expr_reads::judge_word(word, &visible, site)),
        );
        self.diagnostics.extend(found);
    }

    /// The number generator's own parsers decide what is valid.
    ///
    /// A validator with its own idea of a valid range drifts from the generator
    /// that reads it, and then a config passes the check and fails at run time —
    /// the worst of both.
    fn check_number(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("number") {
            return;
        }

        if attrs
            .get("distribution")
            .is_some_and(|d| !d.trimmed().is_empty())
        {
            for key in [
                "value",
                "percent",
                "length",
                "first_zero",
                "include",
                "exclude",
            ] {
                if attrs.contains_key(key) {
                    self.error(
                        "TDC088",
                        format!(
                            "<gen type=\"number\" distribution=\"...\"> cannot be combined with \
                             \"{key}\""
                        ),
                        &format!(
                            "A distribution replaces the range/percent. Remove \"{key}\", or drop \
                             \"distribution\" to use a range."
                        ),
                        gen.at(key),
                    );
                }
            }
            // `rate=` beside a normal shapes nothing: it is the exponential's.
            let asked = attrs.get("distribution").map_or("", String::as_str);
            for attr in &gen.attrs {
                let key = attr.name.as_str();
                if !tables::DISTRIBUTION_PARAMS.contains(&key)
                    || distribution::reads_param(asked, key)
                {
                    continue;
                }
                self.error(
                    "TDC089",
                    format!("\"{key}\" is not a parameter of distribution=\"{asked}\""),
                    &distribution::hint(asked),
                    gen.at(key),
                );
            }
            // A parameter written as an EXPRESSION is resolved per row against the other
            // columns, so its VALUE is not knowable here. Stand a plausible number in its
            // place and check everything else — the distribution's name, the parameters
            // it requires, the attributes it refuses — so writing `lambda="Traffic * 0.5"`
            // does not buy silence about the rest of the generator.
            //
            // `1` is the stand-in because every parameter of every distribution accepts
            // it: the positive ones are happy, the unbounded ones do not care. A parameter
            // that resolves to something the distribution rejects — a negative `sd` — is
            // caught by the run, where the value finally exists, with this same message.
            let dynamic = dist_params::expression_params(attrs);
            for name in &dynamic {
                self.check_param_names(
                    gen,
                    name,
                    attrs.get(*name).map_or("", String::as_str),
                    "sequence",
                );
            }
            let mut for_check = attrs.clone();
            for name in &dynamic {
                for_check.insert((*name).to_string(), "1".to_string());
            }
            // The distribution's own parameters: a shape nobody can draw from is
            // an error before the run, not a surprise on the first row.
            if let Err(e) = distribution::parse(&for_check) {
                self.error(
                    "TDC089",
                    e.message().to_string(),
                    &distribution::hint(attrs.get("distribution").map_or("", String::as_str)),
                    gen.at("distribution"),
                );
            }
            return;
        }

        if attrs.contains_key("value") {
            self.check_decimals_attr(gen, attrs);
        }

        // A blank value= is a written attribute, not an absent one. Skipping it here let the
        // generator fall back to its default range and invent numbers for a config that had
        // named none: value="" produced 4 2 8 while the reference refused the same file.
        // Nothing else about a range that does not read can be judged.
        let value = attrs.get("value").map(String::as_str);
        if let Some(value) = value {
            if number::parse_ranges(value).is_err() {
                self.error(
                    "TDC081",
                    format!("invalid number range \"{value}\""),
                    "Expected \"bit\", a single number like \"50\", a list like \"10,20,35\", a range \"MIN..MAX\", or a mix of those: \"0,10..20,99\".",
                    gen.at("value"),
                );
                return;
            }
        }

        let has_include = attrs
            .get("include")
            .is_some_and(|v| !v.trimmed().is_empty());
        let has_exclude = attrs
            .get("exclude")
            .is_some_and(|v| !v.trimmed().is_empty());
        if has_include || has_exclude {
            self.check_number_modifiers(gen, attrs, has_include, has_exclude);
        }

        if let Some(first_zero) = attrs.get("first_zero") {
            if first_zero != "true" && first_zero != "false" {
                self.error(
                    "TDC082",
                    format!("invalid first_zero \"{first_zero}\" — expected \"true\" or \"false\""),
                    "",
                    gen.at("first_zero"),
                );
            }
        }

        if let Some(length) = attrs.get("length") {
            if !is_valid_length(length) {
                self.error(
                    "TDC083",
                    format!(
                        "invalid length \"{length}\" — expected a positive integer, range, or \
                         comma-separated length groups"
                    ),
                    "Examples: length=\"10\", length=\"2-10\", length=\"2,10-12\".",
                    gen.at("length"),
                );
                return;
            }
        }
        self.check_decimals_reach_something(gen, attrs);
        self.check_first_zero_is_reachable(gen, attrs);

        // A number's percent mask shares its rows between length groups, so it is read
        // against them — and with none written, against nothing.
        if let Some(percent) = attrs.get("percent") {
            let groups = attrs
                .get("length")
                .and_then(|length| number::parse_length_choices(length).ok())
                .map_or(0, |choices| choices.len());
            if let Err(e) = percent_mask::expand(percent, groups) {
                let code = match e.kind {
                    percent_mask::MaskKind::Length => "TDC084",
                    percent_mask::MaskKind::Number => "TDC085",
                    _ => "TDC086",
                };
                let hint = if groups == 0 {
                    "Number percent currently applies to length groups, so provide \
                     length=\"A,B-C\" first."
                } else {
                    "Filled positions must be non-negative numbers. Empty positions split the \
                     remaining percent equally."
                };
                self.error(code, e.message, hint, gen.at("percent"));
            }
        }
    }

    /// `include=` / `exclude=` on a number: a pick from an explicit set of whole numbers.
    fn check_number_modifiers(
        &mut self,
        gen: &Element,
        attrs: &Attrs,
        has_include: bool,
        has_exclude: bool,
    ) {
        // A fractional value can never be in a set of whole numbers, so `decimals`
        // described a draw that is no longer happening. The engine dropped it and
        // emitted integers, and a config asking for 7.71 got 8 in silence.
        let decimals = attrs.get("decimals").map(|v| v.trimmed()).unwrap_or("");
        if !decimals.is_empty() && decimals != "0" {
            let which = if has_include && has_exclude {
                "include/exclude"
            } else if has_include {
                "include"
            } else {
                "exclude"
            };
            self.error(
                "TDC255",
                format!("decimals=\"{decimals}\" cannot be combined with {which}"),
                "include= and exclude= build a set of whole numbers and pick one uniformly, so \
                 there are no fractional values to round. Drop decimals=, or bound the range \
                 with value= instead of a set.",
                gen.at("decimals"),
            );
        }
        let value = attrs.get("value").map(|v| v.trimmed()).unwrap_or("");
        if value.is_empty() {
            self.error(
                "TDC087",
                "<gen type=\"number\"> include/exclude require a numeric range in \"value\""
                    .to_string(),
                "Add a range first, e.g. value=\"0..9\" exclude=\"3\".",
                gen.pos,
            );
            return;
        }
        let mut readable = true;
        for (key, written) in [("include", has_include), ("exclude", has_exclude)] {
            if !written {
                continue;
            }
            if let Err(e) = number::check_interval_list(&attrs[key], key) {
                self.error(
                    "TDC087",
                    e.message().to_string(),
                    "Use integers or ranges, e.g. exclude=\"3\" or exclude=\"3,7,40..60\".",
                    gen.at(key),
                );
                readable = false;
            }
        }
        if !readable {
            return;
        }
        let include = attrs.get("include").map_or("", String::as_str);
        let exclude = attrs.get("exclude").map_or("", String::as_str);
        if let Err(e) = number::check_allowed(value, include, exclude) {
            self.error(
                "TDC087",
                e.message().to_string(),
                "Make sure include/exclude do not remove every value from the range.",
                gen.pos,
            );
        }
    }

    /// `decimals=` only describes a draw that HAS a fractional part.
    ///
    /// Two shapes reached the generator and were dropped there:
    ///
    /// ```text
    /// <gen type="number" length="4" decimals="2"/>               -> 4566
    /// <gen type="number" value="1..9" length="3" decimals="2"/>  -> 3.78
    /// ```
    ///
    /// The first has no range, so the generator produces a digit STRING — an
    /// identifier — and there is nothing to round. The second has one, so
    /// `decimals` wins and `length` is discarded instead: a fractional value
    /// has no integer width to pad to.
    fn check_decimals_reach_something(&mut self, gen: &Element, attrs: &Attrs) {
        let decimals = attrs.get("decimals").map(|s| s.trimmed()).unwrap_or("");
        if decimals.is_empty() || decimals == "0" {
            return;
        }
        let value = attrs.get("value").map(|s| s.trimmed()).unwrap_or("");
        if value.is_empty() {
            self.error(
                "TDC277",
                format!(
                    "decimals=\"{decimals}\" has nothing to round — without value= this \
                     generator produces a digit string"
                ),
                "Give it a range to draw from: value=\"0..100\" decimals=\"2\". A number with \
                 only length= is an identifier of that many digits, and an identifier has no \
                 decimal places.",
                gen.at("decimals"),
            );
            return;
        }
        // A bit is one of two whole numbers. `decimals=` turned it into the range 0..1 without a
        // word, so a flag column came out holding 0.78 and 0.59.
        if value == "bit" {
            self.error(
                "TDC277",
                format!(
                    "decimals=\"{decimals}\" has nothing to round — value=\"bit\" is a 0 or a 1"
                ),
                "Drop decimals= to keep the flag. For a fraction between the two, name the range: \
                 value=\"0..1\" decimals=\"2\".",
                gen.at("decimals"),
            );
            return;
        }
        let length = attrs.get("length").map(|s| s.trimmed()).unwrap_or("");
        if !length.is_empty() {
            self.error(
                "TDC278",
                format!(
                    "length=\"{length}\" is not read beside decimals=\"{decimals}\" — a \
                     fractional value has no integer width to pad"
                ),
                "Keep one of them: decimals= for a fractional value over the range, or length= \
                 for a whole number padded to a fixed width.",
                gen.at("length"),
            );
        }
    }

    /// `first_zero="false"` the range can never satisfy.
    ///
    /// A drawn value is padded to `length` with zeros, so it avoids a leading
    /// one only by being wide enough on its own. When the range's largest value
    /// has fewer digits than the width, EVERY draw needs padding — and the
    /// generator answered by redrawing a hundred times and emitting the
    /// forbidden shape anyway.
    fn check_first_zero_is_reachable(&mut self, gen: &Element, attrs: &Attrs) {
        if attrs.get("first_zero").map(|s| s.trimmed()) != Some("false") {
            return;
        }
        let value = attrs
            .get("value")
            .map(|s| s.trimmed())
            .unwrap_or("")
            .to_string();
        let length = attrs.get("length").map(|s| s.trimmed()).unwrap_or("");
        if value.is_empty() || length.is_empty() {
            return;
        }
        // A malformed range or length is already reported above.
        let (Ok(choices), Ok(ranges)) = (
            crate::generators::number::parse_length_choices(length),
            crate::generators::number::parse_ranges(&value),
        ) else {
            return;
        };
        // Every value lies between the bounds, so none is printed wider than one of them. The sign
        // counts, as it does in `length`: -50 fills three characters.
        let mut widest = String::new();
        for bound in ranges.iter().flat_map(|r| [r.max, r.min]) {
            let text = bound.to_string();
            if text.len() > widest.len() {
                widest = text;
            }
        }
        // A value renders without a leading zero at width W only if it fills W on its own.
        let Some(width) = choices
            .iter()
            .flat_map(|c| c.min..=c.max)
            .filter_map(|w| usize::try_from(w).ok())
            .filter(|&w| w > 1 && widest.len() < w)
            .min()
        else {
            return;
        };
        // Written out digit by digit, and only while such a range exists: nineteen nines are past
        // the 64-bit bounds a range may have.
        let wider = if width > 18 {
            "Drop".to_string()
        } else {
            format!(
                "Widen the range — value=\"1{}..{}\" — or drop",
                "0".repeat(width - 1),
                "9".repeat(width)
            )
        };
        self.error(
            "TDC279",
            format!(
                "first_zero=\"false\" cannot be honoured — no value in \"{value}\" reaches \
                 {width} digits, so every draw has to be padded"
            ),
            &format!(
                "The widest value the range offers is {widest}. {wider} length=, or allow the zero."
            ),
            gen.at("first_zero"),
        );
    }

    fn check_regexes(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        let Some(value) = attrs.get("value").filter(|v| !v.trimmed().is_empty()) else {
            return;
        };
        let limit = match attrs.get("regex_max_length") {
            Some(own) if matches!(gen_type, Some("regex" | "advanced_regex")) => {
                match regex::parse_max_length(Some(own)) {
                    Ok(limit) => limit,
                    Err(e) => {
                        self.error(
                            "TDC096",
                            e.message().to_string(),
                            "Use a positive integer, e.g. regex_max_length=\"64\".",
                            gen.at("regex_max_length"),
                        );
                        return;
                    }
                }
            }
            _ => self.document_max_length,
        };

        if gen_type == Some("regex") {
            if let Err(e) = regex::compile(value, limit) {
                self.error(
                    "TDC097",
                    format!("invalid regex generator pattern: {}", e.message()),
                    "Use finite regex: bounded quantifiers such as {n} or {n,m}; unbounded *, +, and {n,} are rejected.",
                    gen.at("value"),
                );
            }
        } else if gen_type == Some("advanced_regex") {
            if let Err(e) = advanced_regex::compile(value, limit) {
                self.error(
                    "TDC130",
                    format!("invalid advanced_regex generator pattern: {}", e.message()),
                    "Use finite advanced regex. Weighted choice syntax is (?%{70:A;30:B}); branch percentages must sum to 100.",
                    gen.at("value"),
                );
            }
        }
    }

    fn check_symbol(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("symbol") {
            return;
        }
        let owned = format!(
            "Inline: value=\"[a-z]\" or value=\"कखगघ\". Named, e.g. \
             alphabet=\"cyrillic.ru.letters\". Known: {}.",
            candidates_max(&crate::unicode::names(), 8)
        );
        let hint = owned.as_str();

        let value = attrs.get("value").filter(|v| !v.is_empty());
        let alphabet = attrs.get("alphabet").filter(|a| !a.is_empty());

        let before = self.diagnostics.len();
        match (value, alphabet) {
            (Some(_), Some(_)) => self.error(
                "TDC098",
                "<gen type=\"symbol\"> accepts either \"value\" or \"alphabet\", not both"
                    .to_string(),
                // The SHORT sentence here: the reader has both spellings in front of them and needs to drop one, not a list of the sixteen named sets.
                "Use `value=\"[a-z]\"` for an inline set, or \
                 `alphabet=\"cyrillic.ru.letters\"` for a named one.",
                gen.at("value"),
            ),
            // Neither an inline set nor a named one: there is nothing to draw a
            // character from, and the generator would produce empty strings for
            // the whole run.
            (None, None) => self.error(
                "TDC098",
                "<gen type=\"symbol\"> requires a \"value\" (inline set) or \"alphabet\" (named)"
                    .to_string(),
                hint,
                gen.pos,
            ),
            (None, Some(name)) if unicode::chars(name).is_none() => self.error_near(
                "TDC099",
                format!("unknown alphabet \"{name}\""),
                &format!("Known alphabets: {}.", candidates(&unicode::names())),
                gen.at("alphabet"),
                &crate::errors::closest_match(
                    name,
                    &unicode::names()
                        .iter()
                        .map(|n| (*n).to_string())
                        .collect::<Vec<_>>(),
                ),
            ),
            (Some(set), None) => self.check_characters(gen, "value", Some(set), "", "abcd"),
            _ => {}
        }
        for (name, label) in [
            ("include", "symbol include: "),
            ("exclude", "symbol exclude: "),
        ] {
            self.check_characters(gen, name, attrs.get(name), label, "xyz");
        }
        // What is left to draw from, asked only of a generator nothing above has complained of.
        if self.diagnostics.len() == before {
            if let Err(e) = crate::generators::symbol::resolve_chars(attrs) {
                self.error(
                    "TDC099",
                    e.message().to_string(),
                    "Make sure include/exclude do not remove every character.",
                    gen.pos,
                );
            }
        }
        if let Err(e) =
            crate::generators::symbol::parse_length(attrs.get("length").map(String::as_str))
        {
            self.error(
                "TDC099",
                e.message().to_string(),
                "Use a positive integer length, e.g. length=\"8\".",
                gen.at("length"),
            );
        }
    }

    /// `value=`, `include=` and `exclude=` name a set of characters in one spelling.
    fn check_characters(
        &mut self,
        gen: &Element,
        name: &str,
        raw: Option<&String>,
        label: &str,
        example: &str,
    ) {
        let Some(raw) = raw.filter(|r| !r.is_empty()) else {
            return;
        };
        match unicode::char_set::parse(raw) {
            Ok(found) if found.is_empty() && name == "value" => self.error(
                "TDC099",
                format!("symbol value \"{raw}\" produces an empty character set"),
                "Provide at least one character, e.g. value=\"abc\" or value=\"[a-z]\".",
                gen.at(name),
            ),
            Ok(_) => {}
            Err(e) => self.error(
                "TDC099",
                format!("{label}{}", e.message()),
                &format!(
                    "Ranges look like \"[a-z]\"; literals are written directly, e.g. \"{example}\"."
                ),
                gen.at(name),
            ),
        }
    }

    /// `plus=` on a date that is not measured from anything.
    ///
    /// `plus=` belongs to the offset and nothing else reads it, so a lone `plus="3d"`
    /// was dropped in silence and the column came out as ordinary drawn dates. "Shift
    /// this column by three days" is the natural misreading of it — and this generator
    /// already refuses `step=` and `weekdays=` on a drawn date for exactly that reason.
    fn check_date_plus_without_of(&mut self, gen: &Element, attrs: &Attrs) {
        if attrs.get("plus").is_none() {
            return;
        }
        self.error(
            "TDC264",
            "<gen type=\"date\" plus=\"…\"> does not say what it is measured from".to_string(),
            "Add of=\"Name\" to measure from another date column — plus= is how far from it, \
             and on its own there is nothing to be far from. To move every drawn date, move \
             the range.",
            gen.at("plus"),
        );
    }

    /// `step=` on a walked date axis: what it may say, and that anything reads it.
    fn check_date_step(&mut self, gen: &Element, attrs: &Attrs) {
        let Some(raw) = attrs.get("step") else {
            return;
        };
        let raw = raw.trimmed();
        match date::calendar::parse_step(Some(raw)) {
            Err(reason) => {
                // The two failures read differently because they ARE different:
                // one is a spelling nobody meant, the other a step whose meaning
                // would depend on which half was applied first.
                let mixed = reason == date::calendar::StepError::Mixed;
                self.error(
                    "TDC247",
                    if mixed {
                        format!("step=\"{raw}\" mixes a calendar unit with a fixed one")
                    } else {
                        format!("step=\"{raw}\" is not a step this engine can walk")
                    },
                    &if mixed {
                        "A month is 28 to 31 days, so \"one month and fifteen days\" depends on \
                         which is applied first. Write one or the other: 45d, or 1mo."
                            .to_string()
                    } else {
                        format!(
                            "Write {}. A bare number means days, so step=\"2\" is every other day.",
                            date::calendar::STEP_SYNTAX
                        )
                    },
                    gen.at("step"),
                );
            }
            Ok(_) => {
                if attrs.get("order").map(|o| o.trimmed()) != Some("sequential") {
                    self.error(
                        "TDC248",
                        format!(
                            "step=\"{raw}\" has no order=\"sequential\" on the same <gen> — \
                             nothing walks the range"
                        ),
                        "Add order=\"sequential\" to walk the range one step at a time, or remove \
                         step= and let the dates be drawn at random.",
                        gen.at("step"),
                    );
                }
            }
        }
    }

    /// `weekdays="mon..fri"` — which weekdays a walked axis keeps.
    ///
    /// A FILTER, not a step: the spacing stops being even, since Friday to Monday
    /// is a three-day jump. That is why it is a separate attribute — one word for
    /// both operations would stop them being combinable, and "every 15 minutes,
    /// but only on working days" is exactly what gets asked for.
    fn check_date_weekdays(&mut self, gen: &Element, attrs: &Attrs) {
        let Some(raw) = attrs.get("weekdays") else {
            return;
        };
        let raw = raw.trimmed();
        if date::calendar::parse_weekdays(Some(raw)).is_none() {
            self.error(
                "TDC249",
                format!("unknown weekday in weekdays=\"{raw}\""),
                &format!(
                    "Names are {} — a span like \"mon..fri\" or a list like \"sun,wed\".",
                    date::calendar::weekday_names()
                ),
                gen.at("weekdays"),
            );
            return;
        }

        if attrs.get("order").map(|o| o.trimmed()) != Some("sequential") {
            self.error(
                "TDC248",
                format!(
                    "weekdays=\"{raw}\" has no order=\"sequential\" on the same <gen> — nothing \
                     walks the range"
                ),
                "Add order=\"sequential\" to walk the range and keep only these days, or remove \
                 weekdays= and let the dates be drawn at random.",
                gen.at("weekdays"),
            );
            return;
        }

        if let Ok(step) = date::calendar::parse_step(attrs.get("step").map(String::as_str)) {
            if date::calendar::fixes_weekday(step) {
                // Two different reasons wear one code, and they must not wear one
                // sentence.
                //
                // A whole number of weeks really does land on the same weekday every
                // time, so the filter matches every row or none. Measured on the STEP
                // rather than on its spelling, so `14d` is caught as surely as `2w`.
                //
                // A CALENDAR step does not: 15 January 2026 is a Thursday, 15 February
                // a Sunday, 15 March a Sunday, 15 April a Wednesday. The combination is
                // still refused — a month holds a different number of days each time —
                // but for its own reason.
                let written = attrs.get("step").map(|v| v.trimmed()).unwrap_or("");
                let whole_weeks = step.months == 0;
                self.error(
                    "TDC250",
                    if whole_weeks {
                        format!(
                            "weekdays=\"{raw}\" cannot narrow step=\"{written}\" — that step \
                             already fixes the weekday"
                        )
                    } else {
                        format!(
                            "weekdays=\"{raw}\" cannot narrow step=\"{written}\" — a calendar \
                             step is not measured in days"
                        )
                    },
                    if whole_weeks {
                        "A whole number of weeks lands on the same weekday every time, so this \
                         would match every row or none. Use a step that is not a multiple of a \
                         week, or drop weekdays=."
                    } else {
                        "A month and a year hold a different number of days each time, so which \
                         rows survive the filter follows the calendar rather than anything \
                         written here. Use a step measured in days or hours, or drop weekdays=."
                    },
                    gen.at("weekdays"),
                );
                return;
            }
        }

        if walks_no_such_day(attrs) {
            self.error(
                "TDC250",
                date::gen::no_day_kept(raw),
                date::gen::NO_DAY_KEPT_HINT,
                gen.at("weekdays"),
            );
        }
    }

    /// `repeat=` together with `order="sequential"`.
    ///
    /// A FIXED repeat is a feature and lives in the engines: the row's N values
    /// walk the source, element k of row r taking source index `r * N + k`. At
    /// `repeat="1"` that is exactly what `order="sequential"` alone has always
    /// done, which is what makes it the right generalisation.
    ///
    /// A RANGED repeat stays refused, and the reason is the stride. A walk
    /// advances by a fixed number of values per row; a row whose length is
    /// decided by the length quota has no such number. A walked DATE stays
    /// refused too: it carries an instant beside its text, and a row holding
    /// several dates has no single one to give `of=` and `plus=`.
    fn check_sequential_repeat(&mut self, gen: &Element, attrs: &Attrs) {
        if attrs.get("order").map(|v| v.trimmed()) != Some("sequential") {
            return;
        }
        let Some(repeat) = attrs.get("repeat").map(|v| v.trimmed().to_string()) else {
            return;
        };
        if repeat.is_empty() {
            return;
        }
        // Point at `repeat=`: a walked column is what the author asked for and
        // can keep, and it is the repeat that has to become a number.
        if attrs.get("type").map(|v| v.trimmed()) == Some("date") {
            self.error(
                "TDC254",
                format!(
                    "repeat=\"{repeat}\" cannot be combined with order=\"sequential\" on a date"
                ),
                "A walked date carries an instant beside its text, and a row holding several \
                 dates has no single one to give of= and plus=. Walk the dates one per row, or \
                 repeat a <gen type=\"text\"> list.",
                gen.at("repeat"),
            );
            return;
        }
        if repeat.contains("..") {
            self.error(
                "TDC254",
                format!("repeat=\"{repeat}\" cannot be combined with order=\"sequential\""),
                "A walk advances by a fixed number of values per row, and a row whose length \
                 comes from the length quota has no such number — row 5 would start wherever \
                 rows 0 to 4 happened to leave off. Give repeat= one number for a walked list, \
                 or drop order=\"sequential\" for a fan-out of drawn values.",
                gen.at("repeat"),
            );
            return;
        }
        // `distinct` draws without replacement, and a walked row draws nothing:
        // its values are decided by its position. Honouring both is not
        // possible, and silently ignoring one is how a config comes to claim
        // something it never had.
        if attrs
            .get("distinct")
            .map(|v| v.trimmed().to_ascii_lowercase())
            .as_deref()
            == Some("true")
        {
            self.error(
                "TDC307",
                "distinct=\"true\" cannot be combined with order=\"sequential\"".to_string(),
                "A walked row draws nothing — its values are decided by its position — so there \
                 is no draw for distinct= to make without replacement. Remove distinct=, or \
                 remove order=\"sequential\" so the row draws its values.",
                gen.at("distinct"),
            );
        }
    }

    /// `decimals=` on a `number` range or a `timeseries`: a whole number from 0 to 10.
    ///
    /// Until this check a range's `decimals="17"` stopped the run in three
    /// implementations and printed here — `6.93276863731443840`, the binary tail of a
    /// double — and a timeseries took any count. `formula` (TDC294), `stat` (TDC262) and
    /// a distribution (TDC089) already refused it.
    fn check_decimals_attr(&mut self, gen: &Element, attrs: &Attrs) {
        let Some(raw) = attrs.get("decimals").map(|v| v.trimmed().to_string()) else {
            return;
        };
        if raw.is_empty() {
            return;
        }
        let whole = !raw.is_empty() && raw.chars().all(|c| c.is_ascii_digit());
        if whole && raw.parse::<u32>().is_ok_and(|n| n <= 10) {
            return;
        }
        self.error(
            "TDC316",
            format!("decimals=\"{raw}\" is not a whole number from 0 to 10"),
            "decimals= is how many digits follow the point. Past ten they are the binary tail of \
             a double, not data — and two implementations print that tail differently.",
            gen.at("decimals"),
        );
    }

    /// `peak_at=` — which row the seasonal wave is highest on.
    ///
    /// A wave is `amplitude·cos(2π·(i − peak)/period)`, so `peak_at` names the
    /// row it peaks on. Without it the peak sits a quarter period in, which is
    /// where a plain sine already peaked — and for a year of daily rows that is
    /// early April, the one season nobody means by "warmer in summer".
    ///
    /// It is a ROW, not a shift: 181 of 365 is the first of July, the first row
    /// being 0, and `period` is already counted in rows.
    fn check_timeseries(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("timeseries") {
            return;
        }
        let periods = wave_entries(attrs.get("period"));
        let amplitudes = wave_entries(attrs.get("amplitude"));
        let peaks = wave_entries(attrs.get("peak_at"));

        self.check_levels(gen, attrs);
        self.check_decimals_attr(gen, attrs);
        self.check_noise_correlation(gen, attrs);
        self.check_wave_lists(gen, &periods, &amplitudes, &peaks);

        let Some(raw) = attrs.get("peak_at").map(|v| v.trimmed().to_string()) else {
            return;
        };

        if peaks.is_empty() || !all_numbers(&peaks) {
            self.error(
                "TDC252",
                format!("peak_at=\"{raw}\" is not a number"),
                "peak_at is the row the seasonal wave peaks on, in the same rows as period= \
                 and counted from 0 — peak_at=\"181\" over period=\"365\" puts the peak at the \
                 first of July. One entry per period=, so period=\"7,365\" takes \
                 peak_at=\"5,181\".",
                gen.at("peak_at"),
            );
            return;
        }

        // A wave needs a length before it can have a highest point. Without
        // `period` there is no wave at all, so `peak_at` would be read by nobody.
        if periods.is_empty()
            || !all_numbers(&periods)
            || periods
                .iter()
                .any(|p| p.parse::<f64>().map(|n| n <= 0.0).unwrap_or(true))
        {
            self.error(
                "TDC253",
                format!(
                    "peak_at=\"{raw}\" has no period= on the same <gen> — there is no wave to \
                     place a peak on"
                ),
                "Add period= (the length of one season, in rows), or remove peak_at=.",
                gen.at("peak_at"),
            );
        }
    }

    /// The three seasonal lists have to line up, and every period has to be a length.
    ///
    /// Both used to be accepted and then half-read: `period="7,365" amplitude="120"` gave the
    /// yearly wave an amplitude of zero — a config asking for two seasons and getting one, with
    /// nothing said. A `0` among several periods is the same shape: on its own `period="0"`
    /// means "no wave", which is a sensible thing to write, but in a list it is a wave with no
    /// length beside waves that have one.
    fn check_wave_lists(
        &mut self,
        gen: &Element,
        periods: &[String],
        amplitudes: &[String],
        peaks: &[String],
    ) {
        if periods.is_empty() || !all_numbers(periods) {
            return;
        }

        if periods.len() > 1
            && periods
                .iter()
                .any(|p| p.parse::<f64>().map(|n| n <= 0.0).unwrap_or(false))
        {
            self.error(
                "TDC304",
                format!(
                    "period=\"{}\" lists a season with no length — every period in a list must \
                     be above zero",
                    periods.join(",")
                ),
                "period=\"0\" on its own means \"no seasonal wave\". Among several it is a wave \
                 nothing can be drawn from: drop the entry, and its amplitude= with it.",
                gen.at("period"),
            );
        }

        // One amplitude for several periods is the shorthand for waves of equal height, and is
        // kept: it reads exactly as it looks. Any other mismatch does not.
        for (name, entries) in [("amplitude", amplitudes), ("peak_at", peaks)] {
            if entries.is_empty()
                || (name == "amplitude" && entries.len() == 1)
                || entries.len() == periods.len()
            {
                continue;
            }
            let hint = if name == "amplitude" {
                "One amplitude per period — period=\"7,365\" amplitude=\"120,400\" — or a single \
                 amplitude for waves of equal height."
            } else {
                "One peak_at per period: period=\"7,365\" peak_at=\"5,181\"."
            };
            self.error(
                "TDC304",
                format!(
                    "{name}=\"{}\" has {} entries and period= has {} — they describe the same \
                     waves",
                    entries.join(","),
                    entries.len(),
                    periods.len()
                ),
                hint,
                gen.at(name),
            );
        }
    }

    /// `noise_correlation=` — how much of one row's noise carries into the next.
    ///
    /// At 1 the noise would stop being noise and become a random walk with no level to return
    /// to; at more than 1 it grows without bound. Both are refused rather than clamped, because
    /// a config asking for either meant something else.
    fn check_noise_correlation(&mut self, gen: &Element, attrs: &Attrs) {
        let Some(raw) = attrs
            .get("noise_correlation")
            .map(|v| v.trimmed().to_string())
        else {
            return;
        };
        let value = raw.parse::<f64>();
        let bad = match &value {
            Ok(n) => !(n.abs() < 1.0),
            Err(_) => true,
        };
        if bad {
            self.error(
                "TDC305",
                format!("noise_correlation=\"{raw}\" must be a number between -1 and 1"),
                "It is how much of one row\u{2019}s noise carries into the next: 0 is \
                 independent noise, 0.8 is strongly correlated. At 1 the series would wander \
                 off and never come back.",
                gen.at("noise_correlation"),
            );
            return;
        }

        // Correlation of WHAT, when there is nothing to correlate. `noise="0"` and no `noise=`
        // at all both leave this attribute deciding nothing.
        let noise = attrs.get("noise").map(|s| s.trimmed()).unwrap_or("");
        let silent = noise.is_empty() || noise.parse::<f64>().map(|n| n == 0.0).unwrap_or(false);
        if value.unwrap_or(0.0) != 0.0 && silent {
            self.error(
                "TDC305",
                "noise_correlation= without noise= — there is no noise to correlate".to_string(),
                "Add noise=\"p\" (the strength of the jitter), or remove noise_correlation=.",
                gen.at("noise_correlation"),
            );
        }
    }

    fn check_date(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("date") {
            return;
        }
        self.check_env_locale_has_dates(gen, attrs);
        // `of=` makes this an OFFSET rather than a draw: a different set of
        // attributes configures it, and a different set of mistakes is possible.
        // Its own checks REPLACE the ones below rather than joining them —
        // everything here is about how a draw is bounded, so it would be a second
        // complaint about the same attribute, naming a rule that no longer
        // applies to it.
        if !attrs
            .get("of")
            .map(|s| s.trimmed())
            .unwrap_or("")
            .is_empty()
        {
            self.check_date_offset(gen, attrs);
            return;
        }
        self.check_date_common_attrs(gen, attrs);
        self.check_date_plus_without_of(gen, attrs);
        self.check_date_step(gen, attrs);
        self.check_date_weekdays(gen, attrs);

        // `from=` alone is an OPEN axis when the range is WALKED: the end of such
        // an axis is start + count x step, a consequence rather than an input. On
        // a DRAWN date one end genuinely means nothing, and that is what this
        // refuses — and nothing about bounds that do not pair up can be judged.
        let walked = attrs.get("order").map(|o| o.trimmed()) == Some("sequential");
        let open_axis = walked && attrs.contains_key("from") && !attrs.contains_key("to");
        if !open_axis && attrs.contains_key("from") != attrs.contains_key("to") {
            self.error(
                "TDC150",
                "<gen type=\"date\"> requires both \"from\" and \"to\" when either is used"
                    .to_string(),
                "Use from=\"2020-01-01\" to=\"2025-12-31\" or value=\"2020-01-01..2025-12-31\".",
                gen.pos,
            );
            return;
        }

        self.check_one_date_spelling(gen, attrs);
        // A reversed range is judged only over dates that read: an unreadable one is the
        // complaint, and the order of two ends that do not parse is no second one.
        if !self.check_date_values(gen, attrs) {
            self.check_date_range_not_reversed(gen, attrs);
        }
    }

    /// `<env local="af">` with a date the run will render in ENGLISH.
    ///
    /// The same value is refused outright on `<gen type="date" local="af">`
    /// (TDC153) and was silently downgraded here. Refusing it on `<env local=>`
    /// would be wrong — a locale can be a perfectly good source of NAMES and
    /// still ship no month names, and refusing would forbid the Afrikaans name
    /// pack because Afrikaans dates are missing.
    ///
    /// So this warns, and only when the format actually reads the locale.
    /// `YYYY-MM-DD` is the same in every language and says nothing; a missing
    /// `format=` does, because the default `L` is a layout the locale chooses.
    /// Bracketed text is stripped first: `[LL]` is a literal, not a token.
    fn check_env_locale_has_dates(&mut self, gen: &Element, attrs: &Attrs) {
        if date::locales::is_known(&self.locale) {
            return;
        }
        if attrs.get("local").is_some() {
            return; // its own local= is TDC153's business
        }
        if let Some(format) = attrs.get("format").filter(|f| !f.trimmed().is_empty()) {
            let mut outside = String::new();
            let mut inside = false;
            for ch in format.chars() {
                match ch {
                    '[' => inside = true,
                    ']' => inside = false,
                    c if !inside => outside.push(c),
                    _ => {}
                }
            }
            let reads_locale = ["MMMM", "MMM", "dddd", "ddd", "L"]
                .iter()
                .any(|t| outside.contains(t));
            if !reads_locale {
                return;
            }
        }
        let locale = self.locale.clone();
        if let Some(fault) = date::locales::fault_of(&locale) {
            self.error("TDC170", fault, "", gen.pos);
            return;
        }
        self.warn(
            "TDC272",
            format!(
                "locale \"{locale}\" ships no date translations, so this date renders in English"
            ),
            &format!(
                "Built-in date locales: {} \u{2014} and any locale whose data pack ships a \
                 DATE_LOCALE.json translates its dates too. Use format=\"YYYY-MM-DD\" \u{2014} \
                 or any format without month or weekday names \u{2014} to get the same text in \
                 every language, or accept the English month names.",
                candidates(&date::locales::NAMES)
            ),
            gen.pos,
        );
    }

    /// One spelling of the range, not two.
    ///
    /// `value=`, the `from`/`to` pair and `range=` are three ways to say the
    /// same thing, and the generator reads them in that order and stops.
    /// Writing two put one of them in the file and did nothing with the other,
    /// without a word:
    ///
    /// ```text
    /// value="2020-05-05" from="1990-01-01" to="1990-12-31"   ->  1990-05-11
    /// value="today" from="1990-01-01" to="1990-12-31"        ->  2026-08-08
    /// ```
    fn check_one_date_spelling(&mut self, gen: &Element, attrs: &Attrs) {
        let mut spellings: Vec<&str> = Vec::new();
        if attrs.get("value").map(|v| !v.trimmed().is_empty()) == Some(true) {
            spellings.push("value=");
        }
        if attrs.get("from").is_some() || attrs.get("to").is_some() {
            spellings.push("from=/to=");
        }
        if attrs.get("range").is_some() {
            spellings.push("range=");
        }
        if spellings.len() < 2 {
            return;
        }
        let listed = format!(
            "{} and {}",
            spellings[..spellings.len() - 1].join(", "),
            spellings[spellings.len() - 1]
        );
        let count = if spellings.len() == 2 {
            "two spellings"
        } else {
            "three spellings"
        };
        self.error(
            "TDC280",
            format!(
                "<gen type=\"date\"> carries {listed} — they are {count} of the same range, and only the first is read"
            ),
            "Keep one: value=\"2020-01-01..2025-12-31\", or from=\"2020-01-01\" to=\"2025-12-31\", or range=\"2020-01-01..2025-12-31\". `value=\"today\"`, `\"now\"` and `\"birth\"` are spellings too, so they cannot carry a from/to either.",
            gen.pos,
        );
    }

    /// A range whose end is before its start, refused rather than swapped.
    ///
    /// The draw took `min` and `max` of the two ends, so `from="2020-01-01"
    /// to="2010-01-01"` produced perfectly plausible dates from the range the
    /// author did NOT write. The date page already states the rule for `plus=`:
    /// write the smaller bound first, and a typo is refused rather than quietly
    /// swapped.
    fn check_date_range_not_reversed(&mut self, gen: &Element, attrs: &Attrs) {
        let mut pairs: Vec<(String, String, &str)> = vec![(
            attrs
                .get("from")
                .map(|v| v.trimmed())
                .unwrap_or("")
                .to_string(),
            attrs
                .get("to")
                .map(|v| v.trimmed())
                .unwrap_or("")
                .to_string(),
            "to",
        )];
        let raw = attrs
            .get("range")
            .or_else(|| attrs.get("value"))
            .map(|v| v.trimmed())
            .unwrap_or("")
            .to_string();
        if let Some(dots) = raw.find("..") {
            if dots > 0 {
                let where_ = if attrs.get("range").is_some() {
                    "range"
                } else {
                    "value"
                };
                pairs.push((raw[..dots].to_string(), raw[dots + 2..].to_string(), where_));
            }
        }
        for (start_raw, end_raw, where_) in pairs {
            if start_raw.is_empty() || end_raw.is_empty() {
                continue;
            }
            // Already reported by the value checks above when unparseable.
            let (Ok(start), Ok(end)) = (
                date::parse::date_time(&start_raw),
                date::parse::date_time(&end_raw),
            ) else {
                continue;
            };
            if date::to_epoch_millis(start.value) <= date::to_epoch_millis(end.value) {
                continue;
            }
            let fixed = format!("\"{end_raw}\"..\"{start_raw}\"");
            self.reversed_range(gen.at(where_), &start_raw, &end_raw, &fixed);
        }
    }

    /// The one complaint about a range written backwards; `fixed` is the range the right way
    /// round.
    fn reversed_range(&mut self, at: Pos, start: &str, end: &str, fixed: &str) {
        self.error(
            "TDC281",
            format!("the range ends before it starts — \"{end}\" is earlier than \"{start}\""),
            &format!("Write the earlier bound first: {fixed}."),
            at,
        );
    }

    /// The dates themselves parse.
    ///
    /// Without this a `from="notadate"` reached the generator and failed there,
    /// which is a crash at render time instead of a diagnostic at validation
    /// time — and the reference reports it here.
    fn check_date_values(&mut self, gen: &Element, attrs: &Attrs) -> bool {
        let problem = date_values_problem(attrs);
        let found = problem.is_some();
        if let Some(message) = problem {
            // Whichever attribute the reader would look at first — the complaint
            // is about the span, and pointing at one of its two ends names only
            // half of it.
            self.error(
                "TDC151",
                message,
                "Examples: value=\"2020-01-01..2025-12-31\", value=\"birth\", value=\"today\", \
                 or value=\"now\".",
                gen.at(primary_date_attr(attrs)),
            );
        }
        found
    }

    /// The `format=` of a date column, checked the same way wherever a date is printed.
    ///
    /// A drawn date and a date measured from another (`of=`/`plus=`) both print
    /// through `format=`, and only the drawn one used to have it checked:
    /// `format="YYY"` on an offset printed `25Y` on every row and `check` called the
    /// file valid.
    fn check_date_format(&mut self, gen: &Element, attrs: &Attrs) {
        let Some(format) = attrs.get("format") else {
            return;
        };
        if format.trimmed().is_empty() {
            self.error(
                "TDC152",
                format!("format=\"{format}\" prints nothing"),
                TOKENS_HINT,
                gen.at("format"),
            );
            return;
        }
        if let Err(e) = date::format::check_format(format) {
            // An unclosed `[` is an error of its own: no token was meant, so none is proposed.
            let instead = date::format::unknown_token(format)
                .ok()
                .flatten()
                .and_then(|unknown| unknown.instead)
                .unwrap_or_default();
            self.error_near(
                "TDC152",
                e.message().to_string(),
                TOKENS_HINT,
                gen.at("format"),
                &instead,
            );
            return;
        }
        let Some(minutes) = date::format::minutes_without_clock(format) else {
            return;
        };
        self.diagnostics.push(
            Diagnostic::warning(
                "TDC310",
                format!(
                    "\"{minutes}\" in format=\"{format}\" is minutes, and nothing else here is a \
                     time of day"
                ),
                "A date without a time prints minutes as 00 on every row. The month is \"MM\" \
                 (or \"M\"); if the minutes are meant, put the hour beside them — HH:mm.",
                gen.at("format"),
            )
            .suggesting(format!(
                "did you mean \"{}\" (the month)?",
                minutes.to_uppercase()
            )),
        );
    }

    /// The attributes every date-shaped generator shares: how it is formatted,
    /// and how precise it is.
    ///
    /// Also reached from the pack templates `date.range` and `person.b_day`,
    /// which are dates wearing a different address and would otherwise skip these
    /// checks entirely.
    fn check_date_common_attrs(&mut self, gen: &Element, attrs: &Attrs) {
        self.check_date_format(gen, attrs);
        if let Some(local) = attrs.get("local") {
            if let Some(fault) = date::locales::fault_of(local) {
                self.error("TDC170", fault, "", gen.at("local"));
            } else if !date::locales::is_known(local) {
                let names: Vec<String> = date::locales::NAMES
                    .iter()
                    .map(|n| (*n).to_string())
                    .collect();
                self.error_near(
                    "TDC153",
                    format!("unknown date locale \"{local}\""),
                    &format!(
                        "Built-in date locales: {} — and any locale whose data pack ships a \
                         DATE_LOCALE.json is known once its packs are installed.",
                        candidates(&date::locales::NAMES)
                    ),
                    gen.at("local"),
                    &crate::errors::closest_match(local, &names),
                );
            }
        }
        if let Some(precision) = attrs.get("precision") {
            if let Err(e) = date::gen::parse_precision(Some(precision), date::gen::Precision::Day) {
                self.error("TDC154", e.message().to_string(), "", gen.at("precision"));
            }
        }
    }

    /// `date.range` and `person.b_day`: pack addresses that are date generators.
    ///
    /// They take the same attributes and can be wrong in the same ways, so they
    /// are checked the same way rather than passing through as ordinary template
    /// lookups.
    fn check_date_templates(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("template") || self.template_unresolved {
            return;
        }
        let path = attrs
            .get("value")
            .map(|v| v.trimmed().to_string())
            .unwrap_or_default();

        if path == "date.range" {
            let Some(range) = attrs.get("range") else {
                self.error(
                    "TDC072",
                    "<gen value=\"date.range\"> requires a \"range\" attribute".to_string(),
                    "Syntax: range=\"YYYY.MM.DD - YYYY.MM.DD\".",
                    gen.pos,
                );
                return;
            };
            match date::parse::legacy_range(range) {
                Ok(bounds) => {
                    self.check_date_common_attrs(gen, attrs);
                    let (start, end) = (bounds.start.value, bounds.end.value);
                    if date::to_epoch_millis(start) > date::to_epoch_millis(end) {
                        let (first, last) = range.split_once('-').unwrap_or((range, ""));
                        let (first, last) = (first.trimmed(), last.trimmed());
                        let fixed = format!("\"{last} - {first}\"");
                        self.reversed_range(gen.at("range"), first, last, &fixed);
                    }
                }
                Err(e) => self.error(
                    "TDC073",
                    e.message().to_string(),
                    "Expected two valid dates in \"YYYY.MM.DD - YYYY.MM.DD\" form.",
                    gen.at("range"),
                ),
            }
            return;
        }

        if path == "person.b_day" {
            self.check_date_common_attrs(gen, attrs);
            // oldest/youngest on a birth date: whole ages, and in that order.
            if let Err(e) = date::gen::check_birth_ages(attrs) {
                self.error(
                    "TDC151",
                    e.message().to_string(),
                    "",
                    gen.at(primary_date_attr(attrs)),
                );
            }
        }
    }

    /// `value=` and `step=` on a counter have to be numbers.
    fn check_counter(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if gen_type != Some("increment") && gen_type != Some("decrement") {
            return;
        }
        // The generator's own reading, so `check` and the run cannot disagree about what a number
        // is. Blank is not one: a start that names nothing used to count 0 1 2.
        let written = |name: &str| attrs.get(name).map(String::as_str);
        for fault in counter::faults(written("value"), written("step")) {
            self.error(
                "TDC090",
                fault.message,
                if fault.too_long {
                    "A counter counts in units of its last decimal place — the longer of value= \
                     and step= — and that number has to fit a signed 64-bit integer: \
                     9223372036854775807 for a whole counter, 92233720368547758.07 for one with \
                     two decimals."
                } else {
                    ""
                },
                gen.at(fault.attribute),
            );
        }
    }

    /// `accumulate=` needs a list, and its op is one of a short closed set.
    fn check_accumulate(&mut self, gen: &Element, attrs: &Attrs, repeats: bool) {
        if !attrs.contains_key("accumulate") {
            return;
        }
        if let Err(message) = accumulate::parse(attrs) {
            self.error(
                "TDC238",
                message,
                &format!(
                    "accumulate= keeps a running total across a repeat list. One of: {}.",
                    accumulate::OPS.join(", ")
                ),
                gen.at("accumulate"),
            );
        }
        // `type="running"` accumulates down a COLUMN, so it carries the same
        // word with no list in sight. Only the list flavour needs `repeat`.
        if !repeats && attrs.get("type").map(String::as_str) != Some("running") {
            self.error(
                "TDC237",
                "\"accumulate\" has no effect without \"repeat\"".to_string(),
                "accumulate= turns the values of a repeat list into a running total, so there \
                 has to be a list. Add repeat=\"N\", or drop accumulate=.",
                gen.at("accumulate"),
            );
        }
    }

    /// `repeat=` and the attributes that only mean something beside it, in the reference's
    /// order. What decides "beside a repeat" is that the attribute is WRITTEN: a malformed
    /// `repeat=` is TDC195, and the list it was meant to be still makes `accumulate=`,
    /// `distinct=` and `separator=` sensible.
    fn check_repeat(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        let written = attrs.contains_key("repeat");
        // The op is checked whether or not `repeat` is there: a misspelling is worth naming
        // even on a config that has a second problem.
        self.check_accumulate(gen, attrs, written);
        self.check_distinct(gen, attrs, written, gen_type);

        if !written {
            // A separator with nothing to separate is a request that silently does nothing.
            if attrs.contains_key("separator") {
                self.error(
                    "TDC198",
                    "\"separator\" has no effect without \"repeat\"".to_string(),
                    "separator joins the values a repeating gen produces. Add repeat=\"N\" or \
                     repeat=\"A..B\".",
                    gen.at("separator"),
                );
            }
            // The same about `lengths=`: it shapes how many values a row gets, and without a
            // repeat every row gets one.
            if attrs.contains_key("lengths") {
                self.error(
                    "TDC198",
                    "\"lengths\" has no effect without \"repeat\"".to_string(),
                    "lengths gives the share of rows that get each possible length, so it needs \
                     a range to shape: repeat=\"0..5\" lengths=\"40,25,15,10,7,3\".",
                    gen.at("lengths"),
                );
            }
            return;
        }

        if let Err(e) = repeat::parse(attrs) {
            self.error(
                "TDC195",
                e.message().to_string(),
                "Use repeat=\"3\" for a fixed count or repeat=\"1..5\" for a range (0 to 64).",
                gen.at("repeat"),
            );
            return;
        }
        if let Some(reason) = repeat_unsupported_reason(gen_type) {
            self.error(
                "TDC204",
                format!(
                    "\"repeat\" is not supported on <gen type=\"{}\"> — {reason}",
                    gen_type.unwrap_or("")
                ),
                "Only increment, decrement, timeseries and pattern refuse it, and all four for the same reason: their value is decided by the row index, which a list of unknown length leaves undecided. Every other generator repeats, text included.",
                gen.at("repeat"),
            );
        }
    }

    /// `distinct="true"` — the row's values are drawn without replacement.
    ///
    /// Four refusals, and each one is a proof rather than a guess. They exist because the
    /// alternative in every case is a config that says something and silently gets
    /// something else.
    fn check_distinct(
        &mut self,
        gen: &Element,
        attrs: &Attrs,
        repeats: bool,
        gen_type: Option<&str>,
    ) {
        let Some(raw) = attrs.get("distinct") else {
            return;
        };
        let known = |word: &str| matches!(word.trimmed(), "true" | "false");
        if !self.check_boolean_attr(gen, "distinct", known) || raw.trimmed() == "false" {
            return;
        }

        // One value cannot repeat itself, so the attribute would be read and then do
        // nothing — the accepted-and-ignored failure this project keeps closing.
        if !repeats {
            self.error(
                "TDC290",
                "\"distinct\" has no effect without \"repeat\"".to_string(),
                "distinct= stops one cell holding the same value twice, so there has to be a \
                 list. Add repeat=\"N\" or repeat=\"A..B\", or drop distinct=.",
                gen.at("distinct"),
            );
            return;
        }

        // `percent` is an EXACT quota over the whole run; `distinct` is a guarantee inside
        // one row. Holding both would cost either streaming or the randomness of the
        // sample, so the pair is refused.
        if attrs.contains_key("percent") {
            self.error(
                "TDC291",
                "\"percent\" and \"distinct\" cannot both be on one <gen>".to_string(),
                "percent= promises exact proportions across the whole run; distinct= trades \
                 that promise away for a guarantee inside each row, so the two cannot both \
                 hold. Drop one — or put the proportions on a <mix> or <switch> outside, with \
                 repeat= on the <gen> inside.",
                gen.at("percent"),
            );
        }

        // The pool is only knowable up front for the types that carry it in the config.
        // Where it is not — a pack file, a regex — the same refusal fires at run time.
        let Some(pool) = distinct_pool_size(gen_type, attrs) else {
            return;
        };
        let Ok(Some(spec)) = repeat::parse(attrs) else {
            return; // A malformed repeat= is already reported as TDC195.
        };
        let longest = spec.max as usize;
        if longest > pool {
            self.error(
                "TDC292",
                format!(
                    "\"repeat\" asks for up to {longest} different values, but the list holds only {pool}"
                ),
                &format!(
                    "With distinct=\"true\" a value cannot be used twice in one cell, so {longest} of them cannot be found. Lower repeat=, or widen value=."
                ),
                gen.at("repeat"),
            );
        }
    }

    fn check_weight(&mut self, gen: &Element, attrs: &Attrs, gen_type: Option<&str>) {
        if blank(attrs.get("weight")) {
            return;
        }
        if gen_type != Some("file") {
            self.error(
                "TDC211",
                format!(
                    "\"weight\" applies to <gen type=\"file\">, not type=\"{}\"",
                    gen_type.unwrap_or("")
                ),
                "For inline values the equivalent is percent=. weight= reads the shares from a CSV column.",
                gen.at("weight"),
            );
            return;
        }
        if blank(attrs.get("column")) {
            self.error(
                "TDC212",
                "\"weight\" needs \"column\" — the weights live in a second CSV column".to_string(),
                "Name both: column=\"name\" weight=\"count\".",
                gen.at("weight"),
            );
        }
        if attrs.contains_key("order") {
            self.error(
                "TDC213",
                "\"weight\" cannot be combined with \"order\" — that walks rows by position, not \
                 by share"
                    .to_string(),
                "Drop one of them.",
                gen.at("weight"),
            );
        }
    }

    /// A value that is declared and can never be drawn.
    ///
    /// A warning rather than a refusal: the run is well defined and somebody may
    /// want exactly this. What is not acceptable is saying it in silence.
    fn warn_inferred_zeros(&mut self, mask: &str, value: &str, at: Pos) {
        let values: Vec<&str> = value.split(',').map(whitespace::trim).collect();
        let zeros = percent_mask::inferred_zeros(mask, values.len());
        if zeros.is_empty() {
            return;
        }
        let named = zeros
            .iter()
            .map(|&i| format!("\"{}\"", values.get(i).copied().unwrap_or("")))
            .collect::<Vec<_>>()
            .join(", ");
        let plural = if zeros.len() == 1 {
            "a value that is"
        } else {
            "values that are"
        };
        self.warn(
            "TDC301",
            format!("percent leaves {named} at 0% — {plural} declared and never drawn"),
            "A percent shorter than the list is fine: what is left over goes to the positions \
             you did not write. Here the ones you did write already total 100, so there is \
             nothing left. Give it the share you meant, drop it from value=, or write the 0 \
             yourself to say you meant it.",
            at,
        );
    }

    fn check_percent_mask(&mut self, mask: &str, value_count: usize, codes: [&str; 3], at: Pos) {
        let Err(e) = percent_mask::expand(mask, value_count) else {
            return;
        };
        let code = match e.kind {
            percent_mask::MaskKind::Length => codes[0],
            percent_mask::MaskKind::Number => codes[1],
            _ => codes[2],
        };
        // The sentence follows the CODE, not the kind of mask error: a `<mix>` percent mask is checked against its <case> children and a number's against its value list, so "filled positions split the remaining percent" answers the second question only.
        let hint = if code == "TDC121" {
            "The mix percent mask must have no more entries than there are <case> children."
        } else if code == "TDC051" {
            "Percent masks may be shorter than value only when missing positions can be \
             inferred. They may never be longer than value."
        } else {
            "Filled positions must be non-negative numbers. Empty positions split the remaining \
             percent equally."
        };
        self.error(code, e.message, hint, at);
    }

    /// `case=` and `order=` take one of a short list, and nothing else.
    fn check_case_and_order(&mut self, gen: &Element, attrs: &Attrs) {
        if let Some(transform) = attrs.get("case") {
            if !transforms::is_case_transform(transform) {
                self.error(
                    "TDC190",
                    format!("unknown case \"{transform}\""),
                    &format!("Supported: {}.", transforms::CASE_TRANSFORMS.join(", ")),
                    gen.at("case"),
                );
            }
        }
        if let Some(order) = attrs.get("order") {
            if order != "random" && order != "sequential" {
                self.error(
                    "TDC191",
                    format!("unknown order \"{order}\""),
                    "Supported: random (default), sequential.",
                    gen.at("order"),
                );
            }
            if order == "sequential" {
                self.check_boolean_attr(gen, "cycle", |word| matches!(word, "true" | "false"));
            }
        }
    }

    // ── mix, switch, case ────────────────────────────────────────────────────

    /// `if=` or `default=` on a `<case>` reads as a condition, and nothing reads it.
    ///
    /// `<case if="Age < 18">` looks like if/elif/else and silently hands out cases
    /// by share (a `<mix>`) or by key (a `<switch>`) — wrong data that looks
    /// plausible. The reference has refused both since the trap was found; this
    /// port accepted them until 0.3.7.
    fn check_case_condition(&mut self, case: &Element, in_switch: bool) {
        for bad in ["if", "default"] {
            if case.attr(bad).is_none() {
                continue;
            }
            if in_switch {
                self.error(
                    "TDC128",
                    format!(
                        "\"{bad}\" on <case> is not supported — <switch> selects by the \"is\" \
                         key, not by condition"
                    ),
                    "Match keys go in `is` (e.g. is=\"US|CA\"). For condition-driven values use \
                     <gen if=\"…\"> in a <sequence>.",
                    case.at(bad),
                );
            } else {
                self.error(
                    "TDC128",
                    format!(
                        "\"{bad}\" on <case> is not supported — <mix> picks cases by percentage, \
                         not by condition"
                    ),
                    "Case selection is random (Hamilton distribution over `percent`), not \
                     conditional. For condition-driven values use a <sequence> with <gen \
                     if=\"…\"> branches. See the <mix> page in the documentation.",
                    case.at(bad),
                );
            }
        }
    }

    /// A mix needs branches, and only branches.
    ///
    /// `named` is whether this mix sits at env level and can therefore own a flag
    /// column. A nested one contributes a value to somebody else's column and has
    /// nowhere to put a flag.
    fn check_mix(&mut self, open: &Element, named: bool) {
        // The children first, every stranger among them; then the mix's own attributes; then
        // each branch — the order the reference reports them in.
        let mut cases: Vec<&Element> = Vec::new();
        for child in &open.children {
            match child.kind {
                Kind::Map => {
                    self.misplaced_child("map", "mix", &tables::MIX_CHILDREN, child.pos);
                }
                Kind::OpenClose if child.name == "case" => cases.push(child),
                _ => self.unknown_child_among(
                    "mix",
                    &child.name,
                    "TDC124",
                    &tables::MIX_CHILDREN,
                    &tables::MIX_CHILDREN,
                    child.pos,
                ),
            }
        }

        if cases.is_empty() {
            self.error(
                "TDC120",
                "<mix> has no <case> children".to_string(),
                "Add at least one <case>...</case> inside <mix>.",
                open.pos,
            );
        } else if let Some(percent) = open.attr_value("percent").map(str::to_string) {
            self.check_percent_mask(
                &percent,
                cases.len(),
                ["TDC121", "TDC122", "TDC123"],
                open.at("percent"),
            );
        }

        self.check_mix_flag(open, &cases, named);

        for listy in ["repeat", "separator"] {
            if open.attr(listy).is_some() {
                self.error(
                    "TDC196",
                    format!(
                        "\"{listy}\" is not supported on <mix> — it picks one branch, it does not \
                         produce a list"
                    ),
                    "Put repeat= on the <gen> inside a <case>, or on a plain <sequence>.",
                    open.at(listy),
                );
            }
        }

        for case in cases {
            self.check_case_condition(case, false);
            self.check_case_body(case);
        }
    }

    /// `flag=` on a `<mix>` and `anomaly="true"` on its branches: the two halves of one
    /// ground-truth column, each useless without the other.
    fn check_mix_flag(&mut self, open: &Element, cases: &[&Element], named: bool) {
        // A word that is neither says nothing about which branch was meant, so the wiring waits
        // for it.
        if !self.anomalies_are_words(cases) {
            return;
        }
        let marked: Vec<&&Element> = cases
            .iter()
            .filter(|c| {
                c.attr_value("anomaly")
                    .is_some_and(|a| a.trimmed().eq_ignore_ascii_case("true"))
            })
            .collect();
        let flagged = open.attr("flag").is_some();
        if flagged && !named {
            self.error(
                "TDC203",
                "\"flag\" on a nested <mix> is not supported — only a named env-level <mix> can \
                 declare one"
                    .to_string(),
                "A flag becomes its own sequence, so it needs a <mix name=\"…\"> at env level.",
                open.at("flag"),
            );
            // One complaint per mix: whether its branches are marked is beside the point once
            // the flag itself cannot exist.
            return;
        }
        if flagged && marked.is_empty() {
            // A label that is false on every row is not a label. It reads as ground truth and
            // teaches whatever consumes it that nothing is ever anomalous.
            self.error(
                "TDC202",
                "flag=\"…\" but no <case> is marked anomaly=\"true\" — the column would be all \
                 \"false\""
                    .to_string(),
                "Mark the outlier branch: <case anomaly=\"true\">…</case>.",
                open.at("flag"),
            );
        }
        if let (false, Some(branch)) = (flagged, marked.first()) {
            // A branch marked as the outlier, and nothing recording which rows took it. The
            // label is the only reason to mark it, so the complaint points at the branch.
            self.error(
                "TDC203",
                "anomaly=\"true\" on <case> does nothing — the enclosing <mix> declares no \
                 flag=\"…\""
                    .to_string(),
                "Name the ground-truth column: <mix name=\"…\" flag=\"IsAnomaly\">.",
                branch.at("anomaly"),
            );
        }
    }

    /// What may sit inside a `<case>`: literal text, one generator, or a nested
    /// mix.
    ///
    /// A nested mix is checked as a nested one — it contributes a value to the
    /// column around it and has nowhere of its own to put a flag.
    fn check_case_body(&mut self, case_el: &Element) {
        for child in &case_el.children {
            match child.kind {
                // A `${{Name}}` here reads the row the case is on.
                Kind::Data => {
                    self.check_interpolation_filters(&child.text, child.pos);
                    self.check_case_data_attrs(child);
                    let scope = self.names_here(None);
                    self.pending_case_data.push((
                        self.diagnostics.len(),
                        child.text.clone(),
                        child.pos,
                        scope,
                    ));
                }
                Kind::Map => {
                    self.misplaced_child("map", "case", &tables::CASE_CHILDREN, child.pos);
                }
                _ if child.name == "gen" => self.check_gen(child, "case"),
                Kind::OpenClose if child.name == "mix" => self.check_mix(child, false),
                Kind::OpenClose if child.name == "switch" => {
                    // A `<switch>` inside a `<case>` looks its subject up over the rows of that
                    // branch. Held to every rule the env-level form is, except that it has no
                    // name.
                    self.check_switch(child, false);
                }
                _ => self.unknown_child_among(
                    "case",
                    &child.name,
                    "TDC125",
                    &tables::CASE_CHILDREN,
                    &tables::CASE_CHILDREN,
                    child.pos,
                ),
            }
        }
    }

    /// A fixture holds text and `<line>`s. Anything else was ignored in silence
    /// unless it happened to be a generator inside a `<line>`.
    fn check_fixture_children(&mut self, fixture: &Element) {
        let tag = fixture.name.clone();
        self.check_fixture_items(fixture, &tag);
    }

    /// The lines of a fixture, or of a `<group>` inside one — the same rules at every depth.
    fn check_fixture_items(&mut self, container: &Element, tag: &str) {
        // A `<data>` written straight into a fixture is not an unknown child -- the tag is known and the placement is what is wrong. The renderer only ever walks <line> children, so the text was dropped without a word. Named rather than rendered: a bare <data> would have to invent whether it ends the line, and <line><data> already says.
        for child in &container.children {
            if child.name == "data" {
                self.error(
                    "TDC131",
                    format!("<data> directly inside <{tag}> renders nothing"),
                    &format!(
                        "A fixture body is made of <line>s. Wrap it: \
                         <{tag}><line><data>…</data></line></{tag}>."
                    ),
                    child.pos,
                );
            }
        }
        // `data` PASSES here — it has its own complaint above — but is never offered as an
        // allowed child, because it is not one. A construct this language knows is in the wrong
        // place (TDC013, with where it belongs); a tag nobody has heard of is a typo (TDC131).
        // This used to call a misplaced <gen> an unknown child, as TypeScript did; Python, Java
        // and C# always said TDC013.
        let bad: Vec<(String, Pos)> = container
            .children
            .iter()
            .filter(|c| {
                !tables::FIXTURE_CHILDREN.contains(&c.name.as_str())
                    && c.name != "data"
                    && c.name != "comment"
            })
            .map(|c| (c.name.clone(), c.pos))
            .collect();
        for (name, pos) in bad {
            if tables::PLACEMENT_HINTS.iter().any(|(k, _)| *k == name) {
                self.misplaced_child(&name, tag, &tables::FIXTURE_CHILDREN, pos);
            } else {
                self.unknown_child(tag, &name, "TDC131", &tables::FIXTURE_CHILDREN, pos);
            }
        }
        for child in &container.children {
            if child.kind == Kind::OpenClose && child.name == "group" {
                self.check_fixture_items(child, tag);
            } else if child.kind == Kind::OpenClose && child.name == "line" {
                // A generator does not run in a fixture — interpolation does. Accepted in
                // silence, one emitted a CONSTANT that looked like a drawn value.
                for inner in &child.children {
                    if inner.kind == Kind::Data
                        || !matches!(inner.name.as_str(), "gen" | "mix" | "switch")
                    {
                        continue;
                    }
                    self.error(
                        "TDC131",
                        format!(
                            "a <{}> is not allowed inside <{tag}> — fixtures are literal text",
                            inner.name
                        ),
                        "Generators do not run in fixtures; this would emit a constant. Declare \
                         a <sequence> in <env> if the value must vary, or write the text literally.",
                        inner.pos,
                    );
                }
            }
        }
    }

    /// `named` is false for the form written inside a `<case>`: it contributes a value to that
    /// branch rather than a column of its own, so it has no name to declare and nothing can
    /// interpolate it. Every other rule is the same, from this one function.
    fn check_switch(&mut self, open: &Element, named: bool) {
        if !named && open.attr_value("name").is_some() {
            self.error(
                "TDC245",
                "\"name\" on a nested <switch> is not supported — only an env-level <switch> \
                 becomes a column"
                    .to_string(),
                "A nested <switch> contributes its value to the <case> around it. Nothing can \
                 interpolate it, so a name would name nothing. Move it to <env> if you want \
                 ${{Name}}.",
                open.at("name"),
            );
        }
        // The name as it is written: ` G ` names no sequence, and at run time it matches no row.
        match open
            .attr_value("on")
            .filter(|o| !o.trimmed().is_empty())
        {
            None => self.error(
                "TDC133",
                "<switch> is missing a required \"on\" attribute".to_string(),
                "Name the subject sequence to look up, e.g. <switch name=\"Currency\" on=\"Country\">.",
                open.pos,
            ),
            Some(on) if !self.known(on) => {
                // A dot with a KNOWN root is a field mistake. Reported as an unknown sequence it
                // sent the reader off to check a name that is declared right above.
                let dot = on.find('.');
                let root: String = match dot {
                    Some(i) => on[..i].to_string(),
                    None => (*on).to_string(),
                };
                let field_mistake = dot.is_some() && self.known(&root);
                if field_mistake {
                    let prefix = format!("{root}.");
                    let fields: Vec<&str> = self
                        .declared_fields
                        .iter()
                        .filter(|n| n.starts_with(&prefix) && self.declared_names.contains(*n))
                        .map(|n| &n[prefix.len()..])
                        .collect();
                    let leaf = &on[dot.unwrap_or(0) + 1..];
                    let owned: Vec<String> = fields.iter().map(|f| (*f).to_string()).collect();
                    let near = crate::errors::closest_match(leaf, &owned);
                    self.error_near(
                        "TDC134",
                        format!(
                            "<switch on=\"{on}\"> refers to \"{leaf}\", which is not a field \
                             of \"{root}\""
                        ),
                        &if fields.is_empty() {
                            format!(
                                "\"{root}\" has no fields — switch on it directly, or on a \
                                 sequence that has some."
                            )
                        } else {
                            format!("Fields of \"{root}\": {}.", fields.join(", "))
                        },
                        open.at("on"),
                        &if near.is_empty() {
                            String::new()
                        } else {
                            format!("{root}.{near}")
                        },
                    );
                } else {
                    let mut names = self.declared_above_listing();
                    names.extend(ROW_BUILTINS.iter().map(|b| (*b).to_string()));
                    self.error_near(
                        "TDC134",
                        format!("<switch on=\"{on}\"> refers to an unknown sequence"),
                        "The `on` subject must be a sequence declared earlier in the same <env>.",
                        open.at("on"),
                        &crate::errors::closest_match(on, &names),
                    );
                }
            }
            Some(_) => {}
        }

        // What the subject produces, where the config says outright: a key outside it is a
        // branch no row takes.
        let subject_values: Option<Vec<String>> = open
            .attr_value("on")
            .and_then(|on| self.name_facts.finite_values.get(on))
            .cloned()
            .filter(|values| !values.is_empty());
        // A `<default>` is no entry: a switch holding only one looks nothing up.
        let mut entries = 0;
        for child in &open.children {
            match (child.kind, child.name.as_str()) {
                (Kind::Map, _) => {
                    entries += self.check_map_rows(child, subject_values.as_deref());
                }
                (Kind::OpenClose, "case") => {
                    entries += 1;
                    // An empty key matches nothing: a row whose subject is blank goes to <default>.
                    let keyed = !child.attr_value("is").unwrap_or("").trimmed().is_empty();
                    if let Some(values) = subject_values.as_deref().filter(|_| keyed) {
                        self.check_case_keys_reachable(child, values);
                    }
                    if !keyed {
                        self.error(
                            "TDC137",
                            "<case> inside <switch> is missing a required \"is\" attribute"
                                .to_string(),
                            "Give the match key(s): <case is=\"US\"> or multi-key <case is=\"US|CA|MX\">.",
                            child.pos,
                        );
                    }
                    self.check_case_condition(child, true);
                    self.check_case_body(child);
                }
                (Kind::OpenClose, "default") => {
                    self.check_case_body(child);
                }
                (_, "comment") | (Kind::Data, _) => {}
                _ => {
                    // The catch-all used to be empty, so an invented tag here
                    // passed without a word — self-closing or not.
                    self.unknown_child(
                        "switch",
                        &child.name,
                        "TDC124",
                        &tables::SWITCH_CHILDREN,
                        child.pos,
                    );
                }
            }
        }

        if entries == 0 {
            self.error(
                "TDC135",
                "<switch> has no entries".to_string(),
                "Add a <map>KEY:VALUE, …</map> table and/or <case is=\"…\">…</case> entries.",
                open.pos,
            );
        }
    }

    /// A `<map>` body: one `KEY:VALUE` per row.
    ///
    /// Entries are separated by commas, and a row with no colon is not a mapping —
    /// it would otherwise become a key with no value, silently absent from the
    /// table the switch reads. A warning rather than an error: the rest of the
    /// table still works, and the run is worth finishing.
    fn check_map_rows(&mut self, element: &Element, subject_values: Option<&[String]>) -> usize {
        let mut entries = 0;
        for raw in element.text.split(',') {
            let row = raw.trimmed();
            if row.is_empty() {
                continue;
            }
            let Some(colon) = row.find(':') else {
                self.warn(
                    "TDC136",
                    format!("malformed <map> row \"{row}\" — expected KEY:VALUE"),
                    "Each entry is KEY:VALUE, entries separated by commas, multi-key via \"|\" \
                     (US|CA:USD).",
                    element.pos,
                );
                continue;
            };
            entries += 1;
            // A key the subject never produces — the `<map>` half of the question `<case is>`
            // answers. Entries split on commas and keys within one on `|`, so `a:1, zzz:2` is
            // two entries and `zzz` is the unreachable one.
            let Some(values) = subject_values else {
                continue;
            };
            for key in row[..colon].split('|').map(whitespace::trim) {
                if key.is_empty() || values.iter().any(|v| v == key) {
                    continue;
                }
                self.warn(
                    "TDC216",
                    format!(
                        "<map> key \"{key}\" is not a value the subject produces — this entry \
                         is never used"
                    ),
                    &format!(
                        "The subject produces: {}.",
                        sorted_unique(values).join(", ")
                    ),
                    element.pos,
                );
            }
        }
        entries
    }

    /// A `<case is="…">` key the subject can never produce — TDC216, a warning.
    ///
    /// Two shapes arrive here and they deserve different words: `is="99"`, a key outside the
    /// list, and `is="7,8"`, a COMMA where the separator is `|` — every other list in the
    /// language is comma-separated, so the guess is a reasonable one, and every row falls
    /// through to `<default>`. The comma is not quietly accepted as a second separator: a case
    /// value may legitimately hold one, so it is reported, and when splitting on it WOULD have
    /// matched, the message says so outright.
    fn check_case_keys_reachable(&mut self, case: &Element, values: &[String]) {
        let raw = case.attr_value("is").unwrap_or("").to_string();
        for key in raw.split('|').map(whitespace::trim) {
            if key.is_empty() || values.iter().any(|v| v == key) {
                continue;
            }
            let parts: Vec<&str> = key
                .split(',')
                .map(whitespace::trim)
                .filter(|k| !k.is_empty())
                .collect();
            let comma_would_match =
                parts.len() > 1 && parts.iter().all(|k| values.iter().any(|v| v == k));
            let message = if comma_would_match {
                format!(
                    "is=\"{key}\" separates its keys with a comma, and <case> separates them with \
                     \"|\" — this branch matches no row"
                )
            } else {
                format!(
                    "is=\"{key}\" is not a value the subject produces — this branch matches no row"
                )
            };
            let suggestion = if comma_would_match {
                format!("did you mean is=\"{}\"?", parts.join("|"))
            } else {
                String::new()
            };
            self.diagnostics.push(
                Diagnostic::warning(
                    "TDC216",
                    message,
                    &format!(
                        "The subject produces: {}.",
                        sorted_unique(values).join(", ")
                    ),
                    case.at("is"),
                )
                .suggesting(suggestion),
            );
        }
    }

    // ── block ────────────────────────────────────────────────────────────────

    /// The lines and groups of every fixture, checked as a block's are.
    ///
    /// Nothing did that before, in any of the five. A `${{Missing}}` in a header was printed as
    /// written, a condition that does not parse passed `check`, and a name a condition misspelt
    /// read as a word. Run after `<env>`, so every sequence a fixture may name is declared.
    fn check_fixtures(&mut self, env: &Element) {
        for fixture in &env.children {
            if fixture.kind == Kind::OpenClose && is_fixture_tag(&fixture.name) {
                let scope = OutputScope {
                    fixture: true,
                    ..OutputScope::default()
                };
                let name = fixture.name.clone();
                self.check_items(fixture, &name, &scope);
            }
        }
    }

    fn check_block(&mut self, block: &Element) {
        self.check_items(block, "block", &OutputScope::default());
    }

    /// The `<line>`s and `<group>`s of a block or a group; anything else is misplaced.
    fn check_items(&mut self, container: &Element, parent: &str, scope: &OutputScope) {
        // One pass, in source order: a stray tag is reported where it stands among the lines,
        // as the reference walks them. These two containers were missed when the others were
        // closed: an invented tag in either passed in silence while the same tag one level up
        // did not.
        for child in &container.children {
            let item =
                child.kind == Kind::OpenClose && matches!(child.name.as_str(), "line" | "group");
            if !item {
                if !scope.fixture {
                    self.misplaced_child(&child.name, parent, &tables::BLOCK_CHILDREN, child.pos);
                }
                continue;
            }
            if let Some(each) = child.attr_value("each").map(str::to_string) {
                self.check_each_attr(child, each.trimmed());
            }
            if child.name == "line" {
                self.check_line(child, scope);
            } else {
                self.check_group(child, scope);
            }
        }
    }

    /// `<group each="…" if="…">` — several lines as one unit.
    ///
    /// Its `each=` is checked as a line's is (TDC206, TDC207). Its `if=` reads the scope around
    /// it and the element it walks, but not its own positions, which count the elements that
    /// `if=` keeps. And no typed column may sit anywhere inside: a group repeats its lines or
    /// drops them as a whole, and a column has one cell per record either way (TDC209).
    fn check_group(&mut self, group: &Element, scope: &OutputScope) {
        // Its each= was checked by `check_items`, before anything else about it.
        let each = group.attr_value("each").map(str::to_string);
        let each_name = each
            .as_deref()
            .map(whitespace::trim)
            .unwrap_or("")
            .to_string();
        if let Some(condition) = group.attr_value("if").map(str::to_string) {
            self.check_if_expression(&condition, group.at("if"));
            let mut published = scope.names.clone();
            published.extend(self.each_names(&each_name, true));
            let withheld = Self::withheld_positions(&each_name, &scope.names);
            self.defer_line_expression(
                condition,
                group.at("if"),
                scope.each || each.is_some(),
                published,
                withheld,
            );
        }
        if let Some(column) = first_named_data(group) {
            self.error(
                "TDC209",
                format!("a named <data name=\"{column}\"> cannot sit inside a <group>"),
                "A group prints its lines several times or drops them all, and a typed column \
                 has one cell per record either way. Keep typed columns on lines outside the \
                 group.",
                group.pos,
            );
        }
        let mut names = scope.names.clone();
        names.extend(self.each_names(&each_name, false));
        let mut walked = scope.walked.clone();
        if !each_name.is_empty() {
            walked.push(each_name.clone());
        }
        let inner = OutputScope {
            names,
            walked,
            each: scope.each || each.is_some(),
            fixture: scope.fixture,
        };
        self.check_items(group, "group", &inner);
    }

    /// A `<line>` holds text, and only text.
    ///
    /// The block describes the shape of the output, not where values come from. A
    /// generator placed here would produce a value nothing else could reference,
    /// and a construct like a switch would be building a column in the middle of
    /// a layout.
    fn check_line(&mut self, line: &Element, scope: &OutputScope) {
        // `_item` and `_item_id` exist only while a line walks a list, and both
        // the line's own condition and every <data> inside it may name them.
        let each = line.attr_value("each").map(str::to_string);
        let each_name = each
            .as_deref()
            .map(whitespace::trim)
            .unwrap_or("")
            .to_string();
        let walks_a_list = each.is_some() || scope.each;
        // What a walked pool or list publishes: every <data> may read the positions, and the
        // line's own if= may not, because the positions count the lines that if= lets through.
        // The groups around the line add what THEY walk.
        let mut line_names = scope.names.clone();
        line_names.extend(self.each_names(&each_name, false));
        if walks_a_list {
            line_names.insert("_item".to_string());
            line_names.insert("_item_id".to_string());
        }
        let mut walked = scope.walked.clone();
        if !each_name.is_empty() {
            walked.push(each_name.clone());
        }
        // `if=` sits on the <line> as well as on each <data> inside it, and an
        // unparsable one has to be caught in both places or a whole line silently
        // never renders. Its each= was checked by `check_items`, before anything else.
        if let Some(condition) = line.attr_value("if").map(str::to_string) {
            self.check_if_expression(&condition, line.at("if"));
            let mut published = scope.names.clone();
            published.extend(self.each_names(&each_name, true));
            let withheld = Self::withheld_positions(&each_name, &scope.names);
            self.defer_line_expression(
                condition.clone(),
                line.at("if"),
                walks_a_list,
                published,
                withheld,
            );
            // The same rule one level up: a conditional <line> holding a typed column. The
            // column is collected once per card either way, so the condition is dropped. Said
            // once, for the first such column, before anything inside the line.
            let column = line.children.iter().find_map(|child| {
                (child.kind == Kind::Data)
                    .then(|| child.attr_value("name").map(whitespace::trim))
                    .flatten()
                    .filter(|column| !column.is_empty())
                    .map(str::to_string)
            });
            if let Some(column) = column {
                self.error(
                    "TDC209",
                    format!(
                        "<line if=\"\u{2026}\"> holds the typed column <data \
                         name=\"{column}\">, so the condition cannot be honoured"
                    ),
                    "A column has one cell per card, collected whether or not the \
                     line was rendered \u{2014} the condition would be dropped and \
                     the typed file would disagree with the text one. Put the \
                     condition on the sequence instead (<gen if=\u{2026}>) and \
                     declare the column nullable: an empty cell in a nullable column \
                     is a NULL.",
                    line.at("if"),
                );
            }
        }

        // Every child in source order, as the reference walks them: a stray tag is reported
        // where it stands among the pieces.
        for child in &line.children {
            if scope.fixture && child.kind != Kind::Data {
                continue; // a fixture's structure is checked during the <env> walk
            }
            if child.kind != Kind::Data && child.name == "gen" {
                self.error(
                    "TDC131",
                    "a <gen> is not allowed inside <line> — the output block is for formatting only"
                        .to_string(),
                    "Declare a named <sequence> in <env> and reference it here with \
                     ${{Name}}. See \
                     https://nickliapin.github.io/tdcv2/docs/core-concepts/sequences",
                    child.pos,
                );
                continue;
            }
            if child.kind != Kind::Data && matches!(child.name.as_str(), "mix" | "switch") {
                self.error(
                    "TDC132",
                    format!(
                        "a <{}> is not allowed inside <line> — the output block is for formatting \
                         only",
                        child.name
                    ),
                    "Declare it in <env> and reference it here with ${{Name}}. See https://nickliapin.github.io/tdcv2/docs/constructs/mix",
                    child.pos,
                );
                continue;
            }
            if child.kind != Kind::Data {
                // Anything else in a <line> — a <case>, a <map>, a <default>, an invented tag —
                // is misplaced.
                self.misplaced_child(&child.name, "line", &tables::LINE_CHILDREN, child.pos);
                continue;
            }
            // The <data> element, not the <line> around it: several <data>
            // pieces can share a line, and pointing at the line would name
            // the wrong one whenever they do.
            let text = child.text.clone();
            // In the reference's order: the body's filters, its column, its condition — and
            // then what its markers read.
            self.check_interpolation_filters(&text, child.pos);
            self.check_data_type(child, line.pos);
            // A named <data> declares a typed output COLUMN, and a column has one
            // cell per card — the columnar writer collects it whether or not the
            // line was rendered, so the condition was dropped and the typed file
            // disagreed with the text rendering of the same config.
            if child.attr_value("if").is_some() {
                if let Some(column) = child.attr_value("name").map(whitespace::trim) {
                    if !column.is_empty() {
                        self.error(
                            "TDC209",
                            format!(
                                "<data name=\"{column}\"> declares a typed column, so its \
                                 if= cannot be honoured"
                            ),
                            "A column has one cell per card, collected whether or not the line was rendered \u{2014} the condition would be dropped and the typed file would disagree with the text one. Put the condition on the sequence instead (<gen if=\u{2026}>) and declare the column nullable: an empty cell in a nullable column is a NULL.",
                            child.at("if"),
                        );
                    }
                }
            }
            if let Some(condition) = child.attr_value("if").map(str::to_string) {
                self.check_if_expression(&condition, child.at("if"));
                self.defer_line_expression(
                    condition.clone(),
                    child.at("if"),
                    walks_a_list,
                    line_names.clone(),
                    BTreeSet::new(),
                );
            }
            for (message, hint) in json_lists(&text, &self.list_separators, &walked) {
                self.warn("TDC312", message, &hint, child.pos);
            }
            self.line_names = line_names.clone();
            self.check_interpolation_refs(&text, child.pos);
            self.line_names = BTreeSet::new();
            self.check_row_pool_list_refs(&text, &walked, child.pos);
        }
    }

    /// `type=` on a `<data>`: parsable, and on a piece that is actually a column.
    ///
    /// A type on an unnamed `<data>` is a request that does nothing — only a
    /// named one becomes a column, so the declaration would be quietly dropped.
    fn check_data_type(&mut self, body: &Element, fallback: Pos) {
        let Some(raw) = body.attr_value("type").map(str::to_string) else {
            return;
        };
        let at = body.attr("type").map_or(fallback, |a| a.at());
        // The type itself has to be one first. A declaration nobody can read would otherwise
        // surface only when someone exported to Parquet, long after it was written — and
        // "add a name" is no advice for a type that would still be refused.
        if let Err(e) = ColumnType::parse_output(&raw) {
            self.error(
                "TDC194",
                e.0,
                "Supported: bool, int32, int64, double, string, date, timestamp, decimal(p,s), uuid, json — plus |null, and []T for a list (e.g. []int64, []string|null).",
                at,
            );
            return;
        }
        if blank(body.attr_value("name")) {
            self.error(
                "TDC194",
                format!("type=\"{raw}\" has no name — only a named <data> becomes a column"),
                "Add name=\"…\" to export this as a typed column, or drop type=.",
                at,
            );
        }
    }

    /// What to do about a name that holds no list: the reason depends on what the name is.
    fn not_a_list_hint(&self, name: &str) -> String {
        for (pool, info) in &self.row_pools {
            if info.fields.iter().any(|f| format!("{pool}.{f}") == name) {
                return format!(
                    "It is a field of a pool. A line walks the pool itself, each=\"{pool}\", and \
                     prints its fields."
                );
            }
        }
        if let Some(list) = self.lists.field_of(name) {
            return format!("The list is in one of its fields: each=\"{list}\".");
        }
        if self.lists.in_text(name) {
            return "Its list stands beside other parts, and together they make one text. Leave the \
                    <gen> with repeat= alone in its <sequence> or <case>."
                .to_string();
        }
        "Add repeat= to its <gen>, e.g. <gen … repeat=\"1..5\"/>, or drop each=.".to_string()
    }

    /// `each=` on a line or a group: it has to name a list or a pool.
    fn check_each_attr(&mut self, element: &Element, each_name: &str) {
        let each_name = each_name.to_string();
        if each_name.is_empty() {
            self.error(
                "TDC206",
                "each=\"\" names no sequence".to_string(),
                "Point it at a repeating sequence, <line each=\"Orders\">, or at a pool, \
                 <line each=\"Doctors\">.",
                element.at("each"),
            );
        } else if !self.declared_names.contains(&each_name)
            && !self.pool_fields.contains_key(&each_name)
        {
            // Nothing by that name: the line would print nothing at all, and an empty
            // child table is the quietest way a config can be wrong.
            self.error(
                "TDC206",
                format!("each=\"{each_name}\" — no sequence or pool with that name"),
                "The name must match a repeating <sequence name=\"…\"> declared in <env>, \
                 or a <pool name=\"…\">.",
                element.at("each"),
            );
        } else if self.declared_names.contains(&each_name)
            && !self.lists.in_reach(&each_name, None, true)
        {
            // Walking a scalar would emit one line and look like it worked,
            // which is the kind of near-miss that survives review.
            self.error(
                "TDC207",
                format!("each=\"{each_name}\" — that sequence holds one value, not a list"),
                &self.not_a_list_hint(&each_name),
                element.at("each"),
            );
        } else {
            // A typed column is collected once per record, and an each= line emits
            // several — a list's elements or a pool's records alike. The two cannot both
            // be true, so the column would silently take whichever came last.
            let named = element.children.iter().find_map(|child| {
                (child.kind == Kind::Data)
                    .then(|| child.attr_value("name"))
                    .flatten()
                    .filter(|n| !n.trimmed().is_empty())
                    .map(str::to_string)
            });
            if let Some(column) = named {
                self.error(
                    "TDC209",
                    format!("a named <data name=\"{column}\"> cannot sit inside an each= line"),
                    "Typed columns are collected once per card. For columnar output keep the \
                     list as a list column (type=\"[]…\"); each= is for text and SQL.",
                    element.at("each"),
                );
            }
        }
    }

    /// The names an `each` line may read besides the run's own.
    ///
    /// The walked name's positions (`Doctors._last`) and — walking a pool — every field of its
    /// records. The line's own `if=` gets the fields without the positions, which count the
    /// lines that `if=` lets through and so cannot be what decides them. `_item` and `_item_id`
    /// are not here: the `each` flag of a deferred condition already admits them.
    fn each_names(&self, each_name: &str, for_if: bool) -> BTreeSet<String> {
        let mut names = BTreeSet::new();
        if each_name.is_empty() {
            return names;
        }
        if !for_if {
            names.extend(position_names(each_name));
        }
        if !self.declared_names.contains(each_name) {
            for field in self.pool_fields.get(each_name).into_iter().flatten() {
                names.insert(format!("{each_name}.{field}"));
            }
        }
        names
    }

    /// Every `${{…}}` in a line: the name has to exist, and each filter has to be
    /// one.
    ///
    /// A name nobody declared is printed literally, so a typo reaches the output
    /// looking like data. An unknown filter is simply ignored, so the value comes
    /// out unformatted and correct enough to pass a glance.
    /// The names the `${{…}}` in a `<data>` body read: a pool record has no value of its own
    /// (TDC229), and a name nothing declares is printed literally (TDC193). Under a custom
    /// `inject=` the text is not this marker at all, so it says nothing.
    fn check_interpolation_refs(&mut self, text: &str, at: Pos) {
        if self.custom_inject {
            return;
        }
        for body in interpolations(text) {
            let name = body.split('|').next().unwrap_or("").trimmed().to_string();
            if self.name_facts.pool_references.contains(&name) {
                // A reference draws a whole MEMBER, so it has no single value to
                // print. Without this it reached the output as literal text: a
                // name that exists, resolves to nothing, and says nothing.
                // In the order they were declared, as the pool's members are written.
                let fields: Vec<String> = self
                    .declared_fields
                    .iter()
                    .filter_map(|n| n.strip_prefix(&format!("{name}.")))
                    .map(str::to_string)
                    .collect();
                let shown: Vec<String> = fields
                    .iter()
                    .map(|field| format!("${{{{{name}.{field}}}}}"))
                    .collect();
                self.error(
                    "TDC229",
                    format!(
                        "\"{name}\" draws a whole member from a pool — it has no value of its \
                         own to print"
                    ),
                    &if fields.is_empty() {
                        format!("Read one of its fields: ${{{{{name}.field}}}}.")
                    } else {
                        format!("Read a field: {}.", shown.join(", "))
                    },
                    at,
                );
                continue;
            }
            if !name.is_empty()
                && !self.declared_names.contains(&name)
                && !self.line_names.contains(&name)
                && !is_row_builtin(&name)
            {
                // A dot with a KNOWN root is a field mistake, and saying so beats repeating the
                // whole reference back: the reader already knows the sequence exists. Collapsed
                // into "is not a declared sequence", the message sent someone to <env> to declare
                // a `P` that is declared right there — and the field name is the likelier typo of
                // the two, because a sequence name is written once in <env> while field names are
                // invented as you go.
                let dot = name.find('.');
                let root = match dot {
                    Some(i) => name[..i].to_string(),
                    None => name.clone(),
                };
                if dot.is_some() && (self.declared_names.contains(&root) || is_row_builtin(&root)) {
                    let prefix = format!("{root}.");
                    let mut fields: Vec<&str> = self
                        .declared_fields
                        .iter()
                        .filter(|n| n.starts_with(&prefix) && self.declared_names.contains(*n))
                        .map(|n| &n[prefix.len()..])
                        .collect();
                    let walked = |place: &&&str| {
                        let name = format!("{prefix}{place}");
                        self.line_names.contains(&name)
                    };
                    fields.extend(["_item", "_first", "_last"].iter().filter(walked));
                    if fields.is_empty() {
                        self.error(
                            "TDC193",
                            format!(
                                "\"{name}\" — \"{root}\" has no fields, so this would be \
                                 printed literally"
                            ),
                            &format!(
                                "Reference it as ${{{{{root}}}}}. Only a compound or composed \
                                 <sequence> has fields to address after a dot — a <mix>, a \
                                 <switch> and a built-in have none."
                            ),
                            at,
                        );
                    } else {
                        let owned: Vec<String> = fields.iter().map(|f| (*f).to_string()).collect();
                        let near = crate::errors::closest_match(&name[prefix.len()..], &owned);
                        self.error_near(
                            "TDC193",
                            format!(
                                "\"{name}\" is not a field of \"{root}\" — it would be printed \
                                 literally"
                            ),
                            &format!("Fields of \"{root}\": {}.", fields.join(", ")),
                            at,
                            &if near.is_empty() {
                                String::new()
                            } else {
                                format!("{root}.{near}")
                            },
                        );
                    }
                } else {
                    // The near name among everything a reference here may read, in the order
                    // it was declared — ties go to the name written first, as in the reference.
                    let mut known = self
                        .case_scope
                        .clone()
                        .unwrap_or_else(|| self.declared_above_listing());
                    known.extend(ROW_BUILTINS.iter().map(|b| (*b).to_string()));
                    known.extend(self.line_names.iter().cloned());
                    let near = crate::errors::closest_match(&root, &known);
                    self.error_near(
                        "TDC193",
                        format!(
                            "\"{name}\" is not a declared sequence — it would be printed literally"
                        ),
                        "Declare it in <env>, or set a different inject= pattern if you really \
                         want the text ${{…}} in the output.",
                        at,
                        &near,
                    );
                }
            }
        }
    }

    /// The filters of every `${{…}}` in a `<data>` body, by name and argument.
    fn check_interpolation_filters(&mut self, text: &str, at: Pos) {
        if self.custom_inject {
            return;
        }
        for body in interpolations(text) {
            for filter in interpolate::filter_texts(&body) {
                let colon = filter.find(':');
                let kind = match colon {
                    Some(c) => &filter[..c],
                    None => filter,
                }
                .trimmed()
                .to_string();
                let arg = colon.map(|c| filter[c + 1..].to_string());

                // A mask with no pattern has nothing to keep, and the engine
                // answered that literally: it returned the empty string and the
                // column came out blank. Every other bare filter is a whole
                // transform on its own, so this one reads like them and is not.
                if kind == "mask" && arg.as_ref().map(|a| a.trimmed().is_empty()) != Some(false) {
                    self.error(
                        "TDC256",
                        "the \"mask\" filter needs a pattern — ${{X|mask}} empties the column"
                            .to_string(),
                        "Write the pattern after a colon: ${{X|mask:xxx-xx}}. `x` keeps a \
                         character, `w` keeps a whole word, `*` hides one — see the masks guide.",
                        at,
                    );
                    continue;
                }
                // The same parse the `mask=` attribute gets. Written as a filter
                // it reached the renderer unchecked.
                if kind == "mask" {
                    if let Some(pattern) = arg.as_ref() {
                        if let Err(err) = mask::check(pattern) {
                            self.error(
                                "TDC199",
                                err.message().to_string(),
                                "Indices are 0-based; ranges use \"..\", e.g. mask:x[0..3] or \
                                 mask:w[-1], w[0].",
                                at,
                            );
                        }
                    }
                    continue;
                }
                if !kind.is_empty() && !transforms::is_filter_name(&kind) {
                    self.error(
                        "TDC192",
                        format!("unknown interpolation filter \"{kind}\""),
                        &format!("Supported: {}.", transforms::FILTER_NAMES.join(", ")),
                        at,
                    );
                    continue;
                }
                // The name is known. Now the part after the colon, which reached
                // the renderer unread until TDC273/TDC274/TDC275.
                self.check_filter_arg(&kind, arg.as_deref(), at);
            }
        }
    }

    /// The ARGUMENT of an interpolation filter — the part after the colon.
    ///
    /// The filter NAME has been checked since TDC192, and a mask pattern since
    /// TDC199/TDC256. The argument of every other filter reached the renderer
    /// unread, and the renderer is lenient by design: `apply_group` returns the
    /// value untouched when the size is not a usable number, `apply_compact`
    /// when the base is outside 2..36. That leniency is right at render time —
    /// one bad row must not abort a million-row run — but it means the config
    /// says one thing and the output does another, with nothing said anywhere.
    ///
    /// Not refused, deliberately: `group` and `compact` with no argument (both
    /// have a documented default), `csv:;` (the delimiter is accepted and
    /// ignored on purpose), and a negative `slice` index. Only a from/to pair of
    /// the SAME sign can be proven empty; with mixed signs the answer depends on
    /// the value's length, and a refusal has to be a proof.
    fn check_filter_arg(&mut self, kind: &str, arg: Option<&str>, at: Pos) {
        /// `-3`, `0`, `12` — nothing else. `parse::<i64>()` alone accepts `+5`.
        fn whole_number(text: &str) -> Option<i64> {
            let t = text.trimmed();
            let body = t.strip_prefix('-').unwrap_or(t);
            if body.is_empty() || !body.bytes().all(|b| b.is_ascii_digit()) {
                return None;
            }
            t.parse::<i64>().ok()
        }

        const NO_ARGUMENT: [&str; 6] = ["trim", "sql", "upper", "lower", "capitalize", "title"];

        // A list is split without its spaces, so `json: ` is as empty as `json:`.
        if kind == "json" && arg.is_some_and(|a| a.trimmed().is_empty()) {
            self.error(
                "TDC273",
                "the \"json\" filter has a colon and no separator after it".to_string(),
                "Write ${{X|json}} for one value — a quoted string, or null when empty — and \
                 ${{X|json:;}} for a list joined with \";\", which comes out as a JSON array.",
                at,
            );
            return;
        }

        if NO_ARGUMENT.contains(&kind) {
            if let Some(a) = arg {
                self.error(
                    "TDC274",
                    format!(
                        "the \"{kind}\" filter takes no argument — \":{a}\" is read by nothing"
                    ),
                    &format!(
                        "Write ${{{{X|{kind}}}}}. Chain filters with more pipes instead: \
                         ${{{{X|trim|{kind}}}}}."
                    ),
                    at,
                );
            }
            return;
        }
        if kind == "replace" && arg.map(|a| a.is_empty() || a.starts_with(',')) != Some(false) {
            self.error(
                "TDC275",
                "the \"replace\" filter needs something to look for — ${{X|replace}} changes \
                 nothing"
                    .to_string(),
                "Write both parts: ${{X|replace:from,to}}. Leave the second empty to delete: \
                 ${{X|replace:-,}}.",
                at,
            );
            return;
        }
        if kind == "slice" {
            let Some(a) = arg.filter(|a| !a.trimmed().is_empty()) else {
                self.error(
                    "TDC273",
                    "the \"slice\" filter needs a start index — ${{X|slice}} keeps the whole \
                     value"
                        .to_string(),
                    "Write ${{X|slice:0,4}} for the first four characters, or ${{X|slice:-3}} \
                     for the last three. Indices are 0-based and the end is exclusive.",
                    at,
                );
                return;
            };
            let mut parts = a.splitn(2, ',');
            let start = whole_number(parts.next().unwrap_or(""));
            let raw_to = parts.next();
            let end = raw_to.filter(|t| !t.trimmed().is_empty()).map(whole_number);
            if start.is_none() || end == Some(None) {
                self.error(
                    "TDC273",
                    format!(
                        "\"slice:{a}\" is not a pair of indices — the value comes out unsliced"
                    ),
                    "Indices are whole numbers, 0-based, end exclusive: ${{X|slice:0,4}}. A \
                     negative index counts from the end: ${{X|slice:-3}}.",
                    at,
                );
                return;
            }
            // Same sign, so the ORDER is decidable without knowing the length.
            if let (Some(f), Some(Some(t))) = (start, end) {
                if (f >= 0) == (t >= 0) && f > t {
                    self.error(
                        "TDC273",
                        format!("\"slice:{a}\" ends before it starts — the column comes out empty"),
                        &format!(
                            "Swap them: ${{{{X|slice:{t},{f}}}}}. The end is exclusive, so 0,4 is \
                             four characters."
                        ),
                        at,
                    );
                }
            }
            return;
        }
        if kind == "group" {
            if let Some(a) = arg.filter(|a| !a.is_empty()) {
                let size = whole_number(a.split(',').next().unwrap_or(""));
                if size.is_none_or(|n| n <= 0) {
                    self.error(
                        "TDC273",
                        format!(
                            "\"group:{a}\" is not a group size — the value comes out ungrouped"
                        ),
                        "The size is a whole number above zero, counted from the RIGHT: \
                         ${{X|group:3}} \u{2192} 1 234 567. A separator follows it: \
                         ${{X|group:4,-}}.",
                        at,
                    );
                }
            }
            return;
        }
        if kind == "compact" {
            if let Some(a) = arg.filter(|a| !a.is_empty()) {
                let base = whole_number(a);
                if base.is_none_or(|n| !(2..=36).contains(&n)) {
                    self.error(
                        "TDC273",
                        format!(
                            "\"compact:{a}\" is not a base between 2 and 36 — the number comes \
                             out unchanged"
                        ),
                        "The base is a whole number from 2 to 36; 36 is the default and the \
                         shortest. Base 1 has no digits to write with, and there are only 36 \
                         letters and digits.",
                        at,
                    );
                }
            }
        }
    }

    /// The names an `if=` expression uses, checked against what exists.
    ///
    /// An identifier that names no sequence is not an error by itself — it is
    /// how a bare word works: `if="Gender == Male"` compares against the literal
    /// `Male`, and the documentation is written that way throughout. What
    /// decides is WHERE the identifier sits:
    ///
    /// * the whole condition (`if="Ready"`, `if="!Ready"`) — a name. An unknown
    ///   one is its own name as a string, which is never empty, so the branch
    ///   fires on every row.
    /// * the left of a comparison, and anything arithmetic — a name. An unknown
    ///   one equals nothing, so the branch fires on no row.
    /// * the right of a comparison — left alone. `A == B` is a value comparison
    ///   when B is declared and a bare word when it is not, and both are meant.
    ///
    /// A dot is read the same two ways the engine reads it: `Person.FirstName`
    /// is a field of a compound, `Gender.Male` asks whether Gender came out
    /// `Male`. So the root must always exist, and the tail is checked only where
    /// the root is a compound — on a plain sequence the tail is a value, and a
    /// value cannot be known from the config alone.
    ///
    /// The right of a comparison, a function's argument and a ternary's branch are words: see
    /// [`Validator::check_word`].
    fn check_expression_names(
        &mut self,
        expression: &str,
        each: bool,
        extra: Option<&str>,
        site: expr_reads::Site,
    ) {
        let Ok(parsed) = expr::parse(expression) else {
            return; // Already reported as TDC100; there is no tree to walk.
        };
        // What the place itself provides: a line's own names, `_value` in a missing_when.
        let mut provided = self.expression_extra.clone();
        if each {
            provided.extend(["_item".to_string(), "_item_id".to_string()]);
        }
        provided.extend(extra.map(str::to_string));
        self.walk_expression_names(
            &parsed,
            &ConditionSite {
                each,
                provided,
                site,
            },
            true,
            None,
        );
    }

    /// `as_name` says whether an identifier here is a reference or a bare word; `beside` is the
    /// column a word is compared with.
    fn walk_expression_names(
        &mut self,
        node: &expr::Expr,
        place: &ConditionSite,
        as_name: bool,
        beside: Option<&str>,
    ) {
        match node {
            expr::Expr::Name(path) | expr::Expr::Member(path) => {
                if !as_name {
                    self.check_word(node, beside, place);
                    return;
                }
                self.check_expression_name(path, place.site.at, place.each);
                // A record compared or tested on its own was its own name as text on every row.
                if matches!(node, expr::Expr::Name(_))
                    && self.name_facts.valueless_names.contains(path)
                    && self
                        .declared_above
                        .as_ref()
                        .is_none_or(|above| above.names.contains(path))
                {
                    self.check_word(node, None, place);
                }
            }
            expr::Expr::Call(name, args) => {
                let listed = pool_reads::list_subjects(name, args).len();
                for (index, arg) in args.iter().enumerate() {
                    match expr_reads::read_of(arg, None).filter(|_| index < listed) {
                        Some(read) => self.check_read(&read, true, place),
                        None => self.walk_expression_names(arg, place, false, None),
                    }
                }
            }
            expr::Expr::Conditional(..) => {
                let (arms, otherwise) = arms_of(node);
                for (test, answer) in arms {
                    self.walk_expression_names(test, place, true, None);
                    self.walk_expression_names(answer, place, false, None);
                }
                self.walk_expression_names(otherwise, place, false, None);
            }
            expr::Expr::Unary(_, inner) => {
                self.walk_expression_names(inner, place, as_name, None);
            }
            expr::Expr::Binary(..) => {
                let chain = chain_of(node);
                self.walk_expression_names(chain.first, place, true, None);
                for Operator { op, left, right } in chain.operators {
                    self.check_equality_value(op, left, right, place.site.at, place.each);
                    if let Some(matched) = expr_reads::matched_word(op, left, right) {
                        self.check_read(&matched, false, place);
                        continue;
                    }
                    // Each side of && or || is a condition in its own right;
                    // arithmetic on a bare word is meaningless, so both sides are
                    // names there; on a comparison the right side may be the word to
                    // match.
                    let comparison = expr_reads::is_comparison(op);
                    let beside = comparison
                        .then(|| expr_reads::compared_column(left))
                        .flatten();
                    self.walk_expression_names(right, place, !comparison, beside);
                }
            }
            _ => {}
        }
    }

    /// A word that stands where text may be meant: the right of a comparison, a function's
    /// argument, a ternary's branch.
    fn check_word(&mut self, node: &expr::Expr, beside: Option<&str>, place: &ConditionSite) {
        if let Some(read) = expr_reads::read_of(node, beside) {
            self.check_read(&read, false, place);
        }
    }

    /// `listed` says that a function wants a list here: `count(Doctor)`.
    fn check_read(&mut self, read: &expr_reads::Read, listed: bool, place: &ConditionSite) {
        if place.provided.contains(&read.text) {
            return;
        }
        // The name of a record right of `==` is the word, wherever the record stands.
        if !(read.matched && self.name_facts.valueless_names.contains(read.root())) {
            if let Some(missing) = self.not_built_yet(&read.text, place.each) {
                let word = (!listed).then_some(read.text.as_str());
                self.say_not_built(&missing, word, place.site.at);
                return;
            }
        }
        let visible = VisibleNames {
            declared: &self.expression_candidates,
            records: &self.name_facts.valueless_names,
            finite_values: &self.name_facts.finite_values,
        };
        let complaint = match expr_reads::judge(read, &visible, place.site) {
            Verdict::Settled => None,
            Verdict::Refused(complaint) => Some(complaint),
            Verdict::Open => pool_reads::judge(read, listed, &self.pool_tables(), place.site)
                .or_else(|| expr_reads::near_column_warning(read, &visible, place.site)),
        };
        self.diagnostics.extend(complaint);
    }

    /// `Gender == Male` where Gender never produces `Male` — TDC216, the `==` twin of
    /// `if="Gender.Male"`.
    ///
    /// Only equality, and only against a BARE WORD: `A == B` where B is a declared column
    /// compares two columns and nothing is knowable, and `A > Male` is a different mistake. Only
    /// where the left column says outright what it produces — no list, no opinion.
    fn check_equality_value(
        &mut self,
        op: &str,
        left: &expr::Expr,
        right: &expr::Expr,
        at: Pos,
        each: bool,
    ) {
        if !matches!(op, "==" | "!=" | "===" | "!==") {
            return;
        }
        self.check_quoted_value(op, left, right, at);
        let (expr::Expr::Name(column), expr::Expr::Name(word)) = (left, right) else {
            return;
        };
        let declared = self.declared_names.contains(word)
            || is_row_builtin(word)
            || (each && (word == "_item" || word == "_item_id"));
        if declared {
            return; // a column, not a word — nothing to say
        }
        let Some(values) = self.name_facts.finite_values.get(column) else {
            return;
        };
        if values.iter().any(|v| v == word) {
            return;
        }
        let near = crate::errors::closest_match(word, values);
        let never = if op == "==" || op == "===" {
            "no"
        } else {
            "every"
        };
        self.warn_near(
            "TDC216",
            format!(
                "\"{column}\" never produces \"{word}\", so this branch is taken on {never} row"
            ),
            &format!("\"{column}\" produces: {}.", values.join(", ")),
            at,
            &near,
        );
    }

    /// A column that is not built yet when the condition is answered: declared below this one, or
    /// this very one. See `declared_above`; `None` for everything read later.
    fn not_built_yet(&self, path: &str, each: bool) -> Option<String> {
        let above = self.declared_above.as_ref()?;
        let root = path.split('.').next().unwrap_or(path);
        if is_row_builtin(root) || (each && (root == "_item" || root == "_item_id")) {
            return None;
        }
        let known = |name: &&str| {
            self.declared_names.contains(*name) || self.below_pool.iter().any(|n| n == name)
        };
        let name = [root, path].into_iter().find(known)?;
        (!above.names.contains(name)).then(|| name.to_string())
    }

    /// TDC308, once per name, however often the condition reads it. `word` is the name as it is
    /// written where a word may stand too.
    fn say_not_built(&mut self, name: &str, word: Option<&str>, at: Pos) {
        if !self.told_not_built.insert(name.to_string()) {
            return;
        }
        let listing = self.declared_above.as_ref().map(|above| &above.listing);
        let mut hint = if !self.declared_names.contains(name) {
            read_above::move_above_pool(name)
        } else if let Some(listing) = listing.filter(|listing| !listing.is_empty()) {
            Self::declared_above_note(listing)
        } else {
            "A condition decides this column while it is being built, so it can only read columns \
             already built. Move the <sequence> it names above this one."
                .to_string()
        };
        if let Some(word) = word {
            hint.push_str(&format!(" For the word itself, write '{word}' in quotes."));
        }
        self.error_near(
            "TDC308",
            format!(
                "\"{name}\" is not declared above this one, and the condition is answered before \
                 it exists"
            ),
            &hint,
            at,
            "",
        );
    }

    fn check_expression_name(&mut self, path: &str, at: Pos, each: bool) {
        let (root, tail) = match path.split_once('.') {
            Some((root, tail)) => (root, Some(tail)),
            None => (path, None),
        };
        // A whole path the line itself publishes — a pool record's field or a position on an
        // `each` line (`Doctors.dept.id`, `Doctors._last`) — whose root is a pool, not a sequence.
        if tail.is_some() && self.expression_extra.contains(path) {
            return;
        }
        if self.expression_withheld.contains(path) {
            self.withheld_position(path, root, at);
            return;
        }

        let known = |validator: &Validator<'_>, name: &str| -> bool {
            validator.declared_names.contains(name)
                || is_row_builtin(name)
                || (each && (name == "_item" || name == "_item_id"))
        };

        if let Some(missing) = self.not_built_yet(path, each) {
            self.say_not_built(&missing, None, at);
            return;
        }

        // A whole dotted name the run publishes under a pool's name — a per-row or group pool's
        // `Lines._length`, `Lines.qty`, `OnDuty._renewed`. The pool itself is no sequence, so its
        // root is not declared; the name is.
        if tail.is_some() && !known(self, root) && self.declared_names.contains(path) {
            return;
        }

        if !known(self, root) {
            let hint = if tail.is_none() {
                "A condition that is a bare word is always true. Name a sequence declared in \
                 <env>, or compare against the word: Gender == Male."
            } else {
                "Name a sequence declared in <env>. A word on the RIGHT of a comparison is a \
                 literal and needs no declaration."
            };
            let near = crate::errors::closest_match(root, &self.expression_candidates);
            self.error_near(
                "TDC215",
                format!(
                    "\"{path}\" is not a declared sequence — the condition reads it as the \
                     literal text \"{path}\""
                ),
                hint,
                at,
                &near,
            );
            return;
        }

        let Some(tail) = tail else { return };

        // On a plain sequence the tail is a VALUE — `Gender.Male` asks whether
        // Gender came out Male — and where the config says outright what it
        // produces, a value that is not among them makes a branch nothing can
        // take.
        if !self.name_facts.valueless_names.contains(root) {
            let Some(values) = self.name_facts.finite_values.get(root) else {
                return;
            };
            if values.iter().any(|v| v == tail) {
                return;
            }
            let produces = values.join(", ");
            let owned: Vec<String> = values.iter().map(|v| (*v).to_string()).collect();
            let near = crate::errors::closest_match(tail, &owned);
            self.warn_near(
                "TDC216",
                format!(
                    "\"{path}\" — \"{root}\" never produces \"{tail}\", so this branch can \
                     never be taken"
                ),
                &format!("\"{root}\" produces: {produces}."),
                at,
                &if near.is_empty() {
                    String::new()
                } else {
                    format!("{root}.{near}")
                },
            );
            return;
        }
        // The WHOLE tail is the field: a record drawn from a pool that holds another
        // pool's record publishes `D.room.dept.dep_id`, and asking for the first link
        // alone (`D.room`) refused every path through a nested record while a formula
        // read the same path without complaint.
        let full = format!("{root}.{tail}");
        if self.declared_names.contains(&full) {
            return;
        }
        let prefix = format!("{root}.");
        let fields: Vec<String> = self
            .expression_candidates
            .iter()
            .filter(|n| self.declared_names.contains(*n))
            .filter_map(|n| n.strip_prefix(&prefix))
            .map(str::to_string)
            .collect();
        let hint = if fields.is_empty() {
            format!("\"{root}\" has no fields.")
        } else {
            format!("Fields of \"{root}\": {}.", fields.join(", "))
        };
        let near = crate::errors::closest_match(tail, &fields);
        self.error_near(
            "TDC215",
            format!("\"{path}\" is not a field of \"{root}\" — the condition can never be true"),
            &hint,
            at,
            &if near.is_empty() {
                String::new()
            } else {
                format!("{root}.{near}")
            },
        );
    }

    /// `<assert that="…" says="…"/>` — the attributes it cannot do without.
    ///
    /// An assertion is the one construct whose whole worth is that it FAILS, so
    /// a half-written one is worse than none: the config carries a check, the
    /// reader believes the run was verified, and nothing was ever compared.
    ///
    /// The expression is not re-checked here. Both `that=` and `each=` are the
    /// `if=` language, so each takes the same syntax pass now and the same
    /// put-aside name pass once every sequence is known — a typo in a column
    /// name is reported exactly as it is in `if=`, because it IS that mistake.
    ///
    /// The two cannot be written together: `that=` is read ONCE over whole-run
    /// values, `each=` is answered on every row, and a tag carrying both would
    /// leave a reader to guess which the sentence in `says=` describes.
    fn check_assert(&mut self, child: &Element) {
        {
            let that = child.attr_value("that").unwrap_or("").trimmed().to_string();
            let each = child.attr_value("each").unwrap_or("").trimmed().to_string();
            let says = child.attr_value("says").unwrap_or("").trimmed().to_string();
            if !that.is_empty() && !each.is_empty() {
                self.error(
                    "TDC306",
                    "<assert> has both that= and each= — they answer different questions"
                        .to_string(),
                    "that= is read ONCE, over whole-run values; each= is answered on every \
                     row. Write two assertions, each with its own says=, so a failure says \
                     which one broke.",
                    child.at("each"),
                );
                return;
            }
            if that.is_empty() && each.is_empty() {
                // Point at whichever of the two was actually written. A blank each= is the
                // commonest way to reach here, and a caret on the tag would leave a reader
                // looking for an attribute that is right there.
                let at = if child.attr("that").is_some() {
                    child.at("that")
                } else {
                    child.at("each")
                };
                self.error(
                    "TDC265",
                    "<assert> has no condition — that= or each= is required".to_string(),
                    "that= states a property of the whole run, over <gen type=\"stat\"> \
                     columns: <assert that=\"Rows == 700\" says=\"…\"/>. each= states one \
                     every row must have: <assert each=\"Amount > 0\" says=\"…\"/>.",
                    at,
                );
                return;
            }
            let attr_name = if that.is_empty() { "each" } else { "that" };
            let written = if that.is_empty() { each } else { that };
            if says.is_empty() {
                self.error(
                    "TDC266",
                    format!(
                        "<assert {attr_name}=\"{written}\"> has no message — says= is required"
                    ),
                    "When this fails, says= is what the reader is told. An expression alone \
                     leaves them to work out what it was for, months later, in a CI log.",
                    child.at("says"),
                );
            }
            let at = child.at(attr_name);
            self.check_if_expression(&written, at);
            self.defer_expression(written, at, attr_name);
        }
    }

    /// Put an expression aside, together with the names it will be checked
    /// against.
    ///
    /// The scope is taken HERE rather than at the end: by then a pool's members
    /// have left the walk, and checking one of their conditions against the run's
    /// names got it wrong in both directions — a sibling field read as
    /// undeclared, and an env column read as fine.
    fn defer_expression(&mut self, expression: String, at: Pos, attribute: &'static str) {
        self.pending_expressions.push((
            self.diagnostics.len(),
            expression,
            at,
            false,
            self.expr_scope.clone(),
            None,
            None,
            BTreeSet::new(),
            BTreeSet::new(),
            attribute,
        ));
    }

    /// The same, for a condition on an `each` line, with the names that line publishes.
    fn defer_line_expression(
        &mut self,
        expression: String,
        at: Pos,
        each: bool,
        published: BTreeSet<String>,
        withheld: BTreeSet<String>,
    ) {
        self.pending_expressions.push((
            self.diagnostics.len(),
            expression,
            at,
            each,
            self.expr_scope.clone(),
            None,
            None,
            published,
            withheld,
            "if",
        ));
    }

    /// Every name declared above the one being walked, in declaration order: the run's own, and
    /// the members of the pool being walked, if any. The ONE list every "Declared above" hint
    /// prints and every declaration-order rule reads — TDC240 for `expr=`, `of=`, `reset=` and
    /// `plus=`, TDC308 for a condition — so the note never offers a name the rule refuses.
    ///
    /// Inside a pool the run's own are the row's columns its members may read, and no others.
    fn declared_above_listing(&self) -> Vec<String> {
        self.names_above().map(str::to_string).collect()
    }

    /// The same names, not copied: what a question about ONE of them asks. A config of thousands of
    /// columns asks it once for every column.
    fn names_above(&self) -> impl Iterator<Item = &str> {
        let row = self.row_columns.as_deref().unwrap_or_default();
        self.declared_listing
            .iter()
            .filter(move |(name, pool)| {
                *pool == self.current_pool || (pool.is_none() && row.contains(name))
            })
            .map(|(name, _)| name.as_str())
    }

    /// Is this a name something declared above can be read by: a column, `Name.field` of a record or
    /// of a pool with `per=`, a flag column, or a built-in such as `_count`?
    fn known(&self, name: &str) -> bool {
        is_row_builtin(name) || self.names_above().any(|n| n == name)
    }

    /// `Declared above: …` over that list, cut at six like every list a note prints.
    fn declared_above_note(declared: &[String]) -> String {
        let names: Vec<&str> = declared.iter().map(String::as_str).collect();
        format!("Declared above: {}.", candidates(&names))
    }

    /// One name for the TDC308 listing, under the pool being walked — see `declared_listing`.
    fn list_declared(&mut self, name: String) {
        self.declared_listing
            .push((name, self.current_pool.clone()));
    }

    /// The same, for a condition that decides a column while that column is BUILT.
    ///
    /// It carries the names declared above it, because those are the only ones it can read —
    /// see `declared_above` for the two answers the engines gave before this existed.
    /// Snapshotted rather than read at the end: `declared_names` keeps growing, and this
    /// sequence's own name is not on it yet, which is exactly the line the rule draws.
    fn defer_build_condition(
        &mut self,
        expression: String,
        at: Pos,
        extra: Option<&'static str>,
        attribute: &'static str,
    ) {
        let listing = self.declared_above_listing();
        let above = DeclaredAbove {
            names: self.declared_names.clone(),
            listing,
        };
        self.pending_expressions.push((
            self.diagnostics.len(),
            expression,
            at,
            false,
            self.expr_scope.clone(),
            extra,
            Some(above),
            BTreeSet::new(),
            BTreeSet::new(),
            attribute,
        ));
    }

    /// The little language, wherever it is written.
    ///
    /// `if=` is the oldest home and its wording is quoted in the docs, so it keeps the
    /// default. `expr=`, `filter=` and a distribution parameter reach the same evaluator and
    /// so have to be refused by the same list — until they were wired in here, a misspelled
    /// function passed `check` and killed the run with a bare `unknown function`.
    fn check_if_expression(&mut self, expression: &str, at: Pos) {
        self.check_expression_at(expression, at, "if expression", "an");
    }

    fn check_expression_at(&mut self, expression: &str, at: Pos, label: &str, article: &str) {
        match expr::parse(expression) {
            Ok(parsed) => {
                let mut site = ExprSite {
                    label,
                    article,
                    no_prev: if label.ends_with("parameter") {
                        Some(expr::evaluate::PREV_NOT_IN_PARAMETER)
                    } else if label.starts_with("expr=") {
                        None
                    } else {
                        Some(expr::evaluate::PREV_NOT_IN_CONDITION)
                    },
                    list_places: Vec::new(),
                };
                self.check_expr_node(&parsed, at, &mut site);
            }
            // An expression that is complete and then continues — `A B`, `A , B`, `A ;` — is
            // not a condition. The reference used to hand it to its parser library and repeat
            // whatever that called the node; worse, the library dropped a trailing `;` and let
            // `if="A ;"` RUN. One sentence for the shape now, in all five.
            //
            // An entity still explains it first when there is one: `A &gt; 5` is one mistake
            // with one cause, and which half of it a given parser trips over is an accident of
            // that parser.
            Err(e) if e.message() == expr::NOT_ONE_EXPRESSION && xml_entity(expression).is_none() => {
                let word = word_operator_hint(expression);
                self.error(
                    "TDC100",
                    format!(
                        "invalid {label} \"{}\": {}",
                        clip(expression),
                        expr::NOT_ONE_EXPRESSION
                    ),
                    word.as_deref().unwrap_or(
                        "Write ONE condition. Two expressions side by side, or a stray \";\" or \
                         \",\" left after one, is not something TDC reads.",
                    ),
                    at,
                );
            }
            Err(e) => match xml_entity(expression) {
                None => self.error(
                    "TDC100",
                    format!(
                        "invalid {} \"{}\": {}",
                        label,
                        clip(expression),
                        e.message()
                    ),
                    // The reference checks the NESTING before it parses, so the two have separate notes: a condition nested past the ceiling is a generated one, and a condition that will not parse wants the operator table. Here both arrive as one parser error, so they are told apart by what the parser said.
                    if e.message().contains("nests deeper than") {
                        "A real condition nests a handful of parentheses; this looks generated."
                    } else {
                        "See the operator table: https://nickliapin.github.io/tdcv2/docs/core-concepts/output-formatting"
                    },
                    at,
                ),
                Some((found, means)) => self.error(
                    "TDC100",
                    format!(
                        "invalid {} \"{}\": nothing is expanded here, \
                         so \"{}\" is {} literal characters, not \"{}\"",
                        label,
                        clip(expression),
                        found,
                        found.len(),
                        means
                    ),
                    &format!(
                        "write {means} directly — TDC reads the characters as typed, \
                         and the raw character is what the expression parser reads"
                    ),
                    at,
                ),
            },
        }
    }

    /// Every operator in a parsed condition, checked against the ones the engine
    /// implements.
    ///
    /// A parser that is more permissive than the evaluator is a trap: the config
    /// is accepted, and the operator it asked for is quietly not the operator it
    /// gets.
    fn check_expr_node<'n>(&mut self, node: &'n expr::Expr, at: Pos, site: &mut ExprSite<'_, 'n>) {
        let (label, article) = (site.label, site.article);
        match node {
            expr::Expr::Array(items) => {
                // Reached only when nothing marked it as an `in` right-hand
                // side: the Binary arm checks its own right operand first.
                self.error(
                    "TDC259",
                    "a [list] is only allowed on the right of \"in\"".to_string(),
                    "Write Country in [US, CA, MX]. A list has no meaning on its own.",
                    at,
                );
                for item in items {
                    self.check_expr_node(item, at, site);
                }
            }
            expr::Expr::Conditional(..) => {
                let (arms, otherwise) = arms_of(node);
                for (test, answer) in arms {
                    self.check_expr_node(test, at, site);
                    self.check_expr_node(answer, at, site);
                }
                self.check_expr_node(otherwise, at, site);
            }
            expr::Expr::Binary(..) => {
                let chain = chain_of(node);
                for next in chain.operators.iter().rev() {
                    self.check_operator(*next, at, site);
                }
                self.check_expr_node(chain.first, at, site);
                for next in chain.operators {
                    match next.right {
                        // The one place a list belongs: check its items, not it.
                        expr::Expr::Array(items) if next.op == "in" => {
                            for item in items {
                                self.check_expr_node(item, at, site);
                            }
                        }
                        right => self.check_expr_node(right, at, site),
                    }
                }
            }
            expr::Expr::Call(name, args) => {
                match tables::EXPR_FUNCTIONS.iter().find(|(n, _, _)| n == name) {
                    None => {
                        let planned = tables::PLANNED_EXPR_FUNCTIONS.contains(&name.as_str());
                        self.error_near(
                            "TDC257",
                            if planned {
                                format!("{name}() is not available yet in {article} {label}")
                            } else {
                                format!("unknown function \"{name}\" in {article} {label}")
                            },
                            &if planned {
                                format!(
                                    "TDC computes its own mathematics rather than calling each \
                                     language's, because the libms disagree in the last bit and a \
                                     comparison turns that bit into a different row. So {name} \
                                     arrives once it has been built and pinned to its bits in all \
                                     five implementations, not before. Available today: {}.",
                                    tables::EXPR_FUNCTION_NAMES.join(", ")
                                )
                            } else {
                                format!("Available: {}.", tables::EXPR_FUNCTION_NAMES.join(", "))
                            },
                            at,
                            &if planned {
                                // Not available, and not a typo either. Someone writing `airy(x)`
                                // knows what they meant, and "did you mean abs?" is worse than
                                // saying nothing.
                                String::new()
                            } else {
                                let names: Vec<String> = tables::EXPR_FUNCTION_NAMES
                                    .iter()
                                    .map(|n| (*n).to_string())
                                    .collect();
                                crate::errors::closest_match(name, &names)
                            },
                        );
                        return;
                    }
                    Some(&(_, low, high)) => {
                        let n = args.len();
                        if n < low || n > high {
                            let wants = if high == usize::MAX {
                                format!("at least {low}")
                            } else if low == high {
                                format!("exactly {low}")
                            } else {
                                format!("{low} to {high}")
                            };
                            let plural = if high == 1 { "" } else { "s" };
                            self.error(
                                "TDC258",
                                format!("{name}() takes {wants} argument{plural}, got {n}"),
                                "",
                                at,
                            );
                        }
                    }
                }
                if LIST_RETURNING_FUNCTIONS.contains(&name.as_str())
                    && !site
                        .list_places
                        .iter()
                        .any(|place| std::ptr::eq(*place, node))
                {
                    self.error(
                        "TDC259",
                        format!("{name}() makes a list, and a single value is read here"),
                        "Take one part with at(split(Items, \",\"), 0), count them with \
                         count(split(Items, \",\")), or write them back as text with \
                         join(split(Items, \",\"), \" \"). On the right of \"in\" it is the list \
                         to look in.",
                        at,
                    );
                }
                if name == "prev" {
                    if let Some(why) = site.no_prev {
                        self.error("TDC331", why.to_string(), "", at);
                    }
                }
                if name == "at" {
                    self.check_at_call(args, at);
                }
                for subject in pool_reads::list_subjects(name, args) {
                    mark_list_place(subject, &mut site.list_places);
                }
                for arg in args {
                    self.check_expr_node(arg, at, site);
                }
            }
            expr::Expr::Computed(_) => {
                self.error(
                    "TDC103",
                    // The message is BUILT from the site, like every other complaint in this
                    // walk: `article` and `label` are the caller's ("an if expression", "a
                    // mean= parameter"). Written as a literal it printed the two braces
                    // themselves -- "not supported in {article} {label}" -- reaching the user
                    // as the template rather than the sentence.
                    format!("computed member access is not supported in {article} {label}"),
                    "Use plain dotted access like Gender.Male or Person.FirstName.",
                    at,
                );
            }
            expr::Expr::Unary(op, operand) => {
                if !tables::SUPPORTED_UNARY_OPERATORS.contains(&op.as_str()) {
                    self.error(
                        "TDC102",
                        format!("unsupported unary operator \"{op}\" in {article} {label}"),
                        &format!(
                            "Supported unary operators: {}.",
                            tables::SUPPORTED_UNARY_OPERATORS.join(" ")
                        ),
                        at,
                    );
                }
                self.check_expr_node(operand, at, site);
            }
            _ => {}
        }
    }

    /// One operator on its own; what stands on its sides is checked after it.
    fn check_operator<'n>(&mut self, next: Operator<'n>, at: Pos, site: &mut ExprSite<'_, 'n>) {
        let (Operator { op, left, right }, label, article) = (next, site.label, site.article);
        if op == "in" {
            mark_list_place(right, &mut site.list_places);
        }
        if !tables::SUPPORTED_BINARY_OPERATORS.contains(&op) {
            self.error_near(
                "TDC101",
                format!("unsupported operator \"{op}\" in {article} {label}"),
                &format!(
                    "Supported binary operators: {}. Functions: {}. Anything an \
                     expression cannot say, a <compute> sequence can — it has integer \
                     division, remainders, string surgery and checksums — and the \
                     sequence it produces is what if= then compares.",
                    tables::SUPPORTED_BINARY_OPERATORS.join(" "),
                    tables::EXPR_FUNCTION_NAMES.join(", ")
                ),
                at,
                &{
                    let ops: Vec<String> = tables::SUPPORTED_BINARY_OPERATORS
                        .iter()
                        .map(|o| (*o).to_string())
                        .collect();
                    let near = crate::errors::closest_match(op, &ops);
                    if near == op {
                        String::new()
                    } else {
                        near
                    }
                },
            );
        }
        self.check_ordering(op, left, right, at);
    }

    fn check_ordering(&mut self, op: &str, left: &expr::Expr, right: &expr::Expr, at: Pos) {
        let Some((message, hint)) = ordering::complaint(op, left, right, &self.date_columns) else {
            return;
        };
        let twice = self.diagnostics.iter().any(|d| {
            d.code == "TDC344" && d.message == message && (d.line, d.column) == (at.line, at.column)
        });
        if !twice {
            self.error("TDC344", message, &hint, at);
        }
    }

    /// `at(subject, index)`, checked before the run rather than during it.
    ///
    /// Both halves are provable from the text alone. A name that no `repeat=`
    /// stands behind is one STRING on every row, so `at(Items, 1)` can only ever
    /// answer with nothing, and that nothing is indistinguishable from a
    /// legitimately short row. An index written out as `-1`, `1.5` or `"one"` is
    /// the same kind of mistake one level down.
    ///
    /// The engine refuses both at run time as well; this is the earlier,
    /// better-placed half of the same rule, because `check` points at the
    /// character.
    fn check_at_call(&mut self, args: &[expr::Expr], at: Pos) {
        if args
            .first()
            .is_some_and(|subject| provably_not_a_list(subject, &self.list_columns))
        {
            self.error(
                "TDC260",
                "at() needs a list, and this argument is a single value".to_string(),
                "Only what repeat= makes is a list. Cut a single value into one first: \
                 at(split(Items, \",\"), 1).",
                at,
            );
        }
        if let Some(bad) = args.get(1).and_then(bad_index_literal) {
            self.error(
                "TDC261",
                format!("at() index must be a whole number of zero or more, not {bad}"),
                "Elements count from zero: at(list, 0) is the first. Past the end is empty text \
                 — ask count(list) first.",
                at,
            );
        }
    }

    // ── still to port ────────────────────────────────────────────────────────

    /// A `<compute>` sequence's tree, checked against everything declared so far.
    ///
    /// Its `<field>` references can only name a sequence that already exists —
    /// the value is derived from the row, and a row is built in declaration
    /// order.
    fn check_compute_body(&mut self, sequence: &Element) {
        for child in &sequence.children {
            if child.kind != Kind::OpenClose || child.name != "compute" {
                continue;
            }
            let mut known = self.declared_names.clone();
            known.extend(ROW_BUILTINS.iter().map(|b| (*b).to_string()));
            compute_check::ComputeCheck::new(&mut self.diagnostics).check(child, Some(&known));
        }
    }
}

/// The functions that hand back a list. `at` reads one, and nothing else does
/// today; when a second joins, it goes here and the check above stays put.
const LIST_RETURNING_FUNCTIONS: [&str; 1] = ["split"];

/// Where an expression stands, and what may stand where inside it.
struct ExprSite<'s, 'n> {
    label: &'s str,
    article: &'s str,
    /// Why `prev()` cannot be read here, when it cannot. A formula answers for itself.
    no_prev: Option<&'static str>,
    /// The nodes a list MADE by a function may stand at — see [`mark_list_place`].
    list_places: Vec<&'n expr::Expr>,
}

/// `node` may be a list — and, when it is a ternary, so may either of its branches.
fn mark_list_place<'n>(node: &'n expr::Expr, places: &mut Vec<&'n expr::Expr>) {
    let mut rest = node;
    while let expr::Expr::Conditional(_, yes, no) = rest {
        places.push(rest);
        mark_list_place(yes, places);
        rest = no;
    }
    places.push(rest);
}

/// Whether a subexpression can be shown, from the text alone, never to be a list.
///
/// A name is one unless it names a list column — a `repeat=` sequence or a per-row pool's field
/// — which hands the list functions its elements.
fn provably_not_a_list(node: &expr::Expr, lists: &BTreeSet<String>) -> bool {
    match node {
        expr::Expr::Name(name) | expr::Expr::Member(name) => !lists.contains(name),
        expr::Expr::Num(_)
        | expr::Expr::Int(_)
        | expr::Expr::Str(_)
        | expr::Expr::Bool(_)
        | expr::Expr::Null => true,
        expr::Expr::Call(name, _) => !LIST_RETURNING_FUNCTIONS.contains(&name.as_str()),
        _ => false,
    }
}

/// A written-out index that is not one, as it should read back in the message.
fn bad_index_literal(node: &expr::Expr) -> Option<String> {
    match node {
        expr::Expr::Str(s) => Some(format!("\"{s}\"")),
        expr::Expr::Int(n) if *n < 0 => Some(n.to_string()),
        expr::Expr::Int(_) => None,
        expr::Expr::Num(d) if d.fract() != 0.0 || *d < 0.0 => Some(numbers::to_text(*d)),
        expr::Expr::Num(_) => None,
        // A parser that does not fold a sign into the literal leaves a minus in
        // front of it; this one folds, so the branch is a belt to the braces.
        expr::Expr::Unary(op, operand) if op == "-" => match operand.as_ref() {
            expr::Expr::Int(n) => Some(format!("-{n}")),
            expr::Expr::Num(d) => Some(format!("-{}", numbers::to_text(*d))),
            _ => None,
        },
        _ => None,
    }
}

/// The XML entities somebody writes in an expression, and what they meant.
///
/// The config LOOKS like XML, so `filter="price &lt;= Budget"` is what a careful
/// person writes. TDC does not expand entities, so the parser sees nine characters
/// where a `<` was meant and reports the character it tripped over, which tells
/// the reader nothing about what to change.
fn xml_entity(expression: &str) -> Option<(&'static str, &'static str)> {
    const ENTITIES: [(&str, &str); 5] = [
        ("&lt;", "<"),
        ("&gt;", ">"),
        ("&amp;", "&"),
        ("&quot;", "\""),
        ("&apos;", "'"),
    ];
    ENTITIES
        .into_iter()
        .find(|(found, _)| expression.contains(found))
}

/// The hint for a condition joined by a word, as Python and SQL join theirs.
///
/// `A != 1 and B != 2` reads as three expressions side by side, so without this the author is told
/// to write one condition while looking at what they believe is one. Asked only once the
/// expression has failed to be a single one, and never inside quotes, so `A == "salt and pepper"`
/// and a sequence called `and` are left alone.
fn word_operator_hint(expression: &str) -> Option<String> {
    // Quoted strings out, as `"[^"]*"|'[^']*'` takes them: an unclosed quote stays as it is.
    let mut unquoted = String::new();
    let mut rest = expression;
    while let Some(open) = rest.find(['"', '\'']) {
        let quote = &rest[open..=open];
        let after = &rest[open + 1..];
        unquoted.push_str(&rest[..open]);
        unquoted.push(' ');
        rest = match after.find(quote) {
            Some(close) => &after[close + 1..],
            None => after,
        };
    }
    unquoted.push_str(rest);
    let has = |wanted: &str| {
        unquoted
            .split(|c: char| !(c.is_ascii_alphanumeric() || matches!(c, '_' | '$' | '.')))
            .any(|word| word.eq_ignore_ascii_case(wanted))
    };
    let mut advice = Vec::new();
    if has("and") {
        advice.push("&& instead of \"and\"");
    }
    if has("or") {
        advice.push("|| instead of \"or\"");
    }
    (!advice.is_empty()).then(|| format!("Write {}.", advice.join(", and ")))
}

/// The names a `<line each="…">` walks — a pool among them is read by being printed.
/// The names a `<line each="…">` or `<group each="…">` walks, at any depth — a pool among them is
/// read by being printed.
fn each_pools(block: Option<&Element>) -> BTreeSet<String> {
    let mut out = BTreeSet::new();
    for item in block.map(|b| b.children.as_slice()).unwrap_or_default() {
        if item.kind != Kind::OpenClose || (item.name != "line" && item.name != "group") {
            continue;
        }
        let each = item.attr_value("each").unwrap_or("").trimmed();
        if !each.is_empty() {
            out.insert(each.to_string());
        }
        if item.name == "group" {
            out.extend(each_pools(Some(item)));
        }
    }
    out
}

/// What the groups around a line publish: names, the lists they walk, and whether any walks.
///
/// A `<group each="Depts">` puts its element in scope for every line inside it, nested groups
/// included, so `${{Depts.name}}` and `if="Doctors.dept.id == Depts.id"` are names there.
#[derive(Default)]
struct OutputScope {
    names: BTreeSet<String>,
    walked: Vec<String>,
    each: bool,
    /// Inside a fixture. Its structure is checked during the `<env>` walk; here only what the
    /// lines SAY is checked, once every sequence is declared.
    fixture: bool,
}

/// The first `<data name="…">` anywhere inside, or `None`.
fn first_named_data(container: &Element) -> Option<String> {
    for child in &container.children {
        if child.kind == Kind::Data {
            if let Some(name) = child
                .attr_value("name")
                .map(whitespace::trim)
                .filter(|n| !n.is_empty())
            {
                return Some(name.to_string());
            }
        } else if child.kind == Kind::OpenClose {
            if let Some(found) = first_named_data(child) {
                return Some(found);
            }
        }
    }
    None
}

/// Every list a `${{…}}` can name, by the path it is named with, and its separator.
///
/// Only lists whose separator the config states plainly are known: a `<sequence>` whose single
/// `<gen>` repeats, a pool field of that shape, and the same field read through a reference to
/// the pool (`D.languages`) or on a line walking it (`Doctors.languages`), one nested level
/// included (`Doctors.dept.tags`).
fn list_separators(env: Option<&Element>) -> BTreeMap<String, String> {
    fn sequences_of(container: &Element) -> Vec<&Element> {
        let mut out = Vec::new();
        for child in &container.children {
            if child.kind != Kind::OpenClose {
                continue;
            }
            match child.name.as_str() {
                "sequence" => out.push(child),
                "uniq" | "distinct" => out.extend(sequences_of(child)),
                _ => {}
            }
        }
        out
    }
    fn lists_of(
        sequences: &[&Element],
        pool_lists: &BTreeMap<String, BTreeMap<String, String>>,
    ) -> BTreeMap<String, String> {
        let mut own = BTreeMap::new();
        for seq in sequences {
            let name = seq.attr_value("name").unwrap_or("").trimmed();
            let gens: Vec<&Element> = seq.children.iter().filter(|c| is_gen(c)).collect();
            if name.is_empty() || gens.len() != 1 {
                continue;
            }
            let gen = gens[0];
            if !gen.attr_value("repeat").unwrap_or("").trimmed().is_empty() {
                let separator = gen
                    .attr_value("separator")
                    .unwrap_or(repeat::DEFAULT_SEPARATOR);
                own.insert(name.to_string(), separator.to_string());
            } else if gen.attr_value("type") == Some("pool") {
                // A record drawn from another pool carries that pool's lists one level down.
                let other = gen.attr_value("value").unwrap_or("").trimmed();
                for (field, separator) in pool_lists.get(other).into_iter().flatten() {
                    own.insert(format!("{name}.{field}"), separator.clone());
                }
            }
        }
        own
    }

    let mut lists = BTreeMap::new();
    let Some(env) = env else {
        return lists;
    };
    let mut pool_lists: BTreeMap<String, BTreeMap<String, String>> = BTreeMap::new();
    for pool in &env.children {
        if pool.kind != Kind::OpenClose || pool.name != "pool" {
            continue;
        }
        let pool_name = pool.attr_value("name").unwrap_or("").trimmed().to_string();
        if pool_name.is_empty() {
            continue;
        }
        let own = lists_of(&sequences_of(pool), &pool_lists);
        for (field, separator) in &own {
            lists.insert(format!("{pool_name}.{field}"), separator.clone());
        }
        pool_lists.insert(pool_name, own);
    }
    lists.extend(lists_of(&sequences_of(env), &pool_lists));
    lists
}

/// A separator `json:` can carry. The argument is trimmed, a `|` starts the next filter and a
/// `}` ends the reference, so a list joined with any of those cannot be named after the colon.
fn json_writable(separator: &str) -> bool {
    !separator.trimmed().is_empty() && !separator.contains('|') && !separator.contains('}')
}

/// TDC312: `(message, hint)` per `${{List | json}}` not splitting on the list's separator.
///
/// A `repeat=` column is a LIST joined into one cell, and `| json` reads text: without its
/// argument it prints the whole cell as one string, and with another separator a one-element
/// array. Both produce a file that parses, so the mistake would surface only in its reader.
/// `walked` are the lists an `each` line and its groups walk: there a name is the ELEMENT.
fn json_lists(
    text: &str,
    lists: &BTreeMap<String, String>,
    walked: &[String],
) -> Vec<(String, String)> {
    let mut out = Vec::new();
    if lists.is_empty() {
        return out;
    }
    for body in interpolations(text) {
        let mut pieces = body.split('|');
        let name = pieces.next().unwrap_or("").trimmed().to_string();
        let Some(separator) = lists.get(&name) else {
            continue;
        };
        if walked.contains(&name) {
            continue;
        }
        for piece in pieces {
            let (kind, arg) = match piece.find(':') {
                Some(colon) => (&piece[..colon], Some(&piece[colon + 1..])),
                None => (piece, None),
            };
            if kind.trimmed() != "json" {
                continue;
            }
            let arg = arg.map(whitespace::trim);
            // `json:` with nothing after it is TDC273's to report, and one complaint is enough.
            if arg == Some("") {
                continue;
            }
            let want = separator.trimmed();
            if arg == Some(want) {
                continue;
            }
            let message = match arg {
                None => format!(
                    "\"{name}\" is a list joined with \"{separator}\", and | json prints it as one \
                     string"
                ),
                Some(arg) => format!(
                    "| json:{arg} splits on \"{arg}\", but \"{name}\" is joined with \"{separator}\""
                ),
            };
            let hint = if json_writable(separator) {
                format!("Write ${{{{{name} | json:{want}}}}} for a JSON array of its elements.")
            } else {
                format!(
                    "\"{separator}\" cannot be written after json: — give the list another \
                     separator=, such as \";\"."
                )
            };
            out.push((message, hint));
        }
    }
    out
}

/// The `${{…}}` bodies in a piece of text — `\$\{\{([^}]+)}}` read by hand.
fn interpolations(text: &str) -> Vec<String> {
    let chars: Vec<char> = text.chars().collect();
    let mut result = Vec::new();
    let mut i = 0;
    while i + 3 < chars.len() {
        if chars[i] != '$' || chars[i + 1] != '{' || chars[i + 2] != '{' {
            i += 1;
            continue;
        }
        // `[^}]+` — the body stops at the first closing brace, so an unbalanced
        // marker is simply not a marker.
        let start = i + 3;
        let mut end = start;
        while end < chars.len() && chars[end] != '}' {
            end += 1;
        }
        if end > start && end + 1 < chars.len() && chars[end + 1] == '}' {
            result.push(chars[start..end].iter().collect());
            i = end + 2;
        } else {
            i += 1;
        }
    }
    result
}

/// How many different values this generator can offer, when the config alone says so.
///
/// `None` means "not knowable here" — never a guess. A pack file, a regex or a date shape is
/// read while generating, so those fall to the run-time refusal instead.
fn distinct_pool_size(gen_type: Option<&str>, attrs: &Attrs) -> Option<usize> {
    let value = attrs.get("value").map(|v| v.trimmed()).unwrap_or("");
    if value.is_empty() {
        return None;
    }
    match gen_type {
        Some("text") => Some(
            value
                .split(',')
                .map(whitespace::trim)
                .collect::<std::collections::BTreeSet<_>>()
                .len(),
        ),
        // A one-character symbol draws from its inline set, so the set IS the pool. Only the
        // plain shape is counted: a named `alphabet`, `include`/`exclude`, or a length above
        // one all change the answer, and a refusal built on a guess is worse than no refusal.
        Some("symbol") => {
            let plain = blank(attrs.get("alphabet"))
                && blank(attrs.get("include"))
                && blank(attrs.get("exclude"))
                && matches!(
                    attrs.get("length").map(|v| v.trimmed()).unwrap_or(""),
                    "" | "1"
                );
            if !plain {
                return None;
            }
            crate::unicode::char_set::parse(value).ok().map(|chars| {
                chars
                    .into_iter()
                    .collect::<std::collections::BTreeSet<_>>()
                    .len()
            })
        }
        Some("number") => {
            let dots = value.find("..")?;
            if !blank(attrs.get("decimals")) {
                return None;
            }
            // Only whole-number ranges have a countable pool.
            let lo: i64 = value[..dots].trimmed().parse().ok()?;
            let hi: i64 = value[dots + 2..].trimmed().parse().ok()?;
            if hi < lo {
                return None;
            }
            Some((hi - lo + 1) as usize)
        }
        _ => None,
    }
}

/// A generator type on which `repeat=` is refused, and why.
fn repeat_unsupported_reason(gen_type: Option<&str>) -> Option<&'static str> {
    match gen_type {
        Some("increment" | "decrement" | "timeseries" | "pattern") => Some(
            "its value depends on the row index, which a variable-length list makes unknowable",
        ),
        _ => None,
    }
}

/// A length is a positive integer, a `min-max` range, or a comma-separated list
/// of those.
fn is_valid_length(raw: &str) -> bool {
    raw.split(',').all(|part| {
        let p = part.trimmed();
        let bounds: Vec<i32> = p
            .split('-')
            .filter(|n| n.trimmed().bytes().all(|b| b.is_ascii_digit()))
            .filter_map(|n| n.trimmed().parse().ok())
            .collect();
        bounds.len() == p.split('-').count()
            && match bounds[..] {
                [one] => one > 0,
                [least, most] => least > 0 && least <= most,
                _ => false,
            }
    })
}

fn is_http_url(value: &str) -> bool {
    let Some(rest) = value
        .strip_prefix("http://")
        .or_else(|| value.strip_prefix("https://"))
    else {
        return false;
    };
    // A host, and something that is not another scheme separator.
    let host = rest.split(['/', '?', '#']).next().unwrap_or("");
    // A backslash before the path: the reference's URL parser reads it as `/`,
    // so the signed path would not be the one sent. Refused in all five.
    !host.is_empty() && !host.contains('\\')
}

/// The first date attribute a complaint should point at, in the order the
/// reference tries them.
fn primary_date_attr(attrs: &Attrs) -> &'static str {
    for name in ["value", "range", "from", "to", "oldest", "youngest"] {
        if attrs.contains_key(name) {
            return name;
        }
    }
    "value"
}

/// Does the walk, as written, hold none of the days `weekdays=` keeps?
///
/// Asked only of dates written out in the config. `today`, `birth` and a date with no range at
/// all depend on the clock, so the run answers for them; a range that does not read or runs
/// backwards has its own diagnostic.
fn walks_no_such_day(attrs: &Attrs) -> bool {
    let value = attrs.get("value").map_or("", |v| v.trimmed());
    if matches!(value, "today" | "now" | "birth")
        || (value.is_empty() && !attrs.contains_key("from") && !attrs.contains_key("range"))
    {
        return false;
    }
    date::gen::date_axis(attrs, Some("en"), 0).is_ok_and(|axis| axis.size == Some(0))
}

/// What is wrong with the dates a `<gen type="date">` names, or `None`.
fn date_values_problem(attrs: &Attrs) -> Option<String> {
    let fail = |e: crate::engine::EngineError| Some(e.message().to_string());

    let walked = attrs.get("order").map(|o| o.trimmed()) == Some("sequential");
    match (attrs.get("from"), attrs.get("to")) {
        (Some(from), Some(to)) => {
            if let Err(e) = date::parse::date_time(from) {
                return fail(e);
            }
            if let Err(e) = date::parse::date_time(to) {
                return fail(e);
            }
        }
        // An OPEN walk is its start and nothing else, so the start is read here too. Only
        // the pair used to be, and `from="2026-13-01"` with no `to=` passed `check` and then
        // stopped the run with no code. A lone end on a DRAWN date is TDC150's to report.
        (Some(from), None) if walked => {
            if let Err(e) = date::parse::date_time(from) {
                return fail(e);
            }
        }
        _ => {}
    }
    if let Some(range) = attrs.get("range") {
        if let Err(e) = date::parse::range(range) {
            return fail(e);
        }
    }

    let value = attrs.get("value").map(|v| v.trimmed()).unwrap_or("");
    if !value.is_empty() && !matches!(value, "birth" | "today" | "now") {
        let parsed = if value.contains("..") {
            date::parse::range(value).map(|_| ())
        } else {
            date::parse::date_time(value).map(|_| ())
        };
        if let Err(e) = parsed {
            return fail(e);
        }
    }
    // Ages are read whatever value= says: two inverted ones are a mistake on the page even
    // when the value beside them is misspelt.
    if let Err(e) = date::gen::check_birth_ages(attrs) {
        return fail(e);
    }
    None
}

/// The value, or `None` when it is absent or nothing but space.
fn trim_to_none(value: Option<&String>) -> Option<&str> {
    let trimmed = value?.trimmed();
    (!trimmed.is_empty()).then_some(trimmed)
}

/// What `string.IsNullOrWhiteSpace` means in the reference: absent, or nothing
/// but space.
fn blank<S: AsRef<str>>(value: Option<S>) -> bool {
    match value {
        None => true,
        Some(v) => v.as_ref().trimmed().is_empty(),
    }
}

fn split_count(value: &str) -> usize {
    value.split(',').count()
}

/// Names the engine owns; a sequence may not claim one.
pub const BUILTINS: [&str; 6] = ["_count", "_first", "_item", "_item_id", "_last", "_total"];

pub fn is_builtin(name: &str) -> bool {
    BUILTINS.contains(&name)
}

/// The names every row has. `_item` and `_item_id` are not among them: they exist only where a
/// line or a group walks a list with `each=`, which publishes them itself. Read anywhere else they
/// resolved to nothing and were printed as written — refused by the reference, and accepted here.
pub const ROW_BUILTINS: [&str; 4] = ["_count", "_first", "_last", "_total"];

pub fn is_row_builtin(name: &str) -> bool {
    ROW_BUILTINS.contains(&name)
}

/// `true` or `false` in any case, with spaces around it: how `uniq=` and a case's `anomaly=`
/// are read.
fn any_case_boolean(word: &str) -> bool {
    let word = word.trimmed();
    word.eq_ignore_ascii_case("true") || word.eq_ignore_ascii_case("false")
}

/// The end of a placement sentence, by where the `<gen>` stands.
fn place_where(place: &str) -> &'static str {
    match place {
        "branch" => "be the fallback branch of a conditional sequence",
        "case" => "sit inside a <case>",
        "part" => "be one part of a composed <sequence>",
        _ => "be a field of a compound <sequence>",
    }
}

/// A body's own names in the order the reference declares them, all ahead of the sequence's
/// name: the `anomaly_flag=` of every `<gen>`, then the fields — the fields of one record are built
/// together, so none is above another — and after them the named `<data>`s.
/// A body with `if=` branches has no gen fields — a name on a branch is refused and declares
/// nothing — and its constants were declared before its branches were checked, so it lists
/// only the branches' flags. A body with no `<gen>` at all declares no field: there is no
/// value for a constant to stand beside.
fn body_listing(seq: &Element, name: &str) -> Vec<String> {
    let mut gens: Vec<&Element> = Vec::new();
    let mut constants: Vec<String> = Vec::new();
    for child in &seq.children {
        let wrapped: Vec<&Element> = if child.kind == Kind::OpenClose && child.name == "distinct" {
            child.children.iter().collect()
        } else {
            vec![child]
        };
        for element in wrapped {
            if is_gen(element) {
                gens.push(element);
            } else if let Some(field) = constant_field_name(element) {
                constants.push(format!("{name}.{field}"));
            }
        }
    }
    let flag = |gen: &Element| {
        gen.attr_value("anomaly_flag")
            .map(whitespace::trim)
            .filter(|f| !f.is_empty())
            .map(str::to_string)
    };
    if gens.iter().any(|g| g.attr_value("if").is_some()) {
        return gens.iter().filter_map(|g| flag(g)).collect();
    }
    if gens.is_empty() {
        return Vec::new();
    }
    let mut listing: Vec<String> = gens.iter().filter_map(|g| flag(g)).collect();
    for gen in &gens {
        if let Some(field) = gen.attr_value("name").filter(|f| !f.trimmed().is_empty()) {
            let field = format!("{name}.{field}");
            if !listing.contains(&field) {
                listing.push(field);
            }
        }
    }
    listing.extend(constants);
    listing
}

/// Whether a sequence body writes a `<data>` with text beside its generators, directly or
/// inside a `<distinct>` — the literal that makes a body compose a value of its own.
fn has_data_literal(seq: &Element) -> bool {
    seq.children.iter().any(|child| {
        (child.kind == Kind::Data && child.name == "data" && !child.text.is_empty())
            || (child.kind == Kind::OpenClose
                && child.name == "distinct"
                && has_data_literal(child))
    })
}

/// What a `<sequence>` is, for the placement rules: conditional, simple, or a record.
///
/// The reference's reading: any `if=` makes it conditional; every gen named makes it
/// compound; more than one gen, or a `<data>` with text beside them, composed; one unnamed gen
/// alone, simple.
fn sequence_shape(seq: &Element) -> &'static str {
    let gens = sequence_gens(seq);
    let literal = has_data_literal(seq);
    if gens.iter().any(|g| g.attr_value("if").is_some()) {
        return "conditional";
    }
    let named = gens
        .iter()
        .filter(|g| g.attr_value("name").is_some())
        .count();
    // Every <gen> named and a literal beside them is composed: the literal is the value
    // (`composes_own_value` builds it so), and calling it a compound refused it as a parent for
    // having none.
    if named == gens.len() && !literal {
        "compound"
    } else if gens.len() > 1 || literal {
        "composed"
    } else {
        "simple"
    }
}

/// Where one `<gen>` stands, given what its enclosing element is.
fn gen_place(shape: Option<&str>, gen: &Element) -> &'static str {
    match shape {
        Some("case") => "case",
        Some("conditional") => "branch",
        Some("composed" | "compound") => {
            if gen.attr_value("name").is_some() {
                "field"
            } else {
                "part"
            }
        }
        _ => "sequence",
    }
}

impl Validator<'_> {
    /// `parent=` on a column built for the whole run — `running`, `stat`, or a formula
    /// that reads `prev()` (TDC315).
    ///
    /// The four derived columns used to skip the parent filter altogether: the column came
    /// out on every row and `check` called the config valid. A plain formula and a date
    /// offset read only their own row, so they now follow the parent. These three read the
    /// rows around this one, and "only the rows the parent picked" could mean two different
    /// columns — so it is refused rather than guessed, with the form that says which.
    fn check_parent_on_whole_column(&mut self, open: &Element, parent: &str) {
        let gens: Vec<&Element> = open.children.iter().filter(|c| is_gen(c)).collect();
        // Only the whole-sequence form: a branch or a part already meets TDC295.
        let [gen] = gens.as_slice() else {
            return;
        };
        if gen.attr_value("if").is_some() || gen.attr_value("name").is_some() {
            return;
        }
        let gen_type = gen.attr_value("type").unwrap_or("");
        let prev = gen_type == "formula"
            && expr::parse(gen.attr_value("expr").unwrap_or("")).is_ok_and(|p| calls_prev(&p));
        if gen_type != "running" && gen_type != "stat" && !prev {
            return;
        }
        let what = if prev {
            "a formula that reads prev()".to_string()
        } else {
            format!("a type=\"{gen_type}\" column")
        };
        let reads = if gen_type == "stat" {
            "every row of the run"
        } else {
            "the rows before this one"
        };
        let hint = if prev {
            "Write the condition into the expression instead: expr=\"Status == 'paid' ? \
             prev(Total, 0) + Amount : prev(Total, 0)\" carries the total over the rows it skips."
                .to_string()
        } else {
            let kind = if gen_type == "stat" {
                "statistic"
            } else {
                "running total"
            };
            format!(
                "Put parent=\"{parent}\" on the column it reads (of=) instead: a {kind} skips \
                 an empty cell, so it then covers exactly the rows the parent picked."
            )
        };
        self.error(
            "TDC315",
            format!("parent=\"{parent}\" cannot filter {what}: it reads {reads}, not one row"),
            &hint,
            open.at("parent"),
        );
    }
}

/// Does this expression call `prev()` at all?
fn calls_prev(root: &expr::Expr) -> bool {
    each_node(root).any(|node| matches!(node, expr::Expr::Call(name, _) if name == "prev"))
}

/// A `<gen>` whose whole COLUMN is read from other columns rather than drawn.
///
/// A date is on the list only when `of=` makes it one: without it a date draws like
/// anything else.
fn is_derived(gen_type: Option<&str>, attrs: &Attrs) -> bool {
    match gen_type {
        Some("formula" | "running" | "stat") => true,
        Some("date") => !attrs
            .get("of")
            .map(|s| s.trimmed())
            .unwrap_or("")
            .is_empty(),
        _ => false,
    }
}

/// One entry of [`declarations`]: the element, and the env-level group it was
/// wrapped in, if any.
struct Declaration<'a> {
    element: &'a Element,
    name: String,
    wrapped_in_group: Option<&'a str>,
    /// The `<pool>` this is a member of, if any. Checked like any other
    /// declaration, but its name belongs to the pool rather than to the run — a
    /// pool holding an `id` must not collide with the run's own `id`, nor look
    /// like an ambiguity — and its `if=` reads the pool's fields, not the run's.
    pool: Option<String>,
    /// `Some` for the two marks around a per-row pool's members: where it opens — the row's
    /// columns above it are known — and where it closes, after which the row reads it.
    row_pool: Option<RowPoolEdge>,
    /// The same two marks around a pool built once for the run: its own checks are said where
    /// it stands, before its members, and whether anything reads it after them.
    run_pool: Option<RowPoolEdge>,
    /// `Some(pool)` for a child of a pool that is not a member — reported where it stands among
    /// the members, as the reference walks them.
    stray: Option<&'a str>,
    /// `Some` for what is checked where it stands but declares nothing.
    in_place: Option<InPlace>,
}

/// A child the walk checks where it stands rather than declares.
#[derive(Clone, Copy)]
enum InPlace {
    /// An `<env>` child that is no declaration: an assertion, a fixture, a self-closing tag, a
    /// misplaced or unknown one.
    EnvChild,
    /// A `<uniq>`/`<distinct>` whose members follow: the group's own checks come first. Inside a
    /// pool only its size is judged.
    GroupOpens { in_pool: bool },
    /// A self-closing `<sequence/>` among a pool's or a group's members (TDC036).
    SelfClosingSequence,
}

/// Where a per-row pool stands in the walk.
#[derive(Clone, Copy, PartialEq, Eq)]
enum RowPoolEdge {
    Opens,
    Closes,
}

/// Every sequence-like declaration in `<env>`, in the order they appear.
///
/// A `<uniq>` or `<distinct>` wrapper is not a declaration of its own — it says
/// what must hold between the sequences inside it. So its children are flattened
/// into the same list, and each is checked, named and ordered exactly as if it
/// had been written directly under `<env>`. Anything else would make wrapping a
/// sequence change what the sequence is.
fn declarations(env: &Element) -> Vec<Declaration<'_>> {
    fn plain<'a>(
        element: &'a Element,
        wrapped_in_group: Option<&'a str>,
        pool: Option<String>,
    ) -> Declaration<'a> {
        Declaration {
            element,
            name: String::new(),
            wrapped_in_group,
            pool,
            row_pool: None,
            run_pool: None,
            stray: None,
            in_place: None,
        }
    }
    fn member(element: &Element) -> bool {
        element.kind == Kind::OpenClose
            && matches!(element.name.as_str(), "sequence" | "mix" | "switch")
    }
    fn self_closing_sequence(element: &Element) -> bool {
        element.kind == Kind::SelfClosing && element.name == "sequence"
    }
    // A group's members, in order: each checked as at the top level, a self-closing
    // `<sequence/>` where it stands.
    fn group_members<'a>(
        result: &mut Vec<Declaration<'a>>,
        group: &'a Element,
        tag: &'static str,
        pool: Option<String>,
    ) {
        let in_pool = pool.is_some();
        result.push(Declaration {
            name: group.name.clone(),
            in_place: Some(InPlace::GroupOpens { in_pool }),
            ..plain(group, None, pool.clone())
        });
        for inner in &group.children {
            if self_closing_sequence(inner) {
                result.push(Declaration {
                    in_place: Some(InPlace::SelfClosingSequence),
                    ..plain(inner, None, pool.clone())
                });
            } else if member(inner) {
                result.push(Declaration {
                    name: inner.name.clone(),
                    ..plain(inner, Some(tag), pool.clone())
                });
            }
        }
    }
    let mut result = Vec::new();
    for child in &env.children {
        let group_tag = match child.name.as_str() {
            "uniq" => Some("uniq"),
            "distinct" => Some("distinct"),
            _ => None,
        };
        if child.kind != Kind::OpenClose {
            // Not a declaration: an assertion, a stray `<data>` or `<map>`, a self-closing tag.
            result.push(Declaration {
                in_place: Some(InPlace::EnvChild),
                ..plain(child, None, None)
            });
            continue;
        }
        match child.name.as_str() {
            "sequence" | "mix" | "switch" => result.push(Declaration {
                name: child.name.clone(),
                ..plain(child, None, None)
            }),
            // A pool's members are declarations too — checked exactly as at the
            // top level — but its names are ITS columns, not the run's, so they
            // are marked and kept out of the shared namespace.
            "pool" => {
                // A pool that forgot its name holds its members all the same.
                let pool_name = Some(child.attr_value("name").unwrap_or_default().to_string());
                let per_row = is_row_pool_node(child);
                let edge = |at: RowPoolEdge| Declaration {
                    name: child.name.clone(),
                    row_pool: per_row.then_some(at),
                    run_pool: (!per_row).then_some(at),
                    ..plain(child, None, None)
                };
                result.push(edge(RowPoolEdge::Opens));
                for inner in &child.children {
                    // What is not a member is said where it stands: a `<data>` has no name to
                    // be read by, and a tag nobody has heard of — a `<gen>` included, since a
                    // pool's members are whole columns — is TDC010. A `<block>` has TDC230 of
                    // its own, which says far more.
                    if inner.kind == Kind::Data
                        || (inner.kind != Kind::Map
                            && inner.name != "block"
                            && !tables::POOL_CHILDREN.contains(&inner.name.as_str()))
                    {
                        result.push(Declaration {
                            stray: Some("pool"),
                            ..plain(inner, None, pool_name.clone())
                        });
                        continue;
                    }
                    if self_closing_sequence(inner) {
                        result.push(Declaration {
                            in_place: Some(InPlace::SelfClosingSequence),
                            ..plain(inner, None, pool_name.clone())
                        });
                        continue;
                    }
                    if inner.kind != Kind::OpenClose {
                        continue;
                    }
                    match inner.name.as_str() {
                        "sequence" | "mix" | "switch" => result.push(Declaration {
                            name: inner.name.clone(),
                            ..plain(inner, None, pool_name.clone())
                        }),
                        "uniq" => group_members(&mut result, inner, "uniq", pool_name.clone()),
                        "distinct" => {
                            group_members(&mut result, inner, "distinct", pool_name.clone());
                        }
                        _ => {}
                    }
                }
                result.push(edge(RowPoolEdge::Closes));
            }
            _ => match group_tag {
                Some(tag) => group_members(&mut result, child, tag, None),
                // A fixture, or a tag that is no declaration at all.
                None => result.push(Declaration {
                    in_place: Some(InPlace::EnvChild),
                    ..plain(child, None, None)
                }),
            },
        }
    }
    result
}

/// A value list as a set, sorted: what a subject produces, each once.
fn sorted_unique(values: &[String]) -> Vec<String> {
    let set: BTreeSet<&String> = values.iter().collect();
    set.into_iter().cloned().collect()
}

/// Sorted, for a hint that lists what IS allowed. The order a table is written
/// in is about readability; the order a message prints in is about being
/// scannable.
fn sorted(values: &[&str]) -> Vec<String> {
    let mut sorted: Vec<String> = values.iter().map(|v| (*v).to_string()).collect();
    sorted.sort();
    sorted
}

/// `^\d+(?:\.\d+)*$`
fn is_version_text(raw: &str) -> bool {
    !raw.is_empty()
        && raw
            .split('.')
            .all(|part| !part.is_empty() && part.bytes().all(|b| b.is_ascii_digit()))
}

fn compare_versions(a: &str, b: &str) -> i32 {
    let x: Vec<i64> = a.split('.').map(|p| p.parse().unwrap_or(0)).collect();
    let y: Vec<i64> = b.split('.').map(|p| p.parse().unwrap_or(0)).collect();
    for i in 0..x.len().max(y.len()) {
        let (xi, yi) = (
            x.get(i).copied().unwrap_or(0),
            y.get(i).copied().unwrap_or(0),
        );
        if xi != yi {
            return if xi < yi { -1 } else { 1 };
        }
    }
    0
}

/// The values a sequence will actually produce, when the config says so outright.
///
/// Only one unnamed `<gen type="text" value="a,b,c">` qualifies — a text
/// generator's list is always literal, never a file or a pack, so what is written
/// is what comes out.
///
/// Unless something rewrites it. `case="upper"` turns `Male` into `MALE` and
/// `mask="xxxx"` turns `Female` into `Fema`, so a comparison against the written
/// word would then be wrong in both directions — flagging a config that works and
/// accepting one that never matches. `repeat=` makes the value a list rather than
/// a word. Any of the three, and the values stop being knowable from here.
///
/// What the generator DRAWS is a different question — the one `parent=` asks — and there only
/// `repeat=` rewrites anything: see [`listed_text_values`].
fn finite_text_values(gen: &Element) -> Option<Vec<String>> {
    listed_text_values(gen, &["case", "mask", "repeat"])
}

/// The list in a text generator's `value=`, unless one of `rewrites` is written beside it.
fn listed_text_values(gen: &Element, rewrites: &[&str]) -> Option<Vec<String>> {
    if gen.attr_value("type")? != "text" || rewrites.iter().any(|attr| gen.attr(attr).is_some()) {
        return None;
    }
    let raw = gen
        .attr_value("value")
        .filter(|v| !v.trimmed().is_empty())?;
    Some(raw.split(',').map(|v| v.trimmed().to_string()).collect())
}

/// The literal `value=` list of a member whose body is a single plain text gen.
fn literal_text_values(member: &Element) -> Option<Vec<String>> {
    let gens: Vec<&Element> = member.children.iter().filter(|c| c.name == "gen").collect();
    if gens.len() != 1 || gens[0].attr("name").is_some() {
        return None;
    }
    finite_text_values(gens[0])
}

/// A bare identifier, which is what both sides of a decidable `filter=` must be.
fn is_plain_name(text: &str) -> bool {
    let mut chars = text.chars();
    match chars.next() {
        Some(c) if c.is_ascii_alphabetic() || c == '_' => {}
        _ => return false,
    }
    chars.all(|c| c.is_ascii_alphanumeric() || c == '_')
}

/// True when the text is a probability the generators will accept.
fn is_probability(raw: &str) -> bool {
    matches!(raw.parse::<f64>(), Ok(p) if p.is_finite() && (0.0..=1.0).contains(&p))
}

/// The most of an attribute value a message will quote. The full text is in
/// the config the position already points at; a message quoting 100 KB of it
/// buries every other diagnostic in the report. The same limit lives in the
/// other four implementations; change them together.
const MESSAGE_ECHO_LIMIT: usize = 120;

/// An attribute value, cut to fit inside a one-line message.
fn clip(value: &str) -> String {
    let chars: Vec<char> = value.chars().collect();
    if chars.len() <= MESSAGE_ECHO_LIMIT {
        return value.to_string();
    }
    let hidden = chars.len() - MESSAGE_ECHO_LIMIT;
    let head: String = chars[..MESSAGE_ECHO_LIMIT].iter().collect();
    format!("{head}\u{2026} ({hidden} more chars)")
}

/// The member count of the `<pool>` named `name`, when it is a whole number above zero.
///
/// A malformed count is TDC223's to report; here it only means there is nothing to size.
fn pool_size(env: &Element, name: &str) -> Option<i64> {
    env.children
        .iter()
        .find(|c| {
            c.kind == Kind::OpenClose && c.name == "pool" && c.attr_value("name") == Some(name)
        })
        .and_then(|pool| pool.attr_value("count"))
        .and_then(|raw| raw.trimmed().parse::<i64>().ok())
        .filter(|n| *n > 0)
}

/// Every declaration inside a pool, flattened out of any group wrapper.
fn pool_member_nodes(pool: &Element) -> Vec<&Element> {
    let mut out = Vec::new();
    for member in &pool.children {
        if member.kind != Kind::OpenClose {
            continue;
        }
        match member.name.as_str() {
            "sequence" | "mix" | "switch" => out.push(member),
            "uniq" | "distinct" => {
                for wrapped in &member.children {
                    if wrapped.kind == Kind::OpenClose {
                        out.push(wrapped);
                    }
                }
            }
            _ => {}
        }
    }
    out
}

/// The pool a member draws from, when the member is a `<gen type="pool">`.
fn member_pool_ref(node: &Element) -> Option<String> {
    for child in &node.children {
        if child.name != "gen" {
            continue;
        }
        if child.attr_value("type") != Some("pool") {
            continue;
        }
        return Some(
            child
                .attr_value("value")
                .unwrap_or_default()
                .trimmed()
                .to_string(),
        );
    }
    None
}

/// What one member contributes to its pool's field list.
///
/// Usually its own name. A member that is itself a reference to another pool
/// contributes that pool's fields under its name instead — `at` pointing at
/// `Clinics` gives `at.city`, and no bare `at`, because a record has no value to
/// print. Only pools declared ABOVE are visible, which is exactly what the
/// engine can compute and therefore what the reader is allowed to write.
fn add_member_fields(
    fields: &mut Vec<String>,
    node: &Element,
    known: &BTreeMap<String, Vec<String>>,
) {
    let Some(name) = node.attr_value("name") else {
        return;
    };
    let nested = member_pool_ref(node).and_then(|target| known.get(&target));
    match nested {
        None => {
            fields.push(name.to_string());
            // A COMPOUND member publishes `Name.Field` for each of its named gens, the ones in a
            // `<distinct>` too, and the pool exposes those under the same dotted name — the
            // engine does it, so the CLI must accept it. `${{Seen.addr.city}}` printed `Paris`
            // on a run and was TDC193 on a check.
            for gen in sequence_gens(node) {
                if let Some(field) = gen.attr_value("name") {
                    if !field.trimmed().is_empty() {
                        fields.push(format!("{name}.{}", field.trimmed()));
                    }
                }
            }
        }
        Some(inner) => {
            for field in inner {
                fields.push(format!("{name}.{field}"));
            }
        }
    }
}

fn is_fixture_tag(tag: &str) -> bool {
    matches!(
        tag,
        "before"
            | "after"
            | "before_block"
            | "after_block"
            | "delimiter_block"
            | "before_line"
            | "after_line"
            | "delimiter_line"
    )
}

/// Tags refused inside `<pool>`, with the reason each one is refused.
///
/// `<block>` and the fixtures describe a FILE — where records start, what goes
/// between them — and a pool has no file; it is a table other columns read. A
/// nested `<pool>` is refused so a pool stays a flat table: one pool pointing at
/// another says the same thing without making every later feature ask at which
/// depth it applies.
fn forbidden_in_pool(tag: &str) -> Option<&'static str> {
    match tag {
        "block" => Some("a pool has no output of its own — it is a table other columns read"),
        "before" | "after" | "before_block" | "after_block" | "delimiter_block" | "before_line"
        | "after_line" | "delimiter_line" => {
            Some("fixtures describe a file, and a pool is not written to one")
        }
        "pool" => {
            Some("a pool stays a flat table — point one pool at another instead of nesting them")
        }
        _ => None,
    }
}

/// The `A.B` pairs in an expression, for the one filter mistake that is certain.
fn dotted_names(expression: &str) -> Vec<(String, String)> {
    let words = plain_names_with_dots(expression);
    words
        .into_iter()
        .filter_map(|w| {
            let (left, right) = w.split_once('.')?;
            if right.contains('.') {
                return None;
            }
            Some((left.to_string(), right.to_string()))
        })
        .collect()
}

/// Bare identifiers, which is all a filter's ambiguity check needs.
fn plain_names(expression: &str) -> Vec<String> {
    plain_names_with_dots(expression)
        .into_iter()
        .filter(|w| !w.contains('.'))
        .collect()
}

fn plain_names_with_dots(expression: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut current = String::new();
    for ch in expression.chars() {
        if ch.is_ascii_alphanumeric() || ch == '_' || (ch == '.' && !current.is_empty()) {
            current.push(ch);
        } else if !current.is_empty() {
            out.push(std::mem::take(&mut current));
        }
    }
    if !current.is_empty() {
        out.push(current);
    }
    out.into_iter()
        .filter(|w| {
            w.chars()
                .next()
                .is_some_and(|c| c.is_ascii_alphabetic() || c == '_')
        })
        .collect()
}

/// How many `<case>` branches a `<mix>` holds.
fn branch_count(mix: &Element) -> usize {
    mix.children_named("case").count()
}

/// The mask, or `None` when it does not parse — somebody else's diagnostic.
fn safe_expand(mask: &str, values: usize) -> Option<Vec<f64>> {
    percent_mask::expand(mask, values).ok()
}

/// Two decimals at most, and no trailing zeros — `0.5`, not `0.50`.
fn two_places(value: f64) -> String {
    let rounded = (value * 100.0).round() / 100.0;
    if (rounded - rounded.round()).abs() < f64::EPSILON {
        format!("{}", rounded.round() as i64)
    } else {
        format!("{rounded}")
    }
}

/// The column names appearing as the first argument of a `prev()` call.
///
/// Read off the tree rather than the text, so `prevention` and a quoted "prev(" are not
/// mistaken for the form.
fn collect_prev_targets(root: &expr::Expr, found: &mut std::collections::BTreeSet<String>) {
    for node in each_node(root) {
        let expr::Expr::Call(name, args) = node else {
            continue;
        };
        if let Some(expr::Expr::Name(target)) = args.first().filter(|_| name == "prev") {
            found.insert(target.split('.').next().unwrap_or(target).to_string());
        }
    }
}

/// The entries of a comma-separated attribute, or empty when it is absent or blank.
fn wave_entries(raw: Option<&String>) -> Vec<String> {
    let text = raw.map(|s| s.trimmed()).unwrap_or("");
    if text.is_empty() {
        return Vec::new();
    }
    text.split(',')
        .map(|piece| piece.trimmed().to_string())
        .collect()
}

fn all_numbers(entries: &[String]) -> bool {
    entries
        .iter()
        .all(|piece| piece.parse::<f64>().map(f64::is_finite).unwrap_or(false))
}

/// The XML entities in a `<data>` body, each once, in the order they first appear.
///
/// What `&(quot|lt|gt|amp|apos|#[0-9]+|#[xX][0-9a-fA-F]+);` finds in the other four,
/// scanned by hand because this crate takes no regex dependency: XML's five names and
/// numeric references, the ones an XML habit produces.
fn entities_in(text: &str) -> Vec<String> {
    let bytes = text.as_bytes();
    let mut found: Vec<String> = Vec::new();
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'&' {
            if let Some(len) = entity_len(&bytes[i..]) {
                let entity = &text[i..i + len];
                if !found.iter().any(|f| f == entity) {
                    found.push(entity.to_string());
                }
                i += len;
                continue;
            }
        }
        i += 1;
    }
    found
}

/// The length of the entity `s` starts with (`s[0]` is the `&`), or `None` for none.
fn entity_len(s: &[u8]) -> Option<usize> {
    for name in ["quot;", "lt;", "gt;", "amp;", "apos;"] {
        if s[1..].starts_with(name.as_bytes()) {
            return Some(1 + name.len());
        }
    }
    if s.get(1) != Some(&b'#') {
        return None;
    }
    let hex = matches!(s.get(2), Some(b'x' | b'X')) && s.get(3).is_some_and(u8::is_ascii_hexdigit);
    let start = if hex { 3 } else { 2 };
    let mut end = start;
    while s.get(end).is_some_and(|b| {
        if hex {
            b.is_ascii_hexdigit()
        } else {
            b.is_ascii_digit()
        }
    }) {
        end += 1;
    }
    (end > start && s.get(end) == Some(&b';')).then_some(end + 1)
}

/// The first `<gen type="http">` anywhere under `node`.
fn first_http_gen(node: &Element) -> Option<&Element> {
    for child in &node.children {
        if child.kind == Kind::Data {
            continue;
        }
        if is_gen(child) && child.attr_value("type") == Some("http") {
            return Some(child);
        }
        if child.kind == Kind::OpenClose {
            if let Some(found) = first_http_gen(child) {
                return Some(found);
            }
        }
    }
    None
}
