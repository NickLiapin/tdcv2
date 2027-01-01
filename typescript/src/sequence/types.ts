/**
 * Sequence types.
 *
 * The sequence engine materializes, for every named sequence declared
 * in `<env>`, an array of length `count` whose i-th entry is the value
 * that sequence produces for card `i`. Filtered (parent-constrained)
 * sequences store `undefined` in rows where the parent filter did not
 * match, so the row's cells can decide whether to emit content.
 *
 * See docs/vision/02-sequences.md for the domain model.
 */

import type { RowPoolAccess, RowPoolSpec } from './row-pool.js';
import type { OpenCloseElementContext } from '../generated/TDCParser.js';

import type { AttrMap } from '../processor/attrs.js';

/**
 * Spec extracted from a `<sequence>` tag in the DSL.
 *
 * Two shapes, distinguished by how the `<gen>` children look:
 *
 *   - **Simple** — one unnamed `<gen>` child. The sequence is registered
 *     under its `name` and accessed via `${{Name}}`.
 *   - **Compound** — two or more `<gen name="...">` children. Each field
 *     is registered with a dotted key `${parentName}.${fieldName}` and
 *     accessed via `${{Parent.Field}}`. All fields of a compound share
 *     the same `parent` filter (if any) and thus materialize on exactly
 *     the same rows.
 *   - **Mix** — a `<mix>` distribution. The sequence itself is scalar, but
 *     the value is assembled from the selected `<case>`'s `<data>`,
 *     `<gen>`, and nested `<mix>` content, chosen by percentage.
 *
 * Which variant is in play is determined at extraction time — the
 * `gens` array being non-empty with named gens triggers "compound".
 */
