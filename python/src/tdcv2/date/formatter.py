"""``format="DD.MM.YYYY"`` — the Moment-style token subset.

Deliberately not ``strftime``. Its patterns differ from Moment's in ways that would show up as
wrong output rather than as an error — ``%d`` and ``DD`` agree but ``%y`` and ``YY`` do not always
— and configs are written by people who know the Moment spelling from every other tool.

An unrecognised character is emitted as itself, so ``DD/MM`` needs no escaping for the slash. A
bracketed run is a literal, which is how a format carries a word that happens to contain a token
letter: ``[Day] D`` rather than an argument about what ``D`` in "Day" means.
"""

from __future__ import annotations

from . import locales
from .locales import DateLocale
from .plain import DateError, PlainDateTime, weekday

# Longest first: MMMM has to be recognised before MMM and MM.
TOKENS = (
    "YYYY",
    "MMMM",
    "dddd",
    "MMM",
    "ddd",
    "SSS",
    "YY",
    "MM",
    "DD",
    "HH",
    "mm",
    "ss",
    "ZZ",
    "M",
    "D",
    "H",
    "m",
    "s",
    "Z",
)


def _compile(expanded: str) -> tuple[tuple[bool, str], ...]:
    """Split a format into ``(is_token, text)`` parts, once.

    Scanning is not free: at every position it asks each of the twenty tokens whether the string
    starts with it there. Doing that per row cost eleven million ``startswith`` calls on a
    two-hundred-thousand-row run, all of them re-deriving the same answer, because a run has one
    format string and reuses it for every date.
    """
    parts: list[tuple[bool, str]] = []
    literal: list[str] = []
    i = 0
    while i < len(expanded):
        if expanded[i] == "[":
            end = expanded.find("]", i + 1)
            if end < 0:
                raise DateError(f'date format: unterminated literal "{expanded}"')
            literal.append(expanded[i + 1 : end])
            i = end + 1
            continue

        token = next((t for t in TOKENS if expanded.startswith(t, i)), None)
        if token is None:
            literal.append(expanded[i])
            i += 1
            continue

        if literal:
            parts.append((False, "".join(literal)))
            literal.clear()
        parts.append((True, token))
        i += len(token)

    if literal:
        parts.append((False, "".join(literal)))
    return tuple(parts)


# One entry per distinct format string. A config has a handful; the cache never grows with rows.
_COMPILED: dict[str, tuple[tuple[bool, str], ...]] = {}


def format_date_time(value: PlainDateTime, fmt: str | None, locale_name: str | None = None) -> str:
    locale = locales.resolve(locale_name)
    expanded = _expand(fmt if fmt is not None else "L", locale)

    parts = _COMPILED.get(expanded)
    if parts is None:
        parts = _COMPILED[expanded] = _compile(expanded)

    # `beside_day` — whether the month stands beside a day: one already rendered, or, in a locale
    # whose own long date puts the month first, one anywhere in the format. `MMMM` reads it to
    # pick between the month's two forms; see `_render`.
    out: list[str] = []
    beside_day = _month_leads(_named("LL", locale)) and _index_outside(expanded, "D") >= 0
    for is_token, text in parts:
        if not is_token:
            out.append(text)
            continue
        out.append(_render(text, value, locale, beside_day))
        if text in ("D", "DD"):
            beside_day = True
    return "".join(out)


# The letters a TOKEN is spelled with, plus the two a reader arrives with from elsewhere.
# ``A``/``a`` is Moment's AM/PM and ``h`` its 12-hour clock; TDC has neither, and a format
# carrying them was written by somebody expecting them to work. Letters outside this set —
# the ``o`` and ``f`` of ``of``, the ``t`` and ``e`` of ``date:`` — are ordinary words, and
# a word beside a date is a reasonable thing to write unbracketed.
_TOKEN_LETTERS = frozenset("YMDdHhmsSZAaL")


# Letters that are tokens in Moment, Java or .NET and mean nothing here. Refused only when a run
# of one of them stands on its own: ``yyyy`` and ``Q`` are, ``by`` and ``Week`` are words. ``e``
# is left out though Moment has it, because a lone ``e`` is the "and" of Italian and Portuguese.
_FOREIGN_LETTERS = frozenset("yQwWXxkEGg")

