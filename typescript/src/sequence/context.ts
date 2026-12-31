/**
 * The state a single render shares across every generator it builds.
 *
 * Kept apart from build.ts so the pieces extracted from it (file sources,
 * per-row resolution) can depend on the shape without importing the builder
 * itself — which would make the imports circular.
 */

import type { DataSourceOptions } from '../data-source/index.js';
import type { HttpSession } from '../generators/http-column.js';
import type { PackRegistry } from '../data-pack/index.js';
import type { JointDecks } from './distinct-shares.js';
import type { RepeatDeal } from './repeat.js';
import type { CellInstant } from './types.js';

/**
 * The row choices behind one `row="K"` link: which CSV line each output row reads,
 * and the exact file reading they were drawn from, so a second field claiming the
 * same key can be checked rather than silently disagree.
 */
export interface LinkedFileRowPlan {
  readonly sourceKey: string;
  /**
   * The line for an output row, asked by its ABSOLUTE row — a field under `parent=` or in a
   * `<mix>` case is still on that output row, so it reads the line its siblings read there — or
   * by its number in the group, when every field of the link stands in that one group.
   */
  readonly lineAt: (row: number) => number;
}

export interface SequenceBuildContext {
  readonly regexMaxLength?: number | undefined;
  readonly dataSources: DataSourceOptions;
  readonly fileRowLinks: Map<string, LinkedFileRowPlan>;
  readonly packs?: PackRegistry | undefined;
  /**
   * The column this build belongs to, when the caller is a one-row resolver that
   * has no `seed`/`streamId` of its own to lend.
   *
   * Only a pack generator reads them: its body is seeded from the column's
   * identity, and the in-memory engine's one-row path has that identity to hand
   * while the streaming one does not. Carried under their own names rather than
   * as `seed`/`streamId`, because setting those on a one-row context switches on
   * every whole-column layout inside it — measured, a `<distinct>` redraw
   * changed its answer, and `<distinct>` has nothing to do with packs.
   */
  readonly columnSeed?: string | undefined;
  readonly columnStreamId?: string | undefined;
  /**
   * Set on a ONE-ROW build — by the streaming engines, which resolve every row
   * that way, and by the in-memory engine inside its own per-row loop. Anything
   * that is only correct across a whole column must refuse to run here rather
   * than quietly compute its quota over a single row.
   */
  readonly perRow?: boolean | undefined;
  /**
   * Set while building ONE ELEMENT of a repeating pattern with weighted choices: the element's
   * branches are dealt by the column, not by this one-value build. See `elementWalks`.
   */
  readonly elementWalk?: ((prng: () => number) => string) | undefined;
  /**
   * The lengths of a `repeat=` column, by position, when something wider than this build dealt
   * them: the rows of one address of a `${{…}}` template share the lengths of the whole column.
   */
  readonly lengths?: RepeatDeal | undefined;
  /** The run's seed, for anything that derives a stream of its own. */
  readonly seed?: string | undefined;
  /**
   * The column being built, as the registry keys it — `Name`, or `Name.field`
   * for a compound field. It is the stream name the per-row derivation hashes,
   * and it must be the SAME string the streaming engine passes, or the two key
   * their randomness differently and produce different data from one seed.
   */
  readonly streamId?: string | undefined;
  /**
   * The ABSOLUTE row each drawn position belongs to, when the column does not
   * cover every row.
   *
   * A `parent="G.M"` column is built compacted — one value per applicable row,
   * spread over the mask afterwards — but the streaming engine derives it at the
   * row's real index. Without this, position 1 of the compacted column would be
   * keyed as row 1 while the streaming engine keys the same cell as row 3, and
   * the two engines part company on every filtered column. Absent means the
   * column covers every row, so position and row are the same number.
   */
  readonly rows?: readonly number[] | undefined;
  /**
   * Set while building a column that takes part in a `uniq` — a field of a
   * compound `uniq="true"`, or a member of a `<uniq>` group. Its layouts are then
   * dealt WHOLE-RUN (`deckForWholeRun`) over the positions being built instead of
   * in windows: uniq rearranges the run as a whole, and a small group is only
   * feasible when each share is exact over it. See `layoutDeck`.
   */
  readonly wholeRun?: boolean | undefined;
  /** The decks a `<distinct>` deals together, by stream — see `distinct-shares.ts`. */
  readonly jointDecks?: JointDecks | undefined;
  /**
   * The rows of the whole run this column belongs to. A subset — a `parent=`
   * child, a `<mix>` case — is built over fewer, but a time axis (`timeseries`,
   * `pattern`) is the RUN's: its row 7 is row 7 of the file, whichever case
   * produced it.
   */
  readonly total?: number | undefined;
  /**
   * The run's http columns. A `type="http"` generator asks it for its column and
   * waits for the batches it needs. Absent, an http generator refuses rather than
   * emit silent placeholders.
   */
  readonly http?: HttpSession | undefined;
  /**
   * Rows in the whole run, for an http column read a row at a time. Kept apart
   * from `total` so nothing else a one-row build reads changes with it.
   */
  readonly httpTotal?: number | undefined;
  /**
   * A finished column's value at an ABSOLUTE row — what a `<switch>` written
   * inside a `<case>` looks its subject up in.
   *
   * A nested switch is not a column and never appears in the registry itself,
   * so it cannot be resolved the way the env-level form is. It reads the
   * registry through this instead, which keeps the reader out of the type: the
   * streaming engine passes the same function over its own lazy columns.
   */
  readonly valueAt?: ((name: string, row: number) => string | undefined) | undefined;
  /** A list column's elements at an absolute row; `undefined` for a column that is no list. */
  readonly itemsOf?: ((name: string, row: number) => readonly string[] | undefined) | undefined;
  /**
   * Is this name a COLUMN at all?
   *
   * `valueAt` answers `undefined` both for a column that is empty on this row
   * and for a word that is no column — and the two must not be confused, since
   * an unresolved word is a text literal in this language (`if="Tier == hi"`).
   * Asked live rather than from a snapshot, because the streaming registry
   * fills in as columns are reached.
   */
  readonly hasColumn?: ((name: string) => boolean) | undefined;
  /**
   * The `${{…}}` marker this document writes, for a `<data>` inside a `<case>`.
   *
   * Carried here because a case body is built far from `<env>`, and a pack that
   * set its own `inject:` must be interpolated by its own marker rather than by
   * the default — otherwise a pack written to EMIT `${{…}}` would have its text
   * eaten. Absent means the default.
   */
  readonly inject?: string | undefined;
  /**
   * Columns that must keep the instant beside the text of a date, because some
   * `<gen type="date" of="…">` measures from them — `Name`, or `Name.field`.
   *
   * Collected once, before any column is built, so the cost of remembering the
   * real value falls only on the columns a config actually reads back — every
   * other date column stays a plain array of strings.
   */
  readonly instantColumns?: ReadonlySet<string> | undefined;
  /** Columns that must keep what each part of a cell was dealt: see `dealt-parts.ts`. */
  readonly dealtColumns?: ReadonlySet<string> | undefined;
  /**
   * The instants a finished column kept, as a reader — `undefined` for a column
   * that keeps none. What a date offset inside a `<case>` or an `if=` branch
   * measures from; the top-level offset reads the registry directly.
   */
  readonly instantsOf?: ((name: string) => ((row: number) => CellInstant) | undefined) | undefined;
}
