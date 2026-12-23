//! A `<gen type="template">` whose `value` interpolates a column —
//! `value="common.vehicle.model.${{Brand}}"`: the row's own Brand says which pack it draws from.
//!
//! One rule on every engine: the rows whose address comes out the same are a column of their own,
//! built as a template with that address written out is built. They are numbered as they stand in
//! the file and drawn on a stream of their own, the way the rows of a `<switch>` case are. So the
//! shares a pack keeps are exact on every hundred of the rows that read it, and whatever a template
//! takes works here because the same code applies it.
//!
//! The stream is named for the first row of the address, not for its text. The text is data: in
//! another language `medical.diagnosisByAncestry.${{Ancestry}}` ends in another word, and one seed
//! has to land on the same condition there.
//!
//! Each row used to draw for itself, and a weighted pack came out near its shares, not on them.
//!
//! `repeat=` belongs to the whole column: `lengths=` is a share of ITS rows, so the lengths are
//! dealt over them and only the elements are counted address by address.

use std::cell::{Cell, RefCell};
use std::collections::HashMap;
use std::rc::Rc;

use super::memory::{pack_locale, Siblings};
use super::per_row::Stream;
use super::row_pool::Rows;
use super::stream_domain::{counted_partition, Domain, ParentCapable, Partition, Places};
use super::stream_refusals::with_address;
use super::{invalid, EngineError, EngineResult};
use crate::format::interpolate::{self, Lookup};
use crate::generators::repeat::{self, LengthsAt};
use crate::model::{Config, Gen};
use crate::packs::{template_paths, DataPacks};
use crate::parser::config_builder::DEFAULT_INJECT;
use crate::sequence::bound_columns::without_repeats;

/// The addresses one generator comes to, numbered in the order they are met.
#[derive(Debug)]
pub(super) struct Addresses {
    gen: Gen,
    known: RefCell<Known>,
}

#[derive(Debug, Default)]
struct Known {
    numbers: HashMap<String, usize>,
    addresses: Vec<String>,
}

impl Addresses {
    pub fn of(gen: &Gen) -> Self {
        Self {
            gen: gen.clone(),
            known: RefCell::default(),
        }
    }

    fn len(&self) -> usize {
        self.known.borrow().addresses.len()
    }

    fn template(&self) -> &str {
        self.gen.attr_or("value", "")
    }

    /// The columns the address reads, each once.
    fn names(&self) -> Vec<String> {
        without_repeats(interpolate::names_in(self.template(), DEFAULT_INJECT))
    }

    /// The number of the address these cells make.
    fn made_of(&self, cells: &dyn Lookup) -> EngineResult<usize> {
        // An attribute names a column with ${{…}} whatever marker the printed text uses.
        let address = interpolate::apply(self.template(), None, cells)?;
        let mut known = self.known.borrow_mut();
        if let Some(number) = known.numbers.get(&address) {
            return Ok(*number);
        }
        let number = known.addresses.len();
        known.numbers.insert(address.clone(), number);
        known.addresses.push(address);
        Ok(number)
    }

    /// The number of the address row `row` comes to, read off the columns beside it.
    fn beside(&self, siblings: &dyn Siblings, row: usize) -> EngineResult<usize> {
        self.made_of(&SiblingRow { siblings, row })
    }

    /// The number of the address row `row` of a streaming run comes to.
    fn on_row(&self, rows: &dyn Rows, row: i32) -> EngineResult<usize> {
        let cells = RowCells {
            rows,
            row: row.max(0) as usize,
            failure: RefCell::new(None),
        };
        let number = self.made_of(&cells);
        match cells.failure.into_inner() {
            Some(failure) => Err(failure),
            None => number,
        }
    }

    /// The gen with address `number` written out. An address nothing answers to stops the run: the
    /// config never wrote it, so the refusal names the template it came from.
    pub fn gen_of(&self, number: usize, packs: &DataPacks, config: &Config) -> EngineResult<Gen> {
        let address = self.known.borrow().addresses[number].clone();
        if !template_paths::BUILTIN.contains(&address.as_str()) {
            let locale = pack_locale(&self.gen, config);
            // One that is right with a broken file behind it is told that file's own fault.
            let fault = if packs.exists(&address, locale) {
                packs.fault(&address, locale, config.locale_or_default())
            } else {
                Some(format!(
                    "sequence: template value \"{}\" resolved to unknown address \"{address}\"",
                    self.template()
                ))
            };
            if let Some(fault) = fault {
                return invalid(&fault);
            }
        }
        Ok(with_address(&self.gen, address))
    }
}

