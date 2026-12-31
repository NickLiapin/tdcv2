//! The engines' half of `<pool per="row">`: one table per row, and the columns the row reads it
//! by.
//!
//! A row's table is built by the in-memory builder — the one a run-wide pool is built by — with
//! that row's size and a seed keyed by the row (see `sequence::row_pool`). The in-memory engine
//! builds every row's table in row order; the streaming engines build the one a row asks for and
//! keep only the last, because a row reads its pool's fields several times and building it once
//! is the difference between one build per row and one per read.
//!
//! The row reads its pool as:
//!
//! * `Lines.<field>` — the members' values joined with a comma, as a `repeat=` cell is, and
//!   beside the text the exact elements, so a member value holding a comma stays one element to
//!   the list functions and to a Parquet list;
//! * `Lines._length` — how many members it has;
//! * `each="Lines"` — one line per member of THIS row.
//!
//! ── Group pools ──────────────────────────────────────────────────────────────
//!
//! `<pool per="Day">` and `<pool renew="…">` build one table for a GROUP of rows and hand the
//! same table to each row in it: the doctors on duty on a given day, the stock on the shelf until
//! the next delivery. Everything above goes through [`Access::table_at`], so a group pool is that
//! access with a different answer to "which table": the table of the row's group.
//!
//! ```text
//!   per="Day"     the row's Day. Rows with the same Day share a table wherever they are in the
//!                 run, so the table is keyed by the value itself: `<seed>#pool:<Name>#=<value>`.
//!                 A blank Day is no group: the row reads nothing from the pool.
//!   renew="cond"  the last row at or above this one where `cond` holds; row 1 always starts a
//!                 group. Keyed by that row: `<seed>#pool:<Name>#<row>`, counted from 1 — the
//!                 seed a per-row pool would use for the group's first row.
//! ```
//!
//! The group of row r under `renew=` is found by walking back from r to the row that started
//! it. Walking forward, which every engine does, that is one evaluation of the condition per
//! row, because the previous row's answer is kept; a reader starting in the middle of a group
//! walks back once. The groups are the ones a pass storing every boundary would find, without
//! the pass and without the list.
//!
//! A row also reads `Name._renewed`: whether its group differs from the row before it's. And a
//! `<gen type="pool">` below the pool takes one member of the row's group table.

use std::cell::{Cell, RefCell};
use std::collections::{BTreeMap, BTreeSet};
use std::rc::Rc;

use super::built_columns::BuiltColumns;
use super::memory;
use super::{EngineError, EngineResult};
use crate::date::kept;
use crate::generators::date_offset::{Instant, NO_DATE};
use crate::model::{Config, GroupLifetime, RowPoolSpec};
use crate::packs::DataPacks;
use crate::sequence::instants::PoolDates;
use crate::sequence::list_items::Cuts;
use crate::sequence::pool::{self, PoolTable};
use crate::sequence::row_pool;

/// The row's own columns laid over a member build: the row's one value on every member.
///
/// A date keeps its instant beside its text, so a member measuring from the row's date measures
/// from the value and not from whatever format the row printed it in. A list keeps its elements,
/// so a member that counts them counts the row's list and not one piece of text.
#[derive(Default)]
pub(super) struct Outer {
    pub columns: BTreeMap<String, Vec<Option<String>>>,
    /// Only of the columns a member measures a date from.
    pub instants: BTreeMap<String, Vec<Instant>>,
    pub lists: BTreeMap<String, Vec<String>>,
}

/// What the builder needs from the engine to build one row's table.
pub(super) struct Reach<'r> {
    pub packs: &'r DataPacks,
    pub now_millis: i64,
    pub base_dir: Option<&'r str>,
    /// The run's own seed: the pool's seeds are derived from it.
    pub seed: &'r str,
}

