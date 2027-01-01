//! What a `<distinct>` and a `<uniq>` need to know of a member to draw its cell again, on columns
//! built in memory.
//!
//! Both kinds of group ask the same questions — may this cell be drawn again, on which stream, held
//! to what its row was dealt — so they are answered here, once: for the sequences of a config-level
//! group and for the fields of one record. The streaming engines ask them of a column that answers
//! row by row (`stream::GroupMember`), with the same [`Stance`] and the same streams behind the
//! answers.

use std::cell::RefCell;
use std::collections::BTreeMap;
use std::rc::Rc;

use super::dealt_parts::{parts_of_cell, CellParts, KnownFirmness};
use super::distinct_shares::{self, Picks, Stands};
use super::held_elements::{Dealt, HeldAt, HeldColumn};
use super::memory::{cell_text, Beside, Env};
use super::per_row::Stream;
use super::redraw::Cell;
use super::EngineResult;
use crate::format::whitespace::Trimmed;
use crate::model::{CasePart, Field, Gen, SequenceSpec, Source};
use crate::sequence::composed::is_scalar;
use crate::sequence::distinct_repair::{cell_gens, Firmness, Keep, MissingText};
use crate::sequence::instants;
use crate::sequence::settled_cells::Drawn;
use crate::sequence::uniq_redraw::{Kept, UniqCells};

type Columns = BTreeMap<String, Vec<Option<String>>>;

/// One cell of a member: how it stands on its row, and what it was dealt.
pub(super) struct Stance<'c> {
    pub firmness: Firmness,
    /// The most a redraw of the cell can keep.
    pub keeps: Keep,
    dealt: Dealt,
    /// Its parts, when it has any to tell apart.
    cell: Option<CellParts<'c>>,
}

impl<'c> Stance<'c> {
    /// `subject` reads a column of the row.
    pub fn of(
        spec: &SequenceSpec,
        stands: &Stands,
        dealt: Dealt,
        cell: Option<CellParts<'c>>,
        subject: impl FnOnce(&str) -> String,
    ) -> Self {
        let Some(parts) = &cell else {
            return Self {
                firmness: stands.at(dealt.pick, subject),
                keeps: keeps_of(spec, &dealt),
                dealt,
                cell,
            };
        };
        let loosest = parts.loosest();
        Self {
            firmness: match stands {
                // A fellow member reads it.
                Stands::Always(firmness) => *firmness,
                // Which case a mix deals is a share, whatever stands in the case.
                _ if !parts.cases.is_empty() => loosest.max(Firmness::Dealt),
                _ => loosest,
            },
            keeps: match loosest {
                Firmness::Fixed => Keep::Nothing,
                _ => Keep::Dealt,
            },
            dealt,
            cell,
        }
    }

    /// What the cell keeps when a `<uniq>` draws it again.
    pub fn kept(&self) -> Kept {
        match &self.cell {
            Some(cell) => cell.kept(),
            None => Kept::whole(self.dealt.kept()),
        }
    }

    /// The cell drawn again, with as much kept.
    pub fn redraw(
        &self,
        spec: &SequenceSpec,
        cell: &Cell,
        columns: &dyn Beside,
        keep: Keep,
    ) -> EngineResult<Drawn> {
        match &self.cell {
            Some(parts) if keep == Keep::Dealt => cell.of_loosest(parts, columns),
            _ if keep == Keep::Nothing => cell.of_sequence(spec, columns, &Dealt::default()),
            _ => cell.of_sequence(spec, columns, &self.dealt),
        }
    }
}

/// The most a redraw of a cell without parts can keep: nothing when its case is plain text.
fn keeps_of(spec: &SequenceSpec, dealt: &Dealt) -> Keep {
    let case = match &spec.source {
        Source::Mix(mix) => dealt.pick.and_then(|pick| mix.cases.get(pick)),
        _ => None,
    };
    let drawn = |part: &CasePart| matches!(part, CasePart::Gen(_));
    let literal = case.is_some_and(|case| !case.parts.iter().any(drawn));
    match literal || !dealt.any() {
        true => Keep::Nothing,
        false => Keep::Pick,
    }
}

/// One sequence of a config-level group: how a cell of it is drawn again.
pub(super) struct GroupMember<'c> {
    pub spec: &'c SequenceSpec,
    /// What `missing=` prints in its cell.
    pub missed: MissingText,
    flagged: bool,
    /// The number of each row among the rows the member has.
    places: Vec<Option<usize>>,
    stands: Stands,
    known: KnownFirmness,
    picks: Picks,
    held: Option<Rc<HeldColumn>>,
    /// The stream of its one generator, when it has one.
    stream_id: String,
    /// The last cell asked for: a cell is drawn again many times.
    last: RefCell<Option<(usize, Rc<Stance<'c>>)>>,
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
        let mut rows = Vec::new();
        let places = column.iter().enumerate().map(|(row, value)| {
            value.as_ref()?;
            rows.push(row);
            Some(rows.len() - 1)
        });
        let places = places.collect();
        let filled = rows.len();
        let mut stream = Stream::new(&config.seed, &spec.name)
            .dealt_whole_run(distinct_shares::in_uniq_group(config, &spec.name));
        stream.one_row = one_row;
        let pick = distinct_shares::pick_deck_of(spec)?;
        let (held, stream_id) = match distinct_shares::own_gen_of(spec) {
            Some((gen, id)) => {
                let mut own = Stream::with_rows(&config.seed, &id, rows);
                own.one_row = one_row;
                (HeldColumn::of(gen, own, filled, env)?, id)
            }
            None => (None, String::new()),
        };
        members.push(GroupMember {
            spec,
            missed: MissingText::of(cell_gens(spec))?,
            flagged: cell_gens(spec).into_iter().any(has_flag),
            places,
            stands: Stands::of(spec, read.contains(&spec.name), env)?,
            known: KnownFirmness::default(),
            picks: Picks::of(pick, filled, &stream, &env.joint_decks.borrow())?,
            held,
            stream_id,
            last: RefCell::new(None),
        });
    }
    Ok(members)
}

