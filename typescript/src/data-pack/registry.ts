/**
 * The pack registry: every address a run can use, with each file read when its
 * address is first asked for.
 *
 * Every pack installed is thirty-three thousand files. Reading them all took longer
 * than most runs, and a run split across cores paid for it once per worker, so
 * splitting made it slower. A config names a handful of addresses, and the other
 * four implementations have always read just those.
 *
 * A file can wait only when its PATH is known to be its address. That holds for the
 * packs TDC ships and the bundles `tdcv2 pack add` installs — see `trusted.ts` — and
 * not for a folder a person fills by hand, where a header may put a file anywhere.
 * Those are read during the scan.
 */

import type { PackEntry } from './load.js';

/** Reads a file whose address its path already gave. Never throws: a fault is an entry. */
export type ReadEntry = (address: string, file: string) => PackEntry;

/** A file that has an address and has not been read. */
interface Unread {
  readonly unreadFile: string;
}

const isUnread = (slot: PackEntry | Unread): slot is Unread => 'unreadFile' in slot;

export class PackIndex implements ReadonlyMap<string, PackEntry> {
  private readonly slots = new Map<string, PackEntry | Unread>();

  public constructor(private readonly read: ReadEntry) {}

  /** Register an entry the scan has read. Replaces what the address held. */
  public set(address: string, entry: PackEntry): void {
    this.slots.set(address, entry);
  }

  /** Register an address whose file is read on first use. Replaces what the address held. */
  public defer(address: string, file: string): void {
    this.slots.set(address, { unreadFile: file });
  }

  /** The file behind an address, without reading it. */
  public fileOf(address: string): string | undefined {
    const slot = this.slots.get(address);
    if (slot === undefined) return undefined;
    return isUnread(slot) ? slot.unreadFile : slot.sourceFile;
  }

  public get size(): number {
    return this.slots.size;
  }

  public has(address: string): boolean {
    return this.slots.has(address);
  }

  /** The entry as its file gives it, reading the file if nobody has yet. */
  public get(address: string): PackEntry | undefined {
    const slot = this.slots.get(address);
    if (slot === undefined || !isUnread(slot)) return slot;
    const entry = this.read(address, slot.unreadFile);
    this.slots.set(address, entry);
    return entry;
  }

  public keys(): MapIterator<string> {
    return this.slots.keys();
  }

  public *entries(): MapIterator<[string, PackEntry]> {
    for (const address of this.slots.keys()) {
      const entry = this.get(address);
      if (entry !== undefined) yield [address, entry];
    }
  }

  public *values(): MapIterator<PackEntry> {
    for (const [, entry] of this.entries()) yield entry;
  }

  public [Symbol.iterator](): MapIterator<[string, PackEntry]> {
    return this.entries();
  }

  public forEach(
    visit: (value: PackEntry, key: string, map: ReadonlyMap<string, PackEntry>) => void,
  ): void {
    for (const [address, entry] of this.entries()) visit(entry, address, this);
  }
}
