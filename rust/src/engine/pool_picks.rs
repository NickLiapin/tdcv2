//! Which member of a pool a reference hands each row, alone or in a group.

use std::cell::{Ref, RefCell};
use std::collections::BTreeMap;

use super::memory::{cell_text, uniq_group_message};
use super::{invalid, row_pool, EngineResult};
use crate::expr::evaluate as expr;
use crate::expr::match_key::match_key;
use crate::prng::seekable;
use crate::sequence::pool::{self, PoolTable};
use crate::sequence::pool_uniq::{different_picks, PickedRows, Picks};

type Columns = BTreeMap<String, Vec<Option<String>>>;

/// What the rows of a run hold: the text of each column, and the elements of the lists.
#[derive(Clone, Copy)]
pub(super) struct Cells<'a> {
    pub columns: &'a Columns,
    pub lists: &'a row_pool::Lists,
}

impl Cells<'_> {
    fn text(&self, name: &str, row: usize) -> String {
        self.columns
            .get(name)
            .and_then(|c| c.get(row).cloned().flatten())
            .unwrap_or_default()
    }

    fn items(&self, name: &str, row: usize) -> Option<Vec<String>> {
        let cell = |n: &str| cell_text(self.columns, n, row);
        self.lists.at(name, row, &cell)
    }
}

/// A reference to a pool, and what its `filter=` asks.
pub(super) struct Reference<'t> {
    name: String,
    pool: String,
    table: &'t PoolTable,
    filter: String,
    all: Vec<usize>,
    /// `field == Column`, and the members by what they have in the field.
    equality: Option<(String, BTreeMap<String, Vec<usize>>)>,
}

impl<'t> Reference<'t> {
    pub fn new(
        name: &str,
        pool: &str,
        table: &'t PoolTable,
        filter: &str,
        is_column: &dyn Fn(&str) -> bool,
    ) -> Self {
        let equality = if filter.is_empty() {
            None
        } else {
            pool::parse_equality_filter(filter, table, is_column)
        };
        Self {
            name: name.to_string(),
            pool: pool.to_string(),
            table,
            filter: filter.to_string(),
            all: (0..table.count).collect(),
            equality: equality
                .map(|(field, column)| (column, pool::bucket_by_field(table, &field))),
        }
    }

    /// The members row `row` may draw from, all of them or what the filter leaves, and what the
    /// filter read there.
    fn eligible(
        &self,
        cells: Cells<'_>,
        row: usize,
        fellows: &Fellows<'_, '_>,
    ) -> EngineResult<(Vec<usize>, String)> {
        if self.filter.is_empty() {
            return Ok((self.all.clone(), String::new()));
        }
        if let Some((column, buckets)) = &self.equality {
            let wanted = fellows
                .text(column)
                .unwrap_or_else(|| cells.text(column, row));
            let found = buckets.get(&match_key(&wanted)).cloned();
            return Ok((
                found.unwrap_or_default(),
                format!(" ({column}=\"{wanted}\")"),
            ));
        }
        let read = RefCell::new(BTreeMap::new());
        let mut found = Vec::new();
        for &member in &self.all {
            let scope = MemberScope {
                cells,
                fellows,
                table: self.table,
                member,
                row,
                read: &read,
            };
            if expr::as_condition(&self.filter, &scope)? {
                found.push(member);
            }
        }
        let detail = pool::row_values_detail(&read.borrow());
        Ok((found, detail))
    }

    /// The same members; an error when there are none.
    fn candidates(
        &self,
        cells: Cells<'_>,
        row: usize,
        fellows: &Fellows<'_, '_>,
    ) -> EngineResult<Vec<usize>> {
        let (found, detail) = self.eligible(cells, row, fellows)?;
        if found.is_empty() {
            return invalid(&pool::no_candidate_message(
                &self.pool,
                &self.filter,
                row,
                &detail,
            ));
        }
        Ok(found)
    }

    /// The member row `row` takes when no group has a say.
    pub fn pick(&self, seed: &str, cells: Cells<'_>, row: usize) -> EngineResult<usize> {
        let candidates = self.candidates(cells, row, &Fellows::none())?;
        Ok(self.draw(seed, &candidates, row, None))
    }

