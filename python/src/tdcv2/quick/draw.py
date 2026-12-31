"""The machinery under the quick API: one generator, an endless stream of values.

A quick call has to look like ``faker.person.first_name()`` and cost about what
that costs. Two measured facts shape everything here, and they are the same two
the TypeScript implementation is built around.

FIRST, values depend on the row COUNT, not only on the seed. The same config run
with ``count="3"`` yields ``John | Robert | James``, and run three times with
``count="1"`` yields ``James | James | James``. So a call cannot mean "render one
row", or a loop of calls returns the same value forever. It means "take the next
value from a stream".

SECOND, iteration is lazy: the first three values of a config declaring a
million rows arrive at once. So a stream is cheap to open and cheap to abandon.

A stream is therefore a run of ``BATCH_ROWS`` rows; when it is exhausted the next
run starts under a seed derived from the batch number, so the sequence continues
without bound and stays reproducible from the same starting seed.

A WALK is the exception: a counter, a time series and ``order="sequential"`` read
the row's number, and a new run would count from its first row again. Its next run
is the same one with twice the rows, from the row the last one stopped at.

Every number and every string here is part of the cross-language contract. The
batch size, the ``#`` in the derived seed, the sequence name ``V`` and the shape
of the synthesised config all match ``typescript/src/quick/draw.ts`` exactly,
which is what makes the same seed give the same values in both.
"""

from __future__ import annotations

from collections.abc import Iterator
from dataclasses import dataclass
from itertools import islice
from pathlib import Path
from typing import Any, NamedTuple

from ..lib.one_at_a_time import OneAtATime
from ..packs import DataPacks, project_config
from ..packs.data_packs import locale_steps, pack_named
from ..tdc import TDC

#: Rows per underlying run. Small enough that opening a stream is free, large
#: enough that a test drawing a few hundred values never reopens one.
#:
#: This number is part of the contract: change it and every seeded value changes,
#: because the draw depends on the declared count.
BATCH_ROWS = 512


class TdcQuickError(Exception):
    """Raised for anything the quick API can explain better than the engine can."""


_WALKING_TYPES = frozenset({"increment", "decrement", "timeseries"})


def _is_walk(gen_type: str, attrs: dict[str, str]) -> bool:
    """Does a value of this generator follow from the number of its row?"""
    return gen_type in _WALKING_TYPES or attrs.get("order") == "sequential"


@dataclass(slots=True)
class _Cursor:
    batch: int
    #: How many rows the open run has.
    size: int
    rows: Iterator[Any]


def _escape(value: str) -> str:
    if '"' in value:
        raise TdcQuickError(f"a double quote is not allowed in a generator value: {value}")
    return value


def _config_for(
    gen_type: str, attrs: dict[str, str], locale: str | None, seed: str, count: int
) -> str:
    rendered = "".join(f' {name}="{_escape(value)}"' for name, value in attrs.items())
    local = "" if locale is None else f' local="{_escape(locale)}"'
    return (
        f'<tdc><env count="{count}" seed="{_escape(seed)}"{local}>'
        f'<sequence name="V"><gen type="{gen_type}"{rendered}/></sequence></env>'
        "<block><line><data>${{V}}</data></line></block></tdc>"
    )


def _key_of(gen_type: str, attrs: dict[str, str]) -> str:
    pairs = "&".join(f"{k}={v}" for k, v in sorted(attrs.items()))
    return f"{gen_type}|{pairs}"


def _distance(a: str, b: str) -> int:
    """Edit distance, only ever used to say "did you mean"."""
    prev = list(range(len(b) + 1))
    for i in range(1, len(a) + 1):
        carry = prev[0]
        prev[0] = i
        for j in range(1, len(b) + 1):
            keep = prev[j]
            prev[j] = min(prev[j] + 1, prev[j - 1] + 1, carry + (0 if a[i - 1] == b[j - 1] else 1))
            carry = keep
    return prev[len(b)]


class _Reach(NamedTuple):
    """What the packs hold when the caller names neither a file nor a language."""

    #: Every address reachable right now — bundled packs plus the project's own.
    known: list[str]
    #: The language spoken when nobody names one: the project's own.
    locale: str


def _reach() -> _Reach:
    try:
        here = Path.cwd()
        project = project_config.load(here).locale
        return _Reach(sorted(DataPacks.for_project(here).addresses()), project or "en")
    except Exception:  # pragma: no cover - a broken config must not hide the real error
        return _Reach([], "en")


def _resolves(address: str, locale: str, known: list[str]) -> bool:
    """Does the run find this address: as written, under the locale, or under its base
    language?"""
    return address in known or any(f"{step}.{address}" in known for step in locale_steps(locale))


def _nearest(typed: str, locale: str, known: list[str]) -> str | None:
    """The nearest reachable address to what was typed.

    Compared against the address as written AND against its locale-qualified
    form, because ``person.firstNam`` and ``en.person.firstNam`` are the same
    typo seen from two sides.
    """
    qualified = f"{locale.lower()}.{typed}"
    best: str | None = None
    best_score = len(typed) + len(qualified)
    for address in known:
        score = min(_distance(typed, address), _distance(qualified, address))
        if score < best_score:
            best_score, best = score, address
    # Three edits away is a different address, not a typo.
    return best if best_score <= 3 else None


