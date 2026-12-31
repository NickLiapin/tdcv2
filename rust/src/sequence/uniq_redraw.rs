//! Making records unique by drawing cells again.
//!
//! A list holds shares, so a `uniq` may only move its values between rows. A number, a date or a
//! pattern holds none: any other draw is as good (`Firmness::Drawn`). Moved like the rest, such a
//! column made whole groups impossible: 60 rows of `1..40` beside three words have 120 records to
//! choose from, but a number that came up four times has only three words to stand beside, and the
//! run was refused.
//!
//! So a row whose record an earlier row holds draws its free cells again, on streams of its own,
//! until the record is new. No other row changes. That leaves two kinds of rows:
//!
//!   - **A row with no free cell** trades its values with other rows
//!     ([`uniq_blocks`](super::uniq_blocks)).
//!   - **A row that finds nothing new in a thousand draws.** Then nearly every record there is has
//!     been taken, and luck will not find the few that are left. The free columns are dealt evenly
//!     over all the values they can have, which leaves the arrangement the most room there is.

use std::borrow::Borrow;
use std::collections::{HashMap, HashSet};

use super::distinct_repair::{ATTEMPTS, FUSE};
use super::settled_cells::Drawn;
use super::uniq_blocks::{record_key, UniqBlocks};
use crate::engine::held_elements::HeldKey;
use crate::engine::EngineResult;

/// One part of what a cell keeps when it is drawn again.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub enum KeptPart {
    Text(String),
    /// The case or the length it was dealt, and what each of its elements was.
    Dealt(Option<usize>, Option<Vec<HeldKey>>),
}

/// What a cell keeps when it is drawn again: cells alike in it have the same choice.
#[derive(Clone, Debug, Default, PartialEq, Eq, Hash)]
pub struct Kept {
    pub cases: Vec<Option<usize>>,
    pub parts: Vec<KeptPart>,
}

impl Kept {
    /// For a cell that has no parts to tell apart.
    pub fn whole(cell: KeptPart) -> Self {
        Self {
            cases: Vec::new(),
            parts: vec![cell],
        }
    }
}

/// The cells of a group or of a record, by member and by place among its rows.
pub trait UniqCells {
    fn at(&self, member: usize, k: usize) -> EngineResult<String>;
    /// May this cell be drawn again?
    fn free(&self, member: usize, k: usize) -> EngineResult<bool>;
    /// What the cell was dealt and keeps when it is drawn again: its case, a length, a word beside
    /// it.
    fn kept(&self, member: usize, k: usize) -> EngineResult<Kept>;
    /// The cell drawn again; `None` when the draw left it blank.
    fn redraw(&self, member: usize, k: usize, attempt: usize) -> EngineResult<Option<Drawn>>;
}

/// The draw a cell comes from.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Origin {
    /// The place it was made for.
    pub k: usize,
    /// 0 for the first draw.
    pub attempt: usize,
}

#[derive(Debug, Default)]
pub struct Redraws {
    /// The attempt each row drawn again was settled by.
    pub drawn: HashMap<usize, usize>,
    /// The rows that still repeat.
    pub left: Vec<usize>,
    /// Did a row with a free cell find no new record?
    pub tight: bool,
}

/// Draw the free cells of each `repeated` row again until its record is new; none may be `taken`.
pub fn redraw_repeats(
    repeated: &[usize],
    width: usize,
    cells: &dyn UniqCells,
    // Asked only when some cell is free: on a long run it reads every record first.
    mut taken: impl FnMut(&str) -> EngineResult<bool>,
) -> EngineResult<Redraws> {
    let mut out = Redraws::default();
    let mut placed: HashSet<String> = HashSet::new();
    for &k in repeated {
        let free = match out.tight {
            true => Vec::new(),
            false => free_members(width, cells, k)?,
        };
        if free.is_empty() {
            out.left.push(k);
            continue;
        }
        let mut record = Vec::with_capacity(width);
        for m in 0..width {
            record.push(cells.at(m, k)?);
        }
        let known = |key: &str| Ok(placed.contains(key) || taken(key)?);
        match first_new(k, &mut record, &free, cells, known)? {
            Some(attempt) => {
                out.drawn.insert(k, attempt);
                placed.insert(record_key(&record));
            }
            None => {
                out.tight = true;
                out.left.push(k);
            }
        }
    }
    Ok(out)
}

