/**
 * The quick API: one value, one line, no config file.
 *
 *     import { tdc } from 'tdcv2';
 *
 *     tdc.person.male.firstName();          // John
 *     tdc.country.usa.docs.ssn();           // 690070001, check digits and all
 *     tdc.lang.ru.person.lastName();        // Иванов
 *     tdc.person.lastName.many(10);         // ten of them
 *     tdc.seed('demo').locale('ru').person.lastName();
 *     tdc.gen.number('20..30');             // "23"
 *
 * ONE RULE: a dot in the code is a dot in the address. `person.male.firstName`
 * here is `person.male.firstName` in a config and in the reference. Any
 * shorthand would be a second vocabulary to learn, keep in step with the docs,
 * and carry into four other languages.
 *
 * A leading segment may be left out, exactly as in a config: then the address
 * is read against the active locale. `tdc.person.lastName()` gives Williams in
 * `en` and Иванов in `ru`.
 *
 * To name a pack outright, say what kind it is: `tdc.lang.ru.…` for a language
 * and `tdc.country.usa.…` for a country. Those two words carry no meaning in an
 * address — they are there so the completion list at `tdc.` stays a list of
 * CATEGORIES. Putting 122 locale and country codes in with them turned it into
 * a wall of names nobody could read.
 *
 * WHAT THIS IS NOT. Every call is independent. Nothing here ties one value to
 * another — no `<switch>` on a drawn column, no `parent=`, no `uniq`, no
 * `<compute>`. A coherent record is a config; this is the drawer of loose
 * values that Faker occupies, answered with the same data packs.
 *
 * Values are always strings, including numbers and dates: the engine's world is
 * text, and a result type that changed with the address would break both
 * autocomplete and the ports.
 */

import { randomBytes } from 'node:crypto';

import type { QuickAddressTree } from './addresses.js';
import { type QuickGenSpec, QuickDraw, TdcQuickError } from './draw.js';
import type { QuickAddress, QuickGen, QuickGenCall, QuickParams, QuickValue } from './types.js';

export { TdcQuickError, BATCH_ROWS } from './draw.js';
export type { QuickAddress, QuickGen, QuickGenCall, QuickParams, QuickValue } from './types.js';
export type { QuickAddressTree } from './addresses.js';

/**
 * What `tdc` is: three named things, and every bundled address by name.
 *
 * `seed` and `locale` return a NEW object rather than changing this one, so
 * two tests can hold different seeds at the same time.
 */
export type QuickTdc = QuickAddressTree & {
  readonly seed: (value: QuickValue) => QuickTdc;
  readonly locale: (value: string) => QuickTdc;
  readonly gen: QuickGen;
};

/**
 * Words the API answers to at the ROOT, so no data CATEGORY may be called one
 * of them. `location.country` is fine — `country` there is a leaf, and only the
 * first name after `tdc.` is intercepted.
 */
export const RESERVED_ROOT_NAMES: ReadonlySet<string> = new Set([
  'gen',
  'seed',
  'locale',
  'lang',
  'country',
]);

/**
 * Words the API answers to at EVERY level of an address, so no segment
 * anywhere may be called one of them. There is exactly one, and a test holds
 * the bundled packs to it.
 */
export const RESERVED_PATH_NAMES: ReadonlySet<string> = new Set(['many']);

/**
 * Property names a proxy must not answer to, because the language and the
 * runtime ask for them behind the reader's back. `then` is the dangerous one:
 * answering it makes every value look like a promise to `await`.
 */
const NOT_A_SEGMENT: ReadonlySet<string> = new Set([
  'then',
  'catch',
  'finally',
  'constructor',
  'prototype',
  'toJSON',
  'toString',
  'valueOf',
  'inspect',
  'nodeType',
  '$$typeof',
]);

const isRecord = (given: unknown): given is Readonly<Record<string, unknown>> =>
  typeof given === 'object' && given !== null && !Array.isArray(given);

/**
 * The text a value has in a config: `true` is `true` and 5 is `5`.
 *
 * The types say what may be written, and plain JavaScript does not read them. A list became the
 * text of its members, and a number given for the seed failed on a method a number does not have.
 */
function written(name: string, value: unknown): string {
  if (typeof value === 'string') return value;
  if (typeof value === 'boolean' || typeof value === 'bigint' || Number.isFinite(value)) {
    return String(value);
  }
  throw new TdcQuickError(`${name} takes text, a number, true or false, not ${kindOf(value)}`);
}

function kindOf(value: unknown): string {
  if (Array.isArray(value)) return 'a list';
  return typeof value === 'number' ? String(value) : `a value of type ${typeof value}`;
}

