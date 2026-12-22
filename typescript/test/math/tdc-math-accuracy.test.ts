/**
 * How far TdcMath may sit from the true value.
 *
 * Bit-identity across the five implementations is pinned by a shared fixture.
 * This is the other half: that the shared answer is also a GOOD answer. Nothing
 * in the parity fixture would notice five implementations agreeing on a number
 * that is wrong in its fourth digit.
 *
 * There are two references. `math-vectors.json` holds the double nearest the true
 * value at 600 awkward points of every function, worked out with hundreds of bits
 * to spare; the ports check themselves against the same file. The grids below
 * cover far more ground against Node's libm — not because it is authoritative (the whole
 * reason TdcMath exists is that the libms disagree) but because it is within an
 * ulp or two of correct, so a large gap means TdcMath is wrong, not that the
 * two chose different last bits.
 *
 * ── Why 4 and not 2 ──────────────────────────────────────────────────────────
 * The measured worst is 3 (asin, log10, atanh); everything else is 1 or 2. The
 * ceiling is 4 so a different libm on a different machine cannot turn this red on its
 * own. It is still a real check: when `cos` truncated its series two terms
 * early, this bound was exceeded threefold, and `sin` and `tan` with it.
 *
 * ── Why the grids reach the ends ─────────────────────────────────────────────
 * That bug lived at |r| = π/4, the edge of the reduced interval, and was
 * invisible on a sample of convenient arguments. Every grid below runs to its
 * boundary on purpose.
 */

import { readFileSync } from 'node:fs';

import { describe, expect, it } from 'vitest';

import * as TdcMath from '../../src/math/tdc-math.js';

const view = new DataView(new ArrayBuffer(8));

/** A double's bits as a sign-magnitude ordering, so subtraction counts steps. */
function ordinal(x: number): bigint {
  view.setFloat64(0, x);
  const bits = view.getBigUint64(0);
  const sign = 1n << 63n;
  return bits & sign ? sign - (bits & ~sign) : bits;
}

/** How many representable doubles lie between two values. */
function ulpsApart(a: number, b: number): number {
  if (a === b) return 0;
  if (!Number.isFinite(a) || !Number.isFinite(b)) return Number.POSITIVE_INFINITY;
  const d = ordinal(a) - ordinal(b);
  return Number(d < 0n ? -d : d);
}

function grid(lo: number, hi: number, count: number): number[] {
  return Array.from({ length: count }, (_, i) => lo + ((hi - lo) * i) / (count - 1));
}

/**
 * Points spread evenly by RATIO rather than by distance.
 *
 * `expm1`, `log1p`, `asinh` and `atanh` all exist for arguments near zero,
 * where a linear grid puts almost no points: from 10⁻¹⁸ to 0.5 it would place
 * everything at the far end and never test what the function is for.
 */
function byRatio(lo: number, hi: number, count: number): number[] {
  const steps = Array.from({ length: count }, (_, i) =>
    Math.exp(Math.log(lo) + ((Math.log(hi) - Math.log(lo)) * i) / (count - 1)),
  );
  return [...steps, ...steps.map((v) => -v)];
}

const CEILING = 4;

/**
 * Angles of every size: near nothing, near each zero and pole of the first two
 * thousand quarter turns, and out to where a double steps over whole turns. The
 * reduction changes method at 2^20 quarter turns, so both sides of it are here.
 */
const ANGLES: readonly number[] = [
  ...grid(-100, 100, 2001),
  ...grid(-1, 1, 501),
  ...byRatio(1e-300, 1e300, 1001),
  ...Array.from({ length: 2000 }, (_, k) => (k * Math.PI) / 2),
  ...grid(1647000, 1647200, 401),
];

interface Case {
  readonly name: string;
  readonly mine: (x: number) => number;
  readonly host: (x: number) => number;
  readonly points: readonly number[];
}

