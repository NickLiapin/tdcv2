"""Which engine runs a config.

A config does not name an engine — it states a CONSTRAINT, and the router picks the fastest engine
that can honour it. ``mode="memory"`` means the whole run may be held at once; ``mode="disk"``
means it may not, and the choice between the two streaming engines follows from what the config
actually asks for. Naming an engine outright with ``engine="1|2|3"`` is available and skips all of
this, which is what makes it useful for a benchmark and a poor default for everything else.

The interesting decisions are the ones that route a disk-mode config BACK to memory. Each marks
something whose answer depends on the whole column — an interpolated pack address, an exact share
declared inside a pack, a weighted draw of a linked row. Answered a row at a time they do not fail;
they quietly produce data that is wrong in a way nobody notices, which is the worst outcome
available and the reason these checks exist.
"""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass

from ..generators import advanced_regex
from ..model.config import Config, Gen
from ..packs import DataPacks
from ..sequence.composed import uniq_fields, uniq_needs_column

#: How each engine is named next to its number.
ENGINE_LABELS = {1: "in memory", 2: "streaming", 3: "exact, on disk"}


@dataclass(frozen=True)
class EngineChoice:
    """The engine a run uses, and why — what ``check`` prints.

    ``downgraded`` is true when engine 3 was asked for and engine 1 runs the config instead.
    """

    engine: int
    why: str
    downgraded: bool = False

    def describe(self) -> str:
        """One line for ``check``: the engine, its name, and the reason."""
        named = f"engine {self.engine} ({ENGINE_LABELS[self.engine]})"
        if self.downgraded:
            return f"runs on {named}, not engine 3: {self.why}"
        return f"runs on {named}: {self.why}"


def resolve(config: Config, packs: DataPacks | None = None) -> int:
    """The engine a config runs on: 1 in memory, 2 streaming, 3 exact on disk."""
    return explain(config, packs).engine


def is_forced(config: Config) -> bool:
    """Whether ``<env>`` names an engine, by number or by ``mode="stream"``."""
    return _trim_to_none(config.engine) is not None or _trim_to_none(config.mode) == "stream"


def explain(config: Config, packs: DataPacks | None = None) -> EngineChoice:
    """The engine a config runs on, and the reason in words.

    Engine 3 asked for by name runs a config the disk route sends to engine 1 on engine 1, and
    says so. It always did that, silently, at the last moment — the lazy build refused and the
    in-memory engine took over — which left nothing for ``check`` to report and, past the row
    count where a run splits itself into threads, handed each worker a refusal it could not take
    over from. Deciding it here, before the run, is the same answer every implementation gives.
    """
    forced = _trim_to_none(config.engine)
    mode_for_conflict = _trim_to_none(config.mode)
    # `engine=` wins over `mode=` — except when the two contradict. `mode="sequential"`
    # is not a preference about speed, it is a promise that row N is computed after row
    # N-1, which only engine 1 keeps. Letting `engine="2"` override it silently produced
    # the worst possible message: a run failing with "add mode=sequential" to a config
    # that already said it.
    if mode_for_conflict == "sequential" and forced is not None and forced != "1":
        raise ValueError(
            f'engine="{forced}" contradicts mode="sequential": rows must be computed in '
            "order, and only engine 1 does that. Drop one of the two."
        )
    if forced is not None:
        if forced not in ("1", "2", "3"):
            raise ValueError(
                f'invalid engine "{forced}" — expected "1" (in-memory), "2" (streaming), '
                'or "3" (exact-on-disk)'
            )
        if forced == "3":
            disk = _disk_route(config, packs)
            if disk.engine == 1:
                return EngineChoice(1, disk.why, downgraded=True)
        return EngineChoice(int(forced), f'engine="{forced}" on <env>')

    mode = _trim_to_none(config.mode)
    if mode == "memory":
        return EngineChoice(1, 'mode="memory" on <env>')
    # Rows strictly in order, so `prev()` has a previous row. Engine 2 resolves ANY row
    # in O(1) without touching the one before it — that is its design, and it is what
    # this mode cannot be built on. The cost is engine 1's: the run is held in memory.
    if mode == "sequential":
        return EngineChoice(1, 'mode="sequential" on <env>')
    if mode == "stream":
        # The old name for asking for Engine 2 outright, from before mode described the constraint
        # rather than the engine. Kept working; the router is not consulted.
        return EngineChoice(2, 'mode="stream" on <env>')
    if mode is not None and mode != "disk":
        raise ValueError(f'invalid mode "{mode}" — expected "memory", "disk" or "sequential"')
    return _disk_route(config, packs)


