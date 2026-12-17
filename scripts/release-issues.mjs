#!/usr/bin/env node
/**
 * The issues a release fixed, and the note on each one that the fix can now be installed.
 *
 * How issues and releases meet here:
 *   - A fix lands on main with `Fixes #N` in its commit message, and GitHub closes the issue
 *     right then. The fix is real from that moment; anyone can build main.
 *   - The What's new entry of the release that ships it names the issue as `#N`, so the
 *     release page links to it. `release.mjs` refuses the tag while one is missing.
 *   - After the registries accept the tag, the publish workflow comments "Released in vX.Y.Z"
 *     on every such issue, so whoever is subscribed learns it is installable now. Saying
 *     that after the fact promises nothing; an issue never carries a version before it.
 *
 * The list is read from the commit messages between the previous tag and this one, with
 * GitHub's own closing keywords, so an issue is on it exactly when GitHub closed it from
 * one of those commits.
 *
 *   node scripts/release-issues.mjs v0.6.1             list what v0.6.1 fixed
 *   node scripts/release-issues.mjs v0.6.1 --comment   and comment on each (needs gh)
 */

import { execFileSync } from "node:child_process";
import { dirname, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const REPO = process.env.GITHUB_REPOSITORY || "NickLiapin/tdcv2";

const CLOSING =
  /\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\b:?\s+(?:#|https:\/\/github\.com\/NickLiapin\/tdcv2\/issues\/)(\d+)\b/gi;

/** Issue numbers closed by these commit messages, ascending, each once. */
export function fixedIssues(messages) {
  const found = new Set();
  for (const message of messages) {
    for (const m of message.matchAll(CLOSING)) found.add(Number(m[1]));
  }
  return [...found].sort((a, b) => a - b);
}

/** Whether a What's new entry names issue `n` as `#n` (and not as the start of `#n0`). */
export function entryMentions(entry, n) {
  return new RegExp(`#${String(n)}(?!\\d)`).test(entry);
}

function git(...args) {
  return execFileSync("git", args, { cwd: ROOT, encoding: "utf8" }).trim();
}

/** Issues closed by the commits after `from` up to and including `to`. */
export function issuesFixedBetween(from, to) {
  const log = git("log", "--format=%B%x00", `${from}..${to}`);
  return fixedIssues(log.split("\0"));
}

function gh(...args) {
  return execFileSync("gh", args, { cwd: ROOT, encoding: "utf8" }).trim();
}

export function commentOn(issues, tag) {
  const page = `https://github.com/${REPO}/releases/tag/${tag}`;
  for (const n of issues) {
    const issue = JSON.parse(gh("api", `repos/${REPO}/issues/${String(n)}`));
    if (issue.pull_request) {
      console.log(`  skip  #${String(n)} is a pull request`);
      continue;
    }
    if (issue.state !== "closed") {
      console.log(
        `  skip  #${String(n)} is open; a release note would mislead`,
      );
      continue;
    }
    const comments = JSON.parse(
      gh(
        "api",
        "--paginate",
        "--slurp",
        `repos/${REPO}/issues/${String(n)}/comments`,
      ),
    ).flat();
    if (comments.some((c) => c.body.includes(page))) {
      console.log(`  ok    #${String(n)} already says so`);
      continue;
    }
    gh(
      "api",
      "-X",
      "POST",
      `repos/${REPO}/issues/${String(n)}/comments`,
      "-f",
      `body=Released in [${tag}](${page}).`,
    );
    console.log(`  ok    #${String(n)} commented`);
  }
}

if (
  process.argv[1] &&
  import.meta.url === pathToFileURL(process.argv[1]).href
) {
  const tag = process.argv[2];
  if (!tag || !/^v\d+\.\d+\.\d+$/.test(tag)) {
    console.error("usage: node scripts/release-issues.mjs vX.Y.Z [--comment]");
    process.exit(2);
  }
  const previous = git(
    "describe",
    "--tags",
    "--abbrev=0",
    "--match",
    "v*",
    `${tag}^`,
  );
  const issues = issuesFixedBetween(previous, tag);
  console.log(
    issues.length === 0
      ? `${tag} closes no issue (since ${previous})`
      : `${tag} closes ${issues.map((n) => `#${String(n)}`).join(", ")} (since ${previous})`,
  );
  if (process.argv.includes("--comment")) commentOn(issues, tag);
}
