//! Making records unique when a value may not go to every row.
//!
//! [`uniq::arrange`] deals whole columns afresh, so it needs every value to be as good on one row
//! as on another. A value that answers a column of its row ([`bound_columns`](super::bound_columns))
//! is not: rows may trade it only when they agree on that column. So the rows are cut into blocks
//! that agree on every column asked about, each block is arranged on its own, and what still
//! repeats — between two blocks, or in one too small to arrange — trades a value nothing binds
//! with any other row.
//!
//! Both kinds of `uniq` come here: a config-level `<uniq>` group and `uniq="true"` on a record of
//! several fields.

use std::cmp::Ordering;
use std::collections::{BTreeMap, HashMap};

use super::bound_columns::{columns_read_by, without_repeats};
use super::uniq::{self, Arrangement};
use crate::model::Field;

/// The most values × blocks a column is spread over; past it a value hardly repeats anyway.
const DEAL_LIMIT: usize = 4_000_000;

/// Joins the cells of a record: a generated value cannot contain it.
const JOIN: &str = "\0";

/// Every column built so far, by name; `None` on a row the column does not cover.
pub type Columns = BTreeMap<String, Vec<Option<String>>>;

/// Positions of `rows` that hold the same in `subjects`, in order of first appearance.
///
/// A row with no subject and a row with an empty one take the same case, so they share a block.
pub fn blocks_by(rows: &[usize], subjects: &[String], columns: &Columns) -> Vec<Vec<usize>> {
    let read: Vec<&Vec<Option<String>>> = subjects.iter().filter_map(|s| columns.get(s)).collect();
    if read.is_empty() {
        return vec![(0..rows.len()).collect()];
    }
    let mut at: HashMap<Vec<&str>, usize> = HashMap::new();
    let mut blocks: Vec<Vec<usize>> = Vec::new();
    for (k, row) in rows.iter().enumerate() {
        let key = read
            .iter()
            .map(|column| column.get(*row).and_then(Option::as_deref).unwrap_or(""))
            .collect();
        let block = *at.entry(key).or_insert_with(|| {
            blocks.push(Vec::new());
            blocks.len() - 1
        });
        blocks[block].push(k);
    }
    blocks
}

/// Which rows may trade with which, for the columns of one group or one record.
pub struct UniqBlocks {
    /// Positions of the rows that agree on every column asked about.
    pub blocks: Vec<Vec<usize>>,
    /// Whether each column may also go to a row of another block.
    pub free: Vec<bool>,
}

impl UniqBlocks {
    /// The blocks of a record with `uniq="true"`: by what its own fields read above it.
    pub fn of_record(fields: &[&Field], rows: &[usize], columns: &Columns) -> Self {
        let read: Vec<Vec<String>> = fields
            .iter()
            .map(|field| columns_read_by(&field.gen, &|name| columns.contains_key(name)))
            .collect();
        let free = read.iter().map(Vec::is_empty).collect();
        let subjects = without_repeats(read.into_iter().flatten());
        Self {
            blocks: blocks_by(rows, &subjects, columns),
            free,
        }
    }

    /// Rearrange `columns` so that no record repeats, each value staying where its block lets it.
    /// `distinct` is how many different records there are, or — short of all — how many the values
    /// allow.
    pub fn arrange(&self, columns: &[Vec<String>]) -> Arrangement {
        let blocks = &self.blocks;
        let size = columns.first().map_or(0, Vec::len);
        let counts: Vec<Vec<usize>> = columns.iter().map(|c| uniq::value_counts(c)).collect();
        // One block means nothing was cut, and spreading anyway is NOT a no-op: it regroups the
        // column by value, a different order for the arrangement to work from. Many small blocks
        // are left as drawn too: a block of three rows has no share of two hundred values to be
        // fair about.
        let spread = blocks.len() > 1 && blocks.len() * 8 <= size.max(64);
        let sizes: Vec<usize> = blocks.iter().map(Vec::len).collect();
        let mut in_block: Vec<Vec<Vec<String>>> = vec![Vec::new(); blocks.len()];
        for (c, column) in columns.iter().enumerate() {
            let worth = spread && self.free[c] && counts[c].len() * blocks.len() <= DEAL_LIMIT;
            let dealt = if worth {
                deal(column, &sizes)
            } else {
                let cells = |block: &Vec<usize>| block.iter().map(|&k| column[k].clone()).collect();
                blocks.iter().map(cells).collect()
            };
            for (cells, own) in in_block.iter_mut().zip(dealt) {
                cells.push(own);
            }
        }

        // Every block is measured before any of them is refused, because the number the refusal
        // carries has to describe the run the user asked for: a shape that renders 23 rows was
        // refused at 24 saying "at most 11", which is what one of its two blocks holds.
        let reach: usize = in_block
            .iter()
            .map(|cells| {
                let own: Vec<Vec<usize>> = cells.iter().map(|c| uniq::value_counts(c)).collect();
                uniq::upper_bound(&own)
            })
            .sum();
        let can_trade = blocks.len() > 1 && self.free.contains(&true);
        if reach < size && (!can_trade || uniq::upper_bound(&counts) < size) {
            return Arrangement {
                columns: Vec::new(),
                distinct: reach,
            };
        }

        let mut records: Vec<Vec<String>> = vec![Vec::new(); size];
        for (block, cells) in blocks.iter().zip(in_block) {
            let arranged = if block.len() == 1 {
                cells
            } else {
                uniq::arrange(&cells).columns
            };
            for column in arranged {
                for (&k, value) in block.iter().zip(column) {
                    records[k].push(value);
                }
            }
        }
        let distinct = trade_free(&mut records, &self.free);
        let distinct = if distinct < size && reach < size {
            distinct.max(reach)
        } else {
            distinct
        };
        let mut arranged: Vec<Vec<String>> = vec![Vec::with_capacity(size); columns.len()];
        for record in records {
            for (column, value) in arranged.iter_mut().zip(record) {
                column.push(value);
            }
        }
        Arrangement {
            columns: arranged,
            distinct,
        }
    }
}

