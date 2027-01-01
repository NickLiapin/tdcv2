//! A cell of a generator pack drawn again, with the shares of the pack's body where they were dealt.
//!
//! A pack may keep a share and draw a number beside it: a country of 70/20/10 and then five digits.
//! When a `<distinct>` or a `<uniq>` finds the text of such a cell taken, other digits are as good
//! and another country is not. So the body is built a second time off the SAME seed: every list,
//! every case and every length comes off the deck that dealt it the first time, and only the
//! generators that are loose on their rows draw off a stream of their own, named for the redraw. The
//! builder of the streaming engines answers a row at a time, so a redraw costs one row in either
//! engine.
//!
//! Two kinds of the body's generators stand firm. One that decides which rows another stands on — an
//! `if=`, the subject of a `<switch>`, a `parent=` — for a row that moved to another branch would
//! take a card its deck did not give it. And one whose value decides by itself whether it goes
//! missing, for another value may be answered otherwise.
//!
//! The port of the reference's `pack-redraw.ts`.

use std::cell::{OnceCell, RefCell};
use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::rc::Rc;

use super::body_reads;
use super::distinct_shares::firmness_of_gen;
use super::held_elements::HeldElement;
use super::memory::{self, Env};
use super::pack_generator::{self, body_config};
use super::stream::{BodyColumns, StreamEngine};
use super::stream_refusals;
use super::EngineResult;
use crate::date::calendar;
use crate::generators::{date_offset, repeat};
use crate::model::{Config, Gen, Item, SequenceSpec, Source};
use crate::packs::body_walk::{gens_of, switches_of};
use crate::parser::ast::Element;
use crate::parser::config_builder::DEFAULT_INJECT;
use crate::sequence::bound_columns::reads_own_value;
use crate::sequence::composed::uniq_needs_column;
use crate::sequence::distinct_repair::Firmness;
use crate::sequence::settled_cells::Drawn;

/// Attempts a body with a `<valid>` is given before its shares are dealt again too.
const VALID_ATTEMPTS: usize = 50;

/// Which generators of a body are drawn again, and where.
#[derive(Clone, Debug)]
pub(super) struct Again {
    /// The redraw: a generator drawn again takes a stream of its own with this name in it.
    pub stream: Rc<str>,
    /// Only generators this loose, or looser, are drawn again.
    pub from: Firmness,
}

/// The body of a pack that apportions a share over the whole column.
#[derive(Debug)]
pub(super) struct Body {
    /// With the parameters of the caller put in.
    pub sequences: Vec<SequenceSpec>,
    pub output: String,
    pub inject: String,
    /// Its `<valid>`.
    pub guard: Option<Element>,
}

impl Body {
    /// `None` when `gen` is no pack that keeps a share.
    pub fn of(gen: &Gen, env: &Env) -> EngineResult<Option<Self>> {
        if !memory::pack_needs_whole_column(gen, env) {
            return Ok(None);
        }
        let locale = memory::pack_locale(gen, env.config);
        let entry = env.packs.load(gen.attr_or("value", ""), locale)?;
        let Some(body) = &entry.body else {
            return Ok(None);
        };
        // A lone `<gen>` is the one-sequence body `value` with one unnamed part, keyed `value#p0` on
        // every engine.
        if let Some(single) = &body.single {
            let name = pack_generator::SINGLE_NAME;
            return Ok(Some(Self {
                sequences: vec![SequenceSpec {
                    name: name.to_string(),
                    parent: None,
                    source: Source::Items(vec![Item::Gen(single.clone())]),
                    distinct_groups: Vec::new(),
                    uniq: false,
                }],
                output: format!("${{{{{name}}}}}"),
                inject: DEFAULT_INJECT.to_string(),
                guard: body.validate.clone(),
            }));
        }
        let pinned = pack_generator::pin(&body.sequences, &gen.attrs);
        Ok(Some(Self {
            sequences: pinned.specs.into_owned(),
            output: body.output.clone(),
            inject: body.inject.clone(),
            guard: body.validate.clone(),
        }))
    }
}

/// Is this a pack whose body is laid out over the column, a share of it on every cell?
///
/// Under `distinct="true"` a cell chooses its values and is dealt none.
pub(super) fn lays_out_body(gen: &Gen, env: &Env) -> EngineResult<bool> {
    Ok(memory::pack_needs_whole_column(gen, env)
        && !repeat::parse(&gen.attrs)?.is_some_and(|list| list.distinct))
}

/// How firmly a cell of such a pack stands.
pub(super) fn firmness_of_pack(gen: &Gen, env: &Env) -> EngineResult<Firmness> {
    // Where the pack turns values down, a redraw may have to deal the shares again: the last resort.
    match Body::of(gen, env)? {
        Some(Body { guard: Some(_), .. }) => Ok(Firmness::Dealt),
        _ => loosest_in_body(gen, env),
    }
}