const CASES: readonly Case[] = [
  { name: 'sqrt', mine: TdcMath.sqrt, host: Math.sqrt, points: grid(0, 1e9, 2001) },
  {
    name: 'exp',
    mine: TdcMath.exp,
    host: Math.exp,
    points: [...grid(-745, 709, 2001), ...grid(-2, 2, 501)],
  },
  {
    name: 'log',
    mine: TdcMath.log,
    host: Math.log,
    points: [...grid(1e-9, 1e9, 2001), ...grid(0.5, 2, 501)],
  },
  { name: 'log10', mine: TdcMath.log10, host: Math.log10, points: grid(1e-9, 1e9, 2001) },
  {
    name: 'sin',
    mine: TdcMath.sin,
    host: Math.sin,
    points: ANGLES,
  },
  {
    name: 'cos',
    mine: TdcMath.cos,
    host: Math.cos,
    points: ANGLES,
  },
  { name: 'tan', mine: TdcMath.tan, host: Math.tan, points: ANGLES },
  {
    name: 'atan',
    mine: TdcMath.atan,
    host: Math.atan,
    points: [...grid(-50, 50, 2001), ...grid(-1, 1, 501)],
  },
  { name: 'asin', mine: TdcMath.asin, host: Math.asin, points: grid(-1, 1, 2001) },
  { name: 'acos', mine: TdcMath.acos, host: Math.acos, points: grid(-1, 1, 2001) },
  {
    name: 'sinh',
    mine: TdcMath.sinh,
    host: Math.sinh,
    points: [...grid(-710.4, 710.4, 2001), ...grid(-1, 1, 501)],
  },
  {
    name: 'cosh',
    mine: TdcMath.cosh,
    host: Math.cosh,
    points: [...grid(-710.4, 710.4, 2001), ...grid(-1, 1, 501)],
  },
  {
    name: 'tanh',
    mine: TdcMath.tanh,
    host: Math.tanh,
    points: [...grid(-25, 25, 2001), ...grid(-1, 1, 501)],
  },
  {
    name: 'cbrt',
    mine: TdcMath.cbrt,
    host: Math.cbrt,
    points: [...grid(-1000, 1000, 2001), ...grid(-1, 1, 501)],
  },
  {
    name: 'expm1',
    mine: TdcMath.expm1,
    host: Math.expm1,
    points: [...grid(-40, 40, 1001), ...byRatio(1e-18, 0.5, 501)],
  },
  {
    name: 'log1p',
    mine: TdcMath.log1p,
    host: Math.log1p,
    points: [...grid(-0.99, 100, 1001), ...byRatio(1e-18, 0.9, 501)],
  },
  { name: 'log2', mine: TdcMath.log2, host: Math.log2, points: grid(1e-9, 1e9, 2001) },
  {
    name: 'asinh',
    mine: TdcMath.asinh,
    host: Math.asinh,
    points: [...grid(-100, 100, 1001), ...byRatio(1e-18, 1, 501)],
  },
  {
    name: 'acosh',
    mine: TdcMath.acosh,
    host: Math.acosh,
    points: [...grid(1, 1000, 1001), ...grid(1, 1.001, 501)],
  },
  {
    name: 'atanh',
    mine: TdcMath.atanh,
    host: Math.atanh,
    points: [...grid(-0.999999, 0.999999, 1001), ...byRatio(1e-18, 0.5, 501)],
  },
];

