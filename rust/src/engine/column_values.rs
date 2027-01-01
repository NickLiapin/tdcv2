//! One generator's column, built in memory: drawn first, then spiked, blanked and spelled by the
//! attributes that say so ([`modifiers`](super::modifiers)).
//!
//! Three shapes, and which one applies is the streaming engine's own split:
//!
//!   * a LISTED column — a `text` list, a weighted file column, a pack — is laid out exactly over the
//!     rows and permuted, never picked per row;
//!   * an independent generator is built ROW BY ROW off `(seed, stream_id, row)`;
//!   * everything else is built whole.
//!
//! Without a [`Stream`] — an inline generator, a nested pack body — all three collapse to the last,
//! which is what those callers want.

use super::memory::{self, Env, Neighbours};
use super::modifiers::{label_of, Modifiers, Notes, RawList};
use super::per_row::{self, Draws, Stream};
use super::repeat_keyed::{self, Chosen, Drawn, Lists, RowsOf};
use super::{branch_derived, dynamic_template, EngineResult};
use crate::format::whitespace::Trimmed;
use crate::generators::date_offset::Instant;
use crate::generators::repeat::{self, Lengths};
use crate::generators::{advanced_regex, file, quantile};
use crate::model::Gen;
use crate::packs::dynamic_address::is_dynamic_template;
use crate::prng::Sfc32;
use crate::sequence::bound_columns::reads_own_value;
use crate::sequence::instants;

/// What a column is asked for beside its values.
#[derive(Default)]
pub(super) struct Wanted<'a> {
    /// Takes what `anomaly_flag=` says of each value — for a list, one label per element.
    pub labels: Option<&'a mut Vec<String>>,
    /// Takes the date behind each value, one for one, whichever build answered.
    pub instants: Option<&'a mut Vec<Instant>>,
}

/// `count` values of a generator.
///
/// `stream` is the column the build belongs to; `None` for an inline generator or a nested body.
/// `beside` is where the columns beside it are read, and — for a build without a stream — the rows it
/// stands on.
pub(super) fn column_values(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&Stream>,
    beside: Neighbours<'_>,
    wanted: Wanted<'_>,
) -> EngineResult<Vec<String>> {
    let Wanted {
        labels,
        mut instants,
    } = wanted;
    let beside = standing(stream, beside);
    let sink = instants.as_deref_mut();
    // A formula or a date offset in a branch reads the row's own columns; it has nothing to lay out
    // and nothing of the per-row draw below to share.
    let values = if branch_derived::is_row_local(gen) {
        if let Some(labels) = labels {
            labels.resize_with(count, || label_of(false));
        }
        branch_derived::values(gen, count, prng, env, stream, beside.siblings, sink)?
    } else if let Some(spec) = repeat::parse(&gen.attrs)? {
        list_values(gen, &spec, count, prng, env, stream, beside, labels)?
    } else {
        single_values(gen, count, prng, env, stream, beside, labels, sink)?
    };
    if let Some(sink) = instants {
        instants::fill(sink, count);
    }
    Ok(values)
}

/// The rows a build stands on: its stream's, when it has one.
fn standing<'a>(stream: Option<&'a Stream>, beside: Neighbours<'a>) -> Neighbours<'a> {
    Neighbours {
        siblings: beside.siblings,
        rows: match stream {
            Some(stream) => stream.rows.as_deref().unwrap_or_default(),
            None => beside.rows,
        },
    }
}

/// The stream a column is laid out on, asked for when something is: a build with no column of its own
/// draws it, once.
struct KeyOnce<'a> {
    stream: Option<&'a Stream>,
    count: usize,
    key: Option<Draws>,
}

impl<'a> KeyOnce<'a> {
    fn of(stream: Option<&'a Stream>, count: usize) -> Self {
        Self {
            stream,
            count,
            key: None,
        }
    }

    fn get(&mut self, prng: &mut Sfc32) -> Draws {
        let (stream, count) = (self.stream, self.count);
        let key = self
            .key
            .get_or_insert_with(|| per_row::layout_draws(stream, count, prng));
        key.clone()
    }
}

// ── one value a row ─────────────────────────────────────────────────────────