/// One row of the siblings, as the address of a pack is interpolated against.
struct SiblingRow<'a> {
    siblings: &'a dyn Siblings,
    row: usize,
}

impl Lookup for SiblingRow<'_> {
    fn has(&self, name: &str) -> bool {
        self.siblings.has(name)
    }

    fn value(&self, name: &str) -> String {
        self.siblings.at(name, self.row).unwrap_or_default()
    }
}

/// The same, read off a streaming run, whose cell may fail to be worked out.
struct RowCells<'a> {
    rows: &'a dyn Rows,
    row: usize,
    failure: RefCell<Option<EngineError>>,
}

impl Lookup for RowCells<'_> {
    fn has(&self, name: &str) -> bool {
        self.rows.has(name)
    }

    fn value(&self, name: &str) -> String {
        match self.rows.cell(name, self.row) {
            Ok(cell) => cell.unwrap_or_default(),
            Err(failure) => {
                self.failure.borrow_mut().get_or_insert(failure);
                String::new()
            }
        }
    }
}

/// One value, whatever column is asked for.
struct OneValue<'a>(&'a str);

impl Lookup for OneValue<'_> {
    fn has(&self, _name: &str) -> bool {
        true
    }

    fn value(&self, _name: &str) -> String {
        self.0.to_string()
    }
}

/// The stream the rows of one address are drawn on: the column's own, and the first of the rows.
/// A build with no column of its own has no name to give.
fn stream_of(column: &str, first_row: usize) -> String {
    if column.is_empty() {
        return String::new();
    }
    format!("{column}#at{first_row}")
}

// ── in memory ───────────────────────────────────────────────────────────────

/// The rows of one address: their positions in the column, the rows of the run behind them, and
/// the build that makes them.
pub(super) struct Part {
    pub positions: Vec<usize>,
    pub rows: Vec<usize>,
    pub gen: Gen,
    pub stream: Option<Stream>,
}

/// The column in memory: the rows are in hand, so each address gets its own. `row_at` is the row
/// of the run behind a position.
pub(super) fn parts(
    gen: &Gen,
    count: usize,
    row_at: impl Fn(usize) -> usize,
    stream: Option<&Stream>,
    siblings: &dyn Siblings,
    packs: &DataPacks,
    config: &Config,
) -> EngineResult<Vec<Part>> {
    let addresses = Addresses::of(gen);
    let mut positions: Vec<Vec<usize>> = Vec::new();
    for i in 0..count {
        let part = addresses.beside(siblings, row_at(i))?;
        if part == positions.len() {
            positions.push(Vec::new());
        }
        positions[part].push(i);
    }
    // The lengths of the whole column; none without `repeat=`, and none for a row drawn alone.
    let keyed = stream.filter(|s| !s.id.is_empty() && !(s.one_row && count == 1));
    let lengths = match (repeat::parse(&gen.attrs)?, keyed) {
        (Some(spec), Some(s)) => Some(repeat::deal(&spec, &s.seed, &s.id)?),
        _ => None,
    };
    positions
        .into_iter()
        .enumerate()
        .map(|(part, positions)| {
            let rows: Vec<usize> = positions.iter().map(|&i| row_at(i)).collect();
            let stream = stream.map(|s| {
                let own = lengths.as_ref().map(|l| LengthsAt::of(&positions, l));
                s.with_subset(&stream_of(&s.id, rows[0]), rows.clone())
                    .with_lengths(own)
            });
            Ok(Part {
                gen: addresses.gen_of(part, packs, config)?,
                positions,
                rows,
                stream,
            })
        })
        .collect()
}

/// The gen of a build of row `row` alone, with the address of that row written out.
pub(super) fn written_out(
    gen: &Gen,
    row: usize,
    siblings: &dyn Siblings,
    packs: &DataPacks,
    config: &Config,
) -> EngineResult<Gen> {
    let addresses = Addresses::of(gen);
    addresses.gen_of(addresses.beside(siblings, row)?, packs, config)
}

// ── streaming ───────────────────────────────────────────────────────────────

/// The column for the streaming engines: the rows by address, and what each address builds into.
/// An address is built when the first row that reads it is.
pub(super) struct ByAddress<B> {
    stream_id: String,
    addresses: Rc<Addresses>,
    whole_run: bool,
    rows: Rc<Partition>,
    /// Where the elements of a repeating column stand.
    places: Option<Rc<Places>>,
    built: RefCell<HashMap<usize, Rc<B>>>,
    /// The first row of each address. A run read from its top meets every row once, in order; a
    /// worker that starts further down looks for the first row of an address when it meets one.
    firsts: RefCell<HashMap<usize, i32>>,
    next: Cell<i32>,
}

