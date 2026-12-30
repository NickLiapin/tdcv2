//! Making records unique when a value may not go to every row.
//!
//! [`uniq::arrange`] deals whole columns afresh, so it needs every value to be as good on one row
//! as on another. A value that answers to something on its row
//! ([`bound_columns`](super::bound_columns)) is not: rows may trade it only when they give the same
//! answer. So the rows are cut into blocks that agree on everything asked about, and each block is
//! arranged on its own.
//!
//! What still repeats — between two blocks, or in one too small to arrange — trades one column at a
//! time. A column asks less than the block does: only what it answers to itself. Beside a list that
//! is walked down the file every block is one value of the list, while a number drawn around `M`
//! may stand on any row of the same `M`, and a column nothing binds on any row at all. The blocks a
//! column may cross are its CLASS.
//!
//! Both kinds of `uniq` come here: a config-level `<uniq>` group and `uniq="true"` on a record of
//! several fields.

use std::cmp::Ordering;
use std::collections::{BTreeMap, BTreeSet, HashMap};

use super::bound_columns::{ties_of, ties_of_gen, RowTies};
use super::uniq::{self, Arrangement};
use crate::model::{Field, SequenceSpec};

/// The most values × blocks a column is spread over; past it a value hardly repeats anyway.
const DEAL_LIMIT: usize = 4_000_000;

/// Joins the cells of a record: a generated value cannot contain it.
const JOIN: &str = "\u{1}";

/// The cells of one record as one text, which no other record can make.
pub fn record_key<T: std::borrow::Borrow<str>>(cells: &[T]) -> String {
    cells.join(JOIN)
}

/// A run's columns, as a `uniq` asks about them. Each engine keeps them its own way, and keeps the
/// first failure for its caller to raise.
pub trait RowReader {
    fn is_column(&self, name: &str) -> bool;
    /// The column's value on `row`, empty where it has none: a row with no subject and a row with
    /// an empty one take the same case, so they share a block.
    fn value(&self, name: &str, row: usize) -> String;
    /// Does this condition of `missing_when=` hold on `row`?
    fn holds(&self, when: &str, row: usize) -> bool;
}

/// What a row answers to all of its ties with; the second number is its place among the rows of the
/// `uniq`.
pub type RowKey<'a> = Box<dyn Fn(usize, usize) -> String + 'a>;

impl RowTies {
    /// Which rows may trade: those of one key. `None` when there is nothing to agree on. `beside`
    /// is the cells of columns the reader does not hold yet, by place.
    ///
    /// Each answer is written behind its length: a drawn value may hold any separator anyone could
    /// pick, and no key can be mistaken for the one of a row outside the group.
    pub fn key<'a>(
        &'a self,
        read: &'a dyn RowReader,
        beside: Vec<&'a [String]>,
    ) -> Option<RowKey<'a>> {
        if self.columns.is_empty() && self.conditions.is_empty() && beside.is_empty() {
            return None;
        }
        Some(Box::new(move |row, k| {
            let mut key = String::new();
            let mut answer = |text: &str| {
                key.push_str(&text.len().to_string());
                key.push(':');
                key.push_str(text);
            };
            for name in &self.columns {
                answer(&read.value(name, row));
            }
            for when in &self.conditions {
                answer(if read.holds(when, row) {
                    "true"
                } else {
                    "false"
                });
            }
            for cells in &beside {
                answer(cells.get(k).map_or("", String::as_str));
            }
            key
        }))
    }
}

/// What the members of a `<uniq>` group answer to.
pub struct GroupTies {
    /// Everything the rows of one block agree on.
    pub all: RowTies,
    /// For each member, what two rows have to agree on to trade its value.
    pub each: Vec<RowTies>,
    /// The members another member reads: the blocks are cut by their values, so they keep to them.
    pub read: BTreeSet<String>,
}

