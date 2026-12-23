/**
 * Parameters on a pack address with a column in it — `value="person.${{Gender}}.firstName"`.
 *
 * Which pack a row takes is known only when the row is, so nobody asked whether an attribute means
 * anything there: `decimals="2"` did nothing and said nothing, while on `person.male.firstName` it
 * is refused. The packs such an address CAN name are known now. An attribute that none of them
 * takes is refused in the same words. One that some take and others do not is left alone: the rows
 * that name the first kind get what the config asks for.
 */

import type { Diagnostic } from '../errors/index.js';
import { addressPieces, fits, packsNamed } from '../data-pack/dynamic-address.js';
import type { AttrContext } from '../generated/TDCParser.js';
import { RESERVED_TEMPLATE_ATTRS } from '../sequence/build.js';
import { checkTemplateParams, type PackParamCtx } from './pack-params.js';
import { BUILTIN_TEMPLATE_PARAMS } from './unknown-attrs.js';

export function checkDynamicParams(
  attrs: readonly AttrContext[],
  attrMap: Readonly<Record<string, string>>,
  path: string,
  ctx: PackParamCtx & { readonly packAddresses: readonly string[] },
  diagnostics: Diagnostic[],
): void {
  // Asking a pack for its parameters opens its file, so only for an attribute that has to be one.
  const asked = attrs.map((a) => a._attrName?.text ?? '');
  if (asked.every((name) => name === '' || RESERVED_TEMPLATE_ATTRS.has(name))) return;

  const pieces = addressPieces(path);
  const locale = (attrMap['local'] ?? '').trim() || ctx.locale;
  const packs = packsNamed(ctx.packAddresses, pieces, locale);
  const builtins = [...BUILTIN_TEMPLATE_PARAMS].filter(([name]) => fits(name, pieces));
  if (packs.length === 0) return; // no pack to ask; the run names the address no pack has

  const declared = new Set(builtins.flatMap(([, params]) => [...params]));
  const widths = new Map<string, Set<number | undefined>>();
  for (const address of packs) {
    const params = ctx.packParams?.get(address, locale, ctx.locale);
    if (params === undefined) return; // a pack nobody can read says nothing about its parameters
    const proven = ctx.packParamWidths?.get(address, locale, ctx.locale);
    for (const name of params) {
      declared.add(name);
      widths.set(name, (widths.get(name) ?? new Set()).add(proven?.get(name)));
    }
  }
  // A width is a fact here only when every pack that takes the parameter has the same one.
  const agreed = new Map<string, number>();
  for (const [name, seen] of widths) {
    const [width] = seen;
    if (seen.size === 1 && width !== undefined) agreed.set(name, width);
  }
  const answers = {
    locale: ctx.locale,
    packParams: { get: () => declared },
    packParamWidths: { get: () => agreed },
  };
  checkTemplateParams(attrs, attrMap, path, answers, diagnostics);
}