/// The run's columns as a pool reads them: on any row, not only the one asking.
///
/// A per-row pool reads its own row alone. A group pool reads the row its group started on — the
/// members of a `renew=` group read that row's columns, its size may be a column there — and walks
/// back over earlier rows to find it, asking the condition of each.
pub(super) trait Rows {
    /// Is there a column by this name?
    fn has(&self, name: &str) -> bool;
    /// A column's value on `row`; `None` for a blank cell or no such column.
    fn cell(&self, name: &str, row: usize) -> EngineResult<Option<String>>;
    /// The date behind a column's text on `row` (see `sequence::instants`).
    fn instant(&self, name: &str, row: usize) -> EngineResult<Instant>;
    /// The elements a column that can hold a list has on `row` — `None` for any other column.
    fn list(&self, name: &str, row: usize) -> EngineResult<Option<Vec<String>>>;
    /// A `renew=` condition, asked of `row` as an `if=` is.
    fn holds(&self, condition: &str, row: usize) -> EngineResult<bool>;
}

/// Which table a row reads.
#[derive(Clone, PartialEq, Eq)]
enum Key {
    /// A per-row pool's: the row's own (from 0).
    Row(usize),
    /// A `per="Day"` pool's: the day, and the date a member measures from, when one does. Two
    /// branches of Day may print one text for two dates (`DD/MM/YYYY` and `MM/DD/YYYY`), and
    /// each row measures from its own.
    Value(String, Instant),
    /// A `renew=` pool's: the row its group started on (from 0).
    Start(usize),
}

/// A row's table of no members — a row with no group, or a group whose size came out zero.
fn empty(name: &str) -> PoolTable {
    PoolTable {
        name: name.to_string(),
        count: 0,
        ..PoolTable::default()
    }
}

/// Row by row access to one pool with a lifetime: per row, or per group of rows.
///
/// Owns everything it builds from — the body as a config of its own, the run-wide pools a member
/// may draw from — so a streaming column can hold it without borrowing the run.
pub(super) struct Access {
    spec: RowPoolSpec,
    /// The pool body as a config; only its count and seed change from row to row.
    body: RefCell<Config>,
    tables: BTreeMap<String, PoolTable>,
    /// The row's columns a member may read: every one declared above the pool, builtins aside —
    /// a member has its own, and `_count` inside the pool is the member's place. What a column
    /// drew is kept among them for a member whose `parent=` asks (`drawn_values`). Under
    /// `per="Day"`, Day alone.
    above: Vec<String>,
    /// The most members any row can have — the stride of `_item_id` in an `each` over the pool.
    pub max_members: usize,
    /// The fields the row reads, `Lines.<field>`, known before any row is built.
    pub fields: Vec<String>,
    /// The fields that can hold a list on ONE member; every field is a list over all of them.
    pub list_fields: BTreeSet<String>,
    /// The dates the members and the rows measure from in each other.
    pub dates: PoolDates,
    /// The last table built and whose it was. A row reads its pool's fields several times, and
    /// the rows of one group follow each other — so one build serves them all.
    last: RefCell<Option<(Key, Rc<PoolTable>)>>,
    /// `renew=`: the last row asked and the row its group started on, so a forward walk asks
    /// the condition once per row.
    walked: Cell<Option<(usize, usize)>>,
    /// `per=`: the last row's date, which every field of the row asks about.
    dated: Cell<Option<(usize, Instant)>>,
}

impl std::fmt::Debug for Access {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Access")
            .field("pool", &self.spec.pool.name)
            .field("fields", &self.fields)
            .finish()
    }
}

impl Access {
    /// `run` is the config the pool stands in, `above` the names already published when it is
    /// reached.
    pub fn new(
        spec: &RowPoolSpec,
        run: &Config,
        tables: BTreeMap<String, PoolTable>,
        above: Vec<String>,
    ) -> Self {
        let above: Vec<String> = above.into_iter().filter(|n| !n.starts_with('_')).collect();
        // A per-Day pool's members see the day and nothing else of the row: the rows of the group
        // differ in every other column, and the table is the group's, not one row's. That includes
        // what the day drew and the time it does not print.
        let above = match &spec.lifetime {
            Some(GroupLifetime::Per(column)) => above.into_iter().filter(|n| n == column).collect(),
            _ => above,
        };
        Self {
            body: RefCell::new(memory::pool_config(run, &spec.pool)),
            max_members: row_pool::max_members(spec, &run.sequences),
            fields: row_pool::fields_of(spec, &tables),
            list_fields: row_pool::list_fields_of(spec, &tables),
            dates: PoolDates::of_row_pool(spec, run),
            spec: spec.clone(),
            tables,
            above,
            last: RefCell::new(None),
            walked: Cell::new(None),
            dated: Cell::new(None),
        }
    }

