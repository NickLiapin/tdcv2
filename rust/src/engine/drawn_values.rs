//! What a column DREW, kept beside what its cells print, for the children that name it.
//!
//! `parent="City.Moscow"` picks the rows where the draw came out Moscow. `missing=` can then blank
//! the cell, `case="upper"` print it MOSCOW, `anomaly=` spike it — and the row is a Moscow row all
//! the same. So a column with one of those that some `parent=` names is kept twice, the second
//! time under a name no config can write ([`drawn_name`]).

use crate::format::whitespace::Trimmed;
use crate::generators::imperfections;
use crate::model::{Config, Gen, SequenceSpec, Source};

/// Where the value a column DREW is kept when the cell prints something else.
pub(super) fn drawn_name(name: &str) -> String {
    format!("{name}#drawn")
}

/// Is this a column kept beside the one a config names, rather than one of the config's own?
pub(super) fn is_kept_beside(name: &str) -> bool {
    name.contains('#')
}

/// The attributes that change a cell after its value is drawn.
const AFTER_THE_DRAW: [&str; 8] = [
    "missing",
    "missing_as",
    "missing_when",
    "anomaly",
    "anomaly_factor",
    "anomaly_flag",
    "mask",
    "case",
];

/// Does this generator print anything but what it drew? A repeating column has no one value, and
/// an `http` answer is what the service sent: asking twice for it would call the service twice.
fn prints_another(gen: &Gen) -> bool {
    if gen.gen_type == "http" || !gen.attr_or("repeat", "").trimmed().is_empty() {
        return false;
    }
    !matches!(imperfections::parse_missing(&gen.attrs), Ok(None))
        || !matches!(imperfections::parse_anomaly(&gen.attrs), Ok(None))
        || !gen.attr_or("mask", "").is_empty()
        || !gen.attr_or("case", "").is_empty()
}

/// Does a `parent=` name this column? A member of a pool built inside the rows (`per=`, `renew=`)
/// may name a column of the row too.
fn is_named(name: &str, specs: &[SequenceSpec]) -> bool {
    specs.iter().any(|spec| {
        let parent = spec.parent.as_deref().unwrap_or_default().trimmed();
        parent.split('.').next() == Some(name)
            || matches!(&spec.source, Source::RowPool(pool) if is_named(name, &pool.pool.sequences))
    })
}

/// The generator of a column that must keep what it drew, without what happens after the draw:
/// a `parent=` names the column, and its cells print something else. `None` when nothing needs it.
pub(super) fn drawn_gen(spec: &SequenceSpec, specs: &[SequenceSpec]) -> Option<Gen> {
    let gen = spec.gen().filter(|gen| prints_another(gen))?;
    if !is_named(&spec.name, specs) {
        return None;
    }
    let mut drawn = gen.clone();
    drawn
        .attrs
        .retain(|key, _| !AFTER_THE_DRAW.contains(&key.as_str()));
    Some(drawn)
}

/// The members of env-level `<distinct>` and `<uniq>` groups, each group settled once the column
/// being built stands below the whole of it.
///
/// The group moves or redraws its members' values, so below it what a member drew is no longer
/// what its row holds, and the cell itself is what a later column reads.
#[derive(Clone, Debug)]
pub(super) struct GroupsToSettle {
    pending: Vec<(usize, Vec<String>)>,
}

impl GroupsToSettle {
    pub fn of(config: &Config) -> Self {
        let pending = config
            .env_distinct_groups
            .iter()
            .chain(&config.env_uniq_groups)
            .filter_map(|members| {
                let last = members
                    .iter()
                    .filter_map(|name| config.sequences.iter().position(|s| s.name == *name))
                    .max()?;
                Some((last, members.clone()))
            })
            .collect();
        Self { pending }
    }

    /// The members whose groups end above column `index`, each group named once.
    pub fn settled_above(&mut self, index: usize) -> Vec<String> {
        let (settled, pending) = std::mem::take(&mut self.pending)
            .into_iter()
            .partition(|(last, _)| *last < index);
        self.pending = pending;
        settled
            .into_iter()
            .flat_map(|(_, members): (usize, Vec<String>)| members)
            .collect()
    }
}
