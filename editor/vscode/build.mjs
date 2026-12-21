/**
 * Put together everything the extension ships, from the one place each piece lives.
 *
 *   out/extension.js            the extension itself, one file
 *   server/dist/lsp/server.mjs  the language server, one file
 *   server/data/packs/          the starter packs, the same set the npm package carries
 *   *.json, icon.png, LICENSE   copies: VS Code reads nothing outside the extension folder
 *
 * The server keeps the npm package's layout (`dist/lsp` beside `data/packs`) because that
 * is where it looks for its packs.
 *
 * `typescript/` has to be built first (`npm run build` there): the server is bundled from
 * its compiled output, so the extension carries exactly what the npm package does.
 */
import { copyFileSync, cpSync, existsSync, rmSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

import { build } from "esbuild";

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, "..", "..");
const compiled = join(root, "typescript", "dist", "lsp", "server-impl.js");

if (!existsSync(compiled)) {
  console.error(`No compiled server at ${compiled}.\nRun "npm run build" in typescript/ first.`);
  process.exit(1);
}

for (const file of ["tdc.tmLanguage.json", "language-configuration.json"]) {
  copyFileSync(join(here, "..", file), join(here, file));
}
copyFileSync(join(root, "webdoc", "static", "img", "logo.png"), join(here, "icon.png"));
copyFileSync(join(root, "LICENSE"), join(here, "LICENSE"));

const shared = { bundle: true, platform: "node", target: "node22", logLevel: "warning" };

rmSync(join(here, "out"), { recursive: true, force: true });
await build({
  ...shared,
  entryPoints: [join(here, "src", "extension.ts")],
  outfile: join(here, "out", "extension.js"),
  format: "cjs",
  external: ["vscode"],
});

rmSync(join(here, "server"), { recursive: true, force: true });
await build({
  ...shared,
  entryPoints: [compiled],
  outfile: join(here, "server", "dist", "lsp", "server.mjs"),
  format: "esm",
  // The protocol packages are CommonJS and call `require` for Node's own modules, which an
  // ES module does not have.
  banner: {
    js: 'import { createRequire as __createRequire } from "node:module"; const require = __createRequire(import.meta.url);',
  },
});

for (const set of ["common", "en", join("countries", "usa")]) {
  cpSync(join(root, "data", "packs", set), join(here, "server", "data", "packs", set), {
    recursive: true,
  });
}
console.log("Built out/extension.js and server/");
