#!/usr/bin/env node
/**
 * The GitHub release notes for one version, printed to stdout.
 *
 *   node scripts/release-notes.mjs [version]     # default: typescript/package.json
 *
 * The text is the version's entry on the docs site's "What's new" page, in English, so it is
 * written once and read in two places. The page's links are relative to the docs folder;
 * here they become absolute links to the published site, and a link to the version's
 * section of the full changelog closes the notes.
 *
 * The publish workflow runs this after the five registries accept a tag, and `npm run
 * release` runs it before the tag exists, so a broken link stops the release instead of the
 * release page. The old releases were backfilled with the same script.
 */
import { existsSync, readFileSync } from "node:fs";
import { dirname, join, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const DOCS = join(ROOT, "webdoc/docs");
const PAGE = join(DOCS, "whats-new.mdx");
const SITE = "https://nickliapin.github.io/tdcv2/docs/";
const REPO = "https://github.com/NickLiapin/tdcv2";

const MONTHS = [
  "January",
  "February",
  "March",
  "April",
  "May",
  "June",
  "July",
  "August",
  "September",
  "October",
  "November",
  "December",
];

const escape = (text) => text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");

/** The entry under `## <date> — version <version>`, up to the next `## `. */
function entry(version) {
  const lines = readFileSync(PAGE, "utf8").split("\n");
  const heading = new RegExp(`^## (.+?) — version ${escape(version)}$`);
  const start = lines.findIndex((line) => heading.test(line));
  if (start < 0)
    throw new Error(`What's new has no "## … — version ${version}" heading`);
  const date = heading.exec(lines[start])[1];
  let end = lines.findIndex((line, i) => i > start && line.startsWith("## "));
  if (end < 0) end = lines.length;
  return {
    date,
    body: lines
      .slice(start + 1, end)
      .join("\n")
      .trim(),
  };
}

/** "16 December 2026" → "December 16, 2026". */
function usDate(date) {
  const m = /^(\d{1,2}) (\p{L}+) (\d{4})$/u.exec(date);
  if (!m || !MONTHS.includes(m[2]))
    throw new Error(`unexpected date in the heading: "${date}"`);
  return `${m[2]} ${m[1]}, ${m[3]}`;
}

/** The site path of a docs file: its `slug:` if it has one, else its path without the extension. */
function sitePath(file) {
  const front = /^---\n([\s\S]*?)\n---/.exec(readFileSync(file, "utf8"));
  const slug = front && /^slug:\s*['"]?([^'"\n]+)/m.exec(front[1]);
  if (slug) return slug[1].replace(/^\//, "");
  return relative(DOCS, file)
    .replace(/\.mdx?$/, "")
    .replace(/(^|\/)index$/, "");
}

/** Make every relative link absolute; a link to a file that does not exist is an error. */
function absoluteLinks(body) {
  return body.replace(/\]\((\.{1,2}\/[^)\s]+)\)/g, (_, target) => {
    const [path, anchor] = target.split("#");
    const file = resolve(DOCS, path);
    if (!existsSync(file))
      throw new Error(`What's new links to a missing page: ${target}`);
    return `](${SITE}${sitePath(file)}${anchor ? `#${anchor}` : ""})`;
  });
}

/**
 * Join the page's hard-wrapped lines. GitHub shows every newline in a release as a line
 * break, so a paragraph wrapped at 100 columns would come out ragged. A line that starts a
 * list item, a heading, a quote or a code fence starts a new line; anything else continues the
 * line above. Code blocks are left as they are.
 */
function unwrap(body) {
  const out = [];
  let fenced = false;
  for (const line of body.split("\n")) {
    const fence = /^\s*```/.test(line);
    const starts =
      line.trim() === "" || /^\s*([-*+] |\d+\. |#|>|\|)/.test(line);
    const previous = out.length > 0 ? out[out.length - 1] : "";
    if (
      fenced ||
      fence ||
      starts ||
      previous.trim() === "" ||
      /^\s*```/.test(previous)
    ) {
      out.push(line);
    } else {
      out[out.length - 1] = `${previous} ${line.trim()}`;
    }
    if (fence) fenced = !fenced;
  }
  return out.join("\n");
}

/** GitHub's anchor for the changelog heading `## [0.6.0] — 2026-12-16`. */
function changelogAnchor(version) {
  const changelog = readFileSync(join(ROOT, "CHANGELOG.md"), "utf8");
  const m = new RegExp(`^## (\\[${escape(version)}\\].*)$`, "m").exec(
    changelog,
  );
  if (!m) throw new Error(`CHANGELOG.md has no "## [${version}]" heading`);
  return m[1]
    .toLowerCase()
    .replace(/[^\p{L}\p{N}\s_-]/gu, "")
    .replace(/\s/g, "-");
}

export function releaseNotes(version) {
  const { date, body } = entry(version);
  const notes = unwrap(absoluteLinks(body));
  // Code is shown as written, so `MAP<STRING, INT64>` in backticks is not a component.
  const prose = notes.replace(/```[\s\S]*?```/g, '').replace(/`[^`\n]*`/g, '');
  const leftover = /^:::|^import |<[A-Z]/m.exec(prose);
  if (leftover) {
    throw new Error(
      `What's new ${version} holds MDX that GitHub cannot show: "${leftover[0]}"`,
    );
  }
  const changelog = `${REPO}/blob/v${version}/CHANGELOG.md#${changelogAnchor(version)}`;
  return [
    `_Released ${usDate(date)}._`,
    "",
    notes,
    "",
    `**Full changelog:** [CHANGELOG.md](${changelog})`,
    "",
  ].join("\n");
}

if (
  process.argv[1] &&
  resolve(process.argv[1]) === fileURLToPath(import.meta.url)
) {
  const arg = process.argv[2];
  const version = arg
    ? arg.replace(/^v/, "")
    : JSON.parse(readFileSync(join(ROOT, "typescript/package.json"), "utf8"))
        .version;
  try {
    process.stdout.write(releaseNotes(version));
  } catch (error) {
    console.error(`release-notes: ${error.message}`);
    process.exit(1);
  }
}
