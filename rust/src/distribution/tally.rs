//! Counting rows in the order of the file, without holding the file.
//!
//! ── What it is for ───────────────────────────────────────────────────────────
//! A share inside a group — `parent="City.Moscow"`, a `<mix>` or `<switch>` case, an `if=`
//! branch — is dealt from a deck of its own, and a deck is exact on every full window of the rows
//! it is dealt over. Which rows those are is decided by how the group's rows are NUMBERED.
//! Numbered 0, 1, 2 … as they stand in the file, the first hundred Moscow rows are the first
//! hundred cards, so 33/33/34 is 33/33/34 on every hundred of them. Numbered by anything else — a
//! row's place in its parent's deck, say — each hundred of the FILE is a mix of cards from
//! several windows, and 33/33/34 comes out as 29/39/32.
//!
//! So the number a row needs is a count: how many rows above it are in the same group. The deck
//! helps — a full window holds each value exactly `q_v` times, so only the row's own window has to
//! be walked. A group decided by something that is not a deck (a formula, a condition on two
//! columns) has no window, and is counted from the first row.
//!
//! ── What it costs ────────────────────────────────────────────────────────────
//! Read forward, each row is worked out once and remembered for a stretch of 4,096 rows; a few
//! stretches are kept, so a reader that looks ahead and comes back finds its place. Of a longer
//! window only one running total per stretch and lane is kept, and a jump lands on the nearest
//! one. A row's number never depends on the rows below it, so a longer run numbers the same rows
//! the same way.
//!
//! ── Who works a row out ──────────────────────────────────────────────────────
//! A tally does not hold the question it counts the answers to: every method takes it as
//! `card_at`, because the streaming engine asks it of a registry the tally cannot borrow. The
//! question may itself read another tally — a branch's rows counted over a parent's — so no cell
//! of this one is borrowed while it is being answered.

use std::cell::RefCell;
use std::rc::Rc;

use crate::distribution::deck::Deck;

/// Rows worked out and remembered together.
const STRETCH: u64 = 4096;
/// Stretches kept at once.
const KEPT: usize = 4;
/// Windows whose stretch totals are kept at once.
const LEDGERS: usize = 2;

/// What a full window of a deck adds to each lane.
#[derive(Clone, Debug)]
struct Window {
    rows: u64,
    adds: Vec<u64>,
}

/// A run of consecutive rows, worked out from its first row on.
#[derive(Clone, Debug, Default)]
struct Stretch {
    /// The absolute index of its first row.
    start: u64,
    /// The first row it does not hold; equal to `start` in a slot nothing was opened in.
    end: u64,
    /// What each row holds, for the rows worked out so far.
    cards: Vec<i32>,
    /// What each row's lane held before the row.
    before: Vec<u64>,
    /// What every lane holds before the first row not worked out yet.
    running: Vec<u64>,
}

impl Stretch {
    fn holds(&self, idx: u64) -> bool {
        idx >= self.start && idx < self.end
    }

    /// The first row not worked out yet.
    fn next(&self) -> u64 {
        self.start + self.cards.len() as u64
    }
}

/// The lane totals at the start of each stretch of one window, as far as it was walked.
#[derive(Clone, Debug, Default)]
struct Ledger {
    window: u64,
    starts: Vec<Vec<u64>>,
}

/// Counts of rows, one per lane.
///
/// `card_at(idx)` in every method is what row `idx` holds: a card, or −1 when the row counts
/// nowhere. It must give the same answer every time it is asked about the same row. What it can
/// fail with is the caller's: a deck answers for every row, a condition may not.
#[derive(Clone, Debug)]
pub struct Tally {
    /// How many separate counts are kept. A count no deck decides makes more when a row names one.
    lanes: usize,
    /// How many cards one lane has, when a card is a lane and a step together
    /// ([`Tally::adding`]); 0 otherwise.
    width: usize,
    /// The lane a card counts in, −1 for none. A card is its own lane when this is absent.
    lane_of: Option<Rc<[i32]>>,
    /// How much a card adds to its lane; 1 when absent.
    step_of: Option<Vec<u64>>,
    window: Option<Window>,
    kept: [RefCell<Stretch>; KEPT],
    ledgers: [RefCell<Ledger>; LEDGERS],
}

impl Tally {
    /// A count of rows no deck decides: it starts at the first row and knows no window.
    pub fn counting(lanes: usize) -> Self {
        Self::with(lanes, None, None, None)
    }

    /// Rows counted from the first one, each adding a number of its own to its lane: a card is
    /// `lane * width + number`, and `width` one more than the largest number.
    pub fn adding(width: usize) -> Self {
        Self {
            width: width.max(1),
            ..Self::counting(1)
        }
    }

