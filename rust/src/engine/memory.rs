//! The in-memory engine: every column materialised, then the block rendered row
//! by row.
//!
//! One generator walks from the start of the seed, column by column in
//! declaration order. That order is the whole contract — a column drawing one
//! value more or fewer than the reference shifts every column after it, so the
//! output is either identical or wrong, never nearly right.
//!
//! What this port does not handle yet REFUSES rather than approximates.
//! Compounds, conditionals, mixes, switches, computes, parents, uniq and
//! distinct all change what a column contains; a port that ignored one would
//! produce a plausible column that answers a different question, which is the
//! failure this project is built to prevent. [`EngineError::Unsupported`] is the
//! honest answer until each is ported.

use std::borrow::Cow;
use std::cell::RefCell;
use std::collections::{BTreeMap, BTreeSet};
use std::sync::Arc;

use super::branch_derived;
use super::drawn_values::{drawn_gen, drawn_name, is_kept_beside};
use super::per_row;
use super::redraw::{Cell, Drawn};
use super::row_pool;
use super::switch_branches::{bodies, Branches};
use super::{invalid, not_ported, EngineError, EngineResult, RowSource};
use crate::compute;
use crate::date;
use crate::date::to_epoch_millis;
use crate::distribution::deck::{self, Deck};
use crate::expr::evaluate;
use crate::expr::evaluate as expr;
use crate::expr::match_key::match_key;
use crate::format::interpolate::{self, Lookup};
use crate::format::{mask, transforms};
use crate::generators::accumulate;
use crate::generators::date_offset;
use crate::generators::formula;
use crate::generators::stat;
use crate::generators::{
    advanced_regex, counter, file, imperfections, number, quantile, regex, repeat, symbol,
};
use crate::model::{
    Branch, Case, CasePart, Config, Field, Gen, Item, Line, Mix, PoolSpec, SequenceSpec, Source,
    Switch,
};
use crate::packs::DataPacks;
use crate::parser::ast::Element;
use crate::parser::config_builder;
use crate::pattern;
use crate::prng::{self, seekable, Sfc32};
use crate::sequence::composed::{
    composes_own_value, is_scalar, named_fields, uniq_fields, uniq_needs_column,
};
use crate::sequence::list_items::{
    self, branches_hold_list, list_separator, sole_item, sole_part, Cuts, Separator,
};
use crate::sequence::pool::{self, PoolTable};
use crate::sequence::uniq;
use crate::stats::{dist_params, distribution, timeseries};

/// Every column already built; text is rendered on demand from those same values.
pub struct MaterializedRows {
    config: Config,
    columns: BTreeMap<String, Vec<Option<String>>>,
    sequence_names: Vec<String>,
    /// Rendered once, when the run is built.
    ///
    /// Rendering can meet an unported *formatting* feature — the values may all
    /// exist and the filter that dresses one of them may not — so it happens
    /// where a `Result` can still be returned, rather than inside
    /// [`RowSource::text`], which has no way to report one.
    rendered: String,
    /// The list columns and the per-row pools, for a reader that wants a list's elements
    /// rather than its joined text.
    lists: row_pool::Lists,
}

impl RowSource for MaterializedRows {
    fn count(&self) -> usize {
        self.config.count.max(0) as usize
    }

    fn sequence_names(&self) -> &[String] {
        &self.sequence_names
    }

    fn value(&self, column: &str, row: usize) -> Option<&str> {
        self.columns.get(column)?.get(row)?.as_deref()
    }

    fn text(&self) -> String {
        self.rendered.clone()
    }

    fn items(&self, column: &str, row: usize) -> Option<Vec<String>> {
        self.lists
            .at(column, row, &|n| cell_text(&self.columns, n, row))
    }
}

/// What building a column needs beyond the column itself.
///
/// Carried as one value rather than three parameters because every function on
/// the path needs all of it and none of it changes during a run. The clock is
/// here for the same reason the seed is in the config: `value="today"` and
/// `person.b_day` read it, and a generator that reached for the system clock
/// itself could not be pinned by a fixture.
pub struct Env<'a> {
    pub config: &'a Config,
    pub packs: &'a DataPacks,
    pub now_millis: i64,
    /// Where a relative `src=` resolves from — the config file's own folder, not
    /// whatever directory the program was started in.
    pub base_dir: Option<&'a str>,
    /// `row="key"` — the plan every sequence on one key follows.
    ///
    /// Interior mutability because this is the one thing here the run
    /// accumulates: the first sequence to use a key draws the row indexes and
    /// every later one follows them, which is what makes a city and its postcode
    /// come from one real record.
    row_links: RefCell<BTreeMap<String, RowLinkPlan>>,
    /// The finished columns a later expression will READ, and only those.
    ///
    /// A distribution parameter written as an expression — `lambda="Traffic * 0.5"` —
    /// needs its sibling's value on this row, and Rust does not thread the whole column
    /// registry down to the generator layer the way the other implementations do.
    /// Copying every column to make that possible would double the run's memory; the
    /// names an expression can name are known from the config, so only those are kept.
    ///
    /// Safe because TDC240 already refuses a parameter that names a column not declared
    /// ABOVE it: whatever it reads is finished by the time this column is built.
    siblings: RefCell<BTreeMap<String, Vec<Option<String>>>>,
    /// The instants behind the date columns some offset measures from — what a date offset
    /// inside a `<case>` or an `if=` branch reads, since the branch is built far from the
    /// registry that holds them.
    offset_instants: RefCell<BTreeMap<String, Vec<Option<i64>>>>,
    /// The run's http columns. A `type="http"` generator asks it for its column
    /// and waits for the batches it needs, right where the column is built — so a
    /// column declared below reads the real answer.
    pub http: crate::generators::http_column::HttpSession,
    /// The columns that are lists, and the per-row pools built so far — what the list
    /// functions of an expression read, and what an `each` over a per-row pool walks.
    lists: RefCell<row_pool::Lists>,
}

impl<'a> Env<'a> {
    pub fn new(
        config: &'a Config,
        packs: &'a DataPacks,
        now_millis: i64,
        base_dir: Option<&'a str>,
    ) -> Self {
        Self {
            config,
            packs,
            now_millis,
            base_dir,
            row_links: RefCell::new(BTreeMap::new()),
            siblings: RefCell::new(BTreeMap::new()),
            offset_instants: RefCell::new(BTreeMap::new()),
            // A column checked for repeats is read twice — once to check, once to write —
            // and the service must be asked once, so then its answers are kept on disk.
            http: crate::generators::http_column::HttpSession::keeping(
                !super::http_uniq::sequences(config).is_empty(),
            ),
            lists: RefCell::new(row_pool::Lists::default()),
        }
    }

    /// An `if=` condition on one row of `columns`, list functions and all — what a group
    /// pool's `renew=` asks of each row while the pool is built.
    pub(super) fn holds_at(
        &self,
        condition: &str,
        columns: &BTreeMap<String, Vec<Option<String>>>,
        row: usize,
    ) -> EngineResult<bool> {
        condition_at(condition, columns, row, &self.lists.borrow())
    }

    /// Keep where a column is cut, for the ones that can hold a list. Asked once the column is
    /// finished, and again when its group settles it.
    fn keep_cuts(&self, name: &str, cuts: Option<Cuts>) {
        if let Some(cuts) = cuts {
            self.lists.borrow_mut().put(name, cuts);
        }
    }

    /// Row `row`'s elements of a column of `columns` that can hold a list.
    pub(super) fn items_at(
        &self,
        name: &str,
        columns: &BTreeMap<String, Vec<Option<String>>>,
        row: usize,
    ) -> Option<Vec<String>> {
        let lists = self.lists.borrow();
        lists.at(name, row, &|n| cell_text(columns, n, row))
    }

    /// Row `row`'s elements of a list column, read through the kept siblings — for the
    /// expressions that stand in a branch, far from the registry.
    pub(super) fn list_at(&self, name: &str, row: usize) -> Option<Vec<String>> {
        self.lists.borrow().at(name, row, &|n| {
            self.has_sibling(n)
                .then(|| self.sibling_at(n, row).unwrap_or_default())
        })
    }

    /// Keep the instants of a column some offset measures from.
    pub(super) fn remember_instants(&self, name: &str, instants: &[Option<i64>]) {
        if self.offset_instants.borrow().contains_key(name) {
            return;
        }
        self.offset_instants
            .borrow_mut()
            .insert(name.to_string(), instants.to_vec());
    }

    /// Forget a column's instants: they are the dates it DREW, and its group has changed the cells.
    /// A date offset below then measures from the cell itself.
    fn forget_instants(&self, name: &str) {
        self.offset_instants.borrow_mut().remove(name);
    }

    /// The instants a kept column carries, or `None` for a column that keeps none.
    pub(super) fn sibling_instants(&self, name: &str) -> Option<Vec<Option<i64>>> {
        self.offset_instants.borrow().get(name).cloned()
    }

    /// Is this column kept for the expressions that read it?
    pub(super) fn has_sibling(&self, name: &str) -> bool {
        self.siblings.borrow().contains_key(name)
    }

    /// Keep a finished column, if some expression in this config can read it.
    pub(super) fn remember_sibling(&self, name: &str, column: &[Option<String>]) {
        if self.siblings.borrow().contains_key(name) || !expression_reads(self.config, name) {
            return;
        }
        self.siblings
            .borrow_mut()
            .insert(name.to_string(), column.to_vec());
    }

    /// Replace a kept copy, when there is one. For a column rewritten after it was
    /// first kept — a member of an env-level group, settled once its last member
    /// exists — so expressions read the settled values.
    pub(super) fn replace_sibling(&self, name: &str, column: &[Option<String>]) {
        if let Some(kept) = self.siblings.borrow_mut().get_mut(name) {
            *kept = column.to_vec();
        }
    }

    /// This column's value on `row`, when it was kept.
    pub(super) fn sibling_at(&self, name: &str, row: usize) -> Option<String> {
        self.siblings
            .borrow()
            .get(name)
            .and_then(|column| column.get(row).cloned())
            .flatten()
    }
}

impl Siblings for Env<'_> {
    fn has(&self, name: &str) -> bool {
        self.siblings.borrow().contains_key(name)
    }

    fn at(&self, name: &str, row: usize) -> Option<String> {
        self.sibling_at(name, row)
    }

    fn list(&self, name: &str, row: usize) -> Option<Vec<String>> {
        self.list_at(name, row)
    }
}

/// A listed column's values and the integer weights of the deck it is dealt from.
pub(super) type Listed = (Vec<String>, Arc<[u64]>);

/// Where a per-row expression reads the columns beside it.
///
/// One seam, two fillings: the in-memory engine answers from the columns it has already
/// built, the streaming engine from its lazy registry. It is the same split the reference
/// makes with `ctx.valueAt`, and it is what lets a distribution parameter be an
/// expression without either engine learning about the other.
pub(super) trait Siblings {
    /// Does the run know a column by this name? Separate from the value, because an
    /// ABSENT name is not an empty one: an unresolved bare word evaluates to the WORD,
    /// the way `if="Tier == hi"` reads `hi`, and only a name the registry KNOWS can mark
    /// the row empty.
    fn has(&self, name: &str) -> bool;
    fn at(&self, name: &str, row: usize) -> Option<String>;
    /// The elements a column that can hold a list has on `row`; `None` for any other column.
    fn list(&self, name: &str, row: usize) -> Option<Vec<String>>;
}

/// The columns beside a `<case>` body, whichever engine holds them: what a `${{Name}}` in its text
/// prints, and what a nested `<switch>` looks up.
///
/// Apart from [`Siblings`] because it answers from every column of the run, where that one knows
/// only those an expression reads.
pub(super) trait Beside {
    fn has(&self, name: &str) -> bool;
    /// A column's text on `row`; `None` for a blank cell or no such column.
    fn text(&self, name: &str, row: usize) -> Option<Cow<'_, str>>;
}

impl Beside for BTreeMap<String, Vec<Option<String>>> {
    fn has(&self, name: &str) -> bool {
        self.contains_key(name)
    }

    fn text(&self, name: &str, row: usize) -> Option<Cow<'_, str>> {
        let cell = self.get(name)?.get(row)?;
        cell.as_deref().map(Cow::Borrowed)
    }
}

/// What a `<case>` body may read: the columns its text and a nested `<switch>` name, and the ones
/// an expression on one of its generators does.
#[derive(Clone, Copy)]
pub(super) struct Around<'a> {
    pub columns: &'a dyn Beside,
    pub siblings: &'a dyn Siblings,
}

/// One row of the columns beside a case, as its text is interpolated against.
pub(super) struct BesideRow<'a> {
    pub columns: &'a dyn Beside,
    pub row: usize,
}

impl Lookup for BesideRow<'_> {
    /// Whether the COLUMN exists, not whether this row has a value in it — see [`RowLookup`].
    fn has(&self, name: &str) -> bool {
        self.columns.has(name)
    }

    fn value(&self, name: &str) -> String {
        let text = self.columns.text(name, self.row);
        text.map(Cow::into_owned).unwrap_or_default()
    }
}

/// The absolute row behind each position of a build, and where to read siblings from.
pub(super) struct SiblingScope<'a> {
    pub rows: &'a [usize],
    pub siblings: &'a dyn Siblings,
}

impl SiblingScope<'_> {
    fn row_at(&self, position: usize) -> usize {
        self.rows.get(position).copied().unwrap_or(position)
    }
}

/// One row link's plan: which line of the file each OUTPUT row reads.
///
/// Asked by the absolute row, never by a field's position in its subset: a field under `parent=`
/// or in a `<mix>` case sits on the same output row as its unfiltered siblings and has to read
/// the line they read there. Kept as a rule rather than a list of lines for the same reason —
/// fields of one link may cover different rows, so no one list of positions fits them all.
#[derive(Clone, Debug)]
struct RowLinkPlan {
    source_key: String,
    lines: RowLinkLines,
}

#[derive(Clone, Debug)]
enum RowLinkLines {
    /// Uniform: row `r` reads the line its own draw on the link's stream picks.
    Plain { stream: String, size: usize },
    /// `weight=`: row `r` reads the line the weight deck deals card `r`.
    Weighted { deck: Deck, lines: Vec<usize> },
}

impl RowLinkPlan {
    fn line_at(&self, seed: &str, row: usize) -> usize {
        match &self.lines {
            RowLinkLines::Plain { stream, size } => seekable::next_int(
                seed,
                stream,
                i32::try_from(row).unwrap_or(i32::MAX),
                *size as i32,
            )
            .max(0) as usize,
            RowLinkLines::Weighted { deck, lines } => lines
                .get(deck.category_at(row as u64))
                .copied()
                .unwrap_or(0),
        }
    }
}

/// Run a config and hold the result.
pub fn run(config: &Config, now_millis: i64) -> EngineResult<MaterializedRows> {
    run_with(config, now_millis, None, None)
}

/// The same, reading packs from where the caller names and resolving a relative
/// `src=` against `base_dir`.
pub fn run_with(
    config: &Config,
    now_millis: i64,
    packs: Option<DataPacks>,
    base_dir: Option<&str>,
) -> EngineResult<MaterializedRows> {
    let packs = match packs {
        Some(packs) => packs,
        None => DataPacks::discover()?,
    };
    run_in(config, &packs, now_millis, base_dir)
}

/// The same, over packs the caller already holds.
pub fn run_in(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
) -> EngineResult<MaterializedRows> {
    run_in_watched(config, packs, now_millis, base_dir, None)
}

/// The same, reporting what it is doing as it goes.
pub fn run_in_watched(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
    on_progress: crate::engine::Watch<'_>,
) -> EngineResult<MaterializedRows> {
    let env = Env::new(config, packs, now_millis, base_dir);
    let tables = build_pool_tables(&env)?;
    let columns = build_columns_with(&env, Some(&tables), None)?;
    // A service's answers marked uniq="true" are checked first, for the same reason.
    for name in super::http_uniq::sequences(config) {
        if let Some(column) = columns.get(&name) {
            super::http_uniq::check(
                &name,
                &|row| Ok(column.get(row).cloned().flatten().unwrap_or_default()),
                config.count.max(0) as usize,
            )?;
        }
    }
    // The run is finished; now the config gets to check its own output — before
    // a single line is written, because a file that exists is a file someone
    // will use.
    crate::sequence::assertions::check(
        &config.asserts,
        &config.sequences,
        &|name, row| {
            Ok(columns
                .get(name)
                .and_then(|c| c.get(row).cloned())
                .flatten())
        },
        &|name, row| Ok(env.items_at(name, &columns, row)),
        &|name| columns.contains_key(name),
        config.count.max(0) as usize,
    )?;
    let sequence_names = columns
        .keys()
        .filter(|name| !name.starts_with('_'))
        .cloned()
        .collect();
    let lists = env.lists.borrow().clone();
    let rendered = emit(config, &columns, &tables, &lists, on_progress)?;
    Ok(MaterializedRows {
        config: config.clone(),
        columns,
        sequence_names,
        rendered,
        lists,
    })
}

/// Render straight to text, without keeping the rows.
pub fn render(config: &Config, now_millis: i64) -> EngineResult<String> {
    render_in(config, now_millis, None)
}

/// The same, resolving a relative `src=` against the config file's own folder.
pub fn render_in(config: &Config, now_millis: i64, base_dir: Option<&str>) -> EngineResult<String> {
    Ok(run_with(config, now_millis, None, base_dir)?.rendered)
}

// ── columns ──────────────────────────────────────────────────────────────────

/// Compute every `<pool>` declared in the config, once, before any row exists.
///
/// A pool is built by the ORDINARY column machinery with `count` set to the
/// member count instead of the row count — which is the whole reason a `<uniq>`,
/// a `<mix>`, an `if=` or a `parent=` inside a pool behaves exactly as it does
/// outside one, with nothing here to make it so.
/// Publish a running total.
///
/// Reads its source out of the columns rather than drawing anything: a running
/// total consumes no randomness at all, which is why adding one leaves every
/// other column exactly where it was.
/// Publish a statistic over the whole run: ONE value, on every row.
///
/// Reads its source out of the columns rather than drawing anything, exactly as
/// a running total does — which is why adding one leaves every other column
/// where it was.
fn stat_column(
    spec: &SequenceSpec,
    gen: &Gen,
    columns: &mut BTreeMap<String, Vec<Option<String>>>,
    count: usize,
) -> EngineResult<()> {
    let of = gen.attrs.get("of").map(|s| s.trim()).unwrap_or("");
    let Some(source) = columns.get(of).cloned() else {
        return Ok(()); // unknown column — the validator reports it
    };
    let Some(op) = stat::read_op(&gen.attrs) else {
        return Ok(()); // no op — likewise
    };
    // A bad decimals= is a diagnostic, not a crash.
    let Ok(decimals) = stat::parse_decimals(&gen.attrs) else {
        return Ok(());
    };
    let values: Vec<Option<String>> = source.into_iter().take(count).collect();
    if let Err(message) = stat::refuse_non_numeric(&spec.name, of, &op, &values) {
        return invalid(&message);
    }
    match stat::statistic(&values, &op, decimals) {
        Ok(answer) => {
            columns.insert(spec.name.clone(), vec![Some(answer); count]);
            Ok(())
        }
        Err(message) => invalid(&message),
    }
}

/// `<gen type="formula">` — arithmetic over the columns beside it.
///
/// Resolved here for the same reason `running` and `stat` are: it reads columns that
/// already exist, so every name in `expr=` has to be declared above. Unlike them it needs
/// only its OWN row, which is why it also streams.
///
/// `mask` is the parent filter: a row the parent did not pick stays empty, as in any
/// other column. It used to be skipped here, so the formula came out on every row.
fn formula_column(
    spec: &SequenceSpec,
    gen: &Gen,
    columns: &mut BTreeMap<String, Vec<Option<String>>>,
    count: usize,
    sequential: bool,
    mask: &[bool],
    lists: &row_pool::Lists,
) -> EngineResult<()> {
    let source = formula::expression_of(&gen.attrs)?;
    let decimals = formula::decimals_of(&gen.attrs)?;
    let own = spec.name.clone();
    let mut values: Vec<Option<String>> = Vec::with_capacity(count);
    for row in 0..count {
        if !mask.get(row).copied().unwrap_or(true) {
            values.push(None);
            continue;
        }
        // The previous row, for `prev()`. Two cases, and the first is the point: THIS
        // column reads `values[row - 1]`, the row just computed — a random walk and a
        // Markov chain are exactly that, and it works because this loop goes in order.
        // Another column reads whatever it holds at `row - 1`; registration is in
        // DECLARATION order, so a name declared above is already complete.
        let previous = |name: &str| -> Option<String> {
            if row == 0 {
                return None;
            }
            if name == own {
                return values[row - 1].clone();
            }
            columns
                .get(name)
                .and_then(|c| c.get(row - 1).cloned())
                .flatten()
        };
        let previous_ref: Option<&dyn Fn(&str) -> Option<String>> =
            if sequential { Some(&previous) } else { None };
        values.push(formula::value_at_row(
            &source,
            decimals,
            row,
            &|name| columns.contains_key(name),
            &|name| {
                columns
                    .get(name)
                    .and_then(|c| c.get(row).cloned())
                    .flatten()
            },
            previous_ref,
            Some(&|name| lists.at(name, row, &|n| cell_text(columns, n, row))),
        )?);
    }
    columns.insert(spec.name.clone(), values);
    Ok(())
}

/// A date measured from another date. Reads a sibling column, so it lives here
/// beside `running` and `stat` rather than in the generator dispatch.
#[allow(clippy::too_many_arguments)]
fn date_offset_column(
    spec: &SequenceSpec,
    gen: &Gen,
    columns: &mut BTreeMap<String, Vec<Option<String>>>,
    instants: &mut BTreeMap<String, Vec<Option<i64>>>,
    wants_instant: &BTreeSet<String>,
    count: usize,
    seed: &str,
    locale: Option<&str>,
    mask: &[bool],
) -> EngineResult<()> {
    let of = date_offset::source_of(&gen.attrs).to_string();
    let Some(source) = columns.get(&of).cloned() else {
        return Ok(()); // unknown column — the validator reports it
    };
    // `parent=` blanks the rows its parent did not pick — AFTER the build. Each row's draw is
    // keyed by the row, so the picked rows keep their dates whichever rows are blanked.
    let kept_row = |row: usize| mask.get(row).copied().unwrap_or(true);
    let (values, own) = date_offset::build(
        &spec.name,
        &gen.attrs,
        &source,
        instants.get(&of),
        count,
        seed,
        locale,
        wants_instant.contains(&spec.name),
        columns,
        &kept_row,
    )?;
    let values: Vec<Option<String>> = values
        .into_iter()
        .enumerate()
        .map(|(row, v)| if kept_row(row) { v } else { None })
        .collect();
    columns.insert(spec.name.clone(), values);
    if let Some(kept) = own {
        let kept: Vec<Option<i64>> = kept
            .into_iter()
            .enumerate()
            .map(|(row, t)| if kept_row(row) { t } else { None })
            .collect();
        instants.insert(spec.name.clone(), kept);
    }
    Ok(())
}

fn running_column(
    spec: &SequenceSpec,
    gen: &Gen,
    columns: &mut BTreeMap<String, Vec<Option<String>>>,
    count: usize,
) -> EngineResult<()> {
    let of = gen.attrs.get("of").map(|s| s.trim()).unwrap_or("");
    let Some(source) = columns.get(of).cloned() else {
        return Ok(()); // unknown column — the validator reports it
    };
    let Some(op) = accumulate::read(&gen.attrs) else {
        return Ok(()); // no op — likewise
    };
    let reset_name = gen.attrs.get("reset").map(|s| s.trim()).unwrap_or("");
    let reset_at = if reset_name.is_empty() {
        None
    } else {
        columns.get(reset_name).cloned()
    };
    let base = gen
        .attrs
        .get("base")
        .map(|s| s.trim())
        .filter(|s| !s.is_empty());
    let values: Vec<Option<String>> = source.into_iter().take(count).collect();
    match accumulate::apply_column(&values, &op, base, reset_at.as_deref()) {
        Ok(built) => {
            columns.insert(spec.name.clone(), built);
            Ok(())
        }
        Err(message) => invalid(&message),
    }
}

pub fn build_pool_tables(env: &Env) -> EngineResult<BTreeMap<String, PoolTable>> {
    let mut tables: BTreeMap<String, PoolTable> = BTreeMap::new();
    for spec in &env.config.pools {
        if spec.name.is_empty() || spec.count < 1 {
            continue; // the validator already said so
        }
        let mut inner = pool_config(env.config, spec);
        inner.count = spec.count;
        inner.seed = pool::pool_seed(&env.config.seed, &spec.name);
        // The pools already built — so a MEMBER can reference one, exactly as a
        // row does. Declaration order is the whole cycle check: a pool sees only
        // the pools above it.
        let table = build_pool_table(
            &inner,
            env.packs,
            env.now_millis,
            env.base_dir,
            spec,
            &tables,
            None,
        )?;
        tables.insert(spec.name.clone(), table);
    }
    Ok(tables)
}

/// A pool's body as a config of its own: the run's settings, the pool's members as its
/// sequences. Its count and seed are the caller's to set — the member count and a seed derived
/// for the pool, or for one row of a per-row pool.
pub(super) fn pool_config(run: &Config, spec: &PoolSpec) -> Config {
    let mut inner = run.clone();
    inner.sequences = spec.sequences.clone();
    inner.env_uniq_groups = spec.uniq_groups.clone();
    inner.env_distinct_groups = spec.distinct_groups.clone();
    inner.pools = Vec::new();
    // Nothing of the run's output belongs to a pool, and a per-row pool clones this per row.
    inner.block = Vec::new();
    inner.fixtures = Default::default();
    inner.asserts = Vec::new();
    inner
}

