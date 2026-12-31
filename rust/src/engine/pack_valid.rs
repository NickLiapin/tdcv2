//! Reject-and-retry for a pack's `<valid>` guard.
//!
//! Some identifiers have combinations that were never issued — a region code that does not exist, a
//! date inside a national ID that never happened. A pack states the rule as a predicate and the
//! engine draws again until it passes.
//!
//! What is drawn again is chosen so that a share the pack declares survives. A guard on a check digit
//! has nothing to say about a 60/40 split written beside it, and drawing the split again for the
//! rejected rows took it off its hundred: 597 rows of 1000 where 600 were asked for. So a sequence
//! the guard does not read is left alone; of those it reads, the ones that declare no share go first;
//! and only when those cannot answer the guard are the shares dealt again, over the rejected rows as
//! a column of their own. `C` of a 60/30/10 list that the guard never accepts then leaves its rows to
//! `A` and `B` at two to one, which is their share of what passes.
//!
//! Every shape a body may hold is drawn again the way it was drawn: by the same builder.

use std::collections::{BTreeMap, BTreeSet};

use super::body_reads::{owns_column, read_by, readers_of};
use super::built_columns::BuiltColumns;
use super::memory::{self, ColumnFields, Env, Part, Standing};
use super::pack_generator::{body_config, Pinned};
use super::{invalid, EngineError, EngineResult};
use crate::compute;
use crate::model::SequenceSpec;
use crate::packs::body_walk::{field_names_in, gens_of};
use crate::packs::pack_body::declares_a_share;
use crate::parser::ast::Element;
use crate::prng::Sfc32;

/// How many redraws a guard gets before the pack is called impossible.
const FUSE: usize = 100;

/// Attempts that leave a declared share where it is, before the shares are dealt again too.
const KEEP_SHARES_FOR: usize = 50;

struct Redraw<'r, 'e> {
    specs: &'r [SequenceSpec],
    standing: &'r mut Standing,
    count: usize,
    prng: &'r mut Sfc32,
    one_row: bool,
    /// What the body was built with: its config, its packs.
    env: &'r Env<'e>,
}

/// Draw again, for every row whose predicate is false, what the predicate reads.
///
/// Each attempt has a stream of its own, so the result is a function of the seed and the row. A
/// sequence the caller pinned with a parameter is never drawn again.
pub(super) fn enforce(
    guard: &Element,
    pinned: &Pinned,
    standing: &mut Standing,
    count: usize,
    prng: &mut Sfc32,
    one_row: bool,
    env: &Env,
) -> EngineResult<()> {
    let mut redraw = Redraw {
        specs: &pinned.specs,
        standing,
        count,
        prng,
        one_row,
        env,
    };
    let rejected = redraw.rejected(guard, 0..count)?;
    if rejected.is_empty() {
        return Ok(());
    }
    redraw.run(guard, pinned, rejected)
}

impl Redraw<'_, '_> {
    /// Those of `rows` the guard turns down.
    fn rejected(
        &self,
        guard: &Element,
        rows: impl IntoIterator<Item = usize>,
    ) -> EngineResult<Vec<usize>> {
        let mut out = Vec::new();
        for row in rows {
            let fields = ColumnFields {
                columns: &self.standing.columns,
                row,
            };
            if !compute::evaluate_predicate(guard, &fields)
                .map_err(|e| EngineError::Invalid(e.message))?
            {
                out.push(row);
            }
        }
        Ok(out)
    }

