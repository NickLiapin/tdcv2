/**
 * TDC342: the config names the streaming engine, and that engine cannot build one of its columns.
 *
 * `check` named engine 2 for such a config and called it valid, and the run then stopped with the
 * builder's refusal. The columns are BUILT here to answer, not looked up in a list: a list would
 * have to be kept in step with every refusal of the builder, and each one missing from it is a
 * config called valid that does not run. Building costs what it costs the run, which for this
 * engine is nothing that grows with the rows.
 */

import { type Diagnostic, attrValueRange, nodeRange } from '../errors/index.js';
import type { DocumentContext, OpenCloseElementContext } from '../generated/TDCParser.js';
import { type EngineSelection, prepareRender, type RenderOptions } from '../processor/render.js';
import { extractAttrs } from '../processor/walk.js';
import { StreamUnsupportedError } from '../sequence/index.js';

/** The refusal in the run's own words, or undefined when the run will not stop there. */
export function engineRefusal(
  tree: DocumentContext,
  env: OpenCloseElementContext | undefined,
  selection: EngineSelection,
  options: RenderOptions,
): Diagnostic | undefined {
  if (!('forced' in selection) || selection.forced !== 2) return undefined;
  try {
    prepareRender(tree, { ...options, skipEnvUniq: true, buildOnly: true });
    return undefined;
  } catch (err) {
    if (!(err instanceof StreamUnsupportedError)) throw err;
    const attrs = env?.attr() ?? [];
    const by = (extractAttrs(attrs)['engine'] ?? '') === '' ? 'mode' : 'engine';
    const named = attrs.find((a) => a._attrName?.text === by);
    return {
      severity: 'error',
      source: 'validator',
      ...(named ? attrValueRange(named) : nodeRange(env ?? tree)),
      message: err.message,
      hint: `Leave ${by}= out, and the run picks an engine that can build every column.`,
      code: 'TDC342',
    };
  }
}