/// One pool's table: `inner.count` members built from `inner.seed`.
///
/// Shared by the run-wide pools above and by a per-row pool, which calls it once per row with
/// that row's size, a seed keyed by the row and the row's own columns as `outer` — so the two
/// kinds of pool cannot drift apart in what a member may hold.
pub(super) fn build_pool_table(
    inner: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
    spec: &PoolSpec,
    tables: &BTreeMap<String, PoolTable>,
    outer: Option<&row_pool::Outer>,
) -> EngineResult<PoolTable> {
    if inner.count < 1 {
        return Ok(PoolTable {
            name: spec.name.clone(),
            count: 0,
            fields: Vec::new(),
            columns: BTreeMap::new(),
            lists: BTreeMap::new(),
        });
    }
    let inner_env = Env::new(inner, packs, now_millis, base_dir);
    let built = build_columns_with(&inner_env, Some(tables), outer)?;

    let mut fields: Vec<String> = Vec::new();
    let mut columns: BTreeMap<String, Vec<String>> = BTreeMap::new();
    let mut lists: BTreeMap<String, Cuts> = BTreeMap::new();
    for member in &spec.sequences {
        // A member that references another pool publishes ONLY `name.field`
        // — a record has no value of its own — which is why the dotted keys
        // are matched here too. The row's own columns laid over a per-row pool
        // are not members, whatever they are called.
        for (key, values) in &built {
            if key != &member.name && !key.starts_with(&format!("{}.", member.name)) {
                continue;
            }
            if outer.is_some_and(|o| o.columns.contains_key(key)) {
                continue;
            }
            fields.push(key.clone());
            if let Some(cuts) = inner_env.lists.borrow().cuts(key) {
                lists.insert(key.clone(), cuts.clone());
            }
            columns.insert(
                key.clone(),
                values
                    .iter()
                    .map(|v| v.clone().unwrap_or_default())
                    .collect(),
            );
        }
    }
    Ok(PoolTable {
        name: spec.name.clone(),
        count: inner.count as usize,
        fields,
        columns,
        lists,
    })
}

/// The members row `row` may draw from: all of them, or the ones a `filter=`
/// leaves standing.
///
/// Its own function because three callers need the same answer — the reference
/// itself, and a config-level `<distinct>` or `<uniq>` deciding which member
/// each of its references may still take. The group draws again from what this
/// returns MINUS what the row has already given away, which is why the set
/// matters and not just the pick.
#[allow(clippy::too_many_arguments)]
fn ref_candidates(
    expression: &str,
    equality: &Option<(String, String)>,
    buckets: &Option<BTreeMap<String, Vec<usize>>>,
    pool_name: &str,
    table: &PoolTable,
    columns: &BTreeMap<String, Vec<Option<String>>>,
    lists: &row_pool::Lists,
    row: usize,
) -> EngineResult<Vec<usize>> {
    if expression.is_empty() {
        return Ok((0..table.count).collect());
    }
    let (eligible, detail) = match (equality, buckets) {
        (Some((_, column)), Some(buckets)) => {
            let wanted = columns
                .get(column)
                .and_then(|c| c.get(row).cloned().flatten())
                .unwrap_or_default();
            let found = buckets
                .get(&match_key(&wanted))
                .cloned()
                .unwrap_or_default();
            (found, format!(" ({column}=\"{wanted}\")"))
        }
        _ => {
            let scope = RowScope {
                columns,
                lists,
                table,
                row,
                read: std::cell::RefCell::new(BTreeMap::new()),
            };
            let mut found = Vec::new();
            for m in 0..table.count {
                let member_scope = MemberScope {
                    outer: &scope,
                    member: m,
                };
                if expr::as_condition(expression, &member_scope)? {
                    found.push(m);
                }
            }
            let detail = pool::row_values_detail(&scope.read.borrow());
            (found, detail)
        }
    };
    if eligible.is_empty() {
        return invalid(&pool::no_candidate_message(
            pool_name, expression, row, &detail,
        ));
    }
    Ok(eligible)
}

/// Draw one of `candidates` for row `row`, on the reference's own stream.
///
/// Attempt 0 is the plain stream, so a config that never collides produces
/// exactly what it produced before groups could reach a reference at all. A
/// repair draw is a NEW stream named for the attempt — the same shape
/// `<distinct>` already uses for scalars, appended rather than woven in.
///
/// The stream names are part of the cross-language contract.
fn draw_member(
    seed: &str,
    ref_name: &str,
    candidates: &[usize],
    row: usize,
    attempt: usize,
) -> usize {
    let stream = if attempt == 0 {
        pool::ref_stream(ref_name)
    } else {
        format!("{}#ed{attempt}", pool::ref_stream(ref_name))
    };
    let slot = seekable::next_int(seed, &stream, row as i32, candidates.len() as i32) as usize;
    candidates.get(slot).copied().unwrap_or(0)
}

/// What one reference in a group needs to answer for itself, gathered once.
struct GroupRef<'a> {
    name: String,
    pool: String,
    table: &'a PoolTable,
    expression: String,
    equality: Option<(String, String)>,
    buckets: Option<BTreeMap<String, Vec<usize>>>,
    /// Which rows this reference covers at all — a `parent=` narrows it.
    mask: Vec<bool>,
}

/// The references a config-level group holds, or nothing when it holds fewer
/// than two — in which case the run is what it always was.
fn group_refs<'a>(
    group: &[String],
    env: &Env,
    columns: &BTreeMap<String, Vec<Option<String>>>,
    count: usize,
    tables: &'a BTreeMap<String, PoolTable>,
) -> EngineResult<Vec<GroupRef<'a>>> {
    let mut refs = Vec::new();
    for name in group {
        let Some(spec) = env.config.sequence(name) else {
            continue;
        };
        let Source::Gen(gen) = &spec.source else {
            continue;
        };
        if gen.gen_type != "pool" {
            continue;
        }
        let pool = gen.attr_or("value", "").trim().to_string();
        let Some(table) = tables.get(&pool) else {
            continue;
        };
        if table.count == 0 {
            continue;
        }
        let expression = gen.attr_or("filter", "").trim().to_string();
        let equality = if expression.is_empty() {
            None
        } else {
            pool::parse_equality_filter(&expression, table, &|n| columns.contains_key(n))
        };
        let buckets = equality
            .as_ref()
            .map(|(field, _)| pool::bucket_by_field(table, field));
        refs.push(GroupRef {
            name: name.clone(),
            pool,
            table,
            expression,
            equality,
            buckets,
            mask: parent_mask(spec, columns, count)?,
        });
    }
    Ok(if refs.len() < 2 { Vec::new() } else { refs })
}

/// `<distinct>` around two or more references to the same pool.
///
/// A record has no value of its own to compare — `${{Doctor}}` is not a string
/// — so the group keeps its promise by IDENTITY: no two of its references hand
/// one row the same member. Settled here, while the members are being picked,
/// rather than on the finished columns: a column declared after the group must
/// read the repaired value, not the one that was about to collide.
///
/// A collision is not retried blindly. The candidate set is known, so the
/// member is drawn again from the candidates this row has not already given
/// away — uniform over what remains, and it either succeeds or proves there was
/// nothing left to take.
fn pool_distinct_picks(
    refs: &[GroupRef<'_>],
    columns: &BTreeMap<String, Vec<Option<String>>>,
    lists: &row_pool::Lists,
    count: usize,
    seed: &str,
) -> EngineResult<BTreeMap<String, Vec<isize>>> {
    let mut out: BTreeMap<String, Vec<isize>> = refs
        .iter()
        .map(|r| (r.name.clone(), vec![-1isize; count]))
        .collect();

    for row in 0..count {
        let mut taken: Vec<usize> = Vec::new();
        for r in refs {
            // A row this reference does not cover prints nothing, so it takes
            // nothing: counting it would let an absent column narrow a present
            // one, which is a skew nobody asked for.
            if !r.mask.get(row).copied().unwrap_or(false) {
                continue;
            }
            let candidates = ref_candidates(
                &r.expression,
                &r.equality,
                &r.buckets,
                &r.pool,
                r.table,
                columns,
                lists,
                row,
            )?;
            let mut pick = draw_member(seed, &r.name, &candidates, row, 0);
            if taken.contains(&pick) {
                let free: Vec<usize> = candidates
                    .iter()
                    .copied()
                    .filter(|m| !taken.contains(m))
                    .collect();
                if free.is_empty() {
                    return invalid(&format!(
                        "<distinct> across sequences: row {row} has no member left for \
                         \"{}\" — the sequences in this group have taken every candidate the \
                         pool offers. A group of {} references needs {} members to choose from.",
                        r.name,
                        refs.len(),
                        refs.len()
                    ));
                }
                pick = draw_member(seed, &r.name, &free, row, 1);
            }
            taken.push(pick);
            if let Some(column) = out.get_mut(&r.name) {
                column[row] = pick as isize;
            }
        }
    }
    Ok(out)
}

/// `<uniq>` around two or more references to the same pool.
///
/// One axis further out than `<distinct>`: no two ROWS take the same
/// combination of members. Kept by rearranging the sequence of picks rather
/// than redrawing, so every reference keeps its multiset — and the fields
/// follow for free, because a field is a pure function of the member. A row
/// that receives another row's pick receives that member whole.
fn pool_uniq_picks(
    refs: &[GroupRef<'_>],
    columns: &BTreeMap<String, Vec<Option<String>>>,
    lists: &row_pool::Lists,
    count: usize,
    seed: &str,
) -> EngineResult<BTreeMap<String, Vec<isize>>> {
    let mut plain: Vec<Vec<isize>> = Vec::with_capacity(refs.len());
    for r in refs {
        let mut column = vec![-1isize; count];
        for (row, slot) in column.iter_mut().enumerate() {
            if !r.mask.get(row).copied().unwrap_or(false) {
                continue;
            }
            let candidates = ref_candidates(
                &r.expression,
                &r.equality,
                &r.buckets,
                &r.pool,
                r.table,
                columns,
                lists,
                row,
            )?;
            *slot = draw_member(seed, &r.name, &candidates, row, 0) as isize;
        }
        plain.push(column);
    }

    // Only rows every reference covers carry a combination to keep unique.
    let rows: Vec<usize> = (0..count)
        .filter(|row| plain.iter().all(|c| c[*row] >= 0))
        .collect();
    let mut out: BTreeMap<String, Vec<isize>> = refs
        .iter()
        .zip(plain.iter())
        .map(|(r, c)| (r.name.clone(), c.clone()))
        .collect();
    if rows.is_empty() {
        return Ok(out);
    }

    let picked: Vec<Vec<String>> = plain
        .iter()
        .map(|c| rows.iter().map(|row| c[*row].to_string()).collect())
        .collect();
    let arranged = uniq::arrange(&picked);
    if arranged.distinct < rows.len() {
        let label = refs
            .iter()
            .map(|r| r.name.clone())
            .collect::<Vec<_>>()
            .join(" × ");
        return invalid(&uniq_group_message(&label, rows.len(), arranged.distinct));
    }
    for (m, r) in refs.iter().enumerate() {
        let Some(column) = out.get_mut(&r.name) else {
            continue;
        };
        for (k, row) in rows.iter().enumerate() {
            column[*row] = arranged.columns[m][k].parse::<isize>().unwrap_or(-1);
        }
    }
    Ok(out)
}

/// Publish one member of a pool per row, under `Ref.field` for every field.
///
/// One pick per ROW, shared by every field: that is what makes the first name
/// and the last name in a row belong to the same doctor. Not one pick per field,
/// which is exactly how "Дмитрий Иванова" would get out.
#[allow(clippy::too_many_arguments)]
fn pool_reference(
    spec: &SequenceSpec,
    gen: &Gen,
    columns: &mut BTreeMap<String, Vec<Option<String>>>,
    mask: &[bool],
    count: usize,
    tables: &BTreeMap<String, PoolTable>,
    seed: &str,
    env: &Env,
    // `group_picks`: what a config-level group has already settled, computed the
    // first time any of its references is reached and kept for the rest.
    group_picks: &mut BTreeMap<String, Vec<isize>>,
) -> EngineResult<()> {
    let pool_name = gen.attr_or("value", "").trim().to_string();
    let table = match tables.get(&pool_name) {
        Some(t) if t.count > 0 => t,
        _ => return Ok(()), // unknown pool — the validator reports it
    };

    // `uniq="true"` — only ever inside a pool, where the validator allows it: the members of
    // THIS pool take different members of the referenced one, drawn without replacement. No
    // filter beside it (TDC218) and no group around it, so this decides every pick.
    if spec.uniq {
        let members = pool::distinct_members(&spec.name, &pool_name, table.count, mask, seed)
            .map_err(EngineError::Invalid)?;
        publish_members(spec, table, &members, columns, env);
        return Ok(());
    }

    let expression = gen.attr_or("filter", "").trim().to_string();
    let equality = if expression.is_empty() {
        None
    } else {
        pool::parse_equality_filter(&expression, table, &|name| columns.contains_key(name))
    };
    let buckets = equality
        .as_ref()
        .map(|(field, _)| pool::bucket_by_field(table, field));

    // A `<distinct>` or `<uniq>` around this reference decides its picks, and
    // decides them for the whole group at once — a later member needs the ones
    // before it, and a pick is not a column anybody could read back.
    if !group_picks.contains_key(&spec.name) {
        for (groups, uniq) in [
            (&env.config.env_distinct_groups, false),
            (&env.config.env_uniq_groups, true),
        ] {
            for group in groups {
                if !group.contains(&spec.name) {
                    continue;
                }
                let refs = group_refs(group, env, columns, count, tables)?;
                if refs.is_empty() {
                    continue;
                }
                let lists = env.lists.borrow();
                let settled = if uniq {
                    pool_uniq_picks(&refs, columns, &lists, count, seed)?
                } else {
                    pool_distinct_picks(&refs, columns, &lists, count, seed)?
                };
                group_picks.extend(settled);
            }
        }
    }

    // A group settled this reference's picks; take them and draw nothing.
    let mut members: Vec<isize> = match group_picks.get(&spec.name) {
        Some(settled) => settled.clone(),
        None => Vec::with_capacity(count),
    };
    let settled_by_group = !members.is_empty();
    for row in 0..count {
        if settled_by_group {
            break; // settled above — every row at once, or none at all.
        }
        if !mask.get(row).copied().unwrap_or(false) {
            members.push(-1);
            continue;
        }
        let eligible = ref_candidates(
            &expression,
            &equality,
            &buckets,
            &pool_name,
            table,
            columns,
            &env.lists.borrow(),
            row,
        )?;
        members.push(draw_member(seed, &spec.name, &eligible, row, 0) as isize);
    }

    publish_members(spec, table, &members, columns, env);
    Ok(())
}

/// A reference to a pool shared by a group of rows: row `i` takes one member of ITS GROUP's
/// table.
///
/// The pick is the ordinary one — `filter=` and all — over the table the row's group has, so a
/// patient seen on Monday gets one of Monday's doctors. A filter's buckets are worked out once per
/// table, and the rows of a group follow each other. A row with no group, or a group with no
/// members, reads blank; so does a row `parent=` leaves out.
fn group_pool_reference(
    spec: &SequenceSpec,
    gen: &Gen,
    columns: &mut BTreeMap<String, Vec<Option<String>>>,
    mask: &[bool],
    built: &row_pool::Built,
    env: &Env,
) -> EngineResult<()> {
    let count = built.tables.len();
    let expression = gen.attr_or("filter", "").trim().to_string();
    type Picker = (
        Option<(String, String)>,
        Option<BTreeMap<String, Vec<usize>>>,
    );
    let mut picker: Option<(std::rc::Rc<PoolTable>, Picker)> = None;
    let mut published: Vec<Vec<Option<String>>> = vec![vec![None; count]; built.fields.len()];
    let mut separators: BTreeMap<&str, Vec<Option<Separator>>> = built
        .list_fields
        .iter()
        .map(|field| (field.as_str(), vec![None; count]))
        .collect();
    for (row, table) in built.tables.iter().enumerate() {
        if !mask.get(row).copied().unwrap_or(false) || table.count < 1 {
            continue;
        }
        if !picker
            .as_ref()
            .is_some_and(|(seen, _)| std::rc::Rc::ptr_eq(seen, table))
        {
            let equality = if expression.is_empty() {
                None
            } else {
                pool::parse_equality_filter(&expression, table, &|name| columns.contains_key(name))
            };
            let buckets = equality
                .as_ref()
                .map(|(field, _)| pool::bucket_by_field(table, field));
            picker = Some((table.clone(), (equality, buckets)));
        }
        let Some((_, (equality, buckets))) = picker.as_ref() else {
            continue;
        };
        let eligible = ref_candidates(
            &expression,
            equality,
            buckets,
            &built.name,
            table,
            columns,
            &env.lists.borrow(),
            row,
        )?;
        let m = draw_member(&env.config.seed, &spec.name, &eligible, row, 0);
        for (k, field) in built.fields.iter().enumerate() {
            published[k][row] = Some(
                table
                    .columns
                    .get(field)
                    .and_then(|c| c.get(m).cloned())
                    .unwrap_or_default(),
            );
        }
        for (field, rows) in &mut separators {
            rows[row] = table.lists.get(*field).and_then(|c| c.separator_at(m));
        }
    }
    for (field, rows) in separators {
        env.keep_cuts(&format!("{}.{field}", spec.name), Some(Cuts::Rows(rows)));
    }
    for (field, values) in built.fields.iter().zip(published) {
        columns.insert(format!("{}.{}", spec.name, field), values);
    }
    Ok(())
}

/// Every field of the member each row took, under `Ref.field`; `-1` is a row that took none.
fn publish_members(
    spec: &SequenceSpec,
    table: &PoolTable,
    members: &[isize],
    columns: &mut BTreeMap<String, Vec<Option<String>>>,
    env: &Env,
) {
    for field in &table.fields {
        let empty = Vec::new();
        let column = table.columns.get(field).unwrap_or(&empty);
        let values: Vec<Option<String>> = members
            .iter()
            .map(|m| {
                if *m < 0 {
                    None
                } else {
                    Some(column.get(*m as usize).cloned().unwrap_or_default())
                }
            })
            .collect();
        let name = format!("{}.{}", spec.name, field);
        env.keep_cuts(
            &name,
            table.lists.get(field).map(|cuts| cuts.taken(members)),
        );
        columns.insert(name, values);
    }
}

/// The row's own columns, for the general filter path.
struct RowScope<'a> {
    columns: &'a BTreeMap<String, Vec<Option<String>>>,
    lists: &'a row_pool::Lists,
    table: &'a PoolTable,
    row: usize,
    /// The ROW columns the filter actually read, and what they held — see
    /// [`pool::row_values_detail`]. Shared across the candidates, because the
    /// row's values are the same for all of them.
    read: std::cell::RefCell<BTreeMap<String, String>>,
}

/// A candidate member's fields first, then the row's columns.
///
/// A qualified `Pool.field` always means the member's field — the escape hatch
/// TDC232 points at. A name that is both a field and a column is refused by the
/// validator, so this never has to guess.
struct MemberScope<'a> {
    outer: &'a RowScope<'a>,
    member: usize,
}

impl MemberScope<'_> {
    /// The member's field `name` stands for, qualified or not.
    fn field_name<'n>(&self, name: &'n str) -> Option<&'n str> {
        let table = self.outer.table;
        let field = name
            .strip_prefix(table.name.as_str())
            .and_then(|rest| rest.strip_prefix('.'))
            .unwrap_or(name);
        table.columns.contains_key(field).then_some(field)
    }

    fn field(&self, name: &str) -> Option<String> {
        let column = self.outer.table.columns.get(self.field_name(name)?)?;
        Some(column.get(self.member).cloned().unwrap_or_default())
    }
}

impl expr::Scope for MemberScope<'_> {
    fn has(&self, name: &str) -> bool {
        self.field(name).is_some() || self.outer.columns.contains_key(name)
    }

    fn value(&self, name: &str) -> String {
        if let Some(found) = self.field(name) {
            return found;
        }
        let value = self
            .outer
            .columns
            .get(name)
            .and_then(|c| c.get(self.outer.row).cloned().flatten())
            .unwrap_or_default();
        if self.outer.columns.contains_key(name) {
            self.outer
                .read
                .borrow_mut()
                .insert(name.to_string(), value.clone());
        }
        value
    }

    /// The same places, asked for the elements. The row's column is read as text too, so that the
    /// refusal for "nobody matched" can say what it held.
    fn list(&self, name: &str) -> Option<Vec<String>> {
        if let Some(field) = self.field_name(name) {
            return self.outer.table.items(field, self.member);
        }
        let row = self.outer.row;
        let cell = |n: &str| cell_text(self.outer.columns, n, row);
        let items = self.outer.lists.at(name, row, &cell)?;
        self.value(name);
        Some(items)
    }
}

