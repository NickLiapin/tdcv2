"""The parse tree into the model the engines work from.

Structure only: what shape each sequence is, which attributes it carries, how the output block is
laid out. Nothing here decides what a value will be — that is the engines' job, and keeping the
two apart is what lets three engines share one reading of a config.
"""

from __future__ import annotations

from ..lib.text import trim
from ..model.config import (
    AssertSpec,
    Branch,
    Case,
    CasePart,
    Config,
    ConstantField,
    DataPart,
    Field,
    Fixtures,
    Gen,
    Group,
    GroupLifetime,
    Item,
    Line,
    Mix,
    PoolSpec,
    RowPoolSpec,
    SequenceSpec,
    Switch,
    SwitchEntry,
)
from ..sequence.row_link_scope import mark_group_links
from ..sequence.row_pool_count import declares_lifetime, parse_row_pool_count
from . import paired_data
from .generated.TDCParser import TDCParser

DEFAULT_COUNT = 10
DEFAULT_LOCALE = "en"
DEFAULT_INJECT = "${{%}}"
DEFAULT_REGEX_MAX_LENGTH = 1000

# The fixture blocks, in the order they are declared on `<env>`.
_FIXTURE_TAGS = (
    "before",
    "after",
    "before_block",
    "after_block",
    "delimiter_block",
    "before_line",
    "after_line",
    "delimiter_line",
)


def gen_element(child):
    """A ``<gen>``, whichever way it was punctuated.

    Four of the five implementations only ever looked for the SELF-CLOSING form, so
    ``<gen type="text" value="a,b"></gen>`` — the ordinary alternative spelling — was
    not seen as a generator at all, and the sequence was blamed for having none:
    "has no <gen> child", about a <gen> standing in plain sight.
    """
    el = child.selfClosingElement() or child.openCloseElement()
    return el if el is not None and el.name.text == "gen" else None


def build(document: TDCParser.DocumentContext, default_locale: str | None = None) -> Config:
    """The whole config, as the engines need it.

    ``default_locale`` fills in for a config that declares no ``<env local="…">`` — it comes from
    the project's ``tdcv2.config.json``, and it is a DEFAULT, never an override. Letting it beat
    what the config declares would make a config that says ``local="ru"`` produce English wherever
    a config file existed, which ``init`` always writes.
    """
    tdc = find_element(document, "tdc")
    if tdc is None:
        raise ValueError("document has no <tdc> root element")

    env = find_element(tdc.content(), "env")
    env_attrs = {} if env is None else attributes(env.attr())
    # regex_max_length sits on <tdc>, not <env>: it is a safety limit for the whole document
    # rather than a property of one run's data.
    regex_max_length = _regex_max_length(attributes(tdc.attr()).get("regex_max_length"))

    count = DEFAULT_COUNT
    raw_count = env_attrs.get("count")
    if raw_count is not None:
        count = int(raw_count.strip())

    sequences: list[SequenceSpec] = []
    fixtures: dict[str, list[Line]] = {tag: [] for tag in _FIXTURE_TAGS}
    env_uniq: list[list[str]] = []
    env_distinct: list[list[str]] = []
    pools: list[PoolSpec] = []
    asserts: list[AssertSpec] = []

    if env is not None:
        for child in env.content().element():
            # Written `<assert …/>`, or `<assert …></assert>`, which used to be skipped in
            # silence: the run printed rows its own assertion refused.
            open_el = child.openCloseElement()
            either = open_el or child.selfClosingElement()
            if either is not None and either.name.text == "assert":
                attrs = attributes(either.attr())
                asserts.append(
                    AssertSpec(
                        that=attrs.get("that", ""),
                        says=attrs.get("says", ""),
                        each=attrs.get("each", ""),
                    )
                )
                continue
            if open_el is None:
                continue
            tag = open_el.name.text
            if tag == "sequence":
                sequences.append(_sequence(open_el))
            elif tag == "mix":
                sequences.append(_mix_sequence(open_el))
            elif tag == "switch":
                sequences.append(_switch_sequence(open_el))
            elif tag in ("uniq", "distinct"):
                # A wrapper says what must hold BETWEEN sequences; its children are ordinary
                # sequences and are declared as such.
                group = _wrapped_sequences(open_el, sequences)
                if len(group) >= 2:
                    (env_uniq if tag == "uniq" else env_distinct).append(group)
            elif tag == "pool":
                # A per-row pool is not a table of the run: it stands among the sequences, where
                # it is built for each row after the columns above it.
                if declares_lifetime(attributes(open_el.attr())):
                    row_pool = _row_pool(open_el)
                    if row_pool.name:
                        sequences.append(SequenceSpec(row_pool.name, row_pool=row_pool))
                else:
                    pools.append(_pool(open_el))
            elif tag in _FIXTURE_TAGS:
                fixtures[tag] = _lines(open_el.content())

    block = find_element(tdc.content(), "block")
    if block is None:
        raise ValueError("<tdc> has no <block> child — nothing to render")

    mark_group_links(sequences)
    return Config(
        count=count,
        seed=env_attrs.get("seed", ""),
        locale=env_attrs.get("local", default_locale or DEFAULT_LOCALE),
        inject=env_attrs.get("inject", DEFAULT_INJECT),
        regex_max_length=regex_max_length,
        sequences=sequences,
        block=_lines(block.content()),
        fixtures=Fixtures(**fixtures),
        mode=env_attrs.get("mode"),
        engine=env_attrs.get("engine"),
        env_uniq_groups=env_uniq,
        env_distinct_groups=env_distinct,
        pools=pools,
        asserts=asserts,
    )


