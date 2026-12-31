/**
 * A cell of a pack drawn again is a cell of the pack's body built a second time, a row at a time. The
 * shares it keeps are the ones the whole column was dealt, so the second build has to deal every row
 * what the first one did, a weighted choice in a pattern included.
 */

import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

import { describe, expect, it } from 'vitest';

import { bundledPacksDir, scanPacks, sourceCheckoutPacks } from '../../src/data-pack/load.js';
import { TDC } from '../../src/lib/tdc.js';
import { interpolate } from '../../src/processor/interpolate.js';
import { redrawsOfBody } from '../../src/sequence/pack-redraw.js';
import { buildLazyRegistry } from '../../src/sequence/stream-build.js';
import { packBodyParts } from '../../src/sequence/stream-weighted.js';
import type { GenSpec } from '../../src/sequence/types.js';

const HERE = fileURLToPath(new URL('.', import.meta.url));
const PACKS = join(HERE, '../../../fixtures/cross-language/cases/data');
const SHIPPED = sourceCheckoutPacks(HERE) ?? bundledPacksDir();
const { registry: packs } = scanPacks(SHIPPED === undefined ? [PACKS] : [SHIPPED, PACKS]);
const NOW = Date.parse('2026-07-23T00:00:00Z');
const ROWS = 90;

const pack = (name: string): GenSpec => ({
  type: 'template',
  attrs: { type: 'template', value: `common.demo.${name}` },
});

/** The column as the in-memory engine lays it out. */
function wholeColumn(name: string): string[] {
  const gen = `<gen type="template" value="common.demo.${name}"/>`;
  const configString =
    `<tdc><env count="${String(ROWS)}" seed="twice" mode="memory" local="en">` +
    `<sequence name="A">${gen}</sequence></env>` +
    '<block><line><data>${{A}}</data></line></block></tdc>';
  const text = new TDC({ configString, dataPaths: [PACKS], now: NOW }).toString();
  return text.replace(/\n$/, '').split('\n');
}

const run = { packs, dataSources: {}, regexMaxLength: 20 };

describe('the body of a pack built a row at a time', () => {
  it.each([
    'share_and_digit',
    'share_and_words',
    'share_within_a_share',
    'share_in_a_pattern',
    'share_in_a_list_of_patterns',
    'share_picks_a_case',
    'share_and_blanks',
    'share_and_derived',
    'date_days',
  ])('deals %s what the whole column was dealt', (name) => {
    const body = packBodyParts(pack(name), packs, 'en');
    if (!body) throw new Error(`${name} keeps no share`);
    const columns = buildLazyRegistry(body.sequences, ROWS, 'twice|A', 'en', NOW, {
      ...run,
      inject: body.inject,
      walksChoices: true,
    });
    const rows = Array.from({ length: ROWS }, (_, row) =>
      interpolate(body.output, body.inject, row, columns),
    );
    expect(rows).toEqual(wholeColumn(name));
  });
});

describe('a cell of a pack drawn again', () => {
  const redraws = (name: string): ReturnType<typeof redrawsOfBody> =>
    redrawsOfBody(pack(name), {
      ...run,
      seed: 'twice',
      streamId: 'A',
      locale: 'en',
      now: NOW,
      total: ROWS,
    });

  it.each(['share_and_digit', 'share_in_a_pattern', 'share_within_a_share'])(
    'keeps the share of %s and draws the digit',
    (name) => {
      const again = redraws(name);
      const whole = wholeColumn(name);
      const letters = (text: string | undefined): string | undefined => text?.replace(/\d/g, '');
      let moved = 0;
      for (const [place, text] of whole.entries()) {
        const drawn = again?.(place, 'one more')?.value;
        expect(letters(drawn)).toBe(letters(text));
        if (drawn !== text) moved++;
      }
      // One digit in four is the same again.
      expect(moved).toBeGreaterThan(ROWS / 2);
    },
  );

  it('is not for a pack with nothing in it to draw', () => {
    expect(redraws('share_in_a_pack')).toBeUndefined();
  });
});
