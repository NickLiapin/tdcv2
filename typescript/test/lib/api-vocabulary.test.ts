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
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { afterAll, describe, expect, it } from 'vitest';

import { TDC, type TdcOptions } from '../../src/index.js';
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
  aCellWithoutAValueIsLeftOut: { configs: readonly string[]; rows: readonly TdcObjectRow[] };
  anExceptionNamesTheFirstError: { config: string; message: string; notInTheMessage: string };
  columnsComeInTheOrderOfDeclaration: {
    runs: readonly {
      engines: readonly (1 | 2 | 3)[];
      config: string;
      columns: readonly string[];
    }[];
  };
  theProjectIsTheOneOfBaseDir: {
    files: Record<string, string>;
    baseDir: string;
    configFile: string;
    config: string;
    expected: string;
  };
  aBadOptionIsRefusedByName: {
    config: string;
    refused: readonly { option: string; value: number | string; message: string }[];
  };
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

describe.each(['aNestedRowLosesNothing', 'aCellWithoutAValueIsLeftOut'] as const)('%s', (name) => {
  const rule = fixture[name];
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

describe('columns come in the order of declaration', () => {
  const cases = fixture.columnsComeInTheOrderOfDeclaration.runs.flatMap((run) =>
    run.engines.map((engine) => ({ ...run, engine })),
  );
  it.each(cases)('engine $engine, $columns', ({ config, engine, columns }) => {
    const tdc = new TDC({ configString: config, engine });
    expect(Object.keys(tdc.toColumns())).toEqual(columns);
  });
});

describe('the project is the one of baseDir', () => {
  const rule = fixture.theProjectIsTheOneOfBaseDir;
  const root = mkdtempSync(join(tmpdir(), 'tdcv2-base-dir-'));
  afterAll(() => {
    rmSync(root, { recursive: true, force: true });
  });
  for (const [name, text] of Object.entries({ ...rule.files, [rule.configFile]: rule.config })) {
    mkdirSync(dirname(join(root, name)), { recursive: true });
    writeFileSync(join(root, name), text);
  }
  const baseDir = join(root, rule.baseDir);

  it('for a config given as text', () => {
    expect(new TDC({ configString: rule.config, baseDir }).toString()).toBe(rule.expected);
  });

  it('for a config read from another folder', () => {
    const configFile = join(root, rule.configFile);
    expect(new TDC({ configFile, baseDir }).toString()).toBe(rule.expected);
  });
});

describe('a bad option is refused by name', () => {
  const rule = fixture.aBadOptionIsRefusedByName;
  it.each(rule.refused)('$option $value', ({ option, value, message }) => {
    const options = { configString: rule.config, [option]: value } as TdcOptions;
    expect(() => new TDC(options)).toThrow(message);
  });

  it.each([
    [{ count: 1.5 }, 'invalid count "1.5" — expected a non-negative integer'],
    [{ count: Number.NaN }, 'invalid count "NaN" — expected a non-negative integer'],
    [{ now: Number.NaN }, 'invalid now "NaN" — expected milliseconds since the epoch'],
  ])('%o', (options, message) => {
    expect(() => new TDC({ configString: rule.config, ...options })).toThrow(message);
  });
});
