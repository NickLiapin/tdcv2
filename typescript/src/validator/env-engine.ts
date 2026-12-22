/**
 * `<env engine=>` and `<env mode=>`: the words the run knows, asked before the run.
 *
 * Both used to be read by the run alone, so `engine="4"` and `mode="fast"` were valid configs that
 * stopped with a sentence carrying no code and no line. The run keeps its own check, for callers
 * who render without validating.
 */

import { type Diagnostic, attrValueRange } from '../errors/index.js';
import type { AttrContext } from '../generated/TDCParser.js';
import { extractAttrs } from '../processor/walk.js';

const ENGINES: readonly string[] = ['1', '2', '3'];
const MODES: readonly string[] = ['memory', 'disk', 'sequential', 'stream'];

/** TDC338 for a word neither attribute knows, and for two attributes that contradict each other. */
export function checkEnvEngine(attrs: readonly AttrContext[], diagnostics: Diagnostic[]): void {
  const map = extractAttrs(attrs);
  const engine = map['engine'] ?? '';
  const mode = map['mode'] ?? '';
  const complain = (name: string, message: string, hint: string): void => {
    const attr = attrs.find((a) => a._attrName?.text === name);
    if (!attr) return;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(attr),
      message,
      hint,
      code: 'TDC338',
    });
  };

  // Blank is the same as not written, to the run as well.
  if (mode !== '' && !MODES.includes(mode)) {
    complain(
      'mode',
      `invalid mode "${mode}" — expected "memory", "disk" or "sequential"`,
      'disk is the default and picks an engine from the config. memory holds the whole run at ' +
        'once; sequential computes rows strictly in order, which is what prev() needs.',
    );
  }
  if (engine === '') return;
  if (!ENGINES.includes(engine)) {
    complain(
      'engine',
      `invalid engine "${engine}" — expected "1" (in-memory), "2" (streaming), or "3" (exact-on-disk)`,
      'Leave engine= out and the run picks one from the config.',
    );
  } else if (mode === 'sequential' && engine !== '1') {
    complain(
      'engine',
      `engine="${engine}" contradicts mode="sequential"`,
      'Rows must be computed in order, and only engine 1 does that. Drop one of the two.',
    );
  }
}

/** Does `<env>` name the in-memory engine? `engine=` is read before `mode=`, as the run reads it. */
export function asksForMemory(env: Readonly<Record<string, string | undefined>>): boolean {
  const engine = env['engine'] ?? '';
  if (engine !== '') return engine === '1';
  return env['mode'] === 'memory' || env['mode'] === 'sequential';
}
