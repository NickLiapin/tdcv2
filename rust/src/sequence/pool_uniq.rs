//! `<uniq>` around references to one pool: no two rows take the same combination of members.
//!
//! A pick holds no share, so a row that repeats an earlier one may take any other members that the
//! `filter=` of each reference lets through there. The picks used to trade rows, as the values of a
//! list do, and a row was handed a member its own filter had refused.
//!
//!   1. A row that repeats an earlier one draws again, a thousand times at most.
//!   2. By then nearly everything it may have is taken. It gets the first combination that is still
//!      free, or the one of a row that can move on to another (an augmenting path of a bipartite
//!      matching). So a run is refused only when there are too few combinations for its rows.

use std::collections::{HashMap, HashSet, VecDeque};

use super::distinct_repair::FUSE;
use crate::engine::EngineResult;

/// The member each reference takes on one row; -1 where it has none.
pub type Picks = Vec<isize>;

/// The rows of a group, and what each of them may have.
pub trait PickedRows {
    fn count(&self) -> usize;

    /// What row `k` draws, attempt 0 being its plain draw; `None` when a filter lets none through.
    fn draw(&self, k: usize, attempt: usize) -> EngineResult<Option<Picks>>;

    /// Every combination row `k` may have.
    fn every(&self, k: usize) -> EngineResult<Vec<Picks>>;

    /// Rows of one kind may have the same combinations.
    fn kind(&self, k: usize) -> Vec<Option<String>>;
}

/// The picks of each row, and how many rows have a combination of their own: all of them, or as
/// many as there can be.
pub fn different_picks(rows: &dyn PickedRows) -> EngineResult<(Vec<Picks>, usize)> {
    let mut settling = Settling {
        rows,
        picks: Vec::with_capacity(rows.count()),
        holders: HashMap::with_capacity(rows.count()),
        kinds: HashMap::new(),
        full: HashSet::new(),
    };
    let mut repeated = Vec::new();
    for k in 0..rows.count() {
        let first = rows.draw(k, 0)?.unwrap_or_default();
        settling.picks.push(first.clone());
        if settling.holders.contains_key(&first) {
            repeated.push(k);
        } else {
            settling.holders.insert(first, k);
        }
    }
    let mut placed = rows.count() - repeated.len();
    for k in repeated {
        if settling.full.contains(&rows.kind(k)) {
            continue;
        }
        if settling.draw_again(k)? || settling.make_room(k)? {
            placed += 1;
        }
    }
    Ok((settling.picks, placed))
}

type Kind = Vec<Option<String>>;

struct Settling<'r> {
    rows: &'r dyn PickedRows,
    picks: Vec<Picks>,
    holders: HashMap<Picks, usize>,
    /// What the rows of one kind may have, and the place of the first that nobody holds. Nothing
    /// taken is ever given back, so the place only grows.
    kinds: HashMap<Kind, (Vec<Picks>, usize)>,
    /// The kinds that hold everything they may have, as does every row they could ask to move on.
    full: HashSet<Kind>,
}

impl Settling<'_> {
    /// Row `k` holds `taken` from now on; what it held before.
    fn take(&mut self, k: usize, taken: Picks) -> Picks {
        self.holders.insert(taken.clone(), k);
        std::mem::replace(&mut self.picks[k], taken)
    }

    fn draw_again(&mut self, k: usize) -> EngineResult<bool> {
        for attempt in 1..=FUSE {
            if let Some(drawn) = self.rows.draw(k, attempt)? {
                if !self.holders.contains_key(&drawn) {
                    self.take(k, drawn);
                    return Ok(true);
                }
            }
        }
        Ok(false)
    }

    fn make_room(&mut self, k: usize) -> EngineResult<bool> {
        // Which row would take a combination, were it given up.
        let mut asked_by: HashMap<Picks, usize> = HashMap::new();
        let mut seen: HashSet<Kind> = HashSet::new();
        let mut queue = VecDeque::from([k]);
        while let Some(asked) = queue.pop_front() {
            let name = self.rows.kind(asked);
            if self.full.contains(&name) || seen.contains(&name) {
                continue;
            }
            if !self.kinds.contains_key(&name) {
                let every = self.rows.every(asked)?;
                self.kinds.insert(name.clone(), (every, 0));
            }
            let mut free = None;
            if let Some((every, next)) = self.kinds.get_mut(&name) {
                while *next < every.len() && self.holders.contains_key(&every[*next]) {
                    *next += 1;
                }
                free = every.get(*next).cloned();
                for one in every.iter().filter(|_| free.is_none()) {
                    if !asked_by.contains_key(one) {
                        asked_by.insert(one.clone(), asked);
                        queue.push_back(self.holders[one]);
                    }
                }
            }
            if let Some(free) = free {
                self.hand_on(k, asked, free, &asked_by);
                return Ok(true);
            }
            seen.insert(name);
        }
        self.full.extend(seen);
        Ok(false)
    }

    /// Each row on the way hands what it held to the one that asked for it.
    fn hand_on(
        &mut self,
        k: usize,
        mut row: usize,
        mut given: Picks,
        asked_by: &HashMap<Picks, usize>,
    ) {
        loop {
            let held = self.take(row, given);
            if row == k {
                return;
            }
            row = asked_by[&held];
            given = held;
        }
    }
}
