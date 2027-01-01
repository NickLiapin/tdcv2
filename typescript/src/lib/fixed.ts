import { decimalOf, ten, type Decimal } from './decimal.js';

/**
 * `decimals=` applied: `value` rounded to `decimals` places, a half away from zero.
 *
 * What is rounded is the number the value is printed as. `toFixed` rounds the double behind it, and
 * 56.025 is held as a little less than that: a tax printed in full as 56.025 became 56.02. A number
 * of more than fifteen digits has no such shorter writing, and there `toFixed` is right.
 *
 * A value that rounds to zero is printed as zero, without the minus JavaScript leaves on it.
 */
export function toFixedText(value: number, decimals: number): string {
  const written = decimalOf(value);
  const text = written ? rounded(written, decimals) : value.toFixed(decimals);
  return /^-0(?:\.0+)?$/.test(text) ? text.slice(1) : text;
}

function rounded({ units, scale }: Decimal, decimals: number): string {
  if (scale <= decimals) {
    return withPoint(units === 0 ? '0' : String(units) + '0'.repeat(decimals - scale), decimals);
  }
  const unit = ten(scale - decimals);
  const size = Math.abs(units);
  const dropped = size % unit;
  const kept = (size - dropped) / unit + (dropped * 2 >= unit ? 1 : 0);
  return withPoint((units < 0 ? '-' : '') + String(kept), decimals);
}

/**
 * A whole number of units of the last decimal place, with the point put back: `149` at two
 * decimals is `1.49`. Exact, where `149 / 100` printed is only as good as the division.
 */
export function withPoint(units: string, decimals: number): string {
  if (decimals === 0) return units;
  const negative = units.startsWith('-');
  const digits = (negative ? units.slice(1) : units).padStart(decimals + 1, '0');
  const point = digits.length - decimals;
  return `${negative ? '-' : ''}${digits.slice(0, point)}.${digits.slice(point)}`;
}