/// The columns of a run. The pools come in already built — a run's own, which its
/// `each=` lines print as well, or the outer run's, which is how a POOL body is
/// materialised so that one of its members can draw from a pool above it.
fn build_columns_with(
    env: &Env,
    prebuilt: Option<&BTreeMap<String, PoolTable>>,
    // The row's columns, when this is one row's table of a per-row pool: a member reads a name
    // that is not one of its fields from here. The validator has made sure none of them is also
    // a field (TDC320).
    outer: Option<&row_pool::Outer>,
) -> EngineResult<BTreeMap<String, Vec<Option<String>>>> {
    let count = env.config.count.max(0) as usize;
    let mut columns: BTreeMap<String, Vec<Option<String>>> = BTreeMap::new();
    // A config-level group over pool references settles every one of its members
    // at once, the first time any of them is reached: a later member needs the
    // picks of the ones before it, and a pick is not a column to read back.
    let mut pool_group_picks: BTreeMap<String, Vec<isize>> = BTreeMap::new();
    // The REAL value behind a date column's text, for the columns some offset reads.
    //
    // A date cell holds a PRESENTATION: `02/03/2026` in an en locale, `03.02.2026`
    // in a ru one, `March 2` under format="MMMM D". Reading a date back out of that
    // is guesswork at best and impossible at worst — the last form has thrown the
    // year away. So the column that produced it keeps what it actually generated,
    // and an offset measures from THAT. Only the columns named by some `of=` are
    // kept, so a config with no offset in it pays nothing.
    // Before a single row exists: can the uniq groups cover `count` at all? The
    // post-build check asks the same question over the finished columns, which means
    // reaching it costs the allocation this refusal is meant to save.
    check_env_uniq_capacity(env.config, count)?;

    let mut instants: BTreeMap<String, Vec<Option<i64>>> = BTreeMap::new();
    // An offset inside a `<case>` or an `if=` branch counts too.
    let wants_instant: BTreeSet<String> = branch_derived::offset_sources(env.config);

    // Built-ins first. They are positional, consume no randomness, and are
    // therefore identical for a given count no matter what else the config does.
    let mut counts = Vec::with_capacity(count);
    let mut first = Vec::with_capacity(count);
    let mut last = Vec::with_capacity(count);
    let mut total = Vec::with_capacity(count);
    for i in 0..count {
        counts.push(Some((i + 1).to_string()));
        first.push(Some(if i == 0 { "true" } else { "false" }.to_string()));
        last.push(Some(
            if i + 1 == count { "true" } else { "false" }.to_string(),
        ));
        total.push(Some(count.to_string()));
    }
    columns.insert("_count".to_string(), counts);
    columns.insert("_first".to_string(), first);
    columns.insert("_last".to_string(), last);
    columns.insert("_total".to_string(), total);
    if let Some(outer) = outer {
        for (name, values) in &outer.columns {
            columns.insert(name.clone(), values.clone());
        }
        for (name, kept) in &outer.instants {
            instants.insert(name.clone(), kept.clone());
        }
        for (name, items) in &outer.lists {
            env.keep_cuts(name, Some(Cuts::Exact(items.clone())));
        }
    }

    let mut prng = prng::create(&env.config.seed);

    // Pools first, and off a DERIVED seed. A pool must be invisible to every
    // column it does not feed: adding one leaves the ids, the ages and the names
    // exactly where they were, so an old snapshot still matches.
    let tables = match prebuilt {
        Some(built) => built.clone(),
        None => build_pool_tables(env)?,
    };

    // Env-level groups are settled the moment their last member exists, not after the
    // whole table: a column declared below a group reads its members, and has to read the
    // values the group leaves behind. Settled after the loop, a `<uniq>` rearranged B under
    // a pool lookup that had already picked by the old B, and a formula of a `<distinct>`
    // member kept the value the group then repaired. Members sit together inside their
    // group's tag and a column reads only what is declared above it, so "after the last
    // member" is early enough for every reader. Both draw from keyed streams, so settling
    // earlier moves no other column.
    let mut groups = PendingGroups::of(env.config);
    for (index, spec) in env.config.sequences.iter().enumerate() {
        groups.settle(env, &mut columns, &mut instants, count, index)?;
        // Everything published so far, kept only if an expression somewhere can name it.
        // At the TOP of the iteration rather than the bottom: several shapes below finish
        // with `continue`, and one place every path passes through cannot forget a column.
        // A column is written once inside this loop, so the first copy is the final one.
        for (name, column) in columns.iter() {
            env.remember_sibling(name, column);
        }
        for (name, kept) in instants.iter() {
            env.remember_instants(name, kept);
        }

        // A per-row pool: every row's table, built at this place among the columns, so it
        // reads the columns above it and the ones below read it.
        if let Source::RowPool(row_pool_spec) = &spec.source {
            let built =
                row_pool::register(row_pool_spec, env, &mut columns, &instants, &tables, count)?;
            env.lists.borrow_mut().add(built);
            continue;
        }

        // Named one by one rather than as "that shape": each is a separate piece
        // of work, and a single message would hide which one is actually holding
        // a config up.
        let mask = parent_mask(spec, &columns, count)?;
        // In the order of the file: a row's place in this list is its number inside the group,
        // and layouts, counters and walks all go by it.
        let rows = per_row::rows_of(&mask);
        let applicable = rows.len();
        // A column that takes part in a uniq is dealt over the whole run — see `whole_run` on
        // the stream for why uniq keeps that guarantee.
        let whole_run = env
            .config
            .env_uniq_groups
            .iter()
            .any(|group| group.contains(&spec.name))
            || !uniq_fields(spec).is_empty();
        let column_stream = |id: &str| {
            per_row::Stream::with_rows(&env.config.seed, id, rows.clone())
                .dealt_whole_run(whole_run)
        };

        // A reference to a <pool>: this row gets one member, and every field of
        // that member is published under `Ref.field`. Resolved HERE, in
        // declaration order, so a later `<switch on="Doc.city">` finds it.
        if let Source::Gen(gen) = &spec.source {
            if gen.gen_type == "pool" {
                // A pool shared by a group of rows: one member of THIS row's group table.
                let lived = env
                    .lists
                    .borrow()
                    .pool(gen.attr_or("value", "").trim())
                    .filter(|built| built.group)
                    .cloned();
                if let Some(built) = lived {
                    group_pool_reference(spec, gen, &mut columns, &mask, &built, env)?;
                    continue;
                }
                pool_reference(
                    spec,
                    gen,
                    &mut columns,
                    &mask,
                    count,
                    &tables,
                    &env.config.seed,
                    env,
                    &mut pool_group_picks,
                )?;
                continue;
            }
            // A running total down a column. Resolved HERE, in declaration
            // order, so it reads a column that already exists — which is also
            // why `of=` must name a sequence declared above it.
            if gen.gen_type == "running" {
                running_column(spec, gen, &mut columns, count)?;
                continue;
            }
            // Arithmetic over the columns beside it. Resolved here for the same
            // reason as the two below: it reads columns that already exist, so
            // every name in `expr=` has to be declared above. Unlike them it
            // needs only its OWN row, which is why it also streams.
            if gen.gen_type == "formula" {
                // `prev()` may look back one row only when rows are computed in
                // order, which is what `mode="sequential"` promises.
                formula_column(
                    spec,
                    gen,
                    &mut columns,
                    count,
                    env.config.mode.as_deref() == Some("sequential"),
                    &mask,
                    &env.lists.borrow(),
                )?;
                continue;
            }
            // A statistic over the whole run. Resolved here for the same reason
            // and by the same rule: it reads a column that already exists, so
            // `of=` has to name a sequence declared above it.
            if gen.gen_type == "stat" {
                stat_column(spec, gen, &mut columns, count)?;
                continue;
            }
            // A date measured from another date, for the same reason and by the
            // same rule: it reads a column that already exists.
            if date_offset::is_offset(&gen.gen_type, &gen.attrs) {
                date_offset_column(
                    spec,
                    gen,
                    &mut columns,
                    &mut instants,
                    &wants_instant,
                    count,
                    &env.config.seed,
                    env.config.locale.as_deref(),
                    &mask,
                )?;
                continue;
            }
        }

        if let Some(separator) = own_generator(spec).and_then(list_separator) {
            env.keep_cuts(&spec.name, Some(Cuts::Same(separator)));
        }

        match &spec.source {
            // `common.vehicle.model.${{Brand}}` — the pack to draw from is
            // decided by another column, so the address is not known until the
            // row is. Handled here rather than in the generator, because this is
            // the only place the sibling columns exist.
            Source::Gen(gen)
                if gen.gen_type == "template" && gen.attr_or("value", "").contains("${{") =>
            {
                let lookup = |row: usize| RowLookup {
                    columns: &columns,
                    row,
                    lists: None,
                };
                let mut values = Vec::with_capacity(rows.len());
                for &row in &rows {
                    values.push(dynamic_template_at(
                        gen,
                        &spec.name,
                        row,
                        &lookup(row),
                        &env.config.seed,
                        env,
                    )?);
                }
                columns.insert(spec.name.clone(), spread(&rows, values, count));
            }

            // A single column cannot be both proportional and unique, so —
            // unlike the compound path, which only rearranges — uniq changes
            // the draw: without replacement, one PRNG draw per pick. A counter's
            // values are different already, and an http column's uniq is a check
            // of the answers (engine::http_uniq): neither has anything to draw.
            Source::Gen(gen) if uniq_needs_column(spec) => {
                let values = if applicable == 0 {
                    Vec::new()
                } else {
                    super::uniq_simple::build(
                        &spec.name,
                        gen,
                        applicable,
                        &mut own_stream(&env.config.seed, &spec.name),
                        env,
                        &column_stream(&spec.name),
                    )?
                };
                columns.insert(spec.name.clone(), spread(&rows, values, count));
            }

            Source::Gen(gen) => {
                let mut anomaly_flags = vec![false; applicable];
                let stream = column_stream(&spec.name);
                let flag_named = gen
                    .attr("anomaly_flag")
                    .map(str::trim)
                    .is_some_and(|f| !f.is_empty());
                // With `repeat` the anomaly label is a LIST parallel to the values, saying
                // which ELEMENT spiked rather than merely that one did.
                let mut repeat_flags: Option<Vec<String>> = None;
                let values = match repeat::parse(&gen.attrs)? {
                    // With `repeat` the anomaly label is a LIST parallel to the values, built
                    // by the same road a repeat takes wherever it is written.
                    Some(repeat_spec) => {
                        let mut collected = flag_named.then(Vec::new);
                        let built = repeat_values(
                            gen,
                            &repeat_spec,
                            applicable,
                            &mut prng,
                            env,
                            Some(&stream),
                            collected.as_mut(),
                            env,
                        )?;
                        repeat_flags = collected;
                        built
                    }
                    None => {
                        // A column some `<gen type="date" of="…">` measures from keeps the
                        // instant it generated beside the text it renders. Nothing else asks,
                        // so nothing else allocates.
                        let mut collected: Option<Vec<Option<i64>>> = (gen.gen_type == "date"
                            && wants_instant.contains(&spec.name))
                        .then(Vec::new);
                        let built = column_values_into(
                            gen,
                            applicable,
                            &mut prng,
                            env,
                            Some(&stream),
                            Some(&mut anomaly_flags),
                            collected.as_mut(),
                            Some(Neighbours {
                                siblings: env,
                                rows: &[],
                            }),
                        )?;
                        // Attach the instants only if the build actually filled them for
                        // every row. A sink that was asked for and left empty is NOT "this
                        // column has no date on any row" — it is "this build never wrote
                        // one", and the two answers are opposite. Refusing to attach gives
                        // the text reading, which either works or names the problem out loud.
                        if let Some(drawn) = collected.filter(|d| d.len() == applicable) {
                            // Laid over the real rows exactly as the values are: a filtered
                            // column builds compacted and is spread afterwards, so the two must
                            // be spread the same way or an offset would measure row 3 from
                            // row 1's date.
                            let mut over = vec![None; count];
                            for (i, row) in rows.iter().enumerate() {
                                over[*row] = drawn.get(i).copied().flatten();
                            }
                            instants.insert(spec.name.clone(), over);
                        }
                        built
                    }
                };
                columns.insert(spec.name.clone(), spread(&rows, values, count));
                // A child compares what this column drew, so a column whose cells print
                // something else is built a second time without what happens after the draw.
                if let Some(drawn) = drawn_gen(spec, &env.config.sequences) {
                    let values = column_values(
                        &drawn,
                        applicable,
                        &mut prng,
                        env,
                        Some(&stream),
                        None,
                        Some(Neighbours {
                            siblings: env,
                            rows: &[],
                        }),
                    )?;
                    columns.insert(drawn_name(&spec.name), spread(&rows, values, count));
                }

                if let Some(flag_name) = gen
                    .attr("anomaly_flag")
                    .map(str::trim)
                    .filter(|f| !f.is_empty())
                {
                    // The ground-truth companion: which rows the run chose to spike. It
                    // shares the parent mask, so the label is absent exactly where the value
                    // is — a detector trained on this cannot learn from a label the data
                    // never had. With `repeat` the label is a LIST parallel to the values,
                    // saying which ELEMENT spiked rather than merely that one did.
                    let labels = repeat_flags.unwrap_or_else(|| {
                        anomaly_flags
                            .into_iter()
                            .map(|on| if on { "true" } else { "false" }.to_string())
                            .collect()
                    });
                    columns.insert(flag_name.to_string(), spread(&rows, labels, count));
                }
            }

            Source::Mix(mix) => {
                let mut flags = vec![false; applicable];
                // The '#switch' suffix is a stable historical key: the streaming engine
                // spells it that way so a <mix> keeps the values of the <switch> it replaced.
                let stream = column_stream(&format!("{}#switch", spec.name));
                let mut separators =
                    list_items::mix_holds_list(mix).then(|| vec![None; applicable]);
                let values = mix_values(
                    mix,
                    applicable,
                    &mut prng,
                    Some(&mut flags),
                    env,
                    Some(&stream),
                    Around {
                        columns: &columns,
                        siblings: env,
                    },
                    separators.as_deref_mut(),
                )?;
                columns.insert(spec.name.clone(), spread(&rows, values, count));
                if let Some(separators) = separators {
                    let mut by_row = vec![None; count];
                    for (&row, separator) in rows.iter().zip(separators) {
                        by_row[row] = separator;
                    }
                    env.keep_cuts(&spec.name, Some(Cuts::Rows(by_row)));
                }

                if let Some(flag_name) =
                    mix.flag.as_deref().map(str::trim).filter(|f| !f.is_empty())
                {
                    // The ground-truth companion: which rows took a case declared
                    // anomalous. A detector trained on this cannot learn from a
                    // label the data never had.
                    columns.insert(
                        flag_name.to_string(),
                        spread(
                            &rows,
                            flags
                                .into_iter()
                                .map(|on| if on { "true" } else { "false" }.to_string())
                                .collect(),
                            count,
                        ),
                    );
                }
            }

            Source::Switch(sw) => {
                let mut values = vec![None; count];
                let mut separators = list_items::switch_holds_list(sw).then(|| vec![None; count]);
                fill_branches(
                    sw,
                    &column_stream(&spec.name),
                    &rows,
                    &mut prng,
                    env,
                    Around {
                        columns: &columns,
                        siblings: env,
                    },
                    |at, value, separator| {
                        values[rows[at]] = Some(value);
                        if let Some(separators) = &mut separators {
                            separators[rows[at]] = separator;
                        }
                    },
                )?;
                columns.insert(spec.name.clone(), values);
                env.keep_cuts(&spec.name, separators.map(Cuts::Rows));
            }

            Source::Compute(tree) => {
                // Derived, not drawn: it reads the columns already built and
                // takes no randomness, which is why declaration order alone
                // decides what it can see.
                let mut derived = Vec::with_capacity(count);
                for row in 0..count {
                    derived.push(Some(compute_row(&spec.name, tree, &columns, row)?));
                }
                columns.insert(spec.name.clone(), derived);
            }

            Source::Items(items) => {
                // The body in declaration order — one pass, because the order
                // the gens draw in is part of the contract and taking the named
                // ones first would shift every column after this sequence.
                let mut composed = vec![String::new(); applicable];
                let mut produced: Vec<(String, Vec<String>)> = Vec::new();

                // `uniq="true"` on a composed value. A concatenation is unique
                // exactly when the join is injective — true when ONE part is
                // drawn and the rest are constants, because appending a constant
                // cannot make two different draws collide. Two drawn parts is the
                // variable-width trap and the validator refuses it (TDC220), so
                // this counts rather than assumes.
                let drawn_parts = items.iter().filter(|i| matches!(i, Item::Gen(_))).count();
                let uniq_draw = drawn_parts == 1 && uniq_needs_column(spec);
                // Unnamed parts are numbered among ALL parts, literals included, because that
                // is how the streaming engine numbers them.
                let mut unnamed = 0usize;

                for item in items {
                    match item {
                        Item::Text(text) => {
                            for cell in composed.iter_mut() {
                                cell.push_str(text);
                            }
                        }
                        // A constant costs no draw at all — that is the whole
                        // reason it exists rather than a one-value generator.
                        Item::Constant { name, text } => {
                            produced.push((name.clone(), vec![text.clone(); applicable]));
                        }
                        Item::Field(field) => {
                            let part = column_stream(&format!("{}.{}", spec.name, field.name));
                            produced.push((
                                field.name.clone(),
                                column_values(
                                    &field.gen,
                                    applicable,
                                    &mut prng,
                                    env,
                                    Some(&part),
                                    None,
                                    Some(Neighbours {
                                        siblings: env,
                                        rows: &[],
                                    }),
                                )?,
                            ));
                        }
                        Item::Gen(gen) => {
                            let part = column_stream(&format!("{}#p{unnamed}", spec.name));
                            unnamed += 1;
                            let values = if uniq_draw {
                                super::uniq_simple::build(
                                    &spec.name,
                                    gen,
                                    applicable,
                                    &mut own_stream(&env.config.seed, &spec.name),
                                    env,
                                    &part,
                                )?
                            } else {
                                column_values(
                                    gen,
                                    applicable,
                                    &mut prng,
                                    env,
                                    Some(&part),
                                    None,
                                    Some(Neighbours {
                                        siblings: env,
                                        rows: &[],
                                    }),
                                )?
                            };
                            for (cell, value) in composed.iter_mut().zip(values) {
                                cell.push_str(&value);
                            }
                        }
                    }
                }

                let fields: Vec<&Field> = named_fields(items).collect();
                if !spec.distinct_groups.is_empty() {
                    enforce_distinct(spec, &fields, &mut produced, &env.config.seed, env, &rows)?;
                }
                // The fields alone: a constant has nothing to rearrange, and every row holding it
                // takes no combination away.
                let uniq = uniq_fields(spec);
                if !uniq.is_empty() && applicable > 0 {
                    let (mut arranged, constants) = produced
                        .into_iter()
                        .partition::<Vec<_>, _>(|(name, _)| uniq.iter().any(|f| f.name == *name));
                    enforce_uniq_redrawing(spec, &uniq, &mut arranged, applicable, &mut prng, env)?;
                    produced = arranged.into_iter().chain(constants).collect();
                }
                // Only when something unnamed actually composed it. A body of
                // nothing but named items has no value of its own, and
                // `${{Name}}` stays the literal marker that says you meant a
                // field.
                if composes_own_value(items) {
                    columns.insert(spec.name.clone(), spread(&rows, composed, count));
                }
                keep_field_cuts(env, spec, &fields);
                for (field_name, values) in produced {
                    columns.insert(
                        format!("{}.{field_name}", spec.name),
                        spread(&rows, values, count),
                    );
                }
            }

            Source::Fields(fields) => {
                // Every field draws from the SHARED stream, in declaration
                // order. That is what keeps a compound coherent: the city and
                // the postcode of one generated address belong to the same row,
                // not to two independent ones. Interleaving them differently
                // would still produce plausible values and pair the wrong ones.
                let mut produced: Vec<(String, Vec<String>)> = Vec::with_capacity(fields.len());
                for field in fields {
                    let stream = column_stream(&format!("{}.{}", spec.name, field.name));
                    produced.push((
                        field.name.clone(),
                        column_values(
                            &field.gen,
                            applicable,
                            &mut prng,
                            env,
                            Some(&stream),
                            None,
                            Some(Neighbours {
                                siblings: env,
                                rows: &[],
                            }),
                        )?,
                    ));
                }
                let fields: Vec<&Field> = fields.iter().collect();
                keep_field_cuts(env, spec, &fields);
                // Both run over FINISHED fields: a group's members must all
                // exist before the constraint between them means anything.
                if !spec.distinct_groups.is_empty() {
                    enforce_distinct(spec, &fields, &mut produced, &env.config.seed, env, &rows)?;
                }
                if spec.uniq {
                    enforce_uniq_redrawing(
                        spec,
                        &fields,
                        &mut produced,
                        applicable,
                        &mut prng,
                        env,
                    )?;
                }
                for (name, values) in produced {
                    columns.insert(
                        format!("{}.{name}", spec.name),
                        spread(&rows, values, count),
                    );
                }
            }

            Source::Branches(branches, constants) => {
                let built = conditional(
                    branches,
                    &mut prng,
                    &columns,
                    &mask,
                    env,
                    &column_stream(&spec.name),
                )?;
                columns.insert(spec.name.clone(), built.values);
                env.keep_cuts(&spec.name, built.cuts);
                for (flag_name, flag_values) in built.flags {
                    columns.insert(flag_name, flag_values);
                }
                // A constant field is the same text on every row, whichever branch
                // fired or none, and it costs no draw. Outside the parent's rows it is
                // empty, as every child's columns are.
                for constant in constants {
                    columns.insert(
                        format!("{}.{}", spec.name, constant.name),
                        mask.iter()
                            .map(|&kept| kept.then(|| constant.text.clone()))
                            .collect(),
                    );
                }
            }

            // Registered at the top of the loop, before the mask: it never reaches here.
            Source::RowPool(_) => {}
        }
    }

    // Whatever is left: a group whose last member is the last sequence.
    groups.settle(
        env,
        &mut columns,
        &mut instants,
        count,
        env.config.sequences.len(),
    )?;
    // What a column drew was kept for the children built above; it is no column of the config's.
    columns.retain(|name, _| !is_kept_beside(name));

    Ok(columns)
}

/// The generator that makes the whole of a sequence's own value, when it is the same one on every
/// row: its own `<gen>`, or the only thing a composed body writes.
fn own_generator(spec: &SequenceSpec) -> Option<&Gen> {
    match &spec.source {
        Source::Gen(gen) => Some(gen),
        Source::Items(items) => sole_item(items),
        _ => None,
    }
}

/// Keep where the named fields that repeat are cut. A field a `<distinct>` redrew or a `uniq=`
/// rearranged is still made by its own generator alone, so one separator cuts it all the same.
fn keep_field_cuts(env: &Env, spec: &SequenceSpec, fields: &[&Field]) {
    for field in fields {
        let cuts = list_separator(&field.gen).map(Cuts::Same);
        env.keep_cuts(&format!("{}.{}", spec.name, field.name), cuts);
    }
}

/// The env-level groups not yet settled — see the call before the build loop.
///
/// `settle(index)` settles every group whose members all lie before `index`;
/// `sequences.len()` settles whatever is left. Within one call, `<distinct>`
/// before `<uniq>`, the order they had when both ran after the loop. A settled
/// member's copy in the expression cache is replaced: the cache keeps the first
/// copy it sees, and that copy was taken before the group touched the column.
struct PendingGroups {
    position: BTreeMap<String, usize>,
    distinct: Vec<Vec<String>>,
    uniq: Vec<Vec<String>>,
}

impl PendingGroups {
    fn of(config: &Config) -> Self {
        Self {
            position: config
                .sequences
                .iter()
                .enumerate()
                .map(|(i, spec)| (spec.name.clone(), i))
                .collect(),
            distinct: config.env_distinct_groups.clone(),
            uniq: config.env_uniq_groups.clone(),
        }
    }

    fn ready(&self, group: &[String], index: usize) -> bool {
        group
            .iter()
            .all(|name| self.position.get(name).is_none_or(|&at| at < index))
    }

    fn settle(
        &mut self,
        env: &Env,
        columns: &mut BTreeMap<String, Vec<Option<String>>>,
        instants: &mut BTreeMap<String, Vec<Option<i64>>>,
        count: usize,
        index: usize,
    ) -> EngineResult<()> {
        let (distinct, rest): (Vec<_>, Vec<_>) = std::mem::take(&mut self.distinct)
            .into_iter()
            .partition(|group| self.ready(group, index));
        self.distinct = rest;
        let (uniq, rest): (Vec<_>, Vec<_>) = std::mem::take(&mut self.uniq)
            .into_iter()
            .partition(|group| self.ready(group, index));
        self.uniq = rest;
        // Below its group, a member is read as its cell: the group moves or redraws the values.
        for name in distinct.iter().chain(uniq.iter()).flatten() {
            columns.remove(&drawn_name(name));
        }
        if !distinct.is_empty() {
            enforce_env_distinct(env, columns, instants, count, &distinct)?;
        }
        if !uniq.is_empty() {
            enforce_env_uniq(env, columns, instants, count, &uniq)?;
        }
        for name in distinct.iter().chain(uniq.iter()).flatten() {
            if let Some(column) = columns.get(name) {
                env.replace_sibling(name, column);
            }
        }
        Ok(())
    }
}

// ── uniq and distinct ────────────────────────────────────────────────────────

/// How many redraws a `<distinct>` gets before its source is called too small.
///
/// A fuse, not a tuning knob. Without one, three fields over a pool of two values would loop for
/// as long as the run lasts and look like a hang rather than the impossible request it is. One
/// number for every engine: a config one of them can finish is never refused by another.
pub(super) const DISTINCT_FUSE: usize = 1000;

/// How many independent redraws before a `uniq=` config is declared impossible.
const UNIQ_REDRAW_ATTEMPTS: usize = 8;

/// `<distinct>` — fields inside one group must differ from each other within a row.
///
/// Redraw on collision, field by field, in declaration order. A person's city of
/// birth and city of residence come from the same list and are usually
/// different; without this they coincide about as often as the list is short.
///
/// Every attempt has a stream of its own, named for the field and the attempt number and keyed by
/// `seed` — the run's, or a pack body's own. The streaming engines redraw under the same names,
/// so every engine lands on the same replacement. `rows` are the absolute rows of the positions,
/// empty when the two are the same. The fuse is there because a one-value list can never satisfy
/// two fields, and spinning forever would say far less than naming the problem.
fn enforce_distinct(
    spec: &SequenceSpec,
    fields: &[&Field],
    produced: &mut [(String, Vec<String>)],
    seed: &str,
    env: &Env,
    rows: &[usize],
) -> EngineResult<()> {
    for group in &spec.distinct_groups {
        let members: Vec<(usize, &Field)> = group
            .iter()
            .filter_map(|name| {
                let slot = produced.iter().position(|(n, _)| n == name)?;
                Some((slot, *fields.iter().find(|f| f.name == *name)?))
            })
            .collect();
        if members.len() < 2 {
            continue;
        }

        for i in 0..produced[members[0].0].1.len() {
            let row = rows.get(i).copied().unwrap_or(i);
            let mut seen: Vec<String> = Vec::new();
            for &(slot, field) in &members {
                let mut value = produced[slot].1[i].clone();
                let mut attempts = 0usize;
                while seen.contains(&value) {
                    if attempts >= DISTINCT_FUSE {
                        return invalid(&format!(
                            "<distinct> in sequence \"{}\": could not find a value for field \
                             \"{}\" different from the others after {DISTINCT_FUSE} \
                             attempts — its source likely has too few distinct values.",
                            spec.name, field.name
                        ));
                    }
                    attempts += 1;
                    let cell = Cell {
                        seed,
                        stream_id: &format!("{}.{}#d{attempts}", spec.name, field.name),
                        row,
                        env,
                        siblings: env,
                    };
                    value = cell.of_gen(&field.gen, &mut cell.generator())?.0;
                }
                produced[slot].1[i] = value.clone();
                seen.push(value);
            }
        }
    }
    Ok(())
}

/// `uniq="true"` — no two rows carry the same tuple.
///
/// The values are only rearranged, never replaced, so a declared `percent=`
/// share comes through untouched. Uniqueness and an exact distribution are not a
/// trade here. Checked before any output: a cheap upper bound first, then the
/// builder's own answer.
fn arrange_unique(produced: &mut [(String, Vec<String>)], count: usize) -> Result<(), usize> {
    let columns: Vec<Vec<String>> = produced.iter().map(|(_, v)| v.clone()).collect();

    // Already unique as drawn? Then there is nothing to rearrange, and moving values anyway
    // would only make this engine disagree with the exact one, which checks the same thing
    // first and leaves a passing draw untouched. Cheap enough to always ask: one pass, one set.
    // NUL joins the tuple because a generated value cannot contain it, so no two different
    // tuples can join into the same key.
    let mut seen: std::collections::HashSet<String> = std::collections::HashSet::new();
    let collided = (0..count).any(|i| {
        let key = columns
            .iter()
            .map(|c| c.get(i).map(String::as_str).unwrap_or(""))
            .collect::<Vec<_>>()
            .join("\0");
        !seen.insert(key)
    });
    if !collided {
        return Ok(());
    }

    let column_counts: Vec<Vec<usize>> = columns.iter().map(|c| uniq::value_counts(c)).collect();

    let upper = uniq::upper_bound(&column_counts);
    if count > upper {
        return Err(upper);
    }

    let arranged = uniq::arrange(&columns);
    if arranged.distinct < count {
        return Err(arranged.distinct);
    }

    for (slot, column) in produced.iter_mut().zip(arranged.columns) {
        slot.1 = column;
    }
    Ok(())
}

/// `uniq="true"`, and a fresh draw when the first one happened to be
/// unarrangeable.
///
/// The arranger may only rearrange what was drawn — that is what keeps
/// `percent=` exact. But when nothing pins the proportions, a lopsided draw is
/// an accident of sampling rather than something to protect, and refusing the
/// whole run over it blames the value lists for a problem they do not have.
///
/// This runs ONLY where the arranger failed, so no config that works today
/// shifts by a byte — a successful run consumes exactly the draws it always did.
///
/// When the columns come from an exact quota, a redraw returns the same multiset
/// in a different order and cannot help. That is detected after one attempt and
/// reported as what it is, rather than retried seven more times for nothing.
#[allow(clippy::too_many_arguments)]
fn enforce_uniq_redrawing(
    spec: &SequenceSpec,
    fields: &[&Field],
    produced: &mut [(String, Vec<String>)],
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
) -> EngineResult<()> {
    if arrange_unique(produced, count).is_ok() {
        return Ok(());
    }

    // A share is exact over the rows the group covers on every draw, not on the first one alone:
    // dealt in windows, a redraw can be as uneven as the draw it replaces.
    let over_the_run = per_row::Stream::redrawn_over_the_run(&env.config.seed);
    // A distribution parameter may name a column above. The redraw reads it at the position it
    // fills.
    let beside = SiblingScope {
        rows: &[],
        siblings: env,
    };
    let first_signature = uniq_signature(produced);
    let mut best = 0usize;
    for attempt in 0..UNIQ_REDRAW_ATTEMPTS {
        for (slot, field) in produced.iter_mut().zip(fields) {
            // The generators that deal a list; the others read nothing but the PRNG here.
            let dealt = matches!(
                field.gen.gen_type.as_str(),
                "text" | "file" | "template" | "number"
            )
            .then_some(&over_the_run);
            let drawn =
                generate_in_column(&field.gen, count, prng, env, None, Some(&beside), dealt)?;
            slot.1 = finish(drawn, &field.gen.attrs, prng, None, None)?;
        }

        // The same value frequencies mean the draw is quota-fixed: every further
        // attempt would produce this multiset again.
        let quota_fixed = attempt == 0 && uniq_signature(produced) == first_signature;
        match arrange_unique(produced, count) {
            Ok(()) => return Ok(()),
            Err(achievable) => {
                best = best.max(achievable);
                if quota_fixed {
                    return invalid(&format!(
                        "uniq: sequence \"{}\" cannot produce {count} unique combinations. Its \
                         values are drawn to an exact share (percent=, or a weighted pack), so \
                         their proportions are fixed by the config, and those proportions allow \
                         at most {achievable} distinct rows. Add more values to a field (more \
                         distinct names, wider ranges…), relax the share, or lower the count.",
                        spec.name
                    ));
                }
            }
        }
    }

    invalid(&format!(
        "uniq: sequence \"{}\" cannot produce {count} unique combinations — \
         {UNIQ_REDRAW_ATTEMPTS} independent draws each topped out around {best} distinct rows. \
         Its fields do not hold enough distinct values between them. Add more values to a field \
         (more distinct names, wider ranges…) or lower the count.",
        spec.name
    ))
}

