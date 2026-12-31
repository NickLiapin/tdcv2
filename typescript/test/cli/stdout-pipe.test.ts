/**
 * Writing to a pipe must deliver every byte.
 *
 * `fs.writeSync` is not all-or-nothing: libuv opens fd 1 non-blocking, so a
 * write to a pipe stops at whatever fits in the kernel buffer and returns that
 * count — or throws EAGAIN once the buffer is full. Both call sites used to
 * discard the return value, so `tdcv2 big.tdc | gzip > out.gz` produced
 * 360,448 of 1,000,000 rows and still exited 0. A truncated data file reported
 * as success is the worst thing this tool can do, and only an end-to-end run
 * through a real pipe can catch it — the bug lives in the syscall's contract,
 * not in any logic a unit test could reach.
 *
 * The config is deliberately wide and the run asks for `--jobs 4` outright:
 * the losing path was the parallel concatenation (`cli/parallel.ts`), and
 * enough bytes must flow to fill the pipe buffer many times over. The job count
 * is explicit rather than inherited from `AUTO_JOBS_MIN_ROWS` — that threshold
 * is a performance judgement and has moved once already, and a test that stops
 * exercising its own subject when a constant changes is worse than no test.
 */

import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

import { afterAll, beforeAll, describe, expect, it } from 'vitest';

const here = dirname(fileURLToPath(import.meta.url));
const pkgRoot = resolve(here, '..', '..');
const distMain = join(pkgRoot, 'dist', 'cli', 'main.js');

const ROWS = 200_000; // enough bytes to fill the pipe buffer many times over
const CONFIG = `<tdc>
  <env count="${String(ROWS)}" seed="pipe">
    <sequence name="Id"><gen type="increment" value="1"/></sequence>
    <sequence name="Pad"><gen type="symbol" alphabet="latin.lower" length="120"/></sequence>
  </env>
  <block><line><data>\${{Id}},\${{Pad}}</data></line></block>
</tdc>`;