# The number tokens Moment turns into an ordinal with an ``o``: ``Do`` is its "11th".
_ORDINAL_TOKENS = frozenset({"D", "DD", "M", "MM"})


def _token_at(fmt: str, i: int) -> str | None:
    return next((n for n in (*NAMED_FORMATS, *TOKENS) if fmt.startswith(n, i)), None)


def _is_word_letter(fmt: str, i: int) -> bool:
    """Whether the character at ``i`` is a letter the formatter prints as text."""
    return i < len(fmt) and fmt[i].isascii() and fmt[i].isalpha() and _token_at(fmt, i) is None


def _local_clock(fmt: str, at: int) -> tuple[str, str] | None:
    """``LT`` and ``LTS``, which are the hour in Moment, and what to write instead.

    Here they were the date and a letter, ``10/18/2024T``. A ``T`` with an hour after it stays the
    letter: ``LTHH:mm``.
    """
    if fmt.startswith("LTS", at):
        return "LTS", "HH:mm:ss"
    if not fmt.startswith("LT", at) or fmt.startswith(("H", "h"), at + 2):
        return None
    return "LT", "HH:mm"


def _longer_run(fmt: str, at: int, token: str) -> str | None:
    """The whole run when ``token`` is only the start of a longer one of the same letter.

    ``DDD`` is the day of the year in Moment and Java. Here it was read as ``DD`` and ``D`` and
    printed the day twice, ``055``; ``MMMMM`` gave ``March3`` and ``HHH`` gave ``077``.
    """
    letter = token[0]
    if token != letter * len(token) or not fmt.startswith(letter, at + len(token)):
        return None
    end = at
    while end < len(fmt) and fmt[end] == letter:
        end += 1
    return fmt[at:end]


def unknown_token(fmt: str) -> tuple[str, str | None] | None:
    """The first thing in a format that was written as a token and is not one, and the token
    to write instead when there is an obvious one.

    The same walk the formatter does, so what is found here is exactly what would have been
    printed as literal text there. A near-miss token used to pass validation and then print
    itself: ``hh:mm A`` gave ``hh:00 A``, ``YYY`` gave ``24Y``, ``DD.MM.yyyy`` gave
    ``28.11.yyyy``, and the run said nothing.
    """
    # Whether the character before ``i`` was a letter printed as text, so that ``i`` continues a
    # word rather than starting one.
    in_word = False
    i = 0
    while i < len(fmt):
        if fmt[i] == "[":
            end = fmt.find("]", i + 1)
            if end < 0:
                raise DateError(f'date format: unterminated literal "{fmt}"')
            i = end + 1
            in_word = False
            continue
        token = _token_at(fmt, i)
        clock = _local_clock(fmt, i) if token == "L" else None
        if clock is not None:
            return clock
        if token is not None:
            run = _longer_run(fmt, i, token)
            if run is not None:
                return run, None
            i += len(token)
            in_word = False
            ordinal = token in _ORDINAL_TOKENS and fmt.startswith("o", i)
            if ordinal and not _is_word_letter(fmt, i + 1):
                return f"{token}o", token
            continue
        if fmt[i] in _TOKEN_LETTERS:
            # The whole run, so the message names what the writer typed rather than one letter.
            end = i
            while end < len(fmt) and fmt[end] in _TOKEN_LETTERS:
                end += 1
            return fmt[i:end], None
        if not in_word and fmt[i] in _FOREIGN_LETTERS:
            end = i
            while end < len(fmt) and fmt[end] == fmt[i]:
                end += 1
            if not _is_word_letter(fmt, end):
                run = fmt[i:end]
                if fmt[i] != "y":
                    return run, None
                return run, "YY" if len(run) == 2 else "YYYY"
        in_word = _is_word_letter(fmt, i)
        i += 1
    return None


def check_format(fmt: str) -> None:
    """Whether a format is well formed, without a date to apply it to."""
    unknown = unknown_token(fmt)
    if unknown is None:
        return
    run = unknown[0]
    raise DateError(
        f'date format: "{run}" is not a token — '
        f"write it as [{run}] if it is meant to be literal text"
    )