describe('TdcMath lands where the true value is', () => {
  it.each(CASES.map((c) => [c.name, c] as const))(
    `%s stays within ${String(CEILING)} ulp of libm`,
    (_name, c) => {
      let worst = 0;
      let at = 0;
      for (const x of c.points) {
        const d = ulpsApart(c.mine(x), c.host(x));
        if (d > worst) {
          worst = d;
          at = x;
        }
      }
      expect(worst, `worst at x = ${String(at)}`).toBeLessThanOrEqual(CEILING);
    },
  );

  /**
   * `pow` in one double would drift with the exponent: `exp` turns an ABSOLUTE error
   * in y·log x into a RELATIVE error in the answer. It carries the logarithm and the
   * product in two, so the ceiling is the same one everything else has.
   */
  it('pow stays within the ceiling over the whole grid', () => {
    let worst = 0;
    let at = '';
    for (const x of grid(0.01, 100, 301)) {
      for (const y of [...grid(-1024, 1024, 401), ...grid(-20, 20, 81)]) {
        const host = Math.pow(x, y);
        if (!Number.isFinite(host)) continue;
        const d = ulpsApart(TdcMath.pow(x, y), host);
        if (d > worst) {
          worst = d;
          at = `${String(x)}^${String(y)}`;
        }
      }
    }
    expect(worst, `worst at ${at}`).toBeLessThanOrEqual(CEILING);
    expect(TdcMath.pow(100, 0.5)).toBe(10);
    expect(TdcMath.pow(9, 1.5)).toBe(27);
    expect(TdcMath.pow(16, 2.5)).toBe(1024);
    expect(TdcMath.pow(10, 22)).toBe(1e22);
    expect(TdcMath.pow(2, -1074)).toBe(5e-324);
  });

  it('pow answers at the edges', () => {
    const inf = Number.POSITIVE_INFINITY;
    expect(TdcMath.pow(0, 0)).toBe(1);
    expect(TdcMath.pow(0, -1)).toBe(inf);
    expect(TdcMath.pow(-2, 0.5)).toBeNaN();
    expect(TdcMath.pow(-2, 5)).toBe(-32);
    expect(TdcMath.pow(1, inf)).toBe(1);
    expect(TdcMath.pow(0.5, inf)).toBe(0);
    expect(TdcMath.pow(2, -inf)).toBe(0);
    expect(TdcMath.pow(10, 400)).toBe(inf);
    expect(TdcMath.pow(10, -400)).toBe(0);
  });

  it('a wave has no value at infinity', () => {
    for (const wave of [TdcMath.sin, TdcMath.cos, TdcMath.tan]) {
      expect(wave(Number.POSITIVE_INFINITY)).toBeNaN();
      expect(wave(Number.NEGATIVE_INFINITY)).toBeNaN();
      expect(wave(Number.NaN)).toBeNaN();
    }
  });

  it('hypot stays within the ceiling, and does not overflow on the way', () => {
    let worst = 0;
    let at = '';
    for (const x of grid(-100, 100, 201)) {
      for (const y of grid(-100, 100, 201)) {
        const d = ulpsApart(TdcMath.hypot(x, y), Math.hypot(x, y));
        if (d > worst) {
          worst = d;
          at = `${String(x)}, ${String(y)}`;
        }
      }
    }
    expect(worst, `worst at ${at}`).toBeLessThanOrEqual(CEILING);
    // The reason the larger side is factored out first: squaring 1e200 alone
    // would reach infinity, and the answer here is nowhere near it.
    expect(TdcMath.hypot(1e200, 1e200)).toBe(Math.hypot(1e200, 1e200));
    expect(TdcMath.hypot(1e-200, 1e-200)).toBe(Math.hypot(1e-200, 1e-200));
    expect(TdcMath.hypot(3, 4)).toBe(5);
  });

  /**
   * `sign` has nothing to round, so it is checked for what it returns rather
   * than for how close it lands.
   */
  it('sign answers exactly', () => {
    expect(TdcMath.sign(-7.5)).toBe(-1);
    expect(TdcMath.sign(7.5)).toBe(1);
    expect(TdcMath.sign(0)).toBe(0);
    expect(TdcMath.sign(-0)).toBe(0);
    expect(TdcMath.sign(Number.NaN)).toBeNaN();
    expect(TdcMath.sign(Number.POSITIVE_INFINITY)).toBe(1);
  });

  /**
   * What the near-zero pair exist for: at these arguments the textbook forms
   * return zero, having thrown the answer away before computing it.
   */
  it('keeps the answer where the textbook form would have lost it', () => {
    expect(TdcMath.expm1(1e-20)).toBe(1e-20);
    expect(TdcMath.log1p(1e-20)).toBe(1e-20);
    expect(TdcMath.asinh(1e-20)).toBe(1e-20);
    expect(TdcMath.atanh(1e-20)).toBe(1e-20);
    // The same arguments through the definitions, for contrast.
    expect(TdcMath.exp(1e-20) - 1).toBe(0);
    expect(TdcMath.log(1 + 1e-20)).toBe(0);
    // log2 of a power of two is a whole number, which log(x)/ln2 would miss.
    // log10 has the same duty and had the same defect: it answered
    // 2.9999999999999996 for 1000 until a shared case finally called it.
    expect(TdcMath.log10(1000)).toBe(3);
    expect(TdcMath.log10(0.001)).toBe(-3);
    expect(TdcMath.log10(1)).toBe(0);
    // 10^22 is the largest power of ten that is still a double; past it the
    // question has no answer to be exact about.
    expect(TdcMath.log10(1e22)).toBe(22);
    for (let k = -22; k <= 22; k += 1) {
      expect(TdcMath.log10(Number(`1e${String(k)}`)), `log10(1e${String(k)})`).toBe(k);
    }
    expect(TdcMath.log2(8)).toBe(3);
    expect(TdcMath.log2(1024)).toBe(10);
    expect(TdcMath.log2(0.25)).toBe(-2);
    expect(TdcMath.acosh(1)).toBe(0);
  });

  it('atan2 stays within the ceiling over all four quadrants', () => {
    let worst = 0;
    let at = '';
    for (const y of grid(-20, 20, 121)) {
      for (const x of grid(-20, 20, 121)) {
        const d = ulpsApart(TdcMath.atan2(y, x), Math.atan2(y, x));
        if (d > worst) {
          worst = d;
          at = `${String(y)}, ${String(x)}`;
        }
      }
    }
    expect(worst, `worst at ${at}`).toBeLessThanOrEqual(CEILING);
  });

  /**
   * A power of whole numbers has to come out whole while a double can hold it,
   * and a cube root of a perfect cube has to come out whole. Both are the
   * results a config would compare against a round number.
   */
  it('gives whole answers where whole answers exist', () => {
    expect(TdcMath.pow(10, 3)).toBe(1000);
    expect(TdcMath.pow(2, 10)).toBe(1024);
    expect(TdcMath.pow(7, -2)).toBe(1 / 49);
    expect(TdcMath.pow(3, 33)).toBe(5559060566555523);
    expect(TdcMath.cbrt(27)).toBe(3);
    expect(TdcMath.cbrt(-8)).toBe(-2);
    expect(TdcMath.cbrt(1000)).toBe(10);
    expect(TdcMath.acos(1)).toBe(0);
    expect(TdcMath.cosh(0)).toBe(1);
    expect(TdcMath.tanh(0)).toBe(0);
    expect(TdcMath.sqrt(144)).toBe(12);
  });

  it('answers at the edges of each domain', () => {
    expect(TdcMath.asin(2)).toBeNaN();
    expect(TdcMath.acos(-1.5)).toBeNaN();
    expect(TdcMath.sqrt(-1)).toBeNaN();
    expect(TdcMath.log(-1)).toBeNaN();
    expect(TdcMath.log(0)).toBe(Number.NEGATIVE_INFINITY);
    expect(TdcMath.asin(1)).toBe(TdcMath.PI / 2);
    expect(TdcMath.acos(-1)).toBe(TdcMath.PI);
    expect(TdcMath.atan(Number.POSITIVE_INFINITY)).toBe(TdcMath.PI / 2);
    expect(TdcMath.tanh(Number.POSITIVE_INFINITY)).toBe(1);
    expect(TdcMath.tanh(Number.NEGATIVE_INFINITY)).toBe(-1);
    expect(TdcMath.cosh(Number.NEGATIVE_INFINITY)).toBe(Number.POSITIVE_INFINITY);
    // sinh and cosh outlive exp: e^710 overflows, but their halved form does not.
    expect(Number.isFinite(TdcMath.cosh(710))).toBe(true);
    expect(Number.isFinite(TdcMath.sinh(-710))).toBe(true);
    expect(TdcMath.atan2(0, 0)).toBe(0);
    expect(TdcMath.atan2(1, 0)).toBe(TdcMath.PI / 2);
    expect(TdcMath.atan2(0, -1)).toBe(TdcMath.PI);
  });
});