def _pool(node) -> PoolSpec:
    """A ``<pool>``, read with the very same walk its enclosing ``<env>`` gets.

    That is the whole design in one function: nothing here knows what a member is, because a
    member of a pool is a member of an ``<env>``. Lenient about a missing name or an unreadable
    count — the validator is what says so, and declaring the failure twice lets the two drift.
    """
    attrs = attributes(node.attr())
    raw = (attrs.get("count") or "").strip()
    try:
        count = int(raw)
    except ValueError:
        count = 0

    sequences, uniq, distinct = columns_of(node)
    return PoolSpec(
        name=attrs.get("name", ""),
        count=count,
        sequences=sequences,
        uniq_groups=uniq,
        distinct_groups=distinct,
    )


def _row_pool(node) -> RowPoolSpec:
    """A ``<pool per="row">``: its body read exactly as a run-wide pool's, its count per row.

    A count the validator refused (TDC318) reads as no count at all, so the pool is empty rather
    than guessed at.
    """
    attrs = attributes(node.attr())
    sequences, uniq, distinct = columns_of(node)
    per = (attrs.get("per") or "").strip()
    renew = attrs.get("renew")
    # `renew=` first: with both written the validator refuses the pool (TDC322), and a refused
    # config never reaches here.
    lifetime = (
        GroupLifetime("renew", expr=renew.strip())
        if renew is not None
        else GroupLifetime("per", column=per)
        if per not in ("", "row")
        else None
    )
    return RowPoolSpec(
        name=(attrs.get("name") or "").strip(),
        count=parse_row_pool_count(attrs.get("count")),
        sequences=sequences,
        uniq_groups=uniq,
        distinct_groups=distinct,
        lifetime=lifetime,
    )


def columns_of(node) -> tuple[list[SequenceSpec], list[list[str]], list[list[str]]]:
    """The columns of a pool, or of an ``<env>``, and its ``<uniq>``/``<distinct>`` groups, in
    declaration order."""
    sequences: list[SequenceSpec] = []
    uniq: list[list[str]] = []
    distinct: list[list[str]] = []
    for child in node.content().element():
        open_el = child.openCloseElement()
        if open_el is None:
            continue
        tag = open_el.name.text
        if tag == "sequence":
            sequences.append(_sequence(open_el))
        elif tag == "mix":
            sequences.append(_mix_sequence(open_el))
        elif tag == "switch":
            sequences.append(_switch_sequence(open_el))
        elif tag in ("uniq", "distinct"):
            group = _wrapped_sequences(open_el, sequences)
            if len(group) >= 2:
                (uniq if tag == "uniq" else distinct).append(group)
    mark_group_links(sequences)
    return sequences, uniq, distinct


def _wrapped_sequences(wrapper, sequences: list[SequenceSpec]) -> list[str]:
    """The members inside an env-level ``<uniq>`` or ``<distinct>``, declared as they go.

    Wrapping changes what must hold between them, not what they are, so each is built exactly as
    it would have been on its own and the wrapper keeps only the names.

    A ``<mix>`` is a member like any other: a group rearranges whole columns between rows, and a
    mix keeps its value multiset whatever the order, so its percentages survive the move. A
    ``<switch>`` joins too, but the group may only move its value between rows that share a
    subject — see ``sequence/uniq_blocks.py``.
    """
    names: list[str] = []
    for inner in wrapper.content().element():
        open_el = inner.openCloseElement()
        if open_el is None:
            continue
        tag = open_el.name.text
        if tag == "sequence":
            spec = _sequence(open_el)
        elif tag == "mix":
            spec = _mix_sequence(open_el)
        elif tag == "switch":
            spec = _switch_sequence(open_el)
        else:
            continue
        sequences.append(spec)
        if spec.name:
            names.append(spec.name)
    return names


