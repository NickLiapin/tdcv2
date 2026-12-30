//! What a `<distinct>` and a `<uniq>` need to know of a member to draw its cell again, on columns
//! built in memory.
//!
//! Both kinds of group ask the same questions — may this cell be drawn again, on which stream, held
//! to which case — so they are answered here, once: for the sequences of a config-level group and
//! for the fields of one record. The streaming engines ask them of a column that answers row by row
//! (`stream::GroupMember`), with the same streams behind the answers.

use std::collections::BTreeMap;

use super::distinct_shares::{self, FreeToRedraw, Picks, Stands};
use super::memory::{cell_text, Env};
use super::per_row::Stream;
use super::redraw::Cell;
use super::EngineResult;
use crate::model::{Field, Gen, SequenceSpec};
use crate::sequence::composed::is_scalar;
use crate::sequence::distinct_repair::{cell_gens, Firmness, MissingText};
use crate::sequence::instants;
use crate::sequence::settled_cells::Drawn;
use crate::sequence::uniq_redraw::UniqCells;

type Columns = BTreeMap<String, Vec<Option<String>>>;

/// One sequence of a config-level group: how a cell of it is drawn again.
pub(super) struct GroupMember<'c> {
    pub spec: &'c SequenceSpec,
    /// What `missing=` prints in its cell.
    pub missed: MissingText,
    flagged: bool,
    /// The number of each row among the rows the member has.
    places: Vec<Option<usize>>,
    stands: Stands,
    free: FreeToRedraw,
    picks: Picks,
}

/// The members of `group` that have a column, in the order of the config.
pub(super) fn group_members<'c>(
    group: &[String],
    env: &Env<'c>,
    columns: &Columns,
    one_row: bool,
) -> EngineResult<Vec<GroupMember<'c>>> {
    let config = env.config;
    let fellows: Vec<&SequenceSpec> = group.iter().filter_map(|n| config.sequence(n)).collect();
    let read = distinct_shares::read_by_fellows(&fellows, config.inject.as_deref());
    let mut members = Vec::new();
    for spec in fellows.into_iter().filter(|spec| is_scalar(spec)) {
        let Some(column) = columns.get(&spec.name) else {
            continue;
        };
        let mut filled = 0;
        let places = column.iter().map(|value| {
            value.as_ref()?;
            filled += 1;
            Some(filled - 1)
        });
        let places = places.collect();
        let mut stream = Stream::new(&config.seed, &spec.name)
            .dealt_whole_run(distinct_shares::in_uniq_group(config, &spec.name));
        stream.one_row = one_row;
        let pick = distinct_shares::pick_deck_of(spec)?;
        members.push(GroupMember {
            spec,
            missed: MissingText::of(cell_gens(spec))?,
            flagged: cell_gens(spec).into_iter().any(has_flag),
            places,
            stands: Stands::of(spec, read.contains(&spec.name), env)?,
            free: FreeToRedraw::of(spec, read.contains(&spec.name), env)?,
            picks: Picks::of(pick, filled, &stream, &env.joint_decks.borrow())?,
        });
    }
    Ok(members)
}

impl GroupMember<'_> {
    /// The case, or the length group, this row was dealt.
    fn pick_at(&self, row: usize) -> Option<usize> {
        self.picks.at(self.places[row]?)
    }

    pub fn firmness_at(&self, row: usize, columns: &Columns) -> Firmness {
        let subject = |on: &str| cell_text(columns, on, row).unwrap_or_default();
        self.stands.at(self.pick_at(row), subject)
    }

    /// May a `<uniq>` draw this cell again?
    fn free_at(&self, row: usize, columns: &Columns) -> bool {
        let subject = |on: &str| cell_text(columns, on, row).unwrap_or_default();
        self.free.at(self.pick_at(row), subject)
    }

    /// The cell of this row drawn again, on the stream `tag` names: the one the streaming engines
    /// redraw it on. `keep` holds it to what the row was dealt, so that the redraw moves no share.
    pub fn redraw(
        &self,
        row: usize,
        tag: &str,
        keep: bool,
        env: &Env,
        columns: &Columns,
    ) -> EngineResult<Drawn> {
        let cell = Cell {
            seed: &env.config.seed,
            stream_id: &format!("{}#{tag}", self.spec.name),
            row,
            env,
            siblings: env,
        };
        cell.of_sequence(self.spec, columns, self.pick_at(row).filter(|_| keep))
    }
}

/// One field of a record, on the rows the record has: how a cell of it is drawn again.
pub(super) struct RecordField<'f> {
    pub field: &'f Field,
    /// The sequence's stream: the seed, the rows its fields were built over, and how.
    stream: &'f Stream,
    id: String,
    pub missed: MissingText,
    pub firmness: Firmness,
    /// May a `uniq="true"` draw its cells again?
    free: bool,
    picks: Picks,
}