def _disk_route(config: Config, packs: DataPacks | None) -> EngineChoice:
    """``mode="disk"``, the default: the fastest engine the config allows, and why."""
    # No mode at all means disk: a config says how big its run is, not how to hold it, and the
    # engine that can stream is the right default for a generator whose whole point is volume.

    # A compound FIELD whose template address names a field. A whole column of that shape streams
    # — each row resolves its own address and draws keyed by the row — but a field of a compound
    # is built with its record, on the in-memory engine's path.
    dynamic = _dynamic_template_owner(config)
    if dynamic is not None:
        return EngineChoice(1, f'"{dynamic}" picks its pack per row')
    # weight= with row= draws a linked record to an exact quota, which needs the global total.
    weighted_row = _gen_anywhere(config, _links_weighted_row)
    if weighted_row is not None:
        return EngineChoice(
            1, f'"{weighted_row}" draws a weighted row of a file (weight= with row=)'
        )
    # A pack generator that declares its own shares used to be routed here, and for a real
    # reason: resolved a row at a time the quota was computed over a single row and every row went
    # to the largest share. The streaming builder plans such a body over the COLUMN now, so the
    # reason is gone — and keeping the rule after the refusal went was worse than nothing, because
    # the config still landed on the engine that holds the whole table. Measured on a 5,000,000-row
    # `hu.person.male.fullName` column: the in-memory engine wanted 2 GB and died under a 512 MB
    # cap, while the streaming path finished the same run inside 512 MB.
    #
    # One shape still belongs here: a body that declares such a share AND carries its own
    # `<valid>`. It used to be left to the streaming builder's refusal, which came at the first
    # row, after every fallback had been passed: the run stopped on a config this engine renders.
    rejecting = _gen_anywhere(config, lambda gen: _rejects_and_apportions(gen, packs, config))
    if rejecting is not None:
        return EngineChoice(
            1, f'"{rejecting}" uses a pack that keeps a share and rejects values (<valid>)'
        )
    # uniq on a DRAWN value takes WITHOUT REPLACEMENT — simple or composed alike — the pool and the
    # taken-set span the whole column, which only the in-memory engine holds.
    uniq = _memory_uniq(config)
    if uniq is not None:
        return EngineChoice(1, uniq)
    pooled = _pooled_uniq_group(config)
    if pooled is not None:
        return EngineChoice(1, pooled)
    # A `type="http"` column streams: the session fetches it batch by batch as the rows are
    # written, so it stays out of this list — the column is never held whole.
    # A column derived from other rows — a running total, a statistic — is refused by name by
    # the streaming builder. Deciding it here keeps that refusal from reaching a parallel worker,
    # which has nothing to fall back to.
    running = _gen_owner(config, lambda gen: gen.type == "running")
    if running is not None:
        return EngineChoice(1, f'"{running}" adds up the rows before it')
    stat = _gen_owner(config, lambda gen: gen.type == "stat")
    if stat is not None:
        return EngineChoice(1, f'"{stat}" is computed over every row')
    # A weighted choice inside an advanced_regex is a quota over the rows that REACH it, and which
    # rows those are is known only as the pattern is walked. No engine builds that a row at a
    # time. It used to be routed to engine 3, whose lazy build refused it and handed the run to the
    # in-memory engine every time: `check` named an engine that never ran, and under --jobs the
    # refusal reached workers that had nowhere to fall back to (#67).
    weighted_choice = _gen_anywhere(config, _has_weighted_choice)
    if weighted_choice is not None:
        return EngineChoice(1, f'"{weighted_choice}" has a weighted choice in advanced_regex')
    exact = _exact_reason(config)
    if exact is not None:
        return EngineChoice(3, exact)
    return EngineChoice(2, "every column can be built one row at a time")


def needs_exact(config: Config) -> bool:
    """Whether disk mode needs the exact engine rather than the streaming one.

    Everything here is a case where a per-row answer and a whole-column answer differ, which is
    any uniqueness but a counter's. Everything else — exact percentages, switch, distinct,
    parent-child — streams.
    A weighted choice inside a pattern is not here: engine 3 cannot build it lazily either, so
    the disk route sends it to engine 1 before this is asked.

    ``uniq`` is here in full, and that is a deliberate cost. A group REARRANGES the columns it
    covers — every column keeps its multiset, so every declared share survives — and that cannot
    be decided a row at a time. The streaming engine could only offer a different answer, and two
    answers from one seed is the thing this whole design exists to prevent.
    """
    return _exact_reason(config) is not None