impl GroupTies {
    pub fn of<'s>(
        members: &[String],
        spec_of: impl Fn(&str) -> Option<&'s SequenceSpec>,
        inject: Option<&str>,
        read: &dyn RowReader,
    ) -> Self {
        let is_column = |name: &str| read.is_column(name);
        let moves = |name: &str| members.iter().any(|member| member == name);
        let mut ties: Vec<RowTies> = members
            .iter()
            .map(|name| ties_of(spec_of(name), inject, &is_column, &moves))
            .collect();
        let asked = RowTies::merged(&ties);
        let read: BTreeSet<String> = asked
            .columns
            .into_iter()
            .chain(asked.tested)
            .filter(|name| moves(name))
            .collect();
        // A member that belongs to its row answers to itself.
        for (tie, name) in ties.iter_mut().zip(members) {
            if tie.own && !tie.columns.contains(name) {
                tie.columns.push(name.clone());
            }
        }
        let all = RowTies::merged(&ties);
        for (tie, name) in ties.iter_mut().zip(members) {
            if read.contains(name) {
                *tie = all.clone();
            }
        }
        Self {
            all,
            each: ties,
            read,
        }
    }

    /// The ties of members that read nothing: only their blanks bind them.
    pub fn free(size: usize) -> Self {
        Self {
            all: RowTies::default(),
            each: vec![RowTies::default(); size],
            read: BTreeSet::new(),
        }
    }

    /// The key the blocks of the group are cut by, `None` when nothing binds the rows, and one key
    /// for each member, `None` for one that goes anywhere.
    pub fn keys<'a>(
        &'a self,
        members: &[String],
        read: &'a dyn RowReader,
        filled: &'a [Option<Filled<'a>>],
    ) -> (Option<RowKey<'a>>, Vec<Option<RowKey<'a>>>) {
        let whole = || with_blanks(self.all.key(read, Vec::new()), filled);
        let each = self.each.iter().enumerate().map(|(m, tie)| {
            // A member another one reads answers to all of it, the blanks of its fellows too.
            if members.get(m).is_some_and(|name| self.read.contains(name)) {
                whole()
            } else {
                with_blanks(tie.key(read, Vec::new()), &filled[m..=m])
            }
        });
        let each = each.collect();
        (whole(), each)
    }
}

/// Whether a member of a group has a value on a row. A member that has one on every row needs none.
///
/// A blank is a value of the record, so a row where one member is blank repeats like any other. It
/// is not a value to give away: `parent=`, `if=` or a `<switch>` left the cell empty on that row
/// and no other, so a member trades only among the rows it fills.
pub type Filled<'a> = Box<dyn Fn(usize) -> bool + 'a>;

/// `key` with the blanks of the row before it.
fn with_blanks<'a>(
    key: Option<RowKey<'a>>,
    filled: &'a [Option<Filled<'a>>],
) -> Option<RowKey<'a>> {
    let filled: Vec<&Filled<'a>> = filled.iter().flatten().collect();
    if filled.is_empty() {
        return key;
    }
    Some(Box::new(move |row, k| {
        let mut text: String = filled
            .iter()
            .map(|has| if has(row) { '1' } else { '0' })
            .collect();
        if let Some(key) = &key {
            text.push_str(&key(row, k));
        }
        text
    }))
}

/// Which rows may trade with which, for the columns of one group or one record.
pub struct UniqBlocks {
    /// Positions of the rows that agree on everything asked about, in order of first appearance.
    pub blocks: Vec<Vec<usize>>,
    /// For each column, the class of each block: a value may go to any block of the same class.
    pub classes: Vec<Vec<usize>>,
    /// Whether each column of a record belongs to its row, and is not drawn again either. Empty for
    /// a group, where a member says so itself.
    pub kept: Vec<bool>,
}

impl UniqBlocks {
    /// Cut `rows` by the key they all have to agree on, and say how far each column may go. `each`
    /// is one key for a column, a part of the whole one; a column without a key goes anywhere.
    pub fn cut(
        rows: &[usize],
        key: Option<&dyn Fn(usize, usize) -> String>,
        each: &[Option<RowKey<'_>>],
    ) -> Self {
        let mut at: HashMap<String, usize> = HashMap::new();
        let mut blocks: Vec<Vec<usize>> = Vec::new();
        for (k, &row) in rows.iter().enumerate() {
            let name = key.map_or_else(String::new, |key| key(row, k));
            let block = *at.entry(name).or_insert_with(|| {
                blocks.push(Vec::new());
                blocks.len() - 1
            });
            blocks[block].push(k);
        }
        let class_of_blocks = |of_column: &Option<RowKey<'_>>| {
            let mut ids: HashMap<String, usize> = HashMap::new();
            let class_of = |block: &Vec<usize>| {
                let k = block[0];
                let name = of_column
                    .as_ref()
                    .map_or_else(String::new, |key| key(rows[k], k));
                let next = ids.len();
                *ids.entry(name).or_insert(next)
            };
            blocks.iter().map(class_of).collect()
        };
        let classes = each.iter().map(class_of_blocks).collect();
        Self {
            blocks,
            classes,
            kept: Vec::new(),
        }
    }