    pub fn name(&self) -> &str {
        &self.spec.pool.name
    }

    /// Shared by a group of rows (`per="Day"`, `renew=`) rather than built per row. Such a pool
    /// has one table for every row of the group, so a `<gen type="pool">` may draw one member
    /// from it, and it publishes `Name._renewed`.
    pub fn is_group(&self) -> bool {
        self.spec.lifetime.is_some()
    }

    /// `renew=`: the row the group of `row` started on (from 0) — the last row at or above it
    /// where the condition holds, row 0 always being one.
    fn start_of(&self, row: usize, condition: &str, rows: &dyn Rows) -> EngineResult<usize> {
        let holds = |r: usize| -> EngineResult<bool> { Ok(r == 0 || rows.holds(condition, r)?) };
        let start = match self.walked.get() {
            Some((seen, start)) if seen == row => return Ok(start),
            // The row after the last one asked: its group is that one's, unless it starts one.
            Some((seen, start)) if seen + 1 == row => {
                if holds(row)? {
                    row
                } else {
                    start
                }
            }
            _ => {
                let mut start = row;
                while !holds(start)? {
                    start -= 1;
                }
                start
            }
        };
        self.walked.set(Some((row, start)));
        Ok(start)
    }

    /// Which table `row` reads, or `None` for a row with no group (a blank key under `per=`).
    fn key_at(&self, row: usize, rows: &dyn Rows) -> EngineResult<Option<Key>> {
        Ok(match &self.spec.lifetime {
            None => Some(Key::Row(row)),
            Some(GroupLifetime::Per(column)) => {
                match rows.cell(column, row)?.filter(|value| !value.is_empty()) {
                    None => None,
                    Some(value) => {
                        let date = self.printed_date(column, row, &value, rows)?;
                        Some(Key::Value(value, date))
                    }
                }
            }
            Some(GroupLifetime::Renew(condition)) => {
                Some(Key::Start(self.start_of(row, condition, rows)?))
            }
        })
    }

    /// The date a member measures from: the one the row's Day prints, and nothing it does not.
    ///
    /// The rows of a day share a table because they print the same Day, and each may have drawn a
    /// time of its own that the cell does not show.
    fn printed_date(
        &self,
        column: &str,
        row: usize,
        text: &str,
        rows: &dyn Rows,
    ) -> EngineResult<Instant> {
        if !self.dates.measured.contains(column) {
            return Ok(None);
        }
        if let Some((seen, date)) = self.dated.get() {
            if seen == row {
                return Ok(date);
            }
        }
        let date = match rows.instant(column, row)? {
            Some(drawn) if drawn != NO_DATE => Some(kept::as_printed(drawn).ok_or_else(|| {
                EngineError::Invalid(format!(
                    "pool \"{}\" on row {}: \"{text}\" in column \"{column}\" does not print a \
                     whole date, and every row that prints the same {column} shares this table. \
                     Print the year in four digits, the month and the day: format=\"YYYY-MM-DD\".",
                    self.name(),
                    row + 1,
                ))
            })?),
            none => none,
        };
        self.dated.set(Some((row, date)));
        Ok(date)
    }

    /// Whether `row` starts a new group: its group differs from the row before it's, or it is
    /// row 0 with a group. False for a per-row pool, which has no groups.
    ///
    /// Under `renew=` asked of the row itself, not by comparing two keys: that would walk back
    /// to the previous row's group start and spoil the forward walk [`Access::start_of`] keeps.
    pub fn renewed_at(&self, row: usize, rows: &dyn Rows) -> EngineResult<bool> {
        match &self.spec.lifetime {
            None => Ok(false),
            Some(GroupLifetime::Renew(condition)) => Ok(row == 0 || rows.holds(condition, row)?),
            Some(GroupLifetime::Per(_)) => {
                let before = match row {
                    0 => None,
                    _ => self.key_at(row - 1, rows)?,
                };
                let key = self.key_at(row, rows)?;
                Ok(key.is_some() && key != before)
            }
        }
    }

