/**
 * What a run of the open document would find, decided the way the run decides it.
 *
 * A `.tdc` file belongs to the folder it sits in: `src="names.txt"` is looked up beside it, and the
 * nearest `tdcv2.config.json` above it says where its packs and `@data/…` files are. The server has
 * a working directory of its own, which is wherever the editor started it and says nothing about
 * the document — reading paths from there underlined files that were plainly present.
 */

import { dirname } from 'node:path';

import { clearPackCache, type PackRegistry, scanPacks } from '../data-pack/index.js';
import type { DataSourceOptions } from '../data-source/index.js';
import { configuredDataPaths } from '../lib/pack-roots.js';

import type { PackAddressInfo } from './completion.js';
import {
  defaultLocaleFor,
  directoriesOf,
  packInfosOf,
  packRootsFor,
  rootsChanged,
  stampRoots,
  uriToPath,
} from './pack-roots.js';

export interface DocumentScope {
  /** Where a `src=` of this document is looked up. */
  readonly dataSources: DataSourceOptions;
  /** The folders its packs come from, lowest priority first. */
  readonly packRoots: readonly string[];
  /** The language its project gives a config that names none. */
  readonly defaultLocale: string | undefined;
}

export function scopeOf(
  uri: string,
  folders: readonly { readonly uri: string }[] | undefined,
): DocumentScope {
  const workspace = directoriesOf(folders);
  const file = uriToPath(uri);
  // A document that is not saved yet has no folder. The open workspace is the best answer to
  // where it will be; without one, the working directory, as for a config given as a string.
  const baseDir = file === undefined ? (workspace[0] ?? process.cwd()) : dirname(file);
  const dataPaths = projectDataPaths(baseDir);
  return {
    dataSources: { baseDir, dataPaths },
    // A later root wins, and the document's own project is the one that has to.
    packRoots: keepLast([...packRootsFor(workspace), ...dataPaths]),
    defaultLocale: defaultLocaleFor([baseDir, ...workspace]),
  };
}

/** A malformed `tdcv2.config.json` is for the run to report; the editor keeps what it can see. */
function projectDataPaths(searchFrom: string): readonly string[] {
  try {
    return configuredDataPaths(searchFrom);
  } catch {
    return [];
  }
}

function keepLast(roots: readonly string[]): readonly string[] {
  return roots.filter((root, i) => roots.lastIndexOf(root) === i);
}

/**
 * The packs of each set of roots, scanned once and again when a root changes underneath.
 *
 * `tdcv2 pack add` unpacks a bundle into the store, which changes that folder's timestamp, and
 * registers the store in a config, which changes the set of roots. Scanning a hundred locale packs
 * takes seconds and must not happen per keystroke, so the check is a stat per root and the walk
 * runs only when one of them moved.
 */
export class PackScans {
  private readonly stamps = new Map<string, ReadonlyMap<string, number>>();
  private readonly infos = new WeakMap<PackRegistry, readonly PackAddressInfo[]>();

  public registryFor(roots: readonly string[]): PackRegistry {
    const key = roots.join('\0');
    const now = stampRoots(roots);
    const before = this.stamps.get(key);
    // The scan itself is cached for the life of the process, so it has to be told.
    if (before !== undefined && rootsChanged(before, now)) clearPackCache();
    this.stamps.set(key, now);
    return scanPacks(roots).registry;
  }

  public infosFor(roots: readonly string[]): readonly PackAddressInfo[] {
    const registry = this.registryFor(roots);
    const held = this.infos.get(registry) ?? packInfosOf(registry);
    this.infos.set(registry, held);
    return held;
  }
}
