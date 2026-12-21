/**
 * Which pack files have the address their path says, so that a scan has nothing to read
 * in them yet.
 *
 * A header may give a file any address, and in a folder a person fills by hand it often
 * does. Two sources never do that: the packs TDC ships, where a test holds every file to
 * its path, and a bundle `tdcv2 pack add` unpacked, which is made from those same packs.
 * Should one disagree anyway, it says so when it is read — see `readDeferred` in `load.ts`.
 */

import { readFileSync } from 'node:fs';
import { join } from 'node:path';

import { CANONICAL_LOCALES, RESERVED_BUCKETS } from './locales.js';

/** The books `tdcv2 pack` keeps in a store: which bundle owns which paths. */
export const INSTALLED_FILE = '.tdcv2-installed.json';

/**
 * The files of `root` whose path is their address. `files` is every file in it, relative
 * and `/`-separated; `shipped` says the root is the one that came with this build.
 */
export function trustedFiles(
  root: string,
  files: readonly string[],
  shipped: boolean,
): ReadonlySet<string> {
  if (shipped) return new Set(files.filter(placedByPath));

  const bundles = installedBundles(root);
  if (bundles.length === 0) return new Set();
  const ownerOf = new Map(bundles.flatMap((b) => b.paths.map((p) => [p, b] as const)));
  const found = new Map<Bundle, string[]>();
  for (const file of files) {
    const owner = ownerAbove(file, ownerOf);
    if (owner === undefined) continue;
    const mine = found.get(owner);
    if (mine === undefined) found.set(owner, [file]);
    else mine.push(file);
  }
  // A bundle holding a different number of files than were unpacked has been added to or
  // edited by hand, so all of it is read the way a hand-filled folder is.
  const trusted = new Set<string>();
  for (const [bundle, mine] of found) {
    if (mine.length !== bundle.files) continue;
    for (const file of mine) if (placedByPath(file)) trusted.add(file);
  }
  return trusted;
}

/** Under a locale, `common`, `user` or a country — the places a path alone gives an address. */
function placedByPath(file: string): boolean {
  const segments = file.split('/');
  const head = segments[0] ?? '';
  if (head === 'countries') return segments.length > 2;
  return segments.length > 1 && (CANONICAL_LOCALES.has(head) || RESERVED_BUCKETS.has(head));
}

/** The bundle owning a file: owned paths are files or folders, so ask the file, then each folder. */
function ownerAbove(file: string, ownerOf: ReadonlyMap<string, Bundle>): Bundle | undefined {
  for (let path = file; ;) {
    const owner = ownerOf.get(path);
    if (owner !== undefined) return owner;
    const cut = path.lastIndexOf('/');
    if (cut < 0) return undefined;
    path = path.slice(0, cut);
  }
}

interface Bundle {
  readonly paths: readonly string[];
  readonly files: number;
}

/**
 * The bundles a store's books list, or none. Broken books are `tdcv2 pack`'s to complain
 * about; here they only mean that every file is read during the scan.
 */
function installedBundles(root: string): readonly Bundle[] {
  let raw: unknown;
  try {
    raw = JSON.parse(readFileSync(join(root, INSTALLED_FILE), 'utf8'));
  } catch {
    return [];
  }
  const bundles = (raw as { bundles?: unknown } | null)?.bundles;
  return Array.isArray(bundles) ? bundles.filter(isBundle) : [];
}

function isBundle(raw: unknown): raw is Bundle {
  const b = raw as { paths?: unknown; files?: unknown } | null;
  return (
    typeof b?.files === 'number' &&
    Array.isArray(b.paths) &&
    b.paths.every((p) => typeof p === 'string')
  );
}