/// Give each repeated record a value from another row, wherever that row stands, and that row its
/// own — only values nothing binds, and only when both records come out new. Says how many
/// different records there are in the end.
///
/// The number of rows looked at is bounded: past it the values are spent, and the search would only
/// confirm it.
fn trade_free(records: &mut [Vec<String>], free: &[bool]) -> usize {
    let size = records.len();
    let mut held: HashMap<String, usize> = HashMap::new();
    for record in records.iter() {
        *held.entry(record.join(JOIN)).or_insert(0) += 1;
    }
    if held.len() == size {
        return size;
    }
    let mut trader = Trader {
        held,
        tries: 64 * size + 100_000,
        start: 0,
    };
    for i in 0..size {
        if trader
            .held
            .get(&records[i].join(JOIN))
            .copied()
            .unwrap_or(0)
            < 2
        {
            continue;
        }
        for (c, is_free) in free.iter().enumerate() {
            if *is_free && trader.trade(records, i, c) {
                break;
            }
        }
    }
    trader.held.len()
}

/// The records there are, and how much looking is left.
struct Trader {
    held: HashMap<String, usize>,
    tries: usize,
    /// Where the next search begins: past the row the last one took.
    start: usize,
}

impl Trader {
    fn trade(&mut self, records: &mut [Vec<String>], i: usize, c: usize) -> bool {
        let size = records.len();
        for step in 0..size {
            if self.tries == 0 {
                break;
            }
            let j = (self.start + step) % size;
            self.tries -= 1;
            if records[j][c] == records[i][c] {
                continue;
            }
            let one = key_with(&records[i], c, &records[j][c]);
            let other = key_with(&records[j], c, &records[i][c]);
            if one == other || self.held.contains_key(&one) || self.held.contains_key(&other) {
                continue;
            }
            self.gone(&records[i].join(JOIN));
            self.gone(&records[j].join(JOIN));
            self.held.insert(one, 1);
            self.held.insert(other, 1);
            let mine = std::mem::take(&mut records[i][c]);
            let theirs = std::mem::replace(&mut records[j][c], mine);
            records[i][c] = theirs;
            self.start = (j + 1) % size;
            return true;
        }
        false
    }

    fn gone(&mut self, key: &str) {
        if let Some(rows) = self.held.get_mut(key) {
            *rows -= 1;
            if *rows == 0 {
                self.held.remove(key);
            }
        }
    }
}

/// The key of `record` with `value` in place `c`.
fn key_with(record: &[String], c: usize, value: &str) -> String {
    let mut key = String::new();
    for (at, cell) in record.iter().enumerate() {
        if at > 0 {
            key.push_str(JOIN);
        }
        key.push_str(if at == c { value } else { cell });
    }
    key
}

/// Spread one column's values across the blocks before anything is arranged inside them.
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
pub fn deal(column: &[String], block_sizes: &[usize]) -> Vec<Vec<String>> {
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
            .unwrap_or(Ordering::Equal)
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

#[cfg(test)]
mod tests {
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

    fn dealt(column: &[&str], sizes: &[usize]) -> Vec<Vec<String>> {
        let owned: Vec<String> = column.iter().map(|s| (*s).to_string()).collect();
        super::deal(&owned, sizes)
    }

    #[test]
    fn the_deal_is_the_arrangement_the_reference_makes() {
        for (column, sizes, want) in shapes() {
            let got = dealt(&column, &sizes);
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
            let got = dealt(&column, &sizes);
            let lengths: Vec<usize> = got.iter().map(|b| b.len()).collect();
            assert_eq!(lengths, sizes, "column {column:?}");
        }
    }

    #[test]
    fn nothing_is_lost_and_nothing_is_invented() {
        for (column, sizes, _) in shapes() {
            let mut got: Vec<String> = dealt(&column, &sizes).into_iter().flatten().collect();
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
            dealt(&["x", "x", "x", "y"], &[2, 2]),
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
            dealt(&["a", "a", "b", "b"], &[1, 3]),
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
        let dealt = dealt(&column, &[13, 12]);
        for v in ["v0", "v1", "v2", "v3", "v4"] {
            let a = dealt[0].iter().filter(|x| x.as_str() == v).count();
            let b = dealt[1].iter().filter(|x| x.as_str() == v).count();
            assert_eq!(a + b, 5, "{v}");
            assert_eq!(a.abs_diff(b), 1, "{v}");
        }
    }
}