export interface SequenceSpec {
  readonly name: string;
  /**
   * `<pool per="row">` standing at this place among the sequences: built again for every row,
   * after the columns above it and before the ones below — see `row-pool.ts`.
   */
  readonly rowPool?: RowPoolSpec;
  /**
   * Parent reference in `Name.Value` dotnotation, e.g. `Gender.Male`.
   * When present, the sequence only materializes values in rows where
   * the named parent produced the given value. When absent, the
   * sequence applies to every row (root sequence).
   *
   * A bare `Name` without a `.Value` suffix is allowed for symmetry
   * but behaves exactly like "no filter" at this phase — future
   * compound/filtered-by-any semantics may attach richer meaning.
   */
  readonly parent?: string;
  /**
   * Simple-sequence variant: a single anonymous `<gen>`. Present iff
   * `gens` is absent.
   */
  readonly gen?: GenSpec;
  /**
   * Compound-sequence variant: an ordered list of named `<gen name="…">`
   * children. Present iff `gen` is absent. Field order is preserved
   * from the DSL — important because each field consumes PRNG bits
   * when materialized, and the order of consumption is part of the
   * deterministic contract.
   */
  readonly gens?: readonly CompoundField[];
  /**
   * Composed-sequence variant: the body read as ONE ordered list.
   *
   * A `<sequence>` whose children are not all named `<gen>`s composes its own
   * value: every unnamed `<gen>` and every `<data>` literal is concatenated, in
   * declaration order, into `${{Name}}`; a named `<gen>` is a field, reachable
   * as `${{Name.Field}}` and contributing nothing to the concatenation.
   *
   * One list rather than two, because a sequence's `<gen>` children draw in
   * declaration order and that order is part of the cross-language contract.
   * Splitting the body into "fields" and "parts" would make the draw order a
   * thing to remember instead of a thing the shape guarantees.
   *
   * Present iff the body holds a `<data>` element or an unnamed `<gen>` beside
   * anything else — a body of nothing but named `<gen>`s stays `gens` and the
   * lone unnamed one stays `gen`, so no config that was valid before takes this
   * path.
   */
  readonly items?: readonly SequenceItem[];
  /**
   * Mix-sequence variant: a `<mix>` distribution whose selected case
   * produces the scalar value for this sequence. A `<mix>` is a standalone,
   * env-level named construct (sibling of `<sequence>`) — it distributes its
   * `<case>` branches across the rows by `percent` (Hamilton method).
   */
  readonly mixSpec?: MixSpec;
  /**
   * Switch-sequence variant: a standalone env-level `<switch on="…">` that
   * deterministically picks a value by matching the subject sequence's value
   * against per-entry keys (a lookup table). Present iff the sequence comes
   * from a `<switch>` tag.
   */
  readonly switchSpec?: SwitchSpec;
  /**
   * Conditional-sequence variant: an ordered list of `<gen if="…">` branches.
   * The FIRST branch whose `if` is truthy — or a branch with no `if` (the
   * fallback / "else") — produces the sequence's scalar value. If none match,
   * the sequence is empty on that row. Present iff the sequence's `<gen>`
   * children carry `if` conditions. This keeps the branching logic in `<env>`
   * (e.g. male-vs-female name) instead of leaking it into the output block.
   */
  readonly conditional?: readonly CondBranch[];
  /**
   * Named `<data>` beside the `<gen if>` branches: constant fields of a
   * conditional sequence, read as `Name.field`. The same text on every row,
   * whichever branch fired or none, and no draw. Only alongside `conditional`.
   */
  readonly constants?: readonly ConstantField[];
  /**
   * Compute-sequence variant: a `<compute>` element that derives this
   * sequence's scalar value from other values (spec §3). The compute tree is
   * pure — it consumes no PRNG state — and reads other sequences via
   * `<field name="…">` with the same visibility as `${{…}}`. Present iff the
   * sequence's sole producer is a `<compute>`.
   */
  readonly compute?: ComputeSpec;
  /**
   * `<distinct>` groups on a compound sequence. Each inner array holds the
   * field names that must produce **different** values from each other
   * within one row. Only meaningful alongside `gens`. Absent when the
   * sequence declares no `<distinct>` wrapper.
   */
  readonly distinctGroups?: readonly (readonly string[])[];
  /**
   * `uniq="true"` on a compound sequence: the tuple of all fields must be
   * **unique across every row** (the across-rows twin of `<distinct>`).
   * Enforced by rearranging the materialized field columns; infeasible
   * configs error before output. Only meaningful alongside `gens`.
   */
  readonly uniq?: boolean;
}

/** A `<compute>` producer: the element whose tree is evaluated per row. */
export interface ComputeSpec {
  readonly node: OpenCloseElementContext;
}

/**
 * One item of a composed sequence's body, in source order.
 *
 * A named gen is a field; an unnamed gen and a literal are parts of the
 * sequence's own value.
 */
export type SequenceItem =
  | { readonly kind: 'field'; readonly name: string; readonly gen: GenSpec }
  | { readonly kind: 'gen'; readonly gen: GenSpec }
  | { readonly kind: 'text'; readonly text: string }
  /**
   * A named `<data name="x">F</data>` — a constant field.
   *
   * The only way to add a column without disturbing the run: a
   * `<gen type="text" value="F"/>` yields the same value and still takes a draw
   * per row, so inserting one shifts every column after it.
   */
  | { readonly kind: 'constant'; readonly name: string; readonly text: string };

/** A single named field inside a compound sequence. */
export interface CompoundField {
  readonly name: string;
  readonly gen: GenSpec;
}

/** A named `<data>` beside `<gen if>` branches: a field whose text never changes. */
export interface ConstantField {
  readonly name: string;
  readonly text: string;
}

/** One branch of a conditional sequence: a gen, optionally gated by an `if`. */
export interface CondBranch {
  /** The `if` expression. Absent → this branch is the fallback ("else"). */
  readonly cond?: string;
  readonly gen: GenSpec;
}

