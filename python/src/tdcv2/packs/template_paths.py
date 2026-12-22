"""The template paths that mean something before any pack is asked, for a pack body that draws one
and for the validator.
"""

from __future__ import annotations

from collections.abc import Iterable

#: Template paths that are generators rather than pack files. No pack is named after them, so
#: looking them up on disk would report a missing address for the two paths that always work.
BUILTIN = frozenset({"person.b_day", "date.range"})

#: The nine canonical shapes, in the order the reference lists them.
CANONICAL = (
    "person.male.firstName",
    "person.female.firstName",
    "person.lastName",
    "person.male.diagnosis",
    "person.female.diagnosis",
    "person.gender",
    "person.b_day",
    "location.country",
    "date.range",
)


def is_known(path: str, addresses: Iterable[str]) -> bool:
    """Is this a path some locale ships? The difference between a typing mistake and data the locale
    at hand does not have."""
    return path in CANONICAL or any(a == path or a.partition(".")[2] == path for a in addresses)