def minutes_without_clock(fmt: str) -> str | None:
    """The minutes token of a format that has no other clock in it, or ``None``.

    ``mm`` is minutes, while ``%m`` and a hand-written ``yyyy-mm-dd`` mean the month, so the
    lowercase month is an easy habit to bring in. A format with minutes and neither an hour nor a
    second beside them almost always means the month, and a date drawn without a time then prints
    month ``00`` on every row while the run says nothing. A clock part anywhere in the format, a
    named one included, means the minutes were meant. Walked the way ``check_format`` walks, so a
    bracketed literal is never read as a token.
    """
    minutes: str | None = None
    i = 0
    while i < len(fmt):
        if fmt[i] == "[":
            end = fmt.find("]", i + 1)
            if end < 0:
                return None
            i = end + 1
            continue
        named = next((n for n in NAMED_FORMATS if fmt.startswith(n, i)), None)
        if named is not None:
            if named not in _DATE_ONLY_NAMED:
                return None
            i += len(named)
            continue
        token = next((tk for tk in TOKENS if fmt.startswith(tk, i)), None)
        if token is not None:
            if token in _CLOCK_TOKENS:
                return None
            if token in ("mm", "m") and minutes is None:
                minutes = token
            i += len(token)
            continue
        i += 1
    return minutes


# Hours and seconds: the company that makes a minutes token mean minutes.
_CLOCK_TOKENS = frozenset(("HH", "H", "ss", "s", "SSS"))

# The named formats that print no time of day.
_DATE_ONLY_NAMED = frozenset(("L", "LL", "ISO"))


# The part of a date each token prints: 1 the year, 2 the month, 3 the day, 4 the hour, 5 the
# minute, 6 the second, 7 the millisecond. A two-digit year names no year, and a weekday no date.
_TOKEN_PART = {
    "YYYY": 1,
    "MMMM": 2,
    "MMM": 2,
    "MM": 2,
    "M": 2,
    "DD": 3,
    "D": 3,
    "HH": 4,
    "H": 4,
    "mm": 5,
    "m": 5,
    "ss": 6,
    "s": 6,
    "SSS": 7,
}


def printed_parts(fmt: str) -> int:
    """How much of a date ``fmt`` prints: 1 for the year alone, 2 for the year and the month, 3
    for a whole day, up to 7 for milliseconds.

    0 when what it prints does not name one moment, because a part is left out above one that is
    there: ``DD.MM`` could be a day of any year. Every locale's ``L`` and ``LL`` print a whole day
    and its ``LLL`` and ``LLLL`` the hour and the minute too, so the answer is the same in any
    language.
    """
    printed: set[int] = set()
    i = 0
    while i < len(fmt):
        if fmt[i] == "[":
            end = fmt.find("]", i + 1)
            if end < 0:
                return 0
            i = end + 1
            continue
        named = next((n for n in NAMED_FORMATS if fmt.startswith(n, i)), None)
        if named is not None:
            up_to = 3 if named in _DATE_ONLY_NAMED else 6 if named == "ISO_TIME" else 5
            printed.update(range(1, up_to + 1))
            i += len(named)
            continue
        token = next((tk for tk in TOKENS if fmt.startswith(tk, i)), None)
        if token is None:
            i += 1
            continue
        if token in _TOKEN_PART:
            printed.add(_TOKEN_PART[token])
        i += len(token)
    finest = max(printed, default=0)
    return finest if len(printed) == finest else 0


def keep_parts(value: PlainDateTime, parts: int) -> PlainDateTime:
    """``value`` with every part after the first ``parts`` at its start: what a cell printing them
    says."""
    whole = (value.year, value.month, value.day, value.hour, value.minute, value.second)
    kept = [v if i < parts else (1 if i < 3 else 0) for i, v in enumerate(whole)]
    return PlainDateTime(*kept, value.millisecond if parts >= 7 else 0)


# The named formats, longest first — the order they have to be tried in. `LLLL` before
# `LLL` before `LL` before `L`, and `ISO_TIME` before `ISO`, or a longer name is read as a
# shorter one followed by letters nobody asked for.
NAMED_FORMATS = ("LLLL", "LLL", "LL", "L", "ISO_TIME", "ISO")


def _index_outside(fmt: str, letter: str) -> int:
    """Where ``letter`` first stands outside ``[literal text]``, or -1."""
    literal = False
    for i, ch in enumerate(fmt):
        if ch == "[":
            literal = True
        elif ch == "]":
            literal = False
        elif not literal and ch == letter:
            return i
    return -1


