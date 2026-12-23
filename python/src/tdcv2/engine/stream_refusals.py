"""What the streaming engines cannot build a row at a time in a pack, asked before the first row.

The router asks it to pass such a config by; the streaming builder, to refuse it. Both have to ask
it of every pack an address with a column in it can name: which of them the rows name is known once
an engine is running, and by then it is too late to refuse the config or to choose another engine.
"""

from __future__ import annotations

from ..generators import advanced_regex
from ..model.config import Gen
from ..packs import DataPacks
from ..packs.dynamic_address import address_pieces, is_dynamic_template, packs_named
from .stream_errors import UnsupportedError, unsupported


def every_address(gen: Gen, packs: DataPacks | None, run_locale: str) -> list[Gen]:
    """The gen itself, or, when a column completes its address, one for every pack the address can
    name."""
    if not is_dynamic_template(gen):
        return [gen]
    if packs is None:
        return []
    locale = gen.attrs.get("local") or run_locale
    named = packs_named(packs.addresses(), address_pieces(gen.attr("value")), locale)
    return [Gen(gen.type, {**gen.attrs, "value": address}) for address in named]


def has_weighted_choice(gen: Gen, packs: DataPacks | None, run_locale: str) -> bool:
    """A weighted choice in an advanced_regex: written here, or in the pack the ``<gen>`` draws
    from."""
    value = gen.attr("value")
    if gen.type == "template":
        locale = gen.attrs.get("local") or run_locale
        return packs is not None and packs.has_weighted_choice(value, locale, run_locale)
    return gen.type == "advanced_regex" and advanced_regex.has_weighted_choice(value)


def rejects_and_apportions(gen: Gen, packs: DataPacks | None, run_locale: str) -> bool:
    """A pack whose body both rejects values with a ``<valid>`` of its own and has a share to
    keep. The share is planned over the whole column and a rejected row is drawn again after it,
    and that order has no form a row at a time.
    """
    if gen.type != "template" or packs is None:
        return False
    locale = gen.attrs.get("local") or run_locale
    return packs.rejects_and_apportions(gen.attr("value"), locale, run_locale)


def refuse_if_an_address_is(gen: Gen, stream_id: str, packs: DataPacks, run_locale: str) -> None:
    """Refuse a template whose address can name a pack the lazy builder cannot make."""
    for one in every_address(gen, packs, run_locale):
        if has_weighted_choice(one, packs, run_locale):
            raise weighted_choice_refusal(stream_id)
        if rejects_and_apportions(one, packs, run_locale):
            raise rejecting_refusal(one.attr("value"))


def weighted_choice_refusal(stream_id: str) -> UnsupportedError:
    """Its shares are exact over a whole column; a per-row draw would send every row to the
    largest branch and look plausible doing it."""
    return unsupported('advanced_regex weighted choice "(?%{…})"', stream_id)


def rejecting_refusal(address: str) -> UnsupportedError:
    """A pack that keeps a share and rejects values."""
    return UnsupportedError(
        f'pack generator "{address}" has a value apportioned across the whole column — '
        "either a share its body declares or a weighted list its body draws from — "
        'which the streaming engines cannot do row by row. Use mode="memory" or omit '
        "the engine override."
    )
