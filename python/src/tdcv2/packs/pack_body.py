"""The body of a pack that ships a rule rather than a list, read and checked.

Two shapes: one ``<gen>`` standing alone, or local sequences and a ``<data>`` text that joins them,
with an optional ``<valid>``. It is written in the language of a config and read by the same parser,
so a pack author needs no second dialect.

Everything a body may not say is refused here, before a run, so ``check`` and the run agree. Whether
the packs it draws from exist, and whether one of them leads back to this one, is a question about
other files: see ``pack_reach``.
"""

from __future__ import annotations

from collections.abc import Iterator
from dataclasses import dataclass
from itertools import chain
from typing import Any, NamedTuple

from ..format import interpolate
from ..generators import advanced_regex
from ..lib.text import trim
from ..model.config import Gen, SequenceSpec
from ..parser import config_builder, facade, paired_data
from ..parser.config_builder import attributes
from ..parser.generated.TDCParser import TDCParser
from . import body_walk

#: What the ENGINE reads off the calling ``<gen type="template">``, or refuses on every ``<gen>``.
#: Anything else on it is a parameter of the pack.
#:
#: One list for the three who ask: the run, which takes the rest for parameters; the validator,
#: which calls the rest a mistake unless the pack declares it; and the check below, that a pack
#: declares no parameter nobody could set. There used to be three, and they disagreed.
ENGINE_ATTRIBUTES = frozenset(
    {
        "type",
        "value",
        "local",
        "name",
        "if",
        "comment",
        "anomaly",
        "anomaly_factor",
        "anomaly_flag",
        "missing",
        "missing_as",
        "missing_when",
        "mask",
        "case",
        "order",
        "cycle",
        # Several values in one row, and what is done with the list.
        "repeat",
        "separator",
        "distinct",
        "lengths",
        "accumulate",
        # Refused on every <gen>, with a note saying what was meant instead.
        "parent",
        "count",
        "flag",
        "phase",
    }
)

#: Generator types a pack may use as its whole body.
#:
#: A pack is a value, so its body may only be something that PRODUCES one on its own. What is
#: missing from this list is what makes it worth having: ``file`` would read a path relative to
#: nothing in particular, ``http`` would put a network call behind an address that looks like a word
#: list, and ``template`` alone would be another name for the pack it draws from.
_PRIMITIVE_TYPES = (
    "text",
    "number",
    "regex",
    "advanced_regex",
    "symbol",
    "date",
)

#: A counter numbers the rows of a column, and a pack knows no row: it is asked for one value at a
#: time. It printed its first number on every row, except beside a ``percent=``, where it counted.
_COUNTERS = ("increment", "decrement")

#: Whole-COLUMN declarations, which a pack body cannot honour.
#:
#: A pack describes how to build ONE value and is asked for one per row. These two say something
#: about the column as a whole — which values may repeat across rows, and in what order they come
#: out — and answering that needs the row count and every other row, neither of which a pack has.
#: Worse, one pack can be drawn from by several sequences in one config, so there is no single
#: column for the pack to be speaking about.
#:
#: ``<distinct>`` is deliberately NOT here. It reads like a sibling of ``uniq=`` and is not one: it
#: constrains fields against each other WITHIN one row, which is exactly what a pack can answer on
#: its own — and five shipped full-name packs rely on it to keep a person's two surnames from
#: coming out the same.
_WHOLE_COLUMN_ATTRS = ("uniq", "order")

#: Constructs that belong somewhere other than directly inside a ``<sequence>``.
#:
#: The same five the validator refuses in a config with TDC013, and refused here for the same
#: reason. A ``<mix>`` written inside a pack's ``<sequence>`` produced no value and no complaint:
#: the interpolation reached the output as it is written, which is the one outcome worse than an
#: error, because the run looks like it worked.
_MISPLACED_IN_SEQUENCE = ("mix", "switch", "case", "default", "map")

_BUILTINS = frozenset({"_count", "_first", "_last", "_total"})

#: The names that say which row it is. ``_total`` is not one of them: it is the same on every row.
#:
#: A pack is asked for one value at a time, so these spoke of that one value: ``_count`` was 1 on
#: every row, and beside a ``percent=``, where the body is laid out over the column, the row's
#: number.
_ROW_PLACES = ("_count", "_first", "_last")


