//! The order a window is dealt in: even from its first row, not only at its end.
//!
//! Why a plain shuffle is not enough. A window of 100 cards shuffled as a whole holds 50/30/20
//! exactly at row 100 and nowhere before it. Its first twenty rows are twenty cards drawn blind:
//! 10/6/4 came out for one seed in twenty, and the worst seeds were nine rows off. A file of
//! twenty rows IS those first twenty rows.
//!
//! So the cards, which lie sorted by value, are cut into tenths, and every ten rows take one card
//! from each. A value that owns three tenths of the cards then gets three rows of every ten. Each
//! tenth is cut into tenths again, and those once more; the tenths of a tenth are taken from its
//! two halves in turn. Hence every 10 rows hold one card of each tenth (shares in 10% are exact),
//! every 20 rows one of each half of a tenth (shares in 5%), every 100 one of each hundredth
//! (shares in 1%), every 1,000 one of each thousandth.
//!
//! What is left after three cuts, or sooner when there are fewer than ten cards, is walked by one
//! step close to the golden section of its size: however many of those cards are out, they lie
//! evenly over it. In a long window two or three more levels of tenths would do the same at twice
//! the price.
//!
//! Any other share ends inside a tenth, a hundredth and so on, and can miss by the card or two
//! dealt from there. Within ten rows the order is a shuffle, so nothing shows a pattern. What the
//! window holds in full does not change: this is still a bijection of its cards.
//!
//! When the cards do not divide. With `n = 10·F + T` cards, `T` of the tenths are one card longer.
//! The first `10·F` rows take `F` cards from every tenth, and the last `T` rows take the odd ones.
//! Which cards are odd would then be fixed by arithmetic, and those cards would never come early,
//! so the whole circle of cards is turned by a keyed step — once, at the first level that does not
//! divide: under a turned circle no card has a fixed place at any level below.
//!
//! The arithmetic is the reference's (`typescript/src/distribution/even-deal.ts`): integers on
//! 32-bit keys, pinned in `deck-vectors.json`.

/// Set apart the draws that one key serves.
const TENTH: u32 = 0x5bd1_e995;
const TURN: u32 = 0x27d4_eb2f;
const ODD: u32 = 0x1656_67b1;

/// The key window `w` is dealt with: a 32-bit avalanche of the deck's key and the window number,
/// so consecutive windows are shuffled independently. `w + 1` is taken modulo 2^32, as the
/// reference's `Math.imul` takes it.
pub fn window_key(key: u32, w: u64) -> u32 {
    let mut h = key ^ (w as u32).wrapping_add(1).wrapping_mul(0x9e37_79b1);
    h = (h ^ (h >> 16)).wrapping_mul(0x85eb_ca6b);
    h = (h ^ (h >> 13)).wrapping_mul(0xc2b2_ae35);
    h ^ (h >> 16)
}

/// One pass over ten places seen as two halves of five: swap, turn each half, swap.
fn stir(x: u32, k: u32) -> u32 {
    let mut half = u32::from(x >= 5);
    let mut place = x - 5 * half;
    half ^= (k >> place) & 1;
    let step = 1 + ((k >> (5 + 2 * half)) & 3);
    let from = (k >> (9 + 9 * half)) & 511;
    place = (from + step * place) % 5;
    half ^= (k >> (27 + place)) & 1;
    5 * half + place
}

/// A shuffle of `0 … 9`. The Feistel walk of `permute` is not used here: on a domain this small it
/// favours some orders, and it costs ten times as much.
fn shuffle_ten(x: u32, key: u32) -> u32 {
    stir(
        (3 * stir(x, key) + 1) % 10,
        (key ^ (key >> 15)).wrapping_mul(0x2c1b_3c6d),
    )
}

/// A shuffle of `0 … n−1`, for `n ≤ 10`.
fn shuffle_few(i: u64, n: u64, key: u32) -> u64 {
    if n <= 1 {
        return 0;
    }
    let mut x = i as u32;
    loop {
        x = shuffle_ten(x, key);
        if u64::from(x) < n {
            return u64::from(x);
        }
    }
}