#[allow(clippy::too_many_arguments)]
fn single_values(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&Stream>,
    beside: Neighbours<'_>,
    labels: Option<&mut Vec<String>>,
    mut instants: Option<&mut Vec<Instant>>,
) -> EngineResult<Vec<String>> {
    let sink = instants.as_deref_mut();
    let mut values = values_as_drawn(gen.bare(), count, prng, env, stream, beside, sink)?;
    let Some(own) = Modifiers::of(gen)? else {
        if let Some(labels) = labels {
            labels.resize_with(count, || label_of(false));
        }
        return Ok(values);
    };
    let held = stream
        .and_then(|s| s.held.as_ref())
        .and_then(|held| held.fate(0));
    // Which values the condition picked, for a cell of the column that is drawn again.
    let noted = stream.filter(|s| !s.one_row && reads_own_value(own.when()));
    let mut eligible = noted.map(|_| Vec::with_capacity(count));
    let mut key = KeyOnce::of(stream, count);
    let notes = Notes {
        eligible: eligible.as_mut(),
        labels,
        instants,
    };
    own.finish_values(&mut values, beside, held, || key.get(prng), notes)?;
    if let (Some(stream), Some(eligible)) = (noted, eligible) {
        env.note_eligible(&stream.id, eligible);
    }
    Ok(values)
}

/// The values of a generator without `repeat=`, as they are drawn.
fn values_as_drawn(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&Stream>,
    beside: Neighbours<'_>,
    mut instants: Option<&mut Vec<Instant>>,
) -> EngineResult<Vec<String>> {
    if is_dynamic_template(gen) {
        return cells_by_address(gen, count, prng, env, stream, beside, instants);
    }
    let Some(stream) = stream.filter(|s| !s.alone) else {
        return memory::generate_in_column(gen, count, prng, env, instants, Some(beside), stream);
    };

    if let Some((values, weights)) = memory::listed_values(gen, env)? {
        let joint = env.joint_decks.borrow();
        return per_row::exact_text_layout(&values, &weights, count, Some(stream), prng, &joint);
    }

    // `sample="exact"` on a quantile read is a PLAN, like the layout above: every row
    // takes its own point on the sorted sample, and which point follows from a scatter
    // over the whole column. Built a row at a time it would see a count of one and hand
    // every row the median.
    let attrs = &gen.attrs;
    if gen.gen_type == "file" && quantile::is_quantile(attrs) && quantile::is_exact_sample(attrs) {
        let values = file::load(attrs, env.base_dir, env.packs.data_roots())?;
        let src = gen.attr_or("src", "").trimmed();
        let source = quantile::source(&values, src)?;
        let decimals = quantile::decimals_for(attrs, &source);
        let key = quantile::exact_key(&stream.seed, &stream.id);
        // The row's number in the column, not the absolute row: the strata are dealt to the rows
        // this column actually has.
        return Ok((0..count as u64)
            .map(|i| quantile::exact_at(&source, decimals, key, &stream.seed, &stream.id, i))
            .collect());
    }

    // Two types the streaming engine builds INLINE: the value follows the position, and only
    // the one draw that perturbs it is keyed by the row.
    match gen.gen_type.as_str() {
        "timeseries" => return memory::timeseries_keyed(attrs, count, stream),
        "pattern" => return memory::pattern_keyed(attrs, count, env, stream),
        _ => {}
    }

    // A weighted choice inside an advanced_regex — `(?%{RU:70|US:20|DE:10})` — is a quota over
    // the column like any other share. Decided one row at a time it awards every row to the
    // largest share: 100% RU, not 70/20/10.
    let weighted = gen.gen_type == "advanced_regex"
        && advanced_regex::has_weighted_choice(gen.attr_or("value", ""));
    let whole_column = memory::pack_needs_whole_column(gen, env);
    if per_row::per_row_buildable(gen, count, weighted, whole_column, stream.one_row) {
        let mut out = Vec::with_capacity(count);
        for i in 0..count {
            let here = [stream.row_at(i)];
            let mut row_prng = per_row::row_generator(stream, here[0]);
            // One row's instant lands in its own scratch: the inner call knows nothing of `i`.
            let mut scratch: Option<Vec<Instant>> = instants.as_ref().map(|_| Vec::new());
            let scope = Neighbours {
                rows: &here,
                siblings: beside.siblings,
            };
            let one = stream.at_row(&stream.id, here[0]);
            let (sink, one) = (scratch.as_mut(), Some(&one));
            let drawn =
                memory::generate_in_column(gen, 1, &mut row_prng, env, sink, Some(scope), one)?;
            out.push(drawn.into_iter().next().unwrap_or_default());
            if let (Some(sink), Some(row)) = (instants.as_deref_mut(), scratch) {
                sink.push(instants::only(&row));
            }
        }
        return Ok(out);
    }

    // The instants go along too. A WALKED date is built here — `order="sequential"` is a
    // whole-column plan, never a per-row draw — and with no sink this far down, a column
    // measuring from it fell back to reading its TEXT: a walk printed as `YYYY-MM-DD` put
    // every offset at midnight, and nothing said so.
    //
    // The row goes with the build only when the build IS one row of the run — which the
    // count alone does not say. A pack that needs the WHOLE column, in a run of count="1",
    // comes through here as a column-wide build that happens to hold one row; salted there,
    // this engine answered differently from engines 2 and 3 on 73 of the 121 bundled
    // whole-column packs. `one_row` is carried on the stream and INHERITED, because a pack
    // body built for one row runs its own sequences through this same path, and those are
    // still one row of the run: flattened away, every e-mail in a column got one domain.
    memory::generate_in_column(gen, count, prng, env, instants, Some(beside), Some(stream))
}