/// Per field, its value frequencies sorted — what changes when a draw is not
/// quota-fixed.
fn uniq_signature(produced: &[(String, Vec<String>)]) -> String {
    produced
        .iter()
        .map(|(_, values)| {
            let mut counts = uniq::value_counts(values);
            counts.sort_unstable();
            counts
                .iter()
                .map(usize::to_string)
                .collect::<Vec<_>>()
                .join(",")
        })
        .collect::<Vec<_>>()
        .join("|")
}

/// Env-level `<distinct>`: the wrapped sequences differ from each other on every
/// row.
fn enforce_env_distinct(
    env: &Env,
    columns: &mut BTreeMap<String, Vec<Option<String>>>,
    instants: &mut BTreeMap<String, Vec<Option<i64>>>,
    count: usize,
    groups: &[Vec<String>],
) -> EngineResult<()> {
    for group in groups {
        let members = scalar_members(group, env.config, columns);
        if members.len() < 2 {
            continue;
        }

        // Repaired beside the columns rather than in them: a redraw that reads a fellow member
        // reads it as it was drawn, as the first draw did.
        let mut repaired: Vec<Vec<Option<String>>> = members
            .iter()
            .map(|name| columns.get(name).cloned().unwrap_or_default())
            .collect();
        // For a member that can hold a list: the rows drawn again, and what joins each new draw.
        let mut redrawn: Vec<Vec<(usize, Option<Separator>)>> = vec![Vec::new(); members.len()];
        for i in 0..count {
            let mut seen: Vec<String> = Vec::new();
            for ((name, values), again) in members.iter().zip(&mut repaired).zip(&mut redrawn) {
                // A row the member's parent filtered out holds nothing to repair.
                let (Some(spec), Some(Some(drawn))) = (env.config.sequence(name), values.get(i))
                else {
                    continue;
                };
                let mut value = drawn.clone();
                let mut separator = None;
                let mut attempts = 0usize;
                while seen.contains(&value) {
                    if attempts >= DISTINCT_FUSE {
                        return invalid(&format!(
                            "<distinct> across sequences: could not find a value for sequence \
                             \"{name}\" different from the others after {DISTINCT_FUSE} \
                             attempts — its source likely has too few distinct values."
                        ));
                    }
                    attempts += 1;
                    // Named for the sequence and the attempt, exactly as the streaming engine
                    // names it, so the replacement is the same value on both engines.
                    let cell = Cell {
                        seed: &env.config.seed,
                        stream_id: &format!("{name}#ed{attempts}"),
                        row: i,
                        env,
                        siblings: env,
                    };
                    Drawn { value, separator } = cell.of_sequence(spec, columns)?;
                }
                if attempts > 0 {
                    again.push((i, separator));
                }
                values[i] = Some(value.clone());
                seen.push(value);
            }
        }
        for ((name, values), again) in members.into_iter().zip(repaired).zip(redrawn) {
            instants.remove(&name);
            env.forget_instants(&name);
            let before = env.lists.borrow().cuts(&name).cloned();
            env.keep_cuts(&name, before.map(|cuts| cuts.redrawn(count, again)));
            columns.insert(name, values);
        }
    }
    Ok(())
}

/// Env-level `<uniq>`: no two rows carry the same tuple across the wrapped
/// sequences.
fn enforce_env_uniq(
    env: &Env,
    columns: &mut BTreeMap<String, Vec<Option<String>>>,
    instants: &mut BTreeMap<String, Vec<Option<i64>>>,
    count: usize,
    groups: &[Vec<String>],
) -> EngineResult<()> {
    let config = env.config;
    for group in groups {
        let members = scalar_members(group, config, columns);
        if members.len() < 2 {
            continue;
        }

        // Only the rows where EVERY member has a value: a row one member skips
        // has no tuple to make unique, and forcing one would invent a value the
        // config never asked for.
        let rows: Vec<usize> = (0..count)
            .filter(|i| {
                members.iter().all(|name| {
                    columns
                        .get(name)
                        .and_then(|c| c.get(*i))
                        .is_some_and(Option::is_some)
                })
            })
            .collect();
        if rows.is_empty() {
            continue;
        }

        let label = members.join(" × ");
        let mut by_row: BTreeMap<usize, Vec<String>> = BTreeMap::new();

        let subjects = subjects_of(&members, config);
        let blocks = partition_rows(&rows, &subjects, columns);
        let block_sizes: Vec<usize> = blocks.iter().map(Vec::len).collect();
        /*
         * Dealt before any block is looked at, so each one gets a fair share of
         * every value rather than whichever ones fell into it.
         *
         * TWO members are held back, for two different reasons. A `<switch>`
         * answers the subject of its own row, so moving it would put a male
         * name in a female row. And the SUBJECT itself is what the blocks were
         * cut by: deal it and the block no longer describes the rows in it. One
         * block means nothing was cut and the deal is skipped — it is NOT a
         * no-op there, it regroups the column by value and so changes the
         * arrangement.
         */
        let dealt: Vec<Option<Vec<Vec<String>>>> = members
            .iter()
            .map(|name| {
                let is_switch = config
                    .sequence(name)
                    .is_some_and(|spec| matches!(spec.source, Source::Switch(_)));
                if blocks.len() > 1 && !is_switch && !subjects.contains(name) {
                    let column: Vec<String> = rows
                        .iter()
                        .map(|i| columns[name][*i].clone().unwrap_or_default())
                        .collect();
                    Some(deal_across_blocks(&column, &block_sizes))
                } else {
                    None
                }
            })
            .collect();

        // Every block is measured BEFORE any of them is refused, because the
        // number the refusal carries has to describe the run the user asked for.
        // Refusing inside the loop reported one block's ceiling against the whole
        // run's count, which halves the answer on a two-subject group: a shape
        // that renders 23 rows was refused at 24 saying "at most 11", 11 being
        // what one of its two blocks holds. The reach of a cut group is the SUM
        // over its blocks, so that is what gets reported.
        let grids: Vec<Vec<Vec<String>>> = blocks
            .iter()
            .enumerate()
            .map(|(bi, block)| {
                members
                    .iter()
                    .enumerate()
                    .map(|(m, name)| {
                        dealt[m].as_ref().map_or_else(
                            || {
                                block
                                    .iter()
                                    .map(|row| columns[name][*row].clone().unwrap_or_default())
                                    .collect()
                            },
                            |d| d[bi].clone(),
                        )
                    })
                    .collect()
            })
            .collect();

        // Cheap: value counts, no arrangement. So every block can be measured
        // before any of them is refused.
        let uppers: Vec<usize> = grids
            .iter()
            .map(|grid| {
                let counts: Vec<Vec<usize>> = grid.iter().map(|c| uniq::value_counts(c)).collect();
                uniq::upper_bound(&counts)
            })
            .collect();
        if blocks
            .iter()
            .enumerate()
            .any(|(bi, b)| b.len() > uppers[bi])
        {
            return invalid(&uniq_group_message(&label, rows.len(), uppers.iter().sum()));
        }

        let arrangements: Vec<uniq::Arrangement> = grids.iter().map(|g| uniq::arrange(g)).collect();
        if arrangements
            .iter()
            .enumerate()
            .any(|(bi, a)| a.distinct < blocks[bi].len())
        {
            let reached: usize = arrangements.iter().map(|a| a.distinct).sum();
            return invalid(&uniq_group_message(&label, rows.len(), reached));
        }

        for (bi, block) in blocks.iter().enumerate() {
            let arranged = &arrangements[bi];
            for (k, row) in block.iter().enumerate() {
                by_row.insert(
                    *row,
                    (0..members.len())
                        .map(|m| arranged.columns[m][k].clone())
                        .collect(),
                );
            }
        }

        // Blocks are made unique on their own; two of them could still meet on
        // the same tuple when the subjects share a value (a name in both
        // lists). Rare, but silence here would be a broken promise.
        let seen: BTreeSet<Vec<String>> = rows
            .iter()
            .map(|row| by_row.get(row).cloned().unwrap_or_default())
            .collect();
        if seen.len() < rows.len() {
            return invalid(&uniq_group_message(&label, rows.len(), seen.len()));
        }

        for (m, name) in members.iter().enumerate() {
            instants.remove(name);
            env.forget_instants(name);
            let before = env.lists.borrow().cuts(name).cloned();
            if let (Some(cuts), Some(column)) = (before, columns.get(name)) {
                let from = list_items::source_rows(
                    &rows,
                    |row| column[row].clone().unwrap_or_default(),
                    |row| by_row.get(&row).map_or_else(String::new, |v| v[m].clone()),
                );
                env.keep_cuts(name, Some(cuts.moved(count, &from)));
            }
            if let Some(column) = columns.get_mut(name) {
                for row in &rows {
                    if let Some(values) = by_row.get(row) {
                        column[*row] = Some(values[m].clone());
                    }
                }
            }
        }
    }
    Ok(())
}

/// The most distinct values this spec can produce, or `None` when unknowable.
fn static_capacity(spec: &SequenceSpec) -> Option<u128> {
    let Source::Gen(gen) = &spec.source else {
        return None; // a mix, a switch, a compound — not bounded here
    };
    // `repeat=` makes the cell a LIST of draws, whose distinct combinations are a
    // different and larger count than one draw's. Not bounded here.
    if gen.attrs.contains_key("repeat") {
        return None;
    }

    match gen.gen_type.as_str() {
        "text" => {
            let raw = gen.attrs.get("value")?;
            let items: BTreeSet<&str> = raw.split(',').map(str::trim).collect();
            Some(items.len() as u128)
        }
        "number" => {
            // A decimal range holds far more than its integer span, and
            // `distribution=` draws a real number: neither is the count of whole
            // numbers between the bounds.
            if gen.attrs.contains_key("decimals") || gen.attrs.contains_key("distribution") {
                return None;
            }
            let source = gen
                .attrs
                .get("value")
                .or_else(|| gen.attrs.get("range"))
                .map(|s| s.trim())
                .filter(|s| !s.is_empty())?;
            // A range this cannot read is the validator's to report, not this check's.
            let ranges = number::parse_ranges(source).ok()?;
            let mut total: u128 = 0;
            for range in ranges {
                total += (range.max - range.min + 1) as u128;
            }
            (total > 0).then_some(total)
        }
        _ => None,
    }
}

/// Can each `<uniq>` group cover `count` at all — asked before a single row is built.
///
/// The group already had this check, and its message is the right one. But it ran
/// over the FINISHED columns, so reaching it meant materialising them first: two
/// lists of ten values and `count="1000000000"` died in the allocator instead,
/// exactly where the warning is worth most, because the alternative is a long run
/// that was never going to succeed.
///
/// A member whose capacity is not knowable from its spec makes the group unbounded,
/// and then this says nothing and the post-build check does its work as before. A
/// refusal here is a PROOF, never a guess: no config that could have worked is
/// turned away.
pub fn check_env_uniq_capacity(config: &Config, count: usize) -> EngineResult<()> {
    for group in &config.env_uniq_groups {
        let members: Vec<&SequenceSpec> = group
            .iter()
            .filter_map(|name| config.sequences.iter().find(|s| &s.name == name))
            .filter(|s| is_scalar(s))
            .collect();
        if members.len() < 2 {
            continue;
        }
        // A parent filter means fewer rows carry the tuple than `count`, and the
        // exact number is not known until the parent is built.
        if members.iter().any(|s| s.parent.is_some()) {
            continue;
        }

        let mut ceiling: Option<u128> = Some(1);
        for spec in &members {
            match static_capacity(spec) {
                None => {
                    ceiling = None;
                    break;
                }
                Some(capacity) => {
                    let so_far = ceiling.unwrap_or(1).saturating_mul(capacity);
                    ceiling = Some(so_far);
                    if so_far >= count as u128 {
                        break;
                    }
                }
            }
        }

        if let Some(bound) = ceiling {
            if (count as u128) > bound {
                return invalid(&uniq_group_message(
                    &group.join(" × "),
                    count,
                    bound as usize,
                ));
            }
        }
    }
    Ok(())
}

fn uniq_group_message(label: &str, need: usize, available: usize) -> String {
    format!(
        "uniq: group \"{label}\" cannot produce {need} unique combinations — the values drawn \
         for these sequences allow at most {available} distinct rows. Add more values to a member \
         (more distinct names, wider ranges…) or lower the count."
    )
}

/// The subjects the group's `<switch>` members are keyed by, in order, without
/// repeats. Empty when no member is a switch, which is the ordinary case and
/// leaves the behaviour exactly as it was.
fn subjects_of(members: &[String], config: &Config) -> Vec<String> {
    let mut subjects: Vec<String> = Vec::new();
    for name in members {
        if let Some(spec) = config.sequence(name) {
            if let Source::Switch(switch) = &spec.source {
                if !subjects.contains(&switch.on) {
                    subjects.push(switch.on.clone());
                }
            }
        }
    }
    subjects
}

/// Spread one member's values across the blocks before anything is arranged
/// inside them.
///
/// A `text` list is laid out in exact shares over the WHOLE column, and then a
/// `<switch>` cuts the rows into blocks — so a block gets whichever values
/// happened to fall there, not a fair share of them. Measured on a group of
/// four over 29 rows: the male block came out `[7,3,4]` and `[6,5,3]` where an
/// even deal is `[5,5,4]` and `[5,5,4]`, and that is the difference between 13
/// achievable tuples and 14. The run was refused for want of data it had.
///
/// Each value is split over the blocks in proportion to their sizes, largest
/// remainder first, clamped to the room a block has left. The MULTISET is
/// untouched — the same values in the same numbers, only distributed — so every
/// declared percentage survives exactly.
fn deal_across_blocks(column: &[String], block_sizes: &[usize]) -> Vec<Vec<String>> {
    let mut order: Vec<&String> = Vec::new();
    let mut counts: BTreeMap<&String, usize> = BTreeMap::new();
    for value in column {
        if !counts.contains_key(value) {
            order.push(value);
        }
        *counts.entry(value).or_insert(0) += 1;
    }

    let total = column.len();
    if total == 0 {
        return block_sizes.iter().map(|_| Vec::new()).collect();
    }

    // Two phases, both global. FLOORS first: value v owes block b
    // floor(want·size/total), and the floors of one block can never exceed its
    // size, because the exact shares of one block sum to the size itself. Then
    // the LEFTOVER UNITS: every claim a value holds on a block — its fractional
    // remainder there — goes into one list, sorted by remainder, ties by value
    // order then block order, and the walk assigns a unit wherever the value
    // still has copies to place and the block still has room.
    //
    // Assigning per VALUE was tried twice and starved a block both times. With
    // equal blocks every remainder is a tie, and "ties to block 0" filled it
    // before the last value arrived — [1,4] where a fair split is [2,3]. A room
    // tie-break cured the ties and left the non-ties: an ODD count cuts blocks
    // 13/12, every value's remainder favours the 13 (.6 against .4), and the
    // fifth value landed [1,4] again — the whole difference between "count 25
    // collects" and "at most 24". The global walk cannot starve anyone: it
    // hands out exactly each block's deficit, and a filled block simply stops
    // winning claims.
    let value_count = order.len();
    let mut floors: Vec<Vec<usize>> = Vec::with_capacity(value_count);
    let mut leftover: Vec<usize> = Vec::with_capacity(value_count);
    let mut room: Vec<usize> = block_sizes.to_vec();
    for value in &order {
        let want = *counts.get(*value).unwrap_or(&0);
        let mut row: Vec<usize> = Vec::with_capacity(block_sizes.len());
        let mut placed = 0usize;
        for (b, size) in block_sizes.iter().enumerate() {
            let f = ((want * size) as f64 / total as f64).floor() as usize;
            row.push(f);
            placed += f;
            room[b] -= f;
        }
        floors.push(row);
        leftover.push(want - placed);
    }

    let mut claims: Vec<(f64, usize, usize)> = Vec::with_capacity(value_count * block_sizes.len());
    for (v, value) in order.iter().enumerate() {
        let want = *counts.get(*value).unwrap_or(&0);
        for (b, size) in block_sizes.iter().enumerate() {
            let rem = (want * size) as f64 / total as f64 - floors[v][b] as f64;
            claims.push((rem, v, b));
        }
    }
    claims.sort_by(|a, c| {
        c.0.partial_cmp(&a.0)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then(a.1.cmp(&c.1))
            .then(a.2.cmp(&c.2))
    });
    for (_rem, v, b) in claims {
        if leftover[v] > 0 && room[b] > 0 {
            floors[v][b] += 1;
            leftover[v] -= 1;
            room[b] -= 1;
        }
    }

    let mut out: Vec<Vec<String>> = block_sizes.iter().map(|_| Vec::new()).collect();
    for (b, target) in out.iter_mut().enumerate() {
        for (v, value) in order.iter().enumerate() {
            for _ in 0..floors[v][b] {
                target.push((*value).clone());
            }
        }
    }
    out
}

/// Split the rows into blocks that may be shuffled among themselves.
///
/// With no switch member there is one block holding every row — the old
/// behaviour, bit for bit. With one, rows are grouped by the value of its
/// subject, so male rows only ever trade with male rows: a switch's value
/// answers the subject of ITS row.
fn partition_rows(
    rows: &[usize],
    subjects: &[String],
    columns: &BTreeMap<String, Vec<Option<String>>>,
) -> Vec<Vec<usize>> {
    if subjects.is_empty() {
        return vec![rows.to_vec()];
    }
    // In the order the subjects FIRST APPEAR, which is what the reference does.
    //
    // A sorted map put the blocks in alphabetical order instead, and that was
    // invisible until the deal arrived: each block used to be arranged from its
    // own values, so their order never showed. The deal splits a value over the
    // blocks with ties broken by block order, so `F` before `M` hands the odd
    // one to the other block and the run comes out different from the other
    // four — caught by a shared case, `M-bob-3` where the reference says
    // `M-bob-1`.
    let mut at: BTreeMap<Vec<String>, usize> = BTreeMap::new();
    let mut blocks: Vec<Vec<usize>> = Vec::new();
    for row in rows {
        let key: Vec<String> = subjects
            .iter()
            .map(|s| {
                columns
                    .get(s)
                    .and_then(|c| c.get(*row).cloned().flatten())
                    .unwrap_or_default()
            })
            .collect();
        match at.get(&key) {
            Some(i) => blocks[*i].push(*row),
            None => {
                at.insert(key, blocks.len());
                blocks.push(vec![*row]);
            }
        }
    }
    blocks
}

fn scalar_members(
    group: &[String],
    config: &Config,
    columns: &BTreeMap<String, Vec<Option<String>>>,
) -> Vec<String> {
    group
        .iter()
        .filter(|name| config.sequence(name).is_some_and(is_scalar) && columns.contains_key(*name))
        .cloned()
        .collect()
}

/// The passes that run over a FINISHED column, in this order: outliers, then
/// blanks, then formatting.
///
/// The order is the contract. Spiking after blanking would multiply an empty
/// string, and formatting before either would format a value that is about to be
/// replaced.
pub(super) fn finish(
    values: Vec<String>,
    attrs: &BTreeMap<String, String>,
    prng: &mut Sfc32,
    anomaly_flags: Option<&mut [bool]>,
    cols: ColumnsView<'_>,
) -> EngineResult<Vec<String>> {
    finish_into(values, attrs, prng, anomaly_flags, None, cols)
}

/// `finish`, also clearing the instant behind any cell `missing=` blanked.
///
/// A blanked cell no longer shows the date it was built from, so a column
/// measuring from this one must find nothing there rather than produce a date on
/// a row whose source says nothing. `mask=`/`case=` change only the SPELLING,
/// which is exactly what the instant outlives.
pub(super) fn finish_into(
    mut values: Vec<String>,
    attrs: &BTreeMap<String, String>,
    prng: &mut Sfc32,
    mut anomaly_flags: Option<&mut [bool]>,
    instants: Option<&mut Vec<Option<i64>>>,
    cols: ColumnsView<'_>,
) -> EngineResult<Vec<String>> {
    if let Some(anomaly) = imperfections::parse_anomaly(attrs)? {
        imperfections::apply_anomaly(&mut values, anomaly, prng, anomaly_flags.as_deref_mut());
    }
    if let Some(missing) = imperfections::parse_missing(attrs)? {
        let before = values.clone();
        let when = missing.when.as_deref();
        let row_of = |position: usize| cols.map_or(position, |view| view.row_at(position));
        let mut eligible =
            |position: usize, value: &str| missing_eligible(when, cols, &row_of, position, value);
        imperfections::apply_missing(&mut values, &missing, prng, Some(&mut eligible))?;
        if let Some(sink) = instants {
            for i in 0..values.len().min(sink.len()) {
                if values[i] != before[i] {
                    sink[i] = None;
                }
            }
        }
        // And the ground-truth flag goes with it, for the same reason. `anomaly_flag` is
        // sold as the label an outlier detector is scored against, and the anomalies page
        // promises the flag and the spike "can never disagree" — but a blanked cell HAS no
        // spike to agree with.
        if let Some(flags) = anomaly_flags.as_deref_mut() {
            for i in 0..values.len().min(flags.len()) {
                if values[i] != before[i] {
                    flags[i] = false;
                }
            }
        }
    }
    format_values(values, attrs)
}

/// `case=` and `mask=`, which reach the same code the `|upper` and `|mask:` filters do so the
/// three ways of asking cannot drift apart.
fn format_values(
    mut values: Vec<String>,
    attrs: &BTreeMap<String, String>,
) -> EngineResult<Vec<String>> {
    if let Some(case) = attrs.get("case").map(String::as_str) {
        if !transforms::is_case_transform(case) {
            return invalid(&format!(
                "case: unknown transform \"{case}\" — expected upper, lower, capitalize or title"
            ));
        }
        for value in values.iter_mut() {
            *value = transforms::apply_case(case, value);
        }
    }
    if let Some(pattern) = attrs.get("mask").map(String::as_str) {
        for value in values.iter_mut() {
            *value = mask::apply(pattern, value)?;
        }
    }
    Ok(values)
}

/// One column's worth of values, drawn from the shared stream.
/// `finish`, with the anomaly and missing draws taken from a stream rather than in order.
///
/// A cell `missing=` blanks loses its instant here too, as it does in [`finish_into`].
#[allow(clippy::too_many_arguments)]
fn finish_with(
    mut values: Vec<String>,
    attrs: &BTreeMap<String, String>,
    prng: &mut Sfc32,
    mut anomaly_flags: Option<&mut [bool]>,
    mut instants: Option<&mut Vec<Option<i64>>>,
    stream: Option<&per_row::Stream>,
    cols: ColumnsView<'_>,
) -> EngineResult<Vec<String>> {
    if let Some(anomaly) = imperfections::parse_anomaly(attrs)? {
        match stream {
            Some(s) => {
                for i in 0..values.len() {
                    let selected = anomaly.probability > 0.0
                        && per_row::purpose_draw(s, "#anom", s.row_at(i)) < anomaly.probability;
                    let outlier = if selected {
                        imperfections::spike_of(&values[i], anomaly.factor)
                    } else {
                        None
                    };
                    // What happened, as `apply_anomaly` records it: a selected word, or a
                    // value the spike prints the same, is left as it was and is no outlier.
                    if let Some(flags) = anomaly_flags.as_deref_mut() {
                        flags[i] = outlier.is_some();
                    }
                    if let Some(outlier) = outlier {
                        values[i] = outlier;
                    }
                }
            }
            None => imperfections::apply_anomaly(&mut values, anomaly, prng, anomaly_flags.take()),
        }
    }
    if let Some(missing) = imperfections::parse_missing(attrs)? {
        let when = missing.when.as_deref();
        match stream {
            Some(s) if missing.probability > 0.0 => {
                let row_of = |position: usize| s.row_at(position);
                for (i, value) in values.iter_mut().enumerate() {
                    // The draw is taken only for an eligible row — see `apply_missing`.
                    if !missing_eligible(when, cols, &row_of, i, value)? {
                        continue;
                    }
                    if per_row::purpose_draw(s, "#miss", s.row_at(i)) < missing.probability {
                        *value = missing.token.clone();
                        if let Some(slot) = instants.as_deref_mut().and_then(|sink| sink.get_mut(i))
                        {
                            *slot = None;
                        }
                        // A blanked cell has no spike left to label. `anomaly_flag` is the
                        // ground truth an outlier detector is scored against, and the
                        // anomalies page promises the flag and the spike "can never
                        // disagree".
                        if let Some(flags) = anomaly_flags.as_deref_mut() {
                            if i < flags.len() {
                                flags[i] = false;
                            }
                        }
                    }
                }
            }
            Some(_) => {}
            None => {
                let before = values.clone();
                let row_of = |position: usize| cols.map_or(position, |view| view.row_at(position));
                let mut eligible = |position: usize, value: &str| {
                    missing_eligible(when, cols, &row_of, position, value)
                };
                imperfections::apply_missing(&mut values, &missing, prng, Some(&mut eligible))?;
                if let Some(flags) = anomaly_flags.as_deref_mut() {
                    for i in 0..values.len().min(flags.len()) {
                        if values[i] != before[i] {
                            flags[i] = false;
                        }
                    }
                }
                if let Some(sink) = instants {
                    for i in 0..values.len().min(sink.len()) {
                        if values[i] != before[i] {
                            sink[i] = None;
                        }
                    }
                }
            }
        }
    }
    format_values(values, attrs)
}

/// A `<gen type="template">` pointing at a pack that carries its own weights, as its values and
/// the pack's own integer weights.
///
/// A synthetic address (`person.b_day` and its kind) is resolved inside the generator and has
/// no pack file behind it, so asking the registry would fail rather than answer.
fn weighted_template_pack(gen: &Gen, env: &Env) -> EngineResult<Option<Listed>> {
    if gen.gen_type != "template" {
        return Ok(None);
    }
    let path = gen.attr_or("value", "");
    let locale = gen
        .attr("local")
        .or(env.config.locale.as_deref())
        .unwrap_or("en");
    if path.is_empty() || !env.packs.exists(path, locale) {
        return Ok(None);
    }
    let entry = env.packs.load(path, locale)?;
    Ok(match (entry.weighted(), entry.weights.clone()) {
        (true, Some(weights)) => Some((entry.values.clone(), weights)),
        _ => None,
    })
}

/// Whether a pack GENERATOR apportions a share over the whole column. Its values are computed
/// rather than listed, so there is no list to lay out.
fn pack_needs_whole_column(gen: &Gen, env: &Env) -> bool {
    if gen.gen_type != "template" {
        return false;
    }
    let path = gen.attr_or("value", "");
    let locale = gen
        .attr("local")
        .or(env.config.locale.as_deref())
        .unwrap_or("en");
    // The same question the router asks, answered from the same place: this
    // engine and the router disagreeing about one pack would put the column on
    // the per-row path in an engine chosen precisely because it must not be.
    !path.is_empty() && env.packs.needs_whole_column(path, locale)
}