describe('stdout is a pipe', () => {
  let dir: string;

  beforeAll(() => {
    // dist/ was compiled by test/global-setup.ts, once, before any worker.
    dir = mkdtempSync(join(tmpdir(), 'tdc-pipe-'));
    writeFileSync(join(dir, 'c.tdc'), CONFIG);
  }, 120_000);

  afterAll(() => {
    if (dir) rmSync(dir, { recursive: true, force: true });
  });

  it('delivers every row through a pipe, byte-identical to -o', () => {
    const cfg = join(dir, 'c.tdc');
    const viaFile = join(dir, 'via-file.csv');
    const viaPipe = join(dir, 'via-pipe.csv');

    execFileSync('node', [distMain, cfg, '-o', viaFile], { stdio: ['ignore', 'ignore', 'pipe'] });

    // A shell pipeline, because that is the failing shape: the CLI's stdout is
    // a pipe with another process on the other end, not a file descriptor we
    // opened ourselves.
    const piped = spawnSync(
      'sh',
      ['-c', `node '${distMain}' '${cfg}' --jobs 4 | cat > '${viaPipe}'`],
      {
        stdio: ['ignore', 'ignore', 'pipe'],
      },
    );
    expect(piped.status, String(piped.stderr)).toBe(0);

    const expected = readFileSync(viaFile, 'utf8');
    const actual = readFileSync(viaPipe, 'utf8');
    // Row count first: it names the failure ("360448 of 200000") instead of
    // dumping 25 MB of diff when this regresses.
    expect(actual.split('\n').filter(Boolean).length).toBe(ROWS);
    expect(actual).toBe(expected);
  }, 180_000);

  it('survives a slow reader without dropping data or failing', () => {
    const cfg = join(dir, 'c.tdc');
    const out = join(dir, 'via-gzip.csv.gz');
    // gzip drains the pipe far slower than TDC fills it — the case that threw
    // EAGAIN and exited 1 before the write loop existed.
    const r = spawnSync('sh', ['-c', `node '${distMain}' '${cfg}' --jobs 4 | gzip > '${out}'`], {
      stdio: ['ignore', 'ignore', 'pipe'],
    });
    expect(r.status, String(r.stderr)).toBe(0);

    const lines = spawnSync('sh', ['-c', `gzip -dc '${out}' | wc -l`], { encoding: 'utf8' });
    expect(Number(lines.stdout.trim())).toBe(ROWS);
  }, 180_000);

  // `tdcv2 big.tdc | head` is how a reader peeks at a config's output. `head`
  // closes the pipe after its lines, and the next write fails with EPIPE — the
  // ordinary end of the run, as it is for `cat` and `seq`. It used to print
  // "tdcv2: EPIPE: broken pipe, write" and exit 1, so the reader of an article
  // who repeated the command saw an error and concluded something had broken.
  it.each([[''], ['--jobs 4']])(
    'ends quietly when the reader closes the pipe %s',
    (jobs) => {
      const cfg = join(dir, 'c.tdc');
      const code = join(dir, `code${jobs.replace(/\W/g, '')}`);
      const r = spawnSync(
        'sh',
        [
          '-c',
          `{ node '${distMain}' '${cfg}' ${jobs}; echo $? > '${code}'; } | head -2 > /dev/null`,
        ],
        { stdio: ['ignore', 'ignore', 'pipe'], encoding: 'utf8' },
      );
      expect(r.stderr).toBe('');
      expect(readFileSync(code, 'utf8').trim()).toBe('0');
    },
    180_000,
  );

  // The library writes through a descriptor it opened itself, `/dev/stdout`, and Node makes the
  // pipe behind it non-blocking as soon as the program touches `process.stdout`.
  it.skipIf(process.platform === 'win32')(
    'delivers every byte of writeFile("/dev/stdout") to a reader that starts late',
    () => {
      const app = join(dir, 'app.mjs');
      const out = join(dir, 'via-library.csv');
      writeFileSync(
        app,
        `import { TDC } from ${JSON.stringify(pathToFileURL(join(pkgRoot, 'dist', 'index.js')).href)};
process.stdout.write('');
new TDC({ configFile: process.argv[2], count: 3000 }).writeFile('/dev/stdout');
`,
      );
      const r = spawnSync(
        'sh',
        ['-c', `node '${app}' '${join(dir, 'c.tdc')}' | { sleep 1; cat > '${out}'; }`],
        { stdio: ['ignore', 'ignore', 'pipe'], encoding: 'utf8' },
      );
      expect(r.stderr).toBe('');
      expect(readFileSync(out, 'utf8').split('\n').filter(Boolean)).toHaveLength(3000);
    },
    60_000,
  );
});

describe('stderr is a pipe', () => {
  let dir: string;

  beforeAll(() => {
    dir = mkdtempSync(join(tmpdir(), 'tdc-stderr-'));
    // Every sequence is an error with an excerpt: far more than the 64 KB a pipe holds.
    const wrong = Array.from(
      { length: 400 },
      (_, i) => `<sequence name="S${String(i)}"><gen type="nope" value="1"/></sequence>`,
    ).join('\n');
    writeFileSync(
      join(dir, 'wrong.tdc'),
      `<tdc><env count="5" seed="1">\n${wrong}\n</env><block><line><data>x</data></line></block></tdc>`,
    );
  });

  afterAll(() => {
    if (dir) rmSync(dir, { recursive: true, force: true });
  });

  it.each([['check'], ['']])(
    'delivers a long report whole to a reader that starts late: %s',
    (command) => {
      const cfg = join(dir, 'wrong.tdc');
      const out = join(dir, 'report.txt');
      const code = join(dir, 'code');
      spawnSync('sh', [
        '-c',
        `{ node '${distMain}' ${command} '${cfg}' 2>&1; echo $? > '${code}'; } | { sleep 1; cat > '${out}'; }`,
      ]);
      const report = readFileSync(out, 'utf8');
      expect(report.length).toBeGreaterThan(65_536);
      expect(report.trimEnd()).toMatch(/aborted: 400 errors$/);
      expect(readFileSync(code, 'utf8').trim()).toBe('1');
    },
    60_000,
  );

  it('ends with its own code when the reader of the report leaves early', () => {
    const cfg = join(dir, 'wrong.tdc');
    const code = join(dir, 'code');
    spawnSync('sh', [
      '-c',
      `{ node '${distMain}' check '${cfg}' 2>&1; echo $? > '${code}'; } | head -1 > /dev/null`,
    ]);
    expect(readFileSync(code, 'utf8').trim()).toBe('1');
  }, 60_000);
});