/// A template whose address a column completes: the cells of each address apart.
fn cells_by_address(
    gen: &Gen,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&Stream>,
    beside: Neighbours<'_>,
    instants: Option<&mut Vec<Instant>>,
) -> EngineResult<Vec<String>> {
    let mut out = vec![String::new(); count];
    let mut dates: Vec<Instant> = vec![None; count];
    for part in parts_of(gen, count, env, stream, beside)? {
        let mut made = instants.is_some().then(Vec::new);
        let own = Neighbours {
            siblings: beside.siblings,
            rows: &part.rows,
        };
        let (stream, size) = (part.stream.as_ref(), part.positions.len());
        let values = values_as_drawn(&part.gen, size, prng, env, stream, own, made.as_mut())?;
        for (k, (&at, value)) in part.positions.iter().zip(values).enumerate() {
            out[at] = value;
            // A row whose address named a list has a text and no date.
            dates[at] = made
                .as_ref()
                .and_then(|made| made.get(k).copied().flatten());
        }
    }
    if let Some(sink) = instants {
        sink.extend(dates);
    }
    Ok(out)
}

fn parts_of(
    gen: &Gen,
    count: usize,
    env: &Env,
    stream: Option<&Stream>,
    beside: Neighbours<'_>,
) -> EngineResult<Vec<dynamic_template::Part>> {
    let row_at = |i: usize| beside.row_at(i);
    let (packs, config) = (env.packs, env.config);
    dynamic_template::parts(gen, count, row_at, stream, beside.siblings, packs, config)
}