    /// The rows of a deck, counted by the lane each card belongs to: `lane_of` puts a card into a
    /// lane, −1 for none, and `step_of` says how much it adds there, 1 when absent.
    pub fn of_deck(
        deck: &Deck,
        lanes: usize,
        lane_of: impl Into<Rc<[i32]>>,
        step_of: Option<Vec<u64>>,
    ) -> Self {
        let lane_of = lane_of.into();
        let mut adds = vec![0u64; lanes];
        for (card, &q) in deck.shape.q.iter().enumerate() {
            let lane = if q == 0 {
                -1
            } else {
                lane_of.get(card).copied().unwrap_or(-1)
            };
            if let Some(add) = lane_index(lane).and_then(|l| adds.get_mut(l)) {
                *add += q * step_of
                    .as_ref()
                    .map_or(1, |s| s.get(card).copied().unwrap_or(1));
            }
        }
        let rows = deck.window();
        // A deck dealt whole-run over no rows has no window to count in, and no row to ask about.
        let window = (rows > 0).then_some(Window { rows, adds });
        Self::with(lanes, Some(lane_of), step_of, window)
    }

    fn with(
        lanes: usize,
        lane_of: Option<Rc<[i32]>>,
        step_of: Option<Vec<u64>>,
        window: Option<Window>,
    ) -> Self {
        Self {
            lanes,
            width: 0,
            lane_of,
            step_of,
            window,
            kept: Default::default(),
            ledgers: Default::default(),
        }
    }

    /// What row `idx` holds. Never walks: a row far from the last one is worked out alone.
    pub fn card<E, F>(&self, idx: u64, card_at: &F) -> Result<i32, E>
    where
        F: Fn(u64) -> Result<i32, E>,
    {
        if let Some(slot) = self.held(idx) {
            let next = {
                let kept = self.kept[slot].borrow();
                if idx < kept.next() {
                    return Ok(kept.cards[(idx - kept.start) as usize]);
                }
                kept.next()
            };
            if idx == next {
                let card = card_at(idx)?;
                self.push(slot, idx, card);
                return Ok(card);
            }
        }
        card_at(idx)
    }

    /// What row `idx`'s lane holds before it, or `None` when the row counts nowhere.
    pub fn before<E, F>(&self, idx: u64, card_at: &F) -> Result<Option<u64>, E>
    where
        F: Fn(u64) -> Result<i32, E>,
    {
        if idx == 0 {
            let card = self.card(0, card_at)?;
            return Ok(self.lane(card).map(|_| 0));
        }
        let slot = self.reach(idx, card_at)?;
        let kept = self.kept[slot].borrow();
        let o = (idx - kept.start) as usize;
        Ok(self.lane(kept.cards[o]).map(|_| kept.before[o]))
    }

    /// What each lane holds before row `idx` — over the rows `[0, idx)`.
    pub fn totals<E, F>(&self, idx: u64, card_at: &F) -> Result<Vec<u64>, E>
    where
        F: Fn(u64) -> Result<i32, E>,
    {
        if idx == 0 {
            return Ok(vec![0; self.lanes]);
        }
        let slot = self.reach(idx - 1, card_at)?;
        let kept = self.kept[slot].borrow();
        let mut out = kept.running.clone();
        // Rows past the last one asked for are already counted in; take them back off.
        for &card in &kept.cards[(idx - kept.start) as usize..] {
            if let Some(lane) = self.lane(card) {
                out[lane] -= self.step(card);
            }
        }
        Ok(out)
    }

    /// The row for which [`Tally::before`] answers `held` in this lane. For the rows of a deck whose
    /// cards add 1 each.
    pub fn row_of<E, F>(&self, lane: usize, held: u64, card_at: &F) -> Result<u64, E>
    where
        F: Fn(u64) -> Result<i32, E>,
    {
        let window = self.window.as_ref().filter(|window| window.adds[lane] > 0);
        let Some(Window { rows, adds }) = window else {
            return Ok(0);
        };
        let mut low = held / adds[lane] * rows;
        let mut high = low + rows - 1;
        while low < high {
            let mid = low + (high - low) / 2;
            if self.totals(mid + 1, card_at)?[lane] > held {
                high = mid;
            } else {
                low = mid + 1;
            }
        }
        Ok(low)
    }

    /// The lane a card counts in.
    fn lane(&self, card: i32) -> Option<usize> {
        let card = usize::try_from(card).ok()?;
        match &self.lane_of {
            Some(lane_of) => lane_index(*lane_of.get(card)?).filter(|lane| *lane < self.lanes),
            None if self.width > 0 => Some(card / self.width),
            None => Some(card),
        }
    }

