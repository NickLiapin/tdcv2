/**
 * The names the install checks expect, compared with the engine that decides them.
 *
 * `verify-wheel.mjs`, `verify-tarball.mjs` and `verify-source-install.mjs` install a package and
 * compare what it prints with an answer written down in `scripts/install-probe.mjs`. They run at a
 * release or in a workflow of their own, so a change that moved the values left that answer stale
 * until then.
 */

import { expect, it } from 'vitest';

import { TDC } from '../../src/index.js';

const probe = (await import(
  new URL('../../../scripts/install-probe.mjs', import.meta.url).href
)) as { CONFIG: string; EXPECTED: string };

it('the install checks expect what the engine prints', () => {
  const printed = new TDC({ configString: probe.CONFIG }).toString();
  expect(printed.trim().split('\n').join(' ')).toBe(probe.EXPECTED);
});