/// How loose the loosest generator is that such a body draws again; `Dealt` when there is none, or
/// when the body holds what has no form a row at a time.
fn loosest_in_body(gen: &Gen, env: &Env) -> EngineResult<Firmness> {
    if !lays_out_body(gen, env)? {
        return Ok(Firmness::Dealt);
    }
    let Some(body) = Body::of(gen, env)? else {
        return Ok(Firmness::Dealt);
    };
    if !body.sequences.iter().all(|spec| built_by_row(spec, env)) {
        return Ok(Firmness::Dealt);
    }
    let firm = row_deciders(&body.sequences);
    let mut loosest = Firmness::Dealt;
    for (at, spec) in body.sequences.iter().enumerate() {
        if firm.contains(&at) {
            continue;
        }
        for one in gens_of(spec) {
            if reads_own_value(one.attr("missing_when")) {
                continue;
            }
            // A pack in the body that keeps a share of its own is as loose as what is loose in it.
            let own = match lays_out_body(one, env)? {
                true => loosest_in_body(one, env)?,
                false => looseness_of(one, env)?,
            };
            loosest = loosest.max(own);
        }
    }
    Ok(loosest)
}

/// How loose a generator of a body is; `Fixed` for one that the body's own builder looks into.
pub(super) fn looseness_of(gen: &Gen, env: &Env) -> EngineResult<Firmness> {
    if lays_out_body(gen, env)? {
        return Ok(Firmness::Fixed);
    }
    if date_offset::is_offset(&gen.gen_type, &gen.attrs) {
        return Ok(offset_looseness(gen));
    }
    firmness_of_gen(gen, env)
}

/// A date measured from another one draws its distance only when that is a range.
pub(super) fn offset_looseness(gen: &Gen) -> Firmness {
    match calendar::parse_offset(gen.attr("plus")) {
        Ok(offset) if offset.lo != offset.hi => Firmness::Drawn,
        _ => Firmness::Fixed,
    }
}

/// Can the builder of the streaming engines make this sequence?
fn built_by_row(spec: &SequenceSpec, env: &Env) -> bool {
    let locale = env.config.locale_or_default();
    !uniq_needs_column(spec)
        && !gens_of(spec)
            .into_iter()
            .any(|gen| stream_refusals::rejects_and_apportions(gen, Some(env.packs), locale))
}

/// The sequences of a body that decide which rows another one stands on, and those they read.
pub(super) fn row_deciders(specs: &[SequenceSpec]) -> BTreeSet<usize> {
    let mut texts: Vec<String> = Vec::new();
    for spec in specs {
        texts.extend(spec.parent.clone());
        if let Source::Branches(branches, _) = &spec.source {
            texts.extend(branches.iter().filter_map(|branch| branch.if_expr.clone()));
        }
        texts.extend(switches_of(spec).into_iter().map(|body| body.on.clone()));
        let conditions = gens_of(spec)
            .into_iter()
            .map(|gen| gen.attr("missing_when"));
        texts.extend(conditions.flatten().map(str::to_string));
    }
    body_reads::read_by(texts, specs)
}

/// A cell drawn again, and the build of the body it was made from.
type Made = (Drawn, BodyColumns);

/// Draws a pack's column again.
#[derive(Debug)]
pub struct BodyRedraw {
    body: Body,
    /// The run the body is built over: the rows of the config, under the seed of the column that
    /// names the pack.
    config: Config,
    /// The body with generators drawn again, by the redraw and by which of them those are.
    builds: RefCell<BTreeMap<(String, Firmness), BodyColumns>>,
    /// The last cell of each redraw: its text and its date are asked for apart.
    last: RefCell<HashMap<String, (usize, Made)>>,
}

impl BodyRedraw {
    /// `None` for a column with nothing to hold or nothing to draw. `gen` makes one value a place.
    pub(super) fn of(
        gen: &Gen,
        seed: &str,
        stream_id: &str,
        env: &Env,
    ) -> EngineResult<Option<Rc<Self>>> {
        if loosest_in_body(gen, env)? == Firmness::Dealt {
            return Ok(None);
        }
        let Some(mut body) = Body::of(gen, env)? else {
            return Ok(None);
        };
        let mut config = body_config(env.config, format!("{seed}|{stream_id}"), &body.inject);
        config.sequences = std::mem::take(&mut body.sequences);
        Ok(Some(Rc::new(Self {
            body,
            config,
            builds: RefCell::default(),
            last: RefCell::default(),
        })))
    }

