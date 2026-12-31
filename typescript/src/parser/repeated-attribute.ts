/**
 * An attribute written twice in one tag.
 *
 * `<gen type="number" value="1..9" value="100..200"/>` read as the last of the two, and nothing said
 * that the first was thrown away. A tag takes each attribute once, so the second is a mistake in the
 * text of the file, wherever the tag stands.
 */

import type { ErrorNode, ParseTreeListener, ParserRuleContext, TerminalNode } from 'antlr4ng';

import {
  AttrContext,
  OpenCloseElementContext,
  SelfClosingElementContext,
  TDCParser,
} from '../generated/TDCParser.js';

import { TAG_RULES } from './error-listener.js';
import type { ParserDiagnostic } from './errors.js';

/** Says so for each attribute whose name an earlier one of the same tag has. */
export class RepeatedAttributeGuard implements ParseTreeListener {
  public constructor(private readonly say: (problem: ParserDiagnostic) => void) {}

  public exitEveryRule(node: ParserRuleContext): void {
    if (!(node instanceof AttrContext)) return;
    const name = node._attrName;
    const tag = node.parent;
    // Recovery can leave the name out; the parser has said what is wrong there.
    if (!name?.text || !tag) return;
    for (const earlier of tag.children) {
      if (earlier === node) return;
      if (!(earlier instanceof AttrContext) || earlier._attrName?.text !== name.text) continue;
      this.say({
        line: name.line,
        column: name.column,
        message: `<${tagName(tag)}> has "${name.text}" already, on line ${String(earlier._attrName.line)}`,
        source: 'parser',
      });
      return;
    }
  }

  public enterEveryRule(_node: ParserRuleContext): void {
    // The name is not read until the rule exits.
  }

  public visitTerminal(_node: TerminalNode): void {
    // Only rule exits matter here.
  }

  public visitErrorNode(_node: ErrorNode): void {
    // Only rule exits matter here.
  }
}

function tagName(tag: ParserRuleContext): string {
  if (tag instanceof OpenCloseElementContext || tag instanceof SelfClosingElementContext) {
    return tag._name?.text ?? '';
  }
  return TAG_RULES[TDCParser.ruleNames[tag.ruleIndex] ?? ''] ?? '';
}