/// A weighted file column read as a value list and its deck weights.
fn weighted_file_values(gen: &Gen, env: &Env) -> EngineResult<Option<Listed>> {
    let roots = env.packs.data_roots();
    Ok(file::load_weighted(&gen.attrs, env.base_dir, roots)?
        .map(|w| (w.values, Arc::from(w.weights))))
}

/// One generator's finished values for a whole column, keyed the way the streaming engine
/// keys them.
///
/// Three shapes, and which one applies is the streaming engine's own split:
///
///   * a LISTED column — a `text` list, a weighted file column, a weighted pack — is laid out
///     exactly over the rows and permuted, never picked per row;
///   * an independent generator is built ROW BY ROW off `(seed, stream_id, row)`, with the
///     modifiers applied inside that loop so `anomaly=` spends the row's own draw;
///   * everything else keeps the older shape: generate the column, then finish it.
///
/// Without a `stream` — an inline generator, a nested pack body — all three collapse to the
/// last, which is what those callers want.
#[allow(clippy::too_many_arguments)]
pub(super) fn column_values(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
    anomaly_flags: Option<&mut [bool]>,
    cols: ColumnsView<'_>,
) -> EngineResult<Vec<String>> {
    column_values_into(gen, count, prng, env, stream, anomaly_flags, None, cols)
}

/// Every name any expression in this config can read — parameters today, `formula`
/// tomorrow.
///
/// Computed by scanning the config rather than declared, so adding an expression
/// somewhere new cannot leave its sibling uncached. A whole-config scan per column would
/// be wasteful, so this answers one name at a time and the callers ask only about
/// columns they have just finished.
fn expression_reads(config: &Config, name: &str) -> bool {
    fn mentions(source: &str, name: &str) -> bool {
        source
            .split(|c: char| !c.is_alphanumeric() && c != '_' && c != '.')
            .any(|word| word == name || word.split('.').next() == Some(name))
    }
    fn gen_reads(gen: &Gen, name: &str) -> bool {
        // An http column sends its `in=` column up, a batch at a time, from wherever
        // the generator sits.
        if gen.gen_type == "http" && gen.attrs.get("in").map(|s| s.trim()) == Some(name) {
            return true;
        }
        if let Some(expr) = gen.attrs.get("expr") {
            if mentions(expr, name) {
                return true;
            }
        }
        // A date offset reads its source the same way — inside a `<case>` or an `if=` branch
        // through this registry too.
        if date_offset::is_offset(&gen.gen_type, &gen.attrs)
            && date_offset::source_of(&gen.attrs) == name
        {
            return true;
        }
        // And `plus="Dur m"` reads its distance column the same way.
        if date_offset::is_offset(&gen.gen_type, &gen.attrs)
            && crate::date::calendar::parse_column_offset(gen.attrs.get("plus").map(String::as_str))
                .is_some_and(|by| by.column == name)
        {
            return true;
        }
        // `missing_when=` reads its siblings through the same registry. Without this the
        // column it names is never kept, `Siblings::has` says no, and the name reads as a
        // bare WORD — a run that finishes and quietly blanks the wrong rows.
        if let Some(when) = gen.attrs.get("missing_when") {
            if mentions(when, name) {
                return true;
            }
        }
        crate::stats::dist_params::PARAMS.iter().any(|param| {
            gen.attrs
                .get(*param)
                .is_some_and(|raw| raw.parse::<f64>().is_err() && mentions(raw, name))
        })
    }
    fn case_reads(case: &Case, name: &str) -> bool {
        case.parts.iter().any(|part| match part {
            CasePart::Gen(g) => gen_reads(g, name),
            CasePart::Mix(mix) => mix.cases.iter().any(|c| case_reads(c, name)),
            CasePart::Switch(switch) => switch_reads(switch, name),
            CasePart::Text(_) => false,
        })
    }
    fn switch_reads(switch: &Switch, name: &str) -> bool {
        switch
            .entries
            .iter()
            .any(|entry| case_reads(&entry.value, name))
            || switch
                .fallback
                .as_ref()
                .is_some_and(|c| case_reads(c, name))
    }
    fn spec_reads(spec: &SequenceSpec, name: &str) -> bool {
        match &spec.source {
            Source::Gen(gen) => gen_reads(gen, name),
            Source::Fields(fields) => fields.iter().any(|field| gen_reads(&field.gen, name)),
            Source::Items(items) => items.iter().any(|item| match item {
                Item::Gen(gen) => gen_reads(gen, name),
                Item::Field(field) => gen_reads(&field.gen, name),
                Item::Text(_) | Item::Constant { .. } => false,
            }),
            Source::Branches(branches, _) => branches.iter().any(|b| gen_reads(&b.gen, name)),
            Source::Mix(mix) => mix.cases.iter().any(|c| case_reads(c, name)),
            Source::Switch(switch) => switch_reads(switch, name),
            Source::Compute(_) => false,
            // A member reads the row's columns through the values laid over its build, but
            // what it names is still a name some expression reads.
            Source::RowPool(row_pool) => row_pool
                .pool
                .sequences
                .iter()
                .any(|member| spec_reads(member, name)),
        }
    }
    config.sequences.iter().any(|spec| spec_reads(spec, name))
}

/// A repeating generator's cells — a LIST per row — wherever the generator is written.
///
/// A `<gen>` inside a `<switch>` or `<mix>` branch repeats exactly as one at the top of a
/// sequence. Only the sequence level used to reach the repeat code, so a branch's
/// `repeat="1..3"` came out as one value a row on this engine — and on this engine alone, since
/// the streaming one and the reference build the branch with the same code as any other column.
///
/// `siblings` is where an element reads the row's other columns from: this engine's own run, or
/// the streaming engine's registry when that engine builds one cell through here.
#[allow(clippy::too_many_arguments)]
pub(super) fn repeat_values(
    gen: &Gen,
    repeat_spec: &repeat::Spec,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
    flag_text_out: Option<&mut Vec<String>>,
    siblings: &dyn Siblings,
) -> EngineResult<Vec<String>> {
    // order="sequential" with a fixed repeat: the row's values are decided by its number in the
    // column, so none of the layout below applies — there is nothing to lay out, and nothing to
    // draw beyond what the modifiers ask for.
    if repeat_spec.min == repeat_spec.max
        && matches!(gen.gen_type.as_str(), "text" | "file")
        && gen.attr("order") == Some("sequential")
    {
        return walked_repeat_values(gen, repeat_spec, count, prng, env, stream, flag_text_out);
    }
    // A listed column deals every element of every row from one deck and reads the slots the
    // length deck gave the row; anything drawn takes one sub-stream per element. Which of the
    // two is the streaming engine's own split. A build with no column of its own takes the same
    // road under a key drawn from its PRNG.
    let draws = per_row::layout_draws(stream, count, prng);
    match listed_values(gen, env)? {
        Some((values, weights)) => {
            let mut modify = element_modifier(gen, repeat_spec, &draws)?;
            // The label of each element, parallel to the values, as a drawn repeat labels its
            // own. This path used to fill no label at all, so the flag column came out empty.
            let flag = match flag_text_out {
                Some(out) => element_flag(gen, repeat_spec, &draws)?.map(|at| (at, out)),
                None => None,
            };
            super::repeat_keyed::build_layout(
                repeat_spec,
                &values,
                &weights,
                count,
                stream,
                &draws,
                &mut modify,
                flag,
            )
        }
        None => {
            let element = Gen::new(gen.gen_type.clone(), repeat::without(&gen.attrs));
            super::repeat_keyed::build_draws(
                repeat_spec,
                count,
                stream,
                &draws,
                &gen.gen_type,
                |row, element_id, element_prng, flag| {
                    // One element of ONE row, told which row and which element stream it is,
                    // as the streaming engine's one-row build is: a pack body seeds itself from
                    // them, and a distribution reads its parameter off the row. Without them
                    // every element seeded a pack body alike — one e-mail address repeated down
                    // the column — and a parameter naming a sibling had no row to read.
                    let here = [row];
                    let scope = SiblingScope {
                        rows: &here,
                        siblings,
                    };
                    let one = per_row::Stream::for_row(&draws.seed, element_id, row);
                    let drawn = generate_in_column(
                        &element,
                        1,
                        element_prng,
                        env,
                        None,
                        Some(&scope),
                        Some(&one),
                    )?;
                    let done = finish(drawn, &element.attrs, element_prng, Some(flag), None)?;
                    Ok(done.into_iter().next().unwrap_or_default())
                },
                flag_text_out,
            )
        }
    }
}

/// A fixed `repeat="N"` riding `order="sequential"`: each row walks N values on from where the
/// row before it left off.
///
/// Each element takes `missing=`, `anomaly=` and the formatting layer on its own and is labelled
/// on its own, off the same `#miss`/`#anom` draws the streaming engine reads. The walk used to
/// come back joined and untouched: every modifier was ignored here, while the streaming engine
/// blanked or re-cased the whole cell and never spiked it.
fn walked_repeat_values(
    gen: &Gen,
    spec: &repeat::Spec,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
    flag_text_out: Option<&mut Vec<String>>,
) -> EngineResult<Vec<String>> {
    let list = if gen.gen_type == "file" {
        file::load(&gen.attrs, env.base_dir, env.packs.data_roots())?
    } else {
        split_text(gen.attr_or("value", ""))
    };
    let cycle = gen.attr("cycle") != Some("false");
    let n = spec.max.max(0) as usize;
    let raws_at = |i: usize| sequential_row(&list, i, n, cycle);

    // Nothing to apply: no draw is taken, so a walk without modifiers is exactly what it was.
    let probe = per_row::Draws {
        seed: String::new(),
        id: String::new(),
    };
    let wants_flag = flag_text_out.is_some() && element_flag(gen, spec, &probe)?.is_some();
    if !element_modifies(gen)? && !wants_flag {
        return (0..count)
            .map(|i| repeat::join(&raws_at(i)?, spec))
            .collect();
    }

    let draws = per_row::layout_draws(stream, count, prng);
    let mut modify = element_modifier(gen, spec, &draws)?;
    let mut flag = match flag_text_out {
        Some(out) => element_flag(gen, spec, &draws)?.map(|at| (at, out)),
        None => None,
    };
    let mut built = Vec::with_capacity(count);
    for i in 0..count {
        let row = stream.map_or(i, |s| s.row_at(i));
        let raws = raws_at(i)?;
        // Labelled off the RAW values, before a modifier touched them, as a listed repeat is.
        if let Some((label, labels)) = flag.as_mut() {
            let marks: Vec<String> = raws
                .iter()
                .enumerate()
                .map(|(k, raw)| label(row, raw, k).to_string())
                .collect();
            labels.push(marks.join(&spec.separator));
        }
        let parts: Vec<String> = raws
            .into_iter()
            .enumerate()
            .map(|(k, raw)| modify(row, raw, k))
            .collect();
        built.push(repeat::join(&parts, spec)?);
    }
    Ok(built)
}

/// `column_values`, also keeping the instants behind a date column some offset reads.
#[allow(clippy::too_many_arguments)]
pub(super) fn column_values_into(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
    anomaly_flags: Option<&mut [bool]>,
    mut instants: Option<&mut Vec<Option<i64>>>,
    cols: ColumnsView<'_>,
) -> EngineResult<Vec<String>> {
    // A formula or a date offset in a branch reads the row's own columns; it has nothing to
    // lay out and nothing of the per-row draw below to share.
    if branch_derived::is_row_local(gen) {
        return branch_derived::values(gen, count, prng, env, stream, instants);
    }
    if let Some(repeat_spec) = repeat::parse(&gen.attrs)? {
        return repeat_values(gen, &repeat_spec, count, prng, env, stream, None, env);
    }
    let Some(stream) = stream else {
        let drawn = generate_into(gen, count, prng, env, instants.as_deref_mut(), None)?;
        return finish_into(drawn, &gen.attrs, prng, anomaly_flags, instants, cols);
    };

    if let Some((values, weights)) = listed_values(gen, env)? {
        let laid = per_row::exact_text_layout(&values, &weights, count, Some(stream), prng)?;
        return finish_keyed(laid, gen, prng, anomaly_flags, None, Some(stream), cols);
    }

    // `sample="exact"` on a quantile read is a PLAN, like the layout above: every row
    // takes its own point on the sorted sample, and which point follows from a scatter
    // over the whole column. Built a row at a time it would see a count of one and hand
    // every row the median.
    if gen.gen_type == "file"
        && quantile::is_quantile(&gen.attrs)
        && quantile::is_exact_sample(&gen.attrs)
    {
        let values = file::load(&gen.attrs, env.base_dir, env.packs.data_roots())?;
        let src = gen.attrs.get("src").map(|s| s.trim()).unwrap_or_default();
        let source = quantile::source(&values, src)?;
        let decimals = quantile::decimals_for(&gen.attrs, &source);
        let strata = quantile::exact_strata(&stream.seed, &stream.id)?;
        let swept: Vec<String> = (0..count)
            .map(|i| {
                // The row's number in the column, not the absolute row: the strata are dealt to
                // the rows this column actually has.
                quantile::exact_at(
                    &source,
                    decimals,
                    &strata,
                    &stream.seed,
                    &stream.id,
                    i as u64,
                )
            })
            .collect();
        return finish_keyed(swept, gen, prng, anomaly_flags, None, Some(stream), cols);
    }

    // Two types the streaming engine builds INLINE: the value follows the position, and only
    // the one draw that perturbs it is keyed by the row.
    match gen.gen_type.as_str() {
        "timeseries" => {
            let built = timeseries_keyed(&gen.attrs, count, stream)?;
            return finish_keyed(built, gen, prng, anomaly_flags, None, Some(stream), cols);
        }
        "pattern" => {
            let built = pattern_keyed(&gen.attrs, count, env, stream)?;
            return finish_keyed(built, gen, prng, anomaly_flags, None, Some(stream), cols);
        }
        _ => {}
    }

    // A weighted choice inside an advanced_regex — `(?%{RU:70|US:20|DE:10})` — is a quota over
    // the column like any other share. Decided one row at a time it awards every row to the
    // largest share: 100% RU, not 70/20/10.
    let weighted = weighted_template_pack(gen, env)?.is_some()
        || plain_listed_values(gen, env)?.is_some()
        || (gen.gen_type == "advanced_regex"
            && advanced_regex::has_weighted_choice(gen.attr_or("value", "")));
    let whole_column = pack_needs_whole_column(gen, env);
    if per_row::per_row_buildable(gen, count, weighted, whole_column, stream.one_row) {
        let mut out = Vec::with_capacity(count);
        let mut flags = anomaly_flags;
        for i in 0..count {
            let mut row_prng = per_row::row_generator(stream, stream.row_at(i));
            // One row's instant lands in its own scratch: the inner call knows nothing of `i`,
            // and a later `missing=` pass has to line up with the values it just blanked.
            let mut scratch: Option<Vec<Option<i64>>> = instants.as_ref().map(|_| Vec::new());
            let here = [stream.row_at(i)];
            let scope = SiblingScope {
                rows: &here,
                siblings: env,
            };
            let one = stream.at_row(&stream.id, here[0]);
            let drawn = generate_in_column(
                gen,
                1,
                &mut row_prng,
                env,
                scratch.as_mut(),
                Some(&scope),
                Some(&one),
            )?;
            let mut one = [false];
            let done = finish_into(
                drawn,
                &gen.attrs,
                &mut row_prng,
                Some(&mut one),
                scratch.as_mut(),
                // One value, on ONE row of the run — so the view carries that row rather
                // than letting position 0 read row 0 of every sibling.
                cols.map(|view| Neighbours {
                    siblings: view.siblings,
                    rows: &here,
                }),
            )?;
            out.push(done.into_iter().next().unwrap_or_default());
            if let Some(store) = flags.as_deref_mut() {
                store[i] = one[0];
            }
            if let (Some(sink), Some(row)) = (instants.as_deref_mut(), scratch) {
                sink.push(row.into_iter().next().flatten());
            }
        }
        return Ok(out);
    }

    let here: Vec<usize> = (0..count).map(|i| stream.row_at(i)).collect();
    let scope = SiblingScope {
        rows: &here,
        siblings: env,
    };
    // The instants go along too. A WALKED date is built here — `order="sequential"` is a
    // whole-column plan, never a per-row draw — and with no sink this far down, a column
    // measuring from it fell back to reading its TEXT: a walk printed as `YYYY-MM-DD` put
    // every offset at midnight, and nothing said so.
    let drawn = generate_in_column(
        gen,
        count,
        prng,
        env,
        instants.as_deref_mut(),
        Some(&scope),
        // The row goes with the build only when the build IS one row of the run — which the
        // count alone does not say. A pack that needs the WHOLE column, in a run of count="1",
        // comes through here as a column-wide build that happens to hold one row; salted there,
        // this engine answered differently from engines 2 and 3 on 73 of the 121 bundled
        // whole-column packs. `one_row` is carried on the stream and INHERITED, because a pack
        // body built for one row runs its own sequences through this same path, and those are
        // still one row of the run: flattened away, every e-mail in a column got one domain.
        Some(stream),
    )?;
    finish_keyed(
        drawn,
        gen,
        prng,
        anomaly_flags,
        instants,
        Some(stream),
        cols,
    )
}

/// `<gen type="number" length="2,10-12" percent="85,15">`: the length GROUP is dealt from a
/// deck, the digits are the row's own draw.
///
/// The deck is keyed by `{stream_id}#lenpct` and read at the row's number in the column, as the
/// streaming engine reads it; the digits come from the row's seekable stream through the
/// same one-row build the streaming engine runs on the gen pinned to that group. Without a column
/// of its own (an inline build), the key comes from the PRNG and the digits follow it in order.
///
/// The digits come back bare. `anomaly=`, `missing=`, `mask=` and `case=` belong to whoever asked
/// for the column, which applies them once over it ([`number::pin_length`] drops them from the
/// pinned gen). Applied here as well, the streaming engines spiked and blanked twice, off two
/// different streams: a mask printed its separator twice and `missing=` blanked half the rows.
fn number_length_values(
    gen: &Gen,
    lengths: &[number::LengthChoice],
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
    scope: Option<&SiblingScope>,
) -> EngineResult<Vec<String>> {
    let draws = per_row::layout_draws(stream, count, prng);
    let weights = deck::percent_weights(gen.attr("percent"), lengths.len())?;
    let dealt = per_row::layout_deck(
        stream,
        count,
        &weights,
        &per_row::Draws {
            seed: draws.seed.clone(),
            id: format!("{}#lenpct", draws.id),
        },
    )?;
    let keyed = stream.is_some_and(|s| s.id == draws.id);
    // Where the row's siblings are read from: the caller's registry when it handed one — the
    // streaming engine's, for a cell it builds through here — and this run's otherwise.
    let siblings: &dyn Siblings = scope.map_or(env as &dyn Siblings, |s| s.siblings);
    let mut out = Vec::with_capacity(count);
    for i in 0..count {
        let group = lengths[dealt.category_at(i as u64)];
        let pinned = Gen::new(gen.gen_type.clone(), number::pin_length(&gen.attrs, group));
        let row = stream.map_or_else(|| scope.map_or(i, |s| s.row_at(i)), |s| s.row_at(i));
        let here = [row];
        let one_scope = SiblingScope {
            rows: &here,
            siblings,
        };
        let mut row_prng = keyed.then(|| seekable::generator(&draws.seed, &draws.id, row as i32));
        let draw: &mut Sfc32 = match row_prng.as_mut() {
            Some(own) => own,
            None => &mut *prng,
        };
        let one = per_row::Stream::for_row(&draws.seed, &draws.id, row);
        let drawn = generate_in_column(
            &pinned,
            1,
            draw,
            env,
            None,
            Some(&one_scope),
            keyed.then_some(&one),
        )?;
        out.push(drawn.into_iter().next().unwrap_or_default());
    }
    Ok(out)
}

/// Whether [`element_modifier`] would change anything: an `anomaly=` or `missing=` that can
/// fire, a `mask=`, or a `case=` that is a case transform.
fn element_modifies(gen: &Gen) -> EngineResult<bool> {
    Ok(
        imperfections::parse_anomaly(&gen.attrs)?.is_some_and(|a| a.probability > 0.0)
            || imperfections::parse_missing(&gen.attrs)?.is_some_and(|m| m.probability > 0.0)
            || gen.attr("mask").is_some()
            || gen.attr("case").is_some_and(transforms::is_case_transform),
    )
}

/// `anomaly=`, `missing=` and the formatting layer for ONE element of a repeating LISTED
/// column.
///
/// The two probability draws come off the row's `#anom` and `#miss` streams with a budget of
/// the row's maximum length, so element k always gets the same uniform however long its row
/// turned out to be.
fn element_modifier<'a>(
    gen: &'a Gen,
    spec: &repeat::Spec,
    draws: &'a per_row::Draws,
) -> EngineResult<impl FnMut(usize, String, usize) -> String + 'a> {
    let anomaly = imperfections::parse_anomaly(&gen.attrs)?.filter(|a| a.probability > 0.0);
    let missing = imperfections::parse_missing(&gen.attrs)?.filter(|m| m.probability > 0.0);
    let mask_attr = gen.attr("mask").map(str::to_string);
    let case_name = gen
        .attr("case")
        .filter(|c| transforms::is_case_transform(c))
        .map(str::to_string);

    let budget = spec.max.max(1) as usize;
    let mut anom_at = anomaly
        .as_ref()
        .map(|_| super::repeat_keyed::element_uniforms(draws, "#anom", budget));
    let mut miss_at = missing
        .as_ref()
        .map(|_| super::repeat_keyed::element_uniforms(draws, "#miss", budget));

    Ok(move |row: usize, value: String, k: usize| -> String {
        let mut out = value;
        if let (Some(a), Some(draw)) = (anomaly.as_ref(), anom_at.as_mut()) {
            if draw(row, k) < a.probability {
                if let Some(outlier) = imperfections::spike_of(&out, a.factor) {
                    out = outlier;
                }
            }
        }
        if let (Some(m), Some(draw)) = (missing.as_ref(), miss_at.as_mut()) {
            if draw(row, k) < m.probability {
                out = m.token.clone();
            }
        }
        if let Some(pattern) = mask_attr.as_deref() {
            out = mask::apply(pattern, &out).unwrap_or(out);
        }
        if let Some(case) = case_name.as_deref() {
            out = transforms::apply_case(case, &out);
        }
        out
    })
}

/// The `anomaly_flag` label of ONE element of a repeating LISTED column, or `None` when the gen
/// asks for no flag.
///
/// Element k is `true` when that element was really spiked — selected on `#anom` and its printed
/// value changed ([`imperfections::spike_of`]) — and not then blanked on `#miss`: the very draws
/// [`element_modifier`] makes, so the label and the value never disagree. The streaming engines
/// label the same element off the same draws.
fn element_flag<'a>(
    gen: &Gen,
    spec: &repeat::Spec,
    draws: &'a per_row::Draws,
) -> EngineResult<Option<impl FnMut(usize, &str, usize) -> bool + 'a>> {
    let named = gen
        .attr("anomaly_flag")
        .is_some_and(|name| !name.trim().is_empty());
    let Some(anomaly) = imperfections::parse_anomaly(&gen.attrs)?.filter(|_| named) else {
        return Ok(None);
    };
    let missing = imperfections::parse_missing(&gen.attrs)?.filter(|m| m.probability > 0.0);
    let budget = spec.max.max(1) as usize;
    let mut anom_at = super::repeat_keyed::element_uniforms(draws, "#anom", budget);
    let mut miss_at = missing
        .as_ref()
        .map(|_| super::repeat_keyed::element_uniforms(draws, "#miss", budget));
    Ok(Some(move |row: usize, raw: &str, k: usize| -> bool {
        let spiked = anomaly.probability > 0.0
            && anom_at(row, k) < anomaly.probability
            && imperfections::spike_of(raw, anomaly.factor).is_some();
        let blanked = match (missing.as_ref(), miss_at.as_mut()) {
            (Some(m), Some(draw)) => draw(row, k) < m.probability,
            _ => false,
        };
        spiked && !blanked
    }))
}

/// `<gen type="timeseries" noise=…>` keyed by the row.
///
/// The value follows the POSITION — a series read at a point of the run — while the noise
/// follows the ROW, on the dedicated `:ts` stream the streaming engine uses. Same two names,
/// same two uniforms, same series.
fn timeseries_keyed(
    attrs: &BTreeMap<String, String>,
    count: usize,
    stream: &per_row::Stream,
) -> EngineResult<Vec<String>> {
    let spec = timeseries::parse(attrs)?;
    let noisy = spec.has_noise();
    let purpose = format!("{}:ts", stream.id);
    // The value follows the POSITION; the noise follows the ROW, on the dedicated
    // `:ts` stream the streaming engine uses. `noise_correlation` reads the rows
    // before it through the ring — one draw a row while the walk goes forward.
    let mut ring = timeseries::Ring::new();
    let mut result = Vec::with_capacity(count);
    for i in 0..count {
        let z = if noisy {
            let row = stream.row_at(i);
            let mut draw = |r: usize| {
                let u = seekable::uniforms(&stream.seed, &purpose, r as i32, 2);
                timeseries::standard_normal(u[0], u[1])
            };
            timeseries::correlated_noise(&spec, row, |k| ring.read(row, k, &mut draw))
        } else {
            0.0
        };
        // Read at the ROW: inside a `parent=` child or a `<mix>` case, row 7 is
        // still row 7 of the run, not the 7th slot the subset was dealt.
        result.push(crate::numbers::to_fixed(
            timeseries::value_at(&spec, stream.row_at(i) as i64, z),
            spec.decimals,
        ));
    }
    Ok(result)
}

/// How many rows a drawn curve is stretched over: a build of some rows of the run — a subset, one
/// redrawn cell — reads the run's curve at those rows.
fn curve_span(count: usize, env: &Env, stream: Option<&per_row::Stream>) -> usize {
    match stream {
        Some(stream) if stream.rows.is_some() => env.config.count.max(0) as usize,
        _ => count,
    }
}

