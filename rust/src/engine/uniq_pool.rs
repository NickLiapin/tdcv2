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
        let arranged = arrange_avoiding(&cells, &mut taken, positions.len(), report)?;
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
    report.step(pool.rows.len());
    let arranged = pool
        .cut(each)
        .arrange_avoiding(columns, &mut |key| held.has(key));
    (arranged.distinct == pool.rows.len()).then_some(arranged.columns)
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
    let arranged = uniq::arrange(columns).columns;
    let mut rows: Vec<Vec<String>> = (0..size)
        .map(|i| arranged.iter().map(|column| column[i].clone()).collect())
        .collect();

    // With one column of several values a swap only makes two whole rows trade places: the records
    // stay the same, and looking for a partner would compare every pair of rows to learn nothing.
    let several = columns
        .iter()
        .filter(|column| column.iter().any(|value| *value != column[0]))
        .count();
    let sweeps = if several < 2 { 0 } else { 32 };
    let report_every = (size / 200).max(1);
    for sweep in 0..sweeps {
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

#[cfg(test)]
mod tests {
    use super::*;

    struct Counting(usize);

    impl Membership for Counting {
        fn has(&mut self, _key: &str) -> bool {
            self.0 += 1;
            false
        }
    }

    #[test]
    fn rows_that_share_a_blank_are_not_compared_pair_by_pair() {
        // A member skipped by its `parent=` is blank on every row here, so only the sums vary and a
        // trade moves whole records. Every repeated row used to be tried against every other:
        // 20,000 rows took seconds, and each doubling took four times longer.
        let size = 2000;
        let sums = (0..size).map(|i| (i % 1800).to_string()).collect();
        let columns = [vec![String::new(); size], sums];
        let rows: Vec<usize> = (0..size).collect();
        let pool = PoolRows {
            rows: &rows,
            block_of: None,
        };
        let mut taken = Counting(0);
        let mut report = RepairReport::new(None);
        assert!(arrange_each_block(&columns, &pool, &mut taken, &mut report).is_none());
        assert!(taken.0 <= size, "asked {} times", taken.0);
    }
}