def _exact_reason(config: Config) -> str | None:
    """Why disk mode needs the exact engine, in words; None when it does not."""
    for spec in config.sequences:
        if uniq_needs_column(spec):
            return f'uniq="true" on "{spec.name}"'
    if config.env_uniq_groups:
        group = ", ".join(f'"{name}"' for name in config.env_uniq_groups[0])
        return f"a <uniq> group over {group}"
    return None


def _gen_anywhere(config: Config, test: Callable[[Gen], bool]) -> str | None:
    """The first sequence holding a ``<gen>`` that passes, wherever in it the ``<gen>`` is
    written: its own gen, a compound's fields and parts, an ``if=`` branch, and every case of a
    ``<mix>`` or a ``<switch>`` at any depth.

    Every place, because every place is built the same way — the lazy builder refuses the
    generator wherever it meets it. Checking only the column's own gen and a compound's fields
    left a weighted choice inside a ``<mix>`` case routed to engine 2, where it failed under
    --jobs exactly as the top-level one did.
    """

    def holds(gen: Gen | None) -> bool:
        return gen is not None and test(gen)

    def in_switch(sw) -> bool:
        return any(in_case(entry.value) for entry in sw.entries) or in_case(sw.fallback)

    def in_case(body) -> bool:
        if body is None:
            return False
        for part in body.parts:
            if holds(part.gen):
                return True
            if part.mix is not None and any(in_case(inner) for inner in part.mix.cases):
                return True
            if part.switch is not None and in_switch(part.switch):
                return True
        return False

    for spec in config.sequences:
        if (
            holds(spec.gen)
            or any(holds(f.gen) for f in spec.fields or [])
            or any(
                holds(item.gen) or (item.field is not None and holds(item.field.gen))
                for item in spec.items or []
            )
            or any(holds(b.gen) for b in spec.branches or [])
            or (spec.mix is not None and any(in_case(c) for c in spec.mix.cases))
            or (spec.switch_spec is not None and in_switch(spec.switch_spec))
        ):
            return spec.name
    return None


def _has_weighted_choice(gen: Gen) -> bool:
    """A weighted choice in an advanced_regex."""
    return gen.type == "advanced_regex" and advanced_regex.has_weighted_choice(gen.attr("value"))


def _links_weighted_row(gen: Gen) -> bool:
    """A ``<gen type="file">`` that combines ``weight=`` and ``row=``."""
    return (
        gen.type == "file"
        and _trim_to_none(gen.attrs.get("weight")) is not None
        and _trim_to_none(gen.attrs.get("row")) is not None
    )


def _rejects_and_apportions(gen: Gen, packs: DataPacks | None, config: Config) -> bool:
    """A pack whose body both rejects values with a ``<valid>`` of its own and has a share to
    keep. The share is planned over the whole column and a rejected row is drawn again after it,
    and that order has no form a row at a time.
    """
    if gen.type != "template" or packs is None:
        return False
    path = gen.attr("value")
    if _is_dynamic(path):
        return False
    locale = gen.attrs.get("local") or config.locale
    try:
        if not packs.exists(path, locale):
            return False
        entry = packs.load(path, locale)
        return (
            entry.is_generator
            and _rejects_values(entry.generator or "")
            and _needs_whole_column(packs, path, locale)
        )
    except (ValueError, OSError):
        return False  # a pack nobody can read is the build's to report


def _rejects_values(body: str) -> bool:
    """Does a generator body carry a ``<valid>``? A lone ``<gen>`` has nowhere to put one."""
    from ..parser import config_builder

    if "<valid" not in body:
        return False
    try:
        return config_builder.parse_pack_body(body).validate is not None
    except (ValueError, AttributeError):
        return False


def _memory_uniq(config: Config) -> str | None:
    """Any ``uniq="true"`` the exact engine cannot lay out, in words.

    A single drawn value — alone or with literals glued to it — is taken from a pool without
    replacement, and the pool and the taken-set span the whole column. A compound is laid out on
    disk from its lists of values, so a field that is not a ``text`` list and a compound under a
    ``parent=`` have nothing to lay out from. Both used to be named for the exact engine, whose
    build refused them and handed the run to this one in silence — and past the row count where a
    run splits into parts, the parts had nowhere to hand it.
    """
    for spec in config.sequences:
        if not uniq_needs_column(spec):
            continue
        fields = uniq_fields(spec)
        if not fields:
            return f'uniq="true" on "{spec.name}"'
        if spec.parent is not None:
            return f'uniq="true" on "{spec.name}", which has a parent='
        other = next((f for f in fields if f.gen.type != "text"), None)
        if other is not None:
            return f'uniq="true" on "{spec.name}", whose field "{other.name}" is not a text list'
    return None