/** Spec extracted from a `<gen>` tag inside a `<sequence>`. */
export interface GenSpec {
  readonly type: string;
  readonly attrs: AttrMap;
  /**
   * What each element of the cell was dealt, when the cell is drawn again: the new draw keeps it.
   * Absent in a config, where every generator deals for itself. See `held-elements.ts`.
   */
  readonly held?: readonly HeldElement[] | undefined;
}

/** A text drawn for one cell, and the date it was printed from. */
export interface DrawnText {
  readonly value: string;
  readonly instant: CellInstant;
}

/** What `anomaly=` and `missing=` dealt one value: see `modifiers.ts`. */
export interface Fate {
  readonly spiked: boolean;
  readonly blank: boolean;
  /**
   * Whether `missing_when=` picked the value, where the condition reads the value itself. A cell
   * drawn again may only become another value the condition answers the same about.
   */
  readonly eligible?: boolean | undefined;
}

/** What one element of a cell was dealt by a share of its generator. */
export interface HeldElement {
  /** The number, held to the length group the element was dealt. */
  readonly gen?: GenSpec;
  /** The way of a pattern along the branches the element was dealt. */
  readonly walk?: ElementWalk;
  /**
   * The cell of a pack that keeps a share, drawn again on the stream given with the share in place;
   * undefined when the pack turns down whatever the share allows. See `pack-redraw.ts`.
   */
  readonly body?: (stream: string) => DrawnText | undefined;
  /** What `anomaly=` and `missing=` dealt the element. */
  readonly fate?: Fate | undefined;
  /** The same for elements that were dealt the same. */
  readonly key: string;
}

/**
 * Writes one element of a pattern with weighted choices: the first draw is dealt its branches, and
 * every later one keeps them. See `elementWalks`.
 */
export interface ElementWalk {
  draw(prng: () => number): string;
  /** The branches the element was dealt. */
  path(): string;
}

export interface MixSpec {
  readonly attrs: AttrMap;
  readonly cases: readonly CaseSpec[];
}

/**
 * A standalone env-level `<switch on="Subject">` — deterministic selection by
 * looking the subject sequence's value up in a table of keys. Each entry maps
 * one or more keys to a value-producer (a `<case>` body, or a literal `<data>`
 * for compact `<map>` rows). An optional `fallback` (from `<default>`) supplies
 * the value when no key matches; without it, an unmatched row is empty.
 */
export interface SwitchSpec {
  /** Name of the subject sequence whose per-row value is looked up. */
  readonly on: string;
  /** Key→value entries, in document order (map rows first, then <case>s). */
  readonly entries: readonly SwitchEntry[];
  /** `<default>` value-producer used when no entry key matches. */
  readonly fallback?: CaseSpec;
}

/** One `<switch>` entry: a value-producer keyed by one or more match values. */
export interface SwitchEntry {
  /** Match keys (multi-key via `|`, e.g. `US|CA|MX`). Any match selects it. */
  readonly keys: readonly string[];
  /** How to produce the value when a key matches (literal for `<map>` rows). */
  readonly value: CaseSpec;
}

export interface CaseSpec {
  readonly parts: readonly CasePart[];
  /**
   * `<case anomaly="true">` — this branch is declared anomalous, so a
   * `<mix flag="NAME">` companion column marks the rows that chose it. Purely
   * a label: it injects nothing, the branch's own gen produces the outlier.
   */
  readonly anomaly?: boolean;
}

export type CasePart =
  | { readonly kind: 'data'; readonly text: string }
  | { readonly kind: 'gen'; readonly gen: GenSpec }
  | { readonly kind: 'mix'; readonly mixSpec: MixSpec }
  /**
   * A `<switch>` written inside a `<case>`. It contributes a value only — it has
   * no `name`, so nothing can interpolate it — and it looks its subject up over
   * the rows of the branch it sits in, not over the run.
   */
  | { readonly kind: 'switch'; readonly switchSpec: SwitchSpec };

