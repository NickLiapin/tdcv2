/**
 * Which columns can be empty, asked of the config alone. The shared fixture (parquet.json) pins
 * what a written file says; here are the shapes too small to deserve a file of their own.
 */

import { describe, expect, it } from 'vitest';

import { BlankCells } from '../../src/output/blank-cells.js';
import { parseStrict } from '../../src/parser/index.js';
import { elementKind, findChildElement } from '../../src/processor/walk.js';
import { extractSequenceSpecs } from '../../src/sequence/index.js';
import { extractPoolSpecs } from '../../src/sequence/pool.js';

/** B can be blank, F never is, L is a list whose items can be, Few holds at least one item. */
const COLUMNS =
  '<sequence name="B"><gen type="number" value="1..9" missing="0.4"/></sequence>' +
  '<sequence name="F"><gen type="number" value="1..9"/></sequence>' +
  '<sequence name="L"><gen type="number" value="1..9" repeat="0..3" missing="0.4"/></sequence>' +
  '<sequence name="Few"><gen type="number" value="1..9" repeat="1..3"/></sequence>';

function canBeBlank(template: string, env = ''): boolean {
  const doc = parseStrict(
    `<tdc><env count="2" seed="s">${COLUMNS}${env}</env>` +
      '<block><line><data>x</data></line></block></tdc>',
  );
  const tdc = doc
    .element()
    .map(elementKind)
    .find((k) => k?.kind === 'open');
  if (tdc?.kind !== 'open') throw new Error('no <tdc> in test config');
  const node = findChildElement(tdc.node.content(), 'env');
  const blanks = new BlankCells(extractPoolSpecs(node), '${{%}}');
  return blanks.template(template, extractSequenceSpecs(node));
}

const sequence = (body: string): string => `<sequence name="V">${body}</sequence>`;
const formula = (expr: string): boolean =>
  canBeBlank('${{V}}', sequence(`<gen type="formula" expr="${expr}"/>`));
const compute = (tree: string): boolean =>
  canBeBlank('${{V}}', sequence(`<compute>${tree}</compute>`));

describe('a formula', () => {
  it('is blank where a column it reads is', () => {
    expect(formula('F * 2')).toBe(false);
    expect(formula('F * 2 + B')).toBe(true);
    expect(formula('F > 5 ? B : F')).toBe(true);
    expect(formula('len(B)')).toBe(true);
    expect(formula('F in [1, B]')).toBe(true);
    expect(formula('-B')).toBe(true);
  });

  it('is blank where its own answer is an empty text', () => {
    expect(formula("F > 5 ? 'late' : ''")).toBe(true);
    expect(formula("F > 5 ? 'late' : 'early'")).toBe(false);
    expect(formula("F == '' ? 1 : 2")).toBe(false);
    expect(formula('at(Few, 1)')).toBe(true);
    expect(formula("join(Few, '-')")).toBe(true);
  });

  it('reads the elements of a list, not its text, in a list function', () => {
    expect(formula('sum(L)')).toBe(false);
    expect(formula('count(L)')).toBe(false);
    expect(formula('len(L)')).toBe(true);
  });

  it('is blank where a statistic is asked of a list that may hold nothing', () => {
    expect(formula('max(L)')).toBe(true);
    expect(formula('mean(L)')).toBe(true);
    expect(formula('max(Few)')).toBe(false);
    expect(formula('max(F, 5)')).toBe(false);
  });

  it('is not blank for a cell it only reads once is_empty() found it filled', () => {
    expect(formula('is_empty(B) ? 0 : B')).toBe(false);
    expect(formula('!is_empty(B) ? B : 0')).toBe(false);
    expect(formula('is_empty(B) || B > 4')).toBe(false);
    expect(formula('!is_empty(B) && F > 2 && B > 4')).toBe(false);
    expect(formula('is_empty(B) || is_empty(L) ? 0 : B + len(L)')).toBe(false);
  });

  it('is blank for a cell the question says nothing about', () => {
    expect(formula('is_empty(B) ? B : 0')).toBe(true);
    expect(formula('is_empty(L) ? 0 : B')).toBe(true);
    expect(formula('is_empty(B) && F > 2 ? 0 : B')).toBe(true);
    expect(formula('is_empty(B + 1) ? 0 : 1')).toBe(true);
    expect(formula('B > 4 || is_empty(B)')).toBe(true);
    expect(formula('-is_empty(B) ? 0 : B')).toBe(true);
  });

  it('takes the first-row value where the row before had nothing', () => {
    expect(formula('prev(B, 1)')).toBe(false);
    expect(formula('prev(V, 1) + F')).toBe(false);
    expect(formula("prev(F, '')")).toBe(true);
  });
});

