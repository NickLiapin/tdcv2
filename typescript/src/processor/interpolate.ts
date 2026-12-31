/**
 * Interpolation of `${{name}}` references in literal text.
 *
 * Shared by the render pipeline and the data-pack generator executor: a
 * generator's `<data>` output uses the same interpolation as a config's
 * `<data>`.
 */

import { applyFilter } from '../format/transforms.js';
import { sequenceValueAt } from '../sequence/index.js';
import type { SequenceRegistry } from '../sequence/index.js';

/**
 * Interpolate sequence references in a literal string using the `inject`
 * pattern. The pattern contains exactly one `%` marking the variable-name
 * slot, e.g. "${{%}}" means the markers are `${{` and `}}`.
 *
 * Resolution:
 *   - The name is looked up in `registry` (built-ins `_count`/etc. plus
 *     declared sequences).
 *   - A present value at `iteration` is substituted; `undefined`
 *     (parent-filtered row) becomes an empty string.
 *   - An unknown name is left as-is (helps spot typos).
 */
export function interpolate(
  text: string,
  inject: string,
  iteration: number,
  registry: SequenceRegistry,
): string {
  const segments = compileTemplate(text, inject);
  // Fast path: a template with no `${{…}}` refs is a single literal segment.
  if (segments.length === 1) {
    const only = segments[0];
    if (typeof only === 'string') return only;
  }
  let out = '';
  for (const seg of segments) {
    if (typeof seg === 'string') {
      out += seg;
      continue;
    }
    const seq = registry[seg.name];
    // Unknown name is left as-is (its original `${{…}}` marker) to help spot typos.
    if (!seq) {
      out += seg.orig;
      continue;
    }
    out += applyFilters(sequenceValueAt(seq, iteration) ?? '', seg.filters);
  }
  return out;
}

/**
 * The same interpolation, resolved by a READER rather than by a registry.
 *
 * A `<data>` inside a `<case>` has no registry of its own to look in: it is
 * built for one row at a time, and the row's other columns reach it through the
 * `valueAt` seam a nested `<switch>` already uses. Sharing the compiler and the
 * filters keeps `${{Name|upper}}` meaning one thing wherever it is written.
 *
 * `undefined` from `read` leaves the reference as it was written, which the
 * validator has already refused — the engine never invents a value for a name
 * nobody declared.
 */
export function interpolateWith(
  text: string,
  inject: string,
  read: (name: string) => string | undefined,
): string {
  const segments = compileTemplate(text, inject);
  if (segments.length === 1) {
    const only = segments[0];
    if (typeof only === 'string') return only;
  }
  let out = '';
  for (const seg of segments) {
    if (typeof seg === 'string') {
      out += seg;
      continue;
    }
    const value = read(seg.name);
    out += value === undefined ? seg.orig : applyFilters(value, seg.filters);
  }
  return out;
}

/**
 * Can the template come out with nothing in it, when `blank` says which columns can be empty?
 *
 * Any text outside a reference is there on every row. A filter may turn an empty cell into
 * something (`csv` prints its quotes, a mask its own characters) and a value into nothing: a
 * `slice` past its end, a `replace` that takes a word away.
 */
export function canPrintNothing(
  text: string,
  inject: string,
  blank: (name: string) => boolean,
): boolean {
  return compileTemplate(text, inject).every((segment) => {
    if (typeof segment === 'string') return segment === '';
    const { name, filters } = segment;
    return (
      (blank(name) && applyFilters('', filters) === '') ||
      applyFilters('x', filters) === '' ||
      filters.some((f) => f.kind === 'replace' && /,$|^[^,]*$/.test(f.arg ?? ''))
    );
  });
}

/** The marker a document uses unless `<env inject=…>` says otherwise. */
export const DEFAULT_INJECT = '${{%}}';

/**
 * A `<data>` written inside a `<case>`, as a reader of ONE row — or undefined
 * when the text holds no reference and is the literal it has always been.
 *
 * Both engines build case bodies their own way and ask for this one thing, so
 * the question "what does `${{Name}}` mean here" is answered in a single place.
 */
export function caseDataReader(
  text: string,
  inject: string | undefined,
  hasColumn: ((name: string) => boolean) | undefined,
  valueAt: ((name: string, row: number) => string | undefined) | undefined,
): ((row: number) => string) | undefined {
  const marker = inject ?? DEFAULT_INJECT;
  if (!hasInterpolation(text, marker)) return undefined;
  return (row) =>
    interpolateWith(text, marker, (name) =>
      hasColumn?.(name) === true ? (valueAt?.(name, row) ?? '') : undefined,
    );
}

/** The names a text refers to, in the order it reads, for a check that they exist. */
export function interpolatedNames(text: string, inject: string): string[] {
  return compileTemplate(text, inject).flatMap((s) => (typeof s === 'string' ? [] : [s.name]));
}

/** Whether the text holds any `${{…}}` reference at all — the cheap way out. */
export function hasInterpolation(text: string, inject: string): boolean {
  const segments = compileTemplate(text, inject);
  return segments.some((s) => typeof s !== 'string');
}

/**
 * The one column `text` prints and nothing else — `${{Name}}`, filters and all — or undefined when
 * it holds anything more.
 */
export function soleReference(text: string, inject: string): string | undefined {
  const [only, ...more] = compileTemplate(text, inject);
  return more.length === 0 && typeof only === 'object' ? only.name : undefined;
}

/** The names the text reads, in the order it writes them. */
export function interpolationNames(text: string, inject: string): string[] {
  return compileTemplate(text, inject).flatMap((s) => (typeof s === 'string' ? [] : [s.name]));
}