    /// The elements of a cell that takes `keep` places from `start` on.
    pub(super) fn held(self: &Rc<Self>, start: u64, keep: usize) -> Rc<[HeldElement]> {
        let slots = start as usize..start as usize + keep;
        slots
            .map(|slot| {
                HeldElement::Body(BodyPlace {
                    redraw: self.clone(),
                    slot,
                })
            })
            .collect()
    }

    /// The cell at a place among the cells of the column, drawn on `stream`; `None` when the
    /// `<valid>` of the pack turned down whatever the shares of the cell allow.
    pub(super) fn at(&self, place: usize, stream: &str, env: &Env) -> EngineResult<Option<Drawn>> {
        let reader = StreamEngine::for_body(&self.config, env)?;
        let Some(guard) = &self.body.guard else {
            return Ok(Some(self.cell(&reader, place, stream, env)?.0));
        };
        for attempt in 1..=VALID_ATTEMPTS {
            let stream = format!("{stream}|valid|{attempt}");
            let (cell, columns) = self.cell(&reader, place, &stream, env)?;
            if reader.body_passes(guard, &self.body, &columns, place)? {
                return Ok(Some(cell));
            }
        }
        Ok(None)
    }

    /// One redraw of a cell, and the build of the body it was made from.
    ///
    /// The loosest generators the cell was made by are drawn again, and the rest stand: where a
    /// number is beside a list of names, each name as frequent as the next, the names stay. Which
    /// generators a cell is made by is known once it was made, so a cell without a number is made
    /// twice.
    ///
    /// What `missing=` left blank goes last of all, as `Dealt`: only a cell with nothing else to draw
    /// has its blanks filled.
    fn cell(
        &self,
        reader: &StreamEngine,
        place: usize,
        stream: &str,
        env: &Env,
    ) -> EngineResult<Made> {
        if let Some((seen, made)) = self.last.borrow().get(stream) {
            if *seen == place {
                return Ok(made.clone());
            }
        }
        let made = self.made(reader, place, stream, env)?;
        let kept = (place, made.clone());
        self.last.borrow_mut().insert(stream.to_string(), kept);
        Ok(made)
    }

    fn made(
        &self,
        reader: &StreamEngine,
        place: usize,
        stream: &str,
        env: &Env,
    ) -> EngineResult<Made> {
        let made = |from: Firmness| -> EngineResult<(Drawn, Firmness, BodyColumns)> {
            let columns = self.columns(stream, from, env)?;
            let (cell, loosest) = reader.cell_of_body(&self.body, &columns, place)?;
            Ok((cell, loosest, columns))
        };
        let (cell, loosest, columns) = made(Firmness::Drawn)?;
        if matches!(loosest, Firmness::Drawn | Firmness::Fixed) {
            return Ok((cell, columns));
        }
        let (cell, _, columns) = made(loosest)?;
        Ok((cell, columns))
    }

    fn columns(&self, stream: &str, from: Firmness, env: &Env) -> EngineResult<BodyColumns> {
        let key = (stream.to_string(), from);
        if let Some(built) = self.builds.borrow().get(&key) {
            return Ok(built.clone());
        }
        let again = Again {
            stream: Rc::from(stream),
            from,
        };
        let built = StreamEngine::body_again(&self.config, env, again)?;
        self.builds.borrow_mut().insert(key, built.clone());
        Ok(built)
    }
}

/// A place in the column of such a pack, for its cell to be drawn again.
#[derive(Clone, Debug)]
pub struct BodyPlace {
    pub(super) redraw: Rc<BodyRedraw>,
    pub(super) slot: usize,
}

/// The redraws of a streamed column, worked out when a cell is first drawn again.
#[derive(Clone, Debug)]
pub(super) struct Redraws(Rc<Lazy>);

#[derive(Debug)]
struct Lazy {
    gen: Gen,
    seed: Rc<str>,
    stream_id: String,
    made: OnceCell<Option<Rc<BodyRedraw>>>,
}

impl Redraws {
    /// `gen` makes one value a place; `seed` and `stream_id` are the column's own.
    pub fn of(gen: Gen, seed: &Rc<str>, stream_id: &str) -> Self {
        Self(Rc::new(Lazy {
            gen,
            seed: seed.clone(),
            stream_id: stream_id.to_string(),
            made: OnceCell::new(),
        }))
    }

    pub fn get(&self, env: &Env) -> EngineResult<Option<Rc<BodyRedraw>>> {
        let of = &self.0;
        if let Some(made) = of.made.get() {
            return Ok(made.clone());
        }
        let made = BodyRedraw::of(&of.gen, &of.seed, &of.stream_id, env)?;
        Ok(of.made.get_or_init(|| made).clone())
    }
}
