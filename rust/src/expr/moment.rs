//! The date a text names, when it is written year first — what `<`, `>`, `<=` and `>=` compare two
//! dates by.
//!
//! `2024-02-27`, `2024/02/27` and `2024.02.27`, alone or followed by a time: `2024-02-27 10:30`,
//! `2024-02-27T10:30:15.250Z`, `2024-02-27T10:30+02:00`. No other spelling is read. `03/04/2024` is
//! the third of April in one country and the fourth of March in another, and a guess would put rows
//! in the wrong order without a word.

use crate::date::{days_in_month, to_epoch_millis, PlainDateTime};
use crate::format::whitespace;

/// Whole seconds since 1970 in UTC, and the nanoseconds after them.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub struct Moment {
    pub seconds: i64,
    pub nanos: u32,
}

/// The moment `text` names, or `None` when it is no date written year first.
pub fn moment_of(text: &str) -> Option<Moment> {
    let mut rest = Rest(whitespace::trim(text).as_bytes());
    let year = rest.digits(4)?;
    let separator = rest.one_of(b"./-")?;
    let month = rest.digits(2)?;
    rest.one_of(&[separator])?;
    let day = rest.digits(2)?;
    let (mut hour, mut minute, mut second, mut nanos, mut ahead) = (0, 0, 0, 0, 0);
    if rest.one_of(b"T ").is_some() {
        hour = rest.digits(2)?;
        rest.one_of(b":")?;
        minute = rest.digits(2)?;
        if rest.one_of(b":").is_some() {
            second = rest.digits(2)?;
            if rest.one_of(b".").is_some() {
                nanos = rest.fraction()?;
            }
        }
        ahead = rest.zone()?;
    }
    if !rest.0.is_empty() || year < 1 || !(1..=12).contains(&month) {
        return None;
    }
    if !(1..=days_in_month(year, month)).contains(&day) || hour > 23 || minute > 59 || second > 59 {
        return None;
    }
    let local = PlainDateTime {
        hour,
        minute,
        second,
        ..PlainDateTime::date(year, month, day)
    };
    Some(Moment {
        seconds: to_epoch_millis(local) / 1000 - i64::from(ahead),
        nanos,
    })
}

/// What is left to read.
struct Rest<'a>(&'a [u8]);

impl Rest<'_> {
    fn one_of(&mut self, allowed: &[u8]) -> Option<u8> {
        let (first, tail) = self.0.split_first()?;
        allowed.contains(first).then(|| {
            self.0 = tail;
            *first
        })
    }

    fn digits(&mut self, count: usize) -> Option<i32> {
        let mut value = 0;
        for _ in 0..count {
            value = value * 10 + i32::from(self.one_of(b"0123456789")? - b'0');
        }
        Some(value)
    }

    /// One digit to nine after the point, as nanoseconds.
    fn fraction(&mut self) -> Option<u32> {
        let mut value = u32::try_from(self.digits(1)?).ok()?;
        for _ in 1..9 {
            let digit = self.digits(1).and_then(|d| u32::try_from(d).ok());
            value = value * 10 + digit.unwrap_or(0);
        }
        Some(value)
    }

    /// How far ahead of UTC `+02:00` is, in seconds. A time without a zone is in UTC.
    fn zone(&mut self) -> Option<i32> {
        if self.0.is_empty() {
            return Some(0);
        }
        self.one_of(b" ");
        let sign = match self.one_of(b"Z+-")? {
            b'Z' => return Some(0),
            b'-' => -1,
            _ => 1,
        };
        let hours = self.digits(2)?;
        self.one_of(b":");
        let minutes = self.digits(2)?;
        (hours <= 23 && minutes <= 59).then_some(sign * (hours * 3600 + minutes * 60))
    }
}