    fn run(
        &mut self,
        guard: &Element,
        pinned: &Pinned,
        mut rejected: Vec<usize>,
    ) -> EngineResult<()> {
        let specs = self.specs;
        let drawn = |at: usize| !pinned.holds(&specs[at].name);
        let those = |test: &dyn Fn(usize) -> bool| -> Vec<usize> {
            (0..specs.len()).filter(|&at| test(at)).collect()
        };
        let read = read_by(field_names_in(guard), specs);
        // What decides the answer: everything the guard reads but a value worked out from the rest,
        // and a parameter the caller pinned.
        let deciding = those(&|at| read.contains(&at) && !specs[at].is_computed() && drawn(at));
        if deciding.is_empty() {
            return nothing_to_redraw(pinned);
        }
        let followers = readers_of(&deciding, specs);
        let free: Vec<usize> = deciding
            .iter()
            .copied()
            .filter(|&at| !followers.contains(&at) && !self.keeps_share(&specs[at]))
            .collect();
        let moved = readers_of(&free, specs);
        let moved_and_read = those(&|at| read.contains(&at) && moved.contains(&at) && drawn(at));
        let computed_and_read =
            those(&|at| read.contains(&at) && specs[at].is_computed() && drawn(at));

        for attempt in 1..=FUSE {
            if attempt <= KEEP_SHARES_FOR && !free.is_empty() {
                self.draw_again(&free, &rejected, attempt)?;
                self.follow(&moved_and_read, &rejected)?;
            } else {
                self.draw_again(&deciding, &rejected, attempt)?;
                self.follow(&computed_and_read, &rejected)?;
            }
            rejected = self.rejected(guard, rejected)?;
            if rejected.is_empty() {
                // And whatever else in the body reads a value that has changed.
                let rest = those(&|at| followers.contains(&at) && !read.contains(&at) && drawn(at));
                let every: Vec<usize> = (0..self.count).collect();
                return self.follow(&rest, &every);
            }
        }
        invalid(&format!(
            "pack generator <valid> constraint could not be satisfied for row {} after {FUSE} \
             attempts — the base cannot produce a valid value",
            rejected[0]
        ))
    }

    /// Does this sequence keep a share: one it declares, or one of the weighted list it draws from?
    fn keeps_share(&self, spec: &SequenceSpec) -> bool {
        let packs = self.env.packs;
        declares_a_share(spec)
            || gens_of(spec)
                .into_iter()
                .filter(|gen| gen.gen_type == "template")
                .any(|gen| {
                    let path = gen.attr_or("value", "");
                    let run = self.env.config.locale_or_default();
                    let locale = memory::pack_locale(gen, self.env.config);
                    packs
                        .find(&packs.resolve(path, locale))
                        .is_some_and(|entry| entry.weighted())
                        || packs.needs_whole_column(path, locale, run)
                })
    }

    /// Draw `again` for `rows`, as a column that holds nothing but those rows.
    fn draw_again(&mut self, again: &[usize], rows: &[usize], attempt: usize) -> EngineResult<()> {
        let seed = format!("{}|valid|{attempt}", self.env.config.seed);
        let built = self.build(again, rows, seed)?;
        let from: Vec<usize> = (0..rows.len()).collect();
        self.copy_rows(again, &built, rows, &from);
        Ok(())
    }

    /// Bring the sequences that read a redrawn value up to date, on `rows`.
    ///
    /// A computed one is worked out again from its row. Any other is built as it was the first time,
    /// off the same seed, so a `<mix>` that prints the redrawn number keeps every row on the branch
    /// its share gave it.
    fn follow(&mut self, behind: &[usize], rows: &[usize]) -> EngineResult<()> {
        for &at in behind {
            let spec = &self.specs[at];
            if let crate::model::Source::Compute(tree) = &spec.source {
                let mask = memory::parent_mask(spec, &self.standing.columns, self.count)?;
                for &row in rows {
                    let columns = &self.standing.columns;
                    let value = if mask[row] {
                        Some(memory::compute_row(&spec.name, tree, columns, row)?)
                    } else {
                        None
                    };
                    if let Some(column) = self.standing.columns.get_mut(&spec.name) {
                        column[row] = value;
                    }
                }
                continue;
            }
            let every: Vec<usize> = (0..self.count).collect();
            let built = self.build(&[at], &every, self.env.config.seed.clone())?;
            self.copy_rows(&[at], &built, rows, rows);
        }
        Ok(())
    }

    fn owned(&self, by: &[usize], column: &str) -> bool {
        by.iter().any(|&at| owns_column(&self.specs[at], column))
    }

