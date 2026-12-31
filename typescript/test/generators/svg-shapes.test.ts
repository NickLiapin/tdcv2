import { describe, expect, it } from 'vitest';

import { collectSvgCurves } from '../../src/generators/svg-document.js';
import { svgEnvelope } from '../../src/generators/svg-envelope.js';

const wrap = (inner: string): string =>
  `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100">${inner}</svg>`;

describe('shape primitives are read, as the docs always promised', () => {
  it('a lone <rect> is a closed outline, not an error', () => {
    const { top, bottom } = svgEnvelope(wrap('<rect x="10" y="20" width="80" height="40"/>'));
    // The vertices sit at the corners; the corridor between them is the
    // interpolation, so both measured columns already span the full height
    // (y flips: SVG grows downward, a graph grows upward).
    expect(top).toEqual([
      [10, -20],
      [90, -20],
    ]);
    expect(bottom).toEqual([
      [10, -60],
      [90, -60],
    ]);
  });

  it('a <circle> reads as drawn: widest at the equator, closing at the poles', () => {
    const { top, bottom } = svgEnvelope(wrap('<circle cx="50" cy="50" r="30"/>'));
    const heightAt = (x: number): number => {
      let hi = -Infinity;
      let lo = Infinity;
      for (const [px, py] of top) if (Math.abs(px - x) < 2 && py > hi) hi = py;
      for (const [px, py] of bottom) if (Math.abs(px - x) < 2 && py < lo) lo = py;
      return hi - lo;
    };
    expect(heightAt(50)).toBeCloseTo(60, 0);
    expect(heightAt(22)).toBeLessThan(30);
  });

  it('an <ellipse> honours both radii', () => {
    const curves = collectSvgCurves(wrap('<ellipse cx="50" cy="50" rx="40" ry="10"/>'));
    expect(curves).toHaveLength(1);
    expect(curves[0]?.primitive).toBe(true);
    const xs = curves[0]?.points.map(([x]) => x) ?? [];
    const ys = curves[0]?.points.map(([, y]) => y) ?? [];
    expect(Math.max(...xs) - Math.min(...xs)).toBeCloseTo(80, 6);
    expect(Math.max(...ys) - Math.min(...ys)).toBeCloseTo(20, 6);
  });

  it('a rounded <rect> follows its corner arcs rather than squaring them', () => {
    const sharp = collectSvgCurves(wrap('<rect x="0" y="0" width="100" height="60"/>'));
    const round = collectSvgCurves(wrap('<rect x="0" y="0" width="100" height="60" rx="20"/>'));
    // The rounded outline never reaches the sharp corner point (0, 0): its
    // nearest approach stays on the arc.
    const cornerDist = (curves: typeof sharp): number =>
      Math.min(...(curves[0]?.points.map(([x, y]) => Math.hypot(x, y)) ?? [Infinity]));
    expect(cornerDist(sharp)).toBe(0);
    expect(cornerDist(round)).toBeGreaterThan(5);
  });
});

/** The two edges as text, or one line when they are the same. */
const read = (inner: string): string => {
  const { top, bottom } = svgEnvelope(wrap(inner));
  const [high, low] = [top, bottom].map((edge) =>
    edge.map(([x, y]) => `${String(x)},${String(-y)}`).join(' '),
  );
  return high === low ? `line ${high ?? ''}` : `band ${high ?? ''} / ${low ?? ''}`;
};

const PEAK = '<path d="M0 100 L50 0 L100 100"/>';
const PEAK_READ = 'line 0,100 50,0 100,100';

