/**
 * How a shared fixture is RUN — one definition, for the scripts and the suite alike.
 *
 * Three harnesses used to own a private copy of this: the cases script, the engines script and
 * the diagnostics script each spelled out how to turn a case into an answer. That was tolerable
 * while they were the only callers. They are not any more — the suite runs the same fixtures now
 * — and four copies of "render a case exactly as every implementation must" is four chances to
 * drift, on the one function whose whole job is that nothing drifts.
 *
 * Nothing here writes or verifies. The scripts still own `--update` and the reporting, because
 * writing `expected` is the reference's privilege and should stay in one obvious place.
 */

import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import {
  bundledPacks,
  generatorPacks,
  packParameterNames,
  packParameterWidths,
} from '../src/data-pack/load.js';
import { TDC, type TdcOptions } from '../src/index.js';
import { parse } from '../src/parser/index.js';
import { validate } from '../src/validator/index.js';

const here = dirname(fileURLToPath(import.meta.url));

export const SHARED_DIR = resolve(here, '..', '..', 'fixtures', 'cross-language');
export const CASES_DIR = join(SHARED_DIR, 'cases');
export const DIAGNOSTICS_DIR = join(SHARED_DIR, 'diagnostics');

/** The engines the fixture covers. Engine 1 is already covered by the cases' own `expected`. */
export const ENGINES = [2, 3] as const satisfies readonly NonNullable<TdcOptions['engine']>[];

/**
 * Configs whose engines arrange a `<uniq>` group differently, both correctly — named, not
 * inferred, so a new difference cannot hide among them. The in-memory engine settles the group
 * over the whole table; the disk engines repair only the rows that need it. Every column keeps
 * the multiset it was dealt and every tuple stays distinct either way. `engines.json` pins the
 * first three line for line; the last two are invisible there because their default engine is
 * 2, so engine 1 is never asked.
 *
 * Since every share is dealt from a deck, no exact share layout differs between the engines any
 * more, so nothing but a uniq group belongs here. A uniq member is dealt over its whole
 * population on every engine, so the columns agree; only the arrangement may not.
 */
export const ARRANGED_DIFFERENTLY: ReadonlySet<string> = new Set([
  'uniq-distinct/a-uniq-group-a-switch-cuts-into-blocks',
  'uniq-distinct/the-block-order-is-the-order-the-subjects-appear',
  'uniq-distinct/a-switched-mix-inside-a-uniq-group',
  'uniq-distinct/a-plain-pack-is-laid-out-not-picked',
  'uniq-distinct/a-parent-child-in-a-uniq-group-keeps-to-its-rows',
  'uniq-distinct/a-group-with-a-blank-member-takes-a-value-from-the-other-rows',
  'list-columns/a-list-in-a-uniq-group',
  'draws/a-switch-in-uniq-on-a-column-with-blanks',
  'draws/a-pack-address-from-a-column-in-uniq',
  'draws/uniq-group-under-a-condition-on-a-counter',
  'draws/uniq-group-under-a-condition-on-a-member',
  'draws/uniq-group-dealt-over-six-subjects',
  'draws/a-case-that-reads-its-row-in-uniq',
  'draws/uniq-group-around-a-column-that-hardly-repeats',
  'draws/uniq-group-keeps-a-number-on-the-row-it-was-drawn-around',
  'group-rows/a-uniq-member-under-a-fellow-member-memory',
  'group-rows/a-uniq-member-under-a-fellow-member-disk',
  'group-rows/a-bare-parent-over-an-empty-uniq-member-memory',
  'group-rows/a-bare-parent-over-an-empty-uniq-member-disk',
  'uniq-distinct/a-blank-from-parent-counts-in-a-uniq-group',
  'uniq-distinct/a-blank-from-a-switch-counts-in-a-uniq-group',
  'uniq-distinct/a-blank-from-if-on-a-fellow-counts-in-a-uniq-group',
]);

/** One case, as much of it as running the case needs. */
export interface FixtureCase {
  readonly name: string;
  readonly config: string;
  readonly expected?: readonly string[];
  readonly seed?: string;
  readonly count?: number;
  readonly locale?: string;
  readonly now?: string;
  readonly dataPath?: string;
}

export interface FixtureFile {
  readonly file: string;
  readonly doc: { readonly cases: readonly FixtureCase[] };
}

/** Every `*.json` in a fixture folder, sorted, as `{ file, doc }`. */
export function readFixtureFiles(dir: string): FixtureFile[] {
  return readdirSync(dir)
    .filter((f) => f.endsWith('.json'))
    .sort()
    .map((file) => ({
      file,
      doc: JSON.parse(readFileSync(join(dir, file), 'utf8')) as { cases: FixtureCase[] },
    }));
}

/**
 * Render one case exactly as every implementation must.
 *
 * `engine` is left out for the in-memory answer the case's own `expected` holds; the engines
 * fixture passes 2 and 3.
 */
/**
 * Render one case exactly as every implementation must.
 *
 * `engine` is left out for the in-memory answer the case's own `expected` holds; the engines
 * fixture passes 2 and 3.
 */
export function renderCase(testCase: FixtureCase, engine?: TdcOptions['engine']): string {
  return caseTdc(testCase, engine).toString();
}

