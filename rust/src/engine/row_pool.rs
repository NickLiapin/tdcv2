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

use std::cell::RefCell;
use std::collections::BTreeMap;
use std::rc::Rc;

use super::memory;
use super::{EngineError, EngineResult};
use crate::generators::repeat;
use crate::model::{Config, RowPoolSpec, Source};
use crate::packs::DataPacks;
use crate::sequence::pool::{self, PoolTable};
use crate::sequence::row_pool;

/// The row's own columns laid over a member build: the row's one value on every member.
///
/// A date keeps its instant beside its text, so a member measuring from the row's date measures
/// from the value and not from whatever format the row printed it in.
#[derive(Default)]
pub(super) struct Outer {
    pub columns: BTreeMap<String, Vec<Option<String>>>,
    pub instants: BTreeMap<String, Vec<Option<i64>>>,
}

/// What the builder needs from the engine to build one row's table.
pub(super) struct Reach<'r> {
    pub packs: &'r DataPacks,
    pub now_millis: i64,
    pub base_dir: Option<&'r str>,
    /// The run's own seed: the pool's seeds are derived from it.
    pub seed: &'r str,
}

/// Row by row access to one per-row pool.
///
/// Owns everything it builds from — the body as a config of its own, the run-wide pools a member
/// may draw from — so a streaming column can hold it without borrowing the run.
pub(super) struct Access {
    spec: RowPoolSpec,
    /// The pool body as a config; only its count and seed change from row to row.
    body: RefCell<Config>,
    tables: BTreeMap<String, PoolTable>,
    /// The row's columns a member may read: every one declared above the pool, builtins aside —
    /// a member has its own, and `_count` inside the pool is the member's place.
    above: Vec<String>,
    /// The most members any row can have — the stride of `_item_id` in an `each` over the pool.
    pub max_members: usize,
    /// The fields the row reads, `Lines.<field>`, known before any row is built.
    pub fields: Vec<String>,
    last: RefCell<Option<(usize, Rc<PoolTable>)>>,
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
        Self {
            body: RefCell::new(memory::pool_config(run, &spec.pool)),
            max_members: row_pool::max_members(spec, &run.sequences),
            fields: row_pool::fields_of(spec, &tables),
            spec: spec.clone(),
            tables,
            above: above.into_iter().filter(|n| !n.starts_with('_')).collect(),
            last: RefCell::new(None),
        }
    }

    pub fn name(&self) -> &str {
        &self.spec.pool.name
    }

    /// Row `row`'s table.
    ///
    /// `cell` reads the row's own columns; `instant` the instant a date column kept on that row
    /// — `None` for a column that keeps none, which the streaming engines never do.
    pub fn table_at(
        &self,
        row: usize,
        reach: &Reach<'_>,
        cell: &dyn Fn(&str) -> EngineResult<Option<String>>,
        instant: &dyn Fn(&str) -> Option<Option<i64>>,
    ) -> EngineResult<Rc<PoolTable>> {
        if let Some((seen, table)) = self.last.borrow().as_ref() {
            if *seen == row {
                return Ok(table.clone());
            }
        }
        let name = self.name();
        // The size first: a count column's refusal names the row before anything is built.
        let failed: RefCell<Option<EngineError>> = RefCell::new(None);
        let read = |column: &str| -> Option<String> {
            cell(column).unwrap_or_else(|e| {
                failed.borrow_mut().get_or_insert(e);
                None
            })
        };
        let size = row_pool::size_of_row(&self.spec, reach.seed, row, &read);
        if let Some(e) = failed.borrow_mut().take() {
            return Err(e);
        }
        let size = size.map_err(EngineError::Invalid)?;

        let mut outer = Outer::default();
        if size > 0 {
            for column in &self.above {
                let value = cell(column)?;
                if let Some(kept) = instant(column) {
                    outer.instants.insert(column.clone(), vec![kept; size]);
                }
                outer.columns.insert(column.clone(), vec![value; size]);
            }
        }

        let built = {
            let mut body = self.body.borrow_mut();
            body.count = size as i32;
            body.seed = row_pool::row_seed(reach.seed, name, row);
            memory::build_pool_table(
                &body,
                reach.packs,
                reach.now_millis,
                reach.base_dir,
                &self.spec.pool,
                &self.tables,
                Some(&outer),
            )
        };
        let table = match built {
            Ok(table) => Rc::new(table),
            // The one refusal a member build has that is about THIS row: more different
            // members asked for than the catalogue holds. Said with the pool and the row.
            Err(e) if pool::is_uniq_shortfall(e.message()) => {
                return Err(EngineError::Invalid(row_pool::on_row(
                    name,
                    row,
                    e.message(),
                )));
            }
            Err(e) => return Err(e),
        };
        *self.last.borrow_mut() = Some((row, table.clone()));
        Ok(table)
    }
}