    /// The blocks of a record with `uniq="true"`: by what its own fields answer to above it.
    /// `produced` is what each field drew.
    pub fn of_record(
        fields: &[&Field],
        rows: &[usize],
        read: &dyn RowReader,
        produced: &[(String, Vec<String>)],
    ) -> Self {
        let is_column = |name: &str| read.is_column(name);
        let ties: Vec<RowTies> = fields
            .iter()
            .map(|field| ties_of_gen(&field.gen, &is_column, &|_| false))
            .collect();
        // The record is not among the columns yet, so a field that belongs to its row is asked here.
        let own: Vec<Vec<&[String]>> = ties
            .iter()
            .zip(produced)
            .map(|(tie, (_, drawn))| tie.own.then_some(drawn.as_slice()).into_iter().collect())
            .collect();
        let all = RowTies::merged(&ties);
        let key = all.key(read, own.iter().flatten().copied().collect());
        let each: Vec<Option<RowKey<'_>>> = ties
            .iter()
            .zip(own)
            .map(|(tie, own)| tie.key(read, own))
            .collect();
        Self {
            kept: ties.iter().map(|tie| tie.own).collect(),
            ..Self::cut(rows, key.as_deref(), &each)
        }
    }

    /// Rearrange `columns` so that no record repeats, each value staying where its class lets it.
    /// `distinct` is how many different records there are, or — short of all — how many the values
    /// allow.
    ///
    /// From a fair deal first. A fair share can be more than a block has a use for — beside one
    /// value of a walked list it is one of a kind — so a deal that does not come out is followed by
    /// the values where they were drawn.
    pub fn arrange(&self, columns: &[Vec<String>]) -> Arrangement {
        self.arrange_avoiding(columns, &mut |_| false)
    }

    /// [`Self::arrange`], with no record that is `taken` either — asked by its cells joined with SOH.
    /// `distinct` counts only the records that are not.
    pub fn arrange_avoiding(
        &self,
        columns: &[Vec<String>],
        taken: &mut dyn FnMut(&str) -> bool,
    ) -> Arrangement {
        let size = columns.first().map_or(0, Vec::len);
        let as_drawn = |column: &Vec<String>| -> Vec<Vec<String>> {
            let cells = |block: &Vec<usize>| block.iter().map(|&k| column[k].clone()).collect();
            self.blocks.iter().map(cells).collect()
        };
        let mut moved = false;
        let mut dealt: Vec<Vec<Vec<String>>> = columns.iter().map(as_drawn).collect();
        for ((column, class_of), parts) in columns.iter().zip(&self.classes).zip(&mut dealt) {
            moved |= self.deal_by_class(column, class_of, parts);
        }
        let fair = self.arrange_from(columns, dealt, taken);
        if fair.distinct == size || !moved {
            return fair;
        }
        let drawn = self.arrange_from(columns, columns.iter().map(as_drawn).collect(), taken);
        if drawn.distinct > fair.distinct {
            drawn
        } else {
            fair
        }
    }

