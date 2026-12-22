"""``<gen type="timeseries">`` — a column that moves the way measured things move.

    value(i) = base + trend·i + Σ amplitude·cos(2π·(i − peak)/period) + noise·e(i)

A drift, one or more seasonal waves, and noise over the row index as the time axis. Sales,
sensors, traffic and queue depths all look like this; none of them look like flat uniform noise,
and a dashboard tested against flat noise has never had its trend line or its seasonality checked.

Like a counter it depends on the ABSOLUTE row index, so both engines hand it the real index rather
than a position within a chunk. The noise is built from per-row standard-normal draws, which keeps
the series seekable: row nine million is computable without the rows before it.
"""

from __future__ import annotations

import math
from collections.abc import Callable
from dataclasses import dataclass

from ..lib import numbers
from ..math import tdc_math
from .correlated_noise import correlated_noise, correlated_walk


@dataclass(frozen=True, slots=True)
class Wave:
    """One seasonal wave: how long it is, how far it swings, and where it peaks."""

    period: float
    amplitude: float
    peak_at: float | None = None
    """Which row the wave peaks on, or None for the classic sine.

    A plain ``sin(2π·i/period)`` crosses zero at row 0 and peaks a QUARTER PERIOD later, so a
    year of daily rows peaks in early April — the one season nobody means by "warmer in
    summer". ``peak_at`` names the ROW instead of a shift, because the row is what the author
    knows: 181 of 365 is the first of July, the first row being 0.
    """


@dataclass(frozen=True, slots=True)
class Spec:
    base: float
    trend: float

    waves: tuple[Wave, ...]
    """The seasonal waves, in the order written. Empty means no seasonality.

    A list rather than one wave because real series carry more than one season at a time: shop
    takings rise on Saturdays AND in December, and a model given only the weekly wave has
    nothing to find in the yearly one. The waves simply sum.
    """

    noise_sd: float
    """The standard deviation of the noise; zero switches it off."""

    noise_correlation: float
    """How strongly one row's noise carries into the next, in (−1, 1): rows h apart
    correlate at ρ^h.

    Zero is independent (white) noise. See ``correlated_noise``. Real measurement
    error is rarely independent: a sensor reading high today tends to read high tomorrow, and a
    model tested only against white noise has never met the case it will actually fail on.
    """

    decimals: int

    def has_noise(self) -> bool:
        """Whether this spec draws at all — which decides if it consumes uniforms."""
        return self.noise_sd != 0


def parse(attrs: dict[str, str]) -> Spec:
    def num(key: str, fallback: float) -> float:
        raw = attrs.get(key)
        if raw is None or not raw.strip():
            return fallback
        n = numbers.parse(raw)
        if n != n or n in (float("inf"), float("-inf")):
            raise ValueError(f'timeseries: "{key}" must be a number (got "{raw}")')
        return n

    def num_list(key: str) -> list[float]:
        """A comma-separated list of numbers, or [] when the attribute is absent."""
        raw = attrs.get(key)
        if raw is None or not raw.strip():
            return []
        out = []
        for piece in raw.split(","):
            text = piece.strip()
            n = numbers.parse(text) if text else float("nan")
            if not text or n != n or n in (float("inf"), float("-inf")):
                raise ValueError(f'timeseries: "{key}" must be a number (got "{raw}")')
            out.append(n)
        return out

    periods = num_list("period")
    amplitudes = num_list("amplitude")
    peaks = num_list("peak_at")
    for period in periods:
        if period < 0:
            raise ValueError('timeseries: "period" must be ≥ 0')
    # The three lists describe the same waves position by position, so a length that disagrees is
    # not a wave anybody can draw. The validator says this first and better; the generator keeps
    # its own copy for callers who build a gen through the library without validating.
    if len(amplitudes) > 1 and len(amplitudes) != len(periods):
        raise ValueError('timeseries: "amplitude" must have as many entries as "period"')
    if peaks and len(peaks) != len(periods):
        raise ValueError('timeseries: "peak_at" must have as many entries as "period"')

    waves = tuple(
        Wave(
            period=periods[k],
            # One amplitude for many periods is the shorthand for waves of equal height; the far
            # more common case is one of each, which reads the same.
            amplitude=(amplitudes[0] if len(amplitudes) == 1 else amplitudes[k])
            if amplitudes
            else 0.0,
            peak_at=peaks[k] if peaks else None,
        )
        for k in range(len(periods))
    )

    noise_sd = num("noise", 0)
    if noise_sd < 0:
        raise ValueError('timeseries: "noise" must be ≥ 0')
    noise_correlation = num("noise_correlation", 0)
    if not abs(noise_correlation) < 1:
        raise ValueError('timeseries: "noise_correlation" must be between -1 and 1')

    raw_decimals = attrs.get("decimals")
    blank = raw_decimals is None or not raw_decimals.strip()
    decimals = 0.0 if blank else numbers.parse(raw_decimals)
    if decimals != decimals or decimals != int(decimals) or decimals < 0 or decimals > 10:
        raise ValueError('timeseries: "decimals" must be a whole number from 0 to 10')

    return Spec(
        base=num("base", 0),
        trend=num("trend", 0),
        waves=waves,
        noise_sd=noise_sd,
        noise_correlation=noise_correlation,
        decimals=int(decimals),
    )


def standard_normal(u1: float, u2: float) -> float:
    """A standard normal deviate from two uniforms in (0,1), by Box–Muller."""
    return math.sqrt(-2 * tdc_math.log(u1)) * tdc_math.cos(2 * math.pi * u2)


def noise_at(spec: Spec, draw: Callable[[int], float]) -> Callable[[int], float]:
    """The noise layer of one column, ``row → e(row)``: the row's own draw, or the remembering kind
    when ``noise_correlation`` asks for it."""
    if not spec.has_noise():
        return lambda _row: 0.0
    return draw if spec.noise_correlation == 0 else correlated_noise(spec.noise_correlation, draw)


def noise_walk(spec: Spec, draw: Callable[[], float]) -> Callable[[], float]:
    """The same layer where there are no rows to key by, only a stream read in order."""
    if not spec.has_noise():
        return lambda: 0.0
    return draw if spec.noise_correlation == 0 else correlated_walk(spec.noise_correlation, draw)


def value_at(spec: Spec, i: int, e: float) -> float:
    """The layered value at row ``i``, with ``e`` as its (already correlated) noise sample."""
    v = spec.base + spec.trend * i
    for wave in spec.waves:
        if wave.period <= 0 or wave.amplitude == 0:
            continue
        # One formula for both. ``cos`` peaks where its argument is zero, so the wave peaks
        # exactly on ``peak``. The DEFAULT peak is a quarter period in, which is where a plain
        # ``sin(2π·i/period)`` already peaked — so a config without ``peak_at`` produces the
        # same bytes it always did, without a second branch saying so.
        peak = wave.period / 4 if wave.peak_at is None else wave.peak_at
        v += wave.amplitude * tdc_math.cos(2 * math.pi * (i - peak) / wave.period)
    if spec.noise_sd != 0:
        v += spec.noise_sd * e
    return v


def format_value(value: float, decimals: int) -> str:
    return numbers.to_fixed(value, decimals)
