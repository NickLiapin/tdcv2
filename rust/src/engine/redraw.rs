//! One cell of a column built on its own, off the row's own stream.
//!
//! This is how the streaming engines build every drawn cell, and how both engines redraw a value
//! a `<distinct>` group cannot keep: the replacement is a build of ONE row, so no whole-column
//! layout can kick in and hand back the value it was asked to replace. The row travels with it,
//! because a generator may read other columns there — `missing_when=`, a distribution's
//! parameter, a `${{Name}}` in a case — and it is the redrawn row's cells it has to read.

use super::branch_derived;
use super::dealt_parts::{CellPart, CellParts};
use super::distinct_shares::{keeping_pick, JointDecks};
use super::dynamic_template;
use super::held_elements::Dealt;
use super::memory::{self, Around, Beside, BesideRow, Env, Neighbours, SiblingScope, Siblings};
use super::per_row::{self, Stream};
use super::switch_branches::Branches;
use super::EngineResult;
use crate::distribution::deck;
use crate::format::interpolate;
use crate::generators::date_offset::Instant;
use crate::generators::repeat;
use crate::model::{Case, CasePart, Gen, Item, Mix, SequenceSpec, Source, Switch};
use crate::packs::dynamic_address::is_dynamic_template;
use crate::prng::{seekable, Sfc32};
use crate::sequence::cell_notes::CellNotes;
use crate::sequence::instants;
use crate::sequence::list_items::{list_separator, sole_item, sole_part};
use crate::sequence::settled_cells::Drawn;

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
    /// first did. `dates` receives the date the cell was printed from, if it is one.
    pub fn of_gen(
        &self,
        gen: &Gen,
        prng: &mut Sfc32,
        dates: Option<&mut Vec<Instant>>,
    ) -> EngineResult<(String, bool)> {
        self.keeping(gen, &Dealt::default(), prng, dates)
    }

    /// The same for a cell drawn again, with the length and the shares it was `dealt`.
    pub fn keeping(
        &self,
        gen: &Gen,
        dealt: &Dealt,
        prng: &mut Sfc32,
        mut dates: Option<&mut Vec<Instant>>,
    ) -> EngineResult<(String, bool)> {
        let gen = &*keeping_pick(gen, dealt.pick)?;
        if is_dynamic_template(gen) {
            let (packs, config) = (self.env.packs, self.env.config);
            let written =
                dynamic_template::written_out(gen, self.row, self.siblings, packs, config)?;
            return self.of_gen(&written, prng, dates);
        }
        let here = [self.row];
        // The COLUMN's name and row travel with the build: a pack generator's body is seeded
        // from them.
        let mut one = Stream::for_row(self.seed, self.stream_id, self.row);
        one.held = dealt.held();
        if branch_derived::is_row_local(gen) {
            let (env, siblings) = (self.env, self.siblings);
            let built = branch_derived::values(gen, 1, prng, env, Some(&one), siblings, dates)?;
            return Ok((first(built), false));
        }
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
        let drawn = memory::generate_in_column(
            gen,
            1,
            prng,
            self.env,
            dates.as_deref_mut(),
            Some(&scope),
            Some(&one),
        )?;
        let mut spiked = [false];
        let beside = Neighbours {
            siblings: self.siblings,
            rows: &here,
        };
        let flags = Some(&mut spiked[..]);
        let done = memory::finish_into(drawn, &gen.attrs, prng, flags, dates, Some(beside))?;
        Ok((first(done), spiked[0]))
    }

    /// One value of a whole sequence, whatever its shape: a generator, one with a literal glued to
    /// it, an `if=` branch, a `<mix>`, or the branch of a `<switch>` the row's subject selects — a
    /// `<case is="p">` row comes back with another p value. `dealt` is what the row was dealt, when
    /// the redraw is to stay with it.
    pub fn of_sequence(
        &self,
        spec: &SequenceSpec,
        columns: &dyn Beside,
        dealt: &Dealt,
    ) -> EngineResult<Drawn> {
        let mut prng = self.generator();
        match &spec.source {
            Source::Gen(gen) => self.of_sole_gen(gen, dealt, &mut prng),
            Source::Mix(mix) => match dealt.pick.and_then(|case| mix.cases.get(case)) {
                Some(case) => self.of_case(case, &mut prng, columns),
                None => self.of_mix(mix, &mut prng, columns),
            },
            Source::Switch(sw) => match branch_on_row(sw, columns, self.row) {
                Some((_, case)) => self.of_case(case, &mut prng, columns),
                None => Ok(Drawn::default()),
            },
            // A group takes one generator per member (TDC129), so there is one branch, and a row
            // that holds a value to redraw is a row it took.
            Source::Branches(branches, _) => match branches.first() {
                Some(branch) => self.of_sole_gen(&branch.gen, dealt, &mut prng),
                None => Ok(Drawn::default()),
            },
            Source::Items(items) => {
                if let Some(sole) = sole_item(items) {
                    return self.of_sole_gen(sole, dealt, &mut prng);
                }
                let mut value = String::new();
                for item in items {
                    match item {
                        Item::Text(text) => value.push_str(text),
                        Item::Gen(gen) => {
                            value.push_str(&self.keeping(gen, dealt, &mut prng, None)?.0);
                        }
                        Item::Field(_) | Item::Constant { .. } => {}
                    }
                }
                Ok(Drawn {
                    value,
                    ..Drawn::default()
                })
            }
            Source::Fields(_) | Source::Compute(_) | Source::RowPool(_) => Ok(Drawn::default()),
        }
    }

    /// A cell with its loosest generators drawn again, and the others as they were.
    pub fn of_loosest(&self, parts: &CellParts, columns: &dyn Beside) -> EngineResult<Drawn> {
        let mut prng = self.generator();
        let loose = parts.loosest();
        let mut drawn = Drawn::default();
        for part in &parts.parts {
            match part {
                CellPart::Text(literal) => {
                    drawn.value.push_str(&self.of_text(literal, columns)?);
                }
                CellPart::Gen { text, firmness, .. } if *firmness < loose => {
                    drawn.value.push_str(text);
                }
                CellPart::Gen {
                    gen, dealt, sole, ..
                } => {
                    let made = self.of_sole_gen(gen, dealt, &mut prng)?;
                    drawn.value.push_str(&made.value);
                    if *sole {
                        drawn.separator = made.separator;
                        drawn.instant = made.instant;
                    }
                }
            }
        }
        Ok(drawn)
    }

    /// A literal of a case, with the names it reads on this row.
    fn of_text(&self, literal: &str, columns: &dyn Beside) -> EngineResult<String> {
        let row = self.row;
        let beside = BesideRow { columns, row };
        interpolate::apply(literal, self.env.config.inject.as_deref(), &beside)
    }

    /// One value `gen` alone makes.
    fn of_sole_gen(&self, gen: &Gen, dealt: &Dealt, prng: &mut Sfc32) -> EngineResult<Drawn> {
        let mut dates = Vec::new();
        let (value, _) = self.keeping(gen, dealt, prng, Some(&mut dates))?;
        Ok(Drawn {
            value,
            separator: list_separator(gen),
            instant: instants::only(&dates),
        })
    }

    /// The case a draw picks, and its value. One card of a deck keyed by that draw is an exactly
    /// weighted pick.
    fn of_mix(&self, mix: &Mix, prng: &mut Sfc32, columns: &dyn Beside) -> EngineResult<Drawn> {
        if mix.cases.is_empty() {
            return Ok(Drawn::default());
        }
        let weights = deck::percent_weights(mix.percent.as_deref(), mix.cases.len())?;
        let draws = per_row::layout_draws(None, 1, prng);
        let dealt = per_row::layout_deck(None, 1, &weights, &draws, &JointDecks::new())?;
        match mix.cases.get(dealt.category_at(0)) {
            Some(case) => self.of_case(case, prng, columns),
            None => Ok(Drawn::default()),
        }
    }

    fn of_case(&self, case: &Case, prng: &mut Sfc32, columns: &dyn Beside) -> EngineResult<Drawn> {
        let sole = sole_part(case);
        let mut drawn = Drawn::default();
        for (p, part) in case.parts.iter().enumerate() {
            let made = match part {
                CasePart::Text(literal) => Drawn {
                    value: self.of_text(literal, columns)?,
                    ..Drawn::default()
                },
                CasePart::Gen(gen) => self.of_sole_gen(gen, &Dealt::default(), prng)?,
                CasePart::Mix(mix) => self.of_mix(mix, prng, columns)?,
                CasePart::Switch(sw) => self.of_nested_switch(sw, prng, columns)?,
            };
            drawn.value.push_str(&made.value);
            if sole == Some(p) {
                drawn.separator = made.separator;
                drawn.instant = made.instant;
            }
        }
        Ok(drawn)
    }

    /// The nested form names a stream for its branch, so its body is built as a column of one row.
    fn of_nested_switch(
        &self,
        sw: &Switch,
        prng: &mut Sfc32,
        columns: &dyn Beside,
    ) -> EngineResult<Drawn> {
        let Some((id, case)) = branch_on_row(sw, columns, self.row) else {
            return Ok(Drawn::default());
        };
        let one = Some(Stream::for_row(self.seed, &format!("#{id}"), self.row));
        let mut notes = CellNotes::of(1, true, true, false);
        let values = memory::case_values(
            case,
            1,
            prng,
            self.env,
            one.as_ref(),
            Around {
                columns,
                siblings: self.siblings,
            },
            notes.as_mut(),
        )?;
        let (separators, instants) = notes.map_or((None, None), |n| (n.separators, n.instants));
        Ok(Drawn {
            value: first(values),
            separator: separators.and_then(|s| s.into_iter().next()).flatten(),
            instant: instants::only(&instants.unwrap_or_default()),
        })
    }
}

/// The branch of a `<switch>` that `row` takes, with the name its stream goes by.
fn branch_on_row<'a>(
    sw: &'a Switch,
    columns: &dyn Beside,
    row: usize,
) -> Option<(String, &'a Case)> {
    let key = columns.text(&sw.on, row).unwrap_or_default();
    let part = usize::try_from(Branches::of(sw).at(&key)).ok()?;
    super::switch_branches::bodies(sw).nth(part)
}

fn first(values: Vec<String>) -> String {
    values.into_iter().next().unwrap_or_default()
}