interface MathVector {
  readonly fn: string;
  readonly args: readonly number[];
  readonly value: number;
  readonly nearest: number;
}

const VECTORS = (
  JSON.parse(
    readFileSync(
      new URL('../../../fixtures/cross-language/math-vectors.json', import.meta.url),
      'utf8',
    ),
  ) as { readonly vectors: readonly MathVector[] }
).vectors;

/**
 * Every function, including the ones no libm offers: erf, erfc, Γ, log Γ, ψ, ζ,
 * B and the bell.
 */
describe('TdcMath against the true values', () => {
  const functions = TdcMath as unknown as Record<string, (...args: readonly number[]) => number>;

  it.each([...new Set(VECTORS.map((v) => v.fn))])(
    `%s gives the shared answer, within ${String(CEILING)} ulp of the true one`,
    (fn) => {
      for (const { args, value, nearest } of VECTORS.filter((v) => v.fn === fn)) {
        const mine = functions[fn]!(...args);
        const call = `${fn}(${args.join(', ')})`;
        expect(mine, call).toBe(value);
        expect(ulpsApart(mine, nearest), call).toBeLessThanOrEqual(CEILING);
      }
    },
  );
});

describe('TdcMath: the statistical four', () => {
  /**
   * `erfc` is not `1 - erf`, and this is where it shows. The subtraction decays
   * in two stages: at x = 5 it still produces a number, but only the first six
   * of twelve digits are right; by x = 6 erf has rounded to 1 and the answer is
   * gone entirely, though the true value is 2e-17 and perfectly representable.
   */
  it('erfc keeps the value that 1 - erf throws away', () => {
    const half = 1 - TdcMath.erf(5);
    expect(half).toBeGreaterThan(0);
    // Same first six digits as erfc(5), then they part company.
    expect(Math.abs((half - TdcMath.erfc(5)) / TdcMath.erfc(5))).toBeGreaterThan(1e-8);
    expect(Math.abs((half - TdcMath.erfc(5)) / TdcMath.erfc(5))).toBeLessThan(1e-4);

    expect(TdcMath.erf(6)).toBe(1);
    expect(1 - TdcMath.erf(6)).toBe(0);
    expect(TdcMath.erfc(6)).toBeGreaterThan(2e-17);
    expect(TdcMath.erfc(6)).toBeLessThan(3e-17);
    // And it keeps going long after that.
    expect(TdcMath.erfc(20)).toBeGreaterThan(0);
    expect(TdcMath.erfc(26)).toBeGreaterThan(0);
  });

  /**
   * Γ of a whole number is a factorial, and that is what people check first.
   * The dedicated path makes the first twenty-three exact.
   */
  it('gamma is exact on the whole numbers a factorial can hold', () => {
    let factorial = 1;
    for (let n = 1; n <= 23; n += 1) {
      expect(TdcMath.gamma(n), `gamma(${String(n)})`).toBe(factorial);
      factorial *= n;
    }
    expect(TdcMath.gamma(171)).toBeLessThan(Number.POSITIVE_INFINITY);
    expect(TdcMath.gamma(172)).toBe(Number.POSITIVE_INFINITY);
  });

  it('gamma has no value at a pole', () => {
    expect(TdcMath.gamma(0)).toBeNaN();
    expect(TdcMath.gamma(-1)).toBeNaN();
    expect(TdcMath.gamma(-10)).toBeNaN();
    expect(TdcMath.lgamma(0)).toBe(Number.POSITIVE_INFINITY);
    expect(TdcMath.lgamma(-3)).toBe(Number.POSITIVE_INFINITY);
  });

  it('lgamma is exactly zero at both of its positive zeros', () => {
    expect(TdcMath.lgamma(1)).toBe(0);
    expect(TdcMath.lgamma(2)).toBe(0);
  });
});