/// `<gen type="pattern">` keyed by the row.
///
/// As with timeseries: the curve is read at the POSITION, and the one draw that places the
/// value inside its band is keyed by the ROW on the streaming engine's `:pat` stream.
fn pattern_keyed(
    attrs: &BTreeMap<String, String>,
    count: usize,
    env: &Env,
    stream: &per_row::Stream,
) -> EngineResult<Vec<String>> {
    let gen = crate::pattern::PatternGen::of(attrs, env.base_dir, env.packs.data_roots())?;
    let draws = gen.draws();
    let span = curve_span(count, env, Some(stream));
    let denom = if span > 1 { (span - 1) as f64 } else { 1.0 };
    let mut result = Vec::with_capacity(count);
    for i in 0..count {
        let u = if draws {
            seekable::uniforms(
                &stream.seed,
                &format!("{}:pat", stream.id),
                stream.row_at(i) as i32,
                1,
            )[0]
        } else {
            0.0
        };
        result.push(gen.value_at(stream.row_at(i) as f64 / denom, u));
    }
    Ok(result)
}

/// `finish`, with the two modifier draws taken from the column's own `#anom` and `#miss`
/// streams, keyed by the row, whenever the column was built WHOLE (see
/// [`per_row::keys_modifier_draws`]) — the draws the streaming engines make for the same cell.
fn finish_keyed(
    values: Vec<String>,
    gen: &Gen,
    prng: &mut Sfc32,
    anomaly_flags: Option<&mut [bool]>,
    instants: Option<&mut Vec<Option<i64>>>,
    stream: Option<&per_row::Stream>,
    cols: ColumnsView<'_>,
) -> EngineResult<Vec<String>> {
    match stream.filter(|s| per_row::keys_modifier_draws(&gen.gen_type, s)) {
        Some(s) => finish_with(
            values,
            &gen.attrs,
            prng,
            anomaly_flags,
            instants,
            Some(s),
            cols,
        ),
        None => finish_into(values, &gen.attrs, prng, anomaly_flags, instants, cols),
    }
}

/// The value list and the deck weights a column lays out, when its values are LISTED rather than
/// drawn: a `text` list, a weighted file column, a weighted pack, a plain pack or file list.
///
/// These are the ones the streaming engine sends down one path — it has no separate uniform
/// case, so an unweighted `text` list arrives here too, with equal weights. Anything else returns
/// `None` and is drawn per row.
fn listed_values(gen: &Gen, env: &Env) -> EngineResult<Option<Listed>> {
    // `order="sequential"` reads the position, so there is no layout to speak of.
    if gen.attr("order") == Some("sequential") {
        return Ok(None);
    }
    let unlinked = gen.attr("row").map(str::trim).unwrap_or("").is_empty();
    if gen.attrs.contains_key("weight") {
        // `row=` links whole rows of the file; the choice is not this column's.
        if !unlinked {
            return Ok(None);
        }
        return weighted_file_values(gen, env);
    }
    if let Some(pack) = weighted_template_pack(gen, env)? {
        return Ok(Some(pack));
    }
    // A PLAIN pack and a PLAIN file list take the same road as a plain text list: dealt from a
    // deck of equal weights, not picked row by row.
    if unlinked {
        if let Some(values) = plain_listed_values(gen, env)? {
            let weights = deck::equal_weights(values.len());
            return Ok(Some((values, weights)));
        }
    }
    if gen.gen_type != "text" {
        return Ok(None);
    }
    let values = split_text(gen.attr_or("value", ""));
    let weights = deck::percent_weights(gen.attr("percent"), values.len())?;
    Ok(Some((values, weights)))
}

/// The value list of a PLAIN pack or a PLAIN file — one that declares no
/// weights and links no rows — or `None` when the gen is not that.
fn plain_listed_values(gen: &Gen, env: &Env) -> EngineResult<Option<Vec<String>>> {
    if gen.gen_type == "template" {
        let path = gen.attr_or("value", "");
        let locale = gen
            .attr("local")
            .or(env.config.locale.as_deref())
            .unwrap_or("en");
        if path.is_empty() || !env.packs.exists(path, locale) {
            return Ok(None);
        }
        let entry = env.packs.load(path, locale)?;
        if entry.generator.is_some() || entry.weighted() || entry.values.is_empty() {
            return Ok(None);
        }
        return Ok(Some(entry.values.clone()));
    }
    if gen.gen_type == "file"
        && gen.attr("order") != Some("sequential")
        && !gen.attrs.contains_key("weight")
        && gen.attr("row").map(str::trim).unwrap_or("").is_empty()
        && !quantile::is_quantile(&gen.attrs)
    {
        let values = file::load(&gen.attrs, env.base_dir, env.packs.data_roots())?;
        if values.is_empty() {
            return Ok(None);
        }
        return Ok(Some(values));
    }
    Ok(None)
}

pub(super) fn generate(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
) -> EngineResult<Vec<String>> {
    generate_into(gen, count, prng, env, None, None)
}

/// One generator's values, optionally keeping the instants behind a date column.
///
/// `instants` is threaded rather than derived afterwards because a date's cell is
/// a RENDERING — `02/03/2026` in an en locale, `03.02.2026` in a ru one — and
/// reading a date back out of that is a guess. The column that produced it keeps
/// what it generated, and an offset measures from THAT.
/// `scope` says which absolute row each position is and where its siblings are read
/// from, for the one generator that needs both: a distribution whose parameter is an
/// expression. `None` means the positions ARE the rows and there is nothing to read.
pub(super) fn generate_into(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    instants: Option<&mut Vec<Option<i64>>>,
    scope: Option<&SiblingScope>,
) -> EngineResult<Vec<String>> {
    generate_in_column(gen, count, prng, env, instants, scope, None)
}

/// The same, told which COLUMN it is building and which row it is standing on.
///
/// Only one thing reads them: a pack generator, whose body is seeded from the
/// column's identity so that the same pack in two columns is two draws rather
/// than one repeated. Everything else keys off the prng it was handed, which the
/// caller already derived from that same identity.
#[allow(clippy::too_many_arguments)]
pub(super) fn generate_in_column(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    instants: Option<&mut Vec<Option<i64>>>,
    scope: Option<&SiblingScope>,
    // The column this build belongs to, when it has one: what a layout is keyed by, what a
    // counter or a walk numbers its rows by, and — on a one-row build — the row a pack body is
    // salted with.
    stream: Option<&per_row::Stream>,
) -> EngineResult<Vec<String>> {
    // Attributes that change what a generator produces are refused before the
    // generator runs, so a column never silently ignores one it was given.
    // `anomaly`, `missing`, `case` and `mask` are NOT here: those are passes over
    // the finished column, and they run in `finish`. Neither is `repeat`, which
    // is handled a level up — it decides how many values a column needs before
    // the generator is asked for any.
    // `weight` and `row` belong to the file generator. On anything else they are
    // refused rather than dropped — the validator says so as TDC211, and an
    // engine that silently ignored one would produce a column the config did not
    // ask for.
    if gen.gen_type != "file" {
        for gate in ["weight", "row"] {
            if gen.attrs.contains_key(gate) {
                return not_ported(&format!("{gate}= on <gen>"));
            }
        }
    }

    // A number's length groups first, wherever it is built — a column, one element of a repeat,
    // a pack body — so every build deals the group and draws the digits the same way. The
    // digits come back bare: the modifiers are the caller's, applied once over what it built.
    if gen.gen_type == "number" {
        if let Some(lengths) = number::weighted_length_choices(&gen.attrs) {
            return number_length_values(gen, &lengths, count, prng, env, stream, scope);
        }
    }

    match gen.gen_type.as_str() {
        "text" => text(gen, count, prng, stream),
        "number" if gen.attrs.contains_key("distribution") => {
            distributed(&gen.attrs, count, prng, scope)
        }
        "number" => number::generate(&gen.attrs, count, prng),
        // The same rule over a date range: row i is the i-th step from the start.
        // The axis is arithmetic rather than a list, so a long range costs
        // nothing to walk.
        "date" if gen.attrs.get("order").map(String::as_str) == Some("sequential") => {
            let axis =
                date::gen::date_axis(&gen.attrs, env.config.locale.as_deref(), env.now_millis)?;
            let cycle = gen.attrs.get("cycle").map(String::as_str) != Some("false");
            // An OPEN axis has no size and never wraps: row i is simply the i-th step.
            let step_at = |i: usize| -> EngineResult<i64> {
                Ok(match axis.size {
                    None => i as i64,
                    Some(size) => sequential_index(size as usize, i, cycle)? as i64,
                })
            };
            // A WALKED date keeps its instant too. It is the pairing a real record asks for
            // most — orders march down the calendar, delivery is a few days after its own
            // order — and this arm returns before the drawn-date one, so without this the
            // sink stayed empty and the offset read every row as "this row has no date".
            if let Some(sink) = instants {
                for i in 0..count {
                    sink.push(Some(to_epoch_millis(axis.value_at(step_at(i)?)?)));
                }
            }
            (0..count).map(|i| axis.at(step_at(i)?)).collect()
        }
        "date" => date::gen::generate_into(
            &gen.attrs,
            env.config.locale.as_deref(),
            env.now_millis,
            count,
            prng,
            instants,
        ),
        "regex" => regex::generate(&gen.attrs, count, env.config.regex_max_length, prng),
        "advanced_regex" => advanced_regex_column(gen, count, prng, env, stream),
        "file" => file_values(gen, count, prng, env, stream),
        // The two that read the run's axis at their row. A `<distinct>` redraw comes here: its
        // band or noise is drawn afresh, at the row it repairs.
        "pattern" => pattern::generate(
            &gen.attrs,
            count,
            curve_span(count, env, stream),
            |i| stream.map_or(i, |s| s.row_at(i)),
            prng,
            env.base_dir,
            env.packs.data_roots(),
        ),
        "symbol" => symbol::generate(&gen.attrs, count, prng),
        "timeseries" => {
            let row_at = |i| stream.map_or(i, |s| s.row_at(i));
            timeseries::generate(&gen.attrs, count, row_at, prng)
        }
        "template" => template_values(gen, count, prng, env, stream),
        // The build waits here for the service, exactly where the column is built,
        // so everything declared below — an if= that reads the answer, a second
        // http with in= on it, a case that prints it — sees the real value. Row i
        // of the column is answer i of the RUN, wherever this generator sits; the
        // scope names which rows this build is for. It draws nothing, which keeps
        // the columns after it on the stream position they would have had.
        "http" => {
            let total = env.config.count.max(0) as usize;
            // Keyed by the COLUMN the reader wrote — `Name`, or `Name.field` — not by the
            // stream a branch draws from (`Name#if0`): X-TDC-Seed is derived from it, and an
            // internal stream name would change a service's answers whenever one was renamed.
            let sequence = stream
                .map_or("", |s| s.id.as_str())
                .split('#')
                .next()
                .unwrap_or("");
            let col = env.http.column(
                std::ptr::from_ref(gen) as usize,
                sequence,
                &gen.attrs,
                &env.config.seed,
                env.base_dir.unwrap_or("."),
                total,
            )?;
            let in_name = gen
                .attr("in")
                .map(str::trim)
                .filter(|name| !name.is_empty());
            let rows: Vec<usize> = scope.map_or_else(|| (0..count).collect(), |s| s.rows.to_vec());
            let input_at = |row: usize| -> String {
                let Some(name) = in_name else {
                    return String::new();
                };
                match scope {
                    Some(s) => s.siblings.at(name, row),
                    None => Siblings::at(env, name, row),
                }
                .unwrap_or_default()
            };
            // One row is a reader walking forward — the streaming engines, a branch built
            // row by row — so the batches after this one go on the wire while it works.
            // Several rows are a whole column or a subset of one, known in full: only
            // the batches holding them are asked for.
            let values = match rows.as_slice() {
                [row] => col.borrow_mut().value_at(*row, &input_at).map(|v| vec![v]),
                _ => col.borrow_mut().values_at(&rows, &input_at),
            };
            values
        }
        // Counted by the row's place in the column, so a counter inside a group goes 1, 2, 3.
        "increment" | "decrement" => (0..count)
            .map(|i| counter::value_at(&gen.attrs, i as i64, gen.gen_type == "increment"))
            .collect(),
        // Whole columns by nature. The validator keeps them out of every place that reaches
        // here — a <case>, an if= branch, a part or a field (TDC295, TDC268).
        other @ ("running" | "stat" | "pool") => invalid(&format!(
            "<gen type=\"{other}\"> is a whole column, so it has to be a <sequence> of its own"
        )),
        other => not_ported(&format!("<gen type=\"{other}\">")),
    }
}

/// An `advanced_regex` column: walked row by row with a deck per weighted choice when the build
/// has a column of its own and more than one row, as one bucket off `prng` otherwise. See
/// [`advanced_regex::generate_column`].
fn advanced_regex_column(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
) -> EngineResult<Vec<String>> {
    let rows: Vec<usize> = (0..count)
        .map(|i| stream.map_or(i, |s| s.row_at(i)))
        .collect();
    let keys = stream
        .filter(|s| !(s.one_row && count == 1))
        .map(|s| advanced_regex::RowKeys {
            seed: &s.seed,
            stream_id: &s.id,
            rows: &rows,
        });
    advanced_regex::generate_column(
        &gen.attrs,
        count,
        env.config.regex_max_length,
        prng,
        keys.as_ref(),
    )
}

/// `<gen type="file">` — the four shapes, in the order the reference tries them.
/// One `read="quantile"` column, drawn.
///
/// One uniform per row, so this needs nothing but the PRNG — which is also why the
/// streaming engine answers it through the same generic path. The EXACT sweep is a plan
/// over the whole column and lives in `column_values_into`, where the stream is.
fn quantile_values(
    attrs: &BTreeMap<String, String>,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
) -> EngineResult<Vec<String>> {
    let values = file::load(attrs, env.base_dir, env.packs.data_roots())?;
    let src = attrs.get("src").map(|s| s.trim()).unwrap_or_default();
    let source = quantile::source(&values, src)?;
    let decimals = quantile::decimals_for(attrs, &source);

    Ok((0..count)
        .map(|_| {
            quantile::render(
                quantile::at(&source.sorted, seekable::open_unit(prng.next())),
                decimals,
            )
        })
        .collect())
}

fn file_values(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
) -> EngineResult<Vec<String>> {
    let attrs = &gen.attrs;
    let roots = env.packs.data_roots();

    if attrs.get("order").map(String::as_str) == Some("sequential") {
        let rows = file::load(attrs, env.base_dir, roots)?;
        let cycle = attrs.get("cycle").map(String::as_str) != Some("false");
        return (0..count)
            .map(|i| pick_sequential(&rows, i, cycle))
            .collect();
    }

    if let Some(row_key) = attrs
        .get("row")
        .map(|r| r.trim().to_string())
        .filter(|r| !r.is_empty())
    {
        return linked_file_values(&row_key, attrs, count, env, stream);
    }

    // `read="quantile"` reads the SAME file as a distribution rather than a bag: sorted
    // once, a row lands anywhere on it, and the values between observations appear on
    // their own.
    if quantile::is_quantile(attrs) {
        return quantile_values(attrs, count, prng, env);
    }

    // A weight is a raw count, honoured exactly: dealt from the same deck `percent=` is, not a
    // weighted coin flip.
    if let Some(weighted) = file::load_weighted(attrs, env.base_dir, roots)? {
        let weights: Arc<[u64]> = Arc::from(weighted.weights);
        return per_row::exact_text_layout(&weighted.values, &weights, count, stream, prng);
    }

    // A plain file list takes the same road as a plain text list and a plain pack: dealt from a
    // deck of equal weights, not picked row by row.
    let values = file::load(attrs, env.base_dir, roots)?;
    let weights = deck::equal_weights(values.len());
    per_row::exact_text_layout(&values, &weights, count, stream, prng)
}

/// `row="key"` — every sequence on the same key reads the same row of the file.
///
/// The first sequence to use a key draws the plan and every later one follows it. That is the
/// whole point: a city and its postcode taken from one real record are consistent, where two
/// independent draws produce a pairing no validator would accept.
///
/// Because only the first draws, adding a second field to an existing link consumes no further
/// randomness and leaves every other column exactly where it was.
///
/// Each position reads the line of its ABSOLUTE output row. A field under `parent=` or inside a
/// `<mix>` case is still on that row, so it lands on the line its unfiltered siblings read there
/// — the line the streaming engines read too. Keyed by position, the filtered field read other
/// lines, and was refused outright beside an unfiltered one because the two held different
/// numbers of positions.
fn linked_file_values(
    row_key: &str,
    attrs: &BTreeMap<String, String>,
    count: usize,
    env: &Env,
    stream: Option<&per_row::Stream>,
) -> EngineResult<Vec<String>> {
    let source = file::load_rows(attrs, env.base_dir, env.packs.data_roots())?;
    let seed = env.config.seed.as_str();

    let existing = env.row_links.borrow().get(row_key).cloned();
    let plan = match existing {
        Some(plan) => {
            if plan.source_key != source.source_key {
                return invalid(&format!(
                    "sequence: row link \"{row_key}\" cannot mix different file sources"
                ));
            }
            plan
        }
        None => {
            // Neither draws from the stream the rest of the config shares. A plain link takes
            // each row's line from the link's own stream keyed by the row — the very draw the
            // streaming engines make, so all three agree. A weighted one deals card `r` of a deck
            // keyed by a stream of its own, so the columns around it do not move it and a longer
            // run deals the same lines to the same rows.
            let link = format!("filerowlink|{row_key}");
            let lines = match file::weighted_rows(attrs, &source)? {
                // With weight=, the shared lines are dealt from a deck of the weight column;
                // every linked field then reads those same lines.
                Some(weighted) => RowLinkLines::Weighted {
                    deck: deck::deck_of(
                        &weighted.weights,
                        deck::permute_key(seed, &format!("{link}|weight")),
                    )?,
                    lines: weighted
                        .values
                        .iter()
                        .map(|line| line.parse().unwrap_or(0))
                        .collect(),
                },
                None => RowLinkLines::Plain {
                    stream: link,
                    size: source.rows.len(),
                },
            };
            let plan = RowLinkPlan {
                source_key: source.source_key.clone(),
                lines,
            };
            env.row_links
                .borrow_mut()
                .insert(row_key.to_string(), plan.clone());
            plan
        }
    };

    Ok((0..count)
        .map(|i| {
            let row = stream.map_or(i, |s| s.row_at(i));
            file::cell_at(&source, plan.line_at(seed, row))
        })
        .collect())
}

/// A `<case>` body: its pieces, concatenated, over every row it covers.
///
/// Built over the row COUNT it is given rather than lazily, because a case may
/// hold a generator and every draw that generator makes is part of the shared
/// stream — whether or not the branch it belongs to is the one that wins.
///
/// `separators`, one for each of the `count` positions, is for a column that can hold a list: a
/// case that is one repeating `<gen>` and nothing else says there what joins its list.
pub(super) fn case_values(
    case: &Case,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
    around: Around<'_>,
    mut separators: Option<&mut [Option<Separator>]>,
) -> EngineResult<Vec<String>> {
    let mut parts: Vec<String> = vec![String::new(); count];
    let sole = separators.as_ref().and_then(|_| sole_part(case));
    // Parts are numbered among ALL of them, literals included: the streaming engine numbers
    // them off the same list, and a different count here would key the same part under a
    // different name.
    for (p, part) in case.parts.iter().enumerate() {
        let sub = stream.map(|s| s.named(&format!("{}#p{p}", s.id)));
        let own = separators.as_deref_mut().filter(|_| sole == Some(p));
        let values: Vec<String> = match part {
            // `${{Name}}` in a case body reads the row the case is on — the same
            // seam a nested `<switch>` finds its subject through. A generator
            // beside it draws a NEW value; a reference keeps the record coherent
            // with what the row already holds.
            CasePart::Text(text) => {
                let mut built = Vec::with_capacity(count);
                for i in 0..count {
                    let row = stream.map_or(i, |s| s.row_at(i));
                    built.push(interpolate::apply(
                        text,
                        env.config.inject.as_deref(),
                        &BesideRow {
                            columns: around.columns,
                            row,
                        },
                    )?);
                }
                built
            }
            CasePart::Gen(gen) => {
                if let Some(own) = own {
                    own.fill(list_separator(gen));
                }
                column_values(
                    gen,
                    count,
                    prng,
                    env,
                    sub.as_ref(),
                    None,
                    sub.as_ref().map(|_| Neighbours {
                        siblings: around.siblings,
                        rows: &[],
                    }),
                )?
            }
            CasePart::Mix(mix) => {
                mix_values(mix, count, prng, None, env, sub.as_ref(), around, own)?
            }
            CasePart::Switch(sw) => {
                nested_switch_values(sw, count, prng, env, sub.as_ref(), around, own)?
            }
        };
        for (slot, value) in parts.iter_mut().zip(values) {
            slot.push_str(&value);
        }
    }
    Ok(parts)
}

/// `<mix percent="80,20">` — several ways to build one value, in exact shares.
///
/// The cases are dealt first, from a deck at each row's place in the column; then each case is
/// generated for exactly the rows it won, in declaration order. Generating every
/// case for every row and throwing most away would produce the same column and a
/// different stream — so the count handed to each case is what makes this agree.
///
/// `separators` is as in [`case_values`].
#[allow(clippy::too_many_arguments)]
fn mix_values(
    mix: &Mix,
    count: usize,
    prng: &mut Sfc32,
    flags: Option<&mut Vec<bool>>,
    env: &Env,
    stream: Option<&per_row::Stream>,
    around: Around<'_>,
    mut separators: Option<&mut [Option<Separator>]>,
) -> EngineResult<Vec<String>> {
    if count == 0 {
        return Ok(Vec::new());
    }
    if mix.cases.is_empty() {
        if let Some(flags) = flags {
            flags.iter_mut().take(count).for_each(|f| *f = false);
        }
        return Ok(vec![String::new(); count]);
    }
    // Named and seeded, this mix is dealt exactly as the streaming engine deals it. Without a
    // name of its own — an inline mix inside a pack generator body — or building one row, the
    // deck is keyed by a draw and the cases are built the way a nameless body is.
    let draws = per_row::layout_draws(stream, count, prng);
    let own = stream.filter(|s| s.id == draws.id);
    let dealt = deal_cases(mix, count, stream, &draws, flags)?;
    let mut result = vec![String::new(); count];
    for (c, (case, positions)) in mix.cases.iter().zip(dealt).enumerate() {
        if positions.is_empty() {
            continue;
        }
        // Each case's body is a column of its own, over the rows dealt that case.
        let sub = own.map(|s| {
            s.with_subset(
                &format!("{}#c{c}", s.id),
                positions.iter().map(|&i| s.row_at(i)).collect(),
            )
        });
        let mut own = separators.as_ref().map(|_| vec![None; positions.len()]);
        let values = case_values(
            case,
            positions.len(),
            prng,
            env,
            sub.as_ref().or(stream),
            around,
            own.as_deref_mut(),
        )?;
        if let (Some(separators), Some(own)) = (separators.as_deref_mut(), own) {
            for (&position, separator) in positions.iter().zip(own) {
                separators[position] = separator;
            }
        }
        for (position, value) in positions.into_iter().zip(values) {
            result[position] = value;
        }
    }
    Ok(result)
}

/// Deal `count` positions their cases: per case, the positions it got, in order.
fn deal_cases(
    mix: &Mix,
    count: usize,
    stream: Option<&per_row::Stream>,
    draws: &per_row::Draws,
    mut flags: Option<&mut Vec<bool>>,
) -> EngineResult<Vec<Vec<usize>>> {
    let weights = deck::percent_weights(mix.percent.as_deref(), mix.cases.len())?;
    let deck = per_row::layout_deck(stream, count, &weights, draws)?;
    let mut dealt: Vec<Vec<usize>> = vec![Vec::new(); mix.cases.len()];
    for i in 0..count {
        let c = deck.category_at(i as u64);
        dealt[c].push(i);
        // The label reads the same deal the value did, so the two cannot disagree on a row —
        // that is the point of a ground-truth column.
        if let Some(slot) = flags.as_deref_mut().and_then(|store| store.get_mut(i)) {
            *slot = mix.cases[c].anomaly;
        }
    }
    Ok(dealt)
}

/// `<switch on="Subject">` — look the subject's value up in the table.
///
/// An entry is built over THE ROWS THAT CHOSE IT, exactly as a mix builds a case
/// over the rows it won. Every entry used to be built over the whole run and the
/// values that landed on rows belonging to another branch were dropped, so a
/// `<mix percent="20,80">` inside `<case is="Male">` apportioned its 20% across
/// all the rows rather than across the men. Measured over 100 runs of 10 rows
/// split 5/5: 0, 1 or 2 survivors, and 23 runs with none at all, where the config
/// plainly asked for one man in five.
///
/// A row with no match and no `<default>` is EMPTY rather than a failure — a
/// country with no entry in a currency table has no currency, and `None` is how
/// that is said. Writing `""` would claim it had one that happened to be blank.
///
/// `rows` are the rows being split — every one, or those of the `<case>` a nested switch sits in —
/// and `place` is told the position in that list, the value, and what joins it when it is a list.
fn fill_branches(
    sw: &Switch,
    stream: &per_row::Stream,
    rows: &[usize],
    prng: &mut Sfc32,
    env: &Env,
    around: Around<'_>,
    mut place: impl FnMut(usize, String, Option<Separator>),
) -> EngineResult<()> {
    let holds_list = list_items::switch_holds_list(sw);
    let branches = Branches::of(sw);
    let mut taken: Vec<Vec<usize>> = vec![Vec::new(); branches.count()];
    for (at, &row) in rows.iter().enumerate() {
        let key = around.columns.text(&sw.on, row).unwrap_or_default();
        if let Some(own) = usize::try_from(branches.at(&key))
            .ok()
            .and_then(|k| taken.get_mut(k))
        {
            own.push(at);
        }
    }
    for ((id, case), own) in bodies(sw).zip(taken) {
        // A branch no row chose draws nothing at all.
        if own.is_empty() {
            continue;
        }
        let sub = stream.with_subset(
            &format!("{}#{id}", stream.id),
            own.iter().map(|&at| rows[at]).collect(),
        );
        let mut separators = holds_list.then(|| vec![None; own.len()]);
        let values = case_values(
            case,
            own.len(),
            prng,
            env,
            Some(&sub),
            around,
            separators.as_deref_mut(),
        )?;
        let mut separators = separators.into_iter().flatten();
        for (at, value) in own.into_iter().zip(values) {
            place(at, value, separators.next().flatten());
        }
    }
    Ok(())
}

