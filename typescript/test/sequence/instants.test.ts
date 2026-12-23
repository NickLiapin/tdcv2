/**
 * The date behind a cell, for every shape that prints one: which columns keep it, and which cell
 * it belongs to after a group has moved the texts.
 *
 * What the rows look like is in the shared fixture `cases/dates-measured-from.json`, which all five
 * languages run. Here are the parts a rendered row cannot show.
 */

import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';
import { measuredColumns, measuredPoolFields } from '../../src/sequence/instants.js';
import { sourceRows } from '../../src/sequence/settled-cells.js';
import type { PoolSpec } from '../../src/sequence/pool.js';
import type { GenSpec, SequenceSpec } from '../../src/sequence/types.js';

const offset = (of: string): GenSpec => ({ type: 'date', attrs: { of, plus: '1d' } });
const reference = (name: string, pool: string): SequenceSpec => ({
  name,
  gen: { type: 'pool', attrs: { value: pool } },
});
const pool = (name: string, specs: readonly SequenceSpec[]): PoolSpec => ({
  name,
  count: 3,
  specs,
  uniqGroups: [],
  distinctGroups: [],
});

describe('which columns keep their dates', () => {
  it('only the ones some offset measures from', () => {
    const specs: SequenceSpec[] = [
      { name: 'In', gen: { type: 'date', attrs: {} } },
      { name: 'Other', gen: { type: 'date', attrs: {} } },
      { name: 'Out', gen: offset('In') },
    ];
    expect([...measuredColumns(specs)]).toEqual(['In']);
  });

  it('a field of a pool, through the reference that reads it and through a pool below', () => {
    const pools = [
      pool('People', [{ name: 'hired', gen: { type: 'date', attrs: {} } }]),
      pool('Teams', [
        reference('lead', 'People'),
        { name: 'since', gen: { type: 'date', attrs: {} } },
      ]),
    ];
    const read = measuredPoolFields(pools, [
      reference('Team', 'Teams'),
      { name: 'Out', gen: offset('Team.lead.hired') },
    ]);
    expect([...(read.get('Teams') ?? [])]).toEqual(['lead.hired']);
    expect([...(read.get('People') ?? [])]).toEqual(['hired']);
  });
});

describe('which cell a moved text came from', () => {
  const from = (before: string[], after: string[]): (number | undefined)[] => {
    const sources = sourceRows(
      (row) => before[row],
      (row) => after[row],
      before.map((_, row) => row),
    );
    return before.map((_, row) => sources.get(row));
  };

  it('the row that lost the text, and a row that kept its own stays out of it', () => {
    // Row 0 still prints `a`: it kept its cell, so row 3 takes the `a` row 2 lost.
    expect(from(['a', 'b', 'a', 'c'], ['a', 'c', 'b', 'a'])).toEqual([undefined, 3, 1, 2]);
  });

  it('one cell each when two of them print alike', () => {
    const sources = from(['a', 'a', 'b', 'c'], ['b', 'c', 'a', 'a']);
    expect(sources).toEqual([2, 3, 0, 1]);
  });
});

describe('a walk that holds none of its weekdays', () => {
  it('stops the run when only the clock knows the date', () => {
    const config =
      '<tdc><env count="2" seed="s"><sequence name="D">' +
      '<gen type="date" value="today" order="sequential" weekdays="mon"/>' +
      '</sequence></env><block><line><data>${{D}}</data></line></block></tdc>';
    const on = (day: string): string =>
      new TDC({ configString: config, now: Date.parse(`${day}T12:00:00Z`) }).toString();
    // 20 April 2026 is a Monday.
    expect(on('2026-04-20')).toBe('04/20/2026\n04/20/2026\n');
    expect(() => on('2026-04-21')).toThrow(/weekdays="mon" keeps no date of this walk/);
  });
});
