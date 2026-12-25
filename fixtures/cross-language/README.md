# Cross-Language Determinism Fixtures

This directory contains implementation-neutral fixtures for all future TDC
ports. TypeScript is the reference implementation; Python and Java must read the
same files and reproduce the same values byte-for-byte.

## Files

- `manifest.json` lists runtime DSL fixtures and their expected output files.
- `prng-vectors.json` stores the first PRNG values for stable seed strings.
- `hamilton-vectors.json` stores exact percentage-distribution outputs.
- `pack-locales.json` lists the locale codes a data-pack address may begin with.
- `deck-vectors.json` stores the deck every exact share is dealt from: the window
  key, how each kind of weight (a `percent=` mask, a plain list, decimal cells, a
  pack's line counts) becomes integers, the shape `{a, S, W, q}` they give, the
  rescale of a deck heavier than 2^30 seats, the order in which one window hands out
  its cards so that every ten rows keep the shares (`evenSlots`), what a deck deals at
  rows on window boundaries, the repeat slot arithmetic over the lengths deck, and the
  one-window deck a uniq member is dealt from (`wholeRun`). Regenerate with
  `npx tsx scripts/deck-vectors.ts` from `typescript/`.
- `math-vectors.json` stores what every function of the expression language returns
  at 605 awkward arguments — next to zeros and poles, and very far out. `value` is
  the double every implementation has to return, bit for bit; `nearest` is the
  double nearest the true answer, worked out by mpmath, and the reference is held
  to 4 ulp of it. Regenerate `value` with `node scripts/math-vectors.mjs` from
  `typescript/`, after a build.
- `filter-vectors.json` stores what each `${{X|filter}}` makes of a value, and
  `number-vectors.json` the text a double is printed as — ECMAScript's
  `Number.prototype.toString`, the one rule for every place a number becomes
  text. A double is given there by its 64 bits, so no parser stands between the
  vector and the printer. Its `reads` are the way back, `Number(text)`. Regenerate
  with `npm run fixtures:filters` and `npm run fixtures:numbers`.
- `range-vectors.json` stores which number of a range the draws made for it name,
  for ranges of more numbers than one draw has values. Regenerate with
  `npm run fixtures:ranges`.
- `quick-vectors.json` stores the quick API's values — the one-call, no-config
  surface — including a 600-value draw that crosses the 512-row batch boundary,
  draws under five locales, and the messages the API raises when it cannot draw
  at all.
- `http-vectors.json` stores the two numbers a service recomputes: the request
  signature and the derived `X-TDC-Seed`. Unlike the rest, these leave the
  repository — a service written by a user checks one signature and cannot tell
  which runtime sent the request, so a port that drifts here is not a portability
  bug but a 401 in somebody else's deployment.
- `diagnostics/*.json` holds configs and the diagnostics the reference reports for
  each: severity, code and position, in report order (see `diagnostics/README.md`).
- `diagnostic-text.json` holds what each of those diagnostics SAYS — message, hint
  and did-you-mean, word for word — keyed `file/case`. Generated with the codes by
  `npm run diagnostics:update`.
- `runtime/*.tdc` contains focused DSL fixtures for newer runtime features.
- `expected/*.out` contains byte-exact output for `runtime/*.tdc`.

## Rules For Future Ports

1. Run every PRNG vector exactly as written.
2. Run every Hamilton vector with the listed seed, count, values, and percents.
   Run every deck vector as written; a row's value must never depend on how many
   rows the run has — except in a column that takes part in a uniq, which is
   dealt whole-run over its population (the `wholeRun` vectors).
3. Render every runtime fixture from `manifest.json` with the listed
   `fixedNow` timestamp.
4. Reproduce every quick vector. The batch size, the `#<batch>` derived seed and
   the shape of the synthesised config are part of the contract, not an
   implementation detail: a value below 512 can agree while everything after it
   disagrees, which is why one vector deliberately runs past that line.
5. Run every `addresses` vector under the `locale` it names. An implementation
   that ignored the locale outright once passed this whole file, because all
   nine vectors said `en`. An address that names its own pack — `ru.person.…`,
   `usa.docs.…` — outranks the locale rather than being read beneath it.
6. Raise every `diagnostics` vector's message for the address it names. Where
   `verbatim` is true the wording is the contract, character for character;
   where it is false the message may be worded to suit the platform but must
   still carry every fragment in `contains` and none of those in `absent`. These
   sentences were written five times independently and converged by hand, which
   is exactly the kind of agreement that does not survive on its own.
7. Word every diagnostic as `diagnostic-text.json` does, for every case in
   `diagnostics/`, substituting the case's data folder for `{data}` and the working
   directory for `{cwd}`. A case that does not parse has no entry to match: the
   parser runtime each language links words a syntax error its own way.
8. Treat expected output files as binary text fixtures. Do not trim trailing
   whitespace or normalize newlines.

If a language cannot pass these fixtures, it is not compatible with the
TypeScript reference implementation yet.
