/**
 * A pack body held to the rules of a config.
 *
 * A body is read by the same engine as the `<env>` of a config, and a mistake in it costs the same:
 * `lenght="4"` was dropped without a word, and `value="9..x"` stopped the run with a message that
 * did not say which file to open. So the body is checked as the config it would be.
 */

import { parse } from '../parser/index.js';
import { isDynamicTemplateValue } from '../validator/known.js';
import { validate } from '../validator/validate.js';

import type { PackEntry, PackRegistry } from './load.js';
import { generatorPacks, packParameterNames, packParameterWidths } from './load.js';
import { resolvePackAddress } from './locales.js';

/** A body is not a whole config, and these say only that. */
const NOT_ABOUT_A_BODY: ReadonlySet<string> = new Set([
  '<data> is not allowed directly inside <env>',
  'unknown child of <env>: "<valid>"',
]);

/** What a pack draws from is followed by `reach.ts`, which names the chain of packs. */
const ABOUT_ANOTHER_PACK: ReadonlySet<string> = new Set(['TDC071', 'TDC170', 'TDC217']);

/** The first thing a config with this body in it would be refused for. */
export function bodyFault(
  packs: PackRegistry,
  entry: PackEntry,
  locale: string,
): string | undefined {
  const { generator: body, bodyText: text } = entry;
  if (body === undefined || text === undefined) return undefined;
  const config =
    body.kind === 'single'
      ? `<env count="1"><sequence name="value">${text}</sequence></env>${block('')}`
      : `<env count="1" inject=${quoted(body.inject)}>${text}</env>${block(body.output)}`;
  const { diagnostics } = validate(parse(`<tdc>${config}</tdc>`).tree, {
    locale,
    packAddresses: addressesDrawn(packs, entry, locale),
    packParams: packParameterNames(packs),
    packParamWidths: packParameterWidths(packs),
    packGenerators: generatorPacks(packs),
  });
  const first = diagnostics
    .filter(
      (d) =>
        d.severity === 'error' &&
        !ABOUT_ANOTHER_PACK.has(d.code ?? '') &&
        !NOT_ABOUT_A_BODY.has(d.message),
    )
    .sort((a, b) => a.line - b.line || a.column - b.column)[0];
  if (first === undefined) return undefined;
  const near = first.suggestion === undefined ? '' : `: ${first.suggestion}`;
  return `generator "${entry.address}" (${entry.sourceFile}): ${first.message}${near}`;
}

const block = (output: string): string => `<block><line><data>${output}</data></line></block>`;

const quoted = (text: string): string => (text.includes('"') ? `'${text}'` : `"${text}"`);

/** The addresses the body needs to be known, and not the tens of thousands there are. */
function addressesDrawn(packs: PackRegistry, entry: PackEntry, locale: string): readonly string[] {
  const draws = entry.draws ?? [];
  if (draws.some((draw) => isDynamicTemplateValue(draw.address))) return [...packs.keys()];
  return draws
    .map((draw) => resolvePackAddress(draw.address, (draw.local ?? '').trim() || locale, packs))
    .filter((address) => packs.has(address));
}