/// A `<switch>` written inside a `<case>` — the nested form.
///
/// It splits THE ROWS OF THE BRANCH IT SITS IN. `stream` already carries those rows and this
/// part's name, so position `i` here is the same cell the streaming engine resolves at the
/// absolute row.
fn nested_switch_values(
    sw: &Switch,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
    around: Around<'_>,
    mut separators: Option<&mut [Option<Separator>]>,
) -> EngineResult<Vec<String>> {
    let nameless;
    let stream = match stream {
        Some(own) => own,
        None => {
            nameless = per_row::Stream::new(&env.config.seed, "");
            &nameless
        }
    };
    let rows: Vec<usize> = (0..count).map(|i| stream.row_at(i)).collect();
    let mut out = vec![String::new(); count];
    fill_branches(
        sw,
        stream,
        &rows,
        prng,
        env,
        around,
        |at, value, separator| {
            out[at] = value;
            if let Some(separators) = separators.as_deref_mut() {
                separators[at] = separator;
            }
        },
    )?;
    Ok(out)
}

/// `<gen type="number" distribution="normal" …/>` — a column shaped like real data.
///
/// Every distribution spends a FIXED number of draws per row, and the uniforms
/// are nudged into the open interval first: inverse-CDF sampling takes
/// logarithms, and at exactly zero those are infinite.
///
/// A parameter may also be an EXPRESSION over the columns beside it, and then the spec is
/// rebuilt per row. That is safe for exactly the reason a per-row `repeat=` is not: how
/// many uniforms a row spends depends on WHICH distribution, never on its parameters.
fn distributed(
    attrs: &std::collections::BTreeMap<String, String>,
    count: usize,
    prng: &mut Sfc32,
    scope: Option<&SiblingScope>,
) -> EngineResult<Vec<String>> {
    let dynamic = dist_params::expression_params(attrs);
    let fixed = if dynamic.is_empty() {
        Some(distribution::parse(attrs)?)
    } else {
        None
    };
    let mut result = Vec::with_capacity(count);
    for i in 0..count {
        let resolved = match &fixed {
            Some(_) => None,
            None => {
                let row = scope.map_or(i, |s| s.row_at(i));
                let siblings = scope.map(|s| s.siblings);
                Some(dist_params::resolve(
                    attrs,
                    &dynamic,
                    row,
                    &|name| siblings.is_some_and(|s| s.has(name)),
                    &|name| siblings.and_then(|s| s.at(name, row)),
                    &|name| siblings.and_then(|s| s.list(name, row)),
                )?)
            }
        };
        // Nothing to draw from, so nothing is drawn: the row comes out empty, which is
        // what `<gen type="formula">` does with the same input. One rule for "the source
        // said nothing", wherever the source is read.
        if resolved.as_ref().is_some_and(|r| r.empty) {
            // The uniforms are spent anyway. Otherwise blanking one cell would slide every
            // value after it, and a `parent=` filter would quietly rewrite the rest of the
            // column.
            for _ in 0..dist_params::draws(attrs) {
                prng.next();
            }
            result.push(String::new());
            continue;
        }
        let spec = match (&fixed, &resolved) {
            (Some(spec), _) => spec.clone(),
            (None, Some(r)) => distribution::parse(&r.attrs)?,
            (None, None) => distribution::parse(attrs)?,
        };
        let uniforms: Vec<f64> = (0..spec.draws)
            .map(|_| seekable::open_unit(prng.next()))
            .collect();
        result.push(distribution::format(
            distribution::sample(&spec, &uniforms),
            &spec,
        ));
    }
    Ok(result)
}

/// A template whose address names another column, on ONE row.
///
/// The row decides where its value comes from: a car's model list depends on its
/// make, a region's cities on its country. That is the difference between data
/// that is merely plausible per column and data that holds together across a
/// record.
///
/// The row draws from the column's own stream keyed by the row — `seed | column | row` — like
/// every other drawn column: its value does not depend on how many draws the columns above it
/// made, and the streaming engines build row `row` alone, with the same bytes. `lookup` is the
/// row's other columns, which the address is interpolated against.
pub(super) fn dynamic_template_at(
    gen: &Gen,
    column: &str,
    row: usize,
    lookup: &dyn interpolate::Lookup,
    seed: &str,
    env: &Env,
) -> EngineResult<String> {
    let template = gen.attr_or("value", "");
    let locale = match gen.attr("local").map(str::trim).filter(|l| !l.is_empty()) {
        Some(l) => l.to_string(),
        None => env.config.locale_or_default().to_string(),
    };
    let mut prng = seekable::generator(seed, column, i32::try_from(row).unwrap_or(i32::MAX));
    let address = interpolate::apply(template, env.config.inject.as_deref(), lookup)?;

    if let Some((values, percents)) = dynamic_weighted_values(&address, &locale, env) {
        return Ok(weighted_pick(&mut prng, &values, &percents));
    }
    // A PLAIN list pack is one uniform pick off the row's own draw, as the reference makes it.
    // The column-wide road deals a list from a deck, which a single row with an address of its
    // own has no column to deal over.
    if let Some(values) = dynamic_plain_values(&address, &locale, env) {
        return Ok(crate::generators::rand::pick(&mut prng, &values));
    }

    let mut attrs = gen.attrs.clone();
    attrs.insert("value".to_string(), address);
    attrs.insert("local".to_string(), locale);
    let resolved = Gen::new("template", attrs);

    let built = template_values(&resolved, 1, &mut prng, env, None)?;
    Ok(built.into_iter().next().unwrap_or_default())
}

/// The values and shares of a WEIGHTED list pack, or `None` when this is not one.
///
/// A weighted pack keeps its weights behind an interpolated address. The address is not known
/// until the row is, so there is no column to lay an exact quota over — but the shares are still
/// the shares, and a per-row draw can honour them. Sent through the generic build at a count of
/// ONE it went the other way entirely: the exact layout planned a single slot and gave it to the
/// heaviest value, so `person.${{Sex}}.firstName` was `Mary` and `James` on every row, on 389
/// shipped packs that declare `weighted: true`, while the SAME file read by a fixed address was
/// exact to the row.
fn dynamic_weighted_values(
    address: &str,
    locale: &str,
    env: &Env,
) -> Option<(Vec<String>, Vec<f64>)> {
    if address.is_empty() || !env.packs.exists(address, locale) {
        return None;
    }
    let entry = env.packs.load(address, locale).ok()?;
    if entry.generator.is_some() || !entry.weighted() {
        return None;
    }
    entry
        .percents
        .clone()
        .map(|percents| (entry.values.clone(), percents))
}

/// The values of a PLAIN list pack — no generator, no weights — or `None` when this is not one.
fn dynamic_plain_values(address: &str, locale: &str, env: &Env) -> Option<Vec<String>> {
    if address.is_empty() || !env.packs.exists(address, locale) {
        return None;
    }
    let entry = env.packs.load(address, locale).ok()?;
    if entry.generator.is_some() || entry.weighted() || entry.values.is_empty() {
        return None;
    }
    Some(entry.values.clone())
}

/// One value from a weighted list, on ONE draw.
///
/// A running subtraction rather than a cumulative table: the same arithmetic in the same order in
/// all five implementations, so one seed gives one row everywhere. Shares that sum to zero fall
/// back to a uniform pick rather than to the last value.
fn weighted_pick(prng: &mut Sfc32, values: &[String], percents: &[f64]) -> String {
    if values.is_empty() {
        return String::new();
    }
    let mut total = 0.0;
    for p in percents {
        total += *p;
    }
    if !(total > 0.0) {
        let index = (prng.next() * values.len() as f64) as usize;
        return values.get(index).cloned().unwrap_or_default();
    }
    let mut r = prng.next() * total;
    for (i, value) in values.iter().enumerate() {
        r -= percents.get(i).copied().unwrap_or(0.0);
        if r < 0.0 {
            return value.clone();
        }
    }
    values[values.len() - 1].clone()
}

/// Which rows a column applies to.
///
/// `parent="Gender"` means "wherever Gender has a value"; `parent="Gender.Male"`
/// means "wherever Gender is Male". A child may only name a parent declared
/// BEFORE it, which is why this reads the columns built so far rather than the
/// config.
fn parent_mask(
    spec: &SequenceSpec,
    columns: &BTreeMap<String, Vec<Option<String>>>,
    count: usize,
) -> EngineResult<Vec<bool>> {
    let Some(parent) = spec.parent.as_deref() else {
        return Ok(vec![true; count]);
    };

    let (parent_name, parent_value) = match parent.find('.') {
        Some(dot) => (&parent[..dot], Some(&parent[dot + 1..])),
        None => (parent, None),
    };

    // What the parent DREW, when its cells print something else.
    let Some(column) = columns
        .get(&drawn_name(parent_name))
        .or_else(|| columns.get(parent_name))
    else {
        return invalid(&format!(
            "sequence \"{}\" references unknown parent \"{parent_name}\". Parent \
             sequences must be declared before their children.",
            spec.name
        ));
    };

    Ok((0..count)
        .map(|i| match parent_value {
            None => column.get(i).is_some_and(Option::is_some),
            Some(want) => column.get(i).and_then(Option::as_deref) == Some(want),
        })
        .collect())
}

/// The stream a WHOLE-COLUMN draw takes — `uniq="true"` without replacement: its own, named
/// after the column. It used to be the stream this engine threads through the whole config,
/// so a ranged date offset declared above moved every value of it.
fn own_stream(seed: &str, column: &str) -> Sfc32 {
    prng::create(&format!("{seed}|{column}|uniq"))
}

/// Lay dense produced values back over the full row range, leaving filtered rows
/// `None`.
///
/// `None` means "this row is outside the column's parent filter", which renders
/// as empty rather than as a neighbour's value shifted up — the failure a dense
/// array would produce silently.
fn spread(rows: &[usize], produced: Vec<String>, count: usize) -> Vec<Option<String>> {
    let mut values = vec![None; count];
    for (i, &row) in rows.iter().enumerate() {
        if row < count {
            values[row] = produced.get(i).cloned();
        }
    }
    values
}

/// A conditional sequence once built.
struct Conditional {
    values: Vec<Option<String>>,
    /// The `anomaly_flag` columns its branches name.
    flags: Vec<(String, Vec<Option<String>>)>,
    /// Where its cells are cut, when some branch makes a list.
    cuts: Option<Cuts>,
}

/// A conditional sequence: the first branch whose condition holds wins.
///
/// Which branch takes each row is decided by the conditions alone, so it is settled BEFORE any
/// branch is built, and a branch is built over its own rows: a share inside it is a share of
/// them, and a counter counts them.
///
/// `parent=` is one more question about the row, asked before the branches: a row outside the
/// parent's rows (`mask`) takes no branch, so its value and flags stay empty, as every child's do.
fn conditional(
    branches: &[Branch],
    prng: &mut Sfc32,
    columns: &BTreeMap<String, Vec<Option<String>>>,
    mask: &[bool],
    env: &Env,
    stream: &per_row::Stream,
) -> EngineResult<Conditional> {
    let count = mask.len();
    let mut won: Vec<Vec<usize>> = vec![Vec::new(); branches.len()];
    for row in per_row::rows_of(mask) {
        for (k, branch) in branches.iter().enumerate() {
            let holds = match &branch.if_expr {
                None => true,
                Some(condition) => condition_at(condition, columns, row, &env.lists.borrow())?,
            };
            if holds {
                won[k].push(row);
                break;
            }
        }
    }

    let flag_of = |branch: &Branch| -> Option<String> {
        let name = branch.gen.attr("anomaly_flag").map(str::trim);
        name.filter(|f| !f.is_empty()).map(str::to_string)
    };
    // One column per DISTINCT name: branches sharing `anomaly_flag="IsOutlier"`
    // share the column, which is the point of writing it on each branch.
    let mut flag_columns: Vec<(String, Vec<Option<String>>)> = Vec::new();
    for name in branches.iter().filter_map(flag_of) {
        if !flag_columns.iter().any(|(n, _)| *n == name) {
            flag_columns.push((name, vec![None; count]));
        }
    }

    // No branch matched: the row is not covered, so neither the value nor any claim about it
    // exists — every flag column stays absent there, masked exactly like the value.
    let mut result = vec![None; count];
    // The branch a row took says whether the row holds a list, and what joins it.
    let mut separators = branches_hold_list(branches).then(|| vec![None; count]);
    for (k, (branch, rows)) in branches.iter().zip(won).enumerate() {
        if rows.is_empty() {
            continue;
        }
        if let (Some(separators), Some(own)) = (&mut separators, list_separator(&branch.gen)) {
            for &row in &rows {
                separators[row] = Some(own.clone());
            }
        }
        // Each branch draws under its OWN stream — `Name#if0`, `Name#if1` — the ids the
        // streaming engine gives them.
        let own = stream.with_subset(&format!("{}#if{k}", stream.id), rows.clone());
        let flag_name = flag_of(branch);
        let (values, labels) = labelled_values(&branch.gen, rows.len(), prng, env, &own)?;
        for (name, column) in &mut flag_columns {
            // A covered row always has an answer. `false` — not empty — when the branch that
            // produced it cannot spike at all, because "no outlier" is the truth about that row
            // and a detector scored against the column needs it stated rather than left blank.
            let own_flag = flag_name.as_ref() == Some(name);
            for (at, &row) in rows.iter().enumerate() {
                let label = labels.get(at).filter(|_| own_flag);
                column[row] = Some(label.map_or_else(|| "false".to_string(), Clone::clone));
            }
        }
        for (row, value) in rows.into_iter().zip(values) {
            result[row] = Some(value);
        }
    }
    Ok(Conditional {
        values: result,
        flags: flag_columns,
        cuts: separators.map(Cuts::Rows),
    })
}

/// A branch's values and the `anomaly_flag` label of each: `true` or `false`, or with `repeat=` a
/// list of them parallel to the elements.
fn labelled_values(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: &per_row::Stream,
) -> EngineResult<(Vec<String>, Vec<String>)> {
    if !branch_derived::is_row_local(gen) {
        if let Some(spec) = repeat::parse(&gen.attrs)? {
            let mut labels = Vec::new();
            let stream = Some(stream);
            let values =
                repeat_values(gen, &spec, count, prng, env, stream, Some(&mut labels), env)?;
            return Ok((values, labels));
        }
    }
    let mut spiked = vec![false; count];
    let beside = Neighbours {
        siblings: env,
        rows: &[],
    };
    let values = column_values(
        gen,
        count,
        prng,
        env,
        Some(stream),
        Some(&mut spiked),
        Some(beside),
    )?;
    Ok((values, spiked.iter().map(bool::to_string).collect()))
}

/// What `missing_when=` reads when it names another column, and which row of the run each
/// position of the build sits on.
///
/// Threaded rather than reached for: the value passes are pure functions of what they are
/// handed, and a global would have been the third way this engine learns a row's other
/// columns, beside `condition_at` and the streaming reader. It rides the `Siblings` seam
/// the distribution parameters already use, so the in-memory engine answers from the
/// columns it has kept and the streaming engine from its lazy registry, with neither
/// learning about the other.
#[derive(Clone, Copy)]
pub(super) struct Neighbours<'a> {
    pub siblings: &'a dyn Siblings,
    /// Position → absolute row. **Empty means the position IS the row**, which is the
    /// in-memory engine's whole-column case; a one-row build carries its own row here.
    pub rows: &'a [usize],
}

impl Neighbours<'_> {
    fn row_at(&self, position: usize) -> usize {
        if self.rows.is_empty() {
            position
        } else {
            self.rows.get(position).copied().unwrap_or(position)
        }
    }
}

/// `None` on the paths with no row context of their own — an inline generator, a pack
/// body — where `_value` still answers, so MNAR works there and a condition naming a
/// COLUMN is simply false, exactly as `if=` is when the column it names holds nothing.
pub(super) type ColumnsView<'a> = Option<Neighbours<'a>>;

/// The scope `missing_when=` is evaluated in.
///
/// Deliberately the scope `if=` gets, plus one reserved name. `_value` is the value this
/// generator produced for the row, which is what MNAR means: the chance of a hole depends
/// on what the hole would hide. Everything else resolves through the sibling reader, so
/// this reaches another column exactly as far as the rest of the language does and no
/// further — a column declared LATER is not there to read, on either engine.
struct MissingScope<'a> {
    value: &'a str,
    view: Option<Neighbours<'a>>,
    row: usize,
}

impl evaluate::Scope for MissingScope<'_> {
    fn has(&self, name: &str) -> bool {
        name == imperfections::MISSING_VALUE_NAME
            || self.view.is_some_and(|view| view.siblings.has(name))
    }

    fn value(&self, name: &str) -> String {
        if name == imperfections::MISSING_VALUE_NAME {
            return self.value.to_string();
        }
        self.view
            .and_then(|view| view.siblings.at(name, self.row))
            .unwrap_or_default()
    }

    /// `_value` is what this generator produced, one value and never a list.
    fn list(&self, name: &str) -> Option<Vec<String>> {
        if name == imperfections::MISSING_VALUE_NAME {
            return None;
        }
        self.view?.siblings.list(name, self.row)
    }
}

/// Is row `position` eligible to go missing? `Ok(true)` for every row when there is no
/// condition, so an MCAR column costs no evaluation at all.
fn missing_eligible(
    when: Option<&str>,
    view: ColumnsView<'_>,
    row_of: &dyn Fn(usize) -> usize,
    position: usize,
    value: &str,
) -> EngineResult<bool> {
    missing_row_eligible(when, view, row_of(position), value)
}

/// The same question asked about ONE absolute row, for the streaming engine — which
/// resolves a row at a time and has no positions to map.
pub(super) fn missing_row_eligible(
    when: Option<&str>,
    view: ColumnsView<'_>,
    row: usize,
    value: &str,
) -> EngineResult<bool> {
    let Some(source) = when else {
        return Ok(true);
    };
    evaluate::as_condition(source, &MissingScope { value, view, row })
}

/// One `if=` expression, against one row.
fn condition_at(
    source: &str,
    columns: &BTreeMap<String, Vec<Option<String>>>,
    row: usize,
    lists: &row_pool::Lists,
) -> EngineResult<bool> {
    let scope = RowLookup {
        columns,
        row,
        lists: Some(lists),
    };
    evaluate::as_condition(source, &scope)
}

/// A column's text on one row — `""` for a row it left empty, `None` when there is no such
/// column at all. What a list column is split from.
fn cell_text(
    columns: &BTreeMap<String, Vec<Option<String>>>,
    name: &str,
    row: usize,
) -> Option<String> {
    columns
        .get(name)
        .map(|c| c.get(row).cloned().flatten().unwrap_or_default())
}

/// One row of the `<compute>` sequence `column`, against the columns already built.
fn compute_row(
    column: &str,
    tree: &Element,
    columns: &BTreeMap<String, Vec<Option<String>>>,
    row: usize,
) -> EngineResult<String> {
    let fields = ColumnFields { columns, row };
    compute::evaluate_row(column, tree, row, &fields).map_err(|e| EngineError::Invalid(e.message))
}

/// The columns of one row, as the compute layer sees them.
struct ColumnFields<'a> {
    columns: &'a BTreeMap<String, Vec<Option<String>>>,
    row: usize,
}

impl compute::Fields for ColumnFields<'_> {
    fn get(&self, name: &str) -> Option<String> {
        self.columns.get(name)?.get(self.row)?.clone()
    }
}

/// How many redraws a `<valid>` constraint gets before the pack is called impossible.
const VALID_FUSE: usize = 100;

/// A pack whose body is a rule rather than a list.
///
/// Two shapes: a lone `<gen>`, which is just that generator; or a COMPOSED body
/// — local sequences, an output template, and an optional `<valid>` predicate.
/// The composed form is how an identifier with a check digit lives as editable
/// data instead of engine code.
/// Attributes on a `<gen type="template">` that steer the CALL rather than
/// parameterise the pack behind it. Everything else may replace a same-named
/// local sequence in the pack body.
const RESERVED_TEMPLATE_ATTRS: [&str; 15] = [
    "type",
    "value",
    "local",
    "name",
    "if",
    "comment",
    "anomaly",
    "anomaly_factor",
    "anomaly_flag",
    "missing",
    "missing_as",
    "mask",
    "case",
    "order",
    "cycle",
];

fn pack_generator(
    body: &str,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    caller: Option<&Gen>,
    body_seed: &str,
    // The body is being built for ONE row of the column that named it. The row is already
    // folded into `body_seed`; a body that ALSO planned per row would draw from a stream the
    // salt never meant.
    one_row: bool,
    // The pack apportions a share over the whole column, so a lone `<gen>` body is built as the
    // one-sequence body the streaming engine builds from it, keyed the same.
    whole_column: bool,
    // The rows of the run the body speaks for in `_total` and `_last`.
    run_total: usize,
) -> EngineResult<Vec<String>> {
    // A body holding <sequence> or <data> is composed; anything else is a lone
    // <gen>.
    if !body.contains("<sequence") && !body.contains("<data") {
        let gen =
            config_builder::parse_gen_tag(body).map_err(|e| EngineError::Invalid(e.message))?;
        if !whole_column {
            return generate(&gen, count, prng, env);
        }
        // The one sequence is named `value` and the gen is its first unnamed part, so its
        // stream is `value#p0` under the body's seed.
        let mut stream = per_row::Stream::new(body_seed, "value#p0")
            .for_body()
            .in_run_of(Some(run_total));
        if one_row {
            stream = stream.for_one_row();
        }
        return column_values(&gen, count, prng, env, Some(&stream), None, None);
    }

    let pack =
        config_builder::parse_pack_body(body).map_err(|e| EngineError::Invalid(e.message))?;
    let mut local: BTreeMap<String, Vec<Option<String>>> = BTreeMap::new();
    // The body's built-ins, as a config's: positional, and `_last`/`_total` answering for the
    // run the body speaks for rather than the span it is built over.
    local.insert(
        "_count".to_string(),
        (0..count).map(|i| Some((i + 1).to_string())).collect(),
    );
    local.insert(
        "_first".to_string(),
        (0..count).map(|i| Some((i == 0).to_string())).collect(),
    );
    local.insert(
        "_last".to_string(),
        (0..count)
            .map(|i| Some((i + 1 == run_total).to_string()))
            .collect(),
    );
    local.insert(
        "_total".to_string(),
        vec![Some(run_total.to_string()); count],
    );
    let mut pinned: BTreeMap<String, String> = BTreeMap::new();
    for spec in &pack.sequences {
        // A caller attribute whose name matches this local sequence replaces it
        // with a constant column: `<gen type="template"
        // value="common.internet.email" domain="example.test"/>` is how a pack is
        // parameterised. It draws nothing, so the rest of the body's
        // deterministic stream is exactly where it would otherwise be.
        let overridden = caller
            .filter(|_| !RESERVED_TEMPLATE_ATTRS.contains(&spec.name.as_str()))
            .and_then(|g| g.attr(&spec.name))
            .map(str::to_string);
        if let Some(value) = overridden {
            local.insert(spec.name.clone(), vec![Some(value.clone()); count]);
            pinned.insert(spec.name.clone(), value);
            continue;
        }
        for (name, values) in materialize_local(
            spec, count, prng, env, &local, body_seed, one_row, run_total,
        )? {
            local.insert(name, values);
        }
    }

    if let Some(valid) = &pack.validate {
        enforce_valid(&pack, valid, &mut local, count, prng, env, &pinned)?;
    }

    let mut rendered = Vec::with_capacity(count);
    for row in 0..count {
        let lookup = RowLookup {
            columns: &local,
            row,
            lists: None,
        };
        rendered.push(interpolate::apply(
            &pack.output,
            env.config.inject.as_deref(),
            &lookup,
        )?);
    }
    Ok(rendered)
}

/// One local sequence of a pack body, as the column or columns it contributes.
///
/// A COMPOUND sequence contributes one column per field, named `sequence.field`
/// — the same shape it has in a config, because the reference runs a pack body
/// through the very sequence builder a config goes through. Every `.tdc` pack
/// that ships is written this way.
#[allow(clippy::too_many_arguments)]
fn materialize_local(
    spec: &SequenceSpec,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    local: &BTreeMap<String, Vec<Option<String>>>,
    body_seed: &str,
    one_row: bool,
    run_total: usize,
) -> EngineResult<Vec<(String, Vec<Option<String>>)>> {
    /// Every stream a body sequence opens inherits whether the body is one row, and the run it
    /// belongs to.
    macro_rules! body_stream {
        ($id:expr) => {{
            let s = per_row::Stream::new(body_seed, &$id)
                .for_body()
                .in_run_of(Some(run_total));
            if one_row {
                s.for_one_row()
            } else {
                s
            }
        }};
    }
    if let Source::Compute(tree) = &spec.source {
        let mut values = Vec::with_capacity(count);
        for row in 0..count {
            values.push(Some(compute_row(&spec.name, tree, local, row)?));
        }
        return Ok(vec![(spec.name.clone(), values)]);
    }

    // A `<mix percent>` is how a pack declares a share of its own — 60% of
    // Spanish surnames are two words — and it is laid out over the whole
    // generated column, which is why a config that draws from such a pack is
    // routed here in the first place.
    if let Source::Mix(mix) = &spec.source {
        // Keyed by its own name off the body's seed, exactly as the plain-gen branch below is
        // and as a config's sequence is. Passing no stream left the mix and everything inside
        // it drawing off the shared prng, so a `<gen type="template">` inside a `<case>` landed
        // on a different value here than in the other four — the only shape that showed it,
        // because the case SELECTION agreed and a plain `<data>` or `text` case draws nothing.
        // "#switch" is the suffix the streaming engine keys a top-level mix by, and a pack body
        // is built there too — the two engines have to agree on the key or they disagree on the
        // value.
        let stream = body_stream!(format!("{}#switch", spec.name));
        let around = Around {
            columns: &BTreeMap::new(),
            siblings: env,
        };
        let values = mix_values(mix, count, prng, None, env, Some(&stream), around, None)?
            .into_iter()
            .map(Some)
            .collect();
        return Ok(vec![(spec.name.clone(), values)]);
    }

    if let Source::Fields(fields) = &spec.source {
        // Each field keyed by its own name, exactly as a config's compound field
        // is. The body used to be a nested build with no stream of its own, so
        // its fields drew one after another off the shared prng and no
        // whole-column layout could fire inside one.
        let mut by_field: Vec<(String, Vec<String>)> = Vec::with_capacity(fields.len());
        for field in fields {
            let stream = body_stream!(format!("{}.{}", spec.name, field.name));
            let values = column_values(&field.gen, count, prng, env, Some(&stream), None, None)?;
            by_field.push((field.name.clone(), values));
        }
        // After every field exists, never during: a group's members must all be
        // there before the constraint between them means anything.
        if !spec.distinct_groups.is_empty() {
            let fields: Vec<&Field> = fields.iter().collect();
            enforce_distinct(spec, &fields, &mut by_field, body_seed, env, &[])?;
        }
        return Ok(by_field
            .into_iter()
            .map(|(field_name, values)| {
                (
                    format!("{}.{field_name}", spec.name),
                    values.into_iter().map(Some).collect(),
                )
            })
            .collect());
    }

    let Some(gen) = spec.gen() else {
        return not_ported("a pack sequence that is neither a <gen>, a <mix> nor a <compute>");
    };
    let stream = body_stream!(spec.name.clone());
    let produced = column_values(gen, count, prng, env, Some(&stream), None, None)?;
    let values = produced.into_iter().map(Some).collect();
    Ok(vec![(spec.name.clone(), values)])
}

