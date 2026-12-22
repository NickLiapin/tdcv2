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
 * The server is bundled from the compiled output of `typescript/`, so the extension carries
 * exactly what the npm package does. That output is built here first: this folder's own
 * `npm install` brings neither the compiler for it nor the output, and an old build left in
 * place would ship an old server without a word.
 */
import { spawnSync } from "node:child_process";
import { copyFileSync, cpSync, existsSync, rmSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

import { build } from "esbuild";

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, "..", "..");
const engine = join(root, "typescript");
const compiled = join(engine, "dist", "lsp", "server-impl.js");

/** Run npm in the repository, or stop here with the command to run by hand. */
function npm(args, why) {
  console.log(`${why} (npm ${args.join(" ")} in ${root})`);
  // The npm that runs this script, when one does: on Windows `npm` is a .cmd file, which
  // cannot be started without a shell.
  const own = process.env.npm_execpath;
  const done = own
    ? spawnSync(process.execPath, [own, ...args], { cwd: root, stdio: "inherit" })
    : spawnSync("npm", args, { cwd: root, stdio: "inherit", shell: process.platform === "win32" });
  if (done.status === 0) return;
  console.error(
    `\nThe language server was not built, so there is nothing for the extension to carry.\n` +
      `Correct what npm reported above, then check with:\n` +
      `  cd ${root}\n  npm ci\n  npm run build --workspace=typescript`,
  );
  process.exit(1);
}

/** Whether what compiles `typescript/` is installed: in its own folder or in the repository's. */
function canCompile() {
  try {
    createRequire(join(engine, "package.json")).resolve("antlr4ng");
    return true;
  } catch {
    return false;
  }
}

if (!canCompile()) npm(["ci"], "Installing what the language server is built with");
npm(["run", "build", "--workspace=typescript"], "Building the language server");
if (!existsSync(compiled)) {
  console.error(`typescript/ was built, but there is no language server at ${compiled}.`);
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