/**
 * The date a cell was printed from, as `date/kept.ts` keeps it; `NO_DATE` (`instants.ts`) for a cell of
 * a date generator that `missing=` blanked; `undefined` when no date generator made the cell, and
 * its text is all there is to read.
 */
export type CellInstant = number | undefined;

/** A materialized sequence ready for per-iteration lookup. */
export interface Sequence {
  readonly name: string;
  readonly values: readonly (string | undefined)[];
  /**
   * Streaming (Engine 2) resolver: compute row `i`'s value on demand. When
   * present it is used INSTEAD of `values` (which stays empty), so memory is
   * O(1) per sequence instead of O(count). See `sequenceValueAt`.
   */
  readonly resolve?: (i: number) => string | undefined;
  /**
   * The REAL value behind the text, row by row, for a column another column measures from.
   *
   * `values[i]` holds a date's PRESENTATION: `02/03/2026` in an en locale,
   * `03.02.2026` in a ru one, `March 2` under `format="MMMM D"`. Reading a date
   * back out of that text is guesswork at best and impossible at worst — the
   * last form has thrown the year away. So the column that produced it keeps
   * what it actually generated, and an offset measures from THAT: the variable
   * holds the value, the cell shows a rendering of it.
   *
   * Present only when some `<gen type="date" of="…">` names this column, so a
   * config that uses no offset pays nothing. A cell TDC did not generate as a date — one read
   * from a file, a word in a list — has no instant, and the offset reads its text as ISO.
   * See `instants.ts`.
   */
  readonly instants?: readonly CellInstant[];
  /**
   * The same instants worked out when asked: for a STREAMING column, which has no array, and for
   * a column that takes them from another one — a pool's member, a cell a group moved.
   */
  readonly instantAt?: (i: number) => CellInstant;
  /** A per-row pool's own entry: the table each row built — see `row-pool.ts`. */
  readonly rowPool?: RowPoolAccess;
  /**
   * Row `i`'s list, element by element, for a column that knows its elements better than its
   * printed text does: a per-row pool's field keeps a member value holding a comma as ONE
   * element, where splitting the joined text would make two.
   */
  readonly items?: (i: number) => readonly string[] | undefined;
  /**
   * What a deck chose for row `i` before the value was drawn — a `<mix>`'s case, a number's length
   * group — for a streaming column. A `<distinct>` that draws the cell again stays with it.
   */
  readonly pickAt?: ((i: number) => number | undefined) | undefined;
  /** What the elements of row `i`'s cell were dealt, beside that: `held-elements.ts`. */
  readonly heldAt?: ((i: number) => readonly HeldElement[] | undefined) | undefined;
  /** What each part of row `i`'s cell was dealt, for a member of a `<distinct>`: `dealt-parts.ts`. */
  readonly dealtAt?: (i: number) => readonly DealtPart[] | undefined;
}

/** What one part of a cell was dealt: the case of a `<mix>`, or what a generator made there. */
export interface DealtPart {
  /** The case, the length group of a number or the length of a list; undefined when none was dealt. */
  readonly pick: number | undefined;
  /** What the generator printed; '' for a mix. */
  readonly text: string;
  /** What its elements were dealt; worked out when asked. */
  readonly held?: (() => readonly HeldElement[] | undefined) | undefined;
}

/** Read a sequence's value for row `i` — lazy resolver if present, else array. */
export function sequenceValueAt(seq: Sequence, i: number): string | undefined {
  return seq.resolve ? seq.resolve(i) : seq.values[i];
}

/** The instant behind row `i`'s text, when this column kept one. */
export function sequenceInstantAt(seq: Sequence, i: number): CellInstant {
  return seq.instantAt ? seq.instantAt(i) : seq.instants?.[i];
}

/** Map of materialized sequences, keyed by sequence name. */
export type SequenceRegistry = Readonly<Record<string, Sequence>>;
