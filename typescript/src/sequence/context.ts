/**
 * The state a single render shares across every generator it builds.
 *
 * Kept apart from build.ts so the pieces extracted from it (file sources,
 * per-row resolution) can depend on the shape without importing the builder
 * itself — which would make the imports circular.
 */

import type { DataSourceOptions } from '../data-source/index.js';
import type { HttpSession } from '../generators/http-column.js';
import type { ExactLayout } from './per-row.js';
import type { PackRegistry } from '../data-pack/index.js';

/**
 * The row choices behind one `row="K"` link: which CSV line each output row reads,
 * and the exact file reading they were drawn from, so a second field claiming the
 * same key can be checked rather than silently disagree.
 */
export interface LinkedFileRowPlan {
  readonly sourceKey: string;
  /**
   * The line for an output row, asked by its ABSOLUTE row. A field under `parent=` or in a
   * `<mix>` case is still on that output row, so it reads the line its siblings read there.
   * `position` is the field's own index, read only by a plan drawn off a PRNG (see `drawn`).
   */
  readonly lineAt: (row: number, position: number) => number;
  /**
   * Set when the build had no seed to key the lines by: they were drawn off the PRNG, one
   * per position, so every field on the link must hold this many positions.
   */
  readonly drawn?: number | undefined;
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
   * The POPULATION index of each drawn position, parallel to `rows`, when it is
   * not the position itself — see `popIndex`.
   *
   * A subset's members are numbered by their rank in the deck that chose them,
   * and that rank is what a layout deals from, a counter counts and a walk steps
   * through, on every engine. The ranks are not 0, 1, 2 … in general: the last
   * partial window of the parent's deck leaves gaps, and numbering by position
   * instead would make a child's values depend on how long the run is.
   */
  readonly pops?: readonly number[] | undefined;
  /**
   * Set while building a column that takes part in a `uniq` — a field of a
   * compound `uniq="true"`, or a member of a `<uniq>` group. Its layouts are then
   * dealt WHOLE-RUN (`deckForWholeRun`) over the positions being built, numbered
   * densely in population order, instead of in windows: uniq rearranges the run
   * as a whole, and a small group is only feasible when each share is exact over
   * it. See `layoutDeal`.
   */
  readonly wholeRun?: boolean | undefined;
  /**
   * The rows of the whole run this column belongs to. A subset — a `parent=`
   * child, a `<mix>` case — is built over fewer, but a time axis (`timeseries`,
   * `pattern`) is the RUN's: its row 7 is row 7 of the file, whichever case
   * produced it.
   */
  readonly total?: number | undefined;
  /**
   * The deck each finished column was dealt from, by column name — written by
   * `exactTextLayout`, read by a child that filters on one of them.
   *
   * A child's population index inside its parent's subset is its RANK in the
   * parent's deck, not its ordinal among the matching rows. Shared by reference
   * across every derived context, so a column declared later can see one built
   * earlier.
   */
  readonly layouts?: Map<string, ExactLayout> | undefined;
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
   * Date columns that must keep their instant beside their text, because some
   * `<gen type="date" of="…">` measures from them.
   *
   * Collected once, before any column is built, so the cost of remembering the
   * real value falls only on the columns a config actually reads back — every
   * other date column stays a plain array of strings.
   */
  readonly instantColumns?: ReadonlySet<string> | undefined;
  /**
   * The instants a finished column kept, as a reader — `undefined` for a column
   * that keeps none. What a date offset inside a `<case>` or an `if=` branch
   * measures from; the top-level offset reads the registry directly.
   */
  readonly instantsOf?:
    ((name: string) => ((row: number) => number | undefined) | undefined) | undefined;
  /**
   * The ABSOLUTE rows this build will actually keep, when it builds more than it
   * keeps.
   *
   * A `<switch>` branch whose rows cannot be numbered, a nested switch and an
   * `if=` branch are built over the whole run and then picked from — which is
   * what keeps a drawn value where the streaming engine puts it. A formula or a
   * date offset draws nothing that depends on the other rows, but it CAN fail on
   * one: `Y / X` on a row where X is zero is a refusal. Evaluated on a row the
   * branch was never going to keep, that refusal belongs to a value nobody asked
   * for, and the streaming engine — which only ever computes the rows it keeps —
   * would not raise it. So those two compute only these rows. Nothing else reads it.
   */
  readonly keptRows?: ReadonlySet<number> | undefined;
}
