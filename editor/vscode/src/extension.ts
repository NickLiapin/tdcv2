/**
 * VS Code extension — a thin wrapper that (1) contributes the `.tdc`
 * language + TextMate grammar (declared in package.json, so highlighting
 * works with no code) and (2) launches the language server for diagnostics,
 * autocomplete, hover and navigation.
 *
 * Which server is started is decided in `find-server.ts`.
 */
import { existsSync } from "node:fs";

import { type ExtensionContext, window, workspace } from "vscode";
import {
  LanguageClient,
  type LanguageClientOptions,
  type ServerOptions,
  TransportKind,
} from "vscode-languageclient/node";

import { findServerModule } from "./find-server";

let client: LanguageClient | undefined;

export function activate(context: ExtensionContext): void {
  const configured = workspace.getConfiguration("tdc").get<string>("server.path");
  const dirs = (workspace.workspaceFolders ?? []).map((f) => f.uri.fsPath);
  const serverModule = findServerModule(context, configured, dirs);

  if (!existsSync(serverModule)) {
    void window.showWarningMessage(
      `TDC: there is no language server at ${serverModule}, so only syntax highlighting ` +
        "is on. Correct tdc.server.path, or clear it to use the server included with " +
        "the extension.",
    );
    return;
  }

  const serverOptions: ServerOptions = {
    run: { module: serverModule, transport: TransportKind.stdio },
    debug: { module: serverModule, transport: TransportKind.stdio },
  };
  const clientOptions: LanguageClientOptions = {
    documentSelector: [{ scheme: "file", language: "tdc" }],
  };

  client = new LanguageClient(
    "tdc",
    "TDC Language Server",
    serverOptions,
    clientOptions,
  );
  void client.start();
}

export function deactivate(): Thenable<void> | undefined {
  return client?.stop();
}