def _is_true(raw: str | None) -> bool:
    """A boolean attribute, read the way every other one in the DSL is read.

    ``uniq`` alone used to be compared against the bare literal ``"true"`` while the validator
    lowercased it first, so ``uniq="True"`` passed validation as a uniqueness promise and then
    did nothing — a column with duplicates that ``check`` had already called valid.
    """
    return (raw or "").strip().lower() == "true"


def _sequence(element) -> SequenceSpec:
    attrs = attributes(element.attr())
    name = attrs.get("name")
    parent = attrs.get("parent")

    gens: list[dict[str, str]] = []
    distinct_groups: list[list[str]] = []
    # The body in source order, kept beside `gens` so the ordinary shapes are read exactly as
    # they were and only a body that composes takes the new path.
    items: list[Item] = []
    # The constant fields as a body with if= branches reads them, by `constant_field_name`.
    constants: list[ConstantField] = []
    saw_data = False
    unnamed_gens = 0

    for child in element.content().element():
        data_el = child.dataElement()
        constant = None if data_el is None else constant_field_name(data_el)
        if constant is not None:
            # A constant field, paired or self-closing: `<data name="e"/>` has the empty text.
            saw_data = True
            text = (
                paired_data.restore(data_el.dataContent().getText())
                if isinstance(data_el, TDCParser.DataWithBodyContext)
                else ""
            )
            constants.append(ConstantField(constant, text))
            items.append(Item(text=text, constant_name=constant))
            continue
        if isinstance(data_el, TDCParser.DataWithBodyContext):
            text = paired_data.restore(data_el.dataContent().getText())
            # An empty <data></data> adds nothing, so it composes nothing: the body keeps the
            # shape it has without it, as in the reference. A single space is text, and does.
            if text:
                saw_data = True
                items.append(Item(text=text))
            continue

        self_el = gen_element(child)
        if self_el is not None:
            gen_attrs = attributes(self_el.attr())
            item, unnamed_gens = _item_of(gen_attrs, unnamed_gens)
            items.append(item)
            gens.append(gen_attrs)
            continue
        open_el = child.openCloseElement()
        if open_el is not None and open_el.name.text == "distinct":
            # A <distinct> wrapper holds gens that must differ from each other within one row.
            # Its children are ordinary fields; the wrapper only records the constraint.
            group: list[str] = []
            for inner in open_el.content().element():
                inner_gen = gen_element(inner)
                if inner_gen is not None:
                    gen_attrs = attributes(inner_gen.attr())
                    item, unnamed_gens = _item_of(gen_attrs, unnamed_gens)
                    items.append(item)
                    gens.append(gen_attrs)
                    field_name = gen_attrs.get("name")
                    if field_name:
                        group.append(field_name)
            # A group of one carries no constraint — there is nothing for it to differ from.
            if len(group) >= 2:
                distinct_groups.append(group)

    # A <compute> sequence derives its value instead of drawing one, so it has no <gen> at all.
    # This is how a check digit lives as editable pack data rather than as engine code.
    compute = find_element(element.content(), "compute")
    if compute is not None:
        return SequenceSpec(name=name, parent=parent, compute=compute)

    if not gens:
        raise ValueError(f'sequence "{name}" has no <gen> child')

    # Conditional first, exactly as the reference orders it: gens carrying `if` are branches,
    # and a branch has no need of a name.
    if any("if" in g for g in gens):
        branches = []
        for g in gens:
            gen_attrs = dict(g)
            # `if` is the branch's condition, not a setting the generator should see.
            condition = gen_attrs.pop("if", None)
            branches.append(Branch(condition, Gen(gen_attrs.get("type", ""), gen_attrs)))
        # A named <data> beside the branches is a constant field, as in any other body.
        return SequenceSpec(
            name=name, parent=parent, branches=branches, constants=constants or None
        )

    # Composed when the body is not simply one unnamed gen or a set of named ones: the unnamed
    # gens and the literals build the sequence's own value and the named ones stay fields beside
    # it. Checked before compound, because a body with both readings is the composed one — that is
    # where ${{Name}} gets a value.
    if saw_data or (unnamed_gens > 0 and len(gens) > 1):
        return SequenceSpec(
            name=name,
            parent=parent,
            items=items,
            distinct_groups=distinct_groups or None,
            uniq=_is_true(attrs.get("uniq")),
        )

    # Compound when there is more than one gen, or when the only one is named — the second case
    # lets a one-field compound be written deliberately.
    if len(gens) > 1 or "name" in gens[0]:
        fields = [Field(g["name"], Gen(g.get("type", ""), g)) for g in gens if g.get("name")]
        return SequenceSpec(
            name=name,
            parent=parent,
            fields=fields,
            distinct_groups=distinct_groups or None,
            uniq=_is_true(attrs.get("uniq")),
        )

    # `uniq` travels to the simple shape too — a draw without replacement
    # (sequence/uniq_simple.py); dropping it silently was the bug that made
    # 100 "unique" names repeat.
    return SequenceSpec(
        name=name,
        parent=parent,
        gen=Gen(gens[0].get("type", ""), gens[0]),
        uniq=_is_true(attrs.get("uniq")),
    )