fn free_members(width: usize, cells: &dyn UniqCells, k: usize) -> EngineResult<Vec<usize>> {
    let mut free = Vec::new();
    for m in 0..width {
        if cells.free(m, k)? {
            free.push(m);
        }
    }
    Ok(free)
}

/// The first attempt that gives the row a new record, which `record` then holds.
fn first_new(
    k: usize,
    record: &mut [String],
    free: &[usize],
    cells: &dyn UniqCells,
    mut known: impl FnMut(&str) -> EngineResult<bool>,
) -> EngineResult<Option<usize>> {
    let mut tried = 0;
    'attempts: for attempt in 1..=ATTEMPTS {
        for &m in free {
            match cells.redraw(m, k, attempt)? {
                Some(again) => record[m] = again.value,
                None => continue 'attempts,
            }
        }
        if !known(&record_key(record))? {
            return Ok(Some(attempt));
        }
        tried += 1;
        if tried == FUSE {
            break;
        }
    }
    Ok(None)
}

/// The cell of row `k` as it was drawn again; `None` for a cell that stayed.
pub fn redrawn_cell_at(
    cells: &dyn UniqCells,
    m: usize,
    drawn: &HashMap<usize, usize>,
    k: usize,
) -> EngineResult<Option<Drawn>> {
    match drawn.get(&k) {
        Some(&attempt) if cells.free(m, k)? => cells.redraw(m, k, attempt),
        _ => Ok(None),
    }
}

/// Where the cells of the rows drawn again come from, by member; `None` for a cell that stayed.
type Origins = HashMap<usize, Vec<Option<Origin>>>;

/// What became of the records of a group.
pub struct Settled {
    pub drawn: Origins,
    /// The columns after that and, when `moved`, after their values changed rows.
    pub columns: Vec<Vec<String>>,
    pub moved: bool,
    /// How many different records there are, or — short of all — how many the values allow.
    pub distinct: usize,
}

impl Settled {
    /// The draw behind the cell member `m` had on row `k` before any value changed rows; `None` for
    /// the one it was made with.
    pub fn origin(&self, m: usize, k: usize) -> Option<Origin> {
        self.drawn.get(&k)?[m]
    }
}

/// Make every record of `columns` different: draw again where that is free, move values elsewhere.
/// `cut` says which rows may trade, and is asked only when some have to.
pub fn settle_records<B: Borrow<UniqBlocks>>(
    columns: &[Vec<String>],
    cells: &dyn UniqCells,
    cut: impl FnOnce() -> EngineResult<B>,
) -> EngineResult<Settled> {
    let size = columns.first().map_or(0, Vec::len);
    let mut held: HashSet<String> = HashSet::with_capacity(size);
    let mut repeated = Vec::new();
    for k in 0..size {
        let record: Vec<&str> = columns.iter().map(|column| column[k].as_str()).collect();
        if !held.insert(record_key(&record)) {
            repeated.push(k);
        }
    }
    let redraws = redraw_repeats(
        &repeated,
        columns.len(),
        cells,
        |key| Ok(held.contains(key)),
    )?;
    let mut settled = Settled {
        drawn: Origins::new(),
        columns: columns.to_vec(),
        moved: false,
        distinct: size,
    };
    for (&k, &attempt) in &redraws.drawn {
        let mut row = vec![None; columns.len()];
        for m in free_members(columns.len(), cells, k)? {
            let again = cells.redraw(m, k, attempt)?.unwrap_or_default();
            settled.columns[m][k] = again.value;
            row[m] = Some(Origin { k, attempt });
        }
        settled.drawn.insert(k, row);
    }
    if redraws.left.is_empty() {
        return Ok(settled);
    }
    settled.moved = true;
    let blocks = cut()?;
    let blocks: &UniqBlocks = blocks.borrow();
    let mut reached = 0;
    if !redraws.tight {
        let arranged = blocks.arrange(&settled.columns);
        reached = arranged.distinct;
        if reached == size {
            settled.columns = arranged.columns;
            return Ok(settled);
        }
    }
    let even = deal_evenly(columns, cells, blocks)?;
    if !redraws.tight && even.drawn.is_empty() && settled.drawn.is_empty() {
        // Not one cell is free, so this is what was arranged above.
        settled.distinct = reached;
        return Ok(settled);
    }
    let arranged = blocks.arrange(&even.columns);
    Ok(Settled {
        drawn: even.drawn,
        columns: arranged.columns,
        moved: true,
        distinct: reached.max(arranged.distinct),
    })
}