/**
 * ── The fifth wave ────────────────────────────────────────────────────────────
 *
 * These are checked against IDENTITIES rather than against another libm, which
 * is a stronger reference: ζ(2) is π²/6 exactly, ψ(n) is −γ plus a harmonic
 * sum, β(2,3) is 1/12. A table of numbers copied from somewhere can only say
 * "the same as that implementation"; an identity says "right".
 */

/** Euler–Mascheroni, to the nearest double. */
const EULER_MASCHERONI = 0.5772156649015329;

describe('TdcMath: the fifth wave', () => {
  it('degrees and radians are each other, exactly, at the landmarks', () => {
    expect(TdcMath.degrees(TdcMath.PI)).toBe(180);
    expect(TdcMath.degrees(TdcMath.PI / 2)).toBe(90);
    expect(TdcMath.degrees(0)).toBe(0);
    expect(TdcMath.radians(180)).toBe(TdcMath.PI);
    expect(TdcMath.radians(0)).toBe(0);
    // A round trip is two roundings, so it comes back within an ulp or two.
    for (const x of grid(-720, 720, 289)) {
      expect(ulpsApart(TdcMath.degrees(TdcMath.radians(x)), x)).toBeLessThanOrEqual(2);
    }
  });

  it('beta matches its closed forms', () => {
    // β(a,b) = Γ(a)Γ(b)/Γ(a+b), and these are the cases with an exact answer.
    expect(ulpsApart(TdcMath.beta(2, 3), 1 / 12)).toBeLessThanOrEqual(CEILING);
    expect(ulpsApart(TdcMath.beta(5, 7), 1 / 2310)).toBeLessThanOrEqual(CEILING);
    // β(½,½) = π, the one everybody checks.
    expect(ulpsApart(TdcMath.beta(0.5, 0.5), TdcMath.PI)).toBeLessThanOrEqual(CEILING);
    // β(1,n) = 1/n for every whole n.
    for (let n = 1; n <= 40; n += 1) {
      expect(ulpsApart(TdcMath.beta(1, n), 1 / n), `beta(1, ${String(n)})`).toBeLessThanOrEqual(
        CEILING,
      );
    }
    // Symmetric in its arguments, which the implementation does not assume.
    for (const a of grid(0.5, 12, 24)) {
      for (const b of grid(0.5, 12, 24)) {
        expect(ulpsApart(TdcMath.beta(a, b), TdcMath.beta(b, a))).toBeLessThanOrEqual(CEILING);
      }
    }
    // Past a+b = 171 the direct route would overflow though the answer is tiny.
    expect(TdcMath.beta(100, 100)).toBeGreaterThan(0);
    expect(TdcMath.beta(100, 100)).toBeLessThan(1e-59);
  });

  /**
   * ψ(n) = −γ + H(n−1) is exact for every whole n, so the reference is built
   * here rather than quoted — and it disagrees with a wrong implementation for
   * a reason, not by a table lookup.
   */
  it('digamma matches the harmonic sum at whole numbers', () => {
    let harmonic = 0;
    for (let n = 1; n <= 40; n += 1) {
      const expected = -EULER_MASCHERONI + harmonic;
      expect(ulpsApart(TdcMath.digamma(n), expected), `digamma(${String(n)})`).toBeLessThanOrEqual(
        CEILING,
      );
      harmonic += 1 / n;
    }
  });

  it('digamma matches its other closed forms', () => {
    // ψ(½) = −γ − 2·log 2
    expect(
      ulpsApart(TdcMath.digamma(0.5), -EULER_MASCHERONI - 2 * TdcMath.log(2)),
    ).toBeLessThanOrEqual(8);
    /*
     * The recurrence it is built on, checked against itself off the grid.
     *
     * The tolerance scales with the CANCELLATION in the check rather than being
     * a constant, because the identity is ill-conditioned where the two sides
     * are large and their sum is small: at x = 0.3, ψ(x) is −3.50 and 1/x is
     * 3.33, so the reference expression loses a factor of twenty before digamma
     * is even involved. A flat bound there would be measuring the test.
     */
    for (const x of grid(0.3, 20, 60)) {
      const left = TdcMath.digamma(x + 1);
      const cancellation = Math.max(1, Math.abs(TdcMath.digamma(x)) / Math.abs(left));
      expect(
        ulpsApart(left, TdcMath.digamma(x) + 1 / x),
        `digamma recurrence at ${String(x)}`,
      ).toBeLessThanOrEqual(8 * cancellation);
    }
    expect(TdcMath.digamma(0)).toBeNaN();
    expect(TdcMath.digamma(-2)).toBeNaN();
  });

  /**
   * Every one of these is a closed form: ζ at the even numbers is a power of π
   * over a whole number, and at the negative odd numbers it is a rational.
   */
  it('zeta matches its closed forms', () => {
    const pi = TdcMath.PI;
    const cases: readonly (readonly [number, number])[] = [
      [2, (pi * pi) / 6],
      [4, (pi * pi * pi * pi) / 90],
      [6, (pi * pi * pi * pi * pi * pi) / 945],
      [8, TdcMath.pow(pi, 8) / 9450],
      [-1, -1 / 12],
      [-3, 1 / 120],
      [-5, -1 / 252],
      [0, -0.5],
    ];
    for (const [s, expected] of cases) {
      expect(ulpsApart(TdcMath.zeta(s), expected), `zeta(${String(s)})`).toBeLessThanOrEqual(8);
    }
    // Apéry's constant, which has no closed form and is quoted.
    // Apéry's constant, 1.2020569031595942854…, whose nearest double ends 942.
    expect(ulpsApart(TdcMath.zeta(3), 1.2020569031595942)).toBeLessThanOrEqual(8);
    expect(TdcMath.zeta(1)).toBe(Number.POSITIVE_INFINITY);
    // The trivial zeros.
    for (const s of [-2, -4, -6, -8]) {
      expect(Math.abs(TdcMath.zeta(s)), `zeta(${String(s)})`).toBeLessThan(1e-15);
    }
    // Far out it approaches 1 from above.
    expect(TdcMath.zeta(50)).toBeGreaterThan(1);
    expect(TdcMath.zeta(50)).toBeLessThan(1 + 1e-14);
  });
});