    fn build(&mut self, only: &[usize], rows: &[usize], seed: String) -> EngineResult<Standing> {
        let config = body_config(
            self.env.config,
            seed,
            self.env.config.inject.as_deref().unwrap_or_default(),
        );
        let env = Env::for_body(&config, self.specs, self.env.measured.clone(), self.env);
        // Every column but those being built, cut down to the rows: what they may read.
        let above = Standing {
            columns: self.columns_beside(only, rows),
            instants: self.cut_down(only, &self.standing.instants, rows),
            lists: self
                .standing
                .lists
                .iter()
                .filter(|(name, _)| !self.owned(only, name))
                .map(|(name, cuts)| {
                    let members: Vec<isize> = rows.iter().map(|&row| row as isize).collect();
                    (name.clone(), cuts.taken(&members))
                })
                .collect(),
        };
        let specs: Vec<&SequenceSpec> = only.iter().map(|&at| &self.specs[at]).collect();
        let part = Part {
            specs: &specs,
            count: rows.len(),
            prng: &mut *self.prng,
            one_row: self.one_row,
            above: Some(above),
        };
        let mut built = memory::build_columns_into(&env, Some(&BTreeMap::new()), None, part)?;
        built.instants = env.dates();
        built.lists = env.cuts();
        Ok(built)
    }

    fn columns_beside(&self, only: &[usize], rows: &[usize]) -> BuiltColumns {
        let mut kept = BuiltColumns::default();
        for (name, values) in self.standing.columns.in_order() {
            if !self.owned(only, name) {
                let cells = rows.iter().map(|&row| values[row].clone()).collect();
                kept.insert(name.clone(), cells);
            }
        }
        kept
    }

    fn cut_down<T: Clone>(
        &self,
        only: &[usize],
        columns: &BTreeMap<String, Vec<T>>,
        rows: &[usize],
    ) -> BTreeMap<String, Vec<T>> {
        columns
            .iter()
            .filter(|(name, _)| !self.owned(only, name))
            .map(|(name, values)| {
                let kept = rows.iter().map(|&row| values[row].clone()).collect();
                (name.clone(), kept)
            })
            .collect()
    }

    /// Put what was built at `from` into the body's own columns, at `rows`.
    fn copy_rows(&mut self, again: &[usize], built: &Standing, rows: &[usize], from: &[usize]) {
        let names: BTreeSet<&String> = built
            .columns
            .keys()
            .filter(|name| self.owned(again, name))
            .collect();
        for name in names {
            let values = &built.columns[name];
            let Some(target) = self.standing.columns.get_mut(name) else {
                continue;
            };
            for (&row, &at) in rows.iter().zip(from) {
                target[row].clone_from(&values[at]);
            }
            if let Some(target) = self.standing.instants.get_mut(name) {
                let instants = built.instants.get(name);
                for (&row, &at) in rows.iter().zip(from) {
                    target[row] = instants.and_then(|kept| kept[at]);
                }
            }
            // Another `if=` branch may join its list with another separator.
            let cuts = self.standing.lists.get(name).zip(built.lists.get(name));
            if let Some((was, is)) = cuts {
                let moved = rows
                    .iter()
                    .zip(from)
                    .map(|(&row, &at)| (row, is.separator_at(at)));
                let settled = was.redrawn(self.count, moved.collect());
                self.standing.lists.insert(name.clone(), settled);
            }
        }
    }
}

/// A guard whose every input is pinned has had its answer from the start, and a hundred attempts
/// would be a hundred no-ops ending in an error that named neither the parameter nor the value.
fn nothing_to_redraw(pinned: &Pinned) -> EngineResult<()> {
    let named = if pinned.values.is_empty() {
        "the pinned parameters".to_string()
    } else {
        let pairs = pinned.values.iter();
        let shown: Vec<String> = pairs.map(|(k, v)| format!("{k}=\"{v}\"")).collect();
        shown.join(", ")
    };
    invalid(&format!(
        "pack generator <valid> rejects the value built from {named}, and every sequence the guard \
         reads is pinned, so there is nothing left to redraw. Pass a value the pack accepts, or drop \
         the parameter and let the pack draw its own."
    ))
}