    /// Row `row`'s table: its own for a per-row pool, its group's for a group pool.
    pub fn table_at(
        &self,
        row: usize,
        reach: &Reach<'_>,
        rows: &dyn Rows,
    ) -> EngineResult<Rc<PoolTable>> {
        let Some(key) = self.key_at(row, rows)? else {
            return Ok(Rc::new(empty(self.name())));
        };
        if let Some((seen, table)) = self.last.borrow().as_ref() {
            if *seen == key {
                return Ok(table.clone());
            }
        }
        let name = self.name();
        // The row the members read: the row itself, the group's first row under renew=, any row
        // of the day under per= (they all hold the same day).
        let (read_row, seed) = match &key {
            Key::Row(row) => (*row, row_pool::row_seed(reach.seed, name, *row)),
            Key::Value(value, _) => (row, row_pool::value_seed(reach.seed, name, value)),
            Key::Start(start) => (*start, row_pool::row_seed(reach.seed, name, *start)),
        };

        // The size first: a count column's refusal names the row before anything is built.
        let failed: RefCell<Option<EngineError>> = RefCell::new(None);
        let read = |column: &str| -> Option<String> {
            rows.cell(column, read_row).unwrap_or_else(|e| {
                failed.borrow_mut().get_or_insert(e);
                None
            })
        };
        let size = match &key {
            Key::Row(row) => row_pool::size_of_row(&self.spec, reach.seed, *row, &read),
            _ => row_pool::size_of_group(&self.spec, &seed, read_row, &read),
        };
        if let Some(e) = failed.borrow_mut().take() {
            return Err(e);
        }
        let size = size.map_err(EngineError::Invalid)?;

        let mut outer = Outer::default();
        if size > 0 {
            for column in &self.above {
                let value = rows.cell(column, read_row)?;
                if self.dates.measured.contains(column) {
                    let instant = match &key {
                        Key::Value(_, date) => *date,
                        _ => rows.instant(column, read_row)?,
                    };
                    outer.instants.insert(column.clone(), vec![instant; size]);
                }
                if let Some(items) = rows.list(column, read_row)? {
                    outer.lists.insert(column.clone(), items);
                }
                outer.columns.insert(column.clone(), vec![value; size]);
            }
        }

        let built = {
            let mut body = self.body.borrow_mut();
            body.count = size as i32;
            body.seed = seed;
            memory::build_pool_table(
                &body,
                reach.packs,
                reach.now_millis,
                reach.base_dir,
                &self.spec.pool,
                &self.tables,
                Some(&outer),
                &self.dates,
                Some(self.max_members),
            )
        };
        let table = match built {
            Ok(table) => Rc::new(table),
            // The one refusal a member build has that is about THIS row: more different
            // members asked for than the catalogue holds. Said with the pool and the row.
            Err(e) if pool::is_uniq_shortfall(e.message()) => {
                return Err(EngineError::Invalid(row_pool::on_row(
                    name,
                    read_row,
                    e.message(),
                )));
            }
            Err(e) => return Err(e),
        };
        *self.last.borrow_mut() = Some((key, table.clone()));
        Ok(table)
    }
}

/// One per-row pool, built for every row of an in-memory run.
pub struct Built {
    pub name: String,
    /// Row by row; the rows of one group share their table.
    pub tables: Vec<Rc<PoolTable>>,
    pub max_members: usize,
    pub fields: Vec<String>,
    /// The fields that can hold a list on one member — see [`Access::list_fields`].
    pub list_fields: BTreeSet<String>,
    /// Shared by a group of rows — see [`Access::is_group`].
    pub group: bool,
    /// The fields the rows measure a date from.
    pub measured: BTreeSet<String>,
}

/// Which columns can hold a list, and where a row's elements come from: the cuts of its own
/// cells (see `sequence::list_items`), or — for a per-row pool's field — the members' values
/// exactly.
#[derive(Clone, Default)]
pub struct Lists {
    cuts: BTreeMap<String, Cuts>,
    pools: BTreeMap<String, Rc<Built>>,
}

impl Lists {
    pub fn add(&mut self, built: Rc<Built>) {
        self.pools.insert(built.name.clone(), built);
    }

    /// Keep where a finished column is cut.
    pub fn put(&mut self, name: &str, cuts: Cuts) {
        self.cuts.insert(name.to_string(), cuts);
    }

