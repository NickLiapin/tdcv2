import { describe, expect, it } from 'vitest';

import { parseStrict } from '../../src/parser/index.js';
import { elementKind, elementName, findChildElement } from '../../src/processor/walk.js';
import { extractSequenceSpecs } from '../../src/sequence/extract.js';
import { extractPoolSpecs } from '../../src/sequence/pool.js';
import { buildPoolTables } from '../../src/sequence/pool-build.js';
import {
  buildRowPool,
  outerColumn,
  RowPoolError,
  rowPoolSeed,
  rowPoolSize,
  type RowPoolSpec,
} from '../../src/sequence/row-pool.js';
import type { Sequence } from '../../src/sequence/types.js';

/**
 * One row's pool, built on its own: the size it gets, the seed it is drawn from, and what its
 * members can read. The engines only decide WHEN this is called; what it returns is decided here.
 */

const ORDER = `
<tdc><env count="4" seed="s" local="en">
  <pool name="Products" count="5">
    <sequence name="sku"><gen type="regex" value="SKU-[0-9]{4}"/></sequence>
    <sequence name="price"><gen type="number" value="10..99"/></sequence>
  </pool>
  <sequence name="Id"><gen type="increment" value="1"/></sequence>
  <sequence name="Bonus"><gen type="number" value="1..3"/></sequence>
  <sequence name="Size"><gen type="number" value="0..3"/></sequence>
  <pool name="Lines" per="row" count="COUNT">
    <sequence name="product"><gen type="pool" value="Products"/></sequence>
    <sequence name="qty"><gen type="number" value="1..5"/></sequence>
    <sequence name="total"><gen type="formula" expr="qty * product.price + Bonus"/></sequence>
  </pool>
</env><block><line><data>x</data></line></block></tdc>`;

function setUp(count: string): { spec: RowPoolSpec; pools: ReturnType<typeof buildPoolTables> } {
  const doc = parseStrict(ORDER.replace('COUNT', count));
  let tdc;
  for (const el of doc.element()) {
    const k = elementKind(el);
    if (k?.kind === 'open' && elementName(k.node) === 'tdc') tdc = k.node;
  }
  const env = findChildElement(tdc?.content() ?? null, 'env');
  const rowPool = extractSequenceSpecs(env).find((s) => s.name === 'Lines')?.rowPool;
  if (!rowPool) throw new Error('no row pool extracted');
  return { spec: rowPool, pools: buildPoolTables(extractPoolSpecs(env), 's', 'en', 0) };
}

const constant = (name: string, value: string): Sequence => ({ name, values: [value] });

describe('a per-row pool, one row at a time', () => {
  it('draws from a seed keyed by the row, counted from 1', () => {
    expect(rowPoolSeed('s', 'Lines', 0)).toBe('s#pool:Lines#1');
  });

  it('gives a range its own size on each row, every size within it', () => {
    const { spec } = setUp('1..4');
    const sizes = Array.from({ length: 1000 }, (_, row) => rowPoolSize(spec, 's', row, () => ''));
    expect(new Set(sizes)).toEqual(new Set([1, 2, 3, 4]));
  });

  it('reads a size from the row and treats a blank cell as no members', () => {
    const { spec } = setUp('Size');
    expect(rowPoolSize(spec, 's', 0, () => '3')).toBe(3);
    expect(rowPoolSize(spec, 's', 0, () => '')).toBe(0);
  });

  it.each(['2.5', '-1', '10001', 'many'])('refuses a size of "%s", naming the row', (cell) => {
    const { spec } = setUp('Size');
    expect(() => rowPoolSize(spec, 's', 2, () => cell)).toThrow(RowPoolError);
    expect(() => rowPoolSize(spec, 's', 2, () => cell)).toThrow(
      `pool "Lines" on row 3: "${cell}" in column "Size" is not a whole number from 0 to 10000.`,
    );
  });

  it('builds the members a row asks for, each reading its product and its row', () => {
    const { spec, pools } = setUp('Size');
    const outer = { Bonus: outerColumn(constant('Bonus', '2'), 0, 2, false) };
    const table = buildRowPool(spec, 's', 0, 2, outer, pools, 'en', 0, {});
    expect(table.count).toBe(2);
    const qty = table.columns['qty'] ?? [];
    const price = table.columns['product.price'] ?? [];
    const total = table.columns['total'] ?? [];
    expect(qty).toHaveLength(2);
    for (let k = 0; k < 2; k++) {
      expect(Number(total[k])).toBe(Number(qty[k]) * Number(price[k]) + 2);
    }
  });

  it('builds the same row the same way twice, and another row differently', () => {
    const { spec, pools } = setUp('Size');
    const outer = { Bonus: outerColumn(constant('Bonus', '1'), 0, 3, false) };
    const a = buildRowPool(spec, 's', 5, 3, outer, pools, 'en', 0, {});
    const b = buildRowPool(spec, 's', 5, 3, outer, pools, 'en', 0, {});
    const c = buildRowPool(spec, 's', 6, 3, outer, pools, 'en', 0, {});
    expect(b.columns).toEqual(a.columns);
    expect(c.columns).not.toEqual(a.columns);
  });

  it('builds an empty table for a row with no members', () => {
    const { spec, pools } = setUp('Size');
    const table = buildRowPool(spec, 's', 0, 0, {}, pools, 'en', 0, {});
    expect(table.count).toBe(0);
  });
});