/** The parameters as attributes. One that is `undefined` was not given. */
const asAttributes = (params: Readonly<Record<string, unknown>>): Record<string, string> =>
  Object.fromEntries(
    Object.entries(params)
      .filter(([, value]) => value !== undefined && value !== null)
      .map(([name, value]) => [name, written(name, value)]),
  );

function addressProxy(draw: QuickDraw, segments: readonly string[]): QuickAddress {
  const spec = (params: unknown): QuickGenSpec => {
    if (params !== undefined && !isRecord(params)) {
      throw new TdcQuickError(
        `an address takes its parameters by name, as in { name: value }, not ${kindOf(params)}`,
      );
    }
    return {
      type: 'template',
      attrs: { value: segments.join('.'), ...asAttributes(params ?? {}) },
    };
  };
  const target = (): void => undefined;
  return new Proxy(target as unknown as QuickAddress, {
    get(_target, property): unknown {
      if (typeof property !== 'string' || NOT_A_SEGMENT.has(property)) return undefined;
      if (property === 'many') {
        return (count: number, params?: QuickParams): string[] => draw.draw(spec(params), count);
      }
      return addressProxy(draw, [...segments, property]);
    },
    apply(_target, _thisArg, args: unknown[]): string {
      return draw.draw(spec(args[0]), 1)[0] ?? '';
    },
  });
}

/**
 * `tdc.gen.<type>(…)` — the engine's own generators, which have attributes
 * rather than addresses. They live under one name because pack categories are
 * already called `date`, `text` and `word`, so the top level is not free.
 *
 * An argument that is no object is the `value` attribute, which is what nearly every call
 * wants: `tdc.gen.number('20..30')` is `tdc.gen.number({ value: '20..30' })`.
 */
function genProxy(draw: QuickDraw): QuickGen {
  return new Proxy({} as QuickGen, {
    get(_target, property): unknown {
      if (typeof property !== 'string' || NOT_A_SEGMENT.has(property)) return undefined;
      const spec = (arg?: QuickValue | QuickParams): QuickGenSpec => ({
        type: property,
        attrs: asAttributes(isRecord(arg) ? arg : { value: arg }),
      });
      const call = ((arg?: QuickValue | QuickParams): string =>
        draw.draw(spec(arg), 1)[0] ?? '') as QuickGenCall;
      call.many = (count: number, arg?: QuickValue | QuickParams): string[] =>
        draw.draw(spec(arg), count);
      return call;
    },
  });
}

/**
 * The thing behind `lang` and `country`: whatever name comes next starts the
 * address. `tdc.country.usa.docs.ssn()` is the address `usa.docs.ssn`.
 */
function packProxy(draw: QuickDraw): Record<string, QuickAddress> {
  return new Proxy(
    {},
    {
      get(_target, property): unknown {
        if (typeof property !== 'string' || NOT_A_SEGMENT.has(property)) return undefined;
        return addressProxy(draw, [property]);
      },
    },
  );
}

function makeQuick(given: string, locale: string | undefined): QuickTdc {
  // An empty seed is no seed, here as in a config.
  const seed = given === '' ? randomSeed() : given;
  const draw = new QuickDraw(seed, locale);
  return new Proxy({} as QuickTdc, {
    get(_target, property): unknown {
      if (typeof property !== 'string' || NOT_A_SEGMENT.has(property)) return undefined;
      if (property === 'seed') {
        // A seed that is `undefined` is no seed, as an empty one is.
        return (value?: QuickValue): unknown => makeQuick(written('seed', value ?? ''), locale);
      }
      if (property === 'locale') {
        return (value: string): unknown => makeQuick(seed, value);
      }
      if (property === 'gen') return genProxy(draw);
      // `lang` and `country` are signposts, not address segments: they say what
      // the next name is, and then step out of the way.
      if (property === 'lang' || property === 'country') return packProxy(draw);
      return addressProxy(draw, [property]);
    },
  });
}

/**
 * A seed nobody chose.
 *
 * Without `tdc.seed(...)` the quick API is random per process, the way Faker
 * is — a test that wants the same values twice asks for them by name.
 */
const randomSeed = (): string => randomBytes(8).toString('hex');

/**
 * The default entry point: random per process, locale from the project config.
 *
 * `tdc.seed(...)` and `tdc.locale(...)` each return a NEW quick object and
 * change nothing globally, so two tests can hold different seeds at once.
 */
export const tdc: QuickTdc = makeQuick(randomSeed(), undefined);

export { TdcQuickError as QuickError };
