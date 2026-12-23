//! What goes with a cell when a `<distinct>` draws it again or a `<uniq>` moves it to another row:
//! the elements of its list ([`list_items`](super::list_items)) and the date it was printed from
//! ([`instants`](super::instants)).
//!
//! Both groups are settled on the finished TEXTS, so both would leave what stands beside the text
//! behind.

use std::collections::{HashMap, VecDeque};

use super::list_items::Separator;
use crate::generators::date_offset::Instant;

/// One value drawn again for one row, and what is known of it beside the text.
#[derive(Clone, Debug, Default)]
pub struct Drawn {
    pub value: String,
    /// What joins it when it is a list.
    pub separator: Option<Separator>,
    /// The date it was printed from; `None` for a text.
    pub instant: Instant,
}

/// Which row each moved cell came from, told by the texts alone.
///
/// The group rearranges texts, so between `rows` the column holds the same ones as before. A row
/// whose text did not change kept its cell. Each other row, in the order of the file, takes the
/// first row, not taken yet, that lost its text. Two cells can print alike and differ in what
/// stands beside them — two times of one day — and either answer is a cell that was drawn and is
/// printed once, on a row that shows its text.
pub fn source_rows<'t>(
    rows: &[usize],
    before: impl Fn(usize) -> &'t str,
    after: impl Fn(usize) -> &'t str,
) -> HashMap<usize, usize> {
    let changed: Vec<usize> = rows
        .iter()
        .copied()
        .filter(|&row| before(row) != after(row))
        .collect();
    let mut holders: HashMap<&str, VecDeque<usize>> = HashMap::new();
    for &row in &changed {
        holders.entry(before(row)).or_default().push_back(row);
    }
    changed
        .iter()
        .filter_map(|&row| Some((row, holders.get_mut(after(row))?.pop_front()?)))
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::sequence::list_items::Cuts;

    #[test]
    fn a_moved_cell_takes_its_separator_along() {
        // Rows 0 and 2 held the same text, one of them as a list. Row 2 still shows it, so it kept
        // its cell, and row 1 took row 0's.
        let before = ["a;b", "c", "a;b"];
        let after = ["c", "a;b", "a;b"];
        let from = source_rows(&[0, 1, 2], |row| before[row], |row| after[row]);
        let cuts = Cuts::Rows(vec![Some(Separator::from(";")), None, None]).moved(3, &from);
        assert_eq!(cuts.items(0, Some(after[0])), ["c"]);
        assert_eq!(cuts.items(1, Some(after[1])), ["a", "b"]);
        assert_eq!(cuts.items(2, Some(after[2])), ["a;b"]);
    }
}
