/**
 * The machinery under the quick API: turn one generator into an endless
 * stream of values.
 *
 * A quick call has to look like `faker.person.firstName()` and cost about what
 * that costs. Two measured facts shape everything here.
 *
 * FIRST, values depend on the row count, not only on the seed. The same
 * config run with `count="3"` yields `John | Robert | James`, and run three
 * times with `count="1"` yields `James | James | James`. So a call cannot mean
 * "render one row" — it has to mean "take the next value from a stream", or a
 * loop of calls returns the same value forever.
 *
 * SECOND, `toIterator()` is lazy: the first three values of a config declaring
 * a million rows arrive in 0 ms. So a stream is cheap to open and cheap to
 * abandon.
 *
 * A stream is therefore a run of `BATCH_ROWS` rows; when it is exhausted the
 * next run starts under a seed derived from the batch number, so the sequence
 * continues without bound and stays reproducible from the same starting seed.
 *
 * A WALK is the exception: a counter, a time series and `order="sequential"` read
 * the row's number, and a new run would count from its first row again. Its next
 * run is the same one with twice the rows, from the row the last one stopped at.
 */

import { loadConfig } from '../config/config.js';
import { localeSteps, packNamed, scanPacks, bundledPacksDir } from '../data-pack/index.js';
import { TDC, type TdcObjectRow } from '../lib/index.js';

/**
 * Rows per underlying run. Small enough that opening a stream is free, large
 * enough that a test drawing a few hundred values never reopens one.
 *
 * This number is part of the contract: change it and every seeded value
 * changes, because the draw depends on the declared count.
 */
export const BATCH_ROWS = 512;

/** One `<gen>`: its type and the attributes written on it. */
export interface QuickGenSpec {
  readonly type: string;
  readonly attrs: Readonly<Record<string, string>>;
}

/** Raised for anything the quick API can explain better than the engine can. */
export class TdcQuickError extends Error {
  public constructor(message: string) {
    super(message);
    this.name = 'TdcQuickError';
  }
}

interface Cursor {
  batch: number;
  /** How many rows the open run has. */
  size: number;
  rows: Iterator<TdcObjectRow>;
}

const WALKING_TYPES: ReadonlySet<string> = new Set(['increment', 'decrement', 'timeseries']);

/** Does a value of this generator follow from the number of its row? */
const isWalk = (spec: QuickGenSpec): boolean =>
  WALKING_TYPES.has(spec.type) || spec.attrs['order'] === 'sequential';

function escapeAttribute(value: string): string {
  if (value.includes('"')) {
    throw new TdcQuickError(`a double quote is not allowed in a generator value: ${value}`);
  }
  return value;
}

function configFor(
  spec: QuickGenSpec,
  locale: string | undefined,
  seed: string,
  count: number,
): string {
  const attrs = Object.entries(spec.attrs)
    .map(([name, value]) => ` ${name}="${escapeAttribute(value)}"`)
    .join('');
  const local = locale === undefined ? '' : ` local="${escapeAttribute(locale)}"`;
  return (
    `<tdc><env count="${String(count)}" seed="${escapeAttribute(seed)}"${local}>` +
    `<sequence name="V"><gen type="${spec.type}"${attrs}/></sequence></env>` +
    '<block><line><data>${{V}}</data></line></block></tdc>'
  );
}

const keyOf = (spec: QuickGenSpec): string =>
  `${spec.type}|${Object.entries(spec.attrs)
    .sort(([a], [b]) => (a < b ? -1 : 1))
    .map(([k, v]) => `${k}=${v}`)
    .join('&')}`;

