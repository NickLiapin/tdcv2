import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';

import { CHECKED, ibanValid } from './check-digits.js';
import { COMPUTES_SOMETHING_ELSE } from './compute-without-check-digit.js';

/**
 * A pack that computes a check digit is held to a rule written apart from it.
 *
 * Irish, Danish and Dutch VAT numbers, the Canadian business number and twenty more shipped with
 * random digits where the check digit belongs, and nothing noticed: a format test accepts them,
 * and a form that checks does not. So each identifier has a validator of its own in
 * `check-digits.ts`, the validator is first held to numbers published elsewhere, and only then
 * is the pack held to the validator. The last test keeps the list complete: a new `<compute>`
 * pack has to be named somewhere.
 */

const here = dirname(fileURLToPath(import.meta.url));
const packsDir = resolve(here, '../../../data/packs');

const ROWS = 200;

function render(addresses: readonly string[]): Map<string, string[]> {
  const sequences = addresses.map(
    (a, i) => `<sequence name="P${String(i)}"><gen type="template" value="${a}"/></sequence>`,
  );
  const data = addresses.map((_, i) => `\${{P${String(i)}}}`).join('\t');
  const config = [
    `<tdc><env count="${String(ROWS)}" seed="check-digits">`,
    ...sequences,
    `</env><block><line><data>${data}</data></line></block></tdc>`,
  ].join('\n');
  const rows = new TDC({ configString: config })
    .toString()
    .trimEnd()
    .split('\n')
    .map((row) => row.split('\t'));
  return new Map(addresses.map((a, i) => [a, rows.map((row) => row[i] ?? '')]));
}

/** Every pack that carries a `<compute>`, by address. */
function computePacks(): string[] {
  const found: string[] = [];
  const walk = (dir: string): void => {
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
      const path = join(dir, entry.name);
      if (entry.isDirectory()) walk(path);
      else if (entry.name.endsWith('.txt')) {
        const text = readFileSync(path, 'utf8');
        const address = /^address:\s*(\S+)/m.exec(text)?.[1];
        // The body only: a description may say "this file carries no <compute>", and some do.
        const body = text.slice(text.indexOf('\n---', 3) + 4);
        if (address !== undefined && body.includes('<compute>')) found.push(address);
      }
    }
  };
  walk(packsDir);
  return found.sort();
}

const computed = computePacks();
const ibans = computed.filter((a) => a.endsWith('.iban'));
/** phone-numbers.test.ts holds every one of these to the numbering plan of its country. */
const phones = computed.filter((a) => /^[a-z_]+\.phone(Landline|National)?$/.test(a));

describe('each validator accepts published numbers and refuses their neighbours', () => {
  for (const [address, { valid, published }] of Object.entries(CHECKED)) {
    if (published.length === 0) continue;
    it(address, () => {
      let changed = 0;
      let refused = 0;
      for (const number of published) {
        expect(valid(number), number).toBe(true);
        for (let i = 0; i < number.length; i++) {
          if (!/\d/.test(number[i] ?? '')) continue;
          const other = String((Number(number[i]) + 1) % 10);
          changed += 1;
          if (!valid(number.slice(0, i) + other + number.slice(i + 1))) refused += 1;
        }
      }
      // Not every digit is under the check — a branch or a suffix is not — but at least half are.
      expect(refused).toBeGreaterThanOrEqual(changed / 2);
    });
  }

  it('IBAN: the specimens of the ISO 13616 registry', () => {
    expect(ibanValid('GB29NWBK60161331926819')).toBe(true);
    expect(ibanValid('DE89370400440532013000')).toBe(true);
    expect(ibanValid('GB29NWBK60161331926818')).toBe(false);
  });
});

describe('every value of a pack passes its validator', () => {
  const values = render([...Object.keys(CHECKED), ...ibans]);
  for (const [address, { valid }] of Object.entries(CHECKED)) {
    it(address, () => {
      const column = values.get(address) ?? [];
      expect(column).toHaveLength(ROWS);
      expect(column.filter((v) => !valid(v))).toEqual([]);
    });
  }

  it('every IBAN pack', () => {
    expect(ibans.length).toBeGreaterThan(70);
    for (const address of ibans) {
      const wrong = (values.get(address) ?? []).filter((v) => !ibanValid(v.replace(/ /g, '')));
      expect(wrong, address).toEqual([]);
    }
  });
});

describe('the list is complete', () => {
  it('a <compute> pack has a validator, a test of its own, or a reason to need neither', () => {
    const otherTests = readdirSync(here)
      .filter((f) => f.endsWith('.test.ts') && f !== 'check-digit-packs.test.ts')
      .map((f) => readFileSync(join(here, f), 'utf8'))
      .join('\n');
    const named = (a: string): boolean =>
      otherTests.includes(`'${a}'`) || otherTests.includes(`"${a}"`);
    const forgotten = computed.filter(
      (a) =>
        !(a in CHECKED) &&
        !ibans.includes(a) &&
        !phones.includes(a) &&
        !COMPUTES_SOMETHING_ELSE.has(a) &&
        !named(a),
    );
    expect(forgotten, 'add these to check-digits.ts with a published number').toEqual([]);
  });

  it('the exceptions still exist', () => {
    const gone = [...COMPUTES_SOMETHING_ELSE].filter((a) => !computed.includes(a));
    expect(gone).toEqual([]);
  });
});
