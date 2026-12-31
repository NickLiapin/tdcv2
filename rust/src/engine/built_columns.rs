//! The columns of a run, and the order they were built in.
//!
//! A map keeps its names in the order of the alphabet, and a caller reads the columns of a run in
//! the order the config declares them. So the map stands with the list of its names beside it, and
//! the two change only together.

use std::collections::BTreeMap;
use std::ops::Deref;

type Cells = Vec<Option<String>>;

#[derive(Clone, Debug, Default)]
pub struct BuiltColumns {
    cells: BTreeMap<String, Cells>,
    order: Vec<String>,
}

impl BuiltColumns {
    /// A column built again keeps the place it had.
    pub fn insert(&mut self, name: String, cells: Cells) {
        if !self.cells.contains_key(&name) {
            self.order.push(name.clone());
        }
        self.cells.insert(name, cells);
    }

    pub fn get_mut(&mut self, name: &str) -> Option<&mut Cells> {
        self.cells.get_mut(name)
    }

    /// Those of `other` after these, in their own order.
    pub fn extend(&mut self, mut other: BuiltColumns) {
        for name in other.order {
            if let Some(cells) = other.cells.remove(&name) {
                self.insert(name, cells);
            }
        }
    }

    pub fn remove(&mut self, name: &str) {
        if self.cells.remove(name).is_some() {
            self.order.retain(|kept| kept != name);
        }
    }

    pub fn retain(&mut self, keep: impl Fn(&str) -> bool) {
        self.cells.retain(|name, _| keep(name));
        self.order.retain(|name| keep(name));
    }

    /// The names, first built first.
    pub fn names(&self) -> &[String] {
        &self.order
    }

    /// Every column with its name, first built first.
    pub fn in_order(&self) -> impl Iterator<Item = (&String, &Cells)> {
        self.order
            .iter()
            .filter_map(|name| self.cells.get_key_value(name))
    }
}

impl Deref for BuiltColumns {
    type Target = BTreeMap<String, Cells>;

    fn deref(&self) -> &Self::Target {
        &self.cells
    }
}