def _month_leads(long_date: str) -> bool:
    """Does a locale's long date print the month and then the day, as Lithuanian does?"""
    return 0 <= _index_outside(long_date, "M") < _index_outside(long_date, "D")


def _named(name: str, locale: DateLocale) -> str:
    if name == "ISO":
        return "YYYY-MM-DD"
    if name == "ISO_TIME":
        return "YYYY-MM-DDTHH:mm:ss"
    return locale.formats[name]


def _expand(fmt: str, locale: DateLocale) -> str:
    """Replace every named format with the tokens it stands for, once.

    These are TOKENS, not whole formats: the reference table documents them beside ``YYYY``
    and ``MM``, and a reader who writes ``LL [at] HH:mm`` is owed the date the table
    promises. They used to be matched against the WHOLE format string, so ``LL`` alone
    worked and ``LL HH:mm`` printed the literal text ``LL 00:00`` — the config was
    accepted, the run succeeded, and the file was wrong.

    Bracketed text is skipped, so ``[LL]`` stays the letters. The result is not expanded
    again: a locale's own ``LL`` is written in plain tokens, and a second pass could only
    find a name a locale had put there, which would be a loop rather than a feature.
    """
    out: list[str] = []
    i = 0
    while i < len(fmt):
        if fmt[i] == "[":
            end = fmt.find("]", i + 1)
            if end < 0:
                # Left for the caller to report, so the message is the one it always was.
                out.append(fmt[i:])
                break
            out.append(fmt[i : end + 1])
            i = end + 1
            continue
        for name in NAMED_FORMATS:
            if fmt.startswith(name, i):
                out.append(_named(name, locale))
                i += len(name)
                break
        else:
            out.append(fmt[i])
            i += 1
    return "".join(out)


def _render(token: str, v: PlainDateTime, locale: DateLocale, beside_day: bool = False) -> str:
    """`beside_day` — whether the month stands in a date rather than on its own.

    Half the world writes the month differently depending on whether a day number stands beside
    it. Russian says ``январь`` alone and ``15 января 2026`` in a date; Czech, Polish, Ukrainian,
    Greek and Finnish all shift too. English and Hungarian do not, and put the month first anyway.

    ``MMMM`` renders the in-date form when a day token came BEFORE it and the standalone form
    otherwise — the rule the reference applies, read off the format string alone so all five
    implementations agree without a host date library:

        D. MMMM YYYY      -> in-date     Czech, Finnish, Russian
        MMMM D, YYYY      -> standalone  English
        YYYY. MMMM D.     -> standalone  Hungarian, which wants the nominative
        dddd, D MMMM YYYY -> in-date     ``dddd`` is a weekday, not a day number

    A locale whose own long date puts the month BEFORE the day (Lithuanian ``2024 m. sausio 5 d.``)
    takes the in-date form whenever the format holds a day at all, on either side.
    """
    if token == "YYYY":
        return _pad(v.year, 4)
    if token == "YY":
        return _pad(v.year % 100, 2)
    if token == "MMMM":
        months = locale.months_in_date if beside_day and locale.months_in_date else locale.months
        return months[v.month - 1]
    if token == "MMM":
        # The same rule one size down: Russian writes ``март`` alone and ``15 мар.`` in a date.
        short = (
            locale.months_short_in_date
            if beside_day and locale.months_short_in_date
            else locale.months_short
        )
        return short[v.month - 1]
    if token == "MM":
        return _pad(v.month, 2)
    if token == "M":
        return str(v.month)
    if token == "DD":
        return _pad(v.day, 2)
    if token == "D":
        return str(v.day)
    if token == "dddd":
        return locale.weekdays[weekday(v)]
    if token == "ddd":
        return locale.weekdays_short[weekday(v)]
    if token == "HH":
        return _pad(v.hour, 2)
    if token == "H":
        return str(v.hour)
    if token == "mm":
        return _pad(v.minute, 2)
    if token == "m":
        return str(v.minute)
    if token == "ss":
        return _pad(v.second, 2)
    if token == "s":
        return str(v.second)
    if token == "SSS":
        return _pad(v.millisecond, 3)
    if token == "Z":
        return "+00:00"
    if token == "ZZ":
        return "+0000"
    return token


def _pad(value: int, length: int) -> str:
    return str(value).rjust(length, "0")
