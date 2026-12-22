//! One cell of a column built on its own, off the row's own stream.
//!
//! This is how the streaming engines build every drawn cell, and how both engines redraw a value
//! a `<distinct>` group cannot keep: the replacement is a build of ONE row, so no whole-column
//! layout can kick in and hand back the value it was asked to replace. The row travels with it,
//! because a generator may read other columns there — `missing_when=`, a distribution's
//! parameter, a `${{Name}}` in a case — and it is the redrawn row's cells it has to read.

use std::collections::BTreeMap;

use super::memory::{self, Env, Neighbours, RowLookup, SiblingScope, Siblings};
use super::per_row::{self, Stream};
use super::switch_branches::Branches;
use super::EngineResult;
use crate::distribution::deck;
use crate::format::interpolate;
use crate::generators::repeat;
use crate::model::{Case, CasePart, Gen, Mix, SequenceSpec, Source};
use crate::prng::{seekable, Sfc32};

/// The cell being built: the stream it draws from, its row, and where it reads the columns
/// beside it.
pub(super) struct Cell<'a, 'e> {
    pub seed: &'a str,
    pub stream_id: &'a str,
    pub row: usize,
    pub env: &'a Env<'e>,
    pub siblings: &'a dyn Siblings,
}

impl Cell<'_, '_> {
    /// The generator the cell draws from: a function of the seed, the stream and the row.
    pub fn generator(&self) -> Sfc32 {
        seekable::generator(self.seed, self.stream_id, self.row as i32)
    }

    /// One value of `gen`, with its modifiers, and whether `anomaly=` spiked it.
    ///
    /// The value and the modifiers come off the same generator, in that order, because that is
    /// the order a column built row by row takes them in. A `repeat=` makes the cell a LIST,
    /// lengths and all; one boolean cannot say which element spiked, so it says whether the
    /// first did.
    pub fn of_gen(&self, gen: &Gen, prng: &mut Sfc32) -> EngineResult<(String, bool)> {
        let here = [self.row];
        // The COLUMN's name and row travel with the build: a pack generator's body is seeded
        // from them.
        let one = Stream::for_row(self.seed, self.stream_id, self.row);
        if let Some(spec) = repeat::parse(&gen.attrs)? {
            let mut labels: Vec<String> = Vec::new();
            let built = memory::repeat_values(
                gen,
                &spec,
                1,
                prng,
                self.env,
                Some(&one),
                Some(&mut labels),
                self.siblings,
            )?;
            let spiked = labels
                .first()
                .is_some_and(|l| l.split(',').next() == Some("true"));
            return Ok((first(built), spiked));
        }
        let scope = SiblingScope {
            rows: &here,
            siblings: self.siblings,
        };
        let drawn =
            memory::generate_in_column(gen, 1, prng, self.env, None, Some(&scope), Some(&one))?;
        let mut spiked = [false];
        let beside = Neighbours {
            siblings: self.siblings,
            rows: &here,
        };
        let done = memory::finish(drawn, &gen.attrs, prng, Some(&mut spiked), Some(beside))?;
        Ok((first(done), spiked[0]))
    }

    /// One value of a whole sequence: a generator, a `<mix>`, or the branch of a `<switch>` the
    /// row's subject selects — a `<case is="p">` row comes back with another p value.
    pub fn of_sequence(
        &self,
        spec: &SequenceSpec,
        columns: &BTreeMap<String, Vec<Option<String>>>,
    ) -> EngineResult<String> {
        let mut prng = self.generator();
        match &spec.source {
            Source::Gen(gen) => Ok(self.of_gen(gen, &mut prng)?.0),
            Source::Mix(mix) => self.of_mix(mix, &mut prng, columns),
            Source::Switch(sw) => match branch_on_row(sw, columns, self.row) {
                Some((_, case)) => self.of_case(case, &mut prng, columns),
                None => Ok(String::new()),
            },
            _ => Ok(String::new()),
        }
    }

    /// The case a draw picks, and its value. One card of a deck keyed by that draw is an exactly
    /// weighted pick.
    fn of_mix(
        &self,
        mix: &Mix,
        prng: &mut Sfc32,
        columns: &BTreeMap<String, Vec<Option<String>>>,
    ) -> EngineResult<String> {
        if mix.cases.is_empty() {
            return Ok(String::new());
        }
        let weights = deck::percent_weights(mix.percent.as_deref(), mix.cases.len())?;
        let dealt = per_row::layout_deck(None, 1, &weights, &per_row::layout_draws(None, 1, prng))?;
        match mix.cases.get(dealt.category_at(0)) {
            Some(case) => self.of_case(case, prng, columns),
            None => Ok(String::new()),
        }
    }

    fn of_case(
        &self,
        case: &Case,
        prng: &mut Sfc32,
        columns: &BTreeMap<String, Vec<Option<String>>>,
    ) -> EngineResult<String> {
        let mut text = String::new();
        for part in &case.parts {
            text.push_str(&match part {
                CasePart::Text(literal) => interpolate::apply(
                    literal,
                    self.env.config.inject.as_deref(),
                    &RowLookup {
                        columns,
                        row: self.row,
                        lists: None,
                    },
                )?,
                CasePart::Gen(gen) => self.of_gen(gen, prng)?.0,
                CasePart::Mix(mix) => self.of_mix(mix, prng, columns)?,
                CasePart::Switch(sw) => match branch_on_row(sw, columns, self.row) {
                    // The nested form names a stream for its branch, so its body is built as a
                    // column of one row.
                    Some((id, case)) => {
                        let one = Stream::for_row(self.seed, &format!("#{id}"), self.row);
                        first(memory::case_values(
                            case,
                            1,
                            prng,
                            self.env,
                            Some(&one),
                            columns,
                        )?)
                    }
                    None => String::new(),
                },
            });
        }
        Ok(text)
    }
}

/// The branch of a `<switch>` that `row` takes, with the name its stream goes by.
fn branch_on_row<'a>(
    sw: &'a crate::model::Switch,
    columns: &BTreeMap<String, Vec<Option<String>>>,
    row: usize,
) -> Option<(String, &'a Case)> {
    let key = columns
        .get(&sw.on)
        .and_then(|c| c.get(row))
        .and_then(|v| v.as_deref())
        .unwrap_or("");
    let part = usize::try_from(Branches::of(sw).at(key)).ok()?;
    super::switch_branches::bodies(sw).nth(part)
}

fn first(values: Vec<String>) -> String {
    values.into_iter().next().unwrap_or_default()
}