/// One per-row pool, built for every row of an in-memory run.
pub struct Built {
    pub name: String,
    pub tables: Vec<Rc<PoolTable>>,
    pub max_members: usize,
    pub fields: Vec<String>,
}

/// Which columns are lists, and where a row's elements come from.
///
/// A `repeat=` column splits its own cell on its separator — an element holding the separator
/// is two elements here, as it always was in a printed list. A per-row pool's field hands over
/// the members' values exactly.
#[derive(Clone, Default)]
pub struct Lists {
    separators: BTreeMap<String, String>,
    pools: BTreeMap<String, Rc<Built>>,
}

impl Lists {
    /// The `repeat=` columns of `config`. A reference to a pool with `repeat=` is left out: it
    /// publishes the member's fields, never a cell of its own to split.
    pub fn of(config: &Config) -> Self {
        let mut separators = BTreeMap::new();
        for spec in &config.sequences {
            let Source::Gen(gen) = &spec.source else {
                continue;
            };
            if gen.gen_type == "pool" {
                continue;
            }
            if let Ok(Some(spec_repeat)) = repeat::parse(&gen.attrs) {
                separators.insert(spec.name.clone(), spec_repeat.separator);
            }
        }
        Self {
            separators,
            pools: BTreeMap::new(),
        }
    }

    pub fn add(&mut self, built: Rc<Built>) {
        self.pools.insert(built.name.clone(), built);
    }

    /// The per-row pool of that name, built.
    pub fn pool(&self, name: &str) -> Option<&Rc<Built>> {
        self.pools.get(name)
    }

    /// Row `row`'s elements of `name`, or `None` when it is not a list.
    ///
    /// `cell` answers a repeat column's text on the row, `None` only when no such column exists.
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
        let separator = self.separators.get(name)?;
        Some(split_cell(&cell(name)?, separator))
    }

    /// The separator of a `repeat=` column — for the streaming engine, which reads the cell
    /// itself.
    pub fn separator(&self, name: &str) -> Option<&str> {
        self.separators.get(name).map(String::as_str)
    }
}

/// A list cell's elements. An empty cell is an EMPTY list, not a list holding one blank.
pub fn split_cell(text: &str, separator: &str) -> Vec<String> {
    if text.is_empty() {
        return Vec::new();
    }
    if separator.is_empty() {
        return vec![text.to_string()];
    }
    text.split(separator).map(str::to_string).collect()
}

/// The in-memory engine's per-row pool: every row's table built in row order, and the columns
/// the row reads it by.
pub(super) fn register(
    spec: &RowPoolSpec,
    env: &memory::Env,
    columns: &mut BTreeMap<String, Vec<Option<String>>>,
    instants: &BTreeMap<String, Vec<Option<i64>>>,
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
    let mut built: Vec<Rc<PoolTable>> = Vec::with_capacity(count);
    for row in 0..count {
        let read = |name: &str| -> EngineResult<Option<String>> {
            Ok(columns
                .get(name)
                .and_then(|c| c.get(row).cloned())
                .flatten())
        };
        let kept = |name: &str| -> Option<Option<i64>> {
            instants.get(name).map(|c| c.get(row).copied().flatten())
        };
        built.push(access.table_at(row, &reach, &read, &kept)?);
    }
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
    Ok(Rc::new(Built {
        name,
        tables: built,
        max_members: access.max_members,
        fields: access.fields.clone(),
    }))
}
