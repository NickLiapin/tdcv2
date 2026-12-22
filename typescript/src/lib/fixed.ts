/**
 * `decimals=` applied: `value` rounded to `decimals` places, the way the whole engine prints it.
 *
 * `toFixed`, with one difference. JavaScript keeps the sign of a value that rounds to zero —
 * `(-0.001).toFixed(2)` is `"-0.00"` — so a column of small negative amounts printed `-0.00`,
 * a string that is not equal to `0.00`, sorts apart from it, and reads as a bug in a report.
 * Java's port printed `0.00` all along, so the five already disagreed. A value that rounds to
 * zero is printed as zero now, in all five. Found by the article agent.
 */
export function toFixedText(value: number, decimals: number): string {
  const text = value.toFixed(decimals);
  return /^-0(?:\.0+)?$/.test(text) ? text.slice(1) : text;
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
