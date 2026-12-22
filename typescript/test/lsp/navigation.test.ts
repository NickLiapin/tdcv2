import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';

import {
  computeDefinition,
  computeHover,
  computeReferences,
  computeRename,
  computeRenameTarget,
  RenameRefused,
} from '../../src/lsp/navigation.js';
import type { Position, Range } from '../../src/lsp/types.js';

/** Split a source with a `|` caret marker into text + position. */
function locate(srcWithCaret: string): { text: string; position: Position } {
  const idx = srcWithCaret.indexOf('|');
  const text = srcWithCaret.slice(0, idx) + srcWithCaret.slice(idx + 1);
  const before = srcWithCaret.slice(0, idx);
  return {
    text,
    position: {
      line: (before.match(/\n/g) ?? []).length,
      character: before.length - (before.lastIndexOf('\n') + 1),
    },
  };
}

function offsetAt(text: string, p: Position): number {
  const lines = text.split('\n');
  let off = 0;
  for (let i = 0; i < p.line; i++) off += (lines[i] ?? '').length + 1;
  return off + p.character;
}

function sliceRange(text: string, range: Range): string {
  return text.slice(offsetAt(text, range.start), offsetAt(text, range.end));
}

function applyEdits(text: string, edits: { range: Range; newText: string }[]): string {
  const byPos = [...edits].sort(
    (a, b) => offsetAt(text, b.range.start) - offsetAt(text, a.range.start),
  );
  let out = text;
  for (const e of byPos) {
    out =
      out.slice(0, offsetAt(text, e.range.start)) +
      e.newText +
      out.slice(offsetAt(text, e.range.end));
  }
  return out;
}

const DOC = [
  '<sequence name="Gender"><gen type="text" value="M,F"/></sequence>',
  '<sequence name="Age" parent="Gender.M"><gen type="number" value="1..9"/></sequence>',
  '<data>${{Gender}} ${{Age}}</data>',
].join('\n');

describe('computeHover', () => {
  it('describes a tag', () => {
    const { text, position } = locate('<g|en type="text" value="A"/>');
    expect(computeHover(text, position)?.contents).toContain('value generator');
  });

  it('describes an attribute', () => {
    const { text, position } = locate('<env co|unt="3"/>');
    expect(computeHover(text, position)?.contents).toContain('How many records to generate');
  });

  it('describes a ${{…}} sequence reference and whether it is declared', () => {
    const src =
      '<sequence name="Gender"><gen type="text" value="M"/></sequence>\n<data>${{Gen|der}}</data>';
    const { text, position } = locate(src);
    const hover = computeHover(text, position);
    expect(hover?.contents).toContain('Gender');
    expect(hover?.contents).toContain('declared in this file');
  });

  it('returns null for an unknown token', () => {
    const { text, position } = locate('<data>just t|ext</data>');
    expect(computeHover(text, position)).toBeNull();
  });
});

describe('computeDefinition', () => {
  it('jumps from a parent= reference to the sequence declaration', () => {
    const { text, position } = locate(
      '<sequence name="Gender"><gen type="text" value="M"/></sequence>\n<sequence name="Age" parent="Gen|der.M"><gen type="number" value="1..9"/></sequence>',
    );
    const def = computeDefinition(text, position);
    expect(def).not.toBeNull();
    expect(def?.start.line).toBe(0);
    expect(sliceRange(text, def!)).toBe('Gender');
  });

  it('jumps from a ${{…}} reference to its declaration', () => {
    const { text, position } = locate(DOC.replace('${{Age}}', '${{A|ge}}'));
    const def = computeDefinition(text, position);
    expect(sliceRange(text, def!)).toBe('Age');
    expect(def?.start.line).toBe(1);
  });

  it('returns null when the caret is on a tag', () => {
    const { text, position } = locate('<g|en type="text" value="A"/>');
    expect(computeDefinition(text, position)).toBeNull();
  });
});

describe('computeReferences', () => {
  it('finds the declaration, the parent=, and the ${{…}} use', () => {
    const { text, position } = locate(DOC.replace('${{Gender}}', '${{Gen|der}}'));
    const refs = computeReferences(text, position);
    expect(refs).toHaveLength(3); // decl + parent + interpolation
    for (const r of refs) expect(sliceRange(text, r)).toBe('Gender');
  });
});

describe('computeRename', () => {
  it('renames a sequence everywhere it is referenced', () => {
    const { text, position } = locate(DOC.replace('name="Gender"', 'name="Gen|der"'));
    const edits = computeRename(text, position, 'Sex');
    expect(edits.length).toBe(3);
    const renamed = applyEdits(text, edits);
    expect(renamed).toContain('name="Sex"');
    expect(renamed).toContain('parent="Sex.M"'); // base renamed, ".M" value kept
    expect(renamed).toContain('${{Sex}}');
    expect(renamed).not.toContain('Gender');
  });
});

