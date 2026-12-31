//! Where a `${{…}}` name gets its value: the sequence that makes it, and what is stepped through
//! on the way there — a pool reference, a compound sequence, a pool built for the row.

use std::rc::Rc;

use crate::format::whitespace::{self, Trimmed};
use crate::model::{Branch, Gen, Item, PoolSpec, RowPoolSpec, SequenceSpec, Source};

/// What makes the value of a [`Named`].
#[derive(Clone, Copy)]
pub enum MadeBy<'a> {
    Spec(&'a SequenceSpec),
    /// A named field of a compound sequence.
    Field(&'a Gen),
    /// A fixed text a compound sequence names.
    Text(&'a str),
}

/// A name something can read, seen where it stands: a sequence, or one field of one.
#[derive(Clone, Copy)]
pub struct Named<'a> {
    pub name: &'a str,
    pub made_by: MadeBy<'a>,
}

/// The names that stand beside each other. A row of a pool built inside the rows reads its
/// fellows first and the row's own columns after them, which is why this is a list to look
/// through and not the config's own.
pub type Scope<'a> = Rc<Vec<Named<'a>>>;

/// A sequence that hands a row a record rather than a value.
pub struct Step<'a> {
    pub owner: Named<'a>,
    /// The names it stands among.
    pub scope: Scope<'a>,
    /// The pool with a lifetime its record comes from: on some rows it may have no members.
    pub pool: Option<&'a RowPoolSpec>,
}

/// The name to type, and the names it stands among.
pub struct ColumnSource<'a> {
    pub name: String,
    pub scope: Scope<'a>,
    /// The steps taken to get to them, outermost first.
    pub via: Vec<Step<'a>>,
    /// A per-row pool's field: the column is a LIST of what `name` would be.
    pub list: bool,
    /// The type of a column the engine itself makes, which no sequence declares.
    pub made: Option<&'static str>,
}

impl<'a> Named<'a> {
    pub fn gen(&self) -> Option<&'a Gen> {
        match self.made_by {
            MadeBy::Spec(spec) => spec.gen(),
            MadeBy::Field(gen) => Some(gen),
            MadeBy::Text(_) => None,
        }
    }

    /// The generators an `if=` chooses between, row by row.
    pub fn branches(&self) -> Option<&'a [Branch]> {
        match self.made_by {
            MadeBy::Spec(SequenceSpec {
                source: Source::Branches(branches, _),
                ..
            }) => Some(branches),
            _ => None,
        }
    }

    /// Is it left out of some rows by a `parent=`?
    pub fn filtered(&self) -> bool {
        matches!(self.made_by, MadeBy::Spec(spec) if spec.parent.is_some())
    }

    /// The pool built inside the rows that this name holds.
    fn row_pool(&self) -> Option<&'a RowPoolSpec> {
        match self.made_by {
            MadeBy::Spec(spec) => spec.row_pool(),
            _ => None,
        }
    }
}

impl<'a> ColumnSource<'a> {
    fn plain(name: &str, scope: &Scope<'a>) -> Self {
        Self {
            name: name.to_string(),
            scope: Rc::clone(scope),
            via: Vec::new(),
            list: false,
            made: None,
        }
    }

    fn past(mut self, step: Step<'a>) -> Self {
        self.via.insert(0, step);
        self
    }

    /// What `name` is, or `None` for a name nothing declares.
    pub fn named(&self) -> Option<Named<'a>> {
        named(&self.name, &self.scope)
    }
}

pub fn scope_of(sequences: &[SequenceSpec]) -> Scope<'_> {
    Rc::new(sequences.iter().map(of_spec).collect())
}

pub fn named<'a>(name: &str, scope: &Scope<'a>) -> Option<Named<'a>> {
    scope.iter().find(|one| one.name == name).copied()
}

