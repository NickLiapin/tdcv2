//! The body of a pack generator, built for a column: one value per position.
//!
//! A body is a small config, so its sequences go through the very builder a config's go through. It
//! used to have a builder of its own that knew four shapes of seven: a `<switch>`, an `if=` or a
//! value joined of parts stopped the run with an error about nothing the author had written.
//!
//! The streaming engine resolves a body's own sequences at the cell's number in its group, which is
//! the position here.

use std::borrow::Cow;
use std::collections::BTreeMap;
use std::sync::Arc;

use super::column_values::{column_values, Wanted};
use super::memory::{self, Env, Neighbours, Part, RowLookup};
use super::{pack_valid, per_row, EngineResult};
use crate::format::interpolate;
use crate::generators::date_offset::Instant;
use crate::model::{Config, Gen, Item, SequenceSpec, Source};
use crate::packs::pack_body::ENGINE_ATTRIBUTES;
use crate::packs::Entry;
use crate::prng::Sfc32;
use crate::sequence::instants;

/// The name a lone `<gen>` gets when it has to be built as a column.
pub(super) const SINGLE_NAME: &str = "value";

/// One value of the pack per position.
///
/// `seed` is what the body is seeded with. A body gets a seed and a stream identity like every other
/// sequence: without them a weighted pack column MOVED when an unrelated sequence was added in front
/// of it, and the same pack in two columns drew alike. The ROW is part of it when the body is built
/// for one row, or every row would draw the same. `instants`, when given, receives the date behind
/// each value of a body that prints one column and nothing else.
#[allow(clippy::too_many_arguments)]
pub(super) fn values(
    entry: &Entry,
    caller: &Gen,
    count: usize,
    prng: &mut Sfc32,
    outer: &Env,
    seed: &str,
    one_row: bool,
    mut instants: Option<&mut Vec<Instant>>,
) -> EngineResult<Vec<String>> {
    let Some(body) = &entry.body else {
        return Ok(Vec::new());
    };
    // A build of its own: no pools, no groups. What it interpolates is marked the way ITS file says,
    // never the way the config does.
    let config = body_config(outer.config, seed.to_string(), &body.inject);
    if let Some(single) = &body.single {
        let env = Env::for_body(&config, &[], Arc::default(), outer);
        // One that keeps a share over the whole column is the one-sequence body the streaming engine
        // builds from it: a sequence whose one unnamed part composes its value, so the part is keyed
        // `value#p0` as any first part is. Any other is built with no stream at all, so what it lays
        // out is dealt under a key drawn from the generator.
        let stream = memory::pack_needs_whole_column(caller, outer).then(|| {
            let mut stream = per_row::Stream::new(seed, &format!("{SINGLE_NAME}#p0"));
            stream.one_row = one_row;
            stream
        });
        // It reads no column: there is none beside it.
        let beside = Neighbours {
            siblings: &env,
            rows: &[],
        };
        let wanted = Wanted {
            instants,
            ..Wanted::default()
        };
        return column_values(single, count, prng, &env, stream.as_ref(), beside, wanted);
    }

    let pinned = pin(&body.sequences, &caller.attrs);
    let printed = instants
        .is_some()
        .then(|| interpolate::sole_reference(&body.output, Some(&body.inject)))
        .flatten();
    let mut measured = instants::measured(&pinned.specs);
    measured.extend(printed.clone());
    let env = Env::for_body(&config, &pinned.specs, Arc::new(measured), outer);
    let every: Vec<&SequenceSpec> = pinned.specs.iter().collect();
    let part = Part {
        specs: &every,
        count,
        prng: &mut *prng,
        one_row,
        above: None,
    };
    let mut standing = memory::build_columns_into(&env, Some(&BTreeMap::new()), None, part)?;
    if printed.is_some() || body.validate.is_some() {
        standing.instants = env.dates();
    }
    if let Some(guard) = &body.validate {
        standing.lists = env.cuts();
        pack_valid::enforce(guard, &pinned, &mut standing, count, prng, one_row, &env)?;
    }

    let made = printed.and_then(|name| standing.instants.remove(&name));
    if let (Some(sink), Some(made)) = (instants.as_deref_mut(), made) {
        sink.extend(made);
    }

    (0..count)
        .map(|row| {
            let lookup = RowLookup {
                columns: &standing.columns,
                row,
                lists: None,
            };
            interpolate::apply(&body.output, Some(&body.inject), &lookup)
        })
        .collect()
}

/// The config a body is built under: the run's, with a seed and a marker of its own and none of the
/// run's groups or assertions, which name the run's columns. The row count stays the RUN's, which is
/// what `_total` answers with however few rows the body is built over.
pub(super) fn body_config(run: &Config, seed: String, inject: &str) -> Config {
    Config {
        count: run.count,
        seed,
        locale: run.locale.clone(),
        inject: Some(inject.to_string()),
        regex_max_length: run.regex_max_length,
        ..Config::default()
    }
}

/// The body's sequences under the caller's parameters.
pub(super) struct Pinned<'b> {
    pub specs: Cow<'b, [SequenceSpec]>,
    /// The parameters that replaced something, by the name they replaced, as the body declares them.
    pub values: Vec<(String, String)>,
}

impl Pinned<'_> {
    pub fn holds(&self, name: &str) -> bool {
        self.values.iter().any(|(pinned, _)| pinned == name)
    }
}

/// A caller attribute named after a sequence of the pack replaces it with a constant: `<gen
/// type="template" value="common.internet.email" domain="example.test"/>`.
///
/// The constant is a plain text, which draws nothing, so the rest of the body stays exactly where it
/// would otherwise be.
pub(super) fn pin<'b>(specs: &'b [SequenceSpec], caller: &BTreeMap<String, String>) -> Pinned<'b> {
    let given = |spec: &SequenceSpec| {
        caller
            .get(&spec.name)
            .filter(|_| !ENGINE_ATTRIBUTES.contains(&spec.name.as_str()))
            .map(|value| (spec.name.clone(), value.clone()))
    };
    let values: Vec<(String, String)> = specs.iter().filter_map(given).collect();
    if values.is_empty() {
        return Pinned {
            specs: Cow::Borrowed(specs),
            values,
        };
    }
    let replaced = specs.iter().map(|spec| match given(spec) {
        None => spec.clone(),
        Some((name, value)) => SequenceSpec {
            name,
            parent: None,
            source: Source::Items(vec![Item::Text(value)]),
            distinct_groups: Vec::new(),
            uniq: false,
        },
    });
    Pinned {
        specs: Cow::Owned(replaced.collect()),
        values,
    }
}