/** Edit distance, capped: only used to say "did you mean". */
function distance(a: string, b: string): number {
  const prev = Array.from({ length: b.length + 1 }, (_, i) => i);
  for (let i = 1; i <= a.length; i++) {
    let carry = prev[0] ?? 0;
    prev[0] = i;
    for (let j = 1; j <= b.length; j++) {
      const keep = prev[j] ?? 0;
      prev[j] = Math.min(
        (prev[j] ?? 0) + 1,
        (prev[j - 1] ?? 0) + 1,
        carry + (a[i - 1] === b[j - 1] ? 0 : 1),
      );
      carry = keep;
    }
  }
  return prev[b.length] ?? 0;
}

/** What the quick API can reach right now, and the language it speaks when nobody names one. */
interface Reach {
  readonly known: readonly string[];
  readonly locale: string;
}

/**
 * Every address reachable right now — the bundled packs plus whatever the
 * project's `tdcv2.config.json` registered — and that project's own locale.
 *
 * ONE list, because both halves of the message read it. Scanning bundled packs
 * for "did you mean" and bundled-plus-project for "that pack is not installed"
 * let a single sentence contradict itself: the half that proposes a near miss
 * cannot see the pack the other half has just confirmed is there.
 *
 * A config this cannot read leaves the list empty rather than throwing. This
 * runs while a diagnostic is being formatted, and a second failure raised from
 * inside the handler for the first one loses the message the caller needed.
 */
function reach(): Reach {
  try {
    const config = loadConfig({ cwd: process.cwd() });
    const roots = [bundledPacksDir(), ...config.dataPaths].filter(
      (p): p is string => p !== undefined,
    );
    return { known: [...scanPacks(roots).registry.keys()].sort(), locale: config.locale ?? 'en' };
  } catch {
    return { known: [], locale: 'en' };
  }
}

/**
 * The nearest reachable address to what was typed.
 *
 * Compared against the address as written AND against its locale-qualified
 * form, because `person.firstNam` and `en.person.firstNam` are the same typo
 * seen from two sides.
 */
export function nearestAddress(
  typed: string,
  locale: string,
  known: readonly string[],
): string | undefined {
  const qualified = `${locale.toLowerCase()}.${typed}`;
  let best: string | undefined;
  let bestScore = Number.POSITIVE_INFINITY;
  for (const address of known) {
    const score = Math.min(distance(typed, address), distance(qualified, address));
    if (score < bestScore) {
      bestScore = score;
      best = address;
    }
  }
  // Three edits away is a different address, not a typo.
  return bestScore <= 3 ? best : undefined;
}

/** Does the run find this address: as written, under the locale, or under its base language? */
function resolves(address: string, locale: string, known: readonly string[]): boolean {
  return (
    known.includes(address) ||
    localeSteps(locale).some((step) => known.includes(`${step}.${address}`))
  );
}

/**
 * The pack an address needs, when that pack is not on this machine.
 *
 * npm carries a starter set — `common`, `en`, `usa` — and the registry carries
 * the other hundred-odd. So `tdc.lang.ru.person.lastName()` on a fresh install
 * fails not because `ru` is a typo but because `ru` has not been downloaded
 * yet, and answering it with "did you mean en.person.lastName?" answers a
 * question the caller did not ask: they wanted Russian. `.locale("ru")` and a
 * bare `person.lastName` ask for the very same pack, by the locale.
 *
 * The test is STRUCTURAL rather than a table of locale and country codes, so it
 * holds for packs that do not exist yet: some installed pack answers the path
 * WITHOUT its own first segment, and the segment it was asked under has nothing
 * at all. The path has to be the whole of what follows a pack's name.
 * `person.lastName` is; the `lastName` of `persn.lastName` is not, and matching
 * it as any address's ending told a caller with a typo to install a pack called
 * `persn`.
 */
export function uninstalledPack(
  address: string,
  locale: string,
  known: readonly string[],
): string | undefined {
  const heads = new Set(known.map((a) => a.slice(0, a.indexOf('.'))));
  const shapes = new Set(known.map((a) => a.slice(a.indexOf('.') + 1)));
  const shipped = (path: string): boolean => shapes.has(path);
  if (shipped(address)) {
    return localeSteps(locale).some((step) => heads.has(step)) ? undefined : packNamed(locale);
  }
  const dot = address.indexOf('.');
  const head = address.slice(0, dot);
  return dot > 0 && !heads.has(head) && shipped(address.slice(dot + 1))
    ? packNamed(head)
    : undefined;
}

