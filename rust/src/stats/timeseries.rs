//! `<gen type="timeseries" .../>` — a value that depends on when it happened.
//!
//! The layered model every real series is built from:
//!
//! `value(i) = base + trend·i + Σ amplitude·cos(2π·(i − peak)/period) + noise·e(i)`
//!
//! A trend, one or more seasonal waves, and noise, with the row index as the
//! clock. Sales, sensor readings and traffic look like this. A uniform draw over
//! the same range does not, and anything that plots the column will show the
//! difference immediately.
//!
//! Like the counters, the value comes from the absolute row index rather than
//! from the row before it, so any row can be computed on its own.

use std::collections::BTreeMap;

use crate::engine::{invalid, EngineResult};
use crate::format::whitespace::Trimmed;
use crate::numbers;
use crate::prng::{seekable, Sfc32};

use super::correlated_noise::CorrelatedNoise;

/// One seasonal wave: how long it is, how far it swings, and where it peaks.
#[derive(Clone, Copy, Debug)]
pub struct Wave {
    pub period: f64,
    pub amplitude: f64,
    /// Which row the wave peaks on, or `None` for the classic sine.
    ///
    /// A plain `sin(2π·i/period)` crosses zero at row 0 and peaks a QUARTER
    /// PERIOD later, so a year of daily rows peaks in early April — the one
    /// season nobody means by "warmer in summer". `peak_at` names the ROW rather
    /// than a shift, because the row is what the author knows: 181 of 365 is the
    /// first of July, the first row being 0.
    pub peak_at: Option<f64>,
}

#[derive(Clone, Debug)]
pub struct Spec {
    pub base: f64,
    pub trend: f64,
    /// The seasonal waves, in the order written. Empty means no seasonality.
    ///
    /// A list rather than one wave because real series carry more than one
    /// season at a time: shop takings rise on Saturdays AND in December, and a
    /// model given only the weekly wave has nothing to find in the yearly one.
    /// The waves simply sum.
    pub waves: Vec<Wave>,
    /// Standard deviation of the noise; zero means no noise, and no draws.
    pub noise_sd: f64,
    /// How strongly one row's noise carries into the next, in (−1, 1): rows
    /// h apart correlate at ρ^h.
    ///
    /// Zero is independent (white) noise.
    /// Real measurement error is rarely independent: a sensor reading high today
    /// tends to read high tomorrow, and a model tested only against white noise
    /// has never met the case it will actually fail on.
    pub noise_correlation: f64,
    /// The noise that remembers, when `noise_correlation` asks for it.
    memory: Option<CorrelatedNoise>,
    pub decimals: usize,
}

impl Spec {
    pub fn has_noise(&self) -> bool {
        self.noise_sd != 0.0
    }

    /// The noise layer at one row: the row's own draw, or the remembering kind.
    pub fn noise(&self, row: i64, draw: impl Fn(i64) -> f64) -> f64 {
        if !self.has_noise() {
            return 0.0;
        }
        match &self.memory {
            None => draw(row),
            Some(memory) => memory.at(row, draw),
        }
    }
}

/// `count` values off `prng`, value i read at the row `row_at` names: the time axis is the
/// run's.
pub fn generate(
    attrs: &BTreeMap<String, String>,
    count: usize,
    row_at: impl Fn(usize) -> usize,
    prng: &mut Sfc32,
) -> EngineResult<Vec<String>> {
    let spec = parse(attrs)?;
    let noisy = spec.has_noise();
    let spread = ((1.0 - spec.noise_correlation) * (1.0 + spec.noise_correlation)).sqrt();
    let mut noise = 0.0;
    let mut result = Vec::with_capacity(count);
    for i in 0..count {
        // Two uniforms per row when there is noise, none at all when there is
        // not — the draw budget has to be exactly this, or a column declared
        // after this one shifts.
        if noisy {
            let own = standard_normal(
                seekable::open_unit(prng.next()),
                seekable::open_unit(prng.next()),
            );
            // A shared stream has no rows to seek to and is only ever read in
            // order, so the textbook recurrence serves: the same process
            // `CorrelatedNoise` builds where there are rows.
            noise = if i == 0 {
                own
            } else {
                spec.noise_correlation * noise + spread * own
            };
        }
        result.push(numbers::to_fixed(
            value_at(&spec, row_at(i) as i64, noise),
            spec.decimals,
        ));
    }
    Ok(result)
}

