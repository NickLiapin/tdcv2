//! The cumulative tables `poisson` and `zipf` are drawn through, kept between values.
//!
//! A table depends on the parameters alone, and one over ten thousand ranks takes milliseconds to
//! work out. An engine that makes a row at a time reads the parameters again for every row, so
//! without this it built the whole table for each value.

use std::cell::RefCell;
use std::collections::VecDeque;
use std::rc::Rc;

use crate::engine::EngineResult;

/// How many tables are kept: a parameter that reads a column asks for a new one on many rows.
const MOST_TABLES: usize = 64;

/// How many numbers the kept tables may hold together; the largest table alone fits.
const MOST_NUMBERS: usize = 1 << 24;

struct Kept {
    name: &'static str,
    params: [f64; 2],
    table: Rc<[f64]>,
}

thread_local! {
    /// Oldest first. Each thread has its own, so a row never waits for another thread's.
    static KEPT: RefCell<VecDeque<Kept>> = const { RefCell::new(VecDeque::new()) };
}

/// The table of this distribution and these parameters, worked out the first time it is asked for.
pub(super) fn table_of(
    name: &'static str,
    params: [f64; 2],
    build: impl FnOnce() -> EngineResult<Vec<f64>>,
) -> EngineResult<Rc<[f64]>> {
    KEPT.with(|kept| {
        let mut kept = kept.borrow_mut();
        let known = |each: &&Kept| each.name == name && each.params == params;
        if let Some(found) = kept.iter().rev().find(known) {
            return Ok(Rc::clone(&found.table));
        }
        let table: Rc<[f64]> = build()?.into();
        kept.push_back(Kept {
            name,
            params,
            table: Rc::clone(&table),
        });
        let mut numbers: usize = kept.iter().map(|each| each.table.len()).sum();
        while kept.len() > MOST_TABLES || numbers > MOST_NUMBERS {
            numbers -= kept.pop_front().map_or(0, |oldest| oldest.table.len());
        }
        Ok(table)
    })
}