class Draw(NamedTuple):
    """One ``<gen type="template">`` of a body: the address as written, and its own ``local=``."""

    address: str
    local: str | None


@dataclass(frozen=True, slots=True)
class PackBody:
    #: The lone ``<gen>``, or ``None`` for a composed body.
    single: Gen | None
    sequences: list[SequenceSpec]
    output: str
    #: The marker of the pack's own texts, from the ``inject:`` of its header. Never the config's: a
    #: pack is written without knowing who will draw from it.
    inject: str
    #: The ``<valid>`` element, when the body has one.
    validate: Any
    #: Every address the body draws from, each once.
    draws: tuple[Draw, ...]
    #: The body declares a share: a ``percent=``, or a weighted choice in an advanced_regex. A share
    #: is laid out over a whole column; asked for one row, every row takes the largest.
    declares_share: bool
    #: That share is a choice in an advanced_regex, which engine 1 alone keeps.
    weighted_choice: bool


class UnusableBodyError(ValueError):
    """The sentence saying why a body cannot be used."""


def read(text: str, inject: str | None) -> PackBody:
    # Wrapped in a document before parsing, so a pack is written in the language of a config and
    # read by the same grammar.
    parsed = facade.parse(f'<tdc><env count="1">{text}</env></tdc>')
    if not parsed.ok:
        raise UnusableBodyError(parsed.problems[0].message)
    tdc = config_builder.find_element(parsed.tree, "tdc")
    env = None if tdc is None else config_builder.find_element(tdc.content(), "env")
    if env is None:
        raise UnusableBodyError("generator body did not parse")

    sequences = config_builder.body_sequences(env)
    output = _output_of(env)
    if not sequences and output is None:
        return _read_single(env)
    if output is None:
        raise UnusableBodyError("a composed generator needs a <data>…</data> output template")

    marker = interpolate.DEFAULT_INJECT if inject is None else inject
    fault = next(_faults_of(env, sequences, output, marker), None)
    if fault is not None:
        raise UnusableBodyError(fault)
    gens = [gen for spec in sequences for gen in body_walk.gens_of(spec)]
    weighted = any(map(_has_weighted_choice, gens))
    return PackBody(
        single=None,
        sequences=sequences,
        output=output,
        inject=marker,
        validate=config_builder.find_element(env.content(), "valid"),
        draws=tuple(
            dict.fromkeys(
                Draw(gen.attr("value"), gen.attrs.get("local"))
                for gen in gens
                if gen.type == "template" and gen.attr("value")
            )
        ),
        declares_share=weighted or any(map(declares_a_share, sequences)),
        weighted_choice=weighted,
    )


def _read_single(env) -> PackBody:
    written = next(filter(None, map(config_builder.gen_element, env.content().element())), None)
    if written is None:
        raise UnusableBodyError(
            "generator body must contain a <gen> or <sequence>…</sequence> + <data>"
        )
    unread = _unread_tag(env, _SINGLE_PARTS)
    if unread is not None:
        raise UnusableBodyError(unread)
    attrs = attributes(written.attr())
    gen = Gen(attrs.get("type", ""), attrs)
    if not gen.type:
        raise UnusableBodyError('<gen> in a generator body is missing a "type" attribute')
    if gen.type in _COUNTERS:
        raise UnusableBodyError(_counter_refusal(gen.type))
    if gen.type not in _PRIMITIVE_TYPES:
        raise UnusableBodyError(
            f'generator type "{gen.type}" is not supported as a single-<gen> body '
            f"(supported: {', '.join(_PRIMITIVE_TYPES)}); "
            "to reference data, use <sequence>…</sequence> + <data>"
        )
    whole_column = _whole_column_on_gen(gen)
    if whole_column is not None:
        raise UnusableBodyError(whole_column)
    weighted = _has_weighted_choice(gen)
    return PackBody(
        single=gen,
        sequences=[],
        output="",
        inject=interpolate.DEFAULT_INJECT,
        validate=None,
        draws=(),
        declares_share=weighted or _shares_its_values(gen),
        weighted_choice=weighted,
    )