describe('the furniture of a drawing', () => {
  it.each([
    ['a background', '<rect width="100" height="100"/>'],
    ['a background measured in %', '<rect width="100%" height="100%"/>'],
    ['a rounded frame', '<rect x="-5" y="-5" width="110" height="110" rx="8"/>'],
    ['a frame turned on its side', '<rect width="100" height="100" transform="rotate(90 50 50)"/>'],
    ['a background and a frame', '<rect width="100" height="100"/>'.repeat(2)],
    ['a background an optimizer made a path of', '<path d="M0 0h100v100H0z"/>'],
    ['dots on the line', '<circle cx="50" cy="0" r="4"/><ellipse cx="0" cy="100" rx="4" ry="3"/>'],
    ['a legend', '<rect x="80" y="-30" width="60" height="20"/>'],
  ])('%s around one line is not read', (_, furniture) => {
    expect(read(furniture + PEAK)).toBe(PEAK_READ);
    expect(read(PEAK + furniture)).toBe(PEAK_READ);
  });

  const EDGES = '<path d="M0 20H100"/><path d="M0 40H100"/>';

  it('a background around a band is not read either', () => {
    expect(read(`<rect width="100" height="100"/>${EDGES}`)).toBe(read(EDGES));
  });

  it('a circle that is a part of a band counts', () => {
    expect(read(`${EDGES}<circle cx="50" cy="40" r="30"/>`)).not.toBe(read(EDGES));
  });

  it('bars on a background are the drawing', () => {
    const bars =
      '<rect y="50" width="50" height="50"/><rect x="50" y="20" width="50" height="80"/>';
    expect(read(`<rect width="100" height="100"/>${bars}`)).toBe(read(bars));
  });

  it('a rectangle alone is the drawing', () => {
    const one = '<rect x="10" y="20" width="80" height="40"/>';
    expect(read(one)).toBe('band 10,20 90,20 / 10,60 90,60');
    expect(read(one + one)).toBe(read(one));
  });
});

describe('only what a browser would draw is read', () => {
  const FLAT = '<path d="M0 0H100"/>';

  it.each([
    ['a comment', `<!-- ${FLAT} -->`],
    ['a definition', `<defs>${FLAT}</defs>`],
    ['a marker', `<marker id="m">${FLAT}</marker>`],
    ['a symbol nobody draws', `<symbol id="s">${FLAT}</symbol>`],
    ['a clip rectangle', `<clipPath id="c">${FLAT}</clipPath>`],
    ['a shape with display="none"', '<path display="none" d="M0 0H100"/>'],
    ['a group hidden by its style', `<g style="fill: red; display : none">${FLAT}</g>`],
    ['a group with visibility="hidden"', `<g visibility="hidden">${FLAT}</g>`],
    ['an element of another program', `<x:g>${FLAT}</x:g>`],
    ['a text with a < in it', '<text>a < b</text>'],
    ['a circle of no size', '<circle cx="50" cy="50" r="0"/>'],
    ['a point', '<path d="M50 50"/>'],
  ])('%s is not', (_, hidden) => {
    expect(read(hidden + PEAK)).toBe(PEAK_READ);
  });

  it('a shape that shows itself inside a hidden group is', () => {
    const shown = '<path visibility="visible" d="M0 100 L50 0 L100 100"/>';
    expect(read(`<g visibility="hidden">${FLAT}${shown}</g>`)).toBe(PEAK_READ);
  });

  it('data-d and inkscape:original-d are not d', () => {
    expect(
      read('<path data-d="M0 0H100" inkscape:original-d="M0 0H9" d="M0 100L50 0L100 100"/>'),
    ).toBe(PEAK_READ);
  });

  it('a prefix that stands for SVG is read through', () => {
    const svg = (p: string): string =>
      `<${p}:svg xmlns:${p}="http://www.w3.org/2000/svg"><${p}:g><${p}:line x2="9"/></${p}:g></${p}:svg>`;
    expect(collectSvgCurves(svg('svg'))).toHaveLength(1);
    expect(collectSvgCurves(svg('v'))).toHaveLength(1);
  });

  it('a file with nothing to draw is refused', () => {
    expect(() => read(`<defs>${FLAT}</defs>`)).toThrow('the SVG draws no <path>/');
  });
});