describe('single-quoted values', () => {
  // A value may be quoted with ' so it can hold a " — navigation reads both kinds.
  const SINGLE = [
    "<sequence name='Gender'><gen type=\"text\" value='M,F'/></sequence>",
    '<sequence name="Age" parent=\'Gender.M\'><gen type="number" value="1..9"/></sequence>',
    '<data>${{Gender}} ${{Age}}</data>',
  ].join('\n');

  it('jumps from a single-quoted parent= to a single-quoted declaration', () => {
    const { text, position } = locate(SINGLE.replace("parent='Gender.M'", "parent='Gen|der.M'"));
    const def = computeDefinition(text, position);
    expect(sliceRange(text, def!)).toBe('Gender');
    expect(def?.start.line).toBe(0);
  });

  it('renames through both kinds of quote', () => {
    const { text, position } = locate(SINGLE.replace('${{Gender}}', '${{Gen|der}}'));
    const out = applyEdits(text, computeRename(text, position, 'Sex'));
    expect(out).toContain("<sequence name='Sex'>");
    expect(out).toContain("parent='Sex.M'");
    expect(out).toContain('${{Sex}}');
  });
});

/**
 * One config that names a column in every place a config can name one. `Kind` and `N` draw nothing
 * at random — a column's draws are keyed by its name, so a renamed random column is a new one.
 */
const EVERY_PLACE = `<tdc>
  <env count="6" seed="demo">
    <sequence name="Kind"><gen type="text" value="gold,basic" order="sequential"/></sequence>
    <sequence name="N"><gen type="increment" value="1"/></sequence>
    <sequence name="Start"><gen type="date" value="2024-01-01..2024-01-01" format="YYYY-MM-DD"/></sequence>
    <sequence name="Person" parent="Kind.gold">
      <gen type="text" name="First" value="Ann"/>
      <data name="Kind">fixed</data>
    </sequence>
    <switch name="Off" on="Kind"><map>gold:10, basic:0</map></switch>
    <switch name="Off2" on="Person.First"><case is="Ann"><data>\${{Kind}}-\${{ N | mask:x-x }}</data></case><default><data>none</data></default></switch>
    <sequence name="Tier"><gen if="Kind == 'gold' && N > 2" type="text" value="Kind N"/><gen type="text" value="-"/></sequence>
    <sequence name="Hole"><gen type="text" value="x" missing="1" missing_when="Kind.gold || N == 1"/></sequence>
    <sequence name="Twice"><gen type="formula" expr="N * 2 + max(N, 0)"/></sequence>
    <sequence name="Sum"><gen type="running" of="N" accumulate="sum" reset="Kind"/></sequence>
    <sequence name="Rows"><gen type="stat" of="N" op="count"/></sequence>
    <sequence name="Due"><gen type="date" of="Start" plus="N d" format="YYYY-MM-DD"/></sequence>
    <sequence name="Spread"><gen type="number" distribution="normal" mean="N * 10" sd="N" decimals="1"/></sequence>
    <sequence name="Check"><compute><result><let name="N"><field name="N"/></let><concat><use name="N"/><str v="N"/></concat></result></compute></sequence>
    <mix name="Mixed" percent="100" parent="Kind.basic" flag="IsMixed"><case anomaly="true"><data>\${{Kind|upper}}</data></case></mix>
    <pool name="Shops" count="2">
      <sequence name="kind"><gen type="text" value="gold,basic" order="sequential"/></sequence>
      <sequence name="N"><gen type="increment" value="7"/></sequence>
      <sequence name="label"><gen type="text" value="a" if="N > 7"/><gen type="text" value="b"/></sequence>
    </pool>
    <sequence name="Shop"><gen type="pool" value="Shops" filter="Shops.kind == Kind && kind != 'Kind'"/></sequence>
    <pool name="Lines" per="row" count="N">
      <sequence name="qty"><gen type="formula" expr="N + 1"/></sequence>
    </pool>
    <pool name="Shelf" per="Kind" count="2"><sequence name="item"><gen type="text" value="p,q" order="sequential"/></sequence></pool>
    <pool name="Batch" renew="Kind == 'basic'" count="1"><sequence name="lot"><gen type="increment" value="1"/></sequence></pool>
    <sequence name="Tags"><gen type="text" value="t,u" repeat="2" order="sequential"/></sequence>
    <assert that="Rows == 6" says="Kind and N"/>
    <assert each="N >= 1 && Kind in [gold, basic]" says="N"/>
    <before><line><data>N=\${{N}}</data></line></before>
  </env>
  <block>
    <line if="N > 0"><data if="Kind != 'N'">Kind \${{Kind}} \${{N}} \${{Kind|upper}} \${{Person.Kind}} \${{Shop.N}} \${{Shop.kind}}</data></line>
    <group each="Lines" if="Kind.gold"><line><data>\${{Lines.qty}} \${{Lines._length}} \${{N}}</data></line></group>
    <line each="Tags"><data>\${{Tags}}/\${{Tags._item}}</data></line>
    <line><data>\${{Off}} \${{Off2}} \${{Tier}} [\${{Hole}}] \${{Twice}} \${{Sum}} \${{Rows}} \${{Due}} \${{Spread}} \${{Check}} \${{Mixed}} \${{IsMixed}} \${{Shelf._renewed}} \${{Shelf.item}} \${{Batch.lot}} \${{Shop.label}}</data></line>
  </block>
</tdc>`.replaceAll('\\$', '$');

