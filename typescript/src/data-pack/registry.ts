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
 * Those are read during the scan, and their mistakes are reported there.
 */

import { templatePathKnown } from '../validator/known.js';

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
  /** Entries as handed out: read, checked, and marked when they need a whole column. */
  private readonly finished = new Map<string, PackEntry>();
  /** Addresses whose file was left for later, so its faults are the entry's to carry. */
  private readonly deferred = new Set<string>();
  private readonly wholeColumn = new Map<string, boolean>();
  private known: readonly string[] | undefined;

  public constructor(private readonly read: ReadEntry) {}

  /** Register an entry the scan has read. Replaces what the address held. */
  public set(address: string, entry: PackEntry): void {
    this.slots.set(address, entry);
    this.deferred.delete(address);
  }

  /** Register an address whose file is read on first use. Replaces what the address held. */
  public defer(address: string, file: string): void {
    this.slots.set(address, { unreadFile: file });
    this.deferred.add(address);
  }

  /** The file behind an address, without reading it. */
  public fileOf(address: string): string | undefined {
    const slot = this.slots.get(address);
    if (slot === undefined) return undefined;
    return isUnread(slot) ? slot.unreadFile : slot.sourceFile;
  }

  /** The entries the scan itself read — the ones it still has to check. */
  public *readByScan(): IterableIterator<PackEntry> {
    for (const [address, slot] of this.slots) {
      if (!this.deferred.has(address) && !isUnread(slot)) yield slot;
    }
  }

  public get size(): number {
    return this.slots.size;
  }

  public has(address: string): boolean {
    return this.slots.has(address);
  }

  public get(address: string): PackEntry | undefined {
    const done = this.finished.get(address);
    if (done !== undefined) return done;
    let entry = this.raw(address);
    if (entry === undefined) return undefined;
    if (entry.generator !== undefined) {
      const fault = this.deferred.has(address) ? this.referenceFault(entry, []) : undefined;
      if (fault !== undefined) {
        entry = { ...entry, generator: undefined, references: undefined, unusable: fault };
      } else if (entry.needsWholeColumn !== true && this.needsWholeColumn(address, new Set())) {
        entry = { ...entry, needsWholeColumn: true };
      }
    }
    this.finished.set(address, entry);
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

  /** The entry as its file gives it, reading the file if nobody has yet. */
  private raw(address: string): PackEntry | undefined {
    const slot = this.slots.get(address);
    if (slot === undefined || !isUnread(slot)) return slot;
    const entry = this.read(address, slot.unreadFile);
    this.slots.set(address, entry);
    return entry;
  }

  /**
   * Why a generator read on first use cannot run: an address it draws from that does not
   * exist, one that cannot be used, or a circle of generators, which would recurse forever.
   * The scan reports the same three for the files it reads itself.
   */
  private referenceFault(entry: PackEntry, path: readonly string[]): string | undefined {
    const trail = [...path, entry.address];
    for (const ref of entry.references ?? []) {
      if (trail.includes(ref)) {
        const circle = [...trail.slice(trail.indexOf(ref)), ref];
        return `generator reference cycle: ${circle.join(' → ')}`;
      }
      const target = this.raw(ref);
      if (target === undefined) {
        this.known ??= [...this.slots.keys()];
        if (templatePathKnown(ref, this.known)) continue;
        return `generator "${entry.address}" references unknown address "${ref}"`;
      }
      const fault =
        target.unusable ??
        (target.generator === undefined ? undefined : this.referenceFault(target, trail));
      if (fault !== undefined) return fault;
    }
    return undefined;
  }

  /**
   * A generator that draws from a weighted list is whole-column, transitively.
   *
   * A weighted list is laid out to an exact Hamilton quota over the run: `Kovács`
   * takes its measured share of the rows, not a uniform one. That is a plan for a
   * COLUMN. Asked for one row, the plan is computed over a column of one and the
   * single row goes to the largest share — the same failure `percent=` has, in a
   * place nothing was looking.
   *
   * It cost five shipped locales their full names. `hu.person.male.fullName` is a
   * pack generator whose body draws `hu.person.lastName` and
   * `hu.person.male.firstName`, both weighted; a config asking for eight Hungarian
   * names got `Nagy László` eight times, on every engine, for every seed. Czech,
   * Dutch, Persian and Hebrew were in the same state, and German, Spanish and
   * Polish were not — the only difference being that their name lists carry no
   * weights. Handed the whole count the very same generator returns eight
   * different names, so nothing was wrong with the pack or the data.
   *
   * `parseGeneratorSpec` cannot see this: it reads one body, and whether
   * `hu.person.lastName` is weighted is a fact about a different file. So it is
   * decided here, from the files the generator draws from, and from there the
   * existing machinery does the rest — `perRowBuildable` stops taking the
   * row-at-a-time path, the router sends the config to the in-memory engine, and a
   * forced streaming engine refuses with a message instead of quietly repeating one
   * name.
   */
  private needsWholeColumn(address: string, visiting: Set<string>): boolean {
    const answered = this.wholeColumn.get(address);
    if (answered !== undefined) return answered;
    const entry = this.raw(address);
    if (entry === undefined) return false;
    // A weighted DATA list is the leaf this walk is looking for.
    if (entry.percents !== undefined) return true;
    if (entry.generator === undefined) return false;
    // A circle is reported on its own, so here it only has to end.
    if (visiting.has(address)) return false;
    visiting.add(address);
    const answer =
      entry.needsWholeColumn === true ||
      (entry.references ?? []).some((ref) => this.needsWholeColumn(ref, visiting));
    visiting.delete(address);
    this.wholeColumn.set(address, answer);
    return answer;
  }
}