def declares_a_share(spec: SequenceSpec) -> bool:
    """Does this sequence of a body declare a share itself, wherever in it the share is written?"""
    return any(
        _has_weighted_choice(gen) or _shares_its_values(gen) for gen in body_walk.gens_of(spec)
    ) or any(_declared(mix.percent) for mix in body_walk.mixes_of(spec))


#: The attributes of a generator that are a share of its values.
_SHARES = ("percent", "missing", "anomaly")


def _shares_its_values(gen: Gen) -> bool:
    return any(_declared(gen.attrs.get(name)) for name in _SHARES)


def _declared(share: str | None) -> bool:
    return bool(share and trim(share))


def _has_weighted_choice(gen: Gen) -> bool:
    return gen.type == "advanced_regex" and advanced_regex.has_weighted_choice(gen.attr("value"))


def _output_of(env) -> str | None:
    for child in env.content().element():
        data = child.dataElement()
        if isinstance(data, TDCParser.DataWithBodyContext):
            return paired_data.restore(data.dataContent().getText())
        if data is not None:
            return ""
    return None


def _faults_of(env, sequences: list[SequenceSpec], output: str, inject: str) -> Iterator[str]:
    """Everything wrong with a composed body, in the order the reference asks."""
    bad_inject = interpolate.inject_fault(inject)
    if bad_inject is not None:
        yield bad_inject
        return
    unread = _unread_tag(env, _COMPOSED_PARTS)
    if unread is not None:
        yield unread
        return
    tags = [
        element
        for element in (child.openCloseElement() for child in env.content().element())
        if element is not None and element.name.text == "sequence"
    ]
    gens = [gen for spec in sequences for gen in body_walk.gens_of(spec)]
    yield from filter(
        None,
        chain(
            map(_misplaced_in, tags),
            map(_whole_column_on_sequence, tags),
            map(_whole_column_on_gen, gens),
            map(_unreachable_parameter, tags),
            map(_disallowed, gens),
        ),
    )
    place = _row_place(env, sequences, output, inject)
    if place is not None:
        yield place
        return
    undeclared = _undeclared_name(sequences, output, inject)
    if undeclared is not None:
        yield undeclared


#: The tags a body is made of, and whether each may stand in it more than once.
_SINGLE_PARTS = {"gen": False}
_COMPOSED_PARTS = {"sequence": True, "mix": True, "switch": True, "data": False, "valid": False}


def _tag_name(child) -> str | None:
    if child.mapElement() is not None:
        return "map"
    if child.dataElement() is not None:
        return "data"
    element = child.openCloseElement() or child.selfClosingElement()
    return None if element is None else element.name.text


def _unread_tag(env, parts: dict[str, bool]) -> str | None:
    """A tag at the top of the body that nothing reads: a second ``<data>``, a ``<block>``, a typo.

    Such a tag was dropped without a word, and so was the first of two sequences with one name: a
    pack is read by people who did not write it, and what it leaves out they cannot see.
    """
    seen: set[str] = set()
    declared: set[str] = set()
    for child in env.content().element():
        tag = _tag_name(child)
        if tag is None:
            continue
        if tag not in parts:
            return (
                f"generator body has <{tag}> at its top level, where nothing reads it. A body is "
                "one <gen>, or <sequence>, <mix> and <switch> tags with one <data> and at most one "
                "<valid>."
            )
        if not parts[tag]:
            if tag in seen:
                return (
                    f"generator body has a second <{tag}>, and only the first is read. Write one."
                )
            seen.add(tag)
            continue
        element = child.openCloseElement() or child.selfClosingElement()
        name = attributes(element.attr()).get("name")
        if not name:
            continue
        if name in declared:
            return f'generator body declares "{name}" twice, and only the last is read. Rename one.'
        declared.add(name)
    return None


def _misplaced_in(sequence) -> str | None:
    for child in sequence.content().element():
        name = _tag_name(child)
        if name in _MISPLACED_IN_SEQUENCE:
            return (
                f"generator has <{name}> directly inside <sequence>, which is not allowed. "
                "A <mix> or <switch> is a named construct of its own — declare it beside the "
                "sequences in the pack body and reach it as ${{Name}}."
            )
    return None


