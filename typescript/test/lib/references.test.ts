import { describe, expect, it } from 'vitest';

import { addressPieces } from '../../src/data-pack/dynamic-address.js';
import { referencesIn } from '../../src/lib/references.js';

const bodies = (text: string): string[] => referencesIn(text).map((r) => r.body);

describe('the ${{…}} written in a text', () => {
  it('ends each at the first closing brace', () => {
    expect(bodies('a${{X}}b${{ Y | upper }}')).toEqual(['X', ' Y | upper ']);
    expect(bodies('${{a}b}}${{c}}')).toEqual(['c']);
    expect(bodies('${{a${{b}}')).toEqual(['a${{b']);
    expect(bodies('${{}}')).toEqual(['']);
    expect(bodies('${{a} ${{b')).toEqual([]);
    expect(bodies('$${{é}}}')).toEqual(['é']);
  });

  it('knows where each one stands', () => {
    expect(referencesIn('ab${{X}}c')).toEqual([{ body: 'X', start: 2, end: 8 }]);
  });

  it('leaves the text around the columns of an address', () => {
    expect(addressPieces('person.${{Gender}}.firstName')).toEqual(['person.', '.firstName']);
    expect(addressPieces('${{A}}${{B}}')).toEqual(['', '', '']);
    expect(addressPieces('person.lastName')).toEqual(['person.lastName']);
    expect(addressPieces('a.${{B')).toEqual(['a.${{B']);
  });

  it('reads a long run of openings once', () => {
    // Reading on to the end of the text from every opening, 120 000 characters took 2 s and
    // 600 000 took a minute.
    const started = performance.now();
    expect(referencesIn('${{'.repeat(200_000))).toEqual([]);
    expect(referencesIn('${{a}'.repeat(200_000))).toEqual([]);
    expect(addressPieces('${{'.repeat(200_000))).toHaveLength(1);
    expect(performance.now() - started).toBeLessThan(2000);
  });
});