/// `name` followed to the sequence that feeds it.
///
/// A plain name is itself; `Ref.field` steps through a pool reference into the pool's own
/// sequences (and on, for `Seen.at.city`), or into a compound sequence's named field. `None` when
/// a step leads nowhere — the caller then falls back to text.
pub fn resolve<'a>(
    name: &str,
    scope: &Scope<'a>,
    pools: &'a [PoolSpec],
) -> Option<ColumnSource<'a>> {
    let Some((head, rest)) = name.split_once('.') else {
        return Some(ColumnSource::plain(name, scope));
    };
    if named(name, scope).is_some() {
        return Some(ColumnSource::plain(name, scope));
    }
    let owner = named(head, scope)?;
    let step = |pool| Step {
        owner,
        scope: Rc::clone(scope),
        pool,
    };

    // `Lines.qty` reads one value per member of the row's own pool: a list of whatever `qty` is.
    if let Some(pool) = owner.row_pool() {
        // What a pool with a lifetime says about its table: how many members, and is it a new one.
        let made = match rest {
            "_length" => Some("int64"),
            "_renewed" => Some("bool"),
            _ => None,
        };
        if made.is_some() {
            return Some(ColumnSource {
                made,
                ..ColumnSource::plain(rest, &Rc::new(Vec::new()))
            });
        }
        let member = resolve(rest, &members_of(pool, scope), pools)?;
        return Some(ColumnSource {
            list: true,
            ..member.past(step(Some(pool)))
        });
    }

    if let Some(gen) = owner.gen().filter(|gen| gen.gen_type == "pool") {
        let wanted = gen.attr_or("value", "").trimmed();
        let holder = named(wanted, scope).and_then(|holder| holder.row_pool());
        let members = match holder {
            Some(pool) => members_of(pool, scope),
            None => scope_of(&pools.iter().find(|pool| pool.name == wanted)?.sequences),
        };
        return Some(resolve(rest, &members, pools)?.past(step(holder)));
    }

    // The field is read as a name of its own, beside the ones it may read.
    let mut beside = vec![field_of(&owner, rest)?];
    beside.extend(scope.iter().copied());
    Some(ColumnSource::plain(rest, &Rc::new(beside)).past(step(None)))
}

/// The sequence whose generator mints the ground-truth column `name`: an `anomaly_flag` or a
/// `<mix flag="…">`, declared nowhere as a sequence of its own.
pub fn flag_owner<'a>(name: &str, scope: &Scope<'a>) -> Option<Named<'a>> {
    scope
        .iter()
        .find(|one| match one.made_by {
            MadeBy::Spec(spec) => match &spec.source {
                Source::Mix(mix) => mix.flag.as_deref().map(whitespace::trim) == Some(name),
                Source::Gen(gen) => writes_flag(gen, name),
                Source::Branches(branches, _) => {
                    branches.iter().any(|branch| writes_flag(&branch.gen, name))
                }
                Source::Fields(fields) => fields.iter().any(|field| writes_flag(&field.gen, name)),
                _ => false,
            },
            MadeBy::Field(gen) => writes_flag(gen, name),
            MadeBy::Text(_) => false,
        })
        .copied()
}

/// Does this generator label its anomalies in the column `name`?
pub fn writes_flag(gen: &Gen, name: &str) -> bool {
    gen.attr("anomaly_flag").map(whitespace::trim) == Some(name)
}

fn of_spec(spec: &SequenceSpec) -> Named<'_> {
    Named {
        name: &spec.name,
        made_by: MadeBy::Spec(spec),
    }
}

/// What a member of a pool built inside the rows can read: its fellows, then the row's columns.
fn members_of<'a>(pool: &'a RowPoolSpec, scope: &Scope<'a>) -> Scope<'a> {
    let mut all: Vec<Named<'a>> = pool.pool.sequences.iter().map(of_spec).collect();
    all.extend(scope.iter().copied());
    Rc::new(all)
}

/// A compound sequence's named field.
fn field_of<'a>(owner: &Named<'a>, wanted: &str) -> Option<Named<'a>> {
    let MadeBy::Spec(spec) = owner.made_by else {
        return None;
    };
    let (name, made_by) = match &spec.source {
        Source::Fields(fields) => fields
            .iter()
            .find(|field| field.name == wanted)
            .map(|field| (&field.name, MadeBy::Field(&field.gen))),
        Source::Items(items) => items.iter().find_map(|item| match item {
            Item::Field(field) if field.name == wanted => {
                Some((&field.name, MadeBy::Field(&field.gen)))
            }
            Item::Constant { name, text } if name == wanted => Some((name, MadeBy::Text(text))),
            _ => None,
        }),
        Source::Branches(_, constants) => constants
            .iter()
            .find(|constant| constant.name == wanted)
            .map(|constant| (&constant.name, MadeBy::Text(&constant.text))),
        _ => None,
    }?;
    Some(Named { name, made_by })
}