/** The case as the library runs it, for a question other than what it prints. */
export function caseTdc(testCase: FixtureCase, engine?: TdcOptions['engine']): TDC {
  return new TDC({
    configString: testCase.config,
    ...(engine === undefined ? {} : { engine }),
    ...(testCase.seed === undefined ? {} : { seed: testCase.seed }),
    ...(testCase.count === undefined ? {} : { count: testCase.count }),
    ...(testCase.locale === undefined ? {} : { locale: testCase.locale }),
    // A case that reads the clock has to pin it, or it passes today and fails tomorrow.
    ...(testCase.now === undefined ? {} : { now: Date.parse(testCase.now) }),
    // A case that reads a FILE names the folder its samples live in, relative to the cases
    // directory. Every implementation resolves it the same way.
    ...(testCase.dataPath === undefined ? {} : { dataPaths: [join(CASES_DIR, testCase.dataPath)] }),
  });
}

/**
 * Text to the `expected` array. The output always ends in a newline, so the final empty piece
 * of the split is dropped rather than stored as a blank line.
 */
export function toLines(text: string): string[] {
  const parts = text.split('\n');
  if (parts.length > 0 && parts[parts.length - 1] === '') parts.pop();
  return parts;
}

export function fromLines(lines: readonly string[]): string {
  return lines.length === 0 ? '' : `${lines.join('\n')}\n`;
}

// The bundled packs, exactly as the CLI and every port's harness supply them. Without them the
// reference cannot tell "this locale does not ship that path" (TDC217) from "no such path
// anywhere" (TDC071), and would record the wrong code for the other four to match.
const PACKS = bundledPacks();
const PACK_ADDRESSES = [...PACKS.keys()];
const PACK_PARAMS = packParameterNames(PACKS);
const PACK_PARAM_WIDTHS = packParameterWidths(PACKS);
const PACK_GENERATORS = generatorPacks(PACKS);

/**
 * Parse and validate, returning `severity code line:column` per diagnostic, in report order.
 *
 * A parse error stops the run: there is no tree to validate, and the parser's own complaint is
 * the only honest thing to report.
 */
/** What a diagnostic SAYS, beside where it points: the text every implementation prints. */
export interface DiagnosticText {
  readonly code: string;
  readonly message: string;
  readonly hint?: string;
  readonly suggestion?: string;
}

/**
 * The words of each diagnostic a config produces, in order — the second half of the contract.
 *
 * A parser diagnostic is left out: its words come from the parser runtime each language links,
 * and no two runtimes word a syntax error alike. A case's data folder is written `{data}` and
 * the working directory `{cwd}`, so the text does not depend on where the repository sits.
 */
export function diagnoseCaseText(source: string, dataPath?: string): DiagnosticText[] {
  const parsed = parse(source);
  if (parsed.diagnostics.length > 0) return [];
  const baseDir = dataPath ? join(DIAGNOSTICS_DIR, dataPath) : undefined;
  // Paths are written as placeholders: the data folder `{data}`, the working directory `{cwd}`.
  const plain = (text: string): string => {
    const t = baseDir ? text.split(baseDir).join('{data}') : text;
    return t.split(process.cwd()).join('{cwd}');
  };
  return validate(parsed.tree, {
    packAddresses: PACK_ADDRESSES,
    packParams: PACK_PARAMS,
    packParamWidths: PACK_PARAM_WIDTHS,
    packGenerators: PACK_GENERATORS,
    ...(baseDir ? { dataSources: { baseDir } } : {}),
  }).diagnostics.map((d) => ({
    code: d.code ?? '?',
    message: plain(d.message),
    ...(d.hint !== undefined ? { hint: plain(d.hint) } : {}),
    ...(d.suggestion !== undefined ? { suggestion: plain(d.suggestion) } : {}),
  }));
}

export function diagnoseCase(source: string, dataPath?: string): string[] {
  const parsed = parse(source);
  if (parsed.diagnostics.length > 0) {
    // A parser diagnostic carries no severity of its own — refusing to parse is never advisory,
    // so every consumer (the CLI renderer, the LSP) states `error` for it, and so does this.
    // Without that the reference would record `undefined` where the four ports record `error`.
    // `PARSE`, flatly: a ParserDiagnostic carries no code, and the `?? 'PARSE'` this used to
    // be written as could never take its left branch — typing the module is what showed that.
    // Nine cases in the fixtures expect exactly this, so the behaviour is unchanged.
    return parsed.diagnostics.map((d) => `error PARSE ${String(d.line)}:${String(d.column)}`);
  }
  return validate(parsed.tree, {
    packAddresses: PACK_ADDRESSES,
    packParams: PACK_PARAMS,
    packParamWidths: PACK_PARAM_WIDTHS,
    packGenerators: PACK_GENERATORS,
    // A case may need a real file on disk — TDC062 is about a CSV column that is not in the
    // header, and there is no way to say that without a header to be absent from.
    ...(dataPath ? { dataSources: { baseDir: join(DIAGNOSTICS_DIR, dataPath) } } : {}),
  }).diagnostics.map((d) => `${d.severity} ${d.code ?? '?'} ${String(d.line)}:${String(d.column)}`);
}
