/**
 * The object a finished run hands back answers to the SAME names in all five
 * implementations.
 *
 * There was no guard on this surface and it drifted: Python had no `to_string`,
 * Java no `toArray`, C# neither `GetAt` nor `Iterate`, Rust neither `to_array`
 * nor `get_at`. Each was reasonable in its own language and wrong for a reader
 * crossing between them — which is the only way this library is ever read,
 * because it exists to be used beside the generator.
 *
 * The fixture is the vocabulary; this test asks the reference to answer to it.
 */
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/index.js';
import type { TdcObjectRow } from '../../src/lib/object.js';

const HERE = dirname(fileURLToPath(import.meta.url));
const FIXTURE = resolve(HERE, '..', '..', '..', 'fixtures', 'cross-language', 'api.json');

interface Member {
  readonly concept: string;
  readonly typescript: string;
}

const fixture = JSON.parse(readFileSync(FIXTURE, 'utf8')) as {
  config: string;
  members: readonly Member[];
  everyReaderKeepsEachAssert: {
    config: string;
    message: string;
    readers: readonly { concept: string; index?: number }[];
  };
  everyColumnReachesEveryReader: {
    configs: readonly string[];
    columns: Record<string, readonly (string | number | null)[]>;
    rows: readonly Record<string, string>[];
  };
  whatAColumnCountsAsANumber: {
    config: string;
    columns: Record<string, readonly (string | number | null)[]>;
  };
  aNestedRowLosesNothing: { configs: readonly string[]; rows: readonly TdcObjectRow[] };
  anExceptionNamesTheFirstError: { config: string; message: string; notInTheMessage: string };
};

/** Each reader, read to the end — an iterator that is never drained checks nothing. */
const READERS: Record<string, (tdc: TDC, index: number) => unknown> = {
  'the whole run as text': (tdc) => tdc.toString(),
  'every record, materialised': (tdc) => tdc.toArray(),
  'every record, one at a time': (tdc) => [...tdc.iterate()],
  'one record by position': (tdc, index) => tdc.getAt(index),
  'the run as columns rather than rows': (tdc) => tdc.toColumns(),
};

describe('the shared API vocabulary', () => {
  const tdc = new TDC({ configString: fixture.config });

  for (const member of fixture.members) {
    it(`answers to "${member.typescript}" — ${member.concept}`, () => {
      expect(typeof (tdc as unknown as Record<string, unknown>)[member.typescript]).toBe(
        'function',
      );
    });
  }

  it('the vocabulary is not empty, so a broken fixture cannot pass by saying nothing', () => {
    expect(fixture.members.length).toBeGreaterThan(5);
  });
});

describe('a failing <assert each=> stops every reader', () => {
  const rule = fixture.everyReaderKeepsEachAssert;
  for (const reader of rule.readers) {
    it(reader.concept, () => {
      const read = READERS[reader.concept];
      expect(read, `no reader mapped for "${reader.concept}"`).toBeDefined();
      const tdc = new TDC({ configString: rule.config });
      expect(() => read?.(tdc, reader.index ?? 0)).toThrow(rule.message);
    });
  }
});

function columnsOf(tdc: TDC): Record<string, (string | number | null)[]> {
  return Object.fromEntries(
    Object.entries(tdc.toColumns()).map(([name, cells]) => [
      name,
      Array.from<string | number | undefined>(cells).map((cell) => cell ?? null),
    ]),
  );
}

/** A record under full names, `{P: {c: '9'}}` as `P.c`, without the cells that hold no value. */
function flat(row: TdcObjectRow): Record<string, string> {
  const cells = Object.entries(row).flatMap(([name, value]) =>
    typeof value === 'object'
      ? Object.entries(value).map(([field, cell]) => [`${name}.${field}`, cell] as const)
      : [[name, value] as const],
  );
  return Object.fromEntries(
    cells.filter((cell): cell is [string, string] => cell[1] !== undefined),
  );
}

describe('every column reaches every reader', () => {
  const rule = fixture.everyColumnReachesEveryReader;
  rule.configs.forEach((configString, at) => {
    const tdc = new TDC({ configString });

    it(`as columns, config ${String(at + 1)}`, () => {
      expect(columnsOf(tdc)).toEqual(rule.columns);
    });

    it(`as records, config ${String(at + 1)}`, () => {
      expect(tdc.toArray().map(flat)).toEqual(rule.rows);
      expect([...tdc.iterate()].map(flat)).toEqual(rule.rows);
      expect(rule.rows.map((_, index) => flat(tdc.getAt(index)))).toEqual(rule.rows);
    });
  });
});

it('a column is numbers by one rule in every language', () => {
  const rule = fixture.whatAColumnCountsAsANumber;
  expect(columnsOf(new TDC({ configString: rule.config }))).toEqual(rule.columns);
});

describe('a nested row loses nothing', () => {
  const rule = fixture.aNestedRowLosesNothing;
  rule.configs.forEach((configString, at) => {
    it(`config ${String(at + 1)}`, () => {
      expect(new TDC({ configString }).toArray()).toEqual(rule.rows);
    });
  });
});

describe('an exception names the first error', () => {
  const rule = fixture.anExceptionNamesTheFirstError;
  it('and not the warning above it', () => {
    let text = '';
    try {
      new TDC({ configString: rule.config }).toString();
    } catch (error) {
      text = String(error);
    }
    expect(text).toContain(rule.message);
    expect(text).not.toContain(rule.notInTheMessage);
  });
});
