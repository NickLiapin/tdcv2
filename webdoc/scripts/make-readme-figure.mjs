/**
 * The README's "draw the shape of your data" figure, from the real CLI.
 *
 * Two drawn borders — `upper=` and `lower=` on a pattern generator — and 300 rows
 * generated between them. The dots appear in batches from left to right, so the
 * reader watches the data fill the corridor: dense where it narrows, wide where it
 * opens. The figure carries no words, so the README's own text, in whatever
 * language, is the caption.
 *
 * Usage:  npm --workspace typescript run build && node webdoc/scripts/make-readme-figure.mjs
 * Writes: .github/assets/corridor.svg
 */

import { mkdirSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

import { makeRunner, oneColumn } from './figure-kit.mjs';

const HERE = dirname(fileURLToPath(import.meta.url));
const ROOT = join(HERE, '..', '..');
const OUT = join(ROOT, '.github', 'assets');
const run = makeRunner(join(ROOT, 'typescript', 'dist', 'cli', 'main.js'), 'readme');

mkdirSync(OUT, { recursive: true });

// The README shows this exact generator, so the two must not drift: change one,
// change the other.
const UPPER = [
  [0, 85],
  [25, 75],
  [50, 64],
  [75, 77],
  [100, 87],
];
const LOWER = [
  [0, 35],
  [25, 45],
  [50, 46],
  [75, 33],
  [100, 13],
];
const COUNT = 300;
const list = (pts) => pts.map(([x, y]) => `${x},${y}`).join(' ');
const values = run(
  oneColumn(
    `<gen type="pattern" upper="${list(UPPER)}" lower="${list(LOWER)}" y_range="0..100"/>`,
    COUNT,
    'corridor',
  ),
).map(Number);
if (values.length !== COUNT) throw new Error(`expected ${COUNT} values, got ${values.length}`);

// ------------------------------------------------------------- the figure
const W = 700;
const H = 232;
const X0 = 40;
const X1 = 660;
const YTOP = -8;
const YBOT = 252;
const DUR = 9; // seconds per loop
const BATCH = 25;
const T0 = 0.5;
const STEP = 0.55;
const FADE = 0.22;

const CARD = '#f6f8fa';
const BLUE = '#2f6feb';
const GREEN = '#2f9e63';

const xv = (f) => X0 + (f / 100) * (X1 - X0);
const yv = (v) => YBOT - (v / 100) * (YBOT - YTOP);
const pts = (a) => a.map(([f, v]) => `${xv(f).toFixed(1)},${yv(v).toFixed(1)}`).join(' ');

const pct = (t) => ((t / DUR) * 100).toFixed(4);
const keyframes = [];
const groups = [];
for (let b = 0, i = 0; b < COUNT; b += BATCH, i++) {
  const t = T0 + i * STEP;
  keyframes.push(
    `@keyframes g${i}{0%,${pct(t)}%{opacity:0}${pct(t + FADE)}%,93%{opacity:1}99%,100%{opacity:0}}` +
      `.g${i}{animation:g${i} ${DUR}s linear infinite}`,
  );
  const dots = values
    .slice(b, b + BATCH)
    .map((v, k) => {
      const j = b + k;
      return `<circle cx="${xv((j / (COUNT - 1)) * 100).toFixed(1)}" cy="${yv(v).toFixed(1)}" r="2.6"/>`;
    })
    .join('');
  groups.push(`<g class="g${i}" opacity="0">${dots}</g>`);
}

const svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${W} ${H}" width="${W}" height="${H}">
<style>${keyframes.join('')}</style>
<rect width="${W}" height="${H}" rx="10" fill="${CARD}"/>
<polygon points="${pts(UPPER)} ${pts([...LOWER].reverse())}" fill="${BLUE}" opacity=".13"/>
<polyline points="${pts(UPPER)}" fill="none" stroke="${BLUE}" stroke-width="2" stroke-dasharray="5 4" opacity=".8"/>
<polyline points="${pts(LOWER)}" fill="none" stroke="${BLUE}" stroke-width="2" stroke-dasharray="5 4" opacity=".8"/>
<g fill="${GREEN}">${groups.join('')}</g>
</svg>
`;
writeFileSync(join(OUT, 'corridor.svg'), svg);
console.log(`wrote ${join(OUT, 'corridor.svg')} (${COUNT} rows, ${svg.length} bytes)`);