def _uninstalled_pack(address: str, locale: str, known: list[str]) -> str | None:
    """The pack an address needs, when that pack is not on this machine.

    A wheel carries a starter set — ``common``, ``en``, ``usa`` — and the registry carries the
    other hundred-odd. So ``tdc.lang.ru.person.lastName()`` on a fresh install fails not because
    ``ru`` is a typo but because ``ru`` has not been downloaded, and answering it with "did you
    mean en.person.lastName?" answers a question the caller did not ask: they wanted Russian. A
    bare ``person.lastName`` under the locale ``ru`` asks for the very same pack, by the locale.

    The test is structural rather than a table of codes, so it holds for packs that do not exist
    yet: some installed pack answers the path WITHOUT its own first segment, and the segment it was
    asked under has nothing at all. The path has to be the whole of what follows a pack's name.
    ``person.lastName`` is; the ``lastName`` of ``persn.lastName`` is not, and matching it as any
    address's ending told a caller with a typo to install a pack called ``persn``.
    """
    heads = {a.partition(".")[0] for a in known}
    shapes = {a.partition(".")[2] for a in known}
    if address in shapes:
        return None if heads.intersection(locale_steps(locale)) else pack_named(locale)
    head, _, tail = address.partition(".")
    return pack_named(head) if tail in shapes and head and tail and head not in heads else None


class QuickDraw:
    """Streams held open per generator, for one seed and one locale.

    Keyed by the generator and its attributes: two different addresses draw
    independently, and the same address asked twice continues where it left off. Threads that
    share one take turns, so no value is handed out twice or lost.
    """

    __slots__ = ("_cursors", "_locale", "_seed", "_turn")

    def __init__(self, seed: str, locale: str | None) -> None:
        self._seed = seed
        self._locale = locale
        self._cursors: dict[str, _Cursor] = {}
        self._turn = OneAtATime()

    def draw(self, gen_type: str, attrs: dict[str, str], count: int) -> list[str]:
        if not isinstance(count, int) or isinstance(count, bool) or count < 1:
            raise TdcQuickError(f"count must be a positive whole number, got {count!r}")
        with self._turn:
            return self._next(gen_type, attrs, count)

    def _next(self, gen_type: str, attrs: dict[str, str], count: int) -> list[str]:
        key = _key_of(gen_type, attrs)
        cursor = self._cursors.get(key)
        if cursor is None:
            rows = self._open(gen_type, attrs, self._seed, BATCH_ROWS)
            cursor = _Cursor(batch=0, size=BATCH_ROWS, rows=rows)
            self._cursors[key] = cursor

        out: list[str] = []
        while len(out) < count:
            row = next(cursor.rows, None)
            if row is None:
                self._go_on(gen_type, attrs, cursor)
                continue
            # One sequence, one column: the row is {"V": <the value>}, and the value
            # of a scalar sequence is a string. A compound row cannot appear here —
            # this layer never builds one.
            value = row["V"]
            out.append(value if isinstance(value, str) else "")
        return out

    def _go_on(self, gen_type: str, attrs: dict[str, str], cursor: _Cursor) -> None:
        """The run after the one that has been read to its end."""
        if not _is_walk(gen_type, attrs):
            cursor.batch += 1
            seed = f"{self._seed}#{cursor.batch}"
            cursor.rows = self._open(gen_type, attrs, seed, BATCH_ROWS)
            return
        rows = self._open(gen_type, attrs, self._seed, 2 * cursor.size)
        cursor.rows = islice(rows, cursor.size, None)
        cursor.size *= 2

    def _open(self, gen_type: str, attrs: dict[str, str], seed: str, count: int) -> Iterator[Any]:
        try:
            data = TDC(config_string=_config_for(gen_type, attrs, self._locale, seed, count))
        except Exception as error:
            raise self._explain(gen_type, attrs, error) from None
        return iter(data)

    def _explain(self, gen_type: str, attrs: dict[str, str], error: Exception) -> Exception:
        """Turn an engine diagnostic about a config the caller never wrote into a
        sentence about the call they did write — but ONLY when the address really
        is what went wrong.

        Rewriting every failure cost an hour once: an attribute the validator
        refused came back as `unknown address "common.internet.email". Did you
        mean "common.internet.email"?`, which is nonsense and hides the one line
        that said what was actually wrong. Anything the address cannot explain is
        raised as it came.
        """
        if gen_type != "template":
            return error
        address = attrs.get("value", "")
        known, project_locale = _reach()
        locale = self._locale or project_locale
        if _resolves(address, locale, known):
            return error
        missing = _uninstalled_pack(address, locale, known)
        if missing is not None:
            return TdcQuickError(
                f'the "{missing}" pack is not installed, so "{address}" cannot be drawn. '
                f"Install it with `tdcv2 pack add {missing}` "
                "(run `tdcv2 init` once first, to say where packs go)."
            )
        near = _nearest(address, locale, known)
        hint = "" if near is None else f'. Did you mean "{near}"?'
        return TdcQuickError(f'unknown address "{address}" (locale "{locale}"){hint}')