impl<'c> GroupMember<'c> {
    /// The cell of one row.
    pub fn on_row(&self, row: usize, env: &Env, columns: &Columns) -> EngineResult<Rc<Stance<'c>>> {
        if let Some((held, stance)) = self.last.borrow().as_ref() {
            if *held == row {
                return Ok(stance.clone());
            }
        }
        let subject = |on: &str| cell_text(columns, on, row).unwrap_or_default();
        let dealt = env.parts_dealt(&self.spec.name, row);
        let cell = match dealt {
            Some(dealt) => Some(parts_of_cell(self.spec, dealt, &subject, &self.known, env)?),
            None => None,
        };
        let id = &self.stream_id;
        let own = self.places[row].map(|at| dealt_at(&self.picks, self.held.as_ref(), id, at, env));
        let own = own.unwrap_or_default();
        let stance = Rc::new(Stance::of(self.spec, &self.stands, own, cell, subject));
        *self.last.borrow_mut() = Some((row, stance.clone()));
        Ok(stance)
    }

    /// The cell of this row drawn again, on the stream `tag` names: the one the streaming engines
    /// redraw it on.
    pub fn redraw(
        &self,
        row: usize,
        tag: &str,
        keep: Keep,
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
        let stance = self.on_row(row, env, columns)?;
        stance.redraw(self.spec, &cell, columns, keep)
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
    picks: Picks,
    held: Option<Rc<HeldColumn>>,
}

/// What the cell at a place of a column was dealt before anything in it was drawn.
fn dealt_at(
    picks: &Picks,
    held: Option<&Rc<HeldColumn>>,
    stream_id: &str,
    place: usize,
    env: &Env,
) -> Dealt {
    let at = |column: &Rc<HeldColumn>| {
        HeldAt::Place(column.clone(), place, env.was_eligible(stream_id, place))
    };
    Dealt {
        pick: picks.at(place),
        held: held.map(at),
    }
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
            picks: Picks::of(pick, built, stream, &env.joint_decks.borrow())?,
            held: HeldColumn::of(&field.gen, stream.named(&id), built, env)?,
            id,
        })
    }

    /// The most a redraw of the cell of the `k`-th row can keep.
    pub fn keeps(&self, k: usize, env: &Env) -> Keep {
        match self.dealt(k, env).any() {
            true => Keep::Pick,
            false => Keep::Nothing,
        }
    }

    fn dealt(&self, k: usize, env: &Env) -> Dealt {
        dealt_at(&self.picks, self.held.as_ref(), &self.id, k, env)
    }

    /// As [`GroupMember::redraw`], for the `k`-th row the record has.
    pub fn redraw(&self, k: usize, tag: &str, keep: Keep, env: &Env) -> EngineResult<Drawn> {
        let cell = Cell {
            seed: &self.stream.seed,
            stream_id: &format!("{}#{tag}", self.id),
            row: self.stream.row_at(k),
            env,
            siblings: env,
        };
        let kept = match keep {
            Keep::Nothing => Dealt::default(),
            _ => self.dealt(k, env),
        };
        let mut own = Vec::new();
        let gen = &self.field.gen;
        let value = cell.keeping(gen, &kept, &mut cell.generator(), Some(&mut own))?;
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
        .is_some_and(|name| !name.trimmed().is_empty())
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
        if !filled || member.flagged {
            return Ok(false);
        }
        let stance = member.on_row(row, self.env, self.columns)?;
        Ok(stance.firmness == Firmness::Drawn)
    }

    fn kept(&self, m: usize, k: usize) -> EngineResult<Kept> {
        let stance = self.members[m].on_row(self.rows[k], self.env, self.columns)?;
        Ok(stance.kept())
    }

    fn redraw(&self, m: usize, k: usize, attempt: usize) -> EngineResult<Option<Drawn>> {
        let (member, tag) = (&self.members[m], uniq_tag(attempt));
        let drawn = member.redraw(self.rows[k], &tag, Keep::Dealt, self.env, self.columns)?;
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
            && field.firmness == Firmness::Drawn
            && !has_flag(&field.field.gen)
            && !value.is_empty()
            && !field.missed.is(value))
    }

    fn kept(&self, m: usize, k: usize) -> EngineResult<Kept> {
        Ok(Kept::whole(self.fields[m].dealt(k, self.env).kept()))
    }

    fn redraw(&self, m: usize, k: usize, attempt: usize) -> EngineResult<Option<Drawn>> {
        let field = &self.fields[m];
        let drawn = field.redraw(k, &uniq_tag(attempt), Keep::Pick, self.env)?;
        Ok(unless_blank(drawn, &field.missed))
    }
}