/// Reject and redraw until the pack's `<valid>` predicate holds.
///
/// Some identifiers have combinations that were never issued — a region code
/// that does not exist, a date inside a national ID that never happened.
/// Redrawing APPENDS to the stream, so the result stays deterministic; the fuse
/// is there because a constraint no draw can satisfy would otherwise hang the
/// run rather than report itself.
#[allow(clippy::too_many_arguments)]
fn enforce_valid(
    pack: &config_builder::PackGenerator,
    valid: &Element,
    local: &mut BTreeMap<String, Vec<Option<String>>>,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    pinned: &BTreeMap<String, String>,
) -> EngineResult<()> {
    // A PINNED sequence is never redrawn. A caller parameter replaces a local sequence
    // with a constant, and redrawing it threw that constant away: a config asking for a
    // particular base got values with nothing to do with it and no word of complaint.
    // When the pin is all the guard reads there is nothing left to re-roll either, so
    // the answer is fixed before the first attempt and saying so at once beats a
    // hundred no-ops per row.
    let redrawable = pack
        .sequences
        .iter()
        .any(|s| !s.is_computed() && !pinned.contains_key(&s.name));

    for row in 0..count {
        let mut attempts = 0usize;
        if !redrawable && !holds(valid, local, row)? {
            let named = pinned
                .iter()
                .map(|(name, value)| format!("{name}=\"{value}\""))
                .collect::<Vec<_>>()
                .join(", ");
            let named = if named.is_empty() {
                "the pinned parameters".to_string()
            } else {
                named
            };
            return invalid(&format!(
                "pack generator <valid> rejects the value built from {named}, and every \
                 sequence the guard reads is pinned, so there is nothing left to redraw. \
                 Pass a value the pack accepts, or drop the parameter and let the pack \
                 draw its own."
            ));
        }
        while !holds(valid, local, row)? {
            if attempts >= VALID_FUSE {
                return invalid(&format!(
                    "pack generator <valid> constraint could not be satisfied for row {row} \
                     after {VALID_FUSE} attempts — the base cannot produce a valid value"
                ));
            }
            attempts += 1;
            // Every base first, off the shared prng with no keyed stream, as the reference
            // redraws. A stream keyed by the body's seed and the sequence name answers the
            // same on every attempt, so a `text` base under it drew one value a hundred
            // times: a pack whose guard rejected that value failed outright, and one with a
            // second base redrew only the other and landed elsewhere than the four.
            for spec in &pack.sequences {
                if spec.is_computed() || pinned.contains_key(&spec.name) {
                    continue;
                }
                let Some(gen) = spec.gen() else {
                    return invalid(&format!(
                        "pack generator <valid> requires simple <gen> base sequences; \
                         sequence \"{}\" is not supported",
                        spec.name
                    ));
                };
                let mut one = column_values(gen, 1, prng, env, None, None, None)?;
                if let Some(column) = local.get_mut(&spec.name) {
                    column[row] = Some(one.remove(0));
                }
            }
            // Then the derived values, on THIS row, in declaration order. A one-row
            // recompute read row 0 of every column it named.
            for spec in &pack.sequences {
                if let Source::Compute(tree) = &spec.source {
                    let value = compute_row(&spec.name, tree, local, row)?;
                    if let Some(column) = local.get_mut(&spec.name) {
                        column[row] = Some(value);
                    }
                }
            }
        }
    }
    Ok(())
}

fn holds(
    valid: &Element,
    local: &BTreeMap<String, Vec<Option<String>>>,
    row: usize,
) -> EngineResult<bool> {
    let fields = ColumnFields {
        columns: local,
        row,
    };
    compute::evaluate_predicate(valid, &fields).map_err(|e| EngineError::Invalid(e.message))
}

/// `<gen type="template" value="person.lastName"/>` — a value out of a pack.
///
/// A weighted pack is dealt from the SAME kind of deck `percent=` uses, not a
/// biased draw: every whole window of rows from a census file contains precisely
/// as many Jameses as the census says, rather than approximately that many.
fn template_values(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
) -> EngineResult<Vec<String>> {
    let path = gen.attr_or("value", "");

    // Two template paths are generators rather than packs, resolved before the
    // registry is consulted — which is why no pack file is named after either.
    if path == "person.b_day" {
        return (0..count)
            .map(|_| {
                date::gen::birth_day(
                    &gen.attrs,
                    env.config.locale.as_deref(),
                    env.now_millis,
                    prng,
                )
            })
            .collect();
    }
    if path == "date.range" {
        return date::gen::legacy_range(
            &gen.attrs,
            env.config.locale.as_deref(),
            env.now_millis,
            count,
            prng,
        );
    }

    // The pack may name its own locale, which is how one config mixes a Russian
    // name with a French address.
    let locale = match gen.attr("local").map(str::trim).filter(|l| !l.is_empty()) {
        Some(l) => l,
        None => env.config.locale_or_default(),
    };
    let entry = env.packs.load(path, locale)?;

    if let Some(body) = &entry.generator {
        /*
         * The body gets a SEED and a stream identity, like every other sequence.
         *
         * It used to get neither, and the body's local sequences drew off the
         * prng they were handed. So a weighted pack column MOVED when an
         * unrelated sequence was added in front of it, the same pack in two
         * columns drew alike, and with no stream identity the body could not be
         * planned over a column at all — which is why every share-declaring pack
         * went to this engine.
         *
         * The ROW is part of the salt when the body is being built for ONE row:
         * a pack that does not need the whole column is built per row, and
         * handed a column-wide seed at count 1 the body's own exact-layout
         * machinery plans one slot and gives it to one value, so every row would
         * draw the same.
         */
        // The ENCLOSING seed, which is the run's for a top-level column and the parent BODY's
        // for a sequence inside a pack body. Read off `env.config.seed` instead, a pack naming
        // another pack seeded the inner body from the run — so it drew the same value on every
        // row while the parent's own draws moved, and a column of e-mail addresses came out
        // with one domain repeated behind varying tokens.
        let (column_seed, column_id) = stream.map_or((env.config.seed.as_str(), ""), |s| {
            (s.seed.as_str(), s.id.as_str())
        });
        let column_row = stream
            .filter(|s| s.one_row && count == 1)
            .map(|s| s.row_at(0));
        let body_seed = match column_row {
            Some(row) => format!("{column_seed}|{column_id}|{row}"),
            None => format!("{column_seed}|{column_id}"),
        };
        return pack_body_values(
            gen,
            body,
            count,
            prng,
            env,
            stream,
            &body_seed,
            column_row.is_some(),
            env.packs.needs_whole_column(path, locale),
        );
    }

    // A weighted pack is dealt from a deck of its own line counts, as written; a plain one from
    // a deck of equal weights, exactly as `<gen type="text">` without `percent=` is. A one-row
    // build is keyed by its own row — see `per_row::layout_draws`.
    let weights = entry
        .weights
        .clone()
        .unwrap_or_else(|| deck::equal_weights(entry.values.len()));
    per_row::exact_text_layout(&entry.values, &weights, count, stream, prng)
}

/// A pack generator's BODY, built for a column: one value per position.
///
/// The body is a run of its own, as long as the column that names the pack — a group's rows, for
/// a column inside one. Its `_total` and `_last` speak for the whole run, whatever part of it the
/// column covers.
#[allow(clippy::too_many_arguments)]
fn pack_body_values(
    gen: &Gen,
    body: &str,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&per_row::Stream>,
    body_seed: &str,
    one_row: bool,
    whole_column: bool,
) -> EngineResult<Vec<String>> {
    let run_total = match stream {
        Some(s) => s.total.unwrap_or(env.config.count.max(0) as usize),
        None => count,
    };
    pack_generator(
        body,
        count,
        prng,
        env,
        Some(gen),
        body_seed,
        one_row,
        whole_column,
        run_total,
    )
}

/// `<gen type="text" value="a,b,c"/>` — one of a written-down list.
///
/// There is no separate uniform path: no `percent=` simply means equal weights, and either way
/// the values are dealt from a deck — keyed by the column when the build has one, by a draw
/// otherwise (see [`per_row::layout_draws`]).
fn text(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    stream: Option<&per_row::Stream>,
) -> EngineResult<Vec<String>> {
    let list = split_text(gen.attr_or("value", ""));

    if gen.attr("order") == Some("sequential") {
        // `cycle` defaults to on: a list shorter than the run repeats rather
        // than running out. Only the literal "false" turns it off.
        let cycle = gen.attr("cycle") != Some("false");
        return (0..count)
            .map(|i| pick_sequential(&list, i, cycle))
            .collect();
    }

    let weights = deck::percent_weights(gen.attr("percent"), list.len())?;
    per_row::exact_text_layout(&list, &weights, count, stream, prng)
}

/// `value="a, b ,c"` — commas separate, and the space around one does not count.
pub fn split_text(value: &str) -> Vec<String> {
    value.split(',').map(|p| p.trim().to_string()).collect()
}

/// The `i`th element in declaration order, wrapping or stopping at the end.
///
/// Without `cycle`, a run longer than the list leaves the tail empty rather than
/// repeating — which is how a fixture of exactly N rows is written.
/// Row `i` of a list walked in order.
///
/// Running off the end with `cycle="false"` is an ERROR rather than a blank.
/// Silently emitting empty cells for the tail of a run is the failure this
/// project exists to prevent: the file looks the right length and its last
/// thousand rows say nothing.
/// Which of `size` positions row `i` reads, wrapping unless `cycle="false"`.
///
/// Split out of `pick_sequential` because a walked date range has positions
/// without having a list: its values are computed from an index, and only this
/// part applies.
pub(super) fn sequential_index(size: usize, i: usize, cycle: bool) -> EngineResult<usize> {
    if size == 0 {
        return Ok(0);
    }
    if !cycle && i >= size {
        return invalid(&format!(
            "order=\"sequential\" cycle=\"false\": the source has only {size} values, so row {} \
             has none — shorten count= or lengthen the source",
            i + 1
        ));
    }
    Ok(i % size)
}

pub(super) fn pick_sequential(list: &[String], i: usize, cycle: bool) -> EngineResult<String> {
    if list.is_empty() {
        return Ok(String::new());
    }
    Ok(list[sequential_index(list.len(), i, cycle)?].clone())
}

/// The values of ONE row when a fixed `repeat="N"` rides `order="sequential"`.
///
/// Element k of row r takes source index `r * N + k`: the walk carries on across
/// rows rather than restarting, which is what makes `repeat="1"` mean exactly
/// what `order="sequential"` alone has always meant. A row is still a function
/// of its own number, so this resolves the same way on every engine.
///
/// Only a FIXED repeat reaches here. A ranged one has no stride, and the
/// validator refuses it (`TDC254`) rather than inventing one.
pub(super) fn sequential_row(
    list: &[String],
    row: usize,
    n: usize,
    cycle: bool,
) -> EngineResult<Vec<String>> {
    let mut out = Vec::with_capacity(n);
    for k in 0..n {
        let at = row * n + k;
        // The bound is checked here rather than in `sequential_index`, because
        // with a repeat the number that ran out is a position in the walk and
        // not a row — and a message naming the wrong one sends a reader to the
        // wrong attribute.
        if !cycle && !list.is_empty() && at >= list.len() {
            return invalid(&format!(
                "order=\"sequential\" cycle=\"false\": the source has only {} values, so row {} \
                 runs out at element {} — shorten count=, shorten repeat=, or lengthen the source",
                list.len(),
                row + 1,
                k + 1
            ));
        }
        out.push(pick_sequential(list, at, true)?);
    }
    Ok(out)
}

// ── rendering ────────────────────────────────────────────────────────────────

fn emit(
    config: &Config,
    columns: &BTreeMap<String, Vec<Option<String>>>,
    pools: &BTreeMap<String, PoolTable>,
    lists: &row_pool::Lists,
    on_progress: crate::engine::Watch<'_>,
) -> EngineResult<String> {
    let fx = &config.fixtures;
    let each = Each {
        info: each_info(config)?,
        pools,
        lists,
    };
    let count = config.count.max(0) as usize;
    let mut out = String::new();

    emit_lines(&mut out, &fx.before, columns, 0, config, &each)?;
    // About one report per half-percent: cheap enough to leave on always.
    let report_every = (count / 200).max(1);
    for row in 0..count {
        if let Some(report) = on_progress {
            if row % report_every == 0 {
                report("render", row, count);
            }
        }
        // Before the row is written, not after: a row that fails its own
        // config's claim should not reach the file when the engine can still
        // help it.
        crate::sequence::assertions::check_row(
            &config.asserts,
            &|name, at| Ok(columns.get(name).and_then(|c| c.get(at).cloned()).flatten()),
            &|name, at| Ok(lists.at(name, at, &|n| cell_text(columns, n, at))),
            &|name| columns.contains_key(name),
            row,
        )?;
        emit_lines(&mut out, &fx.before_block, columns, row, config, &each)?;

        // Drop the suppressed lines first. A delimiter belongs between the lines
        // that survive, so deciding that up front is what keeps a separator off
        // the last one.
        let mut active: Vec<&Line> = Vec::new();
        for line in &config.block {
            // An each= line asks its if= of every element instead, with the element in scope,
            // and a <group> decides its own if= as a whole.
            let keep = match &line.if_expr {
                None => true,
                Some(_) if line.each.is_some() || line.items.is_some() => true,
                Some(expr) => condition_at(expr, columns, row, each.lists)?,
            };
            if keep {
                active.push(line);
            }
        }

        // The OUTPUT lines, not the <line> ELEMENTS. One `<line each="Items">`
        // produces as many output lines as the list has elements, and the three
        // per-line fixtures are documented as wrapping "the lines of a record" —
        // so they have to see what the reader sees. They used to see the
        // elements, and <delimiter_line> between the repetitions of an each= line
        // therefore did nothing at all: no comma between the members of an array,
        // in silence.
        let mut emitted: Vec<String> = Vec::new();
        for line in &active {
            emitted.extend(render_line(line, columns, row, config, &each)?);
        }
        for (i, text) in emitted.iter().enumerate() {
            emit_lines(&mut out, &fx.before_line, columns, row, config, &each)?;
            out.push_str(text);
            emit_lines(&mut out, &fx.after_line, columns, row, config, &each)?;
            if i + 1 < emitted.len() {
                emit_lines(&mut out, &fx.delimiter_line, columns, row, config, &each)?;
            }
        }

        emit_lines(&mut out, &fx.after_block, columns, row, config, &each)?;
        if row + 1 < count {
            emit_lines(&mut out, &fx.delimiter_block, columns, row, config, &each)?;
        }
    }

    emit_lines(
        &mut out,
        &fx.after,
        columns,
        count.saturating_sub(1),
        config,
        &each,
    )?;
    // Said at the end as well as along the way: a phase a watcher sees CLOSE is a
    // phase it can tell from a stall. The sweep above reports every half-percent
    // and so stops short.
    if let Some(report) = on_progress {
        report("render", count, count);
    }
    Ok(out)
}

fn emit_lines(
    to: &mut String,
    lines: &[Line],
    columns: &BTreeMap<String, Vec<Option<String>>>,
    row: usize,
    config: &Config,
    each: &Each<'_>,
) -> EngineResult<()> {
    for line in lines {
        // Its if= is read on the row the fixture stands beside: it used to be ignored in all
        // five, so a header the config said to leave out was printed anyway.
        if line.items.is_none() && line.each.is_none() {
            if let Some(expr) = &line.if_expr {
                if !condition_at(expr, columns, row, each.lists)? {
                    continue;
                }
            }
        }
        // A fixture line is one output line, and `render_line` hands back the LINES.
        for text in render_line(line, columns, row, config, each)? {
            to.push_str(&text);
        }
    }
    Ok(())
}

/// The repeating sequences, in the order the config DECLARES them.
///
/// A name that is not here is not a list, so `each=` on it walks nothing.
///
/// The order is the whole point, which is why this is a list and not a map. Lanes
/// are handed out by walking it, so a map sorted by name would give the first
/// lane to whichever sequence sorts first rather than to the one written first —
/// and the reference walks declaration order. That divergence shipped in 0.2.0
/// and produced different `_item_id` values in Rust than in every other
/// implementation for the same config.
pub(super) fn each_info(config: &Config) -> EngineResult<Vec<(String, repeat::Spec)>> {
    let mut result = Vec::new();
    for spec in &config.sequences {
        if let Some(repeat) = walked_repeat(spec)? {
            result.push((spec.name.clone(), repeat));
        }
    }
    Ok(result)
}

/// The list an `each=` walks in a sequence, or `None` when it holds none.
///
/// A sequence chosen by `if=` is one when any of its branches repeats: the separator is the first
/// such branch's, and the room its keys take is the longest branch's, whichever branch a row goes
/// to.
fn walked_repeat(spec: &SequenceSpec) -> EngineResult<Option<repeat::Spec>> {
    let Source::Branches(branches, _) = &spec.source else {
        return match spec.gen() {
            Some(gen) => repeat::parse(&gen.attrs),
            None => Ok(None),
        };
    };
    let mut found: Option<repeat::Spec> = None;
    for branch in branches {
        let Some(of) = repeat::parse(&branch.gen.attrs)? else {
            continue;
        };
        match &mut found {
            Some(first) => first.max = first.max.max(of.max),
            None => found = Some(of),
        }
    }
    Ok(found)
}

/// What an `each=` line can walk: the repeating sequences, the pools, and the per-row pools.
struct Each<'a> {
    info: Vec<(String, repeat::Spec)>,
    pools: &'a BTreeMap<String, PoolTable>,
    lists: &'a row_pool::Lists,
}

/// One line — or, with `each="NAME"`, one line per element of that list or pool record.
///
/// Returns the text with its newline already attached, because a line with
/// `each` may produce several and a list with nothing in it must produce NONE at
/// all: a customer with no orders leaves no blank row behind.
fn render_line(
    line: &Line,
    columns: &BTreeMap<String, Vec<Option<String>>>,
    row: usize,
    config: &Config,
    each: &Each<'_>,
) -> EngineResult<Vec<String>> {
    let lookup = RowLookup {
        columns,
        row,
        lists: Some(each.lists),
    };
    // A per-row pool walks THIS row's table. Its keys get a block of `max_members` per row, so
    // they stay unique over the run however many members each row drew — gaps where a row drew
    // fewer, exactly as a list's lane does.
    let pools = |name: &str, at: usize| -> Option<super::each::Walked<'_>> {
        if let Some(built) = each.lists.pool(name) {
            let table = built.tables.get(at)?.clone();
            return Some(super::each::Walked::Row(table, at * built.max_members));
        }
        each.pools.get(name).map(super::each::Walked::Run)
    };
    if line.items.is_some() {
        return super::each::render_group(
            line,
            row,
            config.inject.as_deref(),
            &each.info,
            &pools,
            &lookup,
        );
    }
    let list_name = line
        .each
        .as_deref()
        .map(str::trim)
        .filter(|n| !n.is_empty());
    if let Some(name) = list_name {
        return super::each::render(
            line,
            name,
            row,
            config.inject.as_deref(),
            &each.info,
            &pools,
            &lookup,
        );
    }
    let mut template = String::new();
    for part in &line.parts {
        let keep = match &part.if_expr {
            None => true,
            Some(expr) => condition_at(expr, columns, row, each.lists)?,
        };
        if keep {
            template.push_str(&part.text);
        }
    }
    let mut text = interpolate::apply(&template, config.inject.as_deref(), &lookup)?;
    text.push('\n');
    Ok(vec![text])
}

/// What a name resolves to on one row.
pub(super) struct RowLookup<'a> {
    pub columns: &'a BTreeMap<String, Vec<Option<String>>>,
    pub row: usize,
    /// `None` where only interpolation reads the view — a case body, a pack's output — which
    /// never asks for a list.
    pub lists: Option<&'a row_pool::Lists>,
}

/// The same view serves the expression layer, so `${{X}}` and `if="X"` can never
/// disagree about what a name means on a row.
impl evaluate::Scope for RowLookup<'_> {
    fn has(&self, name: &str) -> bool {
        Lookup::has(self, name)
    }

    fn value(&self, name: &str) -> String {
        Lookup::value(self, name)
    }

    fn list(&self, name: &str) -> Option<Vec<String>> {
        Lookup::list(self, name)
    }
}

impl Lookup for RowLookup<'_> {
    /// Whether the COLUMN exists — not whether this row has a value in it.
    ///
    /// The distinction carries the whole behaviour of an unresolved marker.
    /// `${{Gendre}}` names nothing, so it is left in the output where the first
    /// row makes the typo obvious. `${{Currency}}` on a row whose switch matched
    /// no key names a real column that simply has no value here, and that
    /// renders empty — a country with no entry in a currency table has no
    /// currency, and printing the marker would read as a broken config.
    fn has(&self, name: &str) -> bool {
        self.columns.contains_key(name)
    }

    fn value(&self, name: &str) -> String {
        self.columns
            .get(name)
            .and_then(|c| c.get(self.row))
            .and_then(|v| v.clone())
            .unwrap_or_default()
    }

    fn list(&self, name: &str) -> Option<Vec<String>> {
        self.lists?
            .at(name, self.row, &|n| cell_text(self.columns, n, self.row))
    }
}

#[cfg(test)]
mod deal_tests {
    use super::deal_across_blocks;

    /// The shapes, and the arrangement the reference makes of each. Measured, not derived by
    /// hand: a deal that is merely valid is a different product for everyone holding a seed.
    fn shapes() -> Vec<(Vec<&'static str>, Vec<usize>, Vec<Vec<&'static str>>)> {
        vec![
            (
                vec!["a", "a", "b", "b"],
                vec![2, 2],
                vec![vec!["a", "b"], vec!["a", "b"]],
            ),
            (
                vec!["a", "a", "a", "b"],
                vec![2, 2],
                vec![vec!["a", "a"], vec!["a", "b"]],
            ),
            (
                vec!["x", "x", "x", "y"],
                vec![1, 3],
                vec![vec!["x"], vec!["x", "x", "y"]],
            ),
            (
                vec!["a", "b", "a", "b"],
                vec![4],
                vec![vec!["a", "a", "b", "b"]],
            ),
            (
                vec!["p", "q", "r", "p", "q", "r", "p", "q", "r", "p", "q", "r"],
                vec![5, 4, 3],
                vec![
                    vec!["p", "p", "q", "q", "r"],
                    vec!["p", "q", "r", "r"],
                    vec!["p", "q", "r"],
                ],
            ),
            (vec![], vec![0], vec![vec![]]),
            (
                vec!["z", "z", "z"],
                vec![0, 3],
                vec![vec![], vec!["z", "z", "z"]],
            ),
        ]
    }

    fn deal(column: &[&str], sizes: &[usize]) -> Vec<Vec<String>> {
        let owned: Vec<String> = column.iter().map(|s| (*s).to_string()).collect();
        deal_across_blocks(&owned, sizes)
    }

    #[test]
    fn the_deal_is_the_arrangement_the_reference_makes() {
        for (column, sizes, want) in shapes() {
            let got = deal(&column, &sizes);
            let want: Vec<Vec<String>> = want
                .iter()
                .map(|b| b.iter().map(|s| (*s).to_string()).collect())
                .collect();
            assert_eq!(got, want, "column {column:?} over blocks {sizes:?}");
        }
    }

    #[test]
    fn every_block_gets_exactly_the_rows_it_has() {
        for (column, sizes, _) in shapes() {
            let got = deal(&column, &sizes);
            let lengths: Vec<usize> = got.iter().map(|b| b.len()).collect();
            assert_eq!(lengths, sizes, "column {column:?}");
        }
    }

    #[test]
    fn nothing_is_lost_and_nothing_is_invented() {
        for (column, sizes, _) in shapes() {
            let mut got: Vec<String> = deal(&column, &sizes).into_iter().flatten().collect();
            let mut want: Vec<String> = column.iter().map(|s| (*s).to_string()).collect();
            got.sort();
            want.sort();
            assert_eq!(got, want, "column {column:?} over blocks {sizes:?}");
        }
    }

    /// One `y` against three `x`s over two blocks: `y` is owed a quarter of a row in one and
    /// three quarters in the other, and gets a whole one. A value that rounds to nothing
    /// everywhere would otherwise be dropped.
    #[test]
    fn a_value_short_of_a_whole_share_still_lands_somewhere() {
        assert_eq!(
            deal(&["x", "x", "x", "y"], &[2, 2]),
            vec![
                vec!["x".to_string(), "x".to_string()],
                vec!["x".to_string(), "y".to_string()]
            ]
        );
    }

    /// Both values are owed half a row in each block; `a`'s claim on block 0 is walked first
    /// (equal remainders, value order), takes the block's one free slot, and `b`'s unit goes to
    /// block 1. Assigning per VALUE was tried twice and starved a block both times.
    #[test]
    fn leftover_units_are_handed_out_globally_strongest_claim_first() {
        assert_eq!(
            deal(&["a", "a", "b", "b"], &[1, 3]),
            vec![
                vec!["a".to_string()],
                vec!["a".to_string(), "b".to_string(), "b".to_string()]
            ]
        );
    }

    /// Five values × 5 over blocks [13, 12] — the shape an ODD count cuts. A per-value deal
    /// dumped the fifth value [1, 4] and "count 25" was refused saying "at most 24"; the
    /// global walk lands every value [3, 2] or [2, 3].
    #[test]
    fn unequal_blocks_do_not_starve_the_last_value() {
        let column: Vec<&str> = (0..25)
            .map(|i| ["v0", "v1", "v2", "v3", "v4"][i % 5])
            .collect();
        let dealt = deal(&column, &[13, 12]);
        for v in ["v0", "v1", "v2", "v3", "v4"] {
            let a = dealt[0].iter().filter(|x| x.as_str() == v).count();
            let b = dealt[1].iter().filter(|x| x.as_str() == v).count();
            assert_eq!(a + b, 5, "{v}");
            assert_eq!(a.abs_diff(b), 1, "{v}");
        }
    }
}
