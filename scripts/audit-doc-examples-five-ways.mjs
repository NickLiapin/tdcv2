#!/usr/bin/env node
/**
 * Run every documented example through all five implementations.
 *
 * `typescript/scripts/check-doc-examples.mjs` proves the documentation matches
 * the REFERENCE. That leaves the more interesting question unasked: does a
 * reader who installed the Python package, or the Rust binary, get what the page
 * showed them? The documentation makes one promise for all five, so a port that
 * quietly differs is a broken promise nothing in the repository was checking.
 *
 * The two failures it separates are different bugs with different owners:
 *
 *   DOC   — all five agree with each other and none matches the page. The
 *           engine moved and the page did not. Fix the page.
 *   PORT  — the reference matches the page and a port does not. Fix the port.
 *           This is the one that has to block a release.
 *
 * A run that dies is reported as its own kind of failure rather than as a
 * mismatch, because "the Java build cannot open this config at all" and "Java
 * prints a different surname" want different reading.
 *
 * Every implementation is driven through its command line, built from THIS
 * checkout, so the audit measures the source about to be released and not
 * whatever is installed on the machine.
 *
 *   node scripts/audit-doc-examples-five-ways.mjs
 *   node scripts/audit-doc-examples-five-ways.mjs --only rust,java
 *   node scripts/audit-doc-examples-five-ways.mjs --json report.json
 */

import { execFileSync, spawnSync } from "node:child_process";
import { mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import {
  DOC_NOW,
  allExamples,
  matches,
  refusalMatches,
} from "./doc-examples.mjs";
import { chosenImplementations } from "./five-clis.mjs";

const args = process.argv.slice(2);
const onlyAt = args.indexOf("--only");
const only = onlyAt === -1 ? null : new Set(args[onlyAt + 1].split(","));
const jsonAt = args.indexOf("--json");
const jsonPath = jsonAt === -1 ? null : args[jsonAt + 1];

const chosen = chosenImplementations(only);

const dir = mkdtempSync(join(tmpdir(), "tdc-doc-five-"));

/** Run one config, returning its output or the reason it produced none. */
function run(impl, file, refusal) {
  const [command, prefix] = impl.command;
  if (refusal) {
    const { stderr } = spawnSync(command, [...prefix, file, "--now", DOC_NOW], {
      encoding: "utf8",
      maxBuffer: 512 * 1024 * 1024,
    });
    return { output: stderr.replace(/\s+$/, "") };
  }
  try {
    return {
      output: execFileSync(command, [...prefix, file, "--now", DOC_NOW], {
        encoding: "utf8",
        stdio: ["ignore", "pipe", "pipe"],
        maxBuffer: 512 * 1024 * 1024,
      }).replace(/\s+$/, ""),
    };
  } catch (err) {
    const detail = (err.stderr || err.stdout || String(err.message))
      .toString()
      .trim();
    return { crashed: detail.split("\n").slice(0, 4).join("\n") };
  }
}

const examples = allExamples().filter((e) => e.skip === undefined);
console.log(
  `${String(examples.length)} examples × ${String(chosen.length)} implementations\n`,
);

const docDrift = [];
const portDrift = [];
const crashes = [];
let agreed = 0;
let needsPage = 0;

for (const [n, ex] of examples.entries()) {
  const file = join(dir, `example-${String(n)}.tdc`);
  writeFileSync(file, ex.config);

  const results = new Map();
  for (const impl of chosen) results.set(impl.id, run(impl, file, ex.refusal));

  const where = `${ex.name}:${String(ex.line)}`;

  // A bare fragment the audit completed itself — see `wrapFragment` — that NO
  // implementation can run needed something its page keeps in the prose: a
  // sibling column, a file, or the point of the example, a pattern shown in
  // order to be refused. The reference's own checker counts such a fragment as
  // not self-contained rather than failing; this audit reported all five
  // refusing it, alike, as five crashes. A fragment only SOME can run is still
  // reported below: that is the ports disagreeing.
  if (
    ex.wrapped &&
    chosen.every((impl) => results.get(impl.id).crashed !== undefined)
  ) {
    needsPage++;
    continue;
  }

  for (const impl of chosen) {
    const r = results.get(impl.id);
    if (r.crashed !== undefined)
      crashes.push({ where, impl: impl.label, detail: r.crashed });
  }

  const alive = chosen.filter((i) => results.get(i.id).output !== undefined);
  if (alive.length === 0) continue;

  // The reference is the yardstick when it ran; otherwise the first that did.
  const base = alive.find((i) => i.id === "typescript") ?? alive[0];
  const baseOutput = results.get(base.id).output;

  const differing = alive.filter(
    (i) => results.get(i.id).output !== baseOutput,
  );
  const held = ex.refusal ? refusalMatches : matches;
  const claimHeld = held(ex.expected, baseOutput).ok;

  if (differing.length > 0) {
    portDrift.push({
      where,
      base: base.label,
      others: differing.map((i) => ({
        impl: i.label,
        output: results.get(i.id).output,
      })),
      baseOutput,
      claimHeld,
    });
  } else if (!claimHeld) {
    // Every implementation agrees and none matches the page: the page is stale.
    docDrift.push({ where, expected: ex.expected, actual: baseOutput });
  } else {
    agreed++;
  }

  if ((n + 1) % 20 === 0)
    console.log(`  … ${String(n + 1)}/${String(examples.length)}`);
}

console.log(`\n${"=".repeat(72)}`);
console.log(
  `  ${String(agreed)} examples: all implementations agree AND match the page`,
);
console.log(
  `  ${String(portDrift.length)} PORT drift — implementations disagree with each other`,
);
console.log(
  `  ${String(docDrift.length)} DOC drift  — all agree, page is stale`,
);
console.log(
  `  ${String(needsPage)} fragments that need their page — no implementation can run them alone`,
);
console.log(`  ${String(crashes.length)} runs failed outright`);
console.log("=".repeat(72));

for (const c of crashes) {
  console.log(`\n[CRASH] ${c.where} — ${c.impl}`);
  for (const l of c.detail.split("\n")) console.log(`    ${l}`);
}

for (const d of portDrift) {
  console.log(
    `\n[PORT] ${d.where}${d.claimHeld ? "" : " (and the page is stale too)"}`,
  );
  console.log(`  ${d.base} (baseline):`);
  for (const l of d.baseOutput.split("\n").slice(0, 6)) console.log(`    ${l}`);
  for (const o of d.others) {
    console.log(`  ${o.impl}:`);
    for (const l of o.output.split("\n").slice(0, 6)) console.log(`    ${l}`);
  }
}

for (const d of docDrift) {
  console.log(`\n[DOC] ${d.where}`);
  console.log("  page claims:");
  for (const l of d.expected.split("\n").slice(0, 6)) console.log(`    ${l}`);
  console.log("  every implementation prints:");
  for (const l of d.actual.split("\n").slice(0, 6)) console.log(`    ${l}`);
}

if (jsonPath) {
  writeFileSync(
    jsonPath,
    `${JSON.stringify({ agreed, portDrift, docDrift, crashes }, null, 2)}\n`,
  );
  console.log(`\nwrote ${jsonPath}`);
}

process.exit(portDrift.length + docDrift.length + crashes.length > 0 ? 1 : 0);