def _item_of(attrs: dict[str, str], unnamed: int) -> tuple[Item, int]:
    """One ``<gen>`` as a body item: a field when named, a drawn part otherwise."""
    gen = Gen(attrs.get("type", ""), attrs)
    field_name = attrs.get("name")
    if field_name:
        return Item(field=Field(field_name, gen)), unnamed
    return Item(gen=gen), unnamed + 1


def _mix_sequence(element) -> SequenceSpec:
    """A standalone ``<mix name="…">`` in ``<env>`` is a sequence in its own right."""
    attrs = attributes(element.attr())
    return SequenceSpec(name=attrs.get("name"), parent=attrs.get("parent"), mix=_mix(element))


def _mix(element) -> Mix:
    attrs = attributes(element.attr())
    cases = [
        _case(child.openCloseElement())
        for child in element.content().element()
        if child.openCloseElement() is not None and child.openCloseElement().name.text == "case"
    ]
    return Mix(attrs.get("percent"), attrs.get("flag"), cases)


def _case(element) -> Case:
    """A case body: literal text, generators and nested mixes, concatenated in order."""
    parts: list[CasePart] = []
    for child in element.content().element():
        data = child.dataElement()
        if isinstance(data, TDCParser.DataWithBodyContext):
            parts.append(CasePart(text=paired_data.restore(data.dataContent().getText())))
            continue
        self_el = child.selfClosingElement()
        if self_el is not None and self_el.name.text == "gen":
            gen_attrs = attributes(self_el.attr())
            parts.append(CasePart(gen=Gen(gen_attrs.get("type", ""), gen_attrs)))
            continue
        open_el = child.openCloseElement()
        if open_el is not None and open_el.name.text == "mix":
            parts.append(CasePart(mix=_mix(open_el)))
        elif open_el is not None and open_el.name.text == "switch":
            parts.append(CasePart(switch=_switch_body(open_el)))
    return Case(parts, attributes(element.attr()).get("anomaly") == "true")


def _switch_body(element) -> Switch:
    """The body of a ``<switch on="…">`` — its subject, entries and fallback.

    Shared by the env-level form, which becomes a column, and the form written inside a
    ``<case>``, which contributes a value. One reader, so the two cannot drift apart.
    """
    entries: list[SwitchEntry] = []
    fallback: Case | None = None

    for child in element.content().element():
        map_el = child.mapElement()
        if map_el is not None:
            entries.extend(_map_entries(_map_text(map_el)))
            continue
        open_el = child.openCloseElement()
        if open_el is None:
            continue
        if open_el.name.text == "case":
            keys = _split_keys(attributes(open_el.attr()).get("is", ""))
            if keys:
                entries.append(SwitchEntry(keys, _case(open_el)))
        elif open_el.name.text == "default":
            fallback = _case(open_el)

    return Switch(attributes(element.attr()).get("on", ""), entries, fallback)


def _switch_sequence(element) -> SequenceSpec:
    attrs = attributes(element.attr())
    return SequenceSpec(
        name=attrs.get("name"),
        parent=attrs.get("parent"),
        switch_spec=_switch_body(element),
    )


def _map_entries(text: str) -> list[SwitchEntry]:
    """A ``<map>`` body: ``KEY:VALUE`` entries separated by commas, multi-key via ``|``."""
    out: list[SwitchEntry] = []
    for raw_row in text.split(","):
        row = trim(raw_row)
        if not row or ":" not in row:
            continue
        key_part, _, value = row.partition(":")
        keys = _split_keys(key_part)
        if keys:
            out.append(SwitchEntry(keys, Case([CasePart(text=trim(value))], False)))
    return out