pub fn parse(attrs: &BTreeMap<String, String>) -> EngineResult<Spec> {
    let periods = number_list(attrs, "period")?;
    let amplitudes = number_list(attrs, "amplitude")?;
    let peaks = number_list(attrs, "peak_at")?;
    for period in &periods {
        if *period < 0.0 {
            return invalid("timeseries: \"period\" must be >= 0");
        }
    }
    // The three lists describe the same waves position by position, so a length
    // that disagrees is not a wave anybody can draw. The validator says this
    // first and better; this is the backstop for callers who build a gen through
    // the library without validating.
    if amplitudes.len() > 1 && amplitudes.len() != periods.len() {
        return invalid("timeseries: \"amplitude\" must have as many entries as \"period\"");
    }
    if !peaks.is_empty() && peaks.len() != periods.len() {
        return invalid("timeseries: \"peak_at\" must have as many entries as \"period\"");
    }

    let waves = periods
        .iter()
        .enumerate()
        .map(|(k, period)| Wave {
            period: *period,
            // One amplitude for many periods is the shorthand for waves of equal
            // height; the far more common case is one of each, which reads the same.
            amplitude: if amplitudes.len() == 1 {
                amplitudes[0]
            } else {
                amplitudes.get(k).copied().unwrap_or(0.0)
            },
            peak_at: peaks.get(k).copied(),
        })
        .collect();

    let noise_sd = number(attrs, "noise", 0.0)?;
    if noise_sd < 0.0 {
        return invalid("timeseries: \"noise\" must be >= 0");
    }
    let noise_correlation = number(attrs, "noise_correlation", 0.0)?;
    if !(noise_correlation.abs() < 1.0) {
        return invalid("timeseries: \"noise_correlation\" must be between -1 and 1");
    }

    let decimals = match attrs.get("decimals").map(String::as_str) {
        None => 0,
        Some(raw) if raw.trimmed().is_empty() => 0,
        Some(raw) => match raw.trimmed().parse::<i32>() {
            Ok(d) if (0..=10).contains(&d) => d as usize,
            _ => return invalid("timeseries: \"decimals\" must be a whole number from 0 to 10"),
        },
    };

    Ok(Spec {
        base: number(attrs, "base", 0.0)?,
        trend: number(attrs, "trend", 0.0)?,
        waves,
        noise_sd,
        noise_correlation,
        memory: (noise_correlation != 0.0).then(|| CorrelatedNoise::new(noise_correlation)),
        decimals,
    })
}

/// A standard normal deviate by Box–Muller, from two uniforms in (0,1).
pub fn standard_normal(u1: f64, u2: f64) -> f64 {
    (-2.0 * crate::math::log(u1)).sqrt() * crate::math::cos(2.0 * std::f64::consts::PI * u2)
}

pub fn value_at(spec: &Spec, i: i64, e: f64) -> f64 {
    let mut v = spec.base + spec.trend * i as f64;
    for wave in &spec.waves {
        if wave.period <= 0.0 || wave.amplitude == 0.0 {
            continue;
        }
        // One formula for both. `cos` peaks where its argument is zero, so the
        // wave peaks exactly on `peak`. The DEFAULT peak is a quarter period in,
        // which is where a plain `sin(2π·i/period)` already peaked — so a config
        // without `peak_at` produces the same bytes it always did, without a
        // second branch saying so.
        let peak = wave.peak_at.unwrap_or(wave.period / 4.0);
        v += wave.amplitude
            * crate::math::cos(2.0 * std::f64::consts::PI * (i as f64 - peak) / wave.period);
    }
    if spec.noise_sd != 0.0 {
        v += spec.noise_sd * e;
    }
    v
}

fn number(attrs: &BTreeMap<String, String>, key: &str, fallback: f64) -> EngineResult<f64> {
    let Some(raw) = attrs.get(key) else {
        return Ok(fallback);
    };
    if raw.trimmed().is_empty() {
        return Ok(fallback);
    }
    match raw.trimmed().parse::<f64>() {
        Ok(n) if n.is_finite() => Ok(n),
        _ => invalid(&format!(
            "timeseries: \"{key}\" must be a number (got \"{raw}\")"
        )),
    }
}

/// A comma-separated list of numbers, or an empty vector when absent or blank.
fn number_list(attrs: &BTreeMap<String, String>, key: &str) -> EngineResult<Vec<f64>> {
    let Some(raw) = attrs.get(key) else {
        return Ok(Vec::new());
    };
    if raw.trimmed().is_empty() {
        return Ok(Vec::new());
    }
    let mut out = Vec::new();
    for piece in raw.split(',') {
        match piece.trimmed().parse::<f64>() {
            Ok(n) if n.is_finite() => out.push(n),
            _ => {
                return invalid(&format!(
                    "timeseries: \"{key}\" must be a number (got \"{raw}\")"
                ))
            }
        }
    }
    Ok(out)
}