def _pooled_uniq_group(config: Config) -> str | None:
    """A ``<uniq>`` group over references to a pool. The group rearranges which member each row
    takes, and every row's pick has to be known for that.
    """
    references = {s.name for s in config.sequences if s.gen is not None and s.gen.type == "pool"}
    for group in config.env_uniq_groups:
        for name in group:
            if name in references:
                return f'a <uniq> group over "{name}", which takes members of a pool'
    return None


def _has_percent(gen: Gen) -> bool:
    return bool(gen.attrs.get("percent"))


def _needs_whole_column(packs: DataPacks, path: str, locale: str) -> bool:
    """Whether a pack GENERATOR apportions a share over the whole column.

    Two ways to earn it.

    A ``percent=`` anywhere in a generator's body — on its ``<mix>``, on a ``<gen>``, on a compound
    field — makes its quota a property of the run rather than of a row.

    And a body that DRAWS from a weighted list, which the body does not say. A weighted list is
    laid out to an exact Hamilton quota over the run, so each value takes its measured share of the
    rows; asked for one row, that plan is computed over a column of one and the row goes to the
    largest share, every time, for every seed. Twelve shipped full-name packs were in that state —
    ``hu.person.male.fullName`` returned the same name on all forty rows of a forty-row run —
    because the body says ``value="hu.person.lastName"`` and nothing in that line says the list on
    the other end carries weights.

    Only a generator is ever marked. A weighted list drawn DIRECTLY by a config is not this
    problem: the streaming engine lays one out across the column already, and marking it here
    would take `en.person.lastName` off the streaming engines for nothing. The weighted leaf
    matters one level down, inside a body, which is what ``_draws_whole_column`` is for.

    The router asks this before sending a config to an engine that resolves one row at a time.
    """
    entry = packs.load(path, locale)
    if not entry.is_generator:
        return False
    return _body_needs_whole_column(packs, entry.generator or "", locale, frozenset({path}))


def _body_needs_whole_column(
    packs: DataPacks, body: str, locale: str, seen: frozenset[str]
) -> bool:
    """The share test over one generator body: its own ``percent=``, or what it draws from."""
    from ..parser import config_builder

    try:
        composed = config_builder.parse_pack_body(body)
    except (ValueError, AttributeError):
        # A single bare <gen>: it declares a share only through its own percent=.
        return "percent=" in body

    for spec in composed.sequences:
        if spec.is_mix and spec.mix.percent and spec.mix.percent.strip():
            return True
        for gen in [spec.gen, *(f.gen for f in _fields_of(spec))]:
            if gen is None:
                continue
            if _has_percent(gen):
                return True
            if _draws_whole_column(packs, gen, locale, seen):
                return True
    return False


def _draws_whole_column(packs: DataPacks, gen, locale: str, seen: frozenset[str]) -> bool:
    """Does a ``<gen>`` in a pack body reach a weighted list, directly or through another pack?"""
    if gen.type != "template":
        return False
    target = gen.attrs.get("value", "")
    if not target or _is_dynamic(target) or target in seen:
        return False  # `target in seen` is the cycle guard; the pack loader reports the cycle
    inner = gen.attrs.get("local") or locale
    try:
        if not packs.exists(target, inner):
            return False
        entry = packs.load(target, inner)
        # HERE a weighted list is the leaf the walk is looking for — it is the thing the body
        # draws from, and its quota is what the body inherits.
        if entry.weighted:
            return True
        if not entry.is_generator:
            return False
        return _body_needs_whole_column(packs, entry.generator or "", inner, seen | {target})
    except (ValueError, OSError):
        return False


def _is_dynamic(value: str) -> bool:
    """``common.vehicle.model.${{Brand}}`` — an address that is not known until the row is."""
    return "${{" in value


def _dynamic_template_owner(config: Config) -> str | None:
    """The first compound holding a field whose ``<gen type="template">`` address names a field."""
    for spec in config.sequences:
        for f in _fields_of(spec):
            if f.gen is not None and f.gen.type == "template" and _is_dynamic(f.gen.attr("value")):
                return spec.name
    return None


def _gen_owner(config: Config, test: Callable[[Gen], bool]) -> str | None:
    """The first sequence holding a ``<gen>`` — simple or a compound's field — that passes."""
    for spec in config.sequences:
        if spec.gen is not None and test(spec.gen):
            return spec.name
        for f in _fields_of(spec):
            if f.gen is not None and test(f.gen):
                return spec.name
    return None


def _fields_of(spec):
    """A compound's fields, or nothing — a simple sequence has none rather than an empty list."""
    return spec.fields if spec.is_compound and spec.fields else []


def _trim_to_none(value: str | None) -> str | None:
    if value is None:
        return None
    trimmed = value.strip()
    return trimmed or None
