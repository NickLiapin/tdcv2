// The intro's "last updated" date must not depend on whether `docs:export` ran before or after
// the commit that changed the pages. It used to read only the newest commit, so an export run
// with page edits still uncommitted stamped the PREVIOUS commit's date, the commit then landed
// a day later, and CI's drift check failed on a docs/ tree that was one day stale.
import { test } from 'node:test';
import assert from 'node:assert/strict';

import { pagesDate } from './remark-version.mjs';

const noon = new Date(2026, 11, 17, 12, 0, 0); // local time, 17 December 2026

test('uncommitted page edits are dated today, not by the older commit', () => {
  assert.equal(pagesDate('2026-12-16', true, noon), '2026-12-17');
});

test('a clean tree is dated by its newest page commit', () => {
  assert.equal(pagesDate('2026-12-16', false, noon), '2026-12-16');
});

test('with no git answer the date is today', () => {
  assert.equal(pagesDate('', false, noon), '2026-12-17');
});

test('today is the LOCAL day, the one the commit will carry', () => {
  const lateEvening = new Date(2026, 11, 17, 23, 30, 0);
  assert.equal(pagesDate('2026-12-16', true, lateEvening), '2026-12-17');
});