    fn step(&self, card: i32) -> u64 {
        match (&self.step_of, usize::try_from(card)) {
            (_, Ok(card)) if self.width > 0 => (card % self.width) as u64,
            (Some(steps), Ok(card)) => steps.get(card).copied().unwrap_or(1),
            _ => 1,
        }
    }

    /// The stretch holding `idx`, if it is one of the kept ones.
    fn held(&self, idx: u64) -> Option<usize> {
        self.kept.iter().position(|slot| slot.borrow().holds(idx))
    }

    /// The stretch holding `idx`, worked out at least that far.
    fn reach<E, F>(&self, idx: u64, card_at: &F) -> Result<usize, E>
    where
        F: Fn(u64) -> Result<i32, E>,
    {
        let slot = match self.held(idx) {
            Some(slot) => slot,
            None => self.open(idx, card_at)?,
        };
        loop {
            let next = self.kept[slot].borrow().next();
            if next > idx {
                return Ok(slot);
            }
            let card = card_at(next)?;
            self.push(slot, next, card);
        }
    }

    /// Row `idx`, the next one of the stretch in `slot`, holds `card`.
    fn push(&self, slot: usize, idx: u64, card: i32) {
        let mut kept = self.kept[slot].borrow_mut();
        if kept.next() != idx {
            return;
        }
        let held = match self.lane(card) {
            Some(lane) => {
                let running = at_lane(&mut kept.running, lane);
                let held = *running;
                *running = held + self.step(card);
                held
            }
            None => 0,
        };
        kept.cards.push(card);
        kept.before.push(held);
    }

    /// Start the stretch holding `idx`, in the slot of the one it takes the place of.
    fn open<E, F>(&self, idx: u64, card_at: &F) -> Result<usize, E>
    where
        F: Fn(u64) -> Result<i32, E>,
    {
        let (window, base, rows) = self.window_of(idx);
        let at = (idx - base) / STRETCH;
        let mut running = self.start_of(window, at, card_at)?;
        if let Some(deck) = &self.window {
            for (lane, held) in running.iter_mut().enumerate() {
                *held += window * deck.adds[lane];
            }
        }
        let start = base + at * STRETCH;
        let number = match rows {
            Some(rows) => window * rows.div_ceil(STRETCH) + at,
            None => at,
        };
        let slot = (number % KEPT as u64) as usize;
        let mut kept = self.kept[slot].borrow_mut();
        kept.start = start;
        kept.end = match rows {
            Some(rows) => (start + STRETCH).min(base + rows),
            None => start + STRETCH,
        };
        kept.cards.clear();
        kept.before.clear();
        kept.running = running;
        Ok(slot)
    }

    /// The window `idx` stands in, that window's first row, and how many rows a window has.
    fn window_of(&self, idx: u64) -> (u64, u64, Option<u64>) {
        match &self.window {
            Some(Window { rows, .. }) => {
                let window = idx / rows;
                (window, window * rows, Some(*rows))
            }
            None => (0, 0, None),
        }
    }

    /// The lane totals at the start of stretch `at` of a window, within that window.
    fn start_of<E, F>(&self, window: u64, at: u64, card_at: &F) -> Result<Vec<u64>, E>
    where
        F: Fn(u64) -> Result<i32, E>,
    {
        if at == 0 {
            return Ok(vec![0; self.lanes]);
        }
        let base = match &self.window {
            Some(deck) => window * deck.rows,
            None => 0,
        };
        let ledger = &self.ledgers[(window % LEDGERS as u64) as usize];
        loop {
            let (known, mut totals) = {
                let mut ledger = ledger.borrow_mut();
                if ledger.window != window || ledger.starts.is_empty() {
                    ledger.window = window;
                    ledger.starts = vec![vec![0; self.lanes]];
                }
                let known = ledger.starts.len() as u64;
                if known > at {
                    return Ok(ledger.starts[at as usize].clone());
                }
                (known, ledger.starts[known as usize - 1].clone())
            };
            let from = base + (known - 1) * STRETCH;
            for idx in from..from + STRETCH {
                let card = self.card(idx, card_at)?;
                if let Some(lane) = self.lane(card) {
                    *at_lane(&mut totals, lane) += self.step(card);
                }
            }
            let mut ledger = ledger.borrow_mut();
            if ledger.window == window && ledger.starts.len() as u64 == known {
                ledger.starts.push(totals);
            }
        }
    }
}

/// The total of `lane`, made when a row is the first to name it.
fn at_lane(totals: &mut Vec<u64>, lane: usize) -> &mut u64 {
    if lane >= totals.len() {
        totals.resize(lane + 1, 0);
    }
    &mut totals[lane]
}

fn lane_index(lane: i32) -> Option<usize> {
    usize::try_from(lane).ok()
}