struct Dealt {
    drawn: Origins,
    columns: Vec<Vec<String>>,
}

/// Every free column dealt evenly over the values it can have, among the cells that keep the same:
/// a cell keeps what was drawn while its value is owed to a row, and takes a value still owed
/// after.
fn deal_evenly(
    columns: &[Vec<String>],
    cells: &dyn UniqCells,
    blocks: &UniqBlocks,
) -> EngineResult<Dealt> {
    let mut out = Dealt {
        drawn: Origins::new(),
        columns: columns.to_vec(),
    };
    let mut block_at = vec![0; columns.first().map_or(0, Vec::len)];
    for (b, block) in blocks.blocks.iter().enumerate() {
        for &k in block {
            block_at[k] = b;
        }
    }
    for (m, column) in out.columns.iter_mut().enumerate() {
        let mut groups: Vec<Vec<usize>> = Vec::new();
        let mut group_of: HashMap<(usize, Kept), usize> = HashMap::new();
        for (k, &block) in block_at.iter().enumerate() {
            if !cells.free(m, k)? {
                continue;
            }
            let name = (blocks.classes[m][block], cells.kept(m, k)?);
            let group = *group_of.entry(name).or_insert_with(|| {
                groups.push(Vec::new());
                groups.len() - 1
            });
            groups[group].push(k);
        }
        for rows in &groups {
            let values = values_of(m, rows, cells)?;
            let (each, spare) = (rows.len() / values.len(), rows.len() % values.len());
            let mut owed: Vec<usize> = (0..values.len())
                .map(|v| each + usize::from(v < spare))
                .collect();
            let place: HashMap<&str, usize> = values
                .iter()
                .enumerate()
                .map(|(v, (value, _))| (value.as_str(), v))
                .collect();
            let mut waiting = Vec::new();
            for &k in rows {
                match place.get(column[k].as_str()) {
                    Some(&v) if owed[v] > 0 => owed[v] -= 1,
                    _ => waiting.push(k),
                }
            }
            let given = values
                .iter()
                .zip(owed)
                .flat_map(|(value, due)| std::iter::repeat_n(value, due));
            for (k, (value, origin)) in waiting.into_iter().zip(given) {
                let row = out.drawn.entry(k);
                row.or_insert_with(|| vec![None; columns.len()])[m] = Some(*origin);
                column[k].clone_from(value);
            }
        }
    }
    Ok(out)
}

/// The values these cells can have, each with the draw it was first seen in, up to one for a row.
/// They are drawn until nothing new has come up for eight times as many draws as there are values.
fn values_of(
    m: usize,
    rows: &[usize],
    cells: &dyn UniqCells,
) -> EngineResult<Vec<(String, Origin)>> {
    let mut seen: HashSet<String> = HashSet::new();
    let mut values = Vec::new();
    for &k in rows {
        let value = cells.at(m, k)?;
        if seen.insert(value.clone()) {
            values.push((value, Origin { k, attempt: 0 }));
        }
    }
    let mut since = 0;
    let mut n = 0;
    while values.len() < rows.len() && since < 64 + 8 * values.len() {
        let (k, attempt) = (rows[n % rows.len()], 1 + n / rows.len());
        n += 1;
        since += 1;
        let Some(again) = cells.redraw(m, k, attempt)? else {
            continue;
        };
        if seen.insert(again.value.clone()) {
            values.push((again.value, Origin { k, attempt }));
            since = 0;
        }
    }
    Ok(values)
}
