//! Where the builder of one sequence puts the dates of its cells: those of the sequence's own value
//! and of each named field, and only of the ones measured from (see
//! [`instants`](crate::sequence::instants)).

use std::collections::BTreeMap;

use super::memory::Env;
use crate::generators::date_offset::Instant;
use crate::sequence::instants;

/// The dates behind named fields, one per row built.
pub(super) type FieldDates = BTreeMap<String, Vec<Instant>>;

pub(super) struct DateKeeper<'k, 'e> {
    env: &'k Env<'e>,
    name: &'k str,
    value: Option<Vec<Instant>>,
    /// The dates of each named field that keeps them.
    pub fields: FieldDates,
}

impl<'k, 'e> DateKeeper<'k, 'e> {
    pub fn new(env: &'k Env<'e>, name: &'k str) -> Self {
        Self {
            env,
            name,
            value: env.measures(name).then(Vec::new),
            fields: FieldDates::new(),
        }
    }

    /// The list to hand the generator that makes the sequence's own value; `None` to keep nothing.
    pub fn of_value(&mut self) -> Option<&mut Vec<Instant>> {
        self.value.as_mut()
    }

    /// The list to hand a named field's generator; `None` to keep nothing.
    pub fn of_field(&mut self, field: &str) -> Option<&mut Vec<Instant>> {
        let kept = self.env.measures(&format!("{}.{field}", self.name));
        kept.then(|| self.fields.entry(field.to_string()).or_default())
    }

    /// Publish what was kept beside the columns of the rows built.
    pub fn publish(self, rows: &[usize], count: usize) {
        if let Some(dates) = self.value {
            let over = instants::over(rows, &dates, count);
            self.env.keep_instants(self.name, over);
        }
        for (field, dates) in self.fields {
            let over = instants::over(rows, &dates, count);
            self.env
                .keep_instants(&format!("{}.{field}", self.name), over);
        }
    }
}