/**
 * Streams held open per generator, for one seed and one locale.
 *
 * Keyed by the generator and its attributes: two different addresses draw
 * independently, and the same address asked twice continues where it left off.
 */
export class QuickDraw {
  private readonly cursors = new Map<string, Cursor>();

  public constructor(
    private readonly seed: string,
    private readonly locale: string | undefined,
  ) {}

  public draw(spec: QuickGenSpec, count: number): string[] {
    if (!Number.isInteger(count) || count < 1) {
      throw new TdcQuickError(`count must be a positive whole number, got ${String(count)}`);
    }
    const key = keyOf(spec);
    let cursor = this.cursors.get(key);
    if (!cursor) {
      cursor = { batch: 0, size: BATCH_ROWS, rows: this.open(spec, this.seed, BATCH_ROWS) };
      this.cursors.set(key, cursor);
    }
    const out: string[] = [];
    while (out.length < count) {
      const step = cursor.rows.next();
      if (step.done === true) {
        this.goOn(spec, cursor);
        continue;
      }
      // One sequence, one column: the row is `{ V: <the value> }`, and the
      // value of a scalar sequence is a string. A compound row cannot appear
      // here — this layer never builds one.
      const value = step.value['V'];
      out.push(typeof value === 'string' ? value : '');
    }
    return out;
  }

  /** The run after the one that has been read to its end. */
  private goOn(spec: QuickGenSpec, cursor: Cursor): void {
    if (!isWalk(spec)) {
      cursor.batch += 1;
      cursor.rows = this.open(spec, `${this.seed}#${String(cursor.batch)}`, BATCH_ROWS);
      return;
    }
    const rows = this.open(spec, this.seed, 2 * cursor.size);
    for (let row = 0; row < cursor.size; row++) rows.next();
    cursor.size *= 2;
    cursor.rows = rows;
  }

  private open(spec: QuickGenSpec, seed: string, count: number): Iterator<TdcObjectRow> {
    let tdc: TDC;
    try {
      tdc = new TDC({ configString: configFor(spec, this.locale, seed, count) });
    } catch (error) {
      throw this.explain(spec, error);
    }
    return tdc.iterate();
  }

  /**
   * Turn an engine diagnostic about a config the caller never wrote into a
   * sentence about the call they did write — but ONLY when the address really
   * is what went wrong.
   *
   * Rewriting every failure hides the one line that says what is actually
   * wrong: an attribute the validator refused came back as `unknown address
   * "common.internet.email". Did you mean "common.internet.email"?`, which is
   * nonsense. An address the packs do resolve cannot be the explanation, so
   * whatever the engine said is raised as it came.
   */
  private explain(spec: QuickGenSpec, error: unknown): Error {
    const raised = error instanceof Error ? error : new Error(String(error));
    if (spec.type !== 'template') return raised;
    const address = spec.attrs['value'] ?? '';
    const { known, locale: usual } = reach();
    const locale = this.locale ?? usual;
    if (resolves(address, locale, known)) return raised;
    const missing = uninstalledPack(address, locale, known);
    if (missing !== undefined) {
      return new TdcQuickError(
        `the "${missing}" pack is not installed, so "${address}" cannot be drawn. ` +
          `Install it with \`tdcv2 pack add ${missing}\` ` +
          '(run `tdcv2 init` once first, to say where packs go).',
      );
    }
    const near = nearestAddress(address, locale, known);
    return new TdcQuickError(
      `unknown address "${address}" (locale "${locale}")` +
        (near === undefined ? '' : `. Did you mean "${near}"?`),
    );
  }
}
