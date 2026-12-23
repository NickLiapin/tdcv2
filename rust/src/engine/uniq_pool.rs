//! Arranging the repair pool of [`exact_uniq`](super::exact_uniq): the few rows taken out of a run
//! so that no two records of it are the same.
//!
//! The rows of one block may trade every value and are arranged by themselves. That is not enough
//! when the blocks are small. A line of a file linked by `row=` stands on a handful of rows, and a
//! handful of rows has no value to spare — while the column beside it, which nothing binds, may take
//! one from any row of the run. So a pool that cannot be settled block by block is settled a second
//! time, wider, by the rule of the in-memory engine: each column trades within its own class
//! ([`uniq_blocks`](crate::sequence::uniq_blocks)).

use std::collections::{BTreeMap, HashSet};

use super::exact_uniq::{Membership, RepairReport, JOIN};
use crate::sequence::uniq;
use crate::sequence::uniq_blocks::{RowKey, UniqBlocks};

/// The rows of the pool, and the block of each when there are blocks.
pub(crate) struct PoolRows<'a> {
    pub rows: &'a [usize],
    pub block_of: Option<&'a dyn Fn(i32) -> String>,
}

impl PoolRows<'_> {
    fn cut(&self, each: &[Option<RowKey<'_>>]) -> UniqBlocks {
        match self.block_of {
            Some(block) => UniqBlocks::cut(self.rows, Some(&|row, _| block(row as i32)), each),
            None => UniqBlocks::cut(self.rows, None, each),
        }
    }
}

/// What the run already holds, and what the repair has handed out so far: two blocks can hold the
/// same values, and arranged without a word of each other they handed out one record twice.
struct TakenToo<'a> {
    held: &'a mut dyn Membership,
    placed: HashSet<String>,
}

impl Membership for TakenToo<'_> {
    fn has(&mut self, key: &str) -> bool {
        self.placed.contains(key) || self.held.has(key)
    }
}

/// For rows of several blocks: what to start from, and which cells — a column and two rows — may
/// change places.
struct Within<'a> {
    start: &'a [Vec<String>],
    may_trade: &'a dyn Fn(usize, usize, usize) -> bool,
}

/// One block at a time: values only ever move among rows that were allowed to hold them. `None` when
/// the records do not come out distinct.
pub(crate) fn arrange_each_block(
    columns: &[Vec<String>],
    pool: &PoolRows<'_>,
    held: &mut dyn Membership,
    report: &mut RepairReport<'_>,
) -> Option<Vec<Vec<String>>> {
    let blocks = pool.cut(&[]).blocks;
    let mut out = columns.to_vec();
    let mut taken = TakenToo {
        held,
        placed: HashSet::new(),
    };
    for positions in &blocks {
        let cells: Vec<Vec<String>> = columns
            .iter()
            .map(|column| positions.iter().map(|&m| column[m].clone()).collect())
            .collect();
        let arranged = arrange_avoiding(&cells, &mut taken, positions.len(), report, None)?;
        for (at, &m) in positions.iter().enumerate() {
            let record: Vec<String> = arranged.iter().map(|column| column[at].clone()).collect();
            if blocks.len() > 1 {
                taken.placed.insert(key_of(&record));
            }
            for (column, value) in out.iter_mut().zip(record) {
                column[m] = value;
            }
        }
    }
    Some(out)
}

