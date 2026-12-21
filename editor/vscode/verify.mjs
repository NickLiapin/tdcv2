/**
 * Prove the packed extension, not the sources: build the .vsix, unpack it in a temporary
 * folder outside the repository, start the server it carries and talk to it the way an
 * editor does.
 *
 * Outside the repository is the point. A server started from a checkout finds the
 * checkout's packs and node_modules, so a .vsix missing either would still look fine here
 * and do nothing for the person who installed it.
 *
 *   node verify.mjs          build, pack, check; the .vsix stays in this folder
 */
import { spawn, spawnSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

import { build } from "esbuild";

const here = dirname(fileURLToPath(import.meta.url));
const manifest = JSON.parse(readFileSync(join(here, "package.json"), "utf8"));
const engine = JSON.parse(readFileSync(join(here, "..", "..", "typescript", "package.json"), "utf8"));
const vsix = join(here, `${manifest.name}-${manifest.version}.vsix`);
const work = mkdtempSync(join(tmpdir(), "tdc-extension-"));

let failures = 0;
function check(what, ok, detail = "") {
  console.log(`  ${ok ? "ok  " : "FAIL"} ${what}${ok || detail === "" ? "" : `\n       ${detail}`}`);
  if (!ok) failures++;
}
function run(command, args, cwd) {
  const r = spawnSync(command, args, { cwd, encoding: "utf8" });
  if (r.status !== 0) {
    console.error(`${command} ${args.join(" ")} failed:\n${r.stdout ?? ""}${r.stderr ?? ""}`);
    process.exit(1);
  }
}

/** Start a server and hand back `ask` (a request) and `heard` (a notification). */
function connect(server, cwd) {
  const child = spawn(process.execPath, [server, "--stdio"], { cwd, stdio: ["pipe", "pipe", "pipe"] });
  let buffer = Buffer.alloc(0);
  let errors = "";
  const seen = [];
  child.stderr.on("data", (d) => (errors += d));
  child.stdout.on("data", (d) => {
    buffer = Buffer.concat([buffer, d]);
    for (;;) {
      const end = buffer.indexOf("\r\n\r\n");
      const length = end < 0 ? null : /Content-Length: (\d+)/i.exec(buffer.subarray(0, end).toString());
      if (!length || buffer.length < end + 4 + Number(length[1])) return;
      const stop = end + 4 + Number(length[1]);
      seen.push(JSON.parse(buffer.subarray(end + 4, stop).toString()));
      buffer = buffer.subarray(stop);
    }
  });
  const send = (message) => {
    const body = JSON.stringify({ jsonrpc: "2.0", ...message });
    child.stdin.write(`Content-Length: ${Buffer.byteLength(body)}\r\n\r\n${body}`);
  };
  const heard = async (matches, what) => {
    for (let waited = 0; waited < 30_000; waited += 20) {
      const found = seen.find(matches);
      if (found) return found;
      if (child.exitCode !== null) break;
      await new Promise((r) => setTimeout(r, 20));
    }
    throw new Error(`no ${what} from the server\n${errors}`);
  };
  let id = 0;
  const ask = (method, params) => {
    const mine = ++id;
    send({ id: mine, method, params });
    return heard((m) => m.id === mine, method);
  };
  return { ask, heard, tell: (method, params) => send({ method, params }), stop: () => child.kill() };
}

try {
  console.log("Packing the extension:");
  rmSync(vsix, { force: true });
  run("npm", ["run", "-s", "package"], here);
  check(`${manifest.name}-${manifest.version}.vsix`, existsSync(vsix));
  check(
    "its version is the engine's",
    manifest.version === engine.version,
    `extension ${manifest.version}, engine ${engine.version}`,
  );
  run("unzip", ["-q", vsix, "-d", work], here);
  const installed = join(work, "extension");
  for (const file of ["out/extension.js", "icon.png", "LICENSE.txt", "tdc.tmLanguage.json", "language-configuration.json"]) {
    check(`carries ${file}`, existsSync(join(installed, file)));
  }

  console.log("The server inside it, started outside the repository:");
  const server = connect(join(installed, "server", "dist", "lsp", "server.mjs"), work);
  try {
    await server.ask("initialize", { processId: null, rootUri: null, capabilities: {}, workspaceFolders: [] });
    server.tell("initialized", {});
    const uri = "file:///sample.tdc";
    const line = '<tdc><env count="1"><sequence name="N"><gen type="template" value="person.lastName"/><gen type="nmber" value="1..5"/></sequence></env></tdc>';
    server.tell("textDocument/didOpen", { textDocument: { uri, languageId: "tdc", version: 1, text: line } });
    const { params } = await server.heard((m) => m.method === "textDocument/publishDiagnostics", "diagnostics");
    check(
      "underlines a misspelt generator type",
      params.diagnostics.some((d) => d.message.includes("nmber")),
      JSON.stringify(params.diagnostics),
    );
    check(
      "knows the starter packs",
      !params.diagnostics.some((d) => d.message.includes("person.lastName")),
      JSON.stringify(params.diagnostics),
    );
    const completed = await server.ask("textDocument/completion", {
      textDocument: { uri },
      position: { line: 0, character: line.indexOf("person.lastName") + "person.".length },
    });
    const items = Array.isArray(completed.result) ? completed.result : (completed.result?.items ?? []);
    check(
      "completes a pack address",
      items.some((i) => i.label.includes("lastName")),
      `${String(items.length)} items`,
    );
  } finally {
    server.stop();
  }

  console.log("Which server it starts:");
  const finder = join(work, "find-server.cjs");
  await build({ entryPoints: [join(here, "src", "find-server.ts")], outfile: finder, bundle: true, platform: "node", format: "cjs" });
  const { findServerModule } = createRequire(import.meta.url)(finder);
  const context = { asAbsolutePath: (p) => join(installed, p) };
  const included = join(installed, "server", "dist", "lsp", "server.mjs");
  const project = join(work, "project");
  const own = join(project, "node_modules", "tdcv2", "dist", "lsp", "server.js");
  mkdirSync(dirname(own), { recursive: true });
  writeFileSync(own, "");
  const pick = (setting, dirs) => findServerModule(context, setting, dirs);
  check("the included one, with no workspace open", pick("", []) === included && existsSync(included));
  check("the included one, when the project's cannot start", pick("", [project]) === included);
  for (const [name, file] of [["vscode-languageserver", "node.js"], ["vscode-languageserver-textdocument", "index.js"]]) {
    mkdirSync(join(project, "node_modules", name), { recursive: true });
    writeFileSync(join(project, "node_modules", name, file), "");
  }
  check("the project's own, when it can", pick("", [project]) === own);
  check("the one named in the settings, over both", pick("/elsewhere/server.js", [project]) === "/elsewhere/server.js");
} finally {
  rmSync(work, { recursive: true, force: true });
}

if (failures > 0) {
  console.error(`\n${String(failures)} check(s) failed.`);
  process.exit(1);
}
console.log("\nThe packed extension works on its own.");