    /// Draw one of `candidates` for row `row`, on the reference's own stream.
    ///
    /// A group's repair is a NEW stream named for the attempt, so a reference in no group produces
    /// exactly what it always did. Both names are part of the cross-language contract.
    fn draw(&self, seed: &str, candidates: &[usize], row: usize, attempt: Option<&str>) -> usize {
        let mut stream = pool::ref_stream(&self.name);
        if let Some(attempt) = attempt {
            stream = format!("{stream}#{attempt}");
        }
        let slot = seekable::next_int(seed, &stream, row as i32, candidates.len() as i32) as usize;
        candidates.get(slot).copied().unwrap_or(0)
    }
}

/// The fields of a group's references, on the row being picked.
///
/// `filter="dept == Lead.dept"` asks for the member `Lead` takes on this row, and while the group
/// is being settled no column says that yet.
struct Fellows<'g, 't> {
    refs: &'g [Reference<'t>],
    /// The members picked so far on the row, in the order of the references.
    picks: RefCell<Picks>,
}

impl<'t> Fellows<'_, 't> {
    fn none() -> Self {
        Self::of(&[])
    }
}

impl<'g, 't> Fellows<'g, 't> {
    fn of(refs: &'g [Reference<'t>]) -> Self {
        Self {
            refs,
            picks: RefCell::new(Picks::new()),
        }
    }

    /// The table and the field `column` stands for, and the member taken; `None` for no member.
    fn at<'n>(&self, column: &'n str) -> Option<(&'t PoolTable, &'n str, Option<usize>)> {
        let (m, field) = field_of(self.refs, column)?;
        let picked = self.picks.borrow().get(m).copied();
        let member = picked.and_then(|pick| usize::try_from(pick).ok());
        Some((self.refs[m].table, field, member))
    }

    fn has(&self, column: &str) -> bool {
        self.at(column).is_some()
    }

    /// `None` for a name that is no field of a reference of the group.
    fn text(&self, column: &str) -> Option<String> {
        let (table, field, member) = self.at(column)?;
        let cell = member.and_then(|m| table.columns.get(field)?.get(m).cloned());
        Some(cell.unwrap_or_default())
    }

    fn items(&self, column: &str) -> Option<Vec<String>> {
        let (table, field, member) = self.at(column)?;
        match member {
            Some(member) => table.items(field, member),
            None => table.lists.contains_key(field).then(Vec::new),
        }
    }
}

/// Which of `refs` the name `Ref.field` stands for, and the field.
fn field_of<'n>(refs: &[Reference<'_>], column: &'n str) -> Option<(usize, &'n str)> {
    let (name, field) = column.split_once('.')?;
    let m = refs.iter().position(|r| r.name == name)?;
    refs[m]
        .table
        .columns
        .contains_key(field)
        .then_some((m, field))
}

/// The references of a config-level group.
#[derive(Default)]
pub(super) struct Group<'t> {
    refs: Vec<Reference<'t>>,
    /// The rows each of them has a member on: a `parent=` narrows them.
    masks: Vec<Vec<bool>>,
}

impl<'t> Group<'t> {
    pub fn len(&self) -> usize {
        self.refs.len()
    }

    pub fn add(
        &mut self,
        name: &str,
        pool: &str,
        table: &'t PoolTable,
        filter: &str,
        columns: &Columns,
        mask: Vec<bool>,
    ) {
        let is_column = |n: &str| columns.contains_key(n) || field_of(&self.refs, n).is_some();
        let added = Reference::new(name, pool, table, filter, &is_column);
        self.refs.push(added);
        self.masks.push(mask);
    }

    fn covers(&self, m: usize, row: usize) -> bool {
        self.masks[m].get(row).copied().unwrap_or(false)
    }