def _split_keys(raw: str) -> list[str]:
    return [key.strip() for key in raw.split("|") if key.strip()]


def _map_text(element) -> str:
    """The raw body of a ``<map>``; a self-closing one carries none."""
    if isinstance(element, TDCParser.MapWithBodyContext):
        return element.mapContent().getText()
    return ""


def _lines(content) -> list:
    """The ``<line>``s and ``<group>``s of a block, a fixture or a group, in order."""
    out: list = []
    if content is None:
        return out
    for child in content.element():
        open_el = child.openCloseElement()
        if open_el is not None and open_el.name.text == "group":
            group_attrs = attributes(open_el.attr())
            out.append(
                Group(_lines(open_el.content()), group_attrs.get("if"), group_attrs.get("each"))
            )
            continue
        if open_el is None or open_el.name.text != "line":
            continue
        parts: list[DataPart] = []
        for inner in open_el.content().element():
            data = inner.dataElement()
            if isinstance(data, TDCParser.DataWithBodyContext):
                data_attrs = attributes(data.attr())
                parts.append(
                    DataPart(
                        paired_data.restore(data.dataContent().getText()),
                        data_attrs.get("if"),
                        data_attrs.get("name"),
                        data_attrs.get("type"),
                    )
                )
        line_attrs = attributes(open_el.attr())
        out.append(Line(parts, line_attrs.get("if"), line_attrs.get("each")))
    return out


def body_sequences(body) -> list[SequenceSpec]:
    """Every sequence an ``<env>``-shaped body declares, in the order of the file: what a pack
    generator is made of.

    A ``<mix>`` and a ``<switch>`` stand beside the sequences and are read by name as they are. A
    sequence with nothing in it that makes a value declares no name, so a text that prints it is
    told so.
    """
    sequences: list[SequenceSpec] = []
    for child in body.content().element():
        open_el = child.openCloseElement()
        tag = None if open_el is None else open_el.name.text
        if tag == "sequence" and _makes_a_value(open_el):
            sequences.append(_sequence(open_el))
        elif tag == "mix":
            sequences.append(_mix_sequence(open_el))
        elif tag == "switch":
            sequences.append(_switch_sequence(open_el))
        elif tag in ("uniq", "distinct"):
            sequences.extend(body_sequences(open_el))
    mark_group_links(sequences)
    return [spec for spec in sequences if spec.name]


def _makes_a_value(sequence) -> bool:
    distinct = find_element(sequence.content(), "distinct")
    return (
        find_element(sequence.content(), "compute") is not None
        or _holds_gen(sequence)
        or (distinct is not None and _holds_gen(distinct))
    )


def _holds_gen(parent) -> bool:
    return any(gen_element(child) is not None for child in parent.content().element())


# ── plumbing ────────────────────────────────────────────────────────────────────────────────


def attributes(attrs) -> dict[str, str]:
    """An element's attributes, with the lexer's quotes stripped."""
    out: dict[str, str] = {}
    for attr in attrs:
        raw = attr.attrValue.text
        out[attr.attrName.text] = raw[1:-1]
    return out


def constant_field_name(data) -> str | None:
    """The field name of a ``<data>`` inside a ``<sequence>``, when it is a constant field.

    The one rule every reader of a sequence body applies — the validator declaring
    ``Seq.field``, the builder registering the column — so the two cannot disagree: a ``<data>``
    whose ``name=`` is not blank is a constant field, under that name trimmed. ``<data name="x"/>``
    is one too, with empty text. They used to differ: the validator trimmed and skipped the
    self-closing form while the builder did neither, so ``${{Seq.x}}`` passed ``check`` and found
    no column, or the other way round.
    """
    name = (attributes(data.attr()).get("name") or "").strip()
    return name or None


def find_element(parent, name: str):
    """The first child element with this tag name, at one level down."""
    if parent is None:
        return None
    elements = parent.element() if hasattr(parent, "element") else []
    for child in elements:
        open_el = child.openCloseElement()
        if open_el is not None and open_el.name.text == name:
            return open_el
    return None


def _regex_max_length(raw: str | None) -> int:
    if raw is None or not raw.strip():
        return DEFAULT_REGEX_MAX_LENGTH
    try:
        value = int(raw.strip())
    except ValueError:
        return DEFAULT_REGEX_MAX_LENGTH
    return value if value > 0 else DEFAULT_REGEX_MAX_LENGTH