    /// Where a column is cut, `None` for one that never holds a list.
    pub fn cuts(&self, name: &str) -> Option<&Cuts> {
        self.cuts.get(name)
    }

    /// Where every column that can hold a list is cut.
    pub(super) fn every_cut(&self) -> BTreeMap<String, Cuts> {
        self.cuts.clone()
    }

    /// The per-row pool of that name, built.
    pub fn pool(&self, name: &str) -> Option<&Rc<Built>> {
        self.pools.get(name)
    }

    /// Row `row`'s elements of `name`, or `None` when it is not a list.
    ///
    /// `cell` answers a column's text on the row, `None` only when no such column exists.
    pub fn at(
        &self,
        name: &str,
        row: usize,
        cell: &dyn Fn(&str) -> Option<String>,
    ) -> Option<Vec<String>> {
        if let Some((pool, field)) = name.split_once('.') {
            if let Some(built) = self.pools.get(pool) {
                if built.fields.iter().any(|f| f == field) {
                    return Some(
                        built
                            .tables
                            .get(row)
                            .and_then(|t| t.columns.get(field).cloned())
                            .unwrap_or_default(),
                    );
                }
            }
        }
        let cuts = self.cuts.get(name)?;
        Some(cuts.items(row, Some(&cell(name)?)))
    }
}

/// The in-memory engine's per-row pool: every row's table built in row order, and the columns
/// the row reads it by.
pub(super) fn register(
    spec: &RowPoolSpec,
    env: &memory::Env,
    columns: &mut BuiltColumns,
    tables: &BTreeMap<String, PoolTable>,
    count: usize,
) -> EngineResult<Rc<Built>> {
    let above: Vec<String> = columns.keys().cloned().collect();
    let access = Access::new(spec, env.config, tables.clone(), above);
    let reach = Reach {
        packs: env.packs,
        now_millis: env.now_millis,
        base_dir: env.base_dir,
        seed: &env.config.seed,
    };
    let (built, renewed) = {
        let rows = Materialized { env, columns };
        let mut built: Vec<Rc<PoolTable>> = Vec::with_capacity(count);
        for row in 0..count {
            built.push(access.table_at(row, &reach, &rows)?);
        }
        let mut renewed: Vec<Option<String>> = Vec::new();
        if access.is_group() {
            for row in 0..count {
                renewed.push(Some(access.renewed_at(row, &rows)?.to_string()));
            }
        }
        (built, renewed)
    };
    let name = spec.pool.name.clone();
    for field in &access.fields {
        let joined: Vec<Option<String>> = built
            .iter()
            .map(|t| {
                Some(
                    t.columns
                        .get(field)
                        .map(|c| c.join(","))
                        .unwrap_or_default(),
                )
            })
            .collect();
        columns.insert(format!("{name}.{field}"), joined);
    }
    columns.insert(
        format!("{name}._length"),
        built.iter().map(|t| Some(t.count.to_string())).collect(),
    );
    if access.is_group() {
        columns.insert(format!("{name}._renewed"), renewed);
    }
    Ok(Rc::new(Built {
        name,
        tables: built,
        max_members: access.max_members,
        fields: access.fields.clone(),
        list_fields: access.list_fields.clone(),
        group: access.is_group(),
        measured: access.dates.kept.clone(),
    }))
}

/// The in-memory engine's columns, as a pool reads them: every row already built.
struct Materialized<'r, 'e> {
    env: &'r memory::Env<'e>,
    columns: &'r BTreeMap<String, Vec<Option<String>>>,
}

impl Rows for Materialized<'_, '_> {
    fn has(&self, name: &str) -> bool {
        self.columns.contains_key(name)
    }

    fn cell(&self, name: &str, row: usize) -> EngineResult<Option<String>> {
        Ok(self
            .columns
            .get(name)
            .and_then(|c| c.get(row).cloned())
            .flatten())
    }

    fn instant(&self, name: &str, row: usize) -> EngineResult<Instant> {
        Ok(self.env.instant_at(name, row))
    }

    fn list(&self, name: &str, row: usize) -> EngineResult<Option<Vec<String>>> {
        Ok(self.env.items_at(name, self.columns, row))
    }

    fn holds(&self, condition: &str, row: usize) -> EngineResult<bool> {
        self.env.holds_at(condition, self.columns, row)
    }
}
