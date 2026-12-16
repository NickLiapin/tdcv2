/**
 * TDC328: two readings of a file that hand a row ONE value, refused beside `repeat=`.
 *
 * `read="quantile" sample="exact"` deals each row one stratum of the distribution, so the column
 * covers it evenly; `row="K"` gives each row one line of the file, which every field on the link
 * shares. A repeating cell asks for several values, and neither reading has more than one to
 * give. Left alone, the engines answered differently: the in-memory one repeated the same answer
 * (or stopped with an internal error on a link), the streaming ones dropped `repeat=`.
 */

import { describe, expect, it } from 'vitest';

import { parse } from '../../src/parser/index.js';
import { validate } from '../../src/validator/index.js';

/** Each diagnostic with the text its column points at, so a test can see WHICH attribute it names. */
function diagnose(attrs: string): { code: string | undefined; message: string; at: string }[] {
  const config =
    `<tdc><env count="3" seed="q" local="en">` +
    `<sequence name="A"><gen type="file" src="x.csv" ${attrs}/></sequence>` +
    '</env><block><line><data>${{A}}</data></line></block></tdc>';
  return validate(parse(config).tree).diagnostics.map((d) => ({
    code: d.code,
    message: d.message,
    at: config.slice(d.column - 1),
  }));
}

const codes = (attrs: string): (string | undefined)[] => diagnose(attrs).map((d) => d.code);

describe('repeat= beside a reading that gives a row one value', () => {
  it('refuses it beside read="quantile" sample="exact", pointing at repeat=', () => {
    const found = diagnose('read="quantile" sample="exact" repeat="1..3"').find(
      (d) => d.code === 'TDC328',
    );
    expect(found?.message).toBe(
      'repeat="1..3" cannot be combined with read="quantile" sample="exact"',
    );
    expect(found?.at).toMatch(/^"?1\.\.3"/);
  });

  it('refuses it beside row=, pointing at repeat=', () => {
    const found = diagnose('column="city" row="K" repeat="2"').find((d) => d.code === 'TDC328');
    expect(found?.message).toBe('repeat="2" cannot be combined with row=');
    expect(found?.at).toMatch(/^"?2"/);
  });

  it('accepts the readings that do have several values to give a row', () => {
    expect(codes('read="quantile" repeat="1..3"')).not.toContain('TDC328');
    expect(codes('column="city" repeat="1..3"')).not.toContain('TDC328');
    expect(codes('read="quantile" sample="exact"')).not.toContain('TDC328');
    expect(codes('column="city" row="K"')).not.toContain('TDC328');
  });
});
