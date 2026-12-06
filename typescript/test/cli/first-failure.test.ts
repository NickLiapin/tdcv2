/**
 * Whose failure a split run reports. The rule is "the earliest range's", which is the row a single
 * thread stops on; the end-to-end proof is in cli.json (`a per-row assertion split over --jobs names
 * the row a single thread names`), and these pin the pieces it is made of.
 */

import { describe, expect, it } from 'vitest';

import {
  claimFailure,
  earliestFailure,
  newFailureFlag,
  supersededAt,
} from '../../src/cli/first-failure.js';

describe('the shared failure flag', () => {
  it('starts with no range failed, so nobody is superseded', () => {
    const flag = newFailureFlag(4);
    for (let k = 0; k < 4; k++) expect(supersededAt(flag, k)).toBe(false);
  });

  it('a later range failing first is replaced by an earlier one, never the other way', () => {
    const flag = newFailureFlag(4);
    claimFailure(flag, 3);
    expect(supersededAt(flag, 3)).toBe(false);
    claimFailure(flag, 1);
    claimFailure(flag, 2);
    expect(Atomics.load(flag, 0)).toBe(1);
  });

  it('stops only the ranges after the failing one', () => {
    const flag = newFailureFlag(4);
    claimFailure(flag, 1);
    expect([0, 1, 2, 3].map((k) => supersededAt(flag, k))).toEqual([false, false, true, true]);
  });

  it('is shared memory, so another thread sees a claim without a message', () => {
    expect(newFailureFlag(2).buffer).toBeInstanceOf(SharedArrayBuffer);
  });
});

describe('earliestFailure', () => {
  const ok = <T>(value: T): PromiseSettledResult<T> => ({ status: 'fulfilled', value });
  const failed = (reason: string): PromiseSettledResult<never> => ({ status: 'rejected', reason });

  it('is undefined when every range finished', () => {
    expect(earliestFailure([ok(1), ok(2)])).toBeUndefined();
  });

  it('reports the earliest range that failed, whatever failed after it', () => {
    expect(earliestFailure([ok(1), failed('row 10'), failed('row 11'), failed('row 16')])).toEqual({
      index: 1,
      reason: 'row 10',
    });
  });
});