    /// [`Self::arrange`] from one start: `parts` is the values of each column in each block.
    fn arrange_from(
        &self,
        columns: &[Vec<String>],
        parts: Vec<Vec<Vec<String>>>,
        taken: &mut dyn FnMut(&str) -> bool,
    ) -> Arrangement {
        let blocks = &self.blocks;
        let size = columns.first().map_or(0, Vec::len);
        let mut in_block: Vec<Vec<Vec<String>>> = vec![Vec::new(); blocks.len()];
        for of_column in parts {
            for (cells, own) in in_block.iter_mut().zip(of_column) {
                cells.push(own);
            }
        }

        // Every block is measured before any of them is refused, because the number the refusal
        // carries has to describe the run the user asked for: a shape that renders 23 rows was
        // refused at 24 saying "at most 11", which is what one of its two blocks holds.
        let allowed = |cells: &[Vec<String>]| {
            let counts: Vec<Vec<usize>> = cells.iter().map(|c| uniq::value_counts(c)).collect();
            uniq::upper_bound(&counts)
        };
        let reach: usize = in_block.iter().map(|cells| allowed(cells)).sum();
        // The columns that may leave their block first: they have the most rows to choose from.
        let (mut order, held): (Vec<usize>, Vec<usize>) = (0..columns.len())
            .partition(|&c| self.classes[c].iter().collect::<BTreeSet<_>>().len() < blocks.len());
        if reach < size && (order.is_empty() || allowed(columns) < size) {
            return Arrangement {
                columns: Vec::new(),
                distinct: reach,
            };
        }
        order.extend(held);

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
        let distinct = self.trade_repeats(&mut records, &order, taken);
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

    /// Spread one column fairly over the blocks of each class, into `parts`; a block it leaves alone
    /// keeps what was drawn on it. Says whether anything was spread.
    ///
    /// One block means nothing was cut, and spreading anyway is NOT a no-op: it regroups the column
    /// by value, a different order for the arrangement to work from. Many small blocks are left as
    /// drawn too: a block of three rows has no share of two hundred values to be fair about.
    fn deal_by_class(
        &self,
        column: &[String],
        class_of: &[usize],
        parts: &mut [Vec<String>],
    ) -> bool {
        let mut held: BTreeMap<usize, Vec<usize>> = BTreeMap::new();
        for (b, class) in class_of.iter().enumerate() {
            held.entry(*class).or_default().push(b);
        }
        let mut moved = false;
        for members in held.values() {
            let mut rows: Vec<usize> = members
                .iter()
                .flat_map(|&b| self.blocks[b].iter().copied())
                .collect();
            if members.len() < 2 || members.len() * 8 > rows.len().max(64) {
                continue;
            }
            rows.sort_unstable();
            let values: Vec<String> = rows.iter().map(|&k| column[k].clone()).collect();
            if uniq::value_counts(&values).len() * members.len() > DEAL_LIMIT {
                continue;
            }
            let sizes: Vec<usize> = members.iter().map(|&b| self.blocks[b].len()).collect();
            for (&b, part) in members.iter().zip(deal(&values, &sizes)) {
                parts[b] = part;
            }
            moved = true;
        }
        moved
    }

    /// Give each repeated or taken record a value from another row of the column's class, and that
    /// row its own — only when both records come out new. `order` is the columns, the first to be
    /// tried first. Says how many different records that are not taken there are in the end.
    ///
    /// The number of rows looked at is bounded: past it the values are spent, and the search would
    /// only confirm it.
    fn trade_repeats(
        &self,
        records: &mut [Vec<String>],
        order: &[usize],
        taken: &mut dyn FnMut(&str) -> bool,
    ) -> usize {
        let size = records.len();
        let mut held: HashMap<String, usize> = HashMap::new();
        for record in records.iter() {
            *held.entry(record_key(record)).or_insert(0) += 1;
        }
        let mut trader = Trader {
            held,
            taken,
            tries: 64 * size + 100_000,
        };
        if trader.free() == size {
            return size;
        }
        let mut block_at = vec![0usize; size];
        for (b, block) in self.blocks.iter().enumerate() {
            for &k in block {
                block_at[k] = b;
            }
        }
        // The rows of every class of every column.
        let mut mates: Vec<Vec<Mates>> = Vec::with_capacity(self.classes.len());
        for of_block in &self.classes {
            let ids = of_block.iter().max().map_or(0, |id| id + 1);
            let mut by_class: Vec<Mates> = (0..ids).map(|_| Mates::default()).collect();
            for (k, &b) in block_at.iter().enumerate() {
                by_class[of_block[b]].rows.push(k);
            }
            mates.push(by_class);
        }
        for i in 0..size {
            let key = record_key(&records[i]);
            let rows = trader.held.get(&key).copied().unwrap_or(0);
            if rows < 2 && !(trader.taken)(&key) {
                continue;
            }
            for &c in order {
                let among = &mut mates[c][self.classes[c][block_at[i]]];
                if trader.trade(records, i, c, among) {
                    break;
                }
            }
        }
        trader.free()
    }
}

/// The rows of one class of one column, and where the last search among them stopped.
#[derive(Default)]
struct Mates {
    rows: Vec<usize>,
    next: usize,
}

/// The records there are, the ones that are spoken for, and how much looking is left.
struct Trader<'a> {
    held: HashMap<String, usize>,
    taken: &'a mut dyn FnMut(&str) -> bool,
    tries: usize,
}

