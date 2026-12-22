/**
 * TDC language server — thin LSP protocol adapter.
 *
 * All real logic lives in the pure brains — `diagnostics.ts`, `completion.ts`,
 * `navigation.ts`, and `document-scope.ts` for where the files and the packs of
 * a document are. This file only wires the Language Server
 * Protocol: it syncs open documents, runs the brains on every change, and maps
 * their answers into protocol shapes. Because it is pure I/O glue — exercised
 * end to end by real editors, not unit tests — it is excluded from coverage.
 *
 * That exclusion used to name `server.ts`, the 34-line loader beside this file,
 * and so never covered the glue it was written for; and three things that are
 * NOT glue had stayed here behind it — reading a folder URI, deciding when the
 * packs are stale, and turning a registry into what the editor answers from.
 * They live in `pack-roots.ts` and `document-scope.ts`, where they are measured.
 *
 * Loaded by `server.ts` (the `tdcv2-lsp` bin), which dynamically imports this
 * module so a missing optional LSP dependency becomes a friendly message
 * rather than a raw ERR_MODULE_NOT_FOUND. The `vscode-languageserver*` imports
 * below are OPTIONAL peer dependencies — not installed by a plain
 * `npm install tdcv2`; only needed to actually run the LSP.
 */

import { TextDocument } from 'vscode-languageserver-textdocument';
import {
  type CompletionItem as ProtocolCompletionItem,
  type CompletionParams,
  createConnection,
  type DefinitionParams,
  type Diagnostic as ProtocolDiagnostic,
  type DocumentFormattingParams,
  type Hover as ProtocolHover,
  type HoverParams,
  type InitializeParams,
  type InitializeResult,
  type Location,
  LSPErrorCodes,
  MarkupKind,
  ProposedFeatures,
  type PrepareRenameParams,
  type Range as ProtocolRange,
  type ReferenceParams,
  type RenameParams,
  ResponseError,
  type TextDocumentChangeEvent,
  TextDocuments,
  TextDocumentSyncKind,
  type TextEdit as ProtocolTextEdit,
  type WorkspaceEdit,
} from 'vscode-languageserver/node.js';

import { formatTdc } from '../formatter/format.js';

import { computeCompletions } from './completion.js';
import { computeDiagnostics } from './diagnostics.js';
import { type DocumentScope, PackScans, scopeOf } from './document-scope.js';
import {
  computeDefinition,
  computeHover,
  computeReferences,
  computeRename,
  computeRenameTarget,
  RenameRefused,
} from './navigation.js';

const connection = createConnection(ProposedFeatures.all);
const documents = new TextDocuments(TextDocument);

const packs = new PackScans();
let workspaceFolders: InitializeParams['workspaceFolders'];

const scope = (uri: string): DocumentScope => scopeOf(uri, workspaceFolders ?? undefined);

connection.onInitialize((params: InitializeParams): InitializeResult => {
  workspaceFolders = params.workspaceFolders;
  return {
    capabilities: {
      textDocumentSync: TextDocumentSyncKind.Incremental,
      completionProvider: { triggerCharacters: ['<', ' ', '"', '.'] },
      hoverProvider: true,
      definitionProvider: true,
      referencesProvider: true,
      renameProvider: { prepareProvider: true },
      documentFormattingProvider: true,
    },
  };
});

connection.onDocumentFormatting((params: DocumentFormattingParams): ProtocolTextEdit[] => {
  const doc = documents.get(params.textDocument.uri);
  if (!doc) return [];
  const text = doc.getText();
  const formatted = formatTdc(text);
  // formatTdc returns the source unchanged on a syntax error → no edit.
  if (formatted === text) return [];
  return [
    {
      range: { start: { line: 0, character: 0 }, end: doc.positionAt(text.length) },
      newText: formatted,
    },
  ];
});

connection.onCompletion((params: CompletionParams): ProtocolCompletionItem[] => {
  const doc = documents.get(params.textDocument.uri);
  if (!doc) return [];
  const packAddresses = packs.infosFor(scope(doc.uri).packRoots);
  return computeCompletions(doc.getText(), params.position, { packAddresses }).map((c) => ({
    label: c.label,
    ...(c.kind !== undefined ? { kind: c.kind } : {}),
    ...(c.detail !== undefined ? { detail: c.detail } : {}),
    ...(c.insertText !== undefined ? { insertText: c.insertText } : {}),
  }));
});

function publish(doc: TextDocument): void {
  const { dataSources, packRoots, defaultLocale } = scope(doc.uri);
  const diagnostics: ProtocolDiagnostic[] = computeDiagnostics(doc.getText(), {
    dataSources,
    packs: packs.registryFor(packRoots),
    defaultLocale,
  }).map((d) => ({
    range: d.range,
    severity: d.severity,
    message: d.message,
    source: d.source,
    ...(d.code !== undefined ? { code: d.code } : {}),
  }));
  void connection.sendDiagnostics({ uri: doc.uri, diagnostics });
}

connection.onHover((params: HoverParams): ProtocolHover | null => {
  const doc = documents.get(params.textDocument.uri);
  if (!doc) return null;
  const hover = computeHover(doc.getText(), params.position);
  return hover
    ? { contents: { kind: MarkupKind.Markdown, value: hover.contents }, range: hover.range }
    : null;
});

connection.onDefinition((params: DefinitionParams): Location | null => {
  const doc = documents.get(params.textDocument.uri);
  if (!doc) return null;
  const range = computeDefinition(doc.getText(), params.position);
  return range ? { uri: params.textDocument.uri, range } : null;
});

connection.onReferences((params: ReferenceParams): Location[] => {
  const doc = documents.get(params.textDocument.uri);
  if (!doc) return [];
  return computeReferences(doc.getText(), params.position).map((range) => ({
    uri: params.textDocument.uri,
    range,
  }));
});

connection.onPrepareRename((params: PrepareRenameParams): ProtocolRange | null => {
  const doc = documents.get(params.textDocument.uri);
  return doc ? computeRenameTarget(doc.getText(), params.position) : null;
});

connection.onRenameRequest((params: RenameParams): WorkspaceEdit | null | ResponseError => {
  const doc = documents.get(params.textDocument.uri);
  if (!doc) return null;
  try {
    const edits = computeRename(doc.getText(), params.position, params.newName);
    return edits.length > 0 ? { changes: { [params.textDocument.uri]: edits } } : null;
  } catch (err) {
    // The editor shows this message where the new name was typed.
    if (err instanceof RenameRefused) {
      return new ResponseError(LSPErrorCodes.RequestFailed, err.message);
    }
    throw err;
  }
});

documents.onDidChangeContent((event: TextDocumentChangeEvent<TextDocument>) => {
  publish(event.document);
});

documents.listen(connection);
connection.listen();