impl<B> std::fmt::Debug for ByAddress<B> {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("ByAddress")
            .field("stream_id", &self.stream_id)
            .field("addresses", &self.addresses)
            .finish_non_exhaustive()
    }
}

impl<B> ByAddress<B> {
    /// `dealt` is the column of a name when it is dealt from a list.
    pub fn over<'p>(
        stream_id: &str,
        gen: &Gen,
        domain: Domain,
        seed: &str,
        count: i32,
        dealt: impl Fn(&str) -> Option<&'p ParentCapable>,
    ) -> EngineResult<Self> {
        let addresses = Rc::new(Addresses::of(gen));
        let whole_run = domain.whole_run;
        let repeat = repeat::parse(&gen.attrs)?;
        let by_deck = match &repeat {
            Some(_) => None,
            None => dealt_rows(&addresses, &domain, dealt)?,
        };
        let rows = by_deck.unwrap_or_else(|| {
            let (addresses, over) = (addresses.clone(), domain.clone());
            let address_at = move |i: i32, rows: &dyn Rows| -> EngineResult<i32> {
                if !over.has(i, rows)? {
                    return Ok(-1);
                }
                Ok(addresses.on_row(rows, i)? as i32)
            };
            counted_partition(address_at, 1, count)
        });
        let places = match &repeat {
            Some(spec) => {
                let lengths = repeat::deal(spec, seed, stream_id)?;
                let most = spec.max.max(0) as usize;
                Some(Places::of(rows.clone(), domain, lengths, most))
            }
            None => None,
        };
        Ok(Self {
            stream_id: stream_id.to_string(),
            addresses,
            whole_run,
            rows,
            places,
            built: RefCell::default(),
            firsts: RefCell::default(),
            next: Cell::new(0),
        })
    }

    /// The column row `row` is read from, or `None` for a row outside the domain. `build` makes
    /// the rows of one address, given the stream they are drawn on.
    pub fn at(
        &self,
        row: i32,
        rows: &dyn Rows,
        packs: &DataPacks,
        config: &Config,
        build: impl FnOnce(&str, &Gen, Domain) -> EngineResult<B>,
    ) -> EngineResult<Option<Rc<B>>> {
        if row == self.next.get() {
            self.meet_next(rows)?;
        }
        let Ok(part) = usize::try_from(self.rows.part_at(row, rows)?) else {
            return Ok(None);
        };
        if let Some(found) = self.built.borrow().get(&part) {
            return Ok(Some(found.clone()));
        }
        let stream = stream_of(&self.stream_id, self.first_row_of(part, rows)? as usize);
        let gen = self.addresses.gen_of(part, packs, config)?;
        let domain = match &self.places {
            Some(places) => places.domain(part, self.whole_run),
            None => self.rows.domain(part, self.whole_run),
        };
        let built = Rc::new(build(&stream, &gen, domain)?);
        self.built.borrow_mut().insert(part, built.clone());
        Ok(Some(built))
    }

    fn meet_next(&self, rows: &dyn Rows) -> EngineResult<()> {
        let row = self.next.get();
        if let Ok(part) = usize::try_from(self.rows.part_at(row, rows)?) {
            self.firsts.borrow_mut().entry(part).or_insert(row);
        }
        self.next.set(row + 1);
        Ok(())
    }

    fn first_row_of(&self, part: usize, rows: &dyn Rows) -> EngineResult<i32> {
        loop {
            if let Some(row) = self.firsts.borrow().get(&part) {
                return Ok(*row);
            }
            self.meet_next(rows)?;
        }
    }
}

/// The rows of each address read off the deck of the one column that decides it, or `None`. The
/// numbers are the ones counting gives; this only spares a run split over threads the count from
/// its first row.
fn dealt_rows<'p>(
    addresses: &Addresses,
    domain: &Domain,
    dealt: impl Fn(&str) -> Option<&'p ParentCapable>,
) -> EngineResult<Option<Rc<Partition>>> {
    let names = addresses.names();
    let [name] = names.as_slice() else {
        return Ok(None);
    };
    let Some(subject) = dealt(name).filter(|column| column.plain && domain.is_full()) else {
        return Ok(None);
    };
    let mut numbers: HashMap<&str, i32> = HashMap::new();
    for value in subject.values.iter() {
        numbers.insert(value, addresses.made_of(&OneValue(value))? as i32);
    }
    let number_of = |value: &str| numbers.get(value).copied().unwrap_or(-1);
    Ok(Some(subject.split(number_of, addresses.len())))
}