describe('a compute tree', () => {
  it('passes on the blank of the field it reads', () => {
    expect(compute('<field name="B"/>')).toBe(true);
    expect(compute('<field name="F"/>')).toBe(false);
    expect(compute('<let name="x"><field name="B"/></let><use name="x"/>')).toBe(true);
    expect(compute('<let name="x"><field name="B"/></let><field name="F"/>')).toBe(false);
  });

  it('is never blank where a tag always writes something', () => {
    expect(compute('<length><field name="B"/></length>')).toBe(false);
    expect(compute('<pad width="3" fill="0"><field name="B"/></pad>')).toBe(false);
    expect(compute('<concat><field name="B"/><str v="-"/></concat>')).toBe(false);
    expect(compute('<concat><field name="B"/><field name="B"/></concat>')).toBe(true);
  });

  it('counts a branch of a <choose>, not what it asks', () => {
    const choose = (test: string, then: string, otherwise: string): string =>
      `<choose><when><test><eq><field name="${test}"/><int v="1"/></eq></test>` +
      `<then><field name="${then}"/></then></when>` +
      `<otherwise><field name="${otherwise}"/></otherwise></choose>`;
    expect(compute(choose('B', 'F', 'F'))).toBe(false);
    expect(compute(choose('F', 'B', 'F'))).toBe(true);
    expect(compute(choose('F', 'F', 'B'))).toBe(true);
  });

  it('is blank where a tag can take the whole text away', () => {
    expect(compute('<slice from="0" to="1"><field name="F"/></slice>')).toBe(false);
    expect(compute('<slice from="3"><field name="F"/></slice>')).toBe(true);
    expect(compute('<replace from="5" to=""><field name="F"/></replace>')).toBe(true);
    expect(compute('<replace from="5" to="-"><field name="F"/></replace>')).toBe(false);
  });
});

describe('a template', () => {
  it('is blank only when everything in it can be', () => {
    expect(canBeBlank('')).toBe(true);
    expect(canBeBlank('${{B}}')).toBe(true);
    expect(canBeBlank('${{B}}-')).toBe(false);
    expect(canBeBlank('${{B}}${{F}}')).toBe(false);
  });

  it('follows its filters', () => {
    expect(canBeBlank('${{B|upper}}')).toBe(true);
    expect(canBeBlank('${{B|csv}}')).toBe(false);
    expect(canBeBlank('${{F|slice:0,1}}')).toBe(false);
    expect(canBeBlank('${{F|slice:2}}')).toBe(true);
    expect(canBeBlank('${{F|replace:5,}}')).toBe(true);
    expect(canBeBlank('${{F|replace:5,-}}')).toBe(false);
  });
});

describe('a generator', () => {
  const gen = (type: string, attrs: string): boolean =>
    canBeBlank('${{V}}', sequence(`<gen type="${type}" ${attrs}/>`));

  it('is blank where values go missing, unless a marker is printed for them', () => {
    expect(gen('text', 'value="a,b" missing="0.1"')).toBe(true);
    expect(gen('text', 'value="a,b" missing="0"')).toBe(false);
    expect(gen('text', 'value="a,b" missing="0.1" missing_as="NULL"')).toBe(false);
    expect(gen('text', 'value="a,b" missing="0.1" missing_when="F > 5"')).toBe(true);
  });

  it('is blank where a pattern matches nothing at all', () => {
    expect(gen('regex', 'value="[a-z]{0,4}"')).toBe(true);
    expect(gen('regex', 'value="[a-z]{1,4}"')).toBe(false);
    expect(gen('regex', 'value="a|"')).toBe(true);
    expect(gen('advanced_regex', 'value="(?%{50:ab;50:cd})"')).toBe(false);
    expect(gen('advanced_regex', 'value="(?<s>m|f)(?if{s=m:x})"')).toBe(false);
  });

  it('asks a service and a linked CSV line, which may hold anything', () => {
    expect(gen('http', 'src="http://localhost:1/x"')).toBe(true);
    expect(gen('file', 'src="a.csv" column="c" row="r"')).toBe(true);
    expect(gen('file', 'src="a.csv" column="c"')).toBe(false);
  });
});

describe('a switch with no default', () => {
  const lookup = (subject: string): boolean =>
    canBeBlank(
      '${{V}}',
      `<sequence name="K">${subject}</sequence>` +
        '<switch name="V" on="K"><case is="a"><data>1</data></case>' +
        '<case is="b|c"><data>2</data></case></switch>',
    );

  it('is blank unless every value of its subject has an answer', () => {
    expect(lookup('<gen type="text" value="a, b, c"/>')).toBe(false);
    expect(lookup('<gen type="text" value="a,b,d"/>')).toBe(true);
    expect(lookup('<gen type="text" value="a,b" case="upper"/>')).toBe(true);
    expect(lookup('<gen type="text" value="a,b" missing="0.2"/>')).toBe(true);
    expect(lookup('<gen type="regex" value="[abc]"/>')).toBe(true);
  });
});