/// All blocks together, each column trading between the rows that agree on what it answers to.
pub(crate) fn arrange_across_blocks(
    columns: &[Vec<String>],
    pool: &PoolRows<'_>,
    each: &[Option<RowKey<'_>>],
    held: &mut dyn Membership,
    report: &mut RepairReport<'_>,
) -> Option<Vec<Vec<String>>> {
    let cut = pool.cut(each);
    let start = cut.arrange(columns).columns;
    if start.is_empty() {
        return None;
    }
    let mut block_at = vec![0usize; pool.rows.len()];
    for (b, positions) in cut.blocks.iter().enumerate() {
        for &m in positions {
            block_at[m] = b;
        }
    }
    let may_trade = |col: usize, i: usize, j: usize| {
        cut.classes[col][block_at[i]] == cut.classes[col][block_at[j]]
    };
    let within = Within {
        start: &start,
        may_trade: &may_trade,
    };
    arrange_avoiding(columns, held, pool.rows.len(), report, Some(&within))
}

/// Rearrange the pool's columns so its tuples are distinct and none is already
/// taken.
///
/// Each column is permuted within itself, never added to or taken from, so the
/// pool's totals survive the pass. What changes is which values meet each other.
fn arrange_avoiding(
    columns: &[Vec<String>],
    forbidden: &mut dyn Membership,
    size: usize,
    report: &mut RepairReport<'_>,
    within: Option<&Within<'_>>,
) -> Option<Vec<Vec<String>>> {
    let k = columns.len();
    if size == 0 || k == 0 {
        return Some(columns.to_vec());
    }

    // Said BEFORE the first deal: `uniq::arrange` below is itself seconds of work
    // on a large pool, and a watcher that only heard from the sweep loop would sit
    // on a stale `uniq-sort` throughout it. The phase NAME answers "what is it
    // doing".
    report.step(size);
    let fresh;
    let arranged = match within {
        Some(within) => within.start,
        None => {
            fresh = uniq::arrange(columns).columns;
            &fresh
        }
    };
    let mut rows: Vec<Vec<String>> = (0..size)
        .map(|i| arranged.iter().map(|column| column[i].clone()).collect())
        .collect();

    let report_every = (size / 200).max(1);
    for sweep in 0..32 {
        // Each sweep is another `size` units taken on, so the scale grows with the
        // work instead of the counter restarting inside the phase.
        if sweep > 0 {
            report.step(size);
        }
        let mut tally: BTreeMap<String, i32> = BTreeMap::new();
        for row in &rows {
            *tally.entry(key_of(row)).or_insert(0) += 1;
        }

        let mut improved = false;
        for i in 0..size {
            if i % report_every == 0 {
                report.at(i);
            }
            let key_i = key_of(&rows[i]);
            if !is_bad(&tally, forbidden, &key_i) {
                continue;
            }

            let mut done = false;
            for col in 0..k {
                if done {
                    break;
                }
                for j in 0..size {
                    if done || j == i || rows[i][col] == rows[j][col] {
                        continue;
                    }
                    if within.is_some_and(|within| !(within.may_trade)(col, i, j)) {
                        continue;
                    }
                    let mut ni = rows[i].clone();
                    let mut nj = rows[j].clone();
                    ni[col] = rows[j][col].clone();
                    nj[col] = rows[i][col].clone();
                    let key_j = key_of(&rows[j]);
                    let new_i = key_of(&ni);
                    let new_j = key_of(&nj);

                    // Row i is known bad — that is why a partner is being looked
                    // for at all.
                    let before = 1 + i32::from(is_bad(&tally, forbidden, &key_j));
                    // A swap moves two rows, so only four tallies can change.
                    // Computing the delta beats copying the whole table inside
                    // the innermost loop, which is what makes a large pool
                    // finish rather than hang.
                    let after = i32::from(is_bad_after(
                        &tally, forbidden, &new_i, &key_i, &key_j, &new_i, &new_j,
                    )) + i32::from(is_bad_after(
                        &tally, forbidden, &new_j, &key_i, &key_j, &new_i, &new_j,
                    ));
                    if after < before {
                        rows[i] = ni;
                        rows[j] = nj;
                        *tally.entry(key_i.clone()).or_insert(0) -= 1;
                        *tally.entry(key_j).or_insert(0) -= 1;
                        *tally.entry(new_i).or_insert(0) += 1;
                        *tally.entry(new_j).or_insert(0) += 1;
                        improved = true;
                        done = true;
                    }
                }
            }
        }

        if !improved {
            break;
        }
    }

    let mut final_tally: BTreeMap<String, i32> = BTreeMap::new();
    for row in &rows {
        *final_tally.entry(key_of(row)).or_insert(0) += 1;
    }
    if rows
        .iter()
        .any(|row| is_bad(&final_tally, forbidden, &key_of(row)))
    {
        return None;
    }

    Some(
        (0..k)
            .map(|j| rows.iter().map(|row| row[j].clone()).collect())
            .collect(),
    )
}

fn is_bad(tally: &BTreeMap<String, i32>, forbidden: &mut dyn Membership, key: &str) -> bool {
    tally.get(key).copied().unwrap_or(0) > 1 || forbidden.has(key)
}

/// The verdict on `key` as it would stand after the two rows swapped.
fn is_bad_after(
    tally: &BTreeMap<String, i32>,
    forbidden: &mut dyn Membership,
    key: &str,
    old_i: &str,
    old_j: &str,
    new_i: &str,
    new_j: &str,
) -> bool {
    let after =
        tally.get(key).copied().unwrap_or(0) + i32::from(key == new_i) + i32::from(key == new_j)
            - i32::from(key == old_i)
            - i32::from(key == old_j);
    after > 1 || forbidden.has(key)
}

fn key_of(row: &[String]) -> String {
    row.join(&JOIN.to_string())
}