/** A `NAME | filter | filter…` reference inside `${{…}}`. */
interface Filter {
  readonly kind: string;
  readonly arg?: string;
}

/** A compiled template piece: a literal chunk, or a `${{ref}}` reference. */
type Segment =
  | string
  | {
      readonly name: string;
      readonly filters: readonly Filter[];
      readonly orig: string;
      /** Where the name starts in the template — an editor renames exactly that span. */
      readonly at: number;
    };

/** Every name a template reads, and where it is written. For the editor's Rename and References. */
export function referencesIn(
  text: string,
  inject: string,
): readonly { readonly name: string; readonly at: number }[] {
  return compileTemplate(text, inject).filter((s) => typeof s !== 'string');
}

/** Apply the interpolation filter chain (mask, case, slice/replace/trim/group). */
function applyFilters(value: string, filters: readonly Filter[]): string {
  let v = value;
  for (const f of filters) v = applyFilter(f.kind, f.arg, v);
  return v;
}

/**
 * The filters of a reference as they are written, each with its argument, for the renderer and
 * the validator alike.
 *
 * A space is part of an argument — `replace:_, ` puts one in — except the one that only lays the
 * reference out: one before the next `|`, and one before the closing braces when the reference
 * opens with a space too, as `${{ Name | upper }}` does.
 */
export function filterTexts(raw: string): string[] {
  const pieces = raw.split('|').slice(1);
  return pieces.map((piece, i) => {
    const spaced = i < pieces.length - 1 || raw.startsWith(' ');
    return spaced && piece.endsWith(' ') ? piece.slice(0, -1) : piece;
  });
}

/** Filters whose argument is text, where a space is a character like any other. */
const TEXT_ARGUMENT: ReadonlySet<string> = new Set(['mask', 'replace', 'group']);

/**
 * Parse the braces' content `NAME ( "|" filter )*` into a name + filter chain.
 * `filter` is `word` (no-arg transform) or `word ":" arg` (e.g. `mask:xxx-xxx`);
 * the arg runs to the next `|` (mask patterns never contain `|`).
 */
function parseRef(raw: string): { name: string; filters: Filter[] } {
  const name = (raw.split('|', 1)[0] ?? '').trim();
  const filters: Filter[] = [];
  for (const piece of filterTexts(raw)) {
    const colon = piece.indexOf(':');
    if (colon < 0) {
      const kind = piece.trim();
      if (kind) filters.push({ kind });
    } else {
      const kind = piece.slice(0, colon).trim();
      const arg = piece.slice(colon + 1);
      if (kind) filters.push({ kind, arg: TEXT_ARGUMENT.has(kind) ? arg : arg.trim() });
    }
  }
  return { name, filters };
}

/**
 * Compile a template into literal/reference segments ONCE, cached by
 * `inject`+`text`. The render loop calls `interpolate` for the same (memoized)
 * `<data>` text on every row; compiling to segments turns the per-row
 * `String.replace(regex, cb)` — a top hot spot — into a plain concat.
 */
const templateCache = new Map<string, readonly Segment[]>();

function compileTemplate(text: string, inject: string): readonly Segment[] {
  const cacheKey = `${inject}\u0000${text}`;
  const cached = templateCache.get(cacheKey);
  if (cached) return cached;

  const compiled = injectPattern(inject);
  const segments: Segment[] = [];
  if (!compiled) {
    segments.push(text);
  } else {
    const { pattern, open } = compiled;
    pattern.lastIndex = 0;
    let last = 0;
    let m: RegExpExecArray | null;
    while ((m = pattern.exec(text)) !== null) {
      if (m.index > last) segments.push(text.slice(last, m.index));
      const inside = m[1] ?? '';
      const at = m.index + open + (inside.length - inside.trimStart().length);
      segments.push({ ...parseRef(inside), orig: m[0], at });
      last = m.index + m[0].length;
      if (m[0].length === 0) pattern.lastIndex += 1; // guard against zero-width matches
    }
    if (last < text.length) segments.push(text.slice(last));
  }
  templateCache.set(cacheKey, segments);
  return segments;
}

/**
 * Compile the `inject` pattern into a reusable regex, cached by the
 * pattern string (it never changes during a render), avoiding
 * per-data-node, per-iteration regex construction on the hot path.
 *
 * Parsing matches the 2022-2024 prototype: the greedy regex `(.+)%(.+)`
 * picks the rightmost `%` that still leaves a non-empty prefix and
 * suffix (handles exotic wrappers where `%` itself appears literally,
 * e.g. inject="%{%}%").
 *
 * A cached `null` means "no `%` slot" — a no-op. The cache distinguishes
 * "absent" (`undefined`) from "known no pattern" (`null`).
 */
interface InjectPattern {
  readonly pattern: RegExp;
  /** How many characters open a reference: 3 for `${{`. */
  readonly open: number;
}

const INJECT_PATTERN_CACHE = new Map<string, InjectPattern | null>();

function injectPattern(inject: string): InjectPattern | null {
  const cached = INJECT_PATTERN_CACHE.get(inject);
  if (cached !== undefined) return cached;

  const patternMatch = /(.+)%(.+)/.exec(inject);
  let compiled: InjectPattern | null;
  if (!patternMatch) {
    compiled = null;
  } else {
    const prefix = patternMatch[1] ?? '';
    const suffix = patternMatch[2] ?? '';
    const escape = (s: string): string => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    compiled = {
      pattern: new RegExp(`${escape(prefix)}(.+?)${escape(suffix)}`, 'g'),
      open: prefix.length,
    };
  }
  INJECT_PATTERN_CACHE.set(inject, compiled);
  return compiled;
}