describe('a shape drawn by <use>', () => {
  it('is read where it is drawn', () => {
    const defs = '<defs><path id="p" d="M0 100 L50 0 L100 100"/></defs>';
    expect(read(`${defs}<use xlink:href="#p"/>`)).toBe(PEAK_READ);
    expect(read(`${defs}<use href="#p" x="10" transform="scale(2)"/>`)).toBe(
      'line 20,200 120,0 220,200',
    );
  });

  it('one that draws itself is drawn once', () => {
    expect(read(`<g id="g"><use href="#g"/>${PEAK}</g>`)).toBe(PEAK_READ);
  });

  it('a symbol fits its viewBox into the place it is given', () => {
    const symbol = (more: string): string =>
      `<symbol id="s" viewBox="0 0 10 10" ${more}><path d="M0 10L5 0L10 10"/></symbol>`;
    const use = '<use href="#s" width="200" height="100"/>';
    expect(read(symbol('') + use)).toBe('line 50,100 100,0 150,100');
    expect(read(symbol('preserveAspectRatio="xMinYMid"') + use)).toBe('line 0,100 50,0 100,100');
    expect(read(symbol('preserveAspectRatio="none"') + use)).toBe('line 0,100 100,0 200,100');
    expect(read(symbol('preserveAspectRatio="xMidYMax slice"') + use)).toBe(
      'line 0,100 100,-100 200,100',
    );
  });
});

describe('sizes', () => {
  it.each([
    ['100px', 100],
    ['1in', 96],
    ['25.4mm', 96],
    ['75%', 75],
    [' 1e2 ', 100],
  ])('%j is read', (size, x) => {
    expect(read(`<line x2="${size}"/>`)).toBe(`line 0,0 ${String(x)},0`);
  });

  it('one that cannot be read is named', () => {
    expect(() => read('<line x2="10em"/>')).toThrow(
      'the SVG has x2="10em" on a <line>, which is not a size that can be read',
    );
  });

  it('a share of an <svg> that has no size is refused', () => {
    const svg = '<svg><line x2="50%"/></svg>';
    expect(() => svgEnvelope(svg)).toThrow('neither a viewBox nor a width and height');
    expect(svgEnvelope(`<svg><rect width="100%" height="100%"/>${PEAK}</svg>`).top).toHaveLength(3);
  });

  it('a coordinate past every number is refused', () => {
    const tooFar = 'the SVG reaches past the largest number a coordinate can be';
    expect(() => read('<path d="M-1e308 0L1e308 5"/>')).toThrow(tooFar);
    expect(() => read('<path transform="scale(1e200)" d="M0 0L1e200 5"/>')).toThrow(tooFar);
  });
});

describe('a vertical edge is a step, not a wedge', () => {
  // Flat ground, a cliff up to a roof, and back down — the car silhouette that
  // found the bug. Before the fix the top envelope ramped from the START of the
  // ground all the way up to the roof: flat ground spread 0..23 from row one.
  const car = wrap('<path d="M 0 80 L 50 80 L 50 40 L 90 40 L 90 80 L 100 80 Z"/>');

  it('the flat stretch before the cliff stays exact to the last row', () => {
    const { top, bottom } = svgEnvelope(car);
    for (const [x, y] of top) {
      if (x < 50) expect(y, `top at x=${String(x)}`).toBeCloseTo(-80, 9);
    }
    for (const [x, y] of bottom) {
      if (x < 50) expect(y, `bottom at x=${String(x)}`).toBeCloseTo(-80, 9);
    }
  });

  it('the cliff itself is two points at one x — the step', () => {
    const { top } = svgEnvelope(car);
    const atEdge = top.filter(([x]) => x === 50);
    expect(atEdge).toHaveLength(2);
    expect(atEdge[0]?.[1]).toBeCloseTo(-80, 9);
    expect(atEdge[1]?.[1]).toBeCloseTo(-40, 9);
  });

  it('the roof between the cliffs is the full band', () => {
    const { top, bottom } = svgEnvelope(car);
    // The envelope measures at the vertices; the roof spans between the two
    // cliffs, so its ceiling is carried by the step's right point at x=50 and
    // the far cliff's left point at x=90, while the floor stays the ground.
    expect(top).toEqual([
      [0, -80],
      [50, -80],
      [50, -40],
      [90, -40],
      [90, -80],
      [100, -80],
    ]);
    for (const [, y] of bottom) expect(y).toBeCloseTo(-80, 9);
  });
});