    /// `<distinct>` around the references: the member each takes, by its name; -1 for none.
    ///
    /// A record has no value of its own to compare — `${{Doctor}}` is not a string — so the group
    /// keeps its promise by IDENTITY: no two of its references hand one row the same member.
    /// Settled here, while the members are being picked, rather than on the finished columns: a
    /// column declared after the group must read the repaired value, not the one about to collide.
    ///
    /// A collision is not retried blindly. The candidate set is known, so the member is drawn again
    /// from the candidates this row has not already given away.
    pub fn distinct(
        &self,
        cells: Cells<'_>,
        count: usize,
        seed: &str,
    ) -> EngineResult<BTreeMap<String, Vec<isize>>> {
        let mut settled = vec![vec![-1isize; count]; self.refs.len()];
        let fellows = Fellows::of(&self.refs);
        for row in 0..count {
            fellows.picks.borrow_mut().clear();
            for (m, r) in self.refs.iter().enumerate() {
                // A row this reference does not cover prints nothing, so it takes nothing:
                // counting it would let an absent column narrow a present one.
                if !self.covers(m, row) {
                    fellows.picks.borrow_mut().push(-1);
                    continue;
                }
                let candidates = r.candidates(cells, row, &fellows)?;
                let mut pick = r.draw(seed, &candidates, row, None);
                let taken = |m: &usize| fellows.picks.borrow().contains(&(*m as isize));
                if taken(&pick) {
                    let free: Vec<usize> =
                        candidates.iter().copied().filter(|m| !taken(m)).collect();
                    if free.is_empty() {
                        return invalid(&format!(
                            "<distinct> across sequences: row {row} has no member left for \
                             \"{}\" — the sequences in this group have taken every candidate the \
                             pool offers. A group of {} references needs {} members to choose from.",
                            r.name,
                            self.refs.len(),
                            self.refs.len()
                        ));
                    }
                    pick = r.draw(seed, &free, row, Some("ed1"));
                }
                fellows.picks.borrow_mut().push(pick as isize);
                settled[m][row] = pick as isize;
            }
        }
        Ok(self.by_name(settled))
    }

    /// `<uniq>` around the references: no two ROWS take the same combination of members.
    ///
    /// A row that repeats an earlier one is handed other members, see
    /// [`crate::sequence::pool_uniq`], and the fields follow for free: a field is a pure function
    /// of the member.
    pub fn uniq(
        &self,
        cells: Cells<'_>,
        count: usize,
        seed: &str,
    ) -> EngineResult<BTreeMap<String, Vec<isize>>> {
        // As for scalars: only a row where every reference is absent has no combination, and an
        // absent one stays absent on its row.
        let rows: Vec<usize> = (0..count)
            .filter(|row| (0..self.refs.len()).any(|m| self.covers(m, *row)))
            .collect();
        let named = self
            .refs
            .iter()
            .map(|r| {
                let names = cells.columns.keys().map(String::as_str);
                names.filter(|name| r.filter.contains(name)).collect()
            })
            .collect();
        let combinations = Combinations {
            group: self,
            cells,
            seed,
            rows: &rows,
            fellows: Fellows::of(&self.refs),
            named,
        };
        let (picks, placed) = different_picks(&combinations)?;
        if placed < rows.len() {
            let names: Vec<&str> = self.refs.iter().map(|r| r.name.as_str()).collect();
            return invalid(&uniq_group_message(&names.join(" × "), rows.len(), placed));
        }
        let mut settled = vec![vec![-1isize; count]; self.refs.len()];
        for (row, picked) in rows.iter().zip(picks) {
            for (column, member) in settled.iter_mut().zip(picked) {
                column[*row] = member;
            }
        }
        Ok(self.by_name(settled))
    }

    fn by_name(&self, settled: Vec<Vec<isize>>) -> BTreeMap<String, Vec<isize>> {
        let names = self.refs.iter().map(|r| r.name.clone());
        names.zip(settled).collect()
    }
}

/// What each row of a `<uniq>` group may have.
struct Combinations<'a, 't> {
    group: &'a Group<'t>,
    cells: Cells<'a>,
    seed: &'a str,
    rows: &'a [usize],
    fellows: Fellows<'a, 't>,
    /// The columns each filter names. What it lets through depends on them, and on nothing else of
    /// the row.
    named: Vec<Vec<&'a str>>,
}

impl PickedRows for Combinations<'_, '_> {
    fn count(&self) -> usize {
        self.rows.len()
    }

