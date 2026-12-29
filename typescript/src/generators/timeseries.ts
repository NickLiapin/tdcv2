/**
 * Time-series generator — `<gen type="timeseries" ...>`.
 *
 * A row's value is the classic layered model:
 *
 *     value(i) = base + trend·i + Σ amplitude·cos(2π·(i − peak)/period) + noise·e(i)
 *
 * — a linear trend, one or more sinusoidal seasonal waves, and noise, over the
 * row index as the time axis. Like counters it depends on the ABSOLUTE row
 * index, so it is special-cased in both engines with the real index; the noise
 * is built from per-row standard-normal draws, so the series stays deterministic
 * and seekable. Real time series (sales, sensors, traffic) look like this, not
 * like flat uniform noise.
 */

import { toFixedText } from '../lib/fixed.js';
import { correlatedNoise, correlatedWalk } from './correlated-noise.js';
import * as TdcMath from '../math/tdc-math.js';
import { plainNumber, plainWhole } from '../lib/plain-number.js';

/** One seasonal wave: how long it is, how far it swings, and where it peaks. */
export interface Wave {
  readonly period: number;
  readonly amplitude: number;
  /**
   * Which row the wave peaks on, or undefined for the classic sine.
   *
   * A plain `sin(2π·i/period)` crosses zero at row 0 and peaks a QUARTER PERIOD
   * later, so a year of daily rows peaks in early April — the one season nobody
   * means by "warmer in summer". `peak_at` names the row instead of a shift,
   * because the row is what the author knows: 181 of 365 is the first of July,
   * rows being counted from zero.
   */
  readonly peakAt: number | undefined;
}

export interface TimeseriesSpec {
  readonly base: number;
  readonly trend: number;
  /**
   * The seasonal waves, in the order written. Empty means no seasonality.
   *
   * A list rather than one wave because real series carry more than one season
   * at a time: shop takings rise on Saturdays AND in December, and a model given
   * only the weekly wave has nothing to find in the yearly one. The waves simply
   * sum, which is what "several seasonalities at once" means.
   */
  readonly waves: readonly Wave[];
  /** Standard deviation of the noise; 0 disables noise. */
  readonly noiseSd: number;
  /**
   * How strongly one row's noise carries into the next, in (−1, 1): rows h apart
   * correlate at ρ^h. 0 is independent (white) noise. See `correlated-noise.ts`.
   *
   * Real measurement error is rarely independent: a sensor reading high today
   * tends to read high tomorrow, and a model tested only against white noise has
   * never met the case it will actually fail on.
   */
  readonly noiseCorrelation: number;
  readonly decimals: number;
}

export function parseTimeseries(attrs: Record<string, string | undefined>): TimeseriesSpec {
  const num = (key: string, def: number): number => {
    const raw = attrs[key];
    if (raw === undefined || raw.trim() === '') return def;
    const n = plainNumber(raw);
    if (!Number.isFinite(n))
      throw new Error(`timeseries: "${key}" must be a number (got "${raw}")`);
    return n;
  };
  /** A comma-separated list of numbers, or [] when the attribute is absent. */
  const list = (key: string): number[] => {
    const raw = attrs[key];
    if (raw === undefined || raw.trim() === '') return [];
    return raw.split(',').map((piece) => {
      const n = plainNumber(piece);
      if (piece.trim() === '' || !Number.isFinite(n))
        throw new Error(`timeseries: "${key}" must be a number (got "${raw}")`);
      return n;
    });
  };

  const periods = list('period');
  const amplitudes = list('amplitude');
  const peaks = list('peak_at');
  for (const period of periods) {
    if (period < 0) throw new Error('timeseries: "period" must be ≥ 0');
  }
  // The three lists describe the same waves position by position, so a length
  // that disagrees is not a wave anybody can draw. The validator says this first
  // and better; the generator keeps its own copy for callers who build a gen
  // through the library without validating.
  if (amplitudes.length > 1 && amplitudes.length !== periods.length) {
    throw new Error('timeseries: "amplitude" must have as many entries as "period"');
  }
  if (peaks.length > 0 && peaks.length !== periods.length) {
    throw new Error('timeseries: "peak_at" must have as many entries as "period"');
  }

  const waves: Wave[] = [];
  for (let k = 0; k < periods.length; k++) {
    waves.push({
      period: periods[k] ?? 0,
      // One amplitude for many periods is the shorthand for waves of equal
      // height; the far more common case is one of each, which reads the same.
      amplitude: (amplitudes.length === 1 ? amplitudes[0] : amplitudes[k]) ?? 0,
      peakAt: peaks[k],
    });
  }

  const noiseSd = num('noise', 0);
  if (noiseSd < 0) throw new Error('timeseries: "noise" must be ≥ 0');
  const noiseCorrelation = num('noise_correlation', 0);
  if (!(Math.abs(noiseCorrelation) < 1)) {
    throw new Error('timeseries: "noise_correlation" must be between -1 and 1');
  }

  const decimalsRaw = attrs['decimals'];
  const decimals =
    decimalsRaw === undefined || decimalsRaw.trim() === '' ? 0 : plainWhole(decimalsRaw);
  if (!Number.isInteger(decimals) || decimals < 0 || decimals > 10) {
    throw new Error('timeseries: "decimals" must be a whole number from 0 to 10');
  }

  return {
    base: num('base', 0),
    trend: num('trend', 0),
    waves,
    noiseSd,
    noiseCorrelation,
    decimals,
  };
}

/** Standard normal deviate via Box–Muller from two uniforms in (0,1). */
export function standardNormal(u1: number, u2: number): number {
  return Math.sqrt(-2 * TdcMath.log(u1)) * TdcMath.cos(2 * Math.PI * u2);
}

/**
 * The noise layer of one column, `row → e(row)`: the row's own draw, or the
 * remembering kind when `noise_correlation` asks for it.
 */
export function noiseAt(
  spec: TimeseriesSpec,
  draw: (row: number) => number,
): (row: number) => number {
  if (spec.noiseSd === 0) return () => 0;
  return spec.noiseCorrelation === 0 ? draw : correlatedNoise(spec.noiseCorrelation, draw);
}

/** The same for a build that has no rows to key by, asked in order. */
export function noiseWalk(spec: TimeseriesSpec, draw: () => number): () => number {
  return spec.noiseSd === 0 ? () => 0 : correlatedWalk(spec.noiseCorrelation, draw);
}

/** The layered value at row `i` with noise sample `e` (already correlated). */
export function timeseriesValueAt(spec: TimeseriesSpec, i: number, e: number): number {
  let v = spec.base + spec.trend * i;
  for (const wave of spec.waves) {
    if (wave.period <= 0 || wave.amplitude === 0) continue;
    // One formula for both. `cos` peaks where its argument is zero, so the wave
    // peaks exactly on `peak`. The DEFAULT peak is a quarter period in, which is
    // where a plain `sin(2π·i/period)` already peaked — so a config without
    // `peak_at` produces the same bytes it always did, without a second branch
    // saying so.
    const peak = wave.peakAt ?? wave.period / 4;
    v += wave.amplitude * TdcMath.cos((2 * Math.PI * (i - peak)) / wave.period);
  }
  if (spec.noiseSd !== 0) v += spec.noiseSd * e;
  return v;
}

export function formatTimeseries(v: number, decimals: number): string {
  return toFixedText(v, decimals);
}