impl Trader<'_> {
    /// How many different records there are that are not taken.
    fn free(&mut self) -> usize {
        let Self { held, taken, .. } = self;
        held.keys().filter(|key| !taken(key)).count()
    }

    fn trade(
        &mut self,
        records: &mut [Vec<String>],
        i: usize,
        c: usize,
        among: &mut Mates,
    ) -> bool {
        let size = among.rows.len();
        for step in 0..size {
            if self.tries == 0 {
                break;
            }
            let at = (among.next + step) % size;
            let j = among.rows[at];
            self.tries -= 1;
            if records[j][c] == records[i][c] {
                continue;
            }
            let one = key_with(&records[i], c, &records[j][c]);
            let other = key_with(&records[j], c, &records[i][c]);
            if one == other || self.held.contains_key(&one) || self.held.contains_key(&other) {
                continue;
            }
            if (self.taken)(&one) || (self.taken)(&other) {
                continue;
            }
            self.gone(&record_key(&records[i]));
            self.gone(&record_key(&records[j]));
            self.held.insert(one, 1);
            self.held.insert(other, 1);
            let mine = std::mem::take(&mut records[i][c]);
            let theirs = std::mem::replace(&mut records[j][c], mine);
            records[i][c] = theirs;
            among.next = (at + 1) % size;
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
    // Walked again while anything is left: a claim takes one unit at a time, and with many blocks a
    // value can be owed several and find every block but one full. What was left over used to be
    // dropped, and the rows it belonged to came out empty.
    while leftover.iter().any(|units| *units > 0) {
        for &(_rem, v, b) in &claims {
            if leftover[v] > 0 && room[b] > 0 {
                floors[v][b] += 1;
                leftover[v] -= 1;
                room[b] -= 1;
            }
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
            // A value owed two copies finds one block with room for both.
            (
                vec!["a", "a", "b", "b", "c", "c"],
                vec![2, 2, 2],
                vec![vec!["a", "b"], vec!["a", "b"], vec!["c", "c"]],
            ),
            (vec![], vec![0], vec![vec![]]),
            (
                vec!["z", "z", "z"],
                vec![0, 3],
                vec![vec![], vec!["z", "z", "z"]],
            ),
        ]
    }

    fn owned(column: &[&str]) -> Vec<String> {
        column.iter().map(|s| (*s).to_string()).collect()
    }

    fn dealt(column: &[&str], sizes: &[usize]) -> Vec<Vec<String>> {
        super::deal(&owned(column), sizes)
    }

    /// Four rows in two blocks: a walked column, one value a block, beside one that was drawn.
    fn in_two_blocks(classes_of_drawn: [usize; 2]) -> super::Arrangement {
        super::UniqBlocks {
            blocks: vec![vec![0, 1], vec![2, 3]],
            classes: vec![vec![0, 1], classes_of_drawn.to_vec()],
            kept: Vec::new(),
        }
        .arrange(&[owned(&["1", "1", "2", "2"]), owned(&["p", "p", "q", "q"])])
    }

    #[test]
    fn a_repeated_record_takes_a_value_from_another_block_of_the_columns_class() {
        let mut made = in_two_blocks([0, 0]);
        assert_eq!(made.distinct, 4);
        assert_eq!(made.columns[0], owned(&["1", "1", "2", "2"]));
        made.columns[1].sort();
        assert_eq!(made.columns[1], owned(&["p", "p", "q", "q"]));
    }

    #[test]
    fn and_nothing_from_a_block_of_another_class() {
        assert_eq!(in_two_blocks([0, 1]).distinct, 2);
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