/// The order `0 … 9` in which a tenth gives out its own tenths: every two in a row come from
/// different halves, and each half is walked in steps of two or three, so that no stretch of it
/// waits long.
fn alternate(m: u32, key: u32) -> u32 {
    let pair = m >> 1;
    let upper = (m & 1) ^ ((key >> (25 + pair)) & 1);
    let (from, step_bit) = if upper == 1 {
        (key >> 12, 30)
    } else {
        (key, 24)
    };
    let step = 2 + ((key >> step_bit) & 1);
    5 * upper + ((from & 4095) + step * pair) % 5
}

/// Of the tenths that are one card longer, `odd` out of ten, the `t`-th.
fn longer_tenth(t: u64, odd: u64) -> u64 {
    ((t + 1) * 10).div_ceil(odd) - 1
}

/// How many times the cards are cut into tenths.
const LEVELS: u32 = 3;

/// The steps at most ten cards are walked by, by their number. None is written for four and six:
/// every step that visits them all goes from a card to its neighbour, so they are shuffled.
const FEW_STEPS: [u64; 11] = [0, 1, 1, 1, 0, 3, 0, 4, 5, 5, 7];

/// The fixed part of an even deal: how many cards, and how a thousandth of them is walked.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct EvenDeal {
    /// Cards in the window.
    n: u64,
    /// The smaller of the two sizes a thousandth may have; the other is one card more.
    least: u64,
    /// The step each of the two sizes is walked by.
    steps: [u64; 2],
}

impl EvenDeal {
    /// Even deals of a window of `n` cards, `n ≤ 2^30`.
    pub fn of(n: u64) -> Self {
        let least = n / 1000;
        Self {
            n,
            least,
            steps: [golden_step(least), golden_step(least + 1)],
        }
    }

    /// The card position `o` of a window is dealt, under the window's key.
    pub fn slot(&self, o: u64, key: u32) -> u64 {
        let (mut place, mut n, mut k) = (o, self.n, key);
        // The first of the cards still in question.
        let mut base = 0;
        // The circle that is turned: its size, its first card and by how much.
        let mut circle = None;
        let mut level = 0;
        while level < LEVELS && n >= 10 {
            let each = n / 10;
            let odd = n - 10 * each;
            let round = (place / 10).min(each);
            let at = place - 10 * round;
            // The tenth this place takes its card from.
            let j = if round == each {
                longer_tenth(shuffle_few(at, odd, k ^ ODD), odd)
            } else if level == 0 {
                u64::from(shuffle_ten(at as u32, window_key(k, round)))
            } else {
                u64::from(alternate(at as u32, window_key(k, round)))
            };
            if odd != 0 && circle.is_none() {
                circle = Some((n, base, u64::from(window_key(k ^ TURN, 0)) % n));
            }
            let before = j * odd / 10;
            base += j * each + before;
            place = round;
            n = each + (j + 1) * odd / 10 - before;
            k = window_key(k ^ TENTH, j);
            level += 1;
        }
        let card = base + self.walk(place, n, k);
        match circle {
            None => card,
            Some((size, start, turn)) => start + (card - start + turn) % size,
        }
    }

    /// The card place `o` takes of the last `n`: a keyed start, one step, one of two directions.
    fn walk(&self, o: u64, n: u64, key: u32) -> u64 {
        let step = if n <= 10 {
            FEW_STEPS[n as usize]
        } else {
            self.steps[usize::from(n != self.least)]
        };
        if step == 0 {
            return shuffle_few(o, n, key);
        }
        let card = (u64::from(key) % n + o * step) % n;
        if key >> 31 == 0 {
            card
        } else {
            n - 1 - card
        }
    }

    /// The card row `idx` is dealt from windows of `n` cards, each under a key of its own.
    pub fn slot_at(&self, idx: u64, key: u32) -> u64 {
        let w = idx / self.n;
        self.slot(idx - w * self.n, window_key(key, w))
    }
}

/// The first number from the golden section of `m` up that shares no divisor with `m`.
fn golden_step(m: u64) -> u64 {
    if m <= 10 {
        return 1; // FEW_STEPS has theirs
    }
    let mut step = m * 618_034 / 1_000_000;
    while gcd(m, step) != 1 {
        step += 1;
    }
    step
}

fn gcd(x: u64, y: u64) -> u64 {
    let (mut p, mut r) = (x, y);
    while r != 0 {
        (p, r) = (r, p % r);
    }
    p
}
