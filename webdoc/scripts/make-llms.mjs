/**
 * llms.txt and llms-full.txt for the documentation site (https://llmstxt.org).
 *
 * llms.txt is a table of contents written for language models: every page, in the
 * sidebar's order, with its URL and one sentence on what it covers. llms-full.txt is
 * the whole English documentation as one markdown file, so a model or an agent can
 * read the docs in a single request instead of crawling 95 pages.
 *
 * Both are built from the exported markdown in `docs/` (see export-markdown.mjs),
 * whose `docs/README.md` is the contents page in sidebar order. They are written into
 * `static/`, which Docusaurus copies to the site root, and are not committed: the
 * build makes them fresh every time, so they cannot drift from the pages.
 *
 * Usage:  node webdoc/scripts/make-llms.mjs   (run by `npm --prefix webdoc run build`)
 */

import { existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, posix } from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));
const WEBDOC = join(HERE, '..');
const ROOT = join(WEBDOC, '..');
const DOCS = join(ROOT, 'docs');
const SOURCE = join(WEBDOC, 'docs');
const OUT = join(WEBDOC, 'static');
const SITE = 'https://nickliapin.github.io/tdcv2';

/** The contents page: `## Section` headings and `- [Title](./path.md#top)` entries. */
function readContents() {
  const sections = [];
  let current = { title: 'Start here', pages: [] };
  for (const line of readFileSync(join(DOCS, 'README.md'), 'utf8').split('\n')) {
    const heading = /^##\s+(.+)$/.exec(line);
    if (heading) {
      if (current.pages.length > 0) sections.push(current);
      current = { title: heading[1].trim(), pages: [] };
      continue;
    }
    const entry = /^\s*-\s+\[(.+?)\]\(\.\/(.+?)\.md(?:#[^)]*)?\)/.exec(line);
    if (entry) current.pages.push({ title: entry[1], path: entry[2] });
  }
  if (current.pages.length > 0) sections.push(current);
  return sections;
}

const pageUrl = (path) => `${SITE}/docs/${path}`;

/** The `description:` a source page declares in its front matter, if any. */
function declaredDescription(path) {
  for (const ext of ['.mdx', '.md']) {
    const file = join(SOURCE, path + ext);
    if (!existsSync(file)) continue;
    const front = /^---\n([\s\S]*?)\n---/.exec(readFileSync(file, 'utf8'));
    const line = front && /^description:\s*(.+)$/m.exec(front[1]);
    if (line) return line[1].trim().replace(/^['"]|['"]$/g, '');
  }
  return undefined;
}

/**
 * The exported page from its title down, without the navigation lines. Everything
 * above the first `# ` heading is the export's header — a language switcher and a
 * link back to the site — which says nothing about the page.
 */
function pageBody(path) {
  const lines = readFileSync(join(DOCS, `${path}.md`), 'utf8').split('\n');
  const title = lines.findIndex((l) => /^# /.test(l));
  return lines
    .slice(Math.max(0, title))
    .filter((l) => !/\*\*\[Contents\]\(/.test(l))
    .filter((l) => !/^📖 \*\*\[Read this on the documentation site/.test(l))
    .join('\n')
    .trim()
    .replace(/\n-{3,}\s*$/, '')
    .trim();
}

/** The first prose paragraph of a page, cut at a sentence end near 200 characters. */
function firstParagraph(path) {
  const body = pageBody(path).replace(/```[\s\S]*?```/g, '');
  for (const block of body.split(/\n\s*\n/)) {
    const text = block.trim();
    if (!text || /^(#|>|<|\||-|\*\*?\[|!\[|:::|---)/.test(text)) continue;
    const plain = text
      .replace(/\[([^\]]+)\]\([^)]*\)/g, '$1')
      .replace(/[*_`]/g, '')
      .replace(/\s+/g, ' ')
      .trim();
    if (plain.length < 40) continue;
    if (plain.length <= 200) return plain;
    const cut = plain.slice(0, 200);
    const end = cut.lastIndexOf('. ');
    return end > 80 ? cut.slice(0, end + 1) : `${cut.trimEnd()}…`;
  }
  return '';
}

/** Relative `./x.md#anchor` links rewritten to the site, so they work out of context. */
function absoluteLinks(text, path) {
  const dir = posix.dirname(path);
  return text.replace(/\]\((\.{1,2}\/[^)#\s]+?)\.md(#[^)\s]*)?\)/g, (_, rel, anchor = '') => {
    const target = posix.normalize(posix.join(dir, rel));
    const hash = anchor === '#top' ? '' : anchor;
    return target === 'README' ? `](${SITE}/docs/intro)` : `](${pageUrl(target)}${hash})`;
  });
}

/**
 * The catalogue's own counts, so the summary cannot fall behind a pack release:
 * languages and countries from data/bundles.json, and the countries whose ID, tax
 * or IBAN generators compute a real check digit (a `<compute>` body) from the packs.
 */
function packCounts() {
  const bundles = JSON.parse(readFileSync(join(ROOT, 'data', 'bundles.json'), 'utf8')).bundles;
  const countries = bundles.filter((b) => b.country).length;
  const languages = bundles.length - countries - 1; // minus `common`
  const dir = join(ROOT, 'data', 'packs', 'countries');
  const checked = readdirSync(dir).filter((country) =>
    ['docs', 'tax', 'finance'].some((sub) => {
      const folder = join(dir, country, sub);
      if (!existsSync(folder)) return false;
      return readdirSync(folder)
        .filter((f) => sub !== 'finance' || f === 'iban.txt')
        .some((f) => readFileSync(join(folder, f), 'utf8').includes('<compute>'));
    }),
  ).length;
  return { languages, countries, checked };
}
const COUNTS = packCounts();

const sections = readContents();
const pages = sections.flatMap((s) => s.pages);
const missing = pages.filter((p) => !existsSync(join(DOCS, `${p.path}.md`)));
if (missing.length > 0) {
  throw new Error(`docs/README.md lists pages that were not exported: ${missing.map((p) => p.path).join(', ')}`);
}

const SUMMARY =
  'A synthetic test-data generator. The fields in a row agree with each other, shares are exact, ' +
  'and every run gives the same file. Describe the rows in a short config, and get CSV, JSON, SQL, ' +
  'HL7, Parquet, or any text format you define. One config gives byte-identical output in ' +
  'TypeScript, Python, Java, C#, and Rust.';

const index = [
  '# TDC — The Data Constructor',
  '',
  `> ${SUMMARY}`,
  '',
  'TDC also works one value at a time with no config, the way Faker does (`tdc.person.lastName()`), ' +
    `from the same data: names, addresses, and more in ${COUNTS.languages} languages, and phone ` +
    `numbers and holidays for ${COUNTS.countries} countries; in ${COUNTS.checked} of them, national ` +
    'IDs, tax numbers, or IBANs carry valid check digits.',
  '',
  'Install: `npm install -D tdcv2`, `pip install tdcv2`, `cargo install tdcv2`, ' +
    '`dotnet tool install -g Tdcv2.Cli`, or `io.github.nickliapin:tdcv2` from Maven Central. ' +
    'The package is `tdcv2`; the language is TDC.',
  '',
  `Source: https://github.com/NickLiapin/tdcv2 · The whole documentation in one file: ${SITE}/llms-full.txt`,
  '',
];
for (const section of sections) {
  index.push(`## ${section.title}`, '');
  for (const page of section.pages) {
    const about = declaredDescription(page.path) ?? firstParagraph(page.path);
    index.push(`- [${page.title}](${pageUrl(page.path)})${about ? `: ${about}` : ''}`);
  }
  index.push('');
}
writeFileSync(join(OUT, 'llms.txt'), index.join('\n'));

const full = [`# TDC — The Data Constructor: the complete documentation`, '', `> ${SUMMARY}`, ''];
for (const page of pages) {
  full.push('---', '', `Source: ${pageUrl(page.path)}`, '', absoluteLinks(pageBody(page.path), page.path), '');
}
writeFileSync(join(OUT, 'llms-full.txt'), full.join('\n'));

console.log(`llms.txt: ${pages.length} pages in ${sections.length} sections; llms-full.txt: ${full.join('\n').length} bytes`);
