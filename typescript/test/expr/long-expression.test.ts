/**
 * An expression has no length limit: its terms stand side by side, one after another, and each walk
 * over them is a loop. A walk that called itself for every term ended the run in a stack overflow.
 *
 * Fifty thousand terms, far past what any of the five stacks holds, in the three shapes a tree grows
 * long in and in the places an expression is read.
 */

import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';

const TERMS = 50_000;
const X = '<sequence name="X"><gen type="increment" value="1"/></sequence>';
const SHAPES = {
  sum: `X${'+1-1'.repeat(TERMS / 2)}`,
  alternatives: `${'X==0||'.repeat(TERMS)}X==2`,
  ladder: `${'is_empty(X)?0:'.repeat(TERMS)}X==2`,
};
const PLACES: Readonly<
  Record<string, (expression: string) => [declared: string, printed: string]>
> = {
  'expr=': (e) => [`${X}<sequence name="A"><gen type="formula" expr="${e}"/></sequence>`, '${{A}}'],
  'if=': (e) => [
    `${X}<sequence name="A"><gen if="${e}" type="text" value="true"/><gen type="text" value="false"/></sequence>`,
    '${{A}}',
  ],
  'mean=': (e) => [
    `${X}<sequence name="A"><gen type="number" distribution="normal" mean="${e}" sd="0.01"/></sequence>`,
    '${{A}}',
  ],
};
const EXPECTED: Readonly<Record<string, Readonly<Record<string, string>>>> = {
  sum: { 'expr=': '1\n2\n3\n', 'if=': 'true\ntrue\ntrue\n', 'mean=': '1\n2\n3\n' },
  alternatives: { 'expr=': 'false\ntrue\nfalse\n', 'if=': 'false\ntrue\nfalse\n' },
  ladder: { 'expr=': 'false\ntrue\nfalse\n', 'if=': 'false\ntrue\nfalse\n' },
};

describe('an expression of fifty thousand terms', () => {
  for (const [shape, places] of Object.entries(EXPECTED)) {
    it.each(Object.entries(places))(`${shape} in %s`, (place, expected) => {
      const [declared, printed] = PLACES[place]!(SHAPES[shape as keyof typeof SHAPES]);
      const config = `<tdc><env count="3" seed="s">${declared}</env><block><line><data>${printed}</data></line></block></tdc>`;
      expect(new TDC({ configString: config }).toString()).toBe(expected);
    });
  }
});
