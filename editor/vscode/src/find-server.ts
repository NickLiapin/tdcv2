/**
 * Which language server to start. Kept apart from `extension.ts` so it can be
 * exercised without a running VS Code.
 *
 *   1. `tdc.server.path`, when somebody has said exactly where it is.
 *   2. The workspace's own `tdcv2`: a project pinned to a version should be
 *      checked by that version, not by whichever one the extension carries.
 *   3. The server that ships inside the extension.
 */
import { existsSync } from "node:fs";
import { createRequire } from "node:module";
import * as path from "node:path";

/** What `build.mjs` puts inside the extension. */
const INCLUDED = path.join("server", "dist", "lsp", "server.mjs");

export function findServerModule(
  // Structural, not VS Code's type: this file must stay importable
  // without the editor, which is the point of it being a file of its own.
  context: { asAbsolutePath(relative: string): string },
  configuredPath: string | undefined,
  workspaceDirs: readonly string[],
): string {
  if (configuredPath !== undefined && configuredPath.length > 0) {
    // Taken as given. Somebody who sets an absolute path means it, and a
    // silent fallback would hide their typo behind a different server.
    return configuredPath;
  }

  const own = path.join("node_modules", "tdcv2", "dist", "lsp", "server.js");
  for (const dir of workspaceDirs) {
    const candidate = path.join(dir, own);
    if (existsSync(candidate) && canStart(candidate)) return candidate;
  }

  return context.asAbsolutePath(INCLUDED);
}

/**
 * Whether a project's own server has what it needs to run. Its protocol
 * packages are optional dependencies of `tdcv2`, so a project that only
 * generates data does not have them, and its server would stop on the first line.
 */
function canStart(server: string): boolean {
  const from = createRequire(server);
  try {
    from.resolve("vscode-languageserver/node.js");
    from.resolve("vscode-languageserver-textdocument");
    return true;
  } catch {
    return false;
  }
}