/** Rename whatever name stands at `offset`, and give the text back. */
function renameAt(text: string, offset: number, newName: string): string {
  const before = text.slice(0, offset);
  const position = {
    line: before.split('\n').length - 1,
    character: offset - (before.lastIndexOf('\n') + 1),
  };
  return applyEdits(text, computeRename(text, position, newName));
}

/** Rename the name whose declaration is written `declared`, and give the text back. */
const renameIn = (text: string, declared: string, newName: string): string =>
  renameAt(text, text.indexOf(declared) + declared.indexOf('"') + 1, newName);

const output = (source: string): string => new TDC({ configString: source }).toString();

describe('a rename in a config that names a column everywhere it can', () => {
  it.each([
    ['name="Kind"', 'Grade'],
    ['name="N"', 'Seq'],
    ['name="Person"', 'Someone'],
    ['name="First"', 'Given'],
    ['name="Start"', 'Begin'],
    ['name="Shops"', 'Stores'],
    ['name="kind"', 'sort'],
    ['name="Shop"', 'Store'],
    ['name="Lines"', 'Items'],
    ['name="qty"', 'amount'],
    ['name="Shelf"', 'Rack'],
    ['name="Batch"', 'Lot'],
    ['name="Rows"', 'Total'],
    ['name="Tags"', 'Labels'],
    ['flag="IsMixed"', 'WasMixed'],
  ])('%s → %s keeps the config valid and the output the same', (declared, newName) => {
    const renamed = renameIn(EVERY_PLACE, declared, newName);
    expect(renamed).not.toBe(EVERY_PLACE);
    expect(output(renamed)).toBe(output(EVERY_PLACE));
  });

  it('leaves what only looks like the name', () => {
    const renamed = renameIn(EVERY_PLACE, 'name="N"', 'Seq');
    expect(renamed).toContain('value="Kind N"'); // a value list
    expect(renamed).toContain('says="Kind and N"'); // a sentence
    expect(renamed).toContain('if="Kind != \'N\'"'); // a quoted word
    expect(renamed).toContain('<let name="N"><field name="Seq"/></let><concat><use name="N"/>');
    // The pool has an N of its own, and so has everything that reads the pool.
    expect(renamed).toContain('<gen type="text" value="a" if="N > 7"/>');
    expect(renamed).toContain('${{Shop.N}}');
    // The per-row pool reads the row's.
    expect(renamed).toContain('<pool name="Lines" per="row" count="Seq">');
    expect(renamed).toContain('expr="Seq + 1"');
  });

  it('renames a pool member from where it is read', () => {
    const read = EVERY_PLACE.indexOf('${{Shop.N}}') + '${{Shop.'.length;
    const renamed = renameAt(EVERY_PLACE, read, 'code');
    expect(renamed).toContain('<sequence name="code"><gen type="increment" value="7"/>');
    expect(renamed).toContain('if="code > 7"');
    expect(renamed).toContain('${{Shop.code}}');
    expect(renamed).toContain('<sequence name="N"><gen type="increment" value="1"/>');
    expect(output(renamed)).toBe(output(EVERY_PLACE));
  });
});

describe('a rename that is refused', () => {
  const CONFIG =
    '<tdc><env count="2" seed="s">' +
    '<sequence name="Sex"><gen type="text" value="Male,Female"/></sequence>' +
    '<sequence name="Age"><gen type="number" value="1..9" if="Sex == Male"/></sequence>' +
    '</env><block><line><data>😀 ${{Sex}} ${{Age}}</data></line></block></tdc>';

  it.each([
    ['Sex', 'already declared on line 1'],
    ['Male', 'already written on line 1'],
    ['_count', 'reserved for the built-ins'],
    ['the}}age', 'would not be read as that name'],
    ['', 'would not be read as that name'],
    ['A"B', 'would not be read as that name'],
  ])('Age → %j', (newName, why) => {
    expect(() => renameIn(CONFIG, 'name="Age"', newName)).toThrow(RenameRefused);
    expect(() => renameIn(CONFIG, 'name="Age"', newName)).toThrow(why);
  });

  it('while the file does not parse', () => {
    const torn = CONFIG.replace('</line>', '');
    expect(() => renameIn(torn, 'name="Age"', 'Years')).toThrow('does not parse');
  });

  it('counts an emoji before the name as the two units an editor counts', () => {
    expect(renameIn(CONFIG, 'name="Age"', 'Years')).toContain('😀 ${{Sex}} ${{Years}}');
  });
});

describe('the caret on a value after a name', () => {
  const SRC =
    '<sequence name="Sex"><gen type="text" value="Male"/></sequence>\n' +
    '<sequence name="Age" parent="Sex.Ma|le"><gen type="number" value="1..9"/></sequence>';

  it('leads to the name it belongs to, and is not renamed as if it were that name', () => {
    const { text, position } = locate(SRC);
    expect(sliceRange(text, computeDefinition(text, position)!)).toBe('Sex');
    expect(computeRenameTarget(text, position)).toBeNull();
    expect(computeRename(text, position, 'Man')).toEqual([]);
  });
});