impl<'f> RecordField<'f> {
    /// `built` is how many rows the record has.
    pub fn of(
        record: &str,
        field: &'f Field,
        built: usize,
        stream: &'f Stream,
        env: &Env,
    ) -> EngineResult<Self> {
        let id = format!("{record}.{}", field.name);
        let pick = distinct_shares::pick_deck_of_gen(&field.gen, &id)?;
        Ok(Self {
            field,
            stream,
            missed: MissingText::of([&field.gen])?,
            firmness: distinct_shares::firmness_of_gen(&field.gen, env)?,
            free: distinct_shares::free_gen(&field.gen, env)? == Some(true),
            picks: Picks::of(pick, built, stream, &env.joint_decks.borrow())?,
            id,
        })
    }

    /// As [`GroupMember::redraw`], for the `k`-th row the record has.
    pub fn redraw(&self, k: usize, tag: &str, keep: bool, env: &Env) -> EngineResult<Drawn> {
        let cell = Cell {
            seed: &self.stream.seed,
            stream_id: &format!("{}#{tag}", self.id),
            row: self.stream.row_at(k),
            env,
            siblings: env,
        };
        let pick = self.picks.at(k).filter(|_| keep);
        let gen = distinct_shares::keeping_pick(&self.field.gen, pick);
        let mut own = Vec::new();
        let (value, _) = cell.of_gen(&gen, &mut cell.generator(), Some(&mut own))?;
        Ok(Drawn {
            value,
            instant: instants::only(&own),
            ..Drawn::default()
        })
    }
}

/// A cell with a flag column beside it stays: the flag says whether THIS draw was an anomaly.
pub(super) fn has_flag(gen: &Gen) -> bool {
    gen.attr("anomaly_flag")
        .is_some_and(|name| !name.trim().is_empty())
}

/// The name of the stream a `uniq` draws a cell again on.
pub(super) fn uniq_tag(attempt: usize) -> String {
    format!("uq{attempt}")
}

/// A redraw that left a blank gives no record a value.
pub(super) fn unless_blank(drawn: Drawn, missed: &MissingText) -> Option<Drawn> {
    (!drawn.value.is_empty() && !missed.is(&drawn.value)).then_some(drawn)
}

/// The cells of a `<uniq>` group, over the `rows` that hold a record.
pub(super) struct GroupCells<'g, 'c, 'e> {
    pub members: &'g [GroupMember<'c>],
    pub rows: &'g [usize],
    pub columns: &'g Columns,
    pub env: &'g Env<'e>,
}

impl UniqCells for GroupCells<'_, '_, '_> {
    fn at(&self, m: usize, k: usize) -> EngineResult<String> {
        let name = &self.members[m].spec.name;
        Ok(self.columns[name][self.rows[k]].clone().unwrap_or_default())
    }

    fn free(&self, m: usize, k: usize) -> EngineResult<bool> {
        let (member, row) = (&self.members[m], self.rows[k]);
        let value = self.columns[&member.spec.name][row].as_deref();
        let filled = value.is_some_and(|text| !text.is_empty() && !member.missed.is(text));
        Ok(filled && !member.flagged && member.free_at(row, self.columns))
    }

    fn pick(&self, m: usize, k: usize) -> EngineResult<Option<usize>> {
        Ok(self.members[m].pick_at(self.rows[k]))
    }

    fn redraw(&self, m: usize, k: usize, attempt: usize) -> EngineResult<Option<Drawn>> {
        let (member, tag) = (&self.members[m], uniq_tag(attempt));
        let drawn = member.redraw(self.rows[k], &tag, true, self.env, self.columns)?;
        Ok(unless_blank(drawn, &member.missed))
    }
}

/// The cells of a record under `uniq="true"`.
pub(super) struct RecordCells<'g, 'f, 'e> {
    pub fields: &'g [RecordField<'f>],
    pub columns: &'g [Vec<String>],
    /// The fields that belong to their rows.
    pub kept: &'g [bool],
    pub env: &'g Env<'e>,
}

impl UniqCells for RecordCells<'_, '_, '_> {
    fn at(&self, m: usize, k: usize) -> EngineResult<String> {
        Ok(self.columns[m][k].clone())
    }

    fn free(&self, m: usize, k: usize) -> EngineResult<bool> {
        let (field, value) = (&self.fields[m], &self.columns[m][k]);
        Ok(!self.kept[m]
            && field.free
            && !has_flag(&field.field.gen)
            && !value.is_empty()
            && !field.missed.is(value))
    }

    fn pick(&self, m: usize, k: usize) -> EngineResult<Option<usize>> {
        Ok(self.fields[m].picks.at(k))
    }

    fn redraw(&self, m: usize, k: usize, attempt: usize) -> EngineResult<Option<Drawn>> {
        let field = &self.fields[m];
        let drawn = field.redraw(k, &uniq_tag(attempt), true, self.env)?;
        Ok(unless_blank(drawn, &field.missed))
    }
}