/// The list of the one row a build makes, as it is drawn, handed to `then`. `gen` carries no
/// modifier.
pub(super) fn one_list<T>(
    gen: &Gen,
    prng: &mut Sfc32,
    env: &Env,
    stream: &Stream,
    beside: Neighbours<'_>,
    then: impl FnOnce(RawList<'_>) -> EngineResult<T>,
) -> EngineResult<T> {
    let Some(spec) = repeat::parse(&gen.attrs)? else {
        return then(RawList::of(Vec::new()));
    };
    let (stream, key) = (Some(stream), &mut KeyOnce::of(Some(stream), 1));
    let lists = lists_as_drawn(gen, &spec, 1, prng, env, stream, beside, key)?;
    let drawn = lists.at(0)?;
    then(drawn)
}

// ── a list a row ────────────────────────────────────────────────────────────

/// The cells of a repeating generator — a LIST per row — wherever the generator is written.
#[allow(clippy::too_many_arguments)]
fn list_values(
    gen: &Gen,
    spec: &repeat::Spec,
    count: usize,
    prng: &mut Sfc32,
    env: &Env,
    stream: Option<&Stream>,
    beside: Neighbours<'_>,
    mut labels: Option<&mut Vec<String>>,
) -> EngineResult<Vec<String>> {
    let mut key = KeyOnce::of(stream, count);
    let lists = lists_as_drawn(gen.bare(), spec, count, prng, env, stream, beside, &mut key)?;
    if count == 0 {
        return Ok(Vec::new());
    }
    let own = Modifiers::of(gen)?.unwrap_or_default();
    // After the lists: a build that draws its key draws theirs first.
    let decks = own.decks_of(|| key.get(prng))?;
    let held = stream
        .and_then(|s| s.held.as_ref())
        .and_then(|held| held.fates.as_deref());
    let mut start = 0;
    let mut out = Vec::with_capacity(count);
    for i in 0..count {
        let drawn = lists.at(i)?;
        let size = drawn.raws.len() as u64;
        let finished = own.finish_list(&gen.gen_type, drawn, &decks, start, held)?;
        start += size;
        out.push(finished.joined(spec)?);
        if let Some(labels) = labels.as_deref_mut() {
            labels.push(finished.labels(&spec.separator));
        }
    }
    Ok(out)
}

/// The lists of a repeating column as they are drawn. `gen` carries no modifier; `key` answers with
/// the stream the column is laid out on.
#[allow(clippy::too_many_arguments)]
fn lists_as_drawn<'a, 'e>(
    gen: &Gen,
    spec: &repeat::Spec,
    count: usize,
    prng: &mut Sfc32,
    env: &'a Env<'e>,
    stream: Option<&Stream>,
    beside: Neighbours<'a>,
    key: &mut KeyOnce<'_>,
) -> EngineResult<Lists<'a, 'e>> {
    if !is_dynamic_template(gen) {
        let rows = RowsOf::of(standing(stream, beside));
        return lists_of_one(gen, spec, count, prng, env, stream, beside, rows, key);
    }
    let mut places = vec![(0, 0); count];
    let mut parts = Vec::new();
    for part in parts_of(gen, count, env, stream, beside)? {
        let (own, size) = (part.stream.as_ref(), part.positions.len());
        for (k, &at) in part.positions.iter().enumerate() {
            places[at] = (parts.len(), k);
        }
        let key = &mut KeyOnce::of(own, size);
        let rows = RowsOf(Some(part.rows));
        parts.push(lists_of_one(
            &part.gen, spec, size, prng, env, own, beside, rows, key,
        )?);
    }
    Ok(Lists::ByAddress { parts, places })
}

/// The same for a column whose address, if it has one, is written out.
#[allow(clippy::too_many_arguments)]
fn lists_of_one<'a, 'e>(
    gen: &Gen,
    spec: &repeat::Spec,
    count: usize,
    prng: &mut Sfc32,
    env: &'a Env<'e>,
    stream: Option<&Stream>,
    beside: Neighbours<'a>,
    rows: RowsOf,
    key: &mut KeyOnce<'_>,
) -> EngineResult<Lists<'a, 'e>> {
    let in_order =
        matches!(gen.gen_type.as_str(), "text" | "file") && gen.attr("order") == Some("sequential");
    if in_order && spec.min == spec.max {
        let list = match gen.gen_type.as_str() {
            "file" => file::load(&gen.attrs, env.base_dir, env.packs.data_roots())?,
            _ => memory::split_text(gen.attr_or("value", "")),
        };
        return Ok(Lists::Walked {
            list,
            cycle: gen.attr("cycle") != Some("false"),
            size: spec.max.max(0) as usize,
        });
    }

    // A listed column deals every element of every row from one deck and reads the slots the
    // length deck gave the row; anything drawn takes one sub-stream per element. Which of the
    // two is the streaming engine's own split. A build with no column of its own takes the same
    // road under a key drawn from its PRNG.
    let listed = memory::listed_values(gen, env)?;
    let key = key.get(prng);
    let deal: Box<dyn Lengths> = match stream.and_then(|s| s.lengths.as_ref()) {
        Some(dealt) => Box::new(dealt.clone()),
        None => Box::new(repeat::deal(spec, &key.seed, &key.id)?),
    };
    if let Some((values, weights)) = listed {
        if spec.distinct {
            return Ok(Lists::Chosen(Chosen {
                values,
                weights,
                spec: spec.clone(),
                deal,
                key,
                rows,
            }));
        }
        return Ok(Lists::Dealt {
            values,
            deck: repeat_keyed::values_deck(&weights, &key)?,
            deal,
        });
    }

    // A pack whose own body keeps a share is built over the slots — but not under `distinct`,
    // where a cell chooses its values rather than being dealt them. A cell drawn again keeps the
    // slots its elements were dealt.
    let single = Gen::new(gen.gen_type.clone(), repeat::without(&gen.attrs));
    let held = stream.and_then(|s| s.held.clone());
    let redrawn = held.as_ref().is_some_and(|held| held.elements.is_some());
    if !spec.distinct && !redrawn && memory::pack_needs_whole_column(&single, env) {
        // The column's own build over the slots, not a row's: the body lays its shares out over
        // them.
        let whole_run = stream.is_some_and(|s| s.whole_run);
        let column = Stream::new(&key.seed, &key.id).dealt_whole_run(whole_run);
        let slots = repeat_keyed::slots_of(&*deal, count);
        let every = Neighbours {
            siblings: beside.siblings,
            rows: &[],
        };
        let cells = match slots {
            0 => Vec::new(),
            _ => values_as_drawn(&single, slots, prng, env, Some(&column), every, None)?,
        };
        return Ok(Lists::Body { cells, deal });
    }
    let siblings = beside.siblings;
    let drawn = Drawn::of(single, spec, deal, held, rows, key, env, siblings)?;
    Ok(Lists::Drawn(Box::new(drawn)))
}