    fn draw(&self, k: usize, attempt: usize) -> EngineResult<Option<Picks>> {
        let row = self.rows[k];
        self.fellows.picks.borrow_mut().clear();
        for (m, r) in self.group.refs.iter().enumerate() {
            let mut pick = -1;
            if self.group.covers(m, row) {
                pick = if attempt == 0 {
                    let among = r.candidates(self.cells, row, &self.fellows)?;
                    r.draw(self.seed, &among, row, None)
                } else {
                    let (among, _) = r.eligible(self.cells, row, &self.fellows)?;
                    if among.is_empty() {
                        return Ok(None);
                    }
                    r.draw(self.seed, &among, row, Some(&format!("uq{attempt}")))
                } as isize;
            }
            self.fellows.picks.borrow_mut().push(pick);
        }
        let picks: Ref<'_, Picks> = self.fellows.picks.borrow();
        Ok(Some(picks.clone()))
    }

    fn every(&self, k: usize) -> EngineResult<Vec<Picks>> {
        let row = self.rows[k];
        let mut found = vec![Picks::new()];
        for (m, r) in self.group.refs.iter().enumerate() {
            let mut longer = Vec::new();
            for picks in found {
                let mut among = vec![-1];
                if self.group.covers(m, row) {
                    self.fellows.picks.replace(picks.clone());
                    let (members, _) = r.eligible(self.cells, row, &self.fellows)?;
                    among = members.into_iter().map(|one| one as isize).collect();
                }
                longer.extend(among.into_iter().map(|one| {
                    let mut next = picks.clone();
                    next.push(one);
                    next
                }));
            }
            found = longer;
        }
        Ok(found)
    }

    fn kind(&self, k: usize) -> Vec<Option<String>> {
        let row = self.rows[k];
        let mut kind = Vec::new();
        for (m, names) in self.named.iter().enumerate() {
            let covered = self.group.covers(m, row);
            kind.push(covered.then(String::new));
            for name in names.iter().filter(|_| covered) {
                kind.push(cell_text(self.cells.columns, name, row));
                let items = self.cells.items(name, row);
                kind.push(items.as_ref().map(|items| items.len().to_string()));
                kind.extend(items.into_iter().flatten().map(Some));
            }
        }
        kind
    }
}

/// A candidate member's fields first, then the row's columns.
///
/// A qualified `Pool.field` always means the member's field — the escape hatch
/// TDC232 points at. A name that is both a field and a column is refused by the
/// validator, so this never has to guess.
struct MemberScope<'a> {
    cells: Cells<'a>,
    fellows: &'a Fellows<'a, 'a>,
    table: &'a PoolTable,
    member: usize,
    row: usize,
    /// The ROW columns the filter actually read, and what they held — see
    /// [`pool::row_values_detail`]. Shared across the candidates, because the
    /// row's values are the same for all of them.
    read: &'a RefCell<BTreeMap<String, String>>,
}

impl MemberScope<'_> {
    /// The member's field `name` stands for, qualified or not.
    fn field_name<'n>(&self, name: &'n str) -> Option<&'n str> {
        let field = name
            .strip_prefix(self.table.name.as_str())
            .and_then(|rest| rest.strip_prefix('.'))
            .unwrap_or(name);
        self.table.columns.contains_key(field).then_some(field)
    }

    fn field(&self, name: &str) -> Option<String> {
        let column = self.table.columns.get(self.field_name(name)?)?;
        Some(column.get(self.member).cloned().unwrap_or_default())
    }
}

impl expr::Scope for MemberScope<'_> {
    fn has(&self, name: &str) -> bool {
        self.field_name(name).is_some()
            || self.fellows.has(name)
            || self.cells.columns.contains_key(name)
    }

    fn value(&self, name: &str) -> String {
        if let Some(found) = self.field(name) {
            return found;
        }
        let fellow = self.fellows.text(name);
        if fellow.is_none() && !self.cells.columns.contains_key(name) {
            return String::new();
        }
        let value = fellow.unwrap_or_else(|| self.cells.text(name, self.row));
        self.read
            .borrow_mut()
            .insert(name.to_string(), value.clone());
        value
    }

    /// The same places, asked for the elements. The row's column is read as text too, so that the
    /// refusal for "nobody matched" can say what it held.
    fn list(&self, name: &str) -> Option<Vec<String>> {
        if let Some(field) = self.field_name(name) {
            return self.table.items(field, self.member);
        }
        let items = if self.fellows.has(name) {
            self.fellows.items(name)
        } else {
            self.cells.items(name, self.row)
        }?;
        self.value(name);
        Some(items)
    }
}
