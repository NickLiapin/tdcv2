import { parseEngineId } from '../processor/render.js';

import type { TdcOptions } from './tdc.js';

/** The most rows a run can be asked for: what a row count can be in all five implementations. */
const MAX_COUNT = 2_147_483_647;
const MODES: readonly string[] = ['memory', 'disk'];

/**
 * The options as given, or a refusal that names the one that makes no sense.
 *
 * The types say as much, and JavaScript does not read them: `engine: 5` ran on engine 1 without a
 * word, and `count: -1` gave an empty text and a run of -1 rows.
 */
export function checkedOptions(options: TdcOptions): TdcOptions {
  const { count, engine, mode, now } = options;
  if (count !== undefined) {
    if (!Number.isInteger(count) || count < 0) {
      throw new Error(`invalid count "${String(count)}" — expected a non-negative integer`);
    }
    if (count > MAX_COUNT) {
      throw new Error(`invalid count "${String(count)}" — the most is ${String(MAX_COUNT)}`);
    }
  }
  if (mode !== undefined && !MODES.includes(mode)) {
    throw new Error(`invalid mode "${mode}" — expected "memory" or "disk"`);
  }
  if (now !== undefined && !Number.isFinite(now)) {
    throw new Error(`invalid now "${String(now)}" — expected milliseconds since the epoch`);
  }
  return engine === undefined ? options : { ...options, engine: parseEngineId(String(engine)) };
}