def _whole_column(attrs: dict[str, str], tag: str) -> str | None:
    named = attrs.get("name")
    where = f"<{tag}>" if named is None else f'<{tag} name="{named}">'
    for attr in _WHOLE_COLUMN_ATTRS:
        if trim(attrs.get(attr, "")):
            return (
                f"generator declares {attr}= on {where}, which a pack cannot honour: a pack builds "
                f"ONE value and is asked for one per row, while {attr}= is a property of the whole "
                "column. Declare it on the sequence in the config that draws from this pack "
                "instead."
            )
    return None


def _whole_column_on_sequence(sequence) -> str | None:
    return _whole_column(attributes(sequence.attr()), "sequence")


def _whole_column_on_gen(gen: Gen) -> str | None:
    """The same two written on a ``<gen>``, where they were accepted and did nothing."""
    return _whole_column(gen.attrs, "gen")


def _unreachable_parameter(sequence) -> str | None:
    """A pack sequence whose name the engine takes for itself, so no caller can set it.

    Measured before this was added: 34 shipped packs were in that state, including
    ``common.internet.email``, whose documented ``local=`` chose a LOCALE instead of the address's
    local part.
    """
    name = attributes(sequence.attr()).get("name")
    if name not in ENGINE_ATTRIBUTES:
        return None
    return (
        f'generator declares <sequence name="{name}">, and "{name}" is read by the engine '
        "off the calling <gen> before this pack runs, so no caller can ever set it. Rename "
        "the sequence: a pack's parameters are its sequence names, and this one is taken."
    )


def _counter_refusal(kind: str) -> str:
    return (
        f'generator uses <gen type="{kind}">, which a pack cannot honour: a pack builds ONE value '
        "and is asked for one per row, while a counter numbers the rows of a column. Declare it on "
        "a sequence in the config that draws from this pack instead."
    )


def _disallowed(gen: Gen) -> str | None:
    if gen.type == "template" or gen.type in _PRIMITIVE_TYPES:
        return None
    if gen.type in _COUNTERS:
        return _counter_refusal(gen.type)
    return f'generator uses <gen type="{gen.type}"> which is not allowed inside a pack generator'


def _row_place(env, sequences: list[SequenceSpec], output: str, inject: str) -> str | None:
    guard = config_builder.find_element(env.content(), "valid")
    printed = chain(chain.from_iterable(map(body_walk.case_texts_of, sequences)), [output])
    texts = [
        *chain.from_iterable(map(body_walk.column_texts_of, sequences)),
        *(() if guard is None else body_walk.field_names_in(guard)),
        *(name for text in printed for name in interpolate.names_in(text, inject)),
    ]
    for name in _ROW_PLACES:
        if any(body_walk.mentions(text, name) for text in texts):
            return (
                f"generator reads {name}, which a pack cannot honour: a pack builds ONE value and "
                f"is asked for one per row, while {name} says which row of the run it is. Read it "
                "in the config that draws from this pack instead."
            )
    return None


def _undeclared_name(sequences: list[SequenceSpec], output: str, inject: str) -> str | None:
    """A reference that names no sequence of the pack.

    It was printed as it is written, on every row, with exit 0. A config's own ``<data>`` has been
    refused for it for long (TDC193); a pack is read by people who did not write it, so it is worse
    there. A caller cannot supply the name either: a parameter replaces a sequence the pack
    declares.
    """
    names = body_walk.names_of(sequences)
    texts = chain(chain.from_iterable(map(body_walk.case_texts_of, sequences)), [output])
    name = next(
        (
            name
            for text in texts
            for name in interpolate.names_in(text, inject)
            if name and name not in names.known and name not in _BUILTINS
        ),
        None,
    )
    if name is None:
        return None
    hole = inject.rindex("%", 0, len(inject) - 1)
    shown = inject[:hole] + name + inject[hole + 1 :]
    fields = names.valueless.get(name)
    if fields is not None:
        listed = ", ".join(f"{name}.{field}" for field in fields)
        return (
            f'<data> prints {shown}, and "{name}" has fields but no value of its own — it would be '
            f"printed literally. Its fields: {listed}."
        )
    return (
        f'<data> prints {shown}, and the pack declares no sequence "{name}" — it would be printed '
        "literally. Declare it in the pack, or give the header another inject: if the text itself "
        "is wanted."
    )
