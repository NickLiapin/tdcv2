"""A config checked before it runs, and what is wrong reported by stable code.

This exists because "the same config produces the same data everywhere" is only half a promise if
one implementation accepts what another refuses. A config that runs in Python and fails in
TypeScript is a portability bug even when no value was ever wrong.

The grammar is deliberately permissive — it lets any element nest anywhere — so every rule about
WHERE a tag may live is owned here rather than by the parser. That keeps the grammar shared and
small while the rules stay readable.

Codes and their meanings come from the reference. Nothing is invented here: a rule that exists in
one implementation and not the other is exactly the divergence this file is meant to prevent.
"""

from __future__ import annotations

import dataclasses
import math
import re
import time
from collections.abc import Callable, Collection, Mapping, Sequence
from pathlib import Path
from types import SimpleNamespace
from urllib.parse import urlparse

from antlr4 import ParserRuleContext

from ..date import calendar
from ..date import formatter as date_formatter
from ..date import gen as date_gen
from ..date import locales as date_locales
from ..date import parse as date_parse
from ..date.plain import Precision
from ..distribution import percent_mask
from ..engine import memory
from ..errors import Diagnostic, has_errors
from ..errors.diagnostic import closest_match
from ..errors.diagnostic import did_you_mean as _did_you_mean
from ..expr import evaluate as expr_evaluate
from ..expr import parse as expr_parse
from ..expr.chain import arms_of, chain_of, each_node
from ..expr.match_key import match_key
from ..expr.parse import (
    NOT_ONE_EXPRESSION,
    Array,
    Binary,
    Bool,
    Call,
    Computed,
    Conditional,
    Member,
    Name,
    Null,
    Num,
    Str,
    Unary,
)
from ..format import interpolate, transforms
from ..format import mask as mask_lib
from ..format import mask as mask_mod
from ..generators import accumulate as accumulate_gen
from ..generators import counter as counter_gen
from ..generators import file as file_gen
from ..generators import imperfections, regex, symbol
from ..generators import number as number_gen
from ..generators import repeat as repeat_gen
from ..generators import stat as stat_gen
from ..generators.http_target import dot_segment_of
from ..lib import numbers
from ..lib.text import pattern, trim
from ..output import column_type
from ..packs import DataPacks, pack_body, template_paths
from ..packs.data_packs import locale_steps
from ..parser import attr_quote, config_builder, paired_data
from ..parser.config_builder import constant_field_name
from ..parser.generated.TDCParser import TDCParser
from ..pattern import curve
from ..pattern import gen as pattern_gen
from ..sequence import uniq_simple
from ..sequence.row_pool_count import ROW_POOL_MAX_MEMBERS, declares_lifetime, parse_row_pool_count
from ..stats import dist_params
from ..stats import distribution as dist
from ..unicode import char_set
from . import (
    checks,
    companions,
    distinct_shares,
    dynamic_params,
    expr_reads,
    json_lists,
    ordering,
    pool_reads,
    read_above,
    row_links,
)
from .checks import ROW_BUILTIN_ORDER as _ROW_BUILTIN_ORDER
from .compute_check import ComputeCheck

# What may sit directly inside <tdc>.
TDC_CHILDREN = frozenset({"env", "block"})

# What each closed tag reads. An attribute a tag does not read is a request the config made and
# silently did not get, which is indistinguishable from a typo — and the data comes out looking
# fine either way. `comment` is accepted everywhere: it is documented as a note that never
# renders, and refusing it on a tag that happens not to list it would be a pointless trap.
#: Attributes the closed-tag pass must stay quiet about, because a check of their own already
#: refuses them with a code that says more. Listed here rather than added to the tag's attribute
#: set: they are NOT attributes of the tag, they are attributes with a better complaint.
_HAS_ITS_OWN_REFUSAL = frozenset({"mix:repeat", "mix:separator"})


#: The tags that hold lines and read nothing themselves: a block and the fixtures.
_LINE_HOLDERS = (
    "block", "before", "after", "before_block", "after_block", "delimiter_block", "before_line",
    "after_line", "delimiter_line",
)  # fmt: skip

# Tuples, in the reference's order: the order is the tie-break when two names are equally
# near a misspelling, so a set would offer a different did-you-mean from one run to the next.
CLOSED_TAG_ATTRIBUTES = {
    **{tag: ("comment",) for tag in _LINE_HOLDERS},
    "env": ("count", "seed", "local", "inject", "mode", "engine", "comment"),
    "sequence": ("name", "parent", "uniq", "comment"),
    "line": ("if", "each", "comment"),
    "group": ("if", "each", "comment"),
    "tdc": ("version", "v", "regex_max_length", "comment"),
    "mix": ("name", "percent", "parent", "flag", "comment"),
    # `percent` is NOT here: a <switch> picks its case from `on=`, and <case> requires
    # `is=` (TDC137). The percentage short-form belongs to <mix>.
    "switch": ("name", "on", "comment"),
    "case": ("is", "if", "anomaly", "default", "comment"),
    "map": ("comment",),
    "default": ("comment",),
    "data": ("if", "pair", "name", "type", "comment"),
    "pool": ("name", "count", "per", "renew", "comment"),
    # A group wrapper says what must hold BETWEEN the sequences inside it; it has no
    # settings of its own. uniq="true" is an attribute of <sequence>, not of <uniq> —
    # writing it on the wrapper is a common slip and now says so.
    "uniq": ("comment",),
    "distinct": ("comment",),
    # An assertion is its two attributes and nothing else.
    "assert": ("that", "each", "says", "comment"),
}

# Where each construct belongs — the "put it in X" half of a placement complaint.

PLACEMENT_HINTS = {
    "gen": "A <gen> lives inside a <sequence> (or a <case> of a <mix>/<switch>).",
    "mix": (
        "A <mix> is a named env-level construct — declare it directly in <env> and use ${{Name}}."
    ),
    "switch": (
        "A <switch> is a named env-level construct — declare it directly in <env> and use "
        "${{Name}}."
    ),
    "case": "A <case> belongs inside a <mix> or a <switch>.",
    "map": "A <map> belongs inside a <switch>.",
    "default": "A <default> belongs inside a <switch>.",
    "line": "A <line> belongs inside a <block> (or a before/after fixture).",
    "group": "A <group> belongs inside a <block> or a fixture, around the <line>s it repeats.",
    "sequence": "A <sequence> belongs directly inside <env>.",
    # A <data> has no value of its own: it JOINS the value of the thing around it. Written
    # where there is nothing to join — straight into <tdc>, <env>, <block> or <pool> — it
    # rendered nothing and said nothing.
    "data": (
        "A <data> joins the value of the <line>, <sequence> or <case> it sits in — "
        "on its own there is nothing for it to join."
    ),
}

# The binary operators the evaluator implements. Anything else is refused, not ignored.
SUPPORTED_BINARY = (
    "==",
    "!=",
    "===",
    "!==",
    "<",
    ">",
    "<=",
    ">=",
    "&&",
    "||",
    "+",
    "-",
    "*",
    "/",
    # Euclidean, matching <mod>: -3 % 2 is 1 here and -1 in JavaScript, Java, C# and Rust.
    "%",
    # Set membership: `Country in [US, CA, MX]`.
    "in",
)

# What an if= may call, and how many arguments each takes; None as the upper bound means
# variadic. Every one is EXACT — comparisons and the arithmetic IEEE-754 pins down — so the five
# implementations cannot disagree. Transcendental functions are absent for that reason alone.
EXPR_FUNCTIONS: dict[str, tuple[int, int | None]] = {
    "abs": (1, 1),
    "ceil": (1, 1),
    "clamp": (3, 3),
    "acos": (1, 1),
    "acosh": (1, 1),
    "asin": (1, 1),
    "asinh": (1, 1),
    "atan": (1, 1),
    "at": (2, 2),
    "atan2": (2, 2),
    "atanh": (1, 1),
    "beta": (2, 2),
    "cbrt": (1, 1),
    "contains": (2, 2),
    "cos": (1, 1),
    "count": (1, 1),
    "degrees": (1, 1),
    "digamma": (1, 1),
    "cosh": (1, 1),
    "ends_with": (2, 2),
    "erf": (1, 1),
    "erfc": (1, 1),
    "exp": (1, 1),
    "expm1": (1, 1),
    "gamma": (1, 1),
    "gauss": (3, 3),
    "hash": (2, 2),
    "noise": (3, 3),
    "prev": (2, 2),
    "hypot": (2, 2),
    "floor": (1, 1),
    "is_empty": (1, 1),
    "join": (2, 2),
    "len": (1, 1),
    "lerp": (3, 3),
    "lgamma": (1, 1),
    "log": (1, 1),
    "log10": (1, 1),
    "log1p": (1, 1),
    "log2": (1, 1),
    "lower": (1, 1),
    "max": (1, None),
    "mean": (1, 1),
    "median": (1, 1),
    "min": (1, None),
    "pow": (2, 2),
    "radians": (1, 1),
    "round": (1, 1),
    "sign": (1, 1),
    "sin": (1, 1),
    "sinh": (1, 1),
    "split": (2, 2),
    "sqrt": (1, 1),
    "starts_with": (2, 2),
    "stddev": (1, 1),
    "sum": (1, 1),
    "tan": (1, 1),
    "tanh": (1, 1),
    "trunc": (1, 1),
    "upper": (1, 1),
    "zeta": (1, 1),
}
EXPR_FUNCTION_NAMES = tuple(sorted(EXPR_FUNCTIONS))

# Not available, and not typos either. Someone writing cos(_count) knows what they meant, and
# "did you mean abs?" is worse than saying nothing.
PLANNED_EXPR_FUNCTIONS = (
    "airy",
    "besselj",
    "bessely",
    "elliptic_e",
    "elliptic_k",
    "polygamma",
)


def _nearest(needle: str, candidates: tuple[str, ...]) -> str | None:
    """The closest candidate, or None when nothing is close enough — the shared ``closest_match``,
    so a case-only difference wins here as it does everywhere else."""
    return closest_match(needle, candidates) or None


SUPPORTED_UNARY = ("!", "-", "+")

# What may sit directly inside <env>.
# In the reference's order: an unknown child of <env> is offered its near name from this list as
# written, so a tie goes the same way in every implementation.
ENV_CHILD_ORDER = (
    "sequence", "mix", "switch", "pool", "uniq", "distinct", "assert", "before", "after",
    "before_block", "after_block", "delimiter_block", "before_line", "after_line",
    "delimiter_line",
)  # fmt: skip
ENV_CHILDREN = frozenset(ENV_CHILD_ORDER)

# What may sit directly inside <sequence>: the generator(s), literal text between them, a
# <distinct> wrapper grouping fields, or a <compute> that derives the value.
SEQUENCE_CHILDREN = frozenset({"gen", "data", "distinct", "compute"})

# <distinct>/<uniq> mean two different things by position, and so hold two different sets.
# Inside a <sequence> they group the FIELDS of one record; at <env> level, whole COLUMNS.
# One list for both refuses working configs.
DISTINCT_CHILDREN = frozenset({"gen"})
# The paired `<gen …></gen>` takes only `<data>` in its body.
GEN_CHILDREN = frozenset({"data"})
ENV_GROUP_CHILDREN = frozenset({"sequence", "mix", "switch"})

# Deliberately generous: too SHORT a list refuses configs that work, while too long a one
# merely leaves a little of the old silence in place.
# No "data". A pool publishes NAMED fields — ${{Ref.a}} — and a bare <data> has no name, so
# nothing can address it. The composed form works one level in, inside the member's <sequence>.
POOL_CHILDREN = frozenset({"sequence", "mix", "switch", "uniq", "distinct"})

# A fixture holds literal text and <line>s.
#: A fixture body is made of ``<line>``s and nothing else.
#:
#: ``data`` used to be on this list, and every renderer only ever walks ``<line>`` — so
#: ``<before><data>x</data></before>`` validated and emitted nothing at all. The list is what the
#: "Allowed inside" note prints, so it has to say what the renderer actually does.
FIXTURE_CHILDREN = frozenset({"line", "group"})

# What may sit directly inside <switch>.
SWITCH_CHILDREN = frozenset({"map", "case", "default"})

# What may sit directly inside <case>, in the reference's order (the did-you-mean tie-break).
CASE_CHILDREN = ("data", "gen", "mix", "switch")

# Why a condition on a typed column cannot be honoured — said for a <data if=> and a <line if=>.
_CONDITIONAL_COLUMN_HINT = (
    "A column has one cell per card, collected whether or not the line was rendered \u2014 the "
    "condition would be dropped and the typed file would disagree with the text one. Put the "
    'condition on the sequence instead (<gen if="\u2026">) and declare the column nullable: an '
    "empty cell in a nullable column is a NULL."
)

# What may sit directly inside <block> and <line>.
BLOCK_CHILDREN = frozenset({"line", "group"})
LINE_CHILDREN = frozenset({"data", "gen", "mix", "switch"})

FIXTURE_TAGS = frozenset(
    {
        "before", "after", "before_block", "after_block", "delimiter_block",
        "before_line", "after_line", "delimiter_line",
    }
)  # fmt: skip

# Tags refused inside <pool>, with the reason each one is refused.
FORBIDDEN_IN_POOL = {
    "block": "a pool has no output of its own — it is a table other columns read",
    "before": "fixtures describe a file, and a pool is not written to one",
    "after": "fixtures describe a file, and a pool is not written to one",
    "before_block": "fixtures describe a file, and a pool is not written to one",
    "after_block": "fixtures describe a file, and a pool is not written to one",
    "delimiter_block": "fixtures describe a file, and a pool is not written to one",
    "before_line": "fixtures describe a file, and a pool is not written to one",
    "after_line": "fixtures describe a file, and a pool is not written to one",
    "delimiter_line": "fixtures describe a file, and a pool is not written to one",
    "pool": "a pool stays a flat table — point one pool at another instead of nesting them",
}

# Measured on the reference: ~320 bytes a member with four fields.
POOL_WARN_MEMBERS = 100_000
POOL_MAX_MEMBERS = 1_000_000


# Everything a <gen> may carry, whatever its type.
# These eight are NOT here, and their absence is deliberate: seed, engine,
# version, inject belong to <env> or <tdc>; uniq to <sequence>; is to <case>;
# on to <switch>; v to <tdc>. The list was one flat union of every attribute
# name in the language, so writing any of them on a <gen> passed in silence
# while the reference refused it — a config that ran differently depending on
# which implementation you happened to use.
#: The way out for a `uniq="true"` value that has no list to draw from.
_COUNTER_HINT = (
    "A counter never repeats, so build the value around one instead of asking for uniq=: "
    '<sequence name="Email"><data>user</data><gen type="increment"/><data>@example.test</data>'
    "</sequence>. Or draw from something that lists its values — a text list, a value-list "
    "pack, a file column, a plain integer range, a regex."
)


#: Digits, with spaces around them if the author left some: no other script's, no sign but ``+``.
_WHOLE_COUNT = pattern(r"\s*\+?[0-9]+\s*")

#: The most rows a run can have, the same in all five implementations.
_MAX_COUNT = 2_147_483_647

#: ``'North'`` or ``"North"``: not a name, not an empty pair of quotes, no escape inside.
_QUOTED = re.compile(r"""(?:'([^'\\]+)'|"([^"\\]+)")""")

#: What to write instead of a word that is neither true nor false, by attribute.
_TOKENS_HINT = (
    "Use Moment-like tokens such as YYYY-MM-DD, DD.MM.YYYY, L, LL, or bracket literals [text]."
)

_BOOLEAN_HINTS = {
    "distinct": 'distinct="true" draws a repeat list without replacement. Omit it, or write '
    'distinct="false".',
    "uniq": 'uniq="true" gives every row a value no other row has. Omit it, or write uniq="false".',
    "cycle": 'cycle="false" stops the run when an order="sequential" list has no value left; '
    'cycle="true", which is also what leaving it out means, starts the list again.',
    "header": 'header="true" skips the first row of the file. Omit it, or write header="false", '
    "when the first row is a value like the others.",
    "anomaly": 'anomaly="true" on a <case> marks its rows in the column flag= names. Omit it, or '
    'write anomaly="false".',
}


def _locales_having(packs, path: str) -> list[str]:
    """The locales that ship this path, sorted — what the refusal offers instead of guessing.

    "The `en` pack ships it" was true and narrow: a path may live in eighty-six locales, and
    naming one told a reader to write `local="en"` when the locale they wanted was there all
    along.
    """
    if packs is None:
        return []
    found = set()
    for address in packs.addresses():
        dot = address.find(".")
        if dot > 0 and address[dot + 1 :] == path:
            found.add(address[:dot])
    return sorted(found)


def _candidates(names, most: int = 6) -> str:
    """A list of allowed names, truncated the way the reference truncates every long one.

    Six then "… (N more)". Printed in full, a fifteen-name list buries the one the reader is
    scanning for, and each implementation cut it at a different place — or not at all.
    """
    names = list(names)
    if len(names) <= most:
        return ", ".join(names)
    return ", ".join(names[:most]) + f", … ({len(names) - most} more)"


#: Attributes whose refusal has a SENTENCE of its own, keyed `tag:attribute`.
#:
#: The generic complaint — check the spelling — is right about a typo and useless about a word
#: written in the wrong place, which is what these are. `count=` on a <gen> is not a misspelling
#: of anything; it is `<env count=>` or `repeat=`, and saying so is the difference between a
#: reader fixing it and a reader hunting for a spelling that was never wrong.
_MISPLACED = {
    "gen:parent": (
        "parent= selects which rows a whole <sequence> or <mix> builds on; move it there. "
        "A <gen> inside one is already filtered by it."
    ),
    # Not a misplacement but the same failure: a word readers reach for that the language
    # spells differently. The nearest accepted string to `phase` is `case`, which sends
    # someone shifting a seasonal wave off to look at branching.
    "gen:phase": (
        "A seasonal wave is shifted with peak_at=, which names the ROW the wave peaks on, "
        'counted from 0, rather than an angle: peak_at="181" over period="365" puts the peak at '
        "the first of July."
    ),
    # `count` belongs to <env> (rows in the run) and to <pool> (members in the table). On a
    # <gen> nothing reads it, and it looks exactly like a way to ask for several values —
    # which is `repeat=`.
    "gen:count": (
        "count= is the size of the run on <env> and the size of the table on <pool>. "
        "For several values in ONE row use repeat=."
    ),
    # `flag` names the ground-truth column of a <mix>. The nearest thing on a <gen> is
    # anomaly_flag=, and someone reaching for `flag` there wants it.
    "gen:flag": (
        "flag= names the branch-recording column of a <mix>. The <gen> equivalent is "
        "anomaly_flag=, which records which rows were made outliers."
    ),
    "switch:percent": (
        "percent= splits rows between the branches of a <mix>. A <switch> chooses its case "
        "from the value of on=, so there is nothing here to split."
    ),
    **{
        f"{tag}:if": 'if= belongs on a <line>: <line if="…">. This tag only holds the lines.'
        for tag in _LINE_HOLDERS
    },
    **{
        f"{tag}:each": 'each= belongs on a <line> or a <group> inside: <line each="…">.'
        for tag in _LINE_HOLDERS
    },
}

#: The generic complaint, for an attribute with no sentence of its own.
_UNKNOWN_GEN_ATTR = (
    "Check the spelling, or see the attributes reference for what a generator takes."
)

#: In the reference's order, which is the tie-break when two names are equally near a
#: misspelling — the did-you-mean has to name the same one in every implementation.
GEN_ATTR_ORDER = (
    # engine-level wrappers, applied whatever the type
    "name", "type", "value", "if", "comment", "case", "mask", "order", "cycle", "repeat",
    "separator", "accumulate", "distinct", "of", "reset", "op", "plus", "missing", "missing_as",
    "missing_when", "anomaly", "anomaly_factor", "anomaly_flag", "local", "weight", "read",
    "sample",
    # read by one generator type or another
    "expr", "lengths", "filter", "percent", "first_zero", "include", "exclude", "length",
    "decimals", "distribution", "regex_max_length", "alphabet", "format", "from", "to", "oldest",
    "youngest", "precision", "range", "step", "weekdays", "src", "column", "header", "delimiter",
    "row", "base", "trend", "period", "amplitude", "peak_at", "noise", "noise_correlation",
    "points", "upper", "lower", "y_range", "fit", "interp", "spread", "ink_threshold", "mode",
    "in", "on_error", "timeout", "secret", "batch", "parallel",
    # parameters of the named distributions
    "mean", "sd", "meanlog", "sdlog", "rate", "alpha", "xmin", "shape", "scale", "min", "max",
    "lambda", "beta", "s", "n",
)  # fmt: skip
GEN_ATTRS = frozenset(GEN_ATTR_ORDER)

#: Which generator types actually read a given attribute. An attribute in `GEN_ATTRS` is spelled
#: correctly for SOME generator; this says whether it means anything for THIS one. Without it a
#: `min=`/`max=` on a number and a `range=` on anything but a date pass silently and are dropped.
#: The output wrappers a generator type does NOT put its value through.
#:
#: ``running`` and ``stat`` are resolved before the formatting layer runs — they read a column
#: that already exists and publish the number as it stands — so these sat on them doing nothing
#: while ``check`` called the config valid. Refused rather than implemented: the answer already
#: exists one step later and is better, because the interpolation filter runs where the value is
#: PRINTED, so ``${{Total|mask:x}}`` works today.
# The same, for a date measured from another column — keyed on ``of=``, not on a type.
#
# ``percent=`` is here and not in the map below because the other three are numbers and a
# quota over a derived number is a different argument; a date offset is a DATE, and a quota
# over "row N plus seven days" would have to invent which rows get the offset and which keep
# the original. Refused, like the rest.
OFFSET_WRAPPERS_NOT_READ: frozenset[str] = frozenset(
    {
        "mask",
        "case",
        "missing",
        "missing_as",
        "missing_when",
        "repeat",
        "anomaly",
        "anomaly_factor",
        "percent",
    }
)

WRAPPERS_NOT_READ: dict[str, frozenset[str]] = {
    "running": frozenset(
        {
            "mask",
            "case",
            "missing",
            "missing_as",
            "missing_when",
            "repeat",
            "anomaly",
            "anomaly_factor",
        }
    ),
    "stat": frozenset(
        {
            "mask",
            "case",
            "missing",
            "missing_as",
            "missing_when",
            "repeat",
            "anomaly",
            "anomaly_factor",
        }
    ),
    # A formula is resolved in declaration order, before the formatting layer runs — the same
    # position `running` and `stat` hold, and so the same list. Over 20 rows each of these came
    # out byte-identical to the plain run while `check` called the config valid.
    "formula": frozenset(
        {
            "mask",
            "case",
            "missing",
            "missing_as",
            "missing_when",
            "repeat",
            "anomaly",
            "anomaly_factor",
        }
    ),
    # A pool reference hands the row a whole MEMBER from a table built before the run. There is
    # no value of its own for the formatting layer to reach, so every one of these sat on it doing
    # nothing while `check` called the config valid — six rows over a four-member pool came out
    # byte-identical with and without each of them.
    "pool": frozenset(
        {
            "mask",
            "case",
            "missing",
            "missing_as",
            "missing_when",
            "repeat",
            "anomaly",
            "anomaly_factor",
            "percent",
        }
    ),
}

ATTRIBUTE_OWNERS: dict[str, frozenset[str]] = {
    # A list to walk — or, on a date, a range walked instead of drawn.
    "order": frozenset({"text", "file", "date"}),
    "cycle": frozenset({"text", "file", "date"}),
    # How far each row moves. A counter's stride and a walked date range mean the same thing in
    # their own units, which is why they borrow one word.
    "step": frozenset({"date", "increment", "decrement"}),
    # The seasonal wave's highest row.
    "peak_at": frozenset({"timeseries"}),
    "weekdays": frozenset({"date"}),
    # Where the characters come from.
    "alphabet": frozenset({"symbol"}),
    # The external source and how to read it. `pattern` is here because a drawn curve is loaded
    # the same way — src="curve.svg", src="curve.png".
    "src": frozenset({"file", "http", "pattern"}),
    "column": frozenset({"file"}),
    "header": frozenset({"file"}),
    "delimiter": frozenset({"file"}),
    "row": frozenset({"file"}),
    # How a source file is READ: as a bag of values (the default) or as a sorted sample the run
    # interpolates between. Only `file` has a source to read.
    "read": frozenset({"file"}),
    # Whether that quantile read DRAWS from the distribution or sweeps it evenly.
    "sample": frozenset({"file"}),
    # The network generator's own knobs.
    "in": frozenset({"http"}),
    "on_error": frozenset({"http"}),
    "timeout": frozenset({"http"}),
    "secret": frozenset({"http"}),
    "batch": frozenset({"http"}),
    "parallel": frozenset({"http"}),
    # The drawn curve.
    "points": frozenset({"pattern"}),
    "upper": frozenset({"pattern"}),
    "lower": frozenset({"pattern"}),
    "y_range": frozenset({"pattern"}),
    "fit": frozenset({"pattern"}),
    "interp": frozenset({"pattern"}),
    "spread": frozenset({"pattern"}),
    "ink_threshold": frozenset({"pattern"}),
    # The column a whole-column construct reads, and what it does with it. On a date, `of=`
    # measures from a sibling instead of drawing, and `plus=` is the distance.
    "of": frozenset({"running", "stat", "date"}),
    "reset": frozenset({"running"}),
    "op": frozenset({"stat"}),
    "plus": frozenset({"date"}),
    # The synthetic series.
    "base": frozenset({"timeseries", "running"}),
    "trend": frozenset({"timeseries"}),
    "period": frozenset({"timeseries"}),
    "amplitude": frozenset({"timeseries"}),
    "noise": frozenset({"timeseries"}),
    "noise_correlation": frozenset({"timeseries"}),
    # Zero-padding a numeric range.
    "first_zero": frozenset({"number"}),
    # ── The date's own vocabulary ─────────────────────────────────────────────────────────
    #
    # from=/to= are the trap that reopened this table. They are the natural words for a numeric
    # range, they are real attributes, and a number generator has never read them:
    #
    #     <gen type="number" from="1000" to="9999"/>   ->  3 4 4 6
    #
    # Four-digit ids asked for, single digits produced, check calling the config valid.
    "from": frozenset({"date"}),
    "to": frozenset({"date"}),
    "format": frozenset({"date"}),
    "precision": frozenset({"date"}),
    # The birth window, read only where a birthday is drawn.
    "oldest": frozenset({"date"}),
    "youngest": frozenset({"date"}),
    # The language of month names, and which data packs an address is looked up in. Anywhere else
    # there is no text of the engine's own to translate.
    "local": frozenset({"date", "template"}),
    # ── The shape of a drawn value ────────────────────────────────────────────────────────
    #
    # length= on a text or a regex is the second-most natural thing to write and does nothing:
    # a text walks the list you gave it, and a regex is as long as its pattern says.
    "length": frozenset({"number", "symbol"}),
    "include": frozenset({"number", "symbol"}),
    "exclude": frozenset({"number", "symbol"}),
    # How many places the answer is printed to. Four generators produce a number they may have
    # to round; the rest produce text, which has no places.
    # `file` is on the list only because `read="quantile"` makes it produce a number — an
    # interpolated point between two observations, written to the source's precision by default.
    "decimals": frozenset({"number", "timeseries", "pattern", "stat", "formula", "file"}),
    "distribution": frozenset({"number"}),
    "expr": frozenset({"formula"}),
    # The shape of a repeat's LENGTHS — meaningless without `repeat=`, which is checked separately.
    "lengths": frozenset(
        {"text", "number", "date", "regex", "advanced_regex", "symbol", "template", "file"}
        | {"formula"}
    ),
    # Which members of a pool this row may draw from. Everywhere else there are no candidates to
    # narrow, and the row-level question is `if=`.
    "filter": frozenset({"pool"}),
    # The ceiling on what an unbounded pattern may expand to.
    "regex_max_length": frozenset({"regex", "advanced_regex"}),
    # How a drawing is read — as a curve or as a density.
    "mode": frozenset({"pattern"}),
    # A share of the generator's own list: the values of a text, the lengths of a number. The
    # shares of a <mix> stand on the <mix> itself, so no other type has a use for it.
    "percent": frozenset({"number", "text"}),
    # The legacy two-date span, read by the date generator and by the `date.range` builtin
    # template. On a number it is the wrong word for value="10..99" — and silently gave single
    # digits.
    "range": frozenset({"date", "template"}),
}

#: Parameters of the named distributions. They shape the DRAW, so they mean nothing unless
#: ``distribution=`` asked for one — ``min="10" max="20"`` on a plain number is the trap this
#: catches. Gated on the attribute rather than on the type, because that is how the engine reads
#: them.
DISTRIBUTION_PARAMS = frozenset(
    {
        "mean", "sd", "meanlog", "sdlog", "rate", "alpha", "xmin", "shape", "scale",
        "min", "max", "lambda", "beta", "s", "n",
    }
)  # fmt: skip

#: The two template paths no pack backs, and the parameters each reads. A pack declares its own
#: parameters and is judged against the registry; these two would otherwise be checked by nobody,
#: and `oldst="30"` for `oldest` is the same silent failure `persent` used to be.
BUILTIN_TEMPLATE_PARAMS: dict[str, tuple[str, ...]] = {
    "person.b_day": ("oldest", "youngest", "format", "precision"),
    "date.range": ("range", "format", "precision"),
}

#: What any template `<gen>` takes beside its path's own parameters — the wrappers the engine
#: applies around the produced value. In the reference's order (the did-you-mean tie-break).
_TEMPLATE_WRAPPERS = (
    "name", "type", "value", "if", "comment", "case", "mask", "repeat", "separator", "accumulate",
    "distinct", "missing", "missing_as", "anomaly", "anomaly_factor", "anomaly_flag", "flag",
    "local", "count",
)  # fmt: skip

GEN_TYPES = frozenset(
    {
        "text", "file", "template", "number", "regex", "advanced_regex", "symbol", "date",
        "increment", "decrement", "timeseries", "pattern", "http", "pool", "running", "stat",
        "formula",
    }
)  # fmt: skip

#: The generator types in the order the reference lists them — the common ones first.
#:
#: The order is the answer on a list the refusal CUTS: sorted, the six a reader is shown open with
#: `advanced_regex` where the reference opens with `text`. Declaration order — the common types
#: first — is what the reference prints.
GEN_TYPE_ORDER = (
    "text",
    "file",
    "template",
    "number",
    "regex",
    "advanced_regex",
    "symbol",
    "date",
    "increment",
    "decrement",
    "timeseries",
    "pattern",
    "http",
    "pool",
    "running",
    "stat",
    "formula",
)

# The document versions this runtime understands.
SUPPORTED_VERSION = "0.1.0"

_INTERPOLATION = re.compile(r"\$\{\{([^}]+)}}")
_VERSION = re.compile(r"^[0-9]+(?:\.[0-9]+)*$")


def _gen_element(child):
    """A ``<gen>``, self-closing or open/close alike."""
    el = child.selfClosingElement() or child.openCloseElement()
    return el if el is not None and el.name.text == "gen" else None


def _has_data_literal(seq) -> bool:
    """Does a sequence body write a ``<data>`` with text — a single space included — beside its
    gens, directly or inside a ``<distinct>``?"""
    for child in _elements(seq):
        data = child.dataElement()
        if data is not None and _data_text(data) != "":
            return True
        inner = child.openCloseElement()
        if inner is not None and inner.name.text == "distinct" and _has_data_literal(inner):
            return True
    return False


def _sequence_gens(seq) -> list:
    """Every ``<gen>`` of a sequence body, a ``<distinct>``-wrapped one included."""
    out = []
    for child in _elements(seq):
        gen = _gen_element(child)
        if gen is not None:
            out.append(gen)
            continue
        inner = child.openCloseElement()
        if inner is not None and inner.name.text == "distinct":
            out.extend(g for g in map(_gen_element, _elements(inner)) if g is not None)
    return out


def validate(
    document,
    base_dir: Path | None = None,
    packs: DataPacks | None = None,
    count: int | None = None,
    locale: str | None = None,
    default_locale: str | None = None,
):
    """Every diagnostic the config earns, in the order they were found.

    ``base_dir`` is where a relative ``src=`` resolves from — the config file's own folder.

    ``count`` is the row count the run will ACTUALLY use, when ``--count`` overrides the one
    in ``<env>``. Several warnings are arithmetic over the count, and one computed over the
    declared value while the run uses another is describing a run that is not happening.

    ``locale`` is the locale the CALLER asked for — ``--locale``, or the argument of that name —
    which the run takes instead of ``<env local="…">``. Without it a config was checked against one
    language and rendered in another: refused for a name list the run would never open, or passed
    and then stopped at the first row. ``default_locale`` is the project's own, from
    ``tdcv2.config.json``, for a config that names none.
    """
    v = _Validator(base_dir, packs, count, locale, default_locale)
    v.run(document)
    found = list(v.diagnostics)
    # What is wrong with the pack folders themselves: a file the scan read and could not place.
    if packs is not None:
        found.extend(packs.header_warnings())
    return found


# The XML entities somebody writes in an expression, and what they meant. The
# config LOOKS like XML, so `filter="price &lt;= Budget"` is what a careful person
# writes. TDC does not expand entities, so the parser sees nine characters where a
# `<` was meant and reports the character it tripped over, which tells the reader
# nothing about what to change.
_XML_ENTITIES = (("&lt;", "<"), ("&gt;", ">"), ("&amp;", "&"), ("&quot;", '"'), ("&apos;", "'"))


def _word_operator_hint(expression: str) -> str | None:
    """The hint for a condition joined by a word, as Python and SQL join theirs.

    ``A != 1 and B != 2`` reads as three expressions side by side, so without this the author is
    told to write one condition while looking at what they believe is one. Asked only once the
    expression has failed to be a single one, and never inside quotes, so
    ``A == "salt and pepper"`` and a sequence called ``and`` are left alone.
    """
    unquoted = re.sub(r"\"[^\"]*\"|'[^']*'", " ", expression)
    words = {word.lower() for word in re.split(r"[^A-Za-z0-9_$.]+", unquoted)}
    advice = []
    if "and" in words:
        advice.append('&& instead of "and"')
    if "or" in words:
        advice.append('|| instead of "or"')
    return f"Write {', and '.join(advice)}." if advice else None


def _xml_entity(expression: str):
    for found, means in _XML_ENTITIES:
        if found in expression:
            return found, means
    return None


# `uniq` over many rows holds the whole column in memory — say so before the run.
# A <pool> has warned since TDC234; uniq does the same thing and said nothing.
# 250 bytes a value is MEASURED (peak RSS against row count, slope over an
# eight-fold range) — see typescript/src/validator/uniq-memory.ts for the table.
_UNIQ_BYTES_PER_VALUE = 250
_UNIQ_WARN_ROWS = 100_000


def _megabytes(byte_count: int) -> str:
    mb = byte_count / 1024 / 1024
    return f"{mb / 1024:.1f} GB" if mb >= 1024 else f"{round(mb):,} MB"


# The functions that hand back a list. `at` reads one, and nothing else does today; when a
# second joins, it goes here and the check above stays put.
LIST_RETURNING_FUNCTIONS = ("split",)


@dataclasses.dataclass(frozen=True, slots=True)
class _ExprSite:
    """Where an expression stands, and what may stand where inside it."""

    label: str
    article: str
    line: int
    column: int
    #: Why ``prev()`` cannot be read here, when it cannot. A formula answers for itself.
    no_prev: str | None
    #: The nodes a list MADE by a function may stand at, by identity: ``split(A, ",")`` written
    #: twice is two equal nodes in two places.
    list_places: set[int] = dataclasses.field(default_factory=set)

    def mark_list_place(self, node) -> None:
        """``node`` may be a list — and, when it is a ternary, so may either of its branches."""
        while isinstance(node, Conditional):
            self.list_places.add(id(node))
            self.mark_list_place(node.consequent)
            node = node.alternate
        self.list_places.add(id(node))


def _provably_not_a_list(node, lists: frozenset[str] = frozenset()) -> bool:
    """Whether a subexpression can be shown, from the text alone, never to be a list.

    A name is one unless it names a list column (see ``_collect_list_columns``), which hands the
    list functions its elements.
    """
    if isinstance(node, Name):
        return node.value not in lists
    if isinstance(node, Member):
        return node.dotted not in lists
    if isinstance(node, (Num, Str, Bool, Null)):
        return True
    if isinstance(node, Call):
        return node.name not in LIST_RETURNING_FUNCTIONS
    return False


def _bad_index_literal(node) -> str | None:
    """A written-out index that is not one, as it should read back in the message."""
    if isinstance(node, Str):
        return f'"{node.value}"'
    if isinstance(node, Num):
        value = node.value
        whole = value == int(value) if isinstance(value, float) else True
        if whole and value >= 0:
            return None
        return numbers.to_text(float(value)) if isinstance(value, float) else str(value)
    # A parser that does not fold a sign into the literal leaves a minus in front of it.
    if isinstance(node, Unary) and node.op == "-" and isinstance(node.operand, Num):
        inner = node.operand.value
        return "-" + (numbers.to_text(float(inner)) if isinstance(inner, float) else str(inner))
    return None


#: What a line that walks a list publishes beside the row's own names.
_ITEM_BUILTINS = frozenset({"_item", "_item_id"})

#: The four types that are a WHOLE COLUMN read from other columns.
_DERIVED_TYPES = frozenset({"running", "stat", "formula"})


def _is_derived(type_: str | None, attrs: dict[str, str]) -> bool:
    """Is this `<gen>` a whole column read from other columns?"""
    if type_ is None:
        return False
    if type_ in _DERIVED_TYPES:
        return True
    return type_ == "date" and bool(trim(attrs.get("of") or ""))


#: The end of a placement sentence, by where the `<gen>` stands.
_PLACE_WHERE = {
    "branch": "be the fallback branch of a conditional sequence",
    "case": "sit inside a <case>",
    "part": "be one part of a composed <sequence>",
    "field": "be a field of a compound <sequence>",
}


def _sequence_shape(seq) -> str:
    """What a ``<sequence>`` is, for the placement rules: conditional, simple, or a record.

    The reference's reading: any ``if=`` makes it conditional; every gen named makes it
    compound; more than one gen, or a ``<data>`` with text beside them, composed; one unnamed
    gen alone, simple.
    """
    gens: list[dict[str, str]] = []
    literal = False
    for child in _elements(seq):
        gen = _gen_element(child)
        if gen is not None:
            gens.append(_attrs(gen.attr()))
            continue
        data = child.dataElement()
        if data is not None and _data_text(data):
            literal = True
            continue
        inner = child.openCloseElement()
        if inner is not None and inner.name.text == "distinct":
            for g in _elements(inner):
                wrapped = _gen_element(g)
                if wrapped is not None:
                    gens.append(_attrs(wrapped.attr()))
                    continue
                wrapped_data = g.dataElement()
                if wrapped_data is not None and _data_text(wrapped_data):
                    literal = True
    if any("if" in g for g in gens):
        return "conditional"
    # Every gen named and a literal beside them is composed: the literal is the value (the
    # builder always built it so), and calling it a compound refused it as a parent for having
    # none.
    if sum(1 for g in gens if "name" in g) == len(gens) and not literal:
        return "compound"
    if len(gens) > 1 or literal:
        return "composed"
    return "simple"


def _gen_place(shape: str | None, attrs: dict[str, str]) -> str:
    """Where one ``<gen>`` of a sequence body stands, given what the sequence is."""
    if shape == "conditional":
        return "branch"
    if shape in ("composed", "compound"):
        return "field" if "name" in attrs else "part"
    return "sequence"


def _calls_prev(source: str) -> bool:
    """Does this expression call ``prev()`` at all? Unparseable text answers no (TDC294)."""
    try:
        parsed = expr_parse(source)
    except ValueError:
        return False
    return bool(_prev_calls(parsed))


def _prev_targets(node) -> set[str]:
    """The column names appearing as the first argument of a ``prev()`` call.

    Read off the tree rather than the text, so ``prevention`` and a quoted "prev(" are
    not mistaken for the form.
    """
    found: set[str] = set()
    for args in _prev_calls(node):
        first = args[0]
        if isinstance(first, Name):
            found.add(first.value.split(".")[0])
    return found


def _prev_calls(node) -> list[tuple]:
    """The argument lists of every ``prev()`` call in the tree."""
    return [
        each.args
        for each in each_node(node)
        if isinstance(each, Call) and each.name == "prev" and each.args
    ]


def _repeat_note(type_: str, value: str | None, measures_from: bool) -> str:
    """Why ``repeat=`` cannot sit on a generator that publishes one value per row.

    Kept apart from the formatting-layer note the other wrappers get: that one ends by pointing
    at ``${{Total|mask:x}}``, which answers ``mask=`` and is no answer to someone asking for a
    list.
    """
    if type_ == "pool":
        pool = trim(value or "") or "Products"
        return (
            f'a type="pool" reference draws one member of "{pool}" per row — a whole record — so '
            "there is no list for repeat= to build. A list in one cell is repeat= on a generator "
            'that draws values, such as type="text" or type="regex"; to print every member of '
            f'the pool, iterate it with <line each="{pool}">.'
        )
    if measures_from:
        return (
            "a date measured from another column with of= has one date per row, measured from "
            "that row's source, so there is no list for repeat= to build."
        )
    return (
        f'a type="{type_}" generator publishes one value per row, computed from columns that '
        "already exist, so there is no list for repeat= to build."
    )


def _laid_out_on_disk(sequence) -> bool:
    """A compound whose drawn fields are all ``type="text"`` and that has no ``parent=``.

    The one ``uniq`` the disk engine lays out from the lists alone, in memory that does not follow
    the row count. The router's own rule, read from the tags.
    """
    if "parent" in _attrs(sequence.attr()):
        return False
    drawn = [_attrs(child.attr()) for child in _child_elements(sequence)]
    return bool(drawn) and all("name" in g and g.get("type") == "text" for g in drawn)


def _why_held(in_pool: bool, on_disk: bool) -> str:
    """Why the column is held, for the shape at hand — and the shape that is not."""
    measured = "About 250 bytes a value, measured; a compound measures higher."
    if in_pool:
        return (
            "A pool is built in memory before the first row, and a uniq column in it is held "
            f"whole. {measured}"
        )
    if on_disk:
        return (
            f"The in-memory engine was asked for, and it holds the whole column. {measured} "
            "Without mode= and engine= this compound is laid out on disk, in memory that does not "
            "follow the row count."
        )
    return (
        "Never repeating a value means remembering every one taken, so this sequence runs in "
        f"memory whatever mode= asks for. {measured} A compound whose fields are all "
        'type="text" is the exception: it is laid out on disk.'
    )


def _values_per_row(attrs: dict[str, str]) -> int | None:
    """Values one row takes: ``repeat=``, or one. None when it is not one number."""
    try:
        spec = repeat_gen.parse(attrs)
    except ValueError:
        return None
    if spec is None:
        return 1
    return spec.min if spec.min == spec.max and spec.min > 0 else None


def _quoted_text(text: str) -> str | None:
    """The text of ``'North'`` or ``"North"`` — None for a name, an empty pair or an escape."""
    m = _QUOTED.fullmatch(text)
    return None if m is None else m.group(1) or m.group(2)


_POSITIONS = ("_item", "_first", "_last")


def _position_names(each_name: str) -> frozenset[str]:
    """What a walked name publishes about the walk: which element this is, first, last."""
    return frozenset(f"{each_name}.{p}" for p in _POSITIONS)


def named_engine_refuses(document, message: str) -> Diagnostic:
    """The TDC342 of a named engine that cannot build the config, at the attribute that named it."""
    tdc = _find(document, "tdc")
    env = _find(tdc.content(), "env") or tdc
    by = "engine" if _attrs(env.attr()).get("engine") else "mode"
    line, column = _at(env, by)
    return Diagnostic.error(
        "TDC342",
        message,
        f"Leave {by}= out, and the run picks an engine that can build every column.",
        line,
        column,
    )


class _Validator:
    __slots__ = (
        "base_dir",
        "below_pool",
        "count_override",
        "current_sequence",
        "custom_inject",
        "date_columns",
        "declared_above",
        "declared_above_listed",
        "declared_fields",
        "declared_names",
        "declared_order",
        "diagnostics",
        "document_regex_max_length",
        "drawn_values",
        "duplicate_fields",
        "each_pools",
        "env_count",
        "env_names",
        "expr_scope",
        "expression_extra",
        "expression_withheld",
        "fields_read",
        "finite_values",
        "group_members",
        "in_memory",
        "line_names",
        "list_columns",
        "list_separators",
        "lists_in_reach",
        "lists_in_rows",
        "lists_in_text",
        "locale",
        "locale_override",
        "member_references",
        "packs",
        "pending_case_data",
        "pending_expressions",
        "pending_filters",
        "pool_field_values",
        "pool_fields",
        "pool_member_nodes",
        "pool_member_pool",
        "pool_member_scope",
        "pool_references",
        "pool_scopes",
        "pool_sizes",
        "pools_read",
        "row_link_gens",
        "row_pool_columns",
        "row_pools",
        "row_reading_pools",
        "rows",
        "sequential",
        "template_paths",
        "told_not_built",
        "valueless_names",
        "walked_pool",
    )

    def __init__(
        self,
        base_dir: Path | None,
        packs: DataPacks | None,
        count_override: int | None = None,
        locale: str | None = None,
        default_locale: str | None = None,
    ) -> None:
        self.diagnostics: list[Diagnostic] = []
        self.base_dir = base_dir
        self.packs = packs
        self.document_regex_max_length = regex.DEFAULT_MAX_LENGTH
        # The locale the caller asked for, which the config's own does not change.
        self.locale_override = locale
        self.locale = locale if locale is not None else default_locale or "en"
        # The run length from <env count="…">. Needed by checks whose answer
        # depends on SIZE rather than shape — what a uniq column costs is
        # nothing at a hundred rows and gigabytes at ten million.
        self.env_count = 0
        # How many rows the run makes, whoever says so: `--count`, `<env count=>` or neither.
        self.rows = config_builder.DEFAULT_COUNT
        # `<env mode="sequential">`, the one mode `prev()` works in, and whether `<env>` names the
        # in-memory engine, by mode or by number.
        self.sequential = False
        self.in_memory = False
        # `--count` decides how many rows the run makes, so it decides what the
        # arithmetic warnings are about. A warning computed over the declared
        # count while the run uses another describes a run that is not happening.
        self.count_override = count_override
        # Every sequence name the config declares — what an interpolation may refer to. A dict
        # used as a set that keeps insertion order: the reference holds these in a list, and the
        # TDC308 note lists them the way the config declares them.
        self.declared_names: dict[str, None] = {}
        self.declared_order: list[str] = []
        #: Dotted field names in DECLARATION order — `P.zeta`, `P.alpha`, not sorted.
        #:
        #: `declared_names` holds every name, sequences and fields mixed. The reference
        #: lists a compound's fields the way the config writes them, so a reader matching the
        #: note against the <sequence> above reads down the same list; sorted, `zeta, alpha`
        #: came back as `alpha, zeta` and stopped being that list.
        self.declared_fields: list[str] = []
        # The sequence being walked right now, if it has a name. `declared_order`
        # deliberately excludes it — that is what makes "declared above" mean what it
        # says — so a check needing to know whose column this is cannot read it there.
        # `prev()` needs exactly that: naming your own column is meaningless in an
        # ordinary formula and is the entire point inside `prev`.
        self.current_sequence: str | None = None
        # Field names per <pool>, and the sequences that draw a whole member from one.
        self.pool_fields: dict[str, list[str]] = {}
        # Of those fields, the ones whose value list the config writes down, and which pools any
        # reference names at all — TDC225 and TDC231.
        self.pool_field_values: dict[str, dict[str, list[str]]] = {}
        self.pools_read: set[str] = set()
        self.pool_references: set[str] = set()
        # Names declared at the TOP level, which is what a filter= may compare against. A pool's
        # members are its own columns and share no namespace with the run's, so a pool holding an
        # `id` must not collide with the run's `id` — nor look like an ambiguity when it is none.
        self.env_names: set[str] = set()
        # A `<gen name=…>` repeating a field name above it, by node: reported where it stands
        # when the walk reaches it, and not judged as a generator on top.
        self.duplicate_fields: dict[int, tuple[str, str]] = {}
        #: See `_template_paths`.
        self.template_paths: tuple[list[str], frozenset[str]] | None = None
        self.pool_member_nodes: set[int] = set()
        # Those of them that produce a list, which is what each= may walk.
        #: The lists among the columns of the rows — what an ``each=`` can walk — in the order
        #: they are declared, and the columns with a list beside other text.
        self.lists_in_rows: list[str] = []
        self.lists_in_text: list[str] = []
        # The lists a gen of the declaration being walked can name: a date is measured from one
        # cell, so `of=` on any of these is refused.
        self.lists_in_reach: frozenset[str] = frozenset()
        #: Every ``<gen>`` carrying a ``row=``, wherever it sits. A link is checked once the
        #: whole ``<env>`` has been walked because its members are free to live in different
        #: sequences — which is exactly the case a per-sequence check misses.
        self.row_link_gens: list[row_links.Member] = []
        #: ``<env inject="…">`` names a marker other than ``${{%}}``: a ``${{…}}`` in a ``<data>``
        #: is then text to print, and nothing in it is a name to look up.
        self.custom_inject = False
        #: The pool whose members are being walked, by name.
        self.walked_pool: str | None = None
        #: Per pool, those of its members that draw a member of another pool.
        self.member_references: dict[str, set[str]] = {}
        #: The fields of the body being walked, declared once all of them are checked: the fields
        #: of one record are built together, so none of them is above another.
        self.fields_read: list[str] = []
        # The compounds: every <gen> named, so the sequence is a group of fields
        # and produces no value of its own — which is what parent= filters on.
        self.valueless_names: set[str] = set()
        # Sequences whose produced values are plainly the list in their value=. Which is what lets
        # if="Gender.Mail" be caught: the dot on a plain sequence asks about a VALUE, and here the
        # values are known. Only recorded where nothing rewrites them — see _finite_text_values.
        self.finite_values: dict[str, list[str]] = {}
        # The same, for what a sequence DRAWS before case= or mask= reshapes the cell:
        # parent="Kind.alpha" is a question about the draw.
        self.drawn_values: dict[str, list[str]] = {}
        # Every if= seen, where its complaint belongs in the report, and whether the builtins of
        # an each= line are in scope. The names cannot be checked as the walk passes: an
        # expression may name a sequence declared BELOW it, and the run resolves that happily.
        self.pending_expressions: list[
            tuple[
                int,
                str,
                int,
                int,
                bool,
                list[str] | None,
                frozenset[str],
                tuple[str, ...] | None,
                frozenset[str],
                str,
                set[str],
                str | None,
            ]
        ] = []
        # Every `<data>` written inside a `<case>`, held back until every name is known: only then
        # is a name declared BELOW the case told apart from one nobody declared.
        self.pending_case_data: list[tuple[int, str, int, int, read_above.Scope]] = []
        # The names a deferred expression may see, where they are NOT the run's. A <pool> member
        # reads its own pool and nothing else: the table is built before any row exists, so a
        # condition naming an env column is constant-false on every member. None means the run's
        # own names, which is every expression outside a pool.
        self.expr_scope: list[str] | None = None
        self.pool_member_scope: dict[int, list[str]] = {}
        # The same lists by pool: filled when the walk leaves the pool, every name known.
        self.pool_scopes: dict[int, list[str]] = {}
        # Which pool each of those members belongs to: a `filter=` written on one reads that
        # pool's fields, never the run's.
        self.pool_member_pool: dict[int, str] = {}
        # Each pool's member count, for what a uniq column INSIDE it costs.
        self.pool_sizes: dict[str, int] = {}
        # The names declared ABOVE the expression being checked, when it is a condition that
        # decides a column while that column is BUILT — `<gen if=>` and `missing_when=`. Naming a
        # column declared below it was answered differently by the two engines: the in-memory one
        # has not built that column yet, so the condition was constant-false, while the lazy
        # registry built it on demand and the condition resolved for real. Measured over five
        # rows from one seed, both answers defensible, which is why the config is refused instead
        # (TDC308). None means a condition read once the row is finished — `<data if=>`,
        # `<line if=>`, `<assert that=>` — where any column may be named.
        self.declared_above: frozenset[str] | None = None
        # The same names as the TDC308 note lists them: in declaration order, without a pool's
        # own members or the names the language provides (`_value`), as in the reference.
        self.declared_above_listed: list[str] = []
        # The columns of the run a member of a pool built in the row cannot see, as they are
        # declared below the pool: named so, and not as names nobody declared.
        self.below_pool: frozenset[str] = frozenset()
        # Which of the names not built yet the expression being checked was told about: once each.
        self.told_not_built: set[str] = set()
        # The pools a `<line each="Pool">` prints, read as surely as a `<gen type="pool">` reads
        # one (TDC231), and every list by the path `${{…}}` names it with, with its separator
        # (TDC312).
        self.each_pools: set[str] = set()
        self.list_separators: dict[str, str] = {}
        # The names the <line> being checked publishes — a walked pool's fields and the walked
        # name's positions — and, while a deferred condition is checked, the names the language
        # gave it. Both are whole paths whose root need not be a sequence: `Doctors.dept.id`.
        self.line_names: frozenset[str] = frozenset()
        self.expression_extra: frozenset[str] = frozenset()
        # The positions the condition being checked may not read — `Orders._last` in the `if=` of
        # `<line each="Orders">`. They count the elements the condition keeps, so they are not
        # there yet when it is asked. For a pool nothing of that name was declared and the
        # condition was refused; a list IS a sequence, so `Orders._last` read as "is this order the
        # word _last", which is never true, and the line vanished without a word.
        self.expression_withheld: frozenset[str] = frozenset()
        # What is asked about a filter= once every name is known, and where its complaint belongs in
        # the report. `None` back means there is nothing to complain about.
        self.pending_filters: list[tuple[int, Callable[[], Diagnostic | None]]] = []
        # The pools built again for every row (`per="row"`), and — once the walk reaches each —
        # the row's columns declared above it, which its members may read besides its fields.
        self.row_pools: dict[str, _RowPoolInfo] = {}
        self.row_pool_columns: dict[str, list[str]] = {}
        # Of those pools, the ones that read every column above them, and not the key of a group.
        self.row_reading_pools: set[str] = set()
        # The <sequence> members of a `<uniq>`/`<distinct>`, by node, with the group's tag: one
        # has to produce a single value (TDC129), said when the walk reaches the member.
        self.group_members: dict[int, str] = {}
        # The names an expression's list functions read as elements (TDC260).
        self.list_columns: frozenset[str] = frozenset()
        # The columns that print dates, and whether they can be compared (TDC344).
        self.date_columns = ordering.DateColumns()

    def _roots(self) -> list[Path]:
        """The folders a file source may name. Absent packs mean none were configured."""
        return [] if self.packs is None else self.packs.data_roots

    def run(self, document) -> None:
        tdc = _find(document, "tdc")
        if tdc is None:
            self._error(
                "TDC001",
                "document has no <tdc> root element",
                "Wrap your configuration in a single <tdc>…</tdc> root tag.",
                1,
                0,
            )
            return

        self._check_version(tdc)
        self._check_regex_max_length(tdc)
        try:
            self.document_regex_max_length = regex.parse_max_length(
                _attrs(tdc.attr()).get("regex_max_length")
            )
        except ValueError:
            self.document_regex_max_length = regex.DEFAULT_MAX_LENGTH

        self._check_one_tdc(document, tdc)
        self._check_one_env_one_block(tdc)
        env = _find(tdc.content(), "env")
        block = _find(tdc.content(), "block")
        if block is None:
            self._error(
                "TDC002",
                "<tdc> has no <block> child — nothing to render",
                "<block> describes the layout of each generated card. Add a <block>…</block> "
                "inside <tdc>.",
                _line(tdc),
                _column(tdc),
            )

        self._check_tdc_children(tdc)
        # One pass over the whole document, before anything else is judged: an attribute the
        # engine never reads is a silent no-op, and a near-miss spelling produces plausible,
        # wrong data. Reported first, wherever the tag stands, as the reference reports it.
        self._check_all_unknown_attrs(_elements(tdc))
        self._check_closed_tag_attrs("tdc", tdc.attr(), _line(tdc), _column(tdc))
        self._check_env_engine(env)
        # Printed anywhere in the output: a lookup table printed once in <before> is read too.
        self.each_pools = _each_pools(block)
        for child in _elements(env) if env is not None else []:
            fixture = child.openCloseElement()
            if fixture is not None and fixture.name.text in FIXTURE_TAGS:
                self.each_pools |= _each_pools(fixture)
        self.list_separators = _list_separators(env)
        if env is not None:
            self._check_env(env)
            self._check_fixtures(env)
        if block is not None:
            self._check_block(block)

        # Two second passes, pools before expressions. Both splice their complaints back at the
        # position the attribute was found, so the report still reads top to bottom; running the
        # pool pass first is what makes the two independent — an expression's recorded position
        # is relative to the walk, and re-splicing it after another pass has inserted would need
        # that pass's shifts as well.
        self._run_pending_filters()

        # Now that every name is known, the expressions can be checked — and each complaint goes
        # back where its attribute was, so the report stays in source order.
        pending, self.pending_expressions = self.pending_expressions, []
        shift = 0
        for (
            at_index,
            condition,
            line,
            column,
            each,
            scope,
            extra,
            above,
            withheld,
            attribute,
            records,
            row_pool,
        ) in pending:
            before = len(self.diagnostics)
            outer = self.declared_names
            outer_valueless, outer_finite = self.valueless_names, self.finite_values
            # `extra` is provided by the language rather than declared, so it is never "below".
            self.declared_above = None if above is None else frozenset(above) | extra
            self.declared_above_listed = list(above or ())
            self.expression_extra = extra
            self.expression_withheld = withheld
            self.below_pool = (
                frozenset()
                if row_pool is None
                else frozenset(read_above.columns_beside(row_pool, outer))
            )
            # `extra` carries the names the LANGUAGE provides for one expression — today just
            # `_value` inside `missing_when`. Added rather than substituted, so a condition can
            # still read the columns beside it.
            if scope is not None:
                self.declared_names = dict.fromkeys([*scope, *sorted(extra)])
                # A pool member's names are its own, and so are the records among them. What a
                # column of the run produces is a question about the run, as in the reference.
                self.valueless_names, self.finite_values = records, {}
            elif extra:
                self.declared_names = {**outer, **dict.fromkeys(sorted(extra))}
            try:
                self._check_expression_names(
                    condition, each, scope is not None, expr_reads.Site(attribute, line, column)
                )
            finally:
                self.declared_names = outer
                self.valueless_names, self.finite_values = outer_valueless, outer_finite
                self.declared_above = None
                self.declared_above_listed = []
                self.below_pool = frozenset()
                self.expression_extra = frozenset()
                self.expression_withheld = frozenset()
            found = self.diagnostics[before:]
            del self.diagnostics[before:]
            for offset, diagnostic in enumerate(found):
                self.diagnostics.insert(at_index + shift + offset, diagnostic)
            shift += len(found)

        self._run_pending_case_data()

        # Last, over the whole document in order: an entity prints the same wherever a <data>
        # stands, so the pass does not care where that is.
        self._check_data_entities(tdc)

        # Asked of a config that is right in every other way: it reads the columns as the run does.
        if env is not None and not has_errors(self.diagnostics):
            self._check_uniq_groups_fit(document, env)
            inject = _attrs(env.attr()).get("inject", interpolate.DEFAULT_INJECT)
            for p in distinct_shares.check(env, inject):
                self._warn("TDC345", p.message, p.hint, _line(p.group), _column(p.group))

    def _check_data_entities(self, node) -> None:
        """An XML entity inside ``<data>``: printed as written, because TDC expands none.

        ``<data>`` holds raw text — ``"``, ``<``, ``>`` and ``&`` all go in as they are — so an
        entity there is almost always the XML habit of the person writing it, and ``{&quot;a``
        is not JSON. A warning and not an error: a config that writes HTML may want ``&amp;``
        in its output and get exactly that. Only XML's own five and numeric references are
        looked for — the ones that habit produces. One warning per ``<data>``, in document
        order, wherever it stands.
        """
        if isinstance(node, TDCParser.DataElementContext):
            text = _data_text(node) if isinstance(node, TDCParser.DataWithBodyContext) else ""
            found: list[str] = []
            for m in _ENTITY.finditer(text):
                if m.group(0) not in found:
                    found.append(m.group(0))
            if found:
                self._warn(
                    "TDC311",
                    f"{', '.join(found)} in <data> reaches the output as written — TDC expands "
                    "no entities",
                    "Write the character itself — <data> takes \" < > & ' as they are, so &quot; "
                    'is just ". If the entity is what the output should hold — HTML, say — leave '
                    "it and ignore this.",
                    _line(node),
                    _column(node),
                )
        for child in node.getChildren():
            if isinstance(child, ParserRuleContext):
                self._check_data_entities(child)

    # ── document ────────────────────────────────────────────────────────────────────────────

    def _check_one_env_one_block(self, tdc) -> None:
        """TDC270: a second ``<env>`` or ``<block>``, before anything else about the document.

        Both containers are read by taking the FIRST of their kind, so a second one is dropped
        whole — every sequence it declares, every line it lays out — and the run finishes looking
        healthy while half the config produced nothing. The same silent discard TDC014 refuses
        for the self-closing spelling, one level up. Reported on the SECOND one: the first is what
        runs, so the second is the surprise. A self-closing one counts too — it is still a second
        container, whatever else is wrong with it.
        """
        seen: dict[str, int] = {}
        for child in _elements(tdc):
            node = child.openCloseElement() or child.selfClosingElement()
            name = node.name.text if node is not None else None
            if name not in ("env", "block"):
                continue
            seen[name] = seen.get(name, 0) + 1
            if seen[name] < 2:
                continue
            self._error(
                "TDC270",
                f"<tdc> holds more than one <{name}> — only the first is read, and this one is "
                "discarded whole",
                "Every sequence declared here would be missing at render time. Move them into "
                "the first <env>."
                if name == "env"
                else "Every line laid out here would be missing from the output. Move them into "
                'the first <block>, or use <line if="\u2026"> to switch layouts per row.',
                _line(node),
                _column(node),
            )

    def _check_tdc_children(self, tdc) -> None:
        """``<tdc>`` holds ``<env>`` and ``<block>``, and a self-closing spelling of either is
        refused rather than honoured in part.

        ``<env count="3" seed="demo"/>`` parses, and then every attribute on it is discarded: the
        run silently falls back to a default count on a random seed. Half-honouring it is worse
        than refusing it.
        """
        for child in _elements(tdc):
            self_closing = child.selfClosingElement()
            if self_closing is not None:
                name = self_closing.name.text
                if name in ("env", "block"):
                    self._error(
                        "TDC014",
                        f"<{name}/> cannot be self-closing — its attributes and children would "
                        "be ignored",
                        f"Write <{name}> … </{name}>. A self-closing <{name}/> silently "
                        "discards count, seed and everything inside.",
                        _line(self_closing),
                        _column(self_closing),
                    )
                    continue
                self._misplaced_at_tdc(name, _line(self_closing), _column(self_closing))
                continue
            data_el = child.dataElement()
            if data_el is not None:
                # Its own node in the grammar, so this walk stepped over it in silence and the
                # text was dropped without a word.
                self._error(
                    "TDC013",
                    "<data> is not allowed directly inside <tdc>",
                    f"{PLACEMENT_HINTS['data']} Allowed inside <tdc>: "
                    f"{_candidates(sorted(TDC_CHILDREN))}.",
                    _line(data_el),
                    _column(data_el),
                )
                continue
            open_el = child.openCloseElement()
            if open_el is not None and open_el.name.text not in TDC_CHILDREN:
                self._misplaced_at_tdc(open_el.name.text, _line(open_el), _column(open_el))

    def _misplaced_at_tdc(self, name: str, line: int, column: int) -> None:
        """A stray tag at document level.

        Two different mistakes, two different fixes — the same split every other container
        makes. A construct this language KNOWS is in the wrong place and needs moving (TDC013,
        with where it belongs); a tag nobody has heard of is a typo (TDC010). This walk used to
        call both unknown, so a <sequence> written at document level was reported as a tag that
        does not exist.
        """
        takes = f"Allowed inside <tdc>: {_candidates(sorted(TDC_CHILDREN))}."
        hint = PLACEMENT_HINTS.get(name)
        if hint is not None:
            self._error(
                "TDC013",
                f"<{name}> is not allowed directly inside <tdc>",
                f"{hint} {takes}",
                line,
                column,
            )
        else:
            self._error(
                "TDC010",
                f'unknown child of <tdc>: "<{name}>"',
                takes,
                line,
                column,
                _did_you_mean(
                    f"<{near}>" if (near := closest_match(name, ("env", "block"))) else ""
                ),
            )

    def _check_version(self, tdc) -> None:
        attrs = _attrs(tdc.attr())
        version_attr = attrs.get("version")
        short_attr = attrs.get("v")

        if version_attr is not None and short_attr is not None:
            self._error(
                "TDC003",
                '<tdc> declares both "version" and "v"',
                'Use one root version attribute. Prefer the canonical form: <tdc version="0.1.0">.',
                _line(tdc),
                _column(tdc),
            )
            return
        raw = version_attr if version_attr is not None else short_attr
        if raw is None:
            return

        key = "version" if version_attr is not None else "v"
        # Any dot-separated numeric version: "0.1", "0.1.0", "1.2.3". Insisting on exactly two
        # parts would reject the version this runtime itself declares.
        if not _VERSION.match(trim(raw)):
            line, column = _at(tdc, key)
            self._error(
                "TDC004",
                f'invalid TDC document version "{raw}"',
                'Use dot-separated numeric versions, e.g. "0.1", "0.1.0", or "1.2.3".',
                line,
                column,
            )
            return
        # A document from the future may use tags this runtime has never heard of, and rendering
        # it as best we can would produce data that is quietly missing whatever it did not
        # understand.
        if _compare_versions(raw, SUPPORTED_VERSION) > 0:
            line, column = _at(tdc, key)
            self._error(
                "TDC005",
                f'TDC document version "{raw}" is newer than this runtime ({SUPPORTED_VERSION})',
                "Update TDC before processing this file; newer DSL features may not exist in "
                "this runtime.",
                line,
                column,
            )

    def _check_regex_max_length(self, tdc) -> None:
        raw = _attrs(tdc.attr()).get("regex_max_length")
        if raw is None:
            return
        try:
            if numbers.whole(raw) <= 0:
                raise ValueError
        except ValueError:
            line, column = _at(tdc, "regex_max_length")
            self._error(
                "TDC096",
                f'regex_max_length must be a positive integer, got "{raw}"',
                'Use a positive integer, e.g. regex_max_length="64".',
                line,
                column,
            )

    # ── env ─────────────────────────────────────────────────────────────────────────────────

    # ── a share below one whole row ─────────────────────────────────────────────────────────

    def _check_small_shares(self, env) -> None:
        """``percent`` is an exact quota over the rows that reach it, not a chance per row.

        Ten percent of a five-row subset asks for HALF a record, and half a record cannot be
        emitted — so the branch produces one or none and the seed alone decides which. The engine
        rounds and says nothing, which is how a column that came out empty reads as a config that
        was never written rather than one that rounded away.

        The denominator is knowable for the shapes people write: ``count`` at the top of ``<env>``,
        ``count`` x a parent's share, or ``count`` x the share a ``<switch>`` branch matches. Where
        the subject writes no shares of its own this stays SILENT — a check that guessed would fire
        on working configs and be turned off.
        """
        if self.env_count <= 0:
            return
        shares: dict[str, dict[str, float]] = {}

        for child in _elements(env):
            inner = child.openCloseElement()
            if inner is None:
                continue
            name = inner.name.text
            if name == "sequence":
                self._read_sequence_shares(inner, shares)
            elif name == "mix":
                rows = self._rows_of(_attrs(inner.attr()).get("parent"), shares)
                self._report_thin(inner, self._branch_count(inner), rows)
            elif name == "switch":
                self._read_switch_shares(inner, shares)

    def _read_sequence_shares(self, seq, shares: dict[str, dict[str, float]]) -> None:
        """Record what a sequence's values are worth, and check its own share."""
        seq_attrs = _attrs(seq.attr())
        rows = self._rows_of(seq_attrs.get("parent"), shares)

        gens = [g for g in _child_elements(seq) if g is not None and _element_name(g) == "gen"]
        if len(gens) != 1:
            return
        gen = gens[0]
        attrs = _attrs(gen.attr())
        if attrs.get("type") != "text":
            return

        values = [trim(v) for v in (attrs.get("value") or "").split(",") if trim(v)]
        mask = attrs.get("percent")
        if not values or mask is None:
            return
        percents = self._safe_expand(mask, len(values))
        if percents is None:
            return

        name = seq_attrs.get("name")
        if name and rows is not None:
            shares[name] = {
                value: percent / 100 for value, percent in zip(values, percents, strict=False)
            }

        self._report_thin(gen, len(values), rows)

    def _read_switch_shares(self, switch, shares: dict[str, dict[str, float]]) -> None:
        """Each ``<case is="X">``, with the rows that value takes."""
        subject = _attrs(switch.attr()).get("on")
        table = shares.get(subject) if subject is not None else None
        if not table:
            return

        for case in _child_elements(switch):
            if _element_name(case) != "case":
                continue
            is_value = _attrs(case.attr()).get("is")
            if is_value is None:
                continue
            # `is="US|CA"` matches either, so the branch takes both their shares.
            fraction = 0.0
            for key in (trim(k) for k in is_value.split("|")):
                if key not in table:
                    break
                fraction += table[key]
            else:
                for inner in _child_elements(case):
                    if _element_name(inner) == "mix":
                        self._report_thin(
                            inner, self._branch_count(inner), self.env_count * fraction
                        )

    @staticmethod
    def _branch_count(mix) -> int:
        return sum(1 for el in _child_elements(mix) if _element_name(el) == "case")

    def _rows_of(self, parent: str | None, shares: dict[str, dict[str, float]]) -> float | None:
        """Rows reaching something with this ``parent``, or None when it cannot be resolved."""
        if parent is None or not trim(parent):
            return float(self.env_count)
        at = parent.find(".")
        if at < 0:
            return None
        share = shares.get(parent[:at], {}).get(parent[at + 1 :])
        return None if share is None else self.env_count * share

    @staticmethod
    def _safe_expand(mask: str, values: int) -> list[float] | None:
        """The mask, or None when it does not parse — somebody else's diagnostic."""
        try:
            return percent_mask.expand(mask, values)
        except Exception:  # any parse failure means "not ours to report"
            return None

    def _report_thin(self, el, branches: int, rows: float | None) -> None:
        """Report the smallest share that asks for less than a row, once per element."""
        if rows is None or rows <= 0 or branches <= 0:
            return
        own = _attrs(el.attr())
        mask = own.get("percent")
        if mask is None:
            return
        # `repeat=` plans the quota over ELEMENTS, not rows: three per row over four rows is
        # twelve draws, and `repeat="1..3"` does not even fix how many. Rows is the wrong
        # denominator here, so say nothing.
        if trim(own.get("repeat") or ""):
            return
        percents = self._safe_expand(mask, branches)
        if percents is None:
            return

        worst: float | None = None
        for percent in percents:
            if percent <= 0:  # a zero share asks for nothing on purpose
                continue
            if percent / 100 * rows >= 1:
                continue
            if worst is None or percent < worst:
                worst = percent
        if worst is None:
            return

        line, column = _line(el), _column(el)
        self._warn(
            "TDC251",
            f'percent="{_two_places(worst)}" over {_two_places(rows)} rows asks for '
            f"{_two_places(worst / 100 * rows)} records — fewer than one, so the seed decides "
            "how many appear",
            "Shares are exact in every full window of rows — 100 for whole-number percents — "
            "and a shorter run is dealt evenly from that window. A share below one row may still "
            "come out zero times or more than once. Raise the share, or raise count= to a whole "
            "window.",
            line,
            column,
        )

    def _check_env(self, env) -> None:
        env_attrs = _attrs(env.attr())
        if self.locale_override is None:
            # As written, because the run looks for ` de ` too.
            self.locale = env_attrs.get("local", self.locale)

        count = env_attrs.get("count")
        declared_count = None if count is None else self._read_env_count(env, count)
        # Applied after the declared value is read, because the declared one still
        # has to parse — an override does not excuse `count="x"`.
        said = self.count_override if self.count_override is not None else declared_count
        if said is not None:
            self.env_count = self.rows = said

        # The renderer splits on `(.+)%(.+)`, so the pattern needs a `%` with something on
        # BOTH sides. Counting the `%` alone let "%%" and "%x" through: they have one, they
        # cannot be split, and the renderer quietly stopped interpolating.
        inject = env_attrs.get("inject")
        self.custom_inject = inject is not None and inject != interpolate.DEFAULT_INJECT
        if self.custom_inject:
            self.list_separators = {}
        if inject is not None:
            fault = interpolate.inject_fault(inject)
            if fault is not None:
                line, column = _at(env, "inject")
                self._error(
                    "TDC021",
                    fault,
                    "A `%` is the hole where the sequence name goes, and there is one of them. "
                    "The engine reads the rightmost, so the others stay as a literal `%` in the "
                    "wrapper and your text would have to contain one to match. Write a single "
                    'hole — inject="[%]" — and repeat the name in the <data> instead: '
                    '<data>[Id]-[Id]</data>. inject="%{%}%" is fine, because only its middle `%` '
                    "has text on both sides."
                    if " holes — " in fault
                    else "The `%` is where the sequence name goes, and it needs an opening and a "
                    'closing part around it: inject="${{%}}", inject="[%]", inject="%{%}%".',
                    line,
                    column,
                )

        # No seed=: a file that will not come out the same twice. A warning, because fresh data
        # every run is sometimes the point; a run with a seed from outside, or one that prints
        # the seed it drew, takes it back (see `TDC` and the command line).
        # An empty one is no seed either.
        if not env_attrs.get("seed"):
            self._warn(
                NO_SEED_CODE,
                f"<env> has {'an empty' if 'seed' in env_attrs else 'no'} seed=, so every run "
                "draws a different file",
                'Add seed="…" — any text will do — and this config gives the same bytes on every '
                "run, in all five implementations. Leave it out only when fresh data each time is "
                "the point.",
                env.name.line,
                env.name.column,
            )

        # A share below one whole row: its own pass, because the denominator of a <mix> in a
        # switch branch belongs to the switch and not to the walk that follows.
        self._check_small_shares(env)

        # Everything else <env> holds — an assertion, a fixture, a tag that does not belong — is
        # judged where it stands among the declarations, in the walk below (`_report_stray`).

        declared: list[str] = []
        # The same list object, reachable from the per-gen checks: `of=` on a running total
        # takes the declaration-order rule, and the gen check is too deep to be handed it.
        self.declared_order = declared

        # Where the pool being walked started in `declared` and in `declared_names`. A pool's
        # members are ITS columns, not the run's: they see each other while the pool is walked
        # and are gone afterwards, as in the reference — a member's bare name means nothing
        # outside its pool, and a per-row pool's are read back as `P.m` instead.
        #
        # What a member may not read is put away for the walk rather than left in sight. A formula,
        # a <switch on=>, an of=, a parent= and a <compute> all ask these lists what is declared, so
        # expr="Price + 1" naming a column no member can see was a valid config — and the run read
        # the name as a word and printed `Price1`. Only if= was ever told the difference.
        pool_from = 0
        outside: tuple[list[str], list[str], dict[str, None]] = ([], [], {})
        run_facts = self._name_facts()
        # The pools the walk has passed: a member may draw from one of those and from nothing
        # else, which is what makes a cycle unwritable.
        pools_above: list[str] = []
        lists = _ListNames(env)
        self.lists_in_rows = lists.in_rows
        self.lists_in_text = lists.in_text
        for open_el in self._declarations(env, lists):
            if isinstance(open_el, _GroupMark):
                self._check_env_group(open_el, env)
                continue
            if isinstance(open_el, _Stray):
                if open_el.parent == "env":
                    self.expr_scope = None
                self._report_stray(open_el)
                continue
            if isinstance(open_el, _PoolMark):
                # A pool is judged where the walk reaches it, as the reference walks it: its own
                # attributes, then its members, then the duplicate name and the unread pool — so
                # a member's errors come before the note that nobody draws from the pool.
                pool = open_el.node
                if open_el.start:
                    row_columns: list[str] = []
                    run_facts = self._name_facts()
                    if open_el.row:
                        row_columns = _visible_row_columns(_attrs(pool.attr()), declared)
                        self._enter_row_pool(env, pool, row_columns)
                    else:
                        self._check_pool(pool)
                        self._know_names((set(), self.pool_references, {}, {}))
                    self._check_pool_member_refs(pool, pools_above)
                    outside = (list(declared), self.declared_fields, self.declared_names)
                    declared[:] = row_columns
                    self.declared_fields = [n for n in outside[1] if n in row_columns]
                    self.declared_names = {n: None for n in outside[2] if n in row_columns}
                    pool_from = len(declared)
                else:
                    # All that was declared by the time the walk is through: a condition on a
                    # member below is told so, not that there is no such name.
                    self.pool_scopes[id(pool)][:] = self.declared_names
                    declared[:], self.declared_fields, self.declared_names = outside
                    pool_from = 0
                    self._know_names(run_facts)
                    self._check_pool_name_unique(pool, pools_above)
                    if open_el.row:
                        self._leave_row_pool(pool, declared)
                    else:
                        self._check_pool_is_read(pool)
                continue
            # A member of a group has one value to compare, said before its own checks.
            group_tag = self.group_members.get(id(open_el))
            if group_tag is not None:
                self._check_env_group_member(open_el, group_tag)
            tag = open_el.name.text
            # Every expression deferred while this declaration is walked is a pool member's or
            # the run's, and the two see different names.
            self.expr_scope = self.pool_member_scope.get(id(open_el))
            of_pool = self.pool_member_pool.get(id(open_el))
            self.walked_pool = (of_pool or "") if id(open_el) in self.pool_member_nodes else None
            self.lists_in_reach = lists.in_reach(of_pool, of_pool in self.row_pools)
            attrs = _attrs(open_el.attr())
            name = attrs.get("name")
            self.current_sequence = trim(name) if name else None
            if name is None or not trim(name):
                self._error(
                    "TDC030",
                    f'<{tag}> is missing a required "name" attribute',
                    f"Every {tag} needs a unique name for interpolation, e.g. <{tag} "
                    'name="Gender">.',
                    _line(open_el),
                    _column(open_el),
                )
            elif name in (
                declared[pool_from:] if id(open_el) in self.pool_member_nodes else declared
            ):
                # A pool's members are its own columns, so one may share a name with a column of
                # the run; only another member of the same pool is a duplicate. Checked before
                # the reserved names, in the reference's order.
                line, column = _at(open_el, "name")
                self._error(
                    "TDC032",
                    f'duplicate sequence name "{name}"',
                    "Each <sequence>/<mix> must declare a unique name; rename or remove the "
                    "duplicate.",
                    line,
                    column,
                )
            elif checks.is_builtin(name):
                line, column = _at(open_el, "name")
                self._error(
                    "TDC033",
                    f'sequence name "{name}" collides with a builtin',
                    f"Builtins: {', '.join(sorted(checks.BUILTINS))}. Pick a different name.",
                    line,
                    column,
                )
            elif name.startswith("_"):
                # The leading underscore is the engine's namespace. Letting a config into it means
                # a future builtin would silently shadow somebody's column.
                line, column = _at(open_el, "name")
                self._error(
                    "TDC031",
                    f'sequence name "{name}" starts with "_" — reserved for builtins',
                    "Builtin names: _count, _first, _item, _item_id, _last, _total. User sequences "
                    "should avoid the leading underscore.",
                    line,
                    column,
                )

            # Declaration order decides who can filter whom: a parent must already exist, because
            # the rows it selects are what the child is built over.
            parent = attrs.get("parent")
            # Read as written, as the reference reads it: parent="" names nothing (TDC034), and
            # parent=" " names a sequence called " ", which nobody declared (TDC035).
            if parent is not None:
                parent_name = parent.split(".", 1)[0] if "." in parent else parent
                line, column = _at(open_el, "parent")
                # `parent="Gender."` asks for a row whose Gender is nothing at all, which no row is:
                # the column came out blank from top to bottom. A dot promises a value.
                if not parent_name or parent.find(".") == len(parent) - 1:
                    self._error(
                        "TDC034",
                        f'invalid parent reference "{parent}"',
                        'Syntax: parent="ParentName" or parent="ParentName.Value".',
                        line,
                        column,
                    )
                elif parent_name not in declared and parent_name not in _ROW_BUILTIN_ORDER:
                    # A row builtin such as `_count` is declared by the language, so it is a
                    # parent like any other — and a near name to offer as well.
                    self._error(
                        "TDC035",
                        f'parent sequence "{parent_name}" is not declared before this sequence',
                        "Parent sequences must be declared earlier in the same <env>. Forward "
                        "references and cycles are not supported.",
                        line,
                        column,
                        _did_you_mean(closest_match(parent_name, [*declared, *_ROW_BUILTIN_ORDER])),
                    )
                else:
                    # `parent="Gender.Male"` where Gender produces M and F: the child is drawn on
                    # no row, and the two engines disagreed about what to do with that. Warned
                    # with the words `if="Gender.Male"` gets, because it is the same question.
                    wanted = parent.split(".", 1)[1] if "." in parent else ""
                    values = self.drawn_values.get(parent_name)
                    if wanted and values is not None and wanted not in values:
                        listed = ", ".join(values)
                        self._warn(
                            "TDC216",
                            f'"{parent_name}" never produces "{wanted}", so this sequence is '
                            "drawn on no row",
                            f'"{parent_name}" produces: {listed}.'
                            if parent_name in self.finite_values
                            else f'"{parent_name}" draws: {listed}. parent= compares the value '
                            "drawn, before case= or mask= changes how it prints.",
                            line,
                            column,
                            _did_you_mean(closest_match(wanted, values)),
                        )
                    _check_parent_on_whole_column(self, open_el, parent, line, column)
                if (
                    parent_name
                    and parent.find(".") != len(parent) - 1
                    and parent_name in declared
                    and parent_name in self.valueless_names
                ):
                    # A parent selects rows by the VALUE it produced. A compound is a group of
                    # fields and produces none, so no row can ever match — the run used to
                    # discover that and report the parent as unknown, sending the reader after a
                    # name that is declared right above.
                    self._error(
                        "TDC214",
                        f'compound sequence "{parent_name}" has no value of its own to filter on',
                        'A parent is chosen by the value it produced, e.g. parent="Gender.Male". '
                        f'"{parent_name}" is a group of fields and produces none — name one of '
                        "its fields, or a sequence that has a single value.",
                        line,
                        column,
                    )

            if tag == "switch":
                self._check_switch(open_el)
            elif tag == "mix":
                self._check_mix(open_el, True)
            elif tag == "sequence":
                self._check_boolean_attr(open_el.attr(), "uniq")
                self._check_uniq_memory(open_el, name)
                self._check_sequence_body(open_el, name)
                self._check_compute_body(open_el)
            shape = _sequence_shape(open_el) if tag == "sequence" else None
            if tag == "sequence":
                # Declared as the reference declares them, so a condition put aside during the
                # walk sees the names above it: the constants beside if= branches before the
                # branches, each flag as its gen is judged, each field right after its gen.
                owner = name if name is not None and trim(name) else None
                if owner is not None and shape == "conditional":
                    for entry in self._constant_fields(open_el, owner, branches=True):
                        self._declare(entry, field=True)
                for inner in _elements(open_el):
                    self._check_gens_in(inner, shape, owner=owner)
                for entry in self.fields_read:
                    self._declare(entry, field=True)
                self.fields_read = []
                self._check_walk_is_long_enough(open_el)
            if shape == "conditional":
                # After the branches' own checks, as the reference orders it: a bad branch is
                # reported before the uniq= refusal.
                self._uniq_unsupported(
                    open_el,
                    name if name is not None else "?",
                    'its value is picked per row from <gen if="…"> branches rather than drawn '
                    "as one pool, so it cannot promise uniqueness",
                )

            if name is not None and trim(name):
                # A named <data> is a field too — a constant one — declared after the gens' own
                # fields and before the sequence's name, in the reference's order, which is the
                # order every "Declared above" note lists them in. A body with no <gen> at all
                # is not read as one, so it declares no fields.
                if tag == "sequence" and shape != "conditional" and _sequence_gens(open_el):
                    for entry in self._constant_fields(open_el, name):
                        self._declare(entry, field=True)
                declared.append(name)
                self.declared_names[name] = None
                if id(open_el) not in self.pool_member_nodes:
                    self.env_names.add(name)
                # A reference to a <pool> publishes the pool's fields under its own name, so
                # `${{Doctor.lastName}}` is a field of the sequence `Doctor` exactly as it would
                # be for a compound. That one registration is what lets every later name check
                # work on a pool while knowing nothing about pools.
                self._register_pool_reference(open_el, name)
                # A pool reference draws no column of its own — it hands the row a whole member
                # from a table built before the run — so there is nothing to take without
                # replacement. `uniq="true"` sat on it doing nothing. INSIDE a pool it is the
                # working spelling: the members take different records (see `_uniq_draw`).
                if id(open_el) not in self.pool_member_nodes and any(
                    (_attrs(g.attr()).get("type") or "") == "pool"
                    for g in _child_elements(open_el)
                    if _element_name(g) == "gen"
                ):
                    self._uniq_unsupported(
                        open_el,
                        name,
                        "it draws a whole member from a <pool> rather than a column of its own, "
                        "so there is nothing to draw without replacement \u2014 put uniq= on a "
                        "<sequence> inside the <pool> to make the members distinct",
                    )
            # A <mix>'s flag is a sequence in its own right, as in the reference: parent=, of= and
            # a formula may name it. It used to be visible to an if= alone, so parent="Bad.true"
            # was TDC035 here and fine there. Declared with or without a name on the mix, and on
            # nothing else: `flag=` on a <sequence> or a <switch> is an attribute it does not
            # have (TDC015), and a flag a gen mints is declared where the gen is judged.
            flag = attrs.get("flag") if tag == "mix" else None
            if flag:
                self._declare(flag)
        # Once, at the end: a row= link is free to span sequences, so its members are only all in
        # view now.
        for p in row_links.check(self.row_link_gens):
            line, column = _at(p.gen, p.attr)
            self._error(p.code, p.message, p.hint, line, column)
        self.expr_scope = None
        self.walked_pool = None

    def _register_pool_reference(self, sequence, name: str) -> None:
        """Publish ``Ref.field`` for a ``<gen type="pool">``, and check what it names."""
        for child in _elements(sequence):
            gen = child.selfClosingElement() or child.openCloseElement()
            if gen is None or gen.name.text != "gen":
                continue
            attrs = _attrs(gen.attr())
            if attrs.get("type") != "pool":
                continue
            pool_name = trim(attrs.get("value") or "")
            lived = self.row_pools.get(pool_name)
            enclosing = self.pool_member_pool.get(id(sequence))
            if lived is not None and lived.group and enclosing is not None:
                # A pool's members are drawn before the rows they would read a group from exist,
                # or — inside another pool with a lifetime — from tables of their own; there is
                # no group here. Said once the member's own name has been judged, as the
                # reference says it, whichever kind of pool holds it.
                self._group_pool_in_a_pool(gen, pool_name)
                continue
            if (
                lived is not None
                and lived.group
                and f"{pool_name}._length" not in (self.declared_order or [])
            ):
                self._error(
                    "TDC324",
                    f'<gen type="pool"> draws from "{pool_name}", which is declared below it',
                    "A pool shared by a group of rows is built inside the run, row by row, so a "
                    f'column reads it only after it: move <pool name="{pool_name}"> above this '
                    "sequence.",
                    _line(gen),
                    _column(gen),
                )
                continue
            if lived is not None and not lived.group:
                # Not "unknown pool": it is declared, and saying otherwise would send the reader
                # looking for a typo. It is the row's own list, with no single member for a
                # reference to take.
                self._error(
                    "TDC319",
                    f'<gen type="pool"> draws from "{pool_name}", which is built per row',
                    "A per-row pool belongs to its row whole. Read its fields as "
                    f"${{{{{pool_name}.field}}}}, count its members with "
                    f"${{{{{pool_name}._length}}}}, or print them one per line with "
                    f'<line each="{pool_name}">.',
                    _line(gen),
                    _column(gen),
                )
                continue
            if pool_name not in self.pool_fields:
                # In declaration order, as the reference lists them.
                declared = ", ".join(self.pool_fields)
                self._error(
                    "TDC224",
                    f'<gen type="pool"> draws from "{pool_name}", which is not a declared pool',
                    'Declare it first: <pool name="…" count="…"> inside the same <env>.'
                    if not self.pool_fields
                    else f"Declared pools: {declared}.",
                    _line(gen),
                    _column(gen),
                    _did_you_mean(closest_match(pool_name, list(self.pool_fields))),
                )
                continue
            fields = self.pool_fields[pool_name]
            self._check_pool_filter(
                gen, pool_name, fields, attrs, name, self.pool_member_pool.get(id(sequence))
            )
            for field_name in fields:
                self.declared_names[f"{name}.{field_name}"] = None
                self.declared_fields.append(f"{name}.{field_name}")
                # Declared above whatever follows, like the reference itself: `of="ADay.ddate"`
                # measures from a field of a record drawn a few columns up.
                self.declared_order.append(f"{name}.{field_name}")
            # The reference itself is a record, not a value: it has nothing to print.
            self.valueless_names.add(name)
            self.pool_references.add(name)
            if self.walked_pool is not None:
                self.member_references.setdefault(self.walked_pool, set()).add(name)

    def _fields_of(self, root: str) -> list[str]:
        """The fields of ``root`` in scope, as the reference lists them in a note.

        Declaration order, and a field declared twice is listed twice — the reference keeps its
        declarations in a list, so a sequence written twice publishes its fields twice, and the
        note says so where a set would have hidden the second declaration. Names in scope that
        are no declared field (a per-row pool's ``Lines.qty``) follow, in the order they came.
        """
        prefix = f"{root}."
        listed = [
            n[len(prefix) :]
            for n in self.declared_fields
            if n.startswith(prefix) and n in self.declared_names
        ]
        seen = set(listed)
        listed.extend(
            n[len(prefix) :]
            for n in self.declared_names
            if n.startswith(prefix) and n[len(prefix) :] not in seen
        )
        return listed

    def _known(self, name: str) -> bool:
        """Is this a name something declared above can be read by: a column, ``Name.field`` of a
        record or of a pool with ``per=``, a flag column, or a built-in such as ``_count``?
        """
        return name in self.declared_names or checks.is_row_builtin(name)

    def _check_pool_filter(
        self,
        gen,
        pool_name: str,
        fields: list[str],
        attrs,
        owner: str,
        enclosing: str | None = None,
    ) -> None:
        """What ``filter=`` may name.

        A qualified ``Pool.field`` says exactly what it means, so a field the pool has not got is
        a certain mistake. An UNQUALIFIED unknown name is deliberately left alone: the expression
        language reads a bare word as a string literal, which is how ``filter="c == North"`` says
        "northern only". Reporting those would put an error on a working config.
        """
        expression = attrs.get("filter")
        if expression is None or not trim(expression):
            return

        # The little language itself — its operators, its functions, its constructs. The name
        # checks below are about THIS pool's fields and say nothing about whether the expression
        # is runnable at all, so a misspelled function used to pass `check` and kill the run with
        # a bare `unknown function`.
        line, column = _at(gen, "filter")
        self._check_if_expression(expression, line, column, "filter= expression", "a")

        for match in re.finditer(r"([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)", expression):
            if match.group(1) != pool_name or match.group(2) in fields:
                continue
            listed = ", ".join(fields)
            self._error(
                "TDC226",
                f'filter= reads "{match.group(0)}", but pool "{pool_name}" has no field '
                f'"{match.group(2)}"',
                f'Pool "{pool_name}" declares no fields.'
                if not fields
                else f'Fields of "{pool_name}": {listed}.',
                _line(gen),
                _column(gen),
            )
        # The columns a filter can also mean: the run's, or — written inside a pool — that pool's
        # own fields, the only names its members read, and inside a per-row pool the row's
        # columns declared above it as well.
        visible = (
            self.env_names
            if enclosing is None
            else set(self.pool_fields.get(enclosing, []))
            | set(self.row_pool_columns.get(enclosing, []))
        )
        seen: set[str] = set()
        for match in re.finditer(r"[A-Za-z_][A-Za-z0-9_]*", expression):
            word = match.group(0)
            if word in seen:
                continue
            seen.add(word)
            if word not in fields or word not in visible:
                continue
            self._error(
                "TDC232",
                f'"{word}" in filter= is both a field of pool "{pool_name}" and a sequence — '
                "which one is meant is not decidable",
                f'Rename one of them. Qualifying one side ("{pool_name}.{word}") does not help: '
                f'the other "{word}" still reads as the member\'s field, so the test would '
                "compare a value with itself.",
                _line(gen),
                _column(gen),
            )

        # The reference's own name is not above itself: a filter reading the member it is choosing
        # has no answer.
        here = self._names_here(owner)
        # The records leave with the pool the filter stands in, so they are taken here.
        records = frozenset(self.valueless_names)
        for read in read_above.filter_reads(expression, pool_name, fields):
            self.pending_filters.append(
                (
                    len(self.diagnostics),
                    lambda read=read: self._filter_read(read, here, records, line, column),
                )
            )

        # `field == Something` — the one filter shape a check can decide, recognised the same way
        # the engine's fast path recognises it, by looking at the text rather than a parsed tree,
        # so what the reader sees and what is checked are the same thing.
        parts = expression.split("==")
        if len(parts) != 2:
            return
        left, right = trim(parts[0]), trim(parts[1])
        # `dept == 'North'` is `dept == North` with the word marked as one. Only the bare spelling
        # was read here, so a filter that could never match passed the check and stopped the run.
        for field, literal in ((left, _quoted_text(right)), (right, _quoted_text(left))):
            if literal is not None and field in fields:
                self._defer_never_matches(
                    gen, expression, pool_name, field, literal, enclosing, True
                )
                return
        if not _PLAIN_NAME.fullmatch(left) or not _PLAIN_NAME.fullmatch(right):
            return
        left_is_field, right_is_field = left in fields, right in fields
        # Both sides a field compares the candidate with itself, which is a different mistake.
        if left_is_field == right_is_field:
            return
        field, other = (left, right) if left_is_field else (right, left)
        self._defer_never_matches(gen, expression, pool_name, field, other, enclosing, False)

    def _defer_never_matches(
        self,
        gen,
        expression: str,
        pool_name: str,
        field: str,
        other: str,
        enclosing: str | None,
        quoted: bool,
    ) -> None:
        """Ask :meth:`_never_matches` once every column is known."""
        self.pending_filters.append(
            (
                len(self.diagnostics),
                lambda: self._never_matches(
                    trim(expression),
                    pool_name,
                    field,
                    other,
                    _line(gen),
                    _column(gen),
                    enclosing,
                    quoted,
                ),
            )
        )

    def _names_here(self, but: str | None = None) -> read_above.Scope:
        """The names readable where the walk stands: in a pool its own members above this one, and —
        in a pool with a lifetime — the row's columns above the pool; otherwise the run's. ``but``
        is a sequence to leave out with its fields."""
        above = tuple(
            name
            for name in self.declared_order
            if but is None or not (name == but or name.startswith(f"{but}."))
        )
        pool = self.walked_pool
        if pool is None:
            return read_above.Scope(above)
        return read_above.Scope(
            above,
            (*self.row_pool_columns.get(pool, []), *self.pool_fields.get(pool, [])),
            self.member_references.setdefault(pool, set()),
            self._row_pool_here(),
        )

    def _read_below(
        self, name: str, scope: read_above.Scope, where: str, line: int, column: int
    ) -> Diagnostic | None:
        """TDC240 when ``name``, read at ``where``, is declared but not built yet."""
        below = read_above.declared_below(name, scope, self.declared_order)
        if below is None:
            return None
        return Diagnostic.error(
            "TDC240",
            f'"{below}" in {where} is not a sequence declared above this one',
            read_above.move_above_pool(below)
            if read_above.is_below_pool(below, scope)
            else f"Declared above: {_candidates(scope.above)}."
            if scope.above
            else "It is read while this column is being built, so the column it names has to come "
            "first.",
            line,
            column,
        )

    def _filter_read(
        self,
        read: read_above.FilterRead,
        scope: read_above.Scope,
        records: Collection[str],
        line: int,
        column: int,
    ) -> Diagnostic | None:
        """The complaint about one put-aside read of a ``filter=``, or ``None``."""
        below = self._read_below(read.name, scope, "filter=", line, column)
        if below is not None:
            return below
        word = expr_reads.Read(read.name)
        if word.text == word.root and not read.listed:
            return None  # a bare word may be meant as text
        site = expr_reads.Site("filter", line, column)
        visible = expr_reads.VisibleNames(scope.above, records, {})
        settled, complaint = expr_reads.settle_record(word, visible, site)
        if settled:
            return complaint
        return pool_reads.table_read(word, read.listed, self._pool_tables(), site)

    def _pool_tables(self) -> list[str]:
        """The pools built once for the run: tables, of which no row has a column."""
        return [name for name in self.pool_fields if name not in self.row_pools]

    def _run_pending_case_data(self) -> None:
        """The ``${{…}}`` of every ``<data>`` inside a ``<case>``, spliced back where the tag stood,
        so a reader gets them in the order the file reads.

        A case is built with its column, so a name declared below it is refused as surely as one
        nobody declared: the in-memory engine printed the braces. Inside a ``<pool>`` the names are
        the pool's own.
        """
        pending, self.pending_case_data = self.pending_case_data, []
        shift = 0
        for at_index, text, line, column, scope in pending:
            before = len(self.diagnostics)
            self._check_case_data_names(text, line, column, scope)
            everything = read_above.names_around(scope, self.declared_order)
            for name in [] if self.custom_inject else read_above.address_columns(text):
                if name not in everything:
                    continue
                below = self._read_below(name, scope, "<data>", line, column)
                if below is not None:
                    self.diagnostics.append(below)
            found = self.diagnostics[before:]
            del self.diagnostics[before:]
            self.diagnostics[at_index + shift : at_index + shift] = found
            shift += len(found)

    def _check_case_data_names(
        self, text: str, line: int, column: int, scope: read_above.Scope
    ) -> None:
        """The names of one such ``<data>``: a pool's own, where it stands in one."""
        if scope.all is None:
            self._check_interpolation_refs(text, line, column)
            return
        run = self.declared_names, self.declared_fields, self.pool_references
        everything = read_above.names_around(scope, self.declared_order)
        self.declared_names = dict.fromkeys(everything)
        self.declared_fields = [name for name in everything if "." in name]
        self.pool_references = set(scope.pool_references)
        self._check_interpolation_refs(text, line, column)
        self.declared_names, self.declared_fields, self.pool_references = run

    def _run_pending_filters(self) -> None:
        """The put-aside filters, decided now that every column is known."""
        pending, self.pending_filters = self.pending_filters, []
        shift = 0
        for at_index, decide in pending:
            problem = decide()
            if problem is not None:
                self.diagnostics.insert(at_index + shift, problem)
                shift += 1

    def _never_matches(
        self,
        expression: str,
        pool_name: str,
        field: str,
        other: str,
        line: int,
        column: int,
        enclosing: str | None,
        quoted: bool,
    ) -> Diagnostic | None:
        """TDC225: a ``field == other`` filter no member can pass, or ``None``.

        What can be said before a single value exists: the member's field and the other side of
        the ``==`` each draw from a set the config writes down, and when those two sets do not
        overlap the filter can never match — not on some row, on every row. The run already
        refuses that, on row one, after building the pool; saying it at check time costs nothing
        and names both lists.

        Only DISJOINT sets are reported. A value that is merely rare is a refusal waiting for the
        row that draws it, and reporting it here would also refuse ``percent="100,0"``, which
        never draws that value at all. The run-time message names the value that matched nobody,
        which is the honest place to say it.
        """
        field_values = self.pool_field_values.get(pool_name, {}).get(field)
        if not field_values:
            return None
        # A name no sequence has is a bare word, and the expression language reads a bare word
        # as its own text — that is how filter="clinic == North" says "northern only". So it
        # is a set of exactly one value.
        #
        # Inside a pool the names are the pool's own; at the top level they are the run's,
        # which a pool's fields are not. Read among every name, a field of a pool beside the
        # reference was a column wherever the filter stood.
        if enclosing is not None and other in self.row_pool_columns.get(enclosing, []):
            # A per-row pool's member reads a column of its row like any filter at the top.
            is_column = True
            column_values = self.finite_values.get(other)
        elif enclosing is not None:
            is_column = other in self.pool_fields.get(enclosing, [])
            if (
                not is_column
                and not quoted
                and enclosing in self.row_reading_pools
                and other in self.declared_order
            ):
                return None  # declared below the pool, and TDC240 says so
            column_values = self.pool_field_values.get(enclosing, {}).get(other)
        else:
            pool_only = any(other in names for names in self.pool_fields.values())
            is_column = other in self.env_names or (other in self.declared_names and not pool_only)
            column_values = self.finite_values.get(other)
        # In quotes it is a word whatever the columns are called.
        is_column = is_column and not quoted
        other_values = column_values if is_column else [other]
        if not other_values:
            return None
        # Compared the way `==` compares two texts, so the check cannot refuse a config
        # the run would have answered. Raw text refused `code == Want` where the members
        # hold 01,02,03 and the column produces 1,2,3 — the same question written with
        # one extra term matched every row.
        field_keys = {match_key(v) for v in field_values}
        if any(match_key(value) in field_keys for value in other_values):
            return None
        listed = ", ".join(field_values)
        produced = f'"{other}" produces: {", ".join(other_values)}. ' if is_column else ""
        return Diagnostic.error(
            "TDC225",
            (
                f'filter="{expression}" can never match — no value "{other}" produces is a '
                f'"{field}" any member of pool "{pool_name}" could hold'
                if is_column
                else f'filter="{expression}" can never match — no member of pool '
                f'"{pool_name}" holds "{field}" = "{other}"'
            ),
            f'"{field}" is drawn from: {listed}. {produced}A filter narrows the members '
            "a row may draw from, and every row would be left with none.",
            line,
            column,
        )

    def _collect_pool_fields(self, env) -> None:
        """Field names per pool, gathered before the members are walked.

        A pre-pass rather than a running tally, so a reference is understood wherever it stands.
        A validator that only reported "unknown field" for a pool written at the bottom of the
        file would be reporting a problem the author does not have.
        """
        self.pool_fields = {}
        for child in _elements(env):
            open_el = child.openCloseElement()
            if open_el is None or open_el.name.text != "pool":
                continue
            name = _attrs(open_el.attr()).get("name")
            if not name:
                continue
            fields: list[str] = []
            for member in _elements(open_el):
                inner = member.openCloseElement()
                if inner is None:
                    continue
                tag = inner.name.text
                if tag in ("sequence", "mix", "switch"):
                    self._add_member_fields(fields, inner)
                elif tag in ("uniq", "distinct"):
                    for wrapped_el in _elements(inner):
                        wrapped = wrapped_el.openCloseElement()
                        if wrapped is None:
                            continue
                        self._add_member_fields(fields, wrapped)
            self.pool_fields[name] = fields

    def _collect_pool_field_values(self, env) -> None:
        """The values each pool field can hold, where the config says them outright.

        A member whose body is one unnamed ``<gen type="text" value="A,B">`` produces nothing but
        ``A`` and ``B``, so the set recorded here is a SUPERSET of what the built pool will hold —
        a pool of two members drawn from three values holds at most two of them. That direction is
        what TDC225 needs: a value outside the superset can match no member, whatever the draw.
        """
        self.pool_field_values = {}
        for child in _elements(env):
            open_el = child.openCloseElement()
            if open_el is None or open_el.name.text != "pool":
                continue
            name = _attrs(open_el.attr()).get("name")
            if not name:
                continue
            fields: dict[str, list[str]] = {}
            for member in _pool_member_nodes(open_el):
                field = _attrs(member.attr()).get("name")
                if not field:
                    continue
                values = _literal_text_values(member)
                if values is not None:
                    fields[field] = values
            self.pool_field_values[name] = fields

    def _collect_pool_references(self, env) -> None:
        """Every pool named by a ``<gen type="pool" value="…">``, anywhere under ``<env>``.

        Collected in one descent rather than tallied during the walk, because a reference may
        stand above the pool it names and TDC231 has to know about it by the time that pool is
        reached.
        """
        self.pools_read = set()

        def descend(node) -> None:
            for child in _elements(node):
                gen = child.selfClosingElement() or child.openCloseElement()
                if gen is None:
                    continue
                if gen.name.text == "gen":
                    attrs = _attrs(gen.attr())
                    if attrs.get("type") == "pool":
                        self.pools_read.add(trim(attrs.get("value") or ""))
                    continue
                if child.openCloseElement() is not None:
                    descend(gen)

        descend(env)
        self.pools_read |= self.each_pools

    def _check_pool_is_read(self, pool) -> None:
        """A pool nobody draws from.

        A warning rather than an error, on the same reasoning as TDC234: the config runs, and
        every row is exactly what it would have been. What it costs is the build — a pool is
        computed in full before the first row and held in memory for the whole run — so an unread
        ``count="50000"`` is paid for and thrown away. It is also the shape a rename leaves
        behind, where the reference points at a new pool and the old one sits there looking
        deliberate.
        """
        name = _attrs(pool.attr()).get("name")
        if name is None or not trim(name) or name in self.pools_read:
            return
        self._warn(
            "TDC231",
            f'pool "{name}" is never drawn from',
            "A pool is built in full before the first row and kept in memory for the whole run, "
            "so an unread one costs its members for nothing. Read it with "
            f'<gen type="pool" value="{name}"/>, or remove it.',
            _line(pool),
            _column(pool),
        )

    def _add_member_fields(self, fields: list[str], node) -> None:
        """What one member contributes to its pool's field list.

        Usually its own name. A member that is itself a reference to another pool contributes
        that pool's fields under its name instead — ``at`` pointing at ``Clinics`` gives
        ``at.city`` and no bare ``at``, because a record has no value to print. Only pools
        declared ABOVE are visible, which is exactly what the engine can compute.
        """
        name = _attrs(node.attr()).get("name")
        if not name:
            return
        target = _member_pool_ref(node)
        nested = None if target is None else self.pool_fields.get(target)
        if nested is None:
            fields.append(name)
            # A COMPOUND member publishes ``Name.Field`` for each of its named gens, and the
            # pool exposes those under the same dotted name — the engine does it, so the CLI
            # must accept it. ``${{Seen.addr.city}}`` printed ``Paris`` on a run and was
            # TDC193 on a check.
            # A field inside a <distinct> is a field like any other.
            for gen in _sequence_gens(node):
                field = trim(_attrs(gen.attr()).get("name") or "")
                if field:
                    fields.append(f"{name}.{field}")
            return
        for field in nested:
            fields.append(f"{name}.{field}")

    def _group_pool_in_a_pool(self, gen, pool_name: str) -> None:
        """TDC319 for a member of a pool drawing from a pool shared by a group of rows."""
        self._error(
            "TDC319",
            f'<gen type="pool"> inside a pool draws from "{pool_name}", which is shared by a '
            "group of rows",
            "A group pool's table belongs to the rows of a group, and a pool's members are not "
            f'rows. Draw from "{pool_name}" in a <sequence> of the row, declared below it.',
            _line(gen),
            _column(gen),
        )

    def _check_pool_member_refs(self, pool, above: list[str]) -> None:
        """A member that draws from another pool may only name a pool declared ABOVE.

        The engine builds pools in declaration order, so this is not a style rule: a pool named
        below has no table yet, and a pool naming itself never would. Both used to validate and
        produce a member with no fields, which surfaced far away as "not a field of R" — blaming
        the line that reads for a mistake in the declaration. Declaration order is also the
        entire cycle check: a cycle cannot be written down.
        """
        pool_name = _attrs(pool.attr()).get("name") or ""
        for member in _pool_member_nodes(pool):
            target = _member_pool_ref(member)
            if target is None or target in above:
                continue
            itself = target == pool_name
            if itself:
                message = f'pool "{pool_name}" draws from itself'
                hint = "A pool is built before its own members exist, so there is nothing to draw. "
            else:
                message = (
                    f'pool "{pool_name}" draws from "{target}", which is not declared above it'
                )
                hint = (
                    "Pools are built in declaration order, so a pool can only read the pools "
                    f'above it. Move "{target}" above "{pool_name}". '
                )
            self._error(
                "TDC236",
                message,
                hint + "That order is also why a cycle between pools cannot be written down.",
                _line(member),
                _column(member),
            )

    def _check_pool_name_unique(self, pool, above: list[str]) -> None:
        """Two pools under one name: the second quietly replaced the first.

        The only sign used to be a TDC193 in the block about a field that "does not exist".
        """
        declared = _attrs(pool.attr()).get("name")
        if not declared:
            return
        if declared in above:
            self._error(
                "TDC241",
                f'duplicate pool name "{declared}"',
                "A pool is reached by name, so two of them cannot share one. "
                "Rename or remove the second.",
                _line(pool),
                _column(pool),
            )
            return
        above.append(declared)

    def _report_env_child(self, child) -> None:
        """A child of ``<env>`` that declares no column, judged where it stands."""
        listed = _candidates(sorted(ENV_CHILDREN))
        map_el = child.mapElement()
        data_el = child.dataElement()
        if map_el is not None or data_el is not None:
            # A <map> belongs to a switch; a <data> has no value of its own to join here.
            tag, where = ("map", map_el) if map_el is not None else ("data", data_el)
            self._error(
                "TDC013",
                f"<{tag}> is not allowed directly inside <env>",
                f"{PLACEMENT_HINTS[tag]} Allowed inside <env>: {listed}.",
                _line(where),
                _column(where),
            )
            return
        open_el = child.openCloseElement()
        node = open_el or child.selfClosingElement()
        if node is None:
            return
        tag = node.name.text
        if open_el is None and tag == "sequence":
            self._report_stray(_Stray(child, "sequence"))
            return
        if tag == "assert":
            if open_el is not None:
                self._check_assert_body(open_el)
            self._check_assert(node)
            return
        if tag in FIXTURE_TAGS:
            # A fixture holds text and <line>s. A `<data>` written straight into one is not an
            # unknown child — the tag is known and the placement is what is wrong, and the
            # renderer only ever walks <line> children, so the text was dropped without a word.
            if open_el is not None:
                self._check_fixture_items(open_el, tag)
            return
        if tag in ENV_CHILDREN:
            return
        if tag in ("gen", "case", "default", "line", "group"):
            # A construct this language knows, in the wrong place: it needs moving, not fixing.
            self._error(
                "TDC013",
                f"<{tag}> is not allowed directly inside <env>",
                f"{PLACEMENT_HINTS[tag]} Allowed inside <env>: {listed}.",
                _line(node),
                _column(node),
            )
            return
        self._error(
            "TDC010",
            f'unknown child of <env>: "<{tag}>"',
            f"Allowed inside <env>: {listed}.",
            _line(node),
            _column(node),
            _did_you_mean(f"<{near}>" if (near := closest_match(tag, ENV_CHILD_ORDER)) else ""),
        )

    def _report_stray(self, mark: _Stray) -> None:
        """A child that is not a member, judged where it stands among the members.

        In a ``<pool>``: a ``<data>`` (no name, so nothing could address it), and a tag the pool
        does not take. Anywhere a sequence may stand: a self-closing ``<sequence/>``, which has
        no ``<gen>`` to draw with.
        """
        child, parent = mark.child, mark.parent
        if parent == "env":
            self._report_env_child(child)
            return
        listed = _candidates(sorted(POOL_CHILDREN))
        data_el = child.dataElement()
        if data_el is not None:
            self._error(
                "TDC013",
                f"<data> is not allowed directly inside <{parent}>",
                f"{PLACEMENT_HINTS['data']} Allowed inside <{parent}>: {listed}.",
                _line(data_el),
                _column(data_el),
            )
            return
        node = child.openCloseElement() or child.selfClosingElement()
        if node is None:
            return
        name = node.name.text
        if parent == "pool" and name != "block" and name not in POOL_CHILDREN:
            offered = sorted(POOL_CHILDREN)
            self._error(
                "TDC010",
                f'unknown child of <pool>: "<{name}>"',
                f"Allowed inside <pool>: {listed}.",
                _line(node),
                _column(node),
                _did_you_mean(f"<{near}>" if (near := closest_match(name, offered)) else ""),
            )
            return
        if child.selfClosingElement() is not None and name == "sequence":
            label = _attrs(node.attr()).get("name")
            self._error(
                "TDC036",
                f'<sequence name="{label if label is not None else "?"}"> has no <gen> child',
                'A sequence needs at least one <gen type="…"/> describing how values are produced. '
                'For a percentage distribution use a standalone <mix name="…"> in <env>.',
                _line(node),
                _column(node),
            )

    def _check_pool(self, node, row_columns: list[str] | None = None) -> None:
        """A ``<pool>``'s own attributes and the tags it may hold.

        What is inside a legal child is NOT checked here — the caller walks the body with the same
        checks it uses on ``<env>``, which is the whole point of the construct. ``row_columns`` is,
        for a per-row pool, the row's columns declared above it — what its ``count=`` may name.
        """
        attrs = _attrs(node.attr())
        line, column = _line(node), _column(node)
        name = attrs.get("name")
        if name is None or not trim(name):
            self._error(
                "TDC222",
                "<pool> has no name",
                'A pool is read by name: <pool name="Doctors" count="30">, then '
                '<gen type="pool" value="Doctors"/>.',
                line,
                column,
            )
        raw = attrs.get("count")
        if declares_lifetime(attrs):
            self._check_row_pool_lifetime(node, attrs, row_columns or [])
        elif raw is None or not trim(raw):
            shown = f' name="{name}"' if name else ""
            self._error(
                "TDC222",
                f"<pool{shown}> has no count",
                "count is how many members the table holds — thirty doctors for two thousand "
                'patients: count="30".',
                line,
                column,
            )
        else:
            try:
                count = numbers.whole(raw)
                ok = count >= 1
            except ValueError:
                count, ok = 0, False
            if not ok:
                self._error(
                    "TDC223",
                    f'<pool> count "{raw}" is not a whole number of members',
                    "Use a whole number of at least 1 — a pool of nothing has no member to hand "
                    "out.",
                    line,
                    column,
                )
            elif count > POOL_MAX_MEMBERS:
                self._error(
                    "TDC235",
                    f"<pool> holds {count:,} members — more than the {POOL_MAX_MEMBERS:,} a pool "
                    "may hold",
                    "A pool is kept in memory for the whole run (measured: ~320 bytes a member "
                    "with four fields), so this would cost hundreds of megabytes before the first "
                    "row. If you meant the number of ROWS, that is count on <env>.",
                    line,
                    column,
                )
            elif count > POOL_WARN_MEMBERS:
                self._warn(
                    "TDC234",
                    f"<pool> holds {count:,} members and stays in memory for the whole run",
                    "Measured at ~320 bytes a member with four fields — 100,000 members cost "
                    "about 29 MB. It works; it is worth being deliberate about. If you meant the "
                    "number of ROWS, that is count on <env>.",
                    line,
                    column,
                )

        # A tag the pool does not take is reported where it stands among the members (see
        # `_report_stray`). Tags with a reason of their own get TDC230 first, which says more.
        for child in _elements(node):
            inner = child.openCloseElement() or child.selfClosingElement()
            if inner is None:
                continue
            reason = FORBIDDEN_IN_POOL.get(inner.name.text)
            if reason is None:
                continue
            self._error(
                "TDC230",
                f"<{inner.name.text}> cannot live inside a <pool>",
                f"{reason}.",
                _line(inner),
                _column(inner),
            )

    def _check_row_pool_lifetime(self, pool, attrs: dict[str, str], row_columns: list[str]) -> None:
        """``per=`` and ``count=`` of a pool that lives per row.

        A run-wide pool's count is "how big is the table"; a per-row pool's is "how many members
        does THIS row get", so it reads differently: zero is allowed, a range draws per row, and a
        column declared above can say it row by row. Anything else is TDC318 — a count that cannot
        be read is a pool that cannot be built.
        """
        per = attrs.get("per")
        renew = attrs.get("renew")
        if per is not None and renew is not None:
            line, column = _at(pool, "renew")
            self._error(
                "TDC322",
                "per= and renew= give one pool two lifetimes",
                'per="Day" shares one table among the rows that hold the same Day; renew="…" '
                "starts a new table on every row where the condition holds. Keep the one you "
                "mean.",
                line,
                column,
            )
            return
        if renew is not None and trim(renew) == "":
            line, column = _at(pool, "renew")
            self._error(
                "TDC323",
                "renew= has no condition",
                "renew= takes a condition, as if= does: renew=\"Event == 'restock'\" starts a new "
                "table on every row where it holds, and the first row always starts one.",
                line,
                column,
            )
            return
        key = trim(per or "")
        if per is not None and key != "row" and key not in row_columns:
            line, column = _at(pool, "per")
            self._error(
                "TDC317",
                f'per="{key}" is not how long a pool can live'
                if key == "" or not _IDENTIFIER.fullmatch(key)
                else f'per="{key}" names no column declared above the pool',
                'Without per= a pool is built once for the whole run. per="row" builds it '
                'again for every row; per="Day", with Day a column declared above, builds one '
                "table for every value of Day and shares it among the rows that hold it.",
                line,
                column,
            )
            return
        raw = attrs.get("count") or ""
        count = parse_row_pool_count(raw)
        # A table shared by every row with the same Day has no one row to read its size from.
        if per is not None and key != "row" and count is not None and count.kind == "column":
            line, column = _at(pool, "count")
            self._error(
                "TDC318",
                f'count="{raw}" reads a column, and a pool per value of {key} has no one row to '
                "read it on",
                f"Every row holding the same {key} shares the table, and they need not agree on "
                f'{count.column}. Give the size as a number, count="3", or a range drawn per '
                'value, count="1..4".',
                line,
                column,
            )
            return
        if count is not None and (count.kind != "column" or count.column in row_columns):
            return
        line, column = _at(pool, "count")
        self._error(
            "TDC318",
            f'count="{raw}" names no column declared above the pool'
            if count is not None and count.kind == "column"
            else f'count="{raw}" is not a number of members for one row',
            'A per-row pool takes count="3", count="1..4" (the smaller bound first) or the name of '
            "a column declared above it, whose whole number sizes each row — from 0 to "
            f"{ROW_POOL_MAX_MEMBERS:,}.",
            line,
            column,
        )

    def _collect_row_pools(self, env, list_fields: dict[str, list[str]]) -> dict[str, _RowPoolInfo]:
        """The per-row pools of an ``<env>``, by name, collected before the walk so every check
        sees them."""
        found: dict[str, _RowPoolInfo] = {}
        for child in _elements(env):
            open_el = child.openCloseElement()
            if open_el is None or open_el.name.text != "pool" or not _is_row_pool(open_el):
                continue
            name = trim(_attrs(open_el.attr()).get("name") or "")
            if not name:
                continue
            fields = tuple(self.pool_fields.get(name, []))
            attrs = _attrs(open_el.attr())
            per = trim(attrs.get("per") or "")
            group = "renew" in attrs or per not in ("", "row")
            found[name] = _RowPoolInfo(fields, frozenset(list_fields.get(name, ())), group)
        return found

    def _enter_row_pool(self, env, pool, row_columns: list[str]) -> None:
        """A per-row pool, reached by the walk: built inside a row rather than before the run.

        Its members may read the row's columns declared above it — so a name that is both a
        field and such a column is refused (TDC320).
        """
        attrs = _attrs(pool.attr())
        pool_name = trim(attrs.get("name") or "")
        # A renew= condition decides which table a row gets, so it may read only what is built
        # before the pool — the rule `<gen if=>` follows, with the same code for a name below.
        renew = trim(attrs.get("renew") or "")
        if renew:
            self.expr_scope = None
            line, column = _at(pool, "renew")
            self._check_if_expression(renew, line, column, "renew= expression", "a")
            self._defer_build_condition(renew, line, column, "renew")
        for member in _pool_member_nodes(pool):
            field = trim(_attrs(member.attr()).get("name") or "")
            if not field or field not in row_columns:
                continue
            line, column = _at(member, "name")
            # Inside the pool both are readable, so `Id` would be the member's field in one
            # expression and the row's column in the reader's head. Refused rather than resolved
            # by a precedence rule nobody reads.
            self._error(
                "TDC320",
                f'"{field}" in per-row pool "{pool_name}" is also a column of the row',
                "Inside the pool a name that is not one of its fields reads the row's column, so "
                f'"{field}" would mean two things. Rename the field.',
                line,
                column,
            )
        self._check_measured_key(env, pool)
        self._read_key_as_printed(attrs)
        self._check_pool(pool, row_columns)
        self.row_pool_columns[pool_name] = row_columns
        if _group_column(attrs) is None:
            self.row_reading_pools.add(pool_name)

    def _name_facts(self) -> tuple:
        """What the walk knows of the names so far: which are records, which values they take.

        It is kept under the name, and a pool's names are its own. Past the pool, ``color`` drawn
        from "red,blue" inside it refused ``parent="color.3"`` on the run's own ``color``.
        """
        return (
            set(self.valueless_names),
            set(self.pool_references),
            dict(self.finite_values),
            dict(self.drawn_values),
        )

    def _know_names(self, facts: tuple) -> None:
        """Puts :meth:`_name_facts` in force, as a pool begins and when it ends."""
        self.valueless_names, self.pool_references, self.finite_values, self.drawn_values = facts

    def _check_measured_key(self, env, pool) -> None:
        """TDC240: a member of a ``per="Day"`` pool measures a date from a Day that prints no whole
        date.

        The rows of one Day share the table because they print the same Day, so the members measure
        from what it prints. ``DD.MM`` prints alike on the same day of two years, and there is no
        one date behind it.
        """
        per = _group_column(_attrs(pool.attr()))
        fmt = None if per is None else _half_printed_date(env, per)
        if fmt is None:
            return
        for member in _pool_member_nodes(pool):
            for gen in _gens_within(member):
                attrs = _attrs(gen.attr())
                if attrs.get("type") != "date" or trim(attrs.get("of") or "") != per:
                    continue
                line, column = _at(gen, "of")
                self._error(
                    "TDC240",
                    f'of="{per}" measures from a date that format="{fmt}" does not print whole',
                    f"Every row that prints the same {per} shares this pool's table, so a member "
                    f"measures from what {per} prints. Print the year in four digits, the month "
                    'and the day: format="YYYY-MM-DD".',
                    line,
                    column,
                )

    def _read_key_as_printed(self, attrs: dict[str, str]) -> None:
        """Inside a ``per="Day"`` pool ``parent="Day.…"`` is asked about the Day the rows share,
        which is the one they print, so TDC216 looks at the printed values there. The drawn ones
        come back when the walk leaves the pool."""
        per = _group_column(attrs)
        if per is None or per not in self.drawn_values:
            return
        printed = self.finite_values.get(per)
        if printed is None:
            del self.drawn_values[per]
        else:
            self.drawn_values[per] = printed

    def _leave_row_pool(self, pool, declared: list[str]) -> None:
        """The row reads a per-row pool back by its fields, ``Lines.qty``, and its size,
        ``Lines._length`` — from every column and line declared below it."""
        pool_name = trim(_attrs(pool.attr()).get("name") or "")
        info = self.row_pools.get(pool_name)
        if info is None:
            return
        names = [f"{pool_name}.{f}" for f in info.fields] + [f"{pool_name}._length"]
        # A group pool also says whether this row starts a new group.
        if info.group:
            names.append(f"{pool_name}._renewed")
        declared.extend(names)
        self.declared_names.update(dict.fromkeys(names))

    def _check_row_pool_list_refs(self, text: str, walked: tuple[str, ...], data) -> None:
        """TDC321: a list field of a per-row pool read outside an ``each`` over that pool.

        ``Lines.qty`` outside ``each`` is the list of every member's qty. When ``tags`` is itself
        a list on a member, ``Lines.tags`` would be a list of lists, and a line has no way to
        print one. Inside ``each="Lines"`` it is one member's list, which prints like any other.
        """
        if not self.row_pools:
            return
        for match in _INTERPOLATED.finditer(text):
            ref = trim(match.group(1).split("|")[0])
            pool, dot, field = ref.partition(".")
            if not dot:
                continue
            info = self.row_pools.get(pool)
            if info is None or field not in info.list_fields or pool in walked:
                continue
            self._error(
                "TDC321",
                f'${{{{{ref}}}}} can be a list on one member of "{pool}", so outside an each over '
                "the pool it is a list of lists",
                f'Print it inside <line each="{pool}">, where it is one member\'s list.',
                data.start.line,
                data.start.column,
            )

    def _declarations(self, env, lists: _ListNames) -> list:
        """Every sequence-like declaration in ``<env>``, in the order they appear.

        A ``<uniq>`` or ``<distinct>`` wrapper is not a declaration of its own — it says what must
        hold BETWEEN the sequences inside it. So its children are flattened into the same list, and
        each is checked, named and ordered exactly as if it had been written directly under
        ``<env>``. Anything else would make wrapping a sequence change what the sequence is.
        """
        out = []
        self._collect_pool_fields(env)
        self._collect_pool_field_values(env)
        self._collect_pool_references(env)
        self.row_pools = self._collect_row_pools(env, lists.by_pool)
        self.list_columns = lists.anywhere(self.row_pools)
        self.date_columns = _collect_date_columns(env, self.locale)
        for child in _elements(env):
            open_el = child.openCloseElement()
            if open_el is None or open_el.name.text not in (
                "sequence",
                "mix",
                "switch",
                "pool",
                "uniq",
                "distinct",
            ):
                # An assertion, a fixture, a `<sequence/>` with nothing in it, a tag that does
                # not belong: judged where it stands, as the reference walks <env>.
                out.append(_Stray(child, "env"))
                continue
            tag = open_el.name.text
            if tag in ("sequence", "mix", "switch"):
                out.append(open_el)
            elif tag == "pool":
                row_pool = _is_row_pool(open_el)
                out.append(_PoolMark(open_el, True, row_pool))
                # A pool's members are ITS columns, not the run's: they must see each other while
                # the pool is walked and be gone afterwards, or a pool holding an `id` collides
                # with the run's own `id` over a clash that does not exist.
                # What a member of THIS pool may name in an `if=`: the pool's own names, filled in
                # as the walk leaves it. A condition naming an env column is not merely out of
                # scope — the pool is built before any row exists, so it is constant-false on every
                # member, and the column it guards came out empty on every row.
                pool_name = _attrs(open_el.attr()).get("name") or ""
                scope: list[str] = []
                self.pool_scopes[id(open_el)] = scope
                try:
                    size = int(trim(_attrs(open_el.attr()).get("count") or ""))
                    if size > 0 and not row_pool:
                        self.pool_sizes[pool_name] = size
                except ValueError:
                    pass  # A malformed count is TDC223's business.
                for member_el in _elements(open_el):
                    member = member_el.openCloseElement()
                    if member is not None and member.name.text in ("sequence", "mix", "switch"):
                        self.pool_member_nodes.add(id(member))
                        self.pool_member_scope[id(member)] = scope
                        self.pool_member_pool[id(member)] = pool_name
                        out.append(member)
                    elif member is not None and member.name.text in ("uniq", "distinct"):
                        out.append(_GroupMark(member, member.name.text, True))
                        for wrapped_el in _elements(member):
                            wrapped = wrapped_el.openCloseElement()
                            if wrapped is None:
                                if _is_self_closing_sequence(wrapped_el):
                                    out.append(_Stray(wrapped_el, member.name.text))
                                continue
                            if wrapped.name.text in ("sequence", "mix", "switch"):
                                if wrapped.name.text == "sequence":
                                    self.group_members[id(wrapped)] = member.name.text
                                self.pool_member_nodes.add(id(wrapped))
                                self.pool_member_scope[id(wrapped)] = scope
                                self.pool_member_pool[id(wrapped)] = pool_name
                                out.append(wrapped)
                    else:
                        # Anything else is judged where it stands, among the members: a tag the
                        # pool does not take, a <data> with no name, a self-closing <sequence>.
                        out.append(_Stray(member_el, "pool"))
                out.append(_PoolMark(open_el, False, row_pool))
            elif tag in ("uniq", "distinct"):
                # The group is judged where the walk reaches it — see `_check_env_group` — and
                # its members after it, each checked and named exactly as at the top level: a
                # <mix> or <switch> inside is a member and a declaration both, or its name never
                # exists and every reference to it reads as undeclared.
                out.append(_GroupMark(open_el, tag, False))
                for inner in _elements(open_el):
                    wrapped = inner.openCloseElement()
                    if wrapped is None:
                        if _is_self_closing_sequence(inner):
                            out.append(_Stray(inner, tag))
                        continue
                    if wrapped.name.text in ("sequence", "mix", "switch"):
                        if wrapped.name.text == "sequence":
                            self.group_members[id(wrapped)] = tag
                        out.append(wrapped)
        return out

    def _check_env_group(self, mark: _GroupMark, env) -> None:
        """A ``<uniq>``/``<distinct>`` group as a whole, in the reference's order.

        What it holds (an invented tag is an unknown child of it), how many members it has, then
        what its members are: a derived column, a web service, a draw from a group pool, a draw
        from a pool beside a plain value. Each member's own checks follow when the walk reaches
        it. Inside a pool only the size is the group's to answer.
        """
        group, tag = mark.node, mark.tag
        if not mark.in_pool:
            # ENV_GROUP_CHILDREN was declared when the unknown-child holes were closed and then
            # never read, so an invented tag inside an env-level group was accepted in silence.
            self._check_children(group.content(), tag, ENV_GROUP_CHILDREN, placement=False)
        # A self-closing member is counted too. It is an error in its own right (TDC036 — it can
        # hold no <gen>), and counting it keeps THIS message honest: "wraps no sequences" in front
        # of two <sequence> tags reads as a lie and sends the author looking in the wrong place.
        members = 0
        for inner in _elements(group):
            node = inner.openCloseElement() or inner.selfClosingElement()
            if node is not None and node.name.text in ("sequence", "mix", "switch"):
                members += 1
        self._check_group_size(group, tag, members)
        if mark.in_pool:
            return
        wrapped = [
            node
            for inner in _elements(group)
            if (node := inner.openCloseElement()) is not None
            and node.name.text in ("sequence", "mix", "switch")
        ]
        for member in wrapped:
            if member.name.text == "sequence":
                self._check_group_derived_member(member, tag)
        for member in wrapped:
            self._check_group_http_member(member, tag)
        self._check_group_members_on_group_pools(group, tag)
        self._check_group_pool_members(group, tag, env)

    def _check_group_members_on_group_pools(self, wrapper, tag: str) -> None:
        """TDC325: a ``<uniq>`` or ``<distinct>`` member that draws from a group pool.

        Such a group compares which member each row took out of ONE table, and the rows of one
        group draw from one table while the rows of another draw from a different one.
        """
        for inner in _elements(wrapper):
            member = inner.openCloseElement()
            if member is None or member.name.text != "sequence":
                continue
            pool = _member_pool_ref(member)
            info = None if pool is None else self.row_pools.get(pool)
            if info is None or not info.group:
                continue
            name = _attrs(member.attr()).get("name") or "?"
            self._error(
                "TDC325",
                f'<{tag}> holds <sequence name="{name}">, which draws from "{pool}", a pool '
                "shared by a group of rows",
                "The rows of one group draw from the same table and the rows of another from a "
                "different one, so there is no one set of members to draw from without "
                'replacement. To keep a group\'s members apart, write uniq="true" on a member '
                "inside the pool.",
                _line(member),
                _column(member),
            )

    def _check_group_size(self, wrapper, tag: str, members: int) -> None:
        """A group of fewer than two sequences constrains nothing.

        It used to be dropped in silence: ``check`` called the config valid and the run drew
        repeats anyway. A warning rather than an error — the config still runs, it just does not do
        what it was written for.
        """
        if members >= 2:
            return
        if tag == "uniq":
            hint = (
                "Put at least two <sequence> members in it, or drop the wrapper and write "
                'uniq="true" on the one sequence — that draws without replacement.'
            )
        else:
            hint = (
                "Put at least two <sequence> members in it, or drop the wrapper: there is nothing "
                "for a single value to differ from."
            )
        counted = "no sequences" if members == 0 else "one sequence"
        self._warn(
            "TDC221",
            f"<{tag}> wraps {counted} — a group constrains its members against each other, so it "
            "does nothing here",
            hint,
            _line(wrapper),
            _column(wrapper),
        )

    def _check_assert(self, assertion) -> None:
        """``<assert that="…" says="…"/>`` — the two attributes it cannot do without.

        An assertion is the one construct whose whole worth is that it FAILS, so a half-written
        one is worse than none: the config carries a check, the reader believes the run was
        verified, and nothing was ever compared.

        The expression is not re-checked here. ``that=`` is the ``if=`` language, so it takes the
        same syntax pass now and the same put-aside name pass once every sequence is known — a
        typo in a column name is reported exactly as it is in ``if=``, because it IS that mistake.
        """
        attrs = _attrs(assertion.attr())
        that = trim(attrs.get("that") or "")
        each = trim(attrs.get("each") or "")
        says = trim(attrs.get("says") or "")
        if that and each:
            line, column = _at_attrs(assertion.attr(), "each", _line(assertion), _column(assertion))
            self._error(
                "TDC306",
                "<assert> has both that= and each= — they answer different questions",
                "that= is read ONCE, over whole-run values; each= is answered on every "
                "row. Write two assertions, each with its own says=, so a failure says "
                "which one broke.",
                line,
                column,
            )
            return
        if not that and not each:
            # Point at whichever of the two was actually written. A blank each= is the
            # commonest way to reach here, and a caret on the tag would leave a reader
            # looking for an attribute that is right there.
            fallback = _at_attrs(assertion.attr(), "each", _line(assertion), _column(assertion))
            line, column = _at_attrs(assertion.attr(), "that", fallback[0], fallback[1])
            self._error(
                "TDC265",
                "<assert> has no condition — that= or each= is required",
                'that= states a property of the whole run, over <gen type="stat"> '
                'columns: <assert that="Rows == 700" says="…"/>. each= states one every '
                'row must have: <assert each="Amount > 0" says="…"/>.',
                line,
                column,
            )
            return
        written = that or each
        attr_name = "that" if that else "each"
        if not says:
            line, column = _at_attrs(assertion.attr(), "says", _line(assertion), _column(assertion))
            self._error(
                "TDC266",
                f'<assert {attr_name}="{written}"> has no message — says= is required',
                "When this fails, says= is what the reader is told. An expression alone "
                "leaves them to work out what it was for, months later, in a CI log.",
                line,
                column,
            )
        where = _at_attrs(assertion.attr(), attr_name, _line(assertion), _column(assertion))
        self._check_if_expression(written, where[0], where[1])
        self._defer_expression(written, where[0], where[1], False, attr_name)

    def _check_group_http_member(self, member, tag: str) -> None:
        """A ``<uniq>`` or ``<distinct>`` member that calls a web service — TDC314.

        ``<uniq>`` MOVES values between rows, and a service's answer belongs to the row it was
        asked for: measured on the reference, 197 of 200 hashes beside their password column
        landed on another row. ``<distinct>`` asks for another value, and a service answers each
        row once, so every retry was the same request again. Anywhere inside the member counts.
        """
        gen = _first_http_gen(member)
        if gen is None:
            return
        name = _attrs(member.attr()).get("name") or "?"
        why = (
            "the group moves values between rows, and an answer belongs to the row it was asked for"
            if tag == "uniq"
            else "the group asks for another value, and a service answers each row once"
        )
        self._error(
            "TDC314",
            f'<{member.name.text} name="{name}"> calls a web service (type="http"), which cannot '
            f"be a member of <{tag}>: {why}",
            f"Put the <{tag}> around the columns the service reads (in=) and leave the http "
            "column outside it — it follows its inputs. To require the answers themselves to "
            'differ, write uniq="true" on the http sequence: the run checks them and stops at the '
            "first repeat.",
            _line(gen),
            _column(gen),
        )

    def _check_group_derived_member(self, sequence, tag: str) -> None:
        """A DERIVED column inside a `<uniq>` or `<distinct>` group.

        A group is a rearrangement: it keeps every member's multiset of values and permutes the
        columns until each record is unique. Sound for drawn columns — a draw means the same
        wherever it lands — and destructive for a derived one, whose value is a statement ABOUT
        the row it was computed for. Measured on the reference, `<uniq>` over `A` (1..5) and
        `F = A * 10` gave `2|20  3|20  3|30  2|30  5|50`: two rows of five saying that ten times
        three is twenty, with `check` calling the config valid.

        A `<compute>` is the same case from the other side — `f(x)` is `f(x)`, so it has no pool
        to draw from and no column of its own to rearrange.
        """
        name = _attrs(sequence.attr()).get("name") or "?"
        for child in _elements(sequence):
            open_el = child.openCloseElement()
            if open_el is not None and open_el.name.text == "compute":
                line, column = _line(open_el), _column(open_el)
                self._error(
                    "TDC296",
                    f'<sequence name="{name}"> holds a <compute>, which cannot be a member of '
                    f"<{tag}>: it derives its value from other columns, so it has nothing of its "
                    "own to rearrange and cannot keep the group's promise",
                    f"Put the <{tag}> around the <gen> sequences the <compute> READS. Its value "
                    "follows them, so arranging the inputs arranges the result.",
                    line,
                    column,
                )
                return
            gen = child.selfClosingElement()
            if gen is None or gen.name.text != "gen":
                continue
            attrs = _attrs(gen.attr())
            type_ = attrs.get("type")
            if not _is_derived(type_, attrs):
                continue
            described = (
                "a date measured from another column (of=)"
                if type_ == "date"
                else f'a type="{type_}" column'
            )
            line, column = _line(gen), _column(gen)
            self._error(
                "TDC296",
                f'<sequence name="{name}"> holds {described}, which cannot be a member of '
                f"<{tag}>: the group rearranges finished columns, and a computed value moved to "
                "another row no longer describes that row",
                f"Put the {tag} group around the columns this one READS, and leave the computed "
                "column outside it. It follows whatever the group arranges, so it stays true row "
                "by row.",
                line,
                column,
            )
            return

    def _check_group_pool_members(self, wrapper, tag: str, env) -> None:
        """A group whose members draw from a ``<pool>``.

        The group's promise is kept by member IDENTITY here — no two of them hand one row the
        same member — because a record has no value of its own to compare. That works, and
        these are the three shapes it cannot mean:

        * a reference beside an ordinary sequence: one holds a record and the other a string,
          and there is no field the comparison would be about;
        * references to two DIFFERENT pools: a doctor is never the same record as a ward, so
          the group would be satisfied without doing anything;
        * more references than the pool has members: no arrangement exists.

        All three used to be accepted and then do nothing at all.
        """
        counts: dict[str, int] = {}
        for child in _elements(env):
            open_child = child.openCloseElement()
            if open_child is None or open_child.name.text != "pool":
                continue
            attrs = _attrs(open_child.attr())
            name = attrs.get("name")
            raw = attrs.get("count")
            if name is None or raw is None:
                continue
            try:
                n = numbers.whole(str(raw))
            except ValueError:
                continue
            if n > 0:
                counts[name] = n

        pooled: list[tuple[str, str]] = []
        plain: list[tuple[str, object]] = []
        for inner in _elements(wrapper):
            member = inner.openCloseElement()
            if member is None or member.name.text != "sequence":
                continue
            name = _attrs(member.attr()).get("name") or "?"
            gens = [
                g.selfClosingElement()
                for g in _elements(member)
                if g.selfClosingElement() is not None and g.selfClosingElement().name.text == "gen"
            ]
            pool = None
            if len(gens) == 1:
                gen_attrs = _attrs(gens[0].attr())
                if gen_attrs.get("type") == "pool":
                    pool = trim(gen_attrs.get("value") or "")
            if pool is None:
                plain.append((name, member))
            else:
                pooled.append((name, pool))
        if not pooled:
            return

        if plain:
            plain_name, node = plain[0]
            ref_name, ref_pool = pooled[0]
            self._error(
                "TDC302",
                f'<{tag}> mixes <sequence name="{plain_name}">, which draws a value, with '
                f'<sequence name="{ref_name}">, which draws a whole member of pool '
                f'"{ref_pool}" — there is nothing the two can be compared on',
                f"A <{tag}> over pool references compares WHICH MEMBER each row took; over "
                "ordinary sequences it compares the value. One group does one of the two. To "
                'keep a value away from a member\'s field, filter instead: <gen type="pool" '
                'filter="field != Other"/>.',
                _line(node),
                _column(node),
            )
            return

        pools = list(dict.fromkeys(p for _, p in pooled))
        if len(pools) > 1:
            self._error(
                "TDC302",
                f"<{tag}> holds references to {len(pools)} different pools "
                f"({', '.join(pools)}) — a member of one is never a member of another, so the "
                "group would be satisfied without changing anything",
                "Group the references that draw from the SAME pool. Two pools cannot collide.",
                _line(wrapper),
                _column(wrapper),
            )
            return

        pool = pools[0]
        available = counts.get(pool)
        if available is not None and available < len(pooled):
            self._error(
                "TDC302",
                f'<{tag}> puts {len(pooled)} references on pool "{pool}", which has '
                f"{available} members — one row cannot give each of them a different one",
                f'Raise count= on <pool name="{pool}"> to at least {len(pooled)}, or take a '
                "reference out of the group.",
                _line(wrapper),
                _column(wrapper),
            )

    def _check_env_group_member(self, sequence, tag: str) -> None:
        """A member of an env-level group has to produce one value per row.

        The constraint is stated BETWEEN sequences, so a compound has no single value to compare
        or to make unique. Refusing is the only honest answer: silently using its first field would
        enforce something the config did not ask for.
        """
        named = 0
        total = 0
        for child in _elements(sequence):
            self_closing = child.selfClosingElement()
            if self_closing is not None and self_closing.name.text == "gen":
                total += 1
                if _attrs(self_closing.attr()).get("name") is not None:
                    named += 1
        if named > 0 or total > 1:
            name = _attrs(sequence.attr()).get("name") or "?"
            self._error(
                "TDC129",
                f'<sequence name="{name}"> inside a config-level <{tag}> must produce a single '
                "value",
                f"A <{tag}> around sequences uses one value per sequence. Use a simple <gen> or a "
                "<switch> sequence, not a compound (multi-field) one.",
                _line(sequence),
                _column(sequence),
            )

    def _check_compute_body(self, sequence) -> None:
        """A ``<compute>`` sequence's tree, checked against everything declared so far.

        Its ``<field>`` references can only name a sequence that already exists — the value is
        derived from the row, and a row is built in declaration order.
        """
        compute_el = next(
            (
                c.openCloseElement()
                for c in _elements(sequence)
                if c.openCloseElement() is not None and c.openCloseElement().name.text == "compute"
            ),
            None,
        )
        # Beside a <gen> the pair is refused once (TDC219), and the body is not judged on top:
        # one of the two producers has to go, and it may well be this one.
        if compute_el is None or _sequence_gens(sequence):
            return
        known = set(self.declared_names) | set(checks.ROW_BUILTINS)
        ComputeCheck(self.diagnostics).check(compute_el, known)
        # After the body's own errors, as the reference orders them.
        name = _attrs(sequence.attr()).get("name")
        self._uniq_unsupported(
            sequence,
            name if name is not None else "?",
            "<compute> processes the values it reads rather than drawing any of its "
            "own, so it cannot promise uniqueness",
        )

    def _constant_fields(self, element, name: str, branches: bool = False) -> list[str]:
        """``Name.Field`` for every constant ``<data name="…">`` of a sequence body.

        A named <data> is a constant field and a real column, so a reference to it must not read
        as a typo for a sequence nobody declared. Beside ``<gen if="…">`` branches (``branches``)
        only the ones written directly in the body count, as the reference reads them.
        """
        constants: list[str] = []
        for child in _elements(element):
            data = child.dataElement()
            if data is not None:
                constant = constant_field_name(data)
                if constant is not None:
                    constants.append(f"{name}.{constant}")
                continue
            inner = child.openCloseElement()
            if inner is not None and inner.name.text == "distinct" and not branches:
                for wrapped in _elements(inner):
                    wrapped_data = wrapped.dataElement()
                    constant = None if wrapped_data is None else constant_field_name(wrapped_data)
                    if constant is not None:
                        constants.append(f"{name}.{constant}")
        return constants

    def _declare(self, entry: str, field: bool = False) -> None:
        """One name the config declares, in declaration order — a field, a constant, a flag.

        Every declaration is listed, a repeated one included, as the reference lists them.
        """
        self.declared_names[entry] = None
        self.declared_order.append(entry)
        if field:
            self.declared_fields.append(entry)

    def _check_uniq_memory(self, open_el, name: str | None) -> None:
        """Size, not shape: what a uniq column will COST at this run length."""
        if trim(_attrs(open_el.attr()).get("uniq", "")).lower() != "true":
            return
        if _draws_counter(open_el):
            return
        # Inside a <pool> the column is the pool's, built once before the run: it holds the
        # pool's count of values, whatever the run's count is.
        pool = self.pool_member_pool.get(id(open_el))
        size = self.env_count if pool is None else self.pool_sizes.get(pool)
        # A compound of text lists is laid out on disk and holds no column, so it is worth a word
        # only when <env> asks for the in-memory engine by name.
        on_disk = pool is None and _laid_out_on_disk(open_el)
        if size is None or size < _UNIQ_WARN_ROWS or (on_disk and not self.in_memory):
            return
        what = (
            "rows — memory that follows the row count"
            if pool is None
            else "pool members — memory that follows the pool's count"
        )
        self._warn(
            "TDC299",
            f'uniq on "{name or "?"}" costs about '
            f"{_megabytes(size * _UNIQ_BYTES_PER_VALUE)} at {size:,} {what}",
            _why_held(pool is not None, on_disk),
            _line(open_el),
            _column(open_el),
        )

    def _check_sequence_body(self, open_el, name: str | None) -> None:
        """A sequence must actually produce something, and a compound must name its fields."""
        gens: list[dict[str, str]] = []
        gen_nodes = []
        has_compute = False
        compute_el = None
        for child in _elements(open_el):
            # A <gen> is a <gen> however it was punctuated. Looking only at the
            # self-closing form left `<gen …></gen>` unseen, and the sequence was
            # blamed for having no generator while one stood in plain sight.
            self_closing = _gen_element(child)
            if self_closing is not None:
                gens.append(_attrs(self_closing.attr()))
                gen_nodes.append(self_closing)
                continue
            inner = child.openCloseElement()
            if inner is None:
                continue
            if inner.name.text == "compute":
                has_compute = True
                compute_el = inner
            elif inner.name.text == "distinct":
                for g in _elements(inner):
                    gen = _gen_element(g)
                    if gen is not None:
                        gens.append(_attrs(gen.attr()))
                        gen_nodes.append(gen)

        label = name if name is not None else "?"
        if has_compute and gens:
            # One <sequence>, two producers. The engine cannot honour both, and the five
            # implementations did not even agree on which one to drop — same config,
            # different data. Refuse instead.
            self._error(
                "TDC219",
                f'<compute> cannot sit beside a <gen> in <sequence name="{label}"> '
                "\u2014 one of the two would be dropped",
                "A sequence either DERIVES its value with <compute> or DRAWS it with "
                "<gen>. Move the <compute> into its own <sequence> and read the drawn "
                'one from it with <field name="\u2026"/>.',
                _line(compute_el) if compute_el is not None else _line(open_el),
                _column(compute_el) if compute_el is not None else _column(open_el),
            )
        if has_compute and not gens:
            # A <compute> sequence is judged by its compute tree (`_check_compute_body`), and
            # nothing else in it is reported, as in the reference.
            return

        # A <sequence> holds only <gen> (optionally wrapped in <distinct>), literal <data> and a
        # <compute>. One walk, in document order: a construct that belongs elsewhere is a
        # placement mistake (TDC013) — saying so beats letting it fall through to a confusing
        # "no <gen>" — and an invented tag is an unknown child (TDC010). Both count, so TDC036
        # stays quiet beside them.
        misplaced = 0
        listed = _candidates(sorted(SEQUENCE_CHILDREN))
        for child in _elements(open_el):
            map_el = child.mapElement()
            node = child.openCloseElement() or child.selfClosingElement()
            if map_el is not None:
                tag, where = "map", map_el
            elif child.dataElement() is not None:
                continue
            elif node is not None:
                tag, where = node.name.text, node
            else:
                continue
            if tag in ("distinct", "uniq"):
                # The wrapper is allowed here, but its own body was never looked at: the gens
                # inside were collected and everything else dropped.
                if child.openCloseElement() is not None:
                    self._check_children(
                        child.openCloseElement().content(), tag, DISTINCT_CHILDREN, placement=False
                    )
                continue
            if tag in SEQUENCE_CHILDREN:
                continue
            misplaced += 1
            hint = PLACEMENT_HINTS.get(tag)
            if hint is not None:
                self._error(
                    "TDC013",
                    f"<{tag}> is not allowed directly inside <sequence>",
                    f"{hint} Allowed inside <sequence>: {listed}.",
                    _line(where),
                    _column(where),
                )
                continue
            self._error(
                "TDC010",
                f'unknown child of <sequence>: "<{tag}>"',
                f"Allowed inside <sequence>: {listed}.",
                _line(where),
                _column(where),
                _did_you_mean(
                    f"<{near}>" if (near := closest_match(tag, sorted(SEQUENCE_CHILDREN))) else ""
                ),
            )

        if not gens and misplaced == 0:
            self._error(
                "TDC036",
                f'<sequence name="{label}"> has no <gen> child',
                'A sequence needs at least one <gen type="…"/> describing how values are produced. '
                'For a percentage distribution use a standalone <mix name="…"> in <env>.',
                _line(open_el),
                _column(open_el),
            )
            return

        # Conditional first, exactly as the reference orders it: gens carrying `if` are branches,
        # and a branch has no need of a name.
        if any("if" in g for g in gens):
            # Before the branches' own gen checks (they run later, in _check_gens_in), as the
            # reference orders it.
            self._check_conditional_sequence_data(open_el)
            self._check_branch_names(gen_nodes)
            self._distinct_names(open_el, branches=True)
            # A named <data> beside the branches is a constant field, as in any body: it is
            # declared, by its trimmed name, before the branches are walked (`_constant_fields`).
            # The uniq= refusal waits for the branches' own checks (see the declaration walk).
            return

        # As in the reference: only a sequence that draws has its <data> checked as part of the
        # value — a conditional one's bare <data> is refused whole (TDC327), not its attributes
        # on top, and a body with no gen reaches here only beside a <compute> or a misplaced tag.
        # And before the uniq= checks, in the reference's order.
        if gens:
            self._check_sequence_data_attrs(open_el)
            self._check_sequence_data_interpolation(open_el)
        self._uniq_on_composed(open_el, label, gens, gen_nodes)
        self._uniq_draw(open_el, label, gens)
        self._uniq_drops_gen_attrs(open_el, label, gens, gen_nodes)
        self._uniq_with_distinct(open_el, label)
        self._distinct_names(open_el, branches=False)

        # Three readings, and the body says which: every gen named is a compound (several
        # columns, no value of its own), one unnamed gen alone is a simple sequence, and anything
        # else COMPOSES — the unnamed gens and the literals concatenate into the sequence's own
        # value while the named ones stay fields beside it. None of the three is an error, so the
        # only thing left to check is that two fields do not share a name.
        # Reported where the duplicate stands, after the errors of the fields before it, when the
        # walk reaches it (`_check_gens_in`) — as the reference walks the fields.
        field_names: set[str] = set()
        for gen, node in zip(gens, gen_nodes, strict=True):
            field_name = gen.get("name")
            if field_name is None or not trim(field_name):
                continue
            if field_name in field_names:
                self.duplicate_fields[id(node)] = (field_name, label)
            else:
                field_names.add(field_name)

        # Compound: every gen named, and no literal to compose with. Recorded so a later parent=
        # naming this sequence can be refused before the run rather than during it. The body's
        # shape is the reference's reading (`_sequence_shape`): a <data> with any text, a single
        # space included, is a literal and is the sequence's value.
        shape = _sequence_shape(open_el)
        if gens and shape == "compound" and name is not None:
            self.valueless_names.add(name)

        # A simple body — one unnamed gen and nothing else — may say outright what it produces.
        if gens and shape == "simple" and name is not None:
            values = _finite_text_values(gens[0])
            if values is not None:
                self.finite_values[name] = values
            # A <distinct> or <uniq> rearranges its members' finished cells, so a child of one
            # compares what the cell prints, not what was drawn.
            if id(open_el) not in self.group_members:
                values = _finite_text_values(gens[0], drawn=True)
            if values is not None:
                self.drawn_values[name] = values

    def _check_conditional_sequence_data(self, open_el) -> None:
        """TDC327: a ``<data>`` literal beside ``<gen if="…">`` branches.

        A sequence with ``if=`` branches picks ONE branch per row, and its value is what that
        branch draws. Text written beside the branches belongs to none of them: the engine dropped
        it and ``check`` said nothing, so ``<data>X-</data>`` in front of the branches simply
        never appeared. No config writes it, so it is refused rather than given a meaning nobody
        asked for.

        A NAMED ``<data>`` is not text beside the branches: it is a constant field of the
        sequence, as in any other body, and is checked as one.
        """
        for child in _elements(open_el):
            data = child.dataElement()
            if data is None:
                continue
            # A named <data> is a constant field, of this body as of any other: it is read as
            # ${{Name.field}} and never was part of the value. It answers to the rules every
            # constant field does.
            if constant_field_name(data) is not None:
                self._check_data_attrs(data, open_el)
                self._check_data_interpolation(data)
                continue
            self._error(
                "TDC327",
                '<data> cannot stand beside <gen if="…"> branches — it belongs to none of them',
                "A sequence with if= branches picks one branch per row, and its value is what "
                "that branch draws, so text beside the branches would never appear. Put the text "
                "in the <line> that prints the value (<data>X-${{Name}}</data>), build the value "
                "in a <compute> sequence, or give each branch its own text with a <mix> or a "
                '<switch>. A <data name="…"> may stand here: it is a constant field, read as '
                "${{Name.field}}.",
                _line(data),
                _column(data),
            )

    def _check_branch_names(self, gen_nodes) -> None:
        """TDC015: a ``name=`` on a ``<gen>`` in a sequence with ``<gen if="…">`` branches.

        Such a sequence has one value — what the branch that fired drew — and no field per
        branch, so the name did nothing: ``check`` called the config valid, and ``${{Seq.name}}``
        was then refused as a field the sequence does not have. Reported as the attribute it is,
        one the generator does not read here.
        """
        for gen in gen_nodes:
            if not any(attr.attrName.text == "name" for attr in gen.attr()):
                continue
            line, column = _at(gen, "name")
            self._error(
                "TDC015",
                "a <gen> beside if= branches takes no name — the sequence has one value, not "
                "fields",
                "A sequence with if= branches picks one branch per row, and its value is what "
                "that branch draws: read it as ${{Name}}. Remove name=. For several columns per "
                'row, use one conditional sequence per column, or a <data name="…"> beside the '
                "branches for a constant one.",
                line,
                column,
            )

    def _check_sequence_data_attrs(self, open_el) -> None:
        """A ``<data>`` inside a ``<sequence>`` reads ``name`` and nothing else.

        It is a literal, or — with a name — a constant field. An output type belongs on the
        ``<data>`` in the ``<line>``, where the column is actually emitted; dropping one here is
        the silent loss this whole reading was introduced to end.
        """
        for child in _elements(open_el):
            data = child.dataElement()
            if data is not None:
                self._check_data_attrs(data, open_el)

    def _check_data_attrs(self, data, open_el) -> None:
        """TDC015 for one ``<data>`` inside a ``<sequence>``: every attribute but ``name``."""
        if not hasattr(data, "attr"):
            return
        for attr in data.attr():
            attr_name = attr.attrName.text
            if attr_name in ("name", "comment"):
                continue
            line, column = _at_attrs(data.attr(), attr_name, _line(open_el), _column(open_el))
            self._error(
                "TDC015",
                f'<data> inside <sequence> does not read "{attr_name}" — it is ignored',
                'Inside a <sequence> a <data> is a literal or, with name="…", a constant '
                "field. Output types belong on the <data> in the <line>.",
                line,
                column,
            )

    def _check_case_data_attrs(self, data) -> None:
        """A ``<data>`` inside a ``<case>`` is a piece of the branch's text and reads no attribute.

        ``if=`` there printed the text on every row, whatever the condition said, and ``name=`` and
        ``type=`` made no column.
        """
        for attr in data.attr():
            attr_name = attr.attrName.text
            if attr_name not in ("if", "name", "type"):
                continue
            self._error(
                "TDC015",
                f'<data> inside <case> does not read "{attr_name}" — it is ignored',
                "Inside a <case> a <data> is a piece of the branch's text, printed on every row "
                "the branch is taken. For a piece that depends on the row, give it a <sequence> "
                "of its own and name it here: <data>${{Name}}</data>.",
                *_at_attrs(data.attr(), attr_name, _line(data), _column(data)),
            )

    def _check_sequence_data_interpolation(self, open_el) -> None:
        """TDC326: ``${{…}}`` in a ``<data>`` inside a ``<sequence>``.

        The same tag reads two ways. In a ``<line>`` its text is output, and ``${{Name}}`` is
        filled in with the row's value. In a ``<sequence>`` it is part of the value — the space
        between a first and a last name, or a constant field — and every character of it is text,
        the braces included. ``<data>${{FirstName}}.</data>`` moved from a line into a sequence to
        build an email gives ``${{FirstName}}.42@mail.com``, and ``check`` used to call that
        valid. A warning, not an error: the run does what the config says; it is the config that
        does not say what was meant.
        """
        for child in _elements(open_el):
            data = child.dataElement()
            if data is not None:
                self._check_data_interpolation(data)

    def _check_data_interpolation(self, data) -> None:
        """TDC326 for one ``<data>`` inside a ``<sequence>``."""
        if not _has_body(data) or "${{" not in _data_text(data):
            return
        self._warn(
            "TDC326",
            "${{…}} in a <data> inside a <sequence> is not filled in — it is printed as written",
            "Inside a <sequence>, <data> is fixed text that becomes part of the value, and all "
            "of it is text: the braces too. ${{Name}} is filled in in the <data> of a <line> "
            "or of a <case>, not here. To build a value from another column, use a <compute> "
            "sequence, or write the parts side by side in the <line>: "
            "<data>${{FirstName}}.${{N}}@mail.com</data>.",
            _line(data),
            _column(data),
        )

    #: Attributes that reach the value AFTER it is drawn, and so cannot survive a draw without
    #: replacement. Each can make two distinct draws print the same text — a mask hides the
    #: digits that told them apart, ``case`` folds ``ab`` and ``AB`` together, ``missing``
    #: writes the same blank on many rows, ``repeat`` turns the cell into a list.
    _DROPPED_BY_UNIQ = (
        "mask",
        "case",
        "missing",
        "missing_as",
        "missing_when",
        "repeat",
        "separator",
        "anomaly",
        "anomaly_flag",
    )

    def _uniq_drops_gen_attrs(self, open_el, label: str, gens, gen_nodes) -> None:
        """``uniq="true"`` on a simple sequence whose ``<gen>`` also asks for formatting.

        The uniq path produces the column directly and never reaches the pipeline that applies
        these attributes, so today they vanish in silence. Applying them instead would break the
        promise the other way: a mask maps two distinct draws onto the same characters. Neither
        is acceptable without a word, so the combination is refused and the attribute is named.

        ``increment`` and ``decrement`` are exempt — unique by construction, they keep their
        ordinary build and their formatting runs as it does anywhere else.
        """
        attrs = _attrs(open_el.attr())
        if trim(attrs.get("uniq") or "").lower() != "true":
            return
        # Every <gen> the uniq construction replaces: the ONE unnamed gen of a simple sequence,
        # or ALL the fields of a compound one. Looking only at the simple shape missed the case
        # that mattered — a compound with missing="0.4" produced ZERO blanks over twelve rows.
        # A literal beside the one gen makes the body composed, where the composed rules decide:
        # only the fields are replaced then.
        simple = len(gens) == 1 and not _has_data_literal(open_el) and "name" not in gens[0]
        members = [gens[0]] if simple else [g for g in gens if "name" in g]
        if not members:
            return
        asked = []
        for gen in members:
            if gen.get("type") in ("increment", "decrement"):
                continue
            for a in self._DROPPED_BY_UNIQ:
                if a in gen and a not in asked:
                    asked.append(a)
        if not asked:
            return
        listed = ", ".join(f"{a}=" for a in asked)
        line, column = _at(open_el, "uniq")
        self._error(
            "TDC267",
            f'uniq="true" on <sequence name="{label}"> cannot be combined with {listed} on its '
            "<gen>: a draw without replacement produces the values directly, so nothing that "
            "rewrites them afterwards runs",
            "Two ways out. Drop the attribute if the uniqueness is what you wanted \u2014 or drop "
            "uniq= and keep the formatting, since a masked, blanked or repeated column cannot be "
            "unique as text anyway: a mask maps different values onto the same characters.",
            line,
            column,
        )

    def _uniq_with_distinct(self, open_el, label: str) -> None:
        """``<distinct>`` inside a ``uniq="true"`` sequence.

        They are documented as independent and they are not. ``<distinct>`` repairs a row so its
        fields differ; ``uniq`` afterwards rearranges the whole columns and knows nothing about
        which pairings the repair ruled out. Measured on twelve rows over exactly twelve legal
        distinct pairs, the run still produced ``s,s`` and ``q,q``.
        """
        attrs = _attrs(open_el.attr())
        if trim(attrs.get("uniq") or "").lower() != "true":
            return
        has_distinct = any(_element_name(child) == "distinct" for child in _child_elements(open_el))
        if not has_distinct:
            return
        line, column = _at(open_el, "uniq")
        self._error(
            "TDC267",
            f'uniq="true" on <sequence name="{label}"> cannot be combined with <distinct>: the '
            "uniq arrangement rearranges the finished columns and does not know which pairings "
            "<distinct> ruled out, so the repair is undone",
            "Keep one of the two. <distinct> is about a single record (its fields differ); uniq= "
            "is about the whole column (no record repeats). For both at once, give each field "
            "its own <sequence>, wrap them in <uniq>\u2026</uniq>, and put the <distinct> at env "
            "level.",
            line,
            column,
        )

    def _distinct_names(self, open_el, branches: bool) -> None:
        """TDC343: a ``<distinct>`` in a sequence whose ``<gen>``s have no names.

        The repair finds the values of a row by the names of their fields. Without names there
        was nothing to compare, and ``<distinct><gen/><gen/></distinct>`` printed ``11`` and
        ``22`` in silence. Around ``<gen if="…">`` branches there is nothing to compare either:
        one branch writes a row.
        """
        for group in _child_elements(open_el):
            if _element_name(group) != "distinct" or not hasattr(group, "content"):
                continue
            unnamed = next(
                (
                    gen
                    for gen in _child_elements(group)
                    if _element_name(gen) == "gen" and not _attrs(gen.attr()).get("name")
                ),
                None,
            )
            if unnamed is None:
                continue
            at = group if branches else unnamed
            self._error(
                "TDC343",
                '<distinct> around <gen if="…"> branches has nothing to compare: one branch '
                "writes the value of a row"
                if branches
                else "a <gen> without a name= inside <distinct> is compared with nothing: "
                "<distinct> finds the values of a row by the names of their fields",
                "Take the <distinct> away. To keep two values of a row apart, give each its own "
                "<sequence> and wrap the two in a <distinct> in <env>."
                if branches
                else "Name every <gen> in the <distinct> and print the fields where they "
                "belong: ${{Seq.first}} ${{Seq.second}}.",
                _line(at),
                _column(at),
            )

    def _uniq_on_composed(self, open_el, label: str, gens, gen_nodes) -> None:
        """`uniq="true"` on a composed value that joins two or more DRAWN parts.

        One drawn part plus constants is fine and honoured: appending a constant cannot make
        two different draws collide. Two drawn parts have no fixed widths, so a unique set of
        parts is not a unique join — ``9`` + ``15`` and ``91`` + ``5`` are the same three
        characters.
        """
        attrs = _attrs(open_el.attr())
        if trim(attrs.get("uniq") or "").lower() != "true":
            return
        drawn = sum(1 for g in gens if "name" not in g)
        if drawn < 2:
            return
        line, column = _at(open_el, "uniq")
        self._error(
            "TDC220",
            f'uniq="true" cannot be honoured on <sequence name="{label}">: its value joins '
            f"{drawn} drawn parts, and a unique set of parts is not a unique join when the parts "
            "have no fixed width",
            "Give each part its own <sequence> and wrap them in <uniq>\u2026</uniq>, with a "
            'fixed width per part (length= plus first_zero="true" on a number). Then the join '
            "can be split back one way only, so a unique combination is a unique result.",
            line,
            column,
        )

    def _uniq_draw(self, open_el, label: str, gens) -> None:
        """`uniq="true"` where the value IS drawn, from something with no list to draw from.

        `check` called these valid and the run refused them, so a tool that validates and then
        runs learnt only at the second step. The commonest is the first thing anybody asks of test
        data: a unique email over `common.internet.email`, a pack that composes each address. The
        reason is asked of the same function the run asks. Judged only where the run takes that
        path -- exactly one drawn (unnamed) part; a compound's fields are rearranged instead.
        """
        if trim(_attrs(open_el.attr()).get("uniq") or "").lower() != "true":
            return
        # On an http column alone uniq is a CHECK of the answers (engine/http_uniq.py). Beside a
        # literal it would be a draw again, and in a compound it rearranges the fields between
        # rows — and a service's answer can be neither drawn nor moved.
        if any(g.get("type") == "http" for g in gens):
            # Only a <data> that adds something counts: a constant field, or text. An empty
            # `<data/>` adds nothing, as everywhere else.
            literal = any(
                data is not None
                and (constant_field_name(data) is not None or _data_text(data) != "")
                for data in (child.dataElement() for child in _elements(open_el))
            )
            if len(gens) != 1 or literal:
                self._uniq_unsupported(
                    open_el,
                    label,
                    'it holds a service\'s answer (type="http"), which can be neither drawn '
                    "again nor moved to another row",
                    'Write uniq="true" on an http sequence of its own — the run then checks every '
                    "answer and stops at the first repeat — and build the composed value from it.",
                )
            return
        drawn = [g for g in gens if "name" not in g]
        if len(drawn) != 1:
            return
        gen = drawn[0]
        # Inside a pool a reference takes a member for each MEMBER of this pool, and uniq= makes
        # those different from one another: an order whose lines never repeat a product. The draw
        # is without replacement over the referenced pool's members, so there is something to
        # draw. A filter would narrow that per member, and is not combined with it.
        if gen.get("type") == "pool" and id(open_el) in self.pool_member_nodes:
            if trim(gen.get("filter") or ""):
                self._uniq_unsupported(
                    open_el,
                    label,
                    "it draws without replacement from the whole pool, and filter= would narrow "
                    "each draw to different members",
                )
            return
        if _is_counter_type(gen.get("type")) and numbers.parse(gen.get("step", "1")) == 0:
            self._uniq_unsupported(
                open_el,
                label,
                'a counter with step="0" gives every row the same number',
                "Give the counter a step other than zero, or drop uniq=.",
            )
            return
        spec = SimpleNamespace(type=gen.get("type", ""), attrs=gen)
        reason = uniq_simple.unsupported(spec)
        if reason is None and spec.type == "template" and "${{" in gen.get("value", ""):
            self._uniq_unsupported(
                open_el,
                label,
                "the pack it draws from is named by another column, so the rows draw from "
                "different lists and there is no one list to draw without replacement",
                "Wrap the sequences whose combination must not repeat in <uniq>…</uniq>: the group "
                "keeps each value on a row that names its pack.",
            )
            return
        if reason is None and spec.type == "template":
            path = trim(gen.get("value", ""))
            locale = gen.get("local", self.locale)
            generator = uniq_simple.is_generator_template(path) or (
                self.packs is not None
                and self.packs.exists(path, locale)
                and self.packs.find(self.packs.resolve(path, locale)).is_generator
            )
            if generator:
                reason = (
                    f'template "{path}" is a generator — it composes each value when asked '
                    "instead of listing them, so there are no values to draw without replacement"
                )
        if reason is not None:
            self._uniq_unsupported(open_el, label, reason, _COUNTER_HINT)

    def _uniq_unsupported(self, open_el, label: str, why: str, hint: str | None = None) -> None:
        """`uniq="true"` where the value is not DRAWN, so there is no pool to take from.

        Uniqueness is a property of a draw — without replacement on a simple sequence,
        a rearrangement of the columns on a compound one. A computed result and a
        conditional pick are neither, so the attribute could only be ignored, and it
        used to be in silence: the config claimed the column was unique and the data
        disagreed without a word.
        """
        attrs = _attrs(open_el.attr())
        if trim(attrs.get("uniq") or "").lower() != "true":
            return
        line, column = _at(open_el, "uniq")
        self._error(
            "TDC218",
            f'uniq="true" is not allowed on <sequence name="{label}">: {why}',
            hint
            or "Put uniq= on the sequences this one reads, or wrap them in <uniq>…</uniq> so "
            "their combination is unique across records. When the parts have fixed widths, "
            "a unique combination means a unique result.",
            line,
            column,
        )

    def _check_mix(self, open_el, named: bool) -> None:
        """A mix needs branches, and only branches.

        ``named`` is whether this mix sits at env level and can therefore own a flag column. A
        nested one contributes a value to somebody else's column and has nowhere to put a flag.

        In the reference's order: what the mix holds, its share mask, its flag and its list
        attributes — all questions about the mix itself — and only then each branch, the
        generators inside it included, where it stands.
        """
        cases = []
        for child in _elements(open_el):
            map_el = child.mapElement()
            if map_el is not None:
                # A <map> is a switch's, and inside a <mix> it is misplaced — not unknown.
                self._error(
                    "TDC013",
                    "<map> is not allowed directly inside <mix>",
                    f"{PLACEMENT_HINTS['map']} Allowed inside <mix>: case.",
                    _line(map_el),
                    _column(map_el),
                )
                continue
            data = child.dataElement()
            inner = child.openCloseElement()
            node = data if data is not None else inner or child.selfClosingElement()
            if node is None:
                continue
            tag = "data" if data is not None else node.name.text
            # Only the paired form is a branch: `<case/>` holds nothing to pick.
            if tag == "case" and inner is not None:
                cases.append(inner)
                continue
            self._error(
                "TDC124",
                f'unknown child of <mix>: "<{tag}>"',
                "Allowed inside <mix>: case.",
                _line(node),
                _column(node),
                _did_you_mean(f"<{near}>" if (near := closest_match(tag, ("case",))) else ""),
            )

        attrs = _attrs(open_el.attr())
        if cases:
            line, column = _at(open_el, "percent")
            self._check_percent_mask(
                attrs.get("percent"), len(cases), ("TDC121", "TDC122", "TDC123"), line, column
            )
        else:
            self._error(
                "TDC120",
                "<mix> has no <case> children",
                "Add at least one <case>...</case> inside <mix>.",
                _line(open_el),
                _column(open_el),
            )

        self._check_mix_flag(open_el, attrs, cases, named)
        for listy in ("repeat", "separator"):
            if attrs.get(listy) is not None:
                line, column = _at(open_el, listy)
                self._error(
                    "TDC196",
                    f'"{listy}" is not supported on <mix> — it picks one branch, it does not '
                    "produce a list",
                    "Put repeat= on the <gen> inside a <case>, or on a plain <sequence>.",
                    line,
                    column,
                )

        for case_el in cases:
            self._check_case_condition(case_el, in_switch=False)
            self._check_case_body(case_el)

    def _check_mix_flag(self, open_el, attrs: dict[str, str], cases: list, named: bool) -> None:
        """``<mix flag="NAME">`` and ``<case anomaly="true">``: either half alone does nothing."""
        # A word that is neither says nothing about which branch was meant, so the wiring waits
        # for it.
        if not all([self._check_boolean_attr(c.attr(), "anomaly") for c in cases]):
            return
        flag = attrs.get("flag")
        marked = [c for c in cases if trim(_attrs(c.attr()).get("anomaly") or "").lower() == "true"]
        if flag is not None and not named:
            line, column = _at(open_el, "flag")
            self._error(
                "TDC203",
                '"flag" on a nested <mix> is not supported — only a named env-level <mix> can '
                "declare one",
                'A flag becomes its own sequence, so it needs a <mix name="…"> at env level.',
                line,
                column,
            )
            # One complaint per mix: whether its branches are marked is beside the point once the
            # flag itself cannot exist.
            return
        if flag is not None and not marked:
            # A label that is false on every row is not a label. It reads as ground truth and
            # teaches whatever consumes it that nothing is ever anomalous.
            line, column = _at(open_el, "flag")
            self._error(
                "TDC202",
                'flag="…" but no <case> is marked anomaly="true" — the column would be all "false"',
                'Mark the outlier branch: <case anomaly="true">…</case>.',
                line,
                column,
            )
        if flag is None and marked:
            # A branch marked as the outlier, and nothing recording which rows took it. The label
            # is the only reason to mark it, so the complaint points at the branch.
            line, column = _at(marked[0], "anomaly")
            self._error(
                "TDC203",
                'anomaly="true" on <case> does nothing — the enclosing <mix> declares no flag="…"',
                'Name the ground-truth column: <mix name="…" flag="IsAnomaly">.',
                line,
                column,
            )

    def _check_switch(self, open_el, named: bool = True) -> None:
        """``named`` is false for the form written inside a ``<case>``.

        That one contributes a value to the branch around it rather than a column of its own,
        so it has no name to declare and nothing can interpolate it. Every other rule — the
        subject, the entries, the fallback — is the same, from this one function.
        """
        attrs = _attrs(open_el.attr())
        if not named and attrs.get("name") is not None:
            line, column = _at(open_el, "name")
            self._error(
                "TDC245",
                '"name" on a nested <switch> is not supported — only an env-level <switch> '
                "becomes a column",
                "A nested <switch> contributes its value to the <case> around it. Nothing can "
                "interpolate it, so a name would name nothing. Move it to <env> if you want "
                "${{Name}}.",
                line,
                column,
            )
        on = attrs.get("on")
        if on is None or not trim(on):
            self._error(
                "TDC133",
                '<switch> is missing a required "on" attribute',
                'Name the subject sequence to look up, e.g. <switch name="Currency" on="Country">.',
                _line(open_el),
                _column(open_el),
            )
        elif not self._known(on):
            line, column = _at(open_el, "on")
            # A dot with a KNOWN root is a field mistake. Reported as an unknown sequence it sent
            # the reader off to check a name that is declared right above.
            dot = on.find(".")
            root = on if dot < 0 else on[:dot]
            field_mistake = dot >= 0 and self._known(root)
            # Against `declared_names`, not the local scope: a compound's FIELDS are registered
            # there, and filtering by the switch's own scope threw them all away, so a real field
            # mistake was told the subject "has no fields".
            fields = [
                n[len(root) + 1 :]
                for n in self.declared_fields
                if n.startswith(f"{root}.") and n in self.declared_names
            ]
            if field_mistake:
                near = closest_match(on[dot + 1 :], fields)
                self._error(
                    "TDC134",
                    f'<switch on="{on}"> refers to "{on[dot + 1 :]}", which is not a field of '
                    f'"{root}"',
                    f'"{root}" has no fields — switch on it directly, or on a sequence that has '
                    "some."
                    if not fields
                    else f'Fields of "{root}": {", ".join(fields)}.',
                    line,
                    column,
                    _did_you_mean(f"{root}.{near}" if near else ""),
                )
            else:
                self._error(
                    "TDC134",
                    f'<switch on="{on}"> refers to an unknown sequence',
                    "The `on` subject must be a sequence declared earlier in the same <env>.",
                    line,
                    column,
                    _did_you_mean(closest_match(on, [*self.declared_names, *_ROW_BUILTIN_ORDER])),
                )

        # The values the subject produces, where the config says outright — a key outside them
        # is a branch no row takes.
        subject = self.finite_values.get(on) if on else None

        # Every child where it stands, as the reference walks them. An entry is a <map> row or a
        # <case>; a <default> is the fallback, not an entry, so a switch holding nothing else
        # looks nothing up. The walk used to look at open/close children only, so an invented tag
        # written self-closing passed while <bogus></bogus> was caught.
        entries = 0
        for child in _elements(open_el):
            map_el = child.mapElement()
            if map_el is not None:
                entries += self._check_map_rows(map_el, subject)
                continue
            if child.dataElement() is not None:
                continue
            inner = child.openCloseElement()
            if inner is not None and inner.name.text == "case":
                case_attrs = _attrs(inner.attr())
                # An empty key matches nothing: a row whose subject is blank goes to <default>.
                if trim(case_attrs.get("is", "")):
                    self._check_case_keys_reachable(inner, case_attrs["is"], subject)
                else:
                    self._error(
                        "TDC137",
                        '<case> inside <switch> is missing a required "is" attribute',
                        'Give the match key(s): <case is="US"> or multi-key <case is="US|CA|MX">.',
                        _line(inner),
                        _column(inner),
                    )
                self._check_case_condition(inner, in_switch=True)
                self._check_case_body(inner)
                entries += 1
            elif inner is not None and inner.name.text == "default":
                self._check_case_body(inner)
            else:
                node = inner if inner is not None else child.selfClosingElement()
                if node is None:
                    continue
                name = node.name.text
                offered = sorted(SWITCH_CHILDREN)
                self._error(
                    "TDC124",
                    f'unknown child of <switch>: "<{name}>"',
                    f"Allowed inside <switch>: {_candidates(offered)}.",
                    _line(node),
                    _column(node),
                    _did_you_mean(f"<{near}>" if (near := closest_match(name, offered)) else ""),
                )
        if entries == 0:
            self._error(
                "TDC135",
                "<switch> has no entries",
                'Add a <map>KEY:VALUE, …</map> table and/or <case is="…">…</case> entries.',
                _line(open_el),
                _column(open_el),
            )

    def _check_gens_in(
        self,
        element,
        shape: str | None = None,
        parent: str = "sequence",
        owner: str | None = None,
    ) -> None:
        """Into a sequence body, so a ``<gen>`` inside a ``<distinct>`` is checked too.

        ``shape`` is what the enclosing ``<sequence>`` is — see ``_sequence_shape``. It decides
        the gen's PLACE, which is what the placement rules (TDC295, TDC268) read. A ``<gen>`` in a
        ``<case>`` is not reached from here: the case body judges it where it stands.

        ``owner`` is the sequence's name, when it has one: a field is declared as ``Owner.field``
        once the whole body is judged, because the fields of a record are built together.
        """
        # `<gen …></gen>` is the same generator as `<gen …/>`: walked into as if it were a
        # container, it was never checked as a generator at all.
        gen = _gen_element(element)
        if gen is not None:
            duplicate = self.duplicate_fields.get(id(gen))
            if duplicate is not None:
                line, column = _at(gen, "name")
                self._error(
                    "TDC111",
                    f'duplicate field name "{duplicate[0]}" inside compound '
                    f'<sequence name="{duplicate[1]}">',
                    'Each <gen name="…"> within a compound sequence must have a unique name.',
                    line,
                    column,
                )
                return
            attrs = _attrs(gen.attr())
            place = _gen_place(shape, attrs)
            self._check_gen(gen, place)
            field = attrs.get("name")
            if place == "field" and owner is not None and field is not None and trim(field):
                self.fields_read.append(f"{owner}.{field}")
            return
        open_el = element.openCloseElement()
        # Only into a <distinct>, which holds generators where they stand — a tag that does not
        # belong there is reported as such, and the generators inside it are not judged on top,
        # as the reference walks them.
        if parent == "sequence" and open_el is not None and open_el.name.text == "distinct":
            for inner in _elements(open_el):
                self._check_gens_in(inner, shape, "distinct", owner)

    # ── gen ─────────────────────────────────────────────────────────────────────────────────

    def _check_gen(self, gen, place: str = "sequence") -> None:
        # The paired form has a body, and everything but <data> in it was ignored.
        if isinstance(gen, TDCParser.OpenCloseElementContext):
            self._check_children(gen.content(), "gen", GEN_CHILDREN, placement=False)
        attrs = _attrs(gen.attr())
        type_ = attrs.get("type")
        if trim(attrs.get("row") or ""):
            self.row_link_gens.append(row_links.Member(self.walked_pool, gen, attrs))

        # First, as in the reference: `repeat` and its companions apply to every type, and a
        # repeat= that cannot be read is said even where the value is refused for another reason.
        self._check_repeat(gen, attrs, type_)
        self._check_weight(gen, attrs, type_)
        self._check_mask(gen, attrs)
        self._check_missing_when(gen, attrs)
        # Where the reference checks them: before the type, so an anomaly with nothing to perturb
        # is reported before the flag that records it.
        self._check_imperfections(gen, attrs, type_)
        self._check_pool_ref_place(gen, attrs, type_, place)
        if type_ is None or not trim(type_):
            # On the tag, as the reference points it: there is no type= to point at.
            line, column = _line(gen), _column(gen)
            self._error(
                "TDC040",
                '<gen> is missing a required "type" attribute',
                "Allowed types: text, file, template, number, regex, advanced_regex, … (11 more).",
                line,
                column,
            )
        elif type_ not in GEN_TYPES:
            line, column = _at(gen, "type")
            self._error(
                "TDC041",
                f'unknown gen type "{type_}"',
                f"Allowed types: {_candidates(list(GEN_TYPE_ORDER))}.",
                line,
                column,
                _did_you_mean(closest_match(type_, GEN_TYPE_ORDER)),
            )
            # Nothing past the type is judged: every later check is a question about a
            # generator, and there is none here — its if= included, as in the reference.
            return
        # The output modifiers any type takes, then the flag, then what a walk of the values
        # asks of them — all before the per-type checks, in the reference's order.
        self._check_case_and_order(gen, attrs)
        self._check_anomaly_flag(gen, attrs, place)
        if place == "case":
            self._check_case_gen_if(gen)
        self._check_sequential_repeat(gen, attrs)

        # Before the per-type checks, and INSTEAD of them when it fires: a value holding ${{…}}
        # is not the value its generator will try to parse, so letting the generator also
        # complain would put a wrong explanation beside the right one.
        if self._check_attr_interpolation(gen, attrs, type_):
            return

        # First of the per-type checks, as in the reference: where the generator stands, then
        # what it lacks, then what it reads.
        self._check_derived_place(gen, attrs, type_, place)
        self._check_required_value(gen, attrs, type_)
        self._check_number(gen, attrs, type_)
        self._check_regexes(gen, attrs, type_)
        self._check_symbol(gen, attrs, type_)
        self._check_date(gen, attrs, type_)
        self._check_timeseries(gen, attrs, type_)

        # Every attribute's NAME was judged in the document-wide pass; a pack's own parameters
        # need the registry in hand and the address the gen names, so they are judged here.
        path = trim(attrs.get("value") or "")
        if type_ == "template" and path not in BUILTIN_TEMPLATE_PARAMS:
            self._check_pack_params(gen, attrs, path)

        # How the file is READ was judged with its required attributes, before this: a reader
        # whose `read=` is misspelled should be told that first, not sent to look at the path.
        self._check_source(gen, attrs, type_)
        self._check_http(gen, attrs, type_)
        self._check_running(gen, attrs, type_)
        self._check_stat(gen, attrs, type_)
        self._check_formula(gen, attrs, type_, place)
        self._check_prev_in_pool(gen, attrs, type_, place)
        self._check_counter(gen, attrs, type_)
        self._check_date_templates(gen, attrs, type_)

        self._check_gen_conditions(gen, attrs)

    def _check_pool_ref_place(
        self, gen, attrs: dict[str, str], type_: str | None, place: str
    ) -> None:
        """``<gen type="pool">`` anywhere but as the whole value of a ``<sequence>``.

        After the attributes every type takes and before the type itself, where the reference
        asks it. The `if=` condition itself is judged LAST (`_check_gen_conditions`).
        """
        if type_ != "pool" or place == "sequence":
            return
        if attrs.get("if") is not None:
            where = _at_attrs(gen.attr(), "if", *_at(gen, "if"))
            # A pool reference publishes a whole MEMBER, and a `<gen>` carrying `if` becomes a
            # conditional branch the pool resolver does not recognise — so no `Ref.field` column
            # was registered and `${{Ref.name}}` reached the output as its own literal text, on
            # every row including the ones the condition selected.
            self._error(
                "TDC268",
                'if= is not supported on <gen type="pool">: the reference publishes a whole '
                "MEMBER, and a conditional one would register no fields at all",
                'To leave some rows without a member, use parent="\u2026" \u2014 it masks the '
                "reference the same way it masks any other sequence, and the fields come out "
                "empty on the rows it excludes.",
                where[0],
                where[1],
            )
            return
        # Every other place a `<gen>` can stand has the same hole: the fallback after the if=
        # branches and a part of a composed sequence printed the marker too, and inside a
        # `<case>` or as a field the run stopped after a clean `check`.
        line, column = _at(gen, "type")
        self._error(
            "TDC268",
            '<gen type="pool"> publishes a whole MEMBER as Ref.field columns, so it cannot '
            + _PLACE_WHERE[place],
            'Draw the member in a <sequence> of its own \u2014 <sequence name="Doc"><gen '
            'type="pool" value="Doctors"/></sequence> \u2014 and read its fields where they '
            "are needed: ${{Doc.name}}.",
            line,
            column,
        )

    def _check_gen_conditions(self, gen, attrs: dict[str, str]) -> None:
        """``if=`` and ``missing_when=``: judged after the gen's own attributes, as the reference
        judges them — syntax now, names in the deferred pass.

        A conditional gen carries ``if`` as its branch condition, and a plain one may have one
        too. An expression here is an expression like any other: left unchecked, a branch that
        can never be taken looks exactly like a branch nobody happened to hit.
        """
        condition = attrs.get("if")
        if condition is not None:
            where = _at_attrs(gen.attr(), "if", *_at(gen, "if"))
            self._check_if_expression(condition, where[0], where[1])
            self._defer_build_condition(condition, where[0], where[1], "if")
        # Refused or not by `_check_missing_when`, the condition is still a condition: its syntax
        # and its names are checked as anywhere else.
        when = trim(attrs.get("missing_when") or "")
        if when:
            where = _at_attrs(gen.attr(), "missing_when", *_at(gen, "missing_when"))
            self._check_if_expression(when, where[0], where[1])
            # `_value` is the value being hidden — a name the language provides, like `_count`.
            self._defer_build_condition(when, where[0], where[1], "missing_when", extra={"_value"})

    def _check_anomaly_flag(self, gen, attrs: dict[str, str], place: str) -> None:
        """``anomaly_flag="NAME"``: a ground-truth column, minted only where it can be.

        Inside a ``<case>`` it is TDC246's (``_check_case_gen_flag``). One level out the shape is
        the same: a sequence mints the column only where the flagged gen IS its value — a name=
        turns the gen into a FIELD and a second part makes it one piece of a joined string, and in
        both the engine minted nothing while `check` called the config valid. The anomaly still
        fired, so the only thing missing was the record of WHICH rows, and ${{NAME}} reached the
        output as its own literal text. Anywhere else it needs a name, and an anomaly to record.
        """
        flag = attrs.get("anomaly_flag")
        if flag is None:
            return
        if place == "case":
            self._check_case_gen_flag(gen)
            return
        # Declared even when refused below, and whether or not the sequence has a name of its
        # own, so `${{NAME}}` does not raise TDC193 on top of the real error.
        if trim(flag):
            self._declare(trim(flag))
        line, column = _at(gen, "anomaly_flag")
        if place in ("part", "field"):
            self._error(
                "TDC283",
                f'anomaly_flag="{trim(flag)}" is not read on a <gen> that is one part of '
                "its <sequence>",
                "The flag records which ROWS were made outliers, and a sequence built from "
                "several parts has no row-level column to put it in. Move this <gen> into a "
                "<sequence> of its own \u2014 that also gives you the value as its own "
                "column.",
                line,
                column,
            )
        elif not trim(flag):
            self._error(
                "TDC193",
                'anomaly_flag must name the ground-truth column, e.g. anomaly_flag="IsOutlier"',
                "",
                line,
                column,
            )
        elif not trim(attrs.get("anomaly") or ""):
            self._error(
                "TDC193",
                f'anomaly_flag="{trim(flag)}" has no "anomaly" on the same <gen> \u2014 '
                "nothing to flag",
                'Add anomaly="p" (a probability 0..1) to inject outliers, or remove anomaly_flag.',
                line,
                column,
            )

    def _check_attr_interpolation(self, gen, attrs: dict[str, str], type_: str | None) -> bool:
        """``${{Name}}`` written into an attribute that does not read it.

        Interpolation reaches exactly two places: the TEXT inside a ``<line>``'s ``<data>``, and
        ``<gen type="template" value=>``, where a path may be finished by another column.
        Everywhere else the braces are eight literal characters — and the generator that
        receives them complains about whatever it happens to be parsing, which is true and tells
        the reader nothing: an invalid number range, an invalid date, a bad quantifier, an unknown
        alphabet — and ``type="text"`` said nothing at all and emitted the braces. Five messages
        and one silence for one mistake, and none of them naming it.

        The check is deliberately blind to WHICH attribute: a list of "attributes that do not
        interpolate" would be every attribute but one, and would have to be kept in step with
        every generator added later.
        """
        found = False
        for name, raw in attrs.items():
            if "${{" not in (raw or ""):
                continue
            # The one place it works: a pack path finished by another column, which is the
            # documented idiom for linked pairs.
            if name == "value" and type_ == "template":
                continue
            line, column = _at(gen, name)
            self._error(
                "TDC263",
                f"${{{{…}}}} in {name}= is not expanded — the braces are literal text here",
                "Interpolation reaches the text inside the <data> of a <line>, a <case> or a "
                '<default>, and <gen type="template" value=>. To make one column depend on '
                "another, read it in an if= condition, or build the value in a <compute> sequence.",
                line,
                column,
            )
            found = True
        return found

    def _check_http(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """The ``http`` generator: everything knowable before the run.

        A missing endpoint, an address that is not a URL, an ``in=`` naming nothing. The transport
        failures — the service down, slow or wrong — cannot be known until the run and are reported
        then; these can, and a run that calls a service is the most expensive kind to discover a
        typo in.
        """
        if type_ != "http":
            return
        src = attrs.get("src")
        line, column = _at(gen, "src")
        if src is None or not trim(src):
            self._error(
                "TDC065",
                '<gen type="http"> requires a "src" attribute',
                'Point it at the service, e.g. src="http://127.0.0.1:5566/gen".',
                line,
                column,
            )
        elif not _is_http_url(trim(src)):
            self._error(
                "TDC066",
                f'invalid http src "{trim(src)}" — must be an http:// or https:// URL',
                'e.g. src="http://127.0.0.1:5566/gen" or src="https://svc.example.com/gen".',
                line,
                column,
            )
        else:
            # The path is signed, so it must reach the service exactly as TDC signed it — and a
            # `.` or `..` segment does not: some HTTP clients resolve it on the way, others send
            # it as written. See generators/http_target.py.
            dot = dot_segment_of(trim(src))
            if dot is not None:
                self._error(
                    "TDC066",
                    f'invalid http src "{trim(src)}" — the path has a "{dot}" segment',
                    'Write the path the service sees: "http://host/a/../b" is "http://host/b". '
                    "The path is signed exactly as written, so it cannot be left to the HTTP "
                    "client to resolve.",
                    line,
                    column,
                )

        in_name = attrs.get("in")
        if in_name is not None and trim(in_name) not in self.declared_names:
            line, column = _at(gen, "in")
            self._error(
                "TDC067",
                f'in="{trim(in_name)}" does not name a sequence declared before this one',
                "The value sent per row comes from an earlier <sequence>; declare it above.",
                line,
                column,
            )

        on_error = attrs.get("on_error")
        if on_error is not None and on_error not in ("fail", "empty"):
            line, column = _at(gen, "on_error")
            self._error(
                "TDC068",
                f'invalid on_error "{on_error}" — expected "fail" or "empty"',
                "fail (default) stops the run; empty blanks the cell and continues.",
                line,
                column,
            )

        timeout = attrs.get("timeout")
        if timeout is not None and not _positive_seconds(timeout):
            line, column = _at(gen, "timeout")
            self._error(
                "TDC069",
                f'invalid timeout "{trim(timeout)}" — expected a positive number of seconds',
                'timeout="30" waits thirty seconds for one answer. Omit it for the default of 30.',
                line,
                column,
            )

        # batch / parallel — how the column is cut into requests, and how many may be on the
        # wire at once. Whole numbers above zero: a batch of 2.5 rows or of none is a config
        # asking for something no request can be.
        for name, hint in (
            (
                "batch",
                'batch="10000" sends ten thousand rows per request. '
                "Omit it for the default of 10000.",
            ),
            (
                "parallel",
                'parallel="4" lets four requests be on the wire at once. '
                "Omit it for one at a time.",
            ),
        ):
            raw_count = attrs.get(name)
            if raw_count is None:
                continue
            text = trim(raw_count)
            if re.fullmatch(r"[0-9]+", text) is None or not 0 < int(text) <= _MAX_SAFE_INTEGER:
                line, column = _at(gen, name)
                self._error(
                    "TDC313",
                    f'invalid {name} "{text}" — expected a whole number above zero',
                    hint,
                    line,
                    column,
                )

        # secret — the key a request is signed with. Three spellings, and only the literal is
        # worth saying anything about: a config travels into version control, and the secret would
        # travel with it. A warning rather than an error, because a service on 127.0.0.1 for an
        # afternoon is a real use and refusing it would only teach people to write it somewhere
        # worse.
        secret = attrs.get("secret")
        if secret is not None:
            raw = trim(secret)
            line, column = _at(gen, "secret")
            if not raw:
                self._error(
                    "TDC284",
                    'secret="" has no key to sign with',
                    'Name where the key lives: secret="env:TDC_HTTP_SECRET" or '
                    'secret="file:~/.tdc/service.key". Remove the attribute to send the request '
                    "unsigned.",
                    line,
                    column,
                )
            elif not raw.startswith("env:") and not raw.startswith("file:"):
                self._warn(
                    "TDC284",
                    "secret= is written into the config, so it travels wherever the config does",
                    "A config goes into version control and the key goes with it. "
                    'secret="env:TDC_HTTP_SECRET" reads it from the environment, '
                    'secret="file:~/.tdc/service.key" from a file the repository does not hold.',
                    line,
                    column,
                )

    def _check_mask(self, gen, attrs: dict[str, str]) -> None:
        """A ``mask=`` that does not parse. Caught here rather than on the first row."""
        mask = attrs.get("mask")
        if mask is None:
            return
        try:
            mask_lib.parse(mask)
        except ValueError as e:
            line, column = _at(gen, "mask")
            self._error(
                "TDC199",
                str(e),
                'Indices are 0-based; ranges use "..", e.g. mask="x[0..3]" or mask="w[-1], w[0]".',
                line,
                column,
            )

    def _check_fit(self, gen, attrs: dict[str, str]) -> None:
        """``fit="low..high"`` — where a drawing read from a FILE lands on the value axis.

        A file carries a shape and nothing else, so its own lowest and highest point are the only
        two things that can be measured; ``fit=`` says what they become. Typed points already
        carry a board, so the two spellings cannot both be right about the same drawing.
        """
        raw = trim(attrs.get("fit") or "")
        if not raw:
            return

        line, column = _at(gen, "fit")
        drawn = [name for name in ("points", "upper", "lower") if trim(attrs.get(name) or "")]
        if drawn:
            listed = " and ".join(f"{name}=" for name in drawn)
            self._error(
                "TDC300",
                f"fit= is not read beside {listed} — those points already carry a board",
                "A typed point is a percentage of the 0..100 board, so 80 already means 80% of "
                "y_range and there is nothing left for fit= to place. fit= is for a drawing read "
                "from src=, whose numbers are in some other tool's units. Drop one of the two.",
                line,
                column,
            )
            return

        parts = raw.split("..")
        values = [numbers.plain_number(part) for part in parts] if len(parts) == 2 else []
        if len(parts) != 2 or any(v != v or v in (float("inf"), float("-inf")) for v in values):
            self._error(
                "TDC300",
                f'fit="{raw}" is not a band',
                'Write fit="low..high" with two numbers — the values the drawing\'s lowest and '
                "highest point become. Omit it entirely to have the drawing fill y_range.",
                line,
                column,
            )
            return
        if values[0] > values[1]:
            self._error(
                "TDC300",
                f'fit="{raw}" counts down — the low bound is above the high one',
                "Write the smaller number first. Turning the drawing upside down is a different "
                "request, and it is not what this attribute does.",
                line,
                column,
            )
            return
        y_range = trim(attrs.get("y_range") or "")
        ends = [numbers.plain_number(part) for part in y_range.split("..")]
        if len(ends) != 2 or not all(math.isfinite(end) for end in ends):
            return  # y_range's own fault
        if values[0] >= min(ends) and values[1] <= max(ends):
            return
        self._error(
            "TDC300",
            f'fit="{raw}" goes outside y_range="{y_range}"',
            "fit= places the drawing on the value axis, and y_range= is that axis: nothing "
            "leaves it. Keep both ends of fit= inside y_range, or widen y_range.",
            line,
            column,
        )

    def _check_one_drawing(self, gen, attrs: dict[str, str]) -> None:
        """Two drawings on one gen.

        ``upper=``/``lower=`` was read before ``points=``, and ``points=`` before ``src=``, so the
        second one was drawn, exported, typed in — and left out without a word.
        """

        def given(name: str) -> bool:
            return bool(trim(attrs.get(name) or ""))

        drawings = ["points="] if given("points") else []
        edges = "/".join(f"{name}=" for name in ("upper", "lower") if given(name))
        if edges:
            drawings.append(edges)
        if given("src"):
            drawings.append("src=")
        if len(drawings) < 2:
            return
        listed = f"{', '.join(drawings[:-1])} and {drawings[-1]}"
        self._error(
            "TDC244",
            f'<gen type="pattern"> carries {listed} — a pattern reads one drawing',
            "Keep one: points= for a line, upper= with an optional lower= for a band, or src= for "
            "a drawing in a file.",
            _line(gen),
            _column(gen),
        )

    def _refused_drawing(self, gen, name: str, error: Exception) -> None:
        """What the generator said about one drawing attribute, said by ``check`` in its words."""
        line, column = _at(gen, name)
        self._error(
            "TDC285",
            str(error),
            "Every drawing attribute is checked before the run, so `check` and the run agree.",
            line,
            column,
        )

    def _check_source(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """A ``src=`` that names a file nobody can read.

        Checked before the run rather than during it: a missing file discovered on row one of a
        million-row job has already cost whatever the job cost.
        """
        if type_ not in ("file", "pattern"):
            return

        before = len(self.diagnostics)
        if type_ == "pattern":
            self._check_fit(gen, attrs)
            self._check_one_drawing(gen, attrs)

        # `y_range=` is the value axis a drawing is brought into, and a drawing has no scale of
        # its own. The generator refuses without it, but a refusal at run time is not enough: a
        # config that passes `check` and then dies is the exact defect this validator closes.
        if type_ == "pattern" and not trim(attrs.get("y_range") or ""):
            self._error(
                "TDC293",
                '<gen type="pattern"> needs y_range — a drawing has no scale of its own',
                'y_range="min..max" is the value axis the picture is brought into: its floor is '
                "the minimum, its top is the maximum, and nothing leaves the range. Without it "
                "the drawing would be measured against its own ink, so a flat line halfway up "
                'would come out at the floor. Write y_range="0..100" for a percentage canvas, '
                "or the units you actually mean.",
                _line(gen),
                _column(gen),
            )

        # `src=` is one of three ways to hand a drawing a shape, so its absence is only a mistake
        # when the other two are absent too — the drawing equivalent of a regex with no pattern,
        # which TDC095 and TDC128 have always caught before the run.
        if type_ == "pattern" and not any(
            trim(attrs.get(key) or "") for key in ("points", "src", "upper")
        ):
            self._error(
                "TDC244",
                '<gen type="pattern"> has nothing to draw from',
                'Give it a shape: points="0,0 1,5 2,3", src="curve.svg" (or a PNG), or '
                'upper="…" with an optional lower="…" for a band.',
                _line(gen),
                _column(gen),
            )
            return

        # The drawing attributes whose value is a fixed word, a number or a list of points. They
        # used to be read only by the generator, so `check` called mode="banana" valid and the run
        # then refused it with a bare sentence and no code. The GENERATOR's own parsers are called
        # here rather than their rules repeated: a second copy is a second thing to keep in step,
        # and drifting apart is exactly the failure being closed.
        if type_ == "pattern":
            for name, parse in (
                # The three that carry a DRAWING, read by the same code the run uses: a `;`
                # that becomes one curve instead of two, and points with no width, both used
                # to pass `check` and die in the run.
                (
                    "points",
                    lambda: curve.build(curve.parse_points(attrs.get("points") or ""), None, 0),
                ),
                (
                    "upper",
                    lambda: curve.build(curve.parse_points(attrs.get("upper") or ""), None, 0),
                ),
                (
                    "lower",
                    lambda: curve.build(curve.parse_points(attrs.get("lower") or ""), None, 0),
                ),
                ("mode", lambda: curve.parse_mode(attrs.get("mode"))),
                ("interp", lambda: curve.parse_interp(attrs.get("interp"))),
                ("spread", lambda: _spread_for_mode(attrs)),
                ("ink_threshold", lambda: pattern_gen.parse_ink_threshold(attrs)),
                ("decimals", lambda: curve.parse_decimals(attrs)),
                ("y_range", lambda: curve.parse_y_range(attrs.get("y_range"))),
            ):
                # A blank y_range is TDC293: the axis is missing, not misspelt.
                if attrs.get(name) is None or (name == "y_range" and not trim(attrs[name])):
                    continue
                try:
                    parse()
                except ValueError as e:
                    self._refused_drawing(gen, name, e)

        # Read only where the file is, so on a plain list `header="maybe"` stopped the run alone.
        header_known = type_ != "file" or self._check_boolean_attr(
            gen.attr(), "header", file_gen.is_header_word
        )

        src = attrs.get("src")
        if src is None or not trim(src):
            return
        line, column = _at(gen, "src")
        try:
            path = file_gen.resolve(trim(src), self.base_dir, self._roots())
        except ValueError:
            # A source that cannot even be resolved — an "@data/" with no data folder configured —
            # is reported here rather than raised, so the run collects every problem at once. It
            # has no candidate path to name, and the hint says so.
            path = None
        if path is None or not path.is_file():
            self._error(
                "TDC061",
                f'cannot read file "{src}"',
                file_gen.format_attempts(
                    file_gen.attempts(trim(src), self.base_dir, self._roots())
                ),
                line,
                column,
            )
            return
        if type_ == "pattern":
            # Read it as the run will, once nothing else is wrong with the gen: a picture with no
            # ink and an interlaced PNG are refused only by looking inside.
            if len(self.diagnostics) == before:
                try:
                    pattern_gen.of(attrs, self.base_dir, self._roots())
                except (ValueError, OSError) as e:
                    self._refused_drawing(gen, "src", e)
            return
        if attrs.get("column") is None or not header_known:
            return
        # A column that names nothing in the file: caught by loading it, which is the only way to
        # know, and cheap next to discovering it a million rows in.
        try:
            file_gen.load(attrs, self.base_dir, self._roots())
        except (ValueError, OSError) as e:
            line, column = _at(gen, "column")
            self._error(
                "TDC062",
                str(e),
                'For CSV files, use a header name like column="email" or a 1-based index like '
                'column="2".',
                line,
                column,
            )

    def _check_gen_attributes(self, gen) -> None:
        """Every attribute is spelled right AND read by this generator.

        An ignored attribute is a request the config made and silently did not get, which is
        indistinguishable from a typo — and the data comes out looking fine either way, which is
        what makes it worth stopping for. All errors, matching the reference.
        """
        attrs = _attrs(gen.attr())
        type_ = attrs.get("type")
        if type_ == "template":
            self._check_builtin_template_attrs(gen, attrs)
            # A pack's parameters are open-ended, so the "is this a known name" half cannot run
            # here — but which type reads `order=` does not depend on the pack, and that half is
            # why `order=` and `parent=` sat on a template generator doing nothing.
            for name in attrs:
                if f"gen:{name}" in _MISPLACED:
                    self._ignored(gen, name, _MISPLACED[f"gen:{name}"])
                    continue
                # A name the pack may claim is the pack's business, and the pack-parameter
                # check judges it with the registry in hand. The line is drawn by what the
                # ENGINE reads before the pack runs — everything else is handed to the pack as
                # an override. Getting this wrong refused `base=` on the 39 packs that declare
                # a `<sequence name="base">`, the whole check-digit family, on configs the
                # engine would have run correctly.
                if name not in pack_body.ENGINE_ATTRIBUTES:
                    continue
                owners = ATTRIBUTE_OWNERS.get(name)
                if owners is not None and "template" not in owners:
                    belongs = _candidates([f'type="{t}"' for t in sorted(owners)])
                    self._ignored(
                        gen,
                        name,
                        f'"{name}" belongs to {belongs} — a type="template" generator ignores it.',
                    )
                    continue
                self._say_unread(gen, name, type_, attrs)
            return

        has_distribution = bool(trim(attrs.get("distribution") or ""))
        order = trim(attrs.get("order") or "")
        # A misspelled attribute, said below, may be the very one another waits for.
        misspelled = any(name not in GEN_ATTRS for name in attrs)
        for name in attrs:
            if name not in GEN_ATTRS:
                self._ignored(gen, name, _MISPLACED.get(f"gen:{name}", _UNKNOWN_GEN_ATTR))
                continue
            # A distribution parameter with no distribution asked for shapes nothing.
            if name in DISTRIBUTION_PARAMS and not has_distribution:
                self._ignored(
                    gen,
                    name,
                    f'"{name}" is a parameter of a named distribution — add distribution="…" '
                    "for it to mean anything. To bound a plain number, put the range in "
                    'value="10..20".',
                )
                continue
            # `cycle` says what happens when a WALK runs out. Without a walk there is nothing
            # to run out of: the generator draws, and a draw never ends.
            if name == "cycle" and order != "sequential":
                self._ignored(
                    gen,
                    name,
                    'cycle= says what happens when order="sequential" reaches the end of its '
                    'source. Without order="sequential" the generator draws, and a draw never '
                    "runs out.",
                )
                continue
            # A date measured from another column is the fourth member of the derived
            # family, and it was the one nobody added. `running`, `stat` and `formula` are
            # keyed by TYPE below, which a date offset cannot be: it is `type="date"` plus
            # `of=`, and a plain `type="date"` reads every one of these correctly. So it is
            # keyed on `of=` instead.
            #
            # Measured over six rows, each byte-identical to the plain run: mask=, case=,
            # missing=, missing_as=, anomaly= with its factor, repeat= and percent= all did
            # nothing while `check` called the config valid.
            if type_ == "date" and trim(attrs.get("of") or "") and name in OFFSET_WRAPPERS_NOT_READ:
                self._ignored(
                    gen,
                    name,
                    _repeat_note(type_, attrs.get("value"), True)
                    if name == "repeat"
                    else "a date measured from another column with of= is built in declaration "
                    "order, before the formatting layer runs — the same place a running "
                    "total is built. Apply it where the value is printed instead: "
                    "${{Later|mask:x}}, ${{Later|upper}}.",
                )
                continue
            # A wrapper the type never puts its value through. Separate from the ownership
            # table because the name IS a general wrapper — it works on almost every type,
            # and these two resolve before the layer that applies it.
            if type_ is not None and name in WRAPPERS_NOT_READ.get(type_, frozenset()):
                # A pool reference is the odd one here: it hands the row a whole MEMBER,
                # not a number. The note said "its number" because the sentence was written
                # for `running` and `stat` and then templated over the type name.
                held = "the member it drew" if type_ == "pool" else "its number"
                self._ignored(
                    gen,
                    name,
                    _repeat_note(type_, attrs.get("value"), False)
                    if name == "repeat"
                    else f'a type="{type_}" generator publishes {held} as it stands — the '
                    "formatting layer does not run for it. Apply it where the value is "
                    "printed instead: ${{Total|mask:x}}, ${{Total|upper}}.",
                )
                continue
            owners = ATTRIBUTE_OWNERS.get(name)
            if owners is not None and type_ is not None and type_ not in owners:
                belongs = _candidates([f'type="{t}"' for t in sorted(owners)])
                self._ignored(
                    gen,
                    name,
                    f'"{name}" belongs to {belongs} — a type="{type_}" generator ignores it.',
                )
                continue
            if not misspelled:
                self._say_unread(gen, name, type_, attrs)

    def _say_unread(self, gen, name: str, type_: str | None, attrs: dict[str, str]) -> None:
        """Report ``name`` when nobody reads it beside the attributes this ``<gen>`` has."""
        said = companions.unread(name, type_, attrs)
        if said is not None:
            self._error("TDC015", *said, *_at(gen, name))

    def _check_builtin_template_attrs(self, gen, attrs: dict[str, str]) -> None:
        """The two pack-less template paths, against their own closed parameter sets.

        A pack declares its own parameters and is judged with the registry in hand (see
        ``_check_pack_params``); these two are backed by no pack, so nothing else checks them.
        A path that is neither is not judged here at all: guessing without the registry is how
        false errors get invented.
        """
        path = attrs.get("value")
        params = BUILTIN_TEMPLATE_PARAMS.get(path) if path is not None else None
        if params is None:
            return
        allowed = (*params, *_TEMPLATE_WRAPPERS)
        for name in attrs:
            if name in allowed:
                continue
            self._ignored(
                gen,
                name,
                f'Parameters of "{path}": {_candidates(sorted(params))}.',
                allowed,
            )

    def _template_paths(self) -> tuple[list[str], frozenset[str]]:
        """Every pack address, and every path some locale or country ships — built once a run.

        The second is what makes a path KNOWN: ``person.lastName`` is real because ``en`` (and
        others) ship it, whichever locale this run resolves it against.
        """
        if self.template_paths is None:
            addresses = list(self.packs.addresses()) if self.packs is not None else []
            soft = {a[a.find(".") + 1 :] for a in addresses if a.find(".") > 0}
            self.template_paths = (
                addresses,
                frozenset({*template_paths.CANONICAL, *addresses, *soft}),
            )
        return self.template_paths

    def _check_template_path(
        self, address: str, value: str, locale: str, line: int, column: int
    ) -> None:
        """A template path that names nothing (TDC071), or nothing for THIS locale (TDC217).

        Two different mistakes. A path no pack ships is a typo, and the paths beside it in the
        same namespace are what a reader needs — a country pack names its own subdivisions, so
        the leaf guessed (``province``) is often ``state`` or ``region`` there. A path that is
        real but not shipped by this locale reads as a typo and is not one: the DATA is missing,
        and the locales that do ship it are the answer.
        """
        addresses, known = self._template_paths()
        if address not in known:
            namespace = address[: address.rfind(".") + 1] if address.rfind(".") > 0 else ""
            # In the reference's order: the canonical shapes, then every address and its
            # locale-free path, each once.
            candidates = list(
                dict.fromkeys(
                    [
                        *template_paths.CANONICAL,
                        *(
                            p
                            for a in addresses
                            for p in ((a, a[a.find(".") + 1 :]) if a.find(".") > 0 else (a,))
                        ),
                    ]
                )
            )
            siblings = (
                sorted(c for c in candidates if c != address and c.startswith(namespace))
                if namespace
                else []
            )
            # The namespace first when it exists: across every pack the nearest string to
            # `usa.geo.province` is `cuba.geo.province` — a real path, in the wrong country.
            near = closest_match(address, siblings if siblings else candidates)
            self._error(
                "TDC071",
                f'unknown template path "{value}"',
                f"Beside it: {_candidates(siblings)}."
                if siblings
                else f"Known paths: {_candidates(template_paths.CANONICAL)}.",
                line,
                column,
                _did_you_mean(near),
            )
            return
        # An absolute address carries its own locale or country; nothing to resolve.
        if address in addresses:
            return
        havers = _locales_having(self.packs, address)
        # A variant inherits from its base language at render time, so `check` accepts what the
        # run will actually serve.
        if not havers or any(step in havers for step in locale_steps(locale)):
            return
        self._error(
            "TDC217",
            f'template path "{value}" has no data for locale "{locale}"',
            f'It exists in: {_candidates(havers)}. Set local="…" on this <gen> or on <env>, or '
            "choose a path your locale ships.",
            line,
            column,
        )

    def _check_pack_params(self, gen, attrs: dict[str, str], path: str) -> bool:
        """Attributes on a template `<gen>` that the target pack CAN act on.

        A pack whose body declares `<sequence name="domain">` accepts `domain="…"` from
        the caller, and the engine replaces that sequence with the constant. So the
        attribute is neither a typo nor ignored — refusing it, as this used to, made a
        config that runs in the reference fail here.

        Returns False — leaving the ordinary check to run — when nothing is known about
        the pack: an unresolvable address, or no registry at all. Guessing there would
        produce exactly the false errors this must not create.
        """
        if self.packs is None or not path:
            return False
        # In the locale the pack is picked in: the <gen>'s own `local=`, or the run's.
        locale = attrs.get("local", self.locale)
        declared = self.packs.parameter_names(path, locale)
        if declared is None:
            return False

        self._judge_params(gen, attrs, path, declared, self.packs.parameter_widths(path, locale))
        return True

    def _check_dynamic_params(self, gen, attrs: dict[str, str], path: str) -> None:
        """The same for an address with a column in it, asked of every pack it can name."""
        # Asking a pack for its parameters opens its file, so only for an attribute that has to
        # be one.
        if self.packs is None or all(name in pack_body.ENGINE_ATTRIBUTES for name in attrs):
            return
        locale = attrs.get("local", self.locale)
        taken = dynamic_params.params_of(self.packs, path, locale, BUILTIN_TEMPLATE_PARAMS)
        if taken is not None:
            self._judge_params(gen, attrs, path, *taken)

    def _judge_params(
        self,
        gen,
        attrs: dict[str, str],
        path: str,
        declared: Sequence[str],
        widths: Mapping[str, int],
    ) -> None:
        for name, value in attrs.items():
            # What the ENGINE reads off any template <gen>, or refuses on all of them under a rule
            # of its own, is no parameter of the pack's. Everything else has to be one the pack
            # declares.
            if name in pack_body.ENGINE_ATTRIBUTES:
                continue
            if name in declared:
                # A parameter the pack DOES accept, pinned to a value of the wrong width.
                #
                # The packs that carry a check digit compute it over a fixed layout, so a
                # wrong-width value does not shift the layout — it breaks it. Measured on
                # ``usa.finance.aba_routing``, whose own ``prefix`` is 2 characters:
                # ``prefix="12345"`` aborted the run with ``<at>: index 8 is out of range``,
                # naming no file, line or code, and ``tail="678"`` said nothing at all and
                # wrote a six-digit number that is not a routing number. ``check`` passed on
                # both. Only reported where the width is a FACT read off the pack's own body.
                want = widths.get(name)
                if want is not None and len(value) != want:
                    line, column = _at(gen, name)
                    self._error(
                        "TDC276",
                        f'"{name}" is pinned to {len(value)} characters, and "{path}" builds '
                        f"its value around a {name}= of exactly {want}",
                        f"A pinned parameter replaces the pack's own value, and this pack has "
                        f"a fixed layout — a check digit is computed over the whole of it. Use "
                        f"a {name}= of {want} characters, or drop it and let the pack draw its "
                        "own.",
                        line,
                        column,
                    )
                continue
            line, column = _at(gen, name)
            if declared:
                hint = "Parameters of this generator: " + _candidates(list(declared)) + "."
            else:
                hint = (
                    "This generator takes no parameters — it produces a fixed shape. "
                    f'Value passed: "{value}".'
                )
            self._error(
                "TDC072",
                f'"{name}" is not a parameter of "{path}" — it would be ignored',
                hint,
                line,
                column,
                _did_you_mean(closest_match(name, list(declared))),
            )

    def _ignored(self, gen, name: str, why: str, candidates=GEN_ATTR_ORDER) -> None:
        line, column = _at(gen, name)
        # No near name when the attribute has a sentence of its OWN: `count=` is not a
        # misspelling of anything, and offering `case` beside an explanation of where count=
        # belongs is two answers to one question.
        near = "" if f"gen:{name}" in _MISPLACED else closest_match(name, candidates)
        self._error(
            "TDC015",
            f'<gen> has no "{name}" attribute',
            why,
            line,
            column,
            _did_you_mean(near if near != name else ""),
        )

    def _check_fixture_items(self, container, fixture_name: str) -> None:
        """The lines of a fixture, or of a ``<group>`` in one — the same rules at every depth."""
        self._check_fixture_data(container, fixture_name)
        self._check_children(
            container.content(),
            fixture_name,
            FIXTURE_CHILDREN | frozenset({"data"}),
            "TDC131",
            shown=FIXTURE_CHILDREN,
        )
        for child in _elements(container):
            item = child.openCloseElement()
            if item is not None and item.name.text == "group":
                self._check_fixture_items(item, fixture_name)
            elif item is not None and item.name.text == "line":
                # A generator does not run in a fixture — interpolation does. Accepted in silence,
                # one emitted a CONSTANT that looked like a drawn value.
                for inner in _elements(item):
                    node = inner.selfClosingElement() or inner.openCloseElement()
                    if node is None or node.name.text not in ("gen", "mix", "switch"):
                        continue
                    self._error(
                        "TDC131",
                        f"a <{node.name.text}> is not allowed inside <{fixture_name}> — fixtures "
                        "are literal text",
                        "Generators do not run in fixtures; this would emit a constant. Declare a "
                        "<sequence> in <env> if the value must vary, or write the text literally.",
                        _line(node),
                        _column(node),
                    )

    def _check_fixture_data(self, fixture, fixture_name: str) -> None:
        """`<data>` with no `<line>` around it, inside a fixture body."""
        content = fixture.content()
        if content is None:
            return
        for child in content.element() or []:
            data_el = child.dataElement()
            if data_el is None:
                continue
            self._error(
                "TDC131",
                f"<data> directly inside <{fixture_name}> renders nothing",
                f"A fixture body is made of <line>s. Wrap it: <{fixture_name}><line>"
                f"<data>…</data></line></{fixture_name}>.",
                _line(data_el),
                _column(data_el),
            )

    def _check_sequential_drops_percent(self, gen, attrs: dict[str, str]) -> None:
        """TDC271: ``percent=`` beside ``order="sequential"`` on a list — read by nothing.

        ``order="sequential"`` gives row r element ``r mod N`` — a rule about POSITION, which
        leaves no room for a rule about SHARE. The engine ignores the percent outright, and
        nothing told the user: percent="98,1,1" over a hundred rows came out 34/33/33 from a
        config ``check`` had called valid.
        """
        if trim(attrs.get("order") or "") != "sequential" or attrs.get("percent") is None:
            return
        line, column = _at(gen, "percent")
        self._error(
            "TDC271",
            f'percent="{attrs["percent"]}" is not read beside order="sequential": walking '
            "the list in order fixes which value each row gets, so there is no share left "
            "to apportion",
            'Drop order="sequential" to have the shares apportioned exactly, or drop '
            "percent= and take the values in the order they are written \u2014 each one as "
            "often as the others.",
            line,
            column,
        )

    def _check_required_value(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """Every generator that cannot work without one particular attribute."""
        value = attrs.get("value")
        missing = value is None or not trim(value)

        if type_ == "text":
            self._check_sequential_drops_percent(gen, attrs)
            if missing:
                self._error(
                    "TDC050",
                    '<gen type="text"> requires a "value" attribute',
                    'Provide comma-separated values, e.g. value="Male,Female".',
                    _line(gen),
                    _column(gen),
                )
                return
            # The shares divide the list exactly as the generator splits it — on the comma,
            # trimmed — so `value="a,,b"` is three options and takes three shares.
            if attrs.get("percent") is not None:
                line, column = _at(gen, "percent")
                # Zeros are only counted in a mask that parsed — a share that is not a number
                # has already been reported, and there is no total to subtract it from.
                if self._check_percent_mask(
                    attrs["percent"],
                    _split_count(value),
                    ("TDC051", "TDC052", "TDC053"),
                    line,
                    column,
                ):
                    self._warn_inferred_zeros(attrs["percent"], value, line, column)
        elif type_ == "file":
            # How the list is walked and how the file is READ are questions about the config,
            # asked before the source itself, in the reference's order.
            self._check_sequential_drops_percent(gen, attrs)
            self._check_quantile_read(gen, attrs, type_)
            self._check_one_value_reading_repeat(gen, attrs)
            src = attrs.get("src")
            if src is None or not trim(src):
                self._error(
                    "TDC060",
                    '<gen type="file"> requires a "src" attribute',
                    "Provide the path to a UTF-8 text file with one value per line.",
                    _line(gen),
                    _column(gen),
                )
            row = attrs.get("row")
            column_attr = attrs.get("column")
            if row is not None and trim(row) and (column_attr is None or not trim(column_attr)):
                line, column = _at(gen, "row")
                self._error(
                    "TDC064",
                    'row-linked file generators require a CSV "column" attribute',
                    'Use column="name" or column="2" together with row="sharedKey".',
                    line,
                    column,
                )
        elif type_ == "template":
            if missing:
                self._error(
                    "TDC070",
                    '<gen type="template"> requires a "value" attribute',
                    f"Use a known template path, e.g. {_candidates(template_paths.CANONICAL, 3)}.",
                    _line(gen),
                    _column(gen),
                )
                return
            if "${{" in value:
                # An address that names a field is not known until the row is, so there is nothing
                # to look up here but the columns it is made of and what its packs take.
                self._check_address_names(gen, value)
                self._check_dynamic_params(gen, attrs, value)
                return
            # Both as written: ` de ` names no folder, and the run would look for one.
            address = value
            if address in template_paths.BUILTIN or self.packs is None:
                return
            line, column = _at(gen, "value")
            # `local=` on the <gen> picks the pack, so it decides which locale this check asks
            # about. Reading only the env locale here validated a DIFFERENT config than the one
            # that would run: `local="zh"` on a path zh does not ship passed `check`, and the run
            # then died with a raw "unknown template path" from inside the pack reader.
            locale = attrs.get("local", self.locale)
            if self.packs.exists(address, locale):
                # The address resolves; whether the file behind it is usable, and every pack that
                # file draws from, is a separate question, and one worth answering now. A pack a
                # user wrote themselves is exactly the kind that is malformed, and finding out on
                # the first row wastes the run.
                fault = self.packs.fault(address, locale, self.locale)
                if fault is not None:
                    self._error("TDC170", fault, "", line, column)
                    return
            self._check_template_path(address, value, locale, line, column)
        elif type_ == "regex":
            if missing:
                self._error(
                    "TDC095",
                    '<gen type="regex"> requires a "value" attribute',
                    'Provide a finite regex pattern, e.g. value="[A-Z]{2}[0-9]{6}".',
                    _line(gen),
                    _column(gen),
                )
        elif type_ == "advanced_regex" and missing:
            self._error(
                "TDC128",
                '<gen type="advanced_regex"> requires a "value" attribute',
                'Provide a finite advanced regex pattern, e.g. value="(?%{70:RU;30:US})-[0-9]{6}".',
                _line(gen),
                _column(gen),
            )

    def _check_number(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """The number generator's own parsers decide what is valid.

        A validator with its own idea of a valid range drifts from the generator that reads it, and
        then a config passes the check and fails at run time — the worst of both.
        """
        if type_ != "number":
            return
        distribution = attrs.get("distribution")
        if distribution is not None and trim(distribution):
            for key in checks.DISTRIBUTION_CONFLICTS:
                if attrs.get(key) is not None:
                    line, column = _at(gen, key)
                    self._error(
                        "TDC088",
                        f'<gen type="number" distribution="..."> cannot be combined with "{key}"',
                        f'A distribution replaces the range/percent. Remove "{key}", or drop '
                        '"distribution" to use a range.',
                        line,
                        column,
                    )
            # `rate=` beside a normal shapes nothing: it is the exponential's.
            for key in attrs:
                if key in DISTRIBUTION_PARAMS and not dist.reads_param(distribution, key):
                    self._error(
                        "TDC089",
                        f'"{key}" is not a parameter of distribution="{distribution}"',
                        dist.hint(distribution),
                        *_at(gen, key),
                    )
            # The distribution's own parameters: a shape nobody can draw from is an error before
            # the run, not a surprise on the first row.
            #
            # A parameter written as an EXPRESSION has no value yet, so it is checked with `1`
            # standing in — every parameter of every distribution accepts it, and the rest of the
            # generator is still judged. A value the distribution rejects (a negative `sd`) is
            # caught by the run, where it finally exists, with the same message.
            dynamic = dist_params.expression_params(attrs)
            for name in dynamic:
                self._expression_names(gen, name, attrs.get(name, ""))
            for_check = dict(attrs)
            for name in dynamic:
                for_check[name] = "1"
            try:
                dist.parse(for_check)
            except ValueError as e:
                line, column = _at(gen, "distribution")
                self._error(
                    "TDC089",
                    str(e),
                    dist.hint(attrs.get("distribution") or ""),
                    line,
                    column,
                )
            return

        # In the reference's order, and with its two stops: a value= that is no range, and a
        # length= that is no length, each end the walk — every check after them reads the range
        # or the widths, and a second complaint about the same broken attribute says nothing new.
        value = attrs.get("value")
        if value is not None:
            self._check_decimals_attr(gen, attrs)
            # A blank value= is a written attribute, not an absent one. Skipping it here let the
            # generator fall back to its default range and invent numbers for a config that had
            # named none: value="" produced 4 2 8 while the reference refused the same file.
            if checks.number_range_problem(value) is not None:
                line, column = _at(gen, "value")
                self._error(
                    "TDC081",
                    f'invalid number range "{value}"',
                    'Expected "bit", a single number like "50", a list like "10,20,35", '
                    'a range "MIN..MAX", or a mix of those: "0,10..20,99".',
                    line,
                    column,
                )
                return

        has_include = bool(trim(attrs.get("include") or ""))
        has_exclude = bool(trim(attrs.get("exclude") or ""))
        if has_include or has_exclude:
            # `include`/`exclude` turn the draw into a pick from an explicit set of WHOLE
            # numbers, so a fractional value can never be in it: `decimals` described a draw that
            # is no longer happening. The engine dropped it and emitted integers, and the config
            # that asked for 7.71 got 8 without a word.
            decimals = trim(attrs.get("decimals") or "")
            if attrs.get("decimals") is not None and decimals not in ("", "0"):
                which = (
                    "include/exclude"
                    if has_include and has_exclude
                    else "include"
                    if has_include
                    else "exclude"
                )
                line, column = _at(gen, "decimals")
                self._error(
                    "TDC255",
                    f'decimals="{decimals}" cannot be combined with {which}',
                    "include= and exclude= build a set of whole numbers and pick one uniformly, "
                    "so there are no fractional values to round. Drop decimals=, or bound the "
                    "range with value= instead of a set.",
                    line,
                    column,
                )
            raw_value = trim(value or "")
            if not raw_value:
                self._error(
                    "TDC087",
                    '<gen type="number"> include/exclude require a numeric range in "value"',
                    'Add a range first, e.g. value="0..9" exclude="3".',
                    _line(gen),
                    _column(gen),
                )
            else:
                lists_ok = True
                for label, present in (("include", has_include), ("exclude", has_exclude)):
                    if not present:
                        continue
                    try:
                        number_gen._parse_interval_list(attrs[label], label)
                    except ValueError as e:
                        lists_ok = False
                        line, column = _at(gen, label)
                        self._error(
                            "TDC087",
                            str(e),
                            'Use integers or ranges, e.g. exclude="3" or exclude="3,7,40..60".',
                            line,
                            column,
                        )
                if lists_ok:
                    try:
                        number_gen.compute_allowed(
                            number_gen.parse_ranges(raw_value),
                            attrs.get("include"),
                            attrs.get("exclude"),
                        )
                    except ValueError as e:
                        self._error(
                            "TDC087",
                            str(e),
                            "Make sure include/exclude do not remove every value from the range.",
                            _line(gen),
                            _column(gen),
                        )

        first_zero = attrs.get("first_zero")
        if first_zero is not None and not checks.is_boolean_text(first_zero):
            line, column = _at(gen, "first_zero")
            self._error(
                "TDC082",
                f'invalid first_zero "{first_zero}" — expected "true" or "false"',
                "",
                line,
                column,
            )

        length = attrs.get("length")
        if length is not None and not checks.is_valid_length(length):
            line, column = _at(gen, "length")
            self._error(
                "TDC083",
                f'invalid length "{length}" — expected a positive integer, range, or '
                "comma-separated length groups",
                'Examples: length="10", length="2-10", length="2,10-12".',
                line,
                column,
            )
            return

        self._check_decimals_reach_something(gen, attrs)
        self._check_first_zero_is_reachable(gen, attrs)

        # The shares are over the length GROUPS, so with no length= there is nothing for them to
        # divide — the reference says so in the hint rather than describing positions.
        mask = attrs.get("percent")
        if mask is None:
            return
        groups = _split_count(length) if length is not None else 0
        try:
            percent_mask.expand(mask, groups)
        except percent_mask.MaskError as e:
            code = {
                percent_mask.Kind.LENGTH: "TDC084",
                percent_mask.Kind.NUMBER: "TDC085",
                percent_mask.Kind.SUM: "TDC086",
            }[e.kind]
            line, column = _at(gen, "percent")
            self._error(
                code,
                str(e),
                'Number percent currently applies to length groups, so provide length="A,B-C" '
                "first."
                if groups == 0
                else "Filled positions must be non-negative numbers. Empty positions split the "
                "remaining percent equally.",
                line,
                column,
            )

    def _check_decimals_reach_something(self, gen, attrs: dict[str, str]) -> None:
        """``decimals=`` only describes a draw that HAS a fractional part.

        Two shapes reached the generator and were dropped there::

            <gen type="number" length="4" decimals="2"/>               -> 4566
            <gen type="number" value="1..9" length="3" decimals="2"/>  -> 3.78

        The first has no range, so the generator produces a digit STRING — an identifier —
        and there is nothing to round. The second has one, so ``decimals`` wins and ``length``
        is discarded instead: a fractional value has no integer width to pad to.
        """
        decimals = trim(attrs.get("decimals") or "")
        if not decimals or decimals == "0":
            return
        value = trim(attrs.get("value") or "")
        if not value:
            line, column = _at(gen, "decimals")
            self._error(
                "TDC277",
                f'decimals="{decimals}" has nothing to round — without value= this generator '
                "produces a digit string",
                'Give it a range to draw from: value="0..100" decimals="2". A number with only '
                "length= is an identifier of that many digits, and an identifier has no decimal "
                "places.",
                line,
                column,
            )
            return
        # A bit is one of two whole numbers. `decimals=` turned it into the range 0..1 without a
        # word, so a flag column came out holding 0.78 and 0.59.
        if value == "bit":
            line, column = _at(gen, "decimals")
            self._error(
                "TDC277",
                f'decimals="{decimals}" has nothing to round — value="bit" is a 0 or a 1',
                "Drop decimals= to keep the flag. For a fraction between the two, name the range: "
                'value="0..1" decimals="2".',
                line,
                column,
            )
            return
        length = trim(attrs.get("length") or "")
        if length:
            line, column = _at(gen, "length")
            self._error(
                "TDC278",
                f'length="{length}" is not read beside decimals="{decimals}" — a fractional '
                "value has no integer width to pad",
                "Keep one of them: decimals= for a fractional value over the range, or length= "
                "for a whole number padded to a fixed width.",
                line,
                column,
            )

    def _check_first_zero_is_reachable(self, gen, attrs: dict[str, str]) -> None:
        """``first_zero="false"`` the range can never satisfy.

        A drawn value is padded to ``length`` with zeros, so it avoids a leading one only by
        being wide enough on its own. When the range's largest value has fewer digits than the
        width, EVERY draw needs padding — and the generator answered by redrawing a hundred
        times and emitting the forbidden shape anyway.
        """
        if (attrs.get("first_zero") or "") != "false":
            return
        value = trim(attrs.get("value") or "")
        length = trim(attrs.get("length") or "")
        if not value or not length:
            return
        try:
            widths = [
                w
                for choice in number_gen.parse_length_choices(length)
                for w in range(choice.min, choice.max + 1)
            ]
            # Every value lies between the bounds, so none is printed wider than one of them. The
            # sign counts, as it does in `length`: `-50` fills three characters.
            bounds = [str(b) for r in number_gen.parse_ranges(value) for b in (r.max, r.min)]
        except Exception:
            return  # a malformed range or length is already reported above
        widest = max(bounds, key=len)
        # A value renders without a leading zero at width W only if it fills W on its own.
        unreachable = [w for w in widths if w > 1 and len(widest) < w]
        if not unreachable:
            return
        width = min(unreachable)
        # Written out digit by digit, and only while such a range exists: nineteen nines are past
        # the 64-bit bounds a range may have.
        wider = (
            "Drop"
            if width > 18
            else f'Widen the range — value="1{"0" * (width - 1)}..{"9" * width}" — or drop'
        )
        line, column = _at(gen, "first_zero")
        self._error(
            "TDC279",
            f'first_zero="false" cannot be honoured — no value in "{value}" reaches {width} '
            "digits, so every draw has to be padded",
            f"The widest value the range offers is {widest}. {wider} length=, or allow the zero.",
            line,
            column,
        )

    def _check_regexes(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        value = attrs.get("value")
        if value is None or not trim(value):
            return
        limit = self.document_regex_max_length
        own = attrs.get("regex_max_length")
        if own is not None and type_ in ("regex", "advanced_regex"):
            try:
                limit = regex.parse_max_length(own)
            except ValueError as e:
                line, column = _at(gen, "regex_max_length")
                self._error(
                    "TDC096",
                    str(e),
                    'Use a positive integer, e.g. regex_max_length="64".',
                    line,
                    column,
                )
                return

        if type_ == "regex":
            problem = checks.regex_problem(value, limit)
            if problem is not None:
                line, column = _at(gen, "value")
                self._error(
                    "TDC097",
                    f"invalid regex generator pattern: {problem}",
                    "Use finite regex: bounded quantifiers such as {n} or {n,m}; unbounded *, +, "
                    "and {n,} are rejected.",
                    line,
                    column,
                )
        elif type_ == "advanced_regex":
            problem = checks.advanced_regex_problem(value, limit)
            if problem is not None:
                line, column = _at(gen, "value")
                self._error(
                    "TDC130",
                    f"invalid advanced_regex generator pattern: {problem}",
                    "Use finite advanced regex. Weighted choice syntax is (?%{70:A;30:B}); branch "
                    "percentages must sum to 100.",
                    line,
                    column,
                )

    def _check_symbol(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        if type_ != "symbol":
            return
        value = attrs.get("value")
        alphabet = attrs.get("alphabet")
        before = len(self.diagnostics)

        if value and alphabet:
            line, column = _at(gen, "value")
            self._error(
                "TDC098",
                '<gen type="symbol"> accepts either "value" or "alphabet", not both',
                # The SHORT sentence here: the reader has both spellings in front of them and
                # needs to drop one, not a list of the sixteen named sets.
                'Use `value="[a-z]"` for an inline set, or '
                '`alphabet="cyrillic.ru.letters"` for a named one.',
                line,
                column,
            )
        elif not value and not alphabet:
            # Neither an inline set nor a named one: there is nothing to draw a character from,
            # and the generator would produce empty strings for the whole run.
            self._error(
                "TDC098",
                '<gen type="symbol"> requires a "value" (inline set) or "alphabet" (named)',
                'Inline: value="[a-z]" or value="कखगघ". Named, e.g. '
                'alphabet="cyrillic.ru.letters". Known: '
                f"{_candidates(checks.alphabet_names(), 8)}.",
                _line(gen),
                _column(gen),
            )
        elif alphabet and not checks.is_known_alphabet(alphabet):
            line, column = _at(gen, "alphabet")
            self._error(
                "TDC099",
                f'unknown alphabet "{alphabet}"',
                f"Known alphabets: {_candidates(checks.alphabet_names())}.",
                line,
                column,
                _did_you_mean(closest_match(alphabet, checks.alphabet_names())),
            )
        elif value:
            self._check_characters(gen, "value", value, "", "abcd")
        self._check_characters(gen, "include", attrs.get("include"), "symbol include: ", "xyz")
        self._check_characters(gen, "exclude", attrs.get("exclude"), "symbol exclude: ", "xyz")
        # What is left to draw from, asked only of a generator nothing above has complained of.
        if len(self.diagnostics) == before:
            try:
                symbol.resolve_chars(attrs)
            except ValueError as e:
                self._error(
                    "TDC099",
                    str(e),
                    "Make sure include/exclude do not remove every character.",
                    _line(gen),
                    _column(gen),
                )
        try:
            symbol.parse_length(attrs.get("length"))
        except ValueError as e:
            line, column = _at(gen, "length")
            self._error(
                "TDC099",
                str(e),
                'Use a positive integer length, e.g. length="8".',
                line,
                column,
            )

    def _check_characters(self, gen, name: str, raw: str | None, label: str, example: str) -> None:
        """``value=``, ``include=`` and ``exclude=`` name a set of characters in one spelling."""
        if not raw:
            return
        line, column = _at(gen, name)
        try:
            found = char_set.parse(raw)
        except ValueError as e:
            self._error(
                "TDC099",
                f"{label}{e}",
                f'Ranges look like "[a-z]"; literals are written directly, e.g. "{example}".',
                line,
                column,
            )
            return
        if name == "value" and not found:
            self._error(
                "TDC099",
                f'symbol value "{raw}" produces an empty character set',
                'Provide at least one character, e.g. value="abc" or value="[a-z]".',
                line,
                column,
            )

    def _check_sequential_repeat(self, gen, attrs: dict[str, str]) -> None:
        """``repeat=`` together with ``order="sequential"``.

        A FIXED repeat is a feature and lives in the engines: the row's N values walk the
        source, element k of row r taking source index ``r * N + k``. At ``repeat="1"`` that is
        exactly what ``order="sequential"`` alone has always done, which is what makes it the
        right generalisation rather than a second meaning.

        A RANGED repeat is what stays refused, and the reason is the stride. A walk advances by
        a fixed number of values per row; a row whose length is decided by the length quota has
        no such number, and any answer would make row r depend on how many values the rows
        before it happened to take — which is what every engine here is built not to do.

        A walked DATE stays refused too: it carries an instant beside its text, and a row
        holding several dates has no single one to give ``of=`` and ``plus=``.
        """
        if trim(attrs.get("order") or "") != "sequential":
            return
        repeat = trim(attrs.get("repeat") or "")
        if not repeat:
            return
        # Point at `repeat=`: a walked column is what the author asked for and can keep,
        # and it is the repeat that has to become a number.
        line, column = _at(gen, "repeat")
        if trim(attrs.get("type") or "") == "date":
            self._error(
                "TDC254",
                f'repeat="{repeat}" cannot be combined with order="sequential" on a date',
                "A walked date carries an instant beside its text, and a row holding several "
                "dates has no single one to give of= and plus=. Walk the dates one per row, or "
                'repeat a <gen type="text"> list.',
                line,
                column,
            )
            return
        if ".." in repeat:
            self._error(
                "TDC254",
                f'repeat="{repeat}" cannot be combined with order="sequential"',
                "A walk advances by a fixed number of values per row, and a row whose length "
                "comes from the length quota has no such number — row 5 would start wherever "
                "rows 0 to 4 happened to leave off. Give repeat= one number for a walked list, "
                'or drop order="sequential" for a fan-out of drawn values.',
                line,
                column,
            )
            return
        # `distinct` draws without replacement, and a walked row draws nothing: its values are
        # decided by its position. Honouring both is not possible, and silently ignoring one is
        # how a config comes to claim something it never had.
        if trim(attrs.get("distinct") or "").lower() == "true":
            line, column = _at(gen, "distinct")
            self._error(
                "TDC307",
                'distinct="true" cannot be combined with order="sequential"',
                "A walked row draws nothing — its values are decided by its position — so there "
                "is no draw for distinct= to make without replacement. Remove distinct=, or "
                'remove order="sequential" so the row draws its values.',
                line,
                column,
            )

    def _check_decimals_attr(self, gen, attrs: dict[str, str]) -> None:
        """``decimals=`` on a ``number`` range or a ``timeseries``: a whole number from 0 to 10.

        Until this check a range's ``decimals="17"`` stopped the run in three implementations and
        printed in two, each a different binary tail of a double; a timeseries took any count.
        ``formula`` (TDC294), ``stat`` (TDC262) and a distribution (TDC089) already refused it.
        """
        raw = attrs.get("decimals")
        if raw is None or not trim(raw):
            return
        text = trim(raw)
        if text.isascii() and text.isdigit() and int(text) <= 10:
            return
        line, column = _at(gen, "decimals")
        self._error(
            "TDC316",
            f'decimals="{text}" is not a whole number from 0 to 10',
            "decimals= is how many digits follow the point. Past ten they are the binary tail of "
            "a double, not data — and two implementations print that tail differently.",
            line,
            column,
        )

    def _check_timeseries(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """The seasonal attributes on a ``<gen type="timeseries">``.

        A wave is ``amplitude·cos(2π·(i − peak)/period)``, and ``period``, ``amplitude`` and
        ``peak_at`` describe the SAME waves position by position: ``period="7,365"`` with
        ``amplitude="120,400"`` is a weekly wave 120 tall and a yearly one 400 tall. Lengths
        that disagree describe no wave anybody can draw, so they are refused rather than
        half-honoured.

        ``peak_at`` names the row the wave is highest on. Without it the peak sits a quarter
        period in, which is where a plain sine already peaked — and for a year of daily rows
        that is early April, the one season nobody means by "warmer in summer". It is a ROW,
        not a shift, because the row is what the author knows: 181 of 365 is the first of
        July, the first row being 0. Same unit as ``period``, which is also counted in rows.
        """
        if type_ != "timeseries":
            return
        periods = _wave_entries(attrs.get("period"))
        amplitudes = _wave_entries(attrs.get("amplitude"))
        peaks = _wave_entries(attrs.get("peak_at"))

        self._check_levels(gen, attrs)
        self._check_decimals_attr(gen, attrs)
        self._check_noise_correlation(gen, attrs)
        self._check_wave_lists(gen, periods, amplitudes, peaks)

        if attrs.get("peak_at") is None:
            return
        raw = trim(attrs.get("peak_at") or "")
        line, column = _at(gen, "peak_at")

        if not peaks or not _all_numbers(peaks):
            self._error(
                "TDC252",
                f'peak_at="{raw}" is not a number',
                "peak_at is the row the seasonal wave peaks on, in the same rows as period= "
                'and counted from 0 — peak_at="181" over period="365" puts the peak at the first '
                'of July. One entry per period=, so period="7,365" takes peak_at="5,181".',
                line,
                column,
            )
            return

        # A wave needs a length before it can have a highest point. Without `period` there is
        # no wave at all, so `peak_at` would be read by nobody.
        if not periods or not _all_numbers(periods) or any(float(trim(p)) <= 0 for p in periods):
            self._error(
                "TDC253",
                f'peak_at="{raw}" has no period= on the same <gen> — there is no wave to '
                "place a peak on",
                "Add period= (the length of one season, in rows), or remove peak_at=.",
                line,
                column,
            )

    def _check_wave_lists(
        self, gen, periods: list[str], amplitudes: list[str], peaks: list[str]
    ) -> None:
        """The three seasonal lists have to line up, and every period has to be a length.

        Both used to be accepted and then half-read: ``period="7,365" amplitude="120"`` gave the
        yearly wave an amplitude of zero — a config asking for two seasons and getting one, with
        nothing said. A ``0`` among several periods is the same shape: on its own ``period="0"``
        means "no wave", which is a sensible thing to write, but in a list it is a wave with no
        length beside waves that have one.
        """
        if not periods or not _all_numbers(periods):
            return

        if len(periods) > 1 and any(float(trim(p)) <= 0 for p in periods):
            line, column = _at(gen, "period")
            self._error(
                "TDC304",
                f'period="{",".join(periods)}" lists a season with no length — every period '
                "in a list must be above zero",
                'period="0" on its own means "no seasonal wave". Among several it is a wave '
                "nothing can be drawn from: drop the entry, and its amplitude= with it.",
                line,
                column,
            )

        # One amplitude for several periods is the shorthand for waves of equal height, and is
        # kept: it reads exactly as it looks. Any other mismatch does not.
        for name, entries in (("amplitude", amplitudes), ("peak_at", peaks)):
            if not entries:
                continue
            if name == "amplitude" and len(entries) == 1:
                continue
            if len(entries) == len(periods):
                continue
            line, column = _at(gen, name)
            hint = (
                'One amplitude per period — period="7,365" amplitude="120,400" — or a single '
                "amplitude for waves of equal height."
                if name == "amplitude"
                else 'One peak_at per period: period="7,365" peak_at="5,181".'
            )
            self._error(
                "TDC304",
                f'{name}="{",".join(entries)}" has {len(entries)} entries and period= has '
                f"{len(periods)} — they describe the same waves",
                hint,
                line,
                column,
            )

    def _check_noise_correlation(self, gen, attrs: dict[str, str]) -> None:
        """``noise_correlation=`` — how much of one row's noise carries into the next.

        At 1 the noise would stop being noise and become a random walk with no level to return
        to; at more than 1 it grows without bound. Both are refused rather than clamped, because
        a config asking for either meant something else.
        """
        if attrs.get("noise_correlation") is None:
            return
        raw = trim(attrs.get("noise_correlation") or "")
        line, column = _at(gen, "noise_correlation")
        try:
            value = numbers.decimal(raw)
        except ValueError:
            value = float("nan")
        if value != value or abs(value) >= 1:
            self._error(
                "TDC305",
                f'noise_correlation="{raw}" must be a number between -1 and 1',
                "It is how much of one row\u2019s noise carries into the next: 0 is "
                "independent noise, 0.8 is strongly correlated. At 1 the series would wander "
                "off and never come back.",
                line,
                column,
            )
            return

        # Correlation of WHAT, when there is nothing to correlate. `noise="0"` and no `noise=`
        # at all both leave this attribute deciding nothing.
        noise = trim(attrs.get("noise") or "")
        blank = not noise
        try:
            zero = not blank and float(trim(noise)) == 0
        except ValueError:
            zero = False
        if value != 0 and (blank or zero):
            self._error(
                "TDC305",
                "noise_correlation= without noise= — there is no noise to correlate",
                'Add noise="p" (the strength of the jitter), or remove noise_correlation=.',
                line,
                column,
            )

    def _check_date(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """A drawn date, in the reference's order.

        What the run's locale does to the printed date first, for a draw and an offset alike;
        then the attributes every date shares, then the ones about walking a range, then the
        range itself. A range with one end is refused alone — every check after it reads the
        range — and a range that does not parse is not then judged for its direction.
        """
        if type_ != "date":
            return
        self._check_env_locale_has_dates(gen, attrs)
        # `of=` makes this an OFFSET rather than a draw: a different set of attributes configures
        # it, and a different set of mistakes is possible. Its own checks REPLACE the ones below
        # rather than joining them — everything here is about how a draw is bounded, so it would
        # be a second complaint about the same attribute, naming a rule that no longer applies.
        if trim(attrs.get("of") or ""):
            self._check_date_offset(gen, attrs)
            return
        self._check_date_common(gen, attrs)
        self._check_date_plus_without_of(gen, attrs)
        self._check_date_step(gen, attrs)
        self._check_date_weekdays(gen, attrs)
        # `from=` alone is an OPEN axis when the range is WALKED: the end of such an axis is
        # start + count x step, a consequence rather than an input. On a DRAWN date one end
        # genuinely means nothing, and that is what this refuses.
        walked = trim(attrs.get("order") or "") == "sequential"
        open_axis = walked and attrs.get("from") is not None and attrs.get("to") is None
        if not open_axis and (attrs.get("from") is not None) != (attrs.get("to") is not None):
            self._error(
                "TDC150",
                '<gen type="date"> requires both "from" and "to" when either is used',
                'Use from="2020-01-01" to="2025-12-31" or value="2020-01-01..2025-12-31".',
                _line(gen),
                _column(gen),
            )
            return
        self._check_one_date_spelling(gen, attrs)
        if self._check_date_values(gen, attrs):
            self._check_date_range_not_reversed(gen, attrs)

    def _check_one_date_spelling(self, gen, attrs: dict[str, str]) -> None:
        """One spelling of the range, not two.

        ``value=``, the ``from``/``to`` pair and ``range=`` are three ways to say the same
        thing, and the generator reads them in that order and stops. Writing two put one of
        them in the file and did nothing with the other, without a word::

            value="2020-05-05" from="1990-01-01" to="1990-12-31"   ->  1990-05-11
            value="today" from="1990-01-01" to="1990-12-31"        ->  2026-08-08
        """
        spellings = []
        if trim(attrs.get("value") or ""):
            spellings.append("value=")
        if attrs.get("from") is not None or attrs.get("to") is not None:
            spellings.append("from=/to=")
        if attrs.get("range") is not None:
            spellings.append("range=")
        if len(spellings) < 2:
            return
        listed = ", ".join(spellings[:-1]) + " and " + spellings[-1]
        count = "two spellings" if len(spellings) == 2 else "three spellings"
        self._error(
            "TDC280",
            f'<gen type="date"> carries {listed} — they are {count} of the same range, and '
            "only the first is read",
            # Written once as source rather than as a sentence: a triple-quoted `""" +
            # repr(HINT_SPELL) + """` reached the user as those very characters, so the one
            # diagnostic about writing a range two ways gave no advice about either.
            'Keep one: value="2020-01-01..2025-12-31", or from="2020-01-01" to="2025-12-31", '
            'or range="2020-01-01..2025-12-31". `value="today"`, `"now"` and `"birth"` are '
            "spellings too, so they cannot carry a from/to either.",
            _line(gen),
            _column(gen),
        )

    def _check_date_range_not_reversed(self, gen, attrs: dict[str, str]) -> None:
        """A range whose end is before its start, refused rather than swapped.

        The draw took ``min`` and ``max`` of the two ends, so ``from="2020-01-01"
        to="2010-01-01"`` produced perfectly plausible dates from the range the author did NOT
        write. The date page already states the rule for ``plus=``: write the smaller bound
        first, and a typo is refused rather than quietly swapped.
        """
        pairs = [(trim(attrs.get("from") or ""), trim(attrs.get("to") or ""), "to")]
        raw = trim(attrs.get("range") or attrs.get("value") or "")
        dots = raw.find("..")
        if dots > 0:
            pairs.append(
                (
                    raw[:dots],
                    raw[dots + 2 :],
                    "range" if attrs.get("range") is not None else "value",
                )
            )
        for start_raw, end_raw, where in pairs:
            if not start_raw or not end_raw:
                continue
            try:
                start = dataclasses.astuple(date_parse.date_time(start_raw).value)
                end = dataclasses.astuple(date_parse.date_time(end_raw).value)
            except (ValueError, OSError):
                continue  # already reported by the value checks above
            if start <= end:
                continue
            self._reversed_range(gen, where, start_raw, end_raw, f'"{end_raw}".."{start_raw}"')

    def _reversed_range(self, gen, where: str, start: str, end: str, fixed: str) -> None:
        """The one complaint about a range written backwards; ``fixed`` the right way round."""
        line, column = _at(gen, where)
        self._error(
            "TDC281",
            f'the range ends before it starts — "{end}" is earlier than "{start}"',
            f"Write the earlier bound first: {fixed}.",
            line,
            column,
        )

    #: Tokens whose OUTPUT is words rather than digits, plus the ``L`` family, whose layout is
    #: itself a per-locale fact (``M/D/YYYY`` against ``D.M.YYYY``).
    _LOCALE_TOKENS = re.compile(r"MMMM|MMM|dddd|ddd|L")

    def _check_env_locale_has_dates(self, gen, attrs: dict[str, str]) -> None:
        """``<env local="af">`` with a date the run will render in ENGLISH.

        The same value is refused outright on ``<gen type="date" local="af">`` (TDC153) and was
        silently downgraded here. Refusing it on ``<env local=>`` would be wrong — a locale can
        be a perfectly good source of NAMES and still ship no month names, and refusing would
        forbid the Afrikaans name pack because Afrikaans dates are missing.

        So this warns, and only when the format actually reads the locale. ``YYYY-MM-DD`` is the
        same in every language and says nothing; a missing ``format=`` does, because the default
        ``L`` is a layout the locale chooses. Bracketed text is stripped first: ``[LL]`` is a
        literal, not a token.
        """
        if checks.is_known_date_locale(self.locale):
            return
        if attrs.get("local") is not None:
            return  # its own local= is TDC153's business
        fmt = attrs.get("format")
        if fmt is not None and trim(fmt):
            outside = re.sub(r"\[[^\]]*\]", "", fmt)
            if not self._LOCALE_TOKENS.search(outside):
                return
        fault = date_locales.fault_of(self.locale)
        if fault is not None:
            self._error("TDC170", fault, "", _line(gen), _column(gen))
            return
        self._warn(
            "TDC272",
            f'locale "{self.locale}" ships no date translations, so this date renders in English',
            f"Built-in date locales: {_candidates(list(date_locales.NAMES))} \u2014 and any "
            "locale whose data pack ships a DATE_LOCALE.json translates its dates too. Use "
            'format="YYYY-MM-DD" \u2014 or any format without month or weekday names \u2014 to '
            "get the same text in every language, or accept the English month names.",
            _line(gen),
            _column(gen),
        )

    def _check_date_plus_without_of(self, gen, attrs: dict[str, str]) -> None:
        """``plus=`` on a date that is not measured from anything.

        ``plus=`` belongs to the offset and nothing else reads it, so a lone ``plus="3d"`` was
        dropped in silence and the column came out as ordinary drawn dates. "Shift this column by
        three days" is the natural misreading of it — and this generator already refuses ``step=``
        and ``weekdays=`` on a drawn date for exactly that reason.
        """
        if attrs.get("plus") is None:
            return
        line, column = _at(gen, "plus")
        self._error(
            "TDC264",
            '<gen type="date" plus="…"> does not say what it is measured from',
            'Add of="Name" to measure from another date column — plus= is how far from it, and '
            "on its own there is nothing to be far from. To move every drawn date, move the "
            "range.",
            line,
            column,
        )

    def _check_date_step(self, gen, attrs: dict[str, str]) -> None:
        """``step=`` on a walked date axis: what it may say, and that anything reads it."""
        if attrs.get("step") is None:
            return
        raw = trim(attrs.get("step") or "")
        line, column = _at(gen, "step")

        parsed = calendar.parse_step(raw)
        if not parsed.ok:
            # The two failures read differently because they ARE different: one is a spelling
            # nobody meant, the other a step whose meaning would depend on which half was applied
            # first.
            mixed = parsed.reason == "mixed"
            self._error(
                "TDC247",
                (
                    f'step="{raw}" mixes a calendar unit with a fixed one'
                    if mixed
                    else f'step="{raw}" is not a step this engine can walk'
                ),
                (
                    'A month is 28 to 31 days, so "one month and fifteen days" depends on '
                    "which is applied first. Write one or the other: 45d, or 1mo."
                    if mixed
                    else f'Write {calendar.STEP_SYNTAX}. A bare number means days, so step="2" is '
                    "every other day."
                ),
                line,
                column,
            )
            return

        if trim(attrs.get("order") or "") != "sequential":
            self._error(
                "TDC248",
                f'step="{raw}" has no order="sequential" on the same <gen> — nothing walks the '
                "range",
                'Add order="sequential" to walk the range one step at a time, or remove step= and '
                "let the dates be drawn at random.",
                line,
                column,
            )

    def _check_date_weekdays(self, gen, attrs: dict[str, str]) -> None:
        """``weekdays="mon..fri"`` — which weekdays a walked axis keeps.

        A FILTER, not a step: the spacing stops being even, since Friday to Monday is a three-day
        jump. That is why it is a separate attribute — one word for both operations would stop
        them being combinable, and "every 15 minutes, but only on working days" is exactly what
        gets asked for.
        """
        if attrs.get("weekdays") is None:
            return
        raw = trim(attrs.get("weekdays") or "")
        line, column = _at(gen, "weekdays")

        if calendar.parse_weekdays(raw) is None:
            self._error(
                "TDC249",
                f'unknown weekday in weekdays="{raw}"',
                f'Names are {", ".join(calendar.WEEKDAY_NAMES)} — a span like "mon..fri" or a '
                'list like "sun,wed".',
                line,
                column,
            )
            return

        if trim(attrs.get("order") or "") != "sequential":
            self._error(
                "TDC248",
                f'weekdays="{raw}" has no order="sequential" on the same <gen> — nothing walks '
                "the range",
                'Add order="sequential" to walk the range and keep only these days, or remove '
                "weekdays= and let the dates be drawn at random.",
                line,
                column,
            )
            return

        step = calendar.parse_step(attrs.get("step"))
        if step.step is not None and calendar.fixes_weekday(step.step):
            # Two different reasons wear one code, and they must not wear one sentence.
            #
            # A whole number of weeks really does land on the same weekday every time, so the
            # filter matches every row or none. Measured on the STEP rather than on its spelling,
            # so `14d` is caught as surely as `2w`.
            #
            # A CALENDAR step does not: 15 January 2026 is a Thursday, 15 February a Sunday,
            # 15 March a Sunday, 15 April a Wednesday. The combination is still refused — a month
            # holds a different number of days each time — but for its own reason.
            written = trim(attrs.get("step") or "")
            whole_weeks = step.step.months == 0
            self._error(
                "TDC250",
                (
                    f'weekdays="{raw}" cannot narrow step="{written}" — that step already fixes '
                    "the weekday"
                    if whole_weeks
                    else f'weekdays="{raw}" cannot narrow step="{written}" — a calendar step is '
                    "not measured in days"
                ),
                (
                    "A whole number of weeks lands on the same weekday every time, so this would "
                    "match every row or none. Use a step that is not a multiple of a week, or "
                    "drop weekdays=."
                    if whole_weeks
                    else "A month and a year hold a different number of days each time, so which "
                    "rows survive the filter follows the calendar rather than anything written "
                    "here. Use a step measured in days or hours, or drop weekdays=."
                ),
                line,
                column,
            )
            return

        if self._walks_no_such_day(attrs):
            self._error(
                "TDC250",
                date_gen.no_day_kept(raw),
                date_gen.NO_DAY_KEPT_HINT,
                line,
                column,
            )

    @staticmethod
    def _walks_no_such_day(attrs: dict[str, str]) -> bool:
        """Does the walk, as written, hold none of the days ``weekdays=`` keeps?

        Asked only of dates written out in the config. ``today``, ``birth`` and a date with no
        range at all depend on the clock, so the run answers for them; a range that does not read
        or runs backwards has its own diagnostic.
        """
        value = trim(attrs.get("value") or "")
        if value in ("today", "now", "birth"):
            return False
        if value == "" and attrs.get("from") is None and attrs.get("range") is None:
            return False
        try:
            return date_gen.date_axis(attrs, "en", 0).size == 0
        except ValueError:
            return False

    def _check_date_values(self, gen, attrs: dict[str, str]) -> bool:
        """The dates themselves parse.

        Without this a ``from="notadate"`` reached the generator and failed there, which is a
        crash at render time instead of a diagnostic at validation time — and the reference
        reports it here.
        """
        has_from = attrs.get("from") is not None
        has_to = attrs.get("to") is not None
        # A walk with no end is `from=` alone, and that start is a date like any other. Only a
        # lone end on a DRAWN date is left unparsed: TDC150 has already said it means nothing.
        open_axis = has_from and not has_to and trim(attrs.get("order") or "") == "sequential"
        try:
            if has_from and (has_to or open_axis):
                date_parse.date_time(attrs["from"])
            if has_from and has_to:
                date_parse.date_time(attrs["to"])
            if attrs.get("range") is not None:
                date_parse.value_range(attrs["range"])
            value = trim(attrs.get("value") or "")
            if value:
                self._check_date_value(value)
            # The ages are read whatever value= says, as the reference reads them: a misspelt
            # value="birth" leaves youngest/oldest written, and an inverted pair is still wrong.
            date_gen.birth_ages(attrs)
        except (ValueError, OSError) as e:
            # Whichever attribute the reader would look at first — the complaint is about the
            # span, and pointing at one of its two ends names only half of it.
            line, column = _at(gen, _primary_date_attr(attrs))
            self._error(
                "TDC151",
                str(e),
                'Examples: value="2020-01-01..2025-12-31", value="birth", value="today", '
                'or value="now".',
                line,
                column,
            )
            return False
        return True

    @staticmethod
    def _check_date_value(value: str) -> None:
        """A ``value=`` that is a date, a range, or one of the words the generator knows."""
        if value in ("birth", "today", "now"):
            return
        if ".." in value:
            date_parse.value_range(value)
            return
        date_parse.date_time(value)

    def _check_date_format(self, gen, attrs: dict[str, str]) -> None:
        """The ``format=`` of a date column, checked the same way wherever a date is printed.

        A drawn date and a date measured from another (``of=``/``plus=``) both print through
        ``format=``, and only the drawn one used to have it checked: ``format="YYY"`` on an
        offset printed ``25Y`` on every row and ``check`` called the file valid.
        """
        fmt = attrs.get("format")
        if fmt is None:
            return
        line, column = _at(gen, "format")
        if not trim(fmt):
            self._error("TDC152", f'format="{fmt}" prints nothing', _TOKENS_HINT, line, column)
            return
        try:
            date_formatter.check_format(fmt)
        except ValueError as e:
            try:
                unknown = date_formatter.unknown_token(fmt)
            except ValueError:
                unknown = None  # an unclosed `[`: no token was meant, so none is proposed
            self._error(
                "TDC152",
                str(e),
                _TOKENS_HINT,
                line,
                column,
                _did_you_mean(unknown[1] if unknown and unknown[1] else ""),
            )
            return
        minutes = date_formatter.minutes_without_clock(fmt)
        if minutes is None:
            return
        self._warn(
            "TDC310",
            f'"{minutes}" in format="{fmt}" is minutes, and nothing else here is a time of day',
            'A date without a time prints minutes as 00 on every row. The month is "MM" (or '
            '"M"); if the minutes are meant, put the hour beside them — HH:mm.',
            line,
            column,
            f'did you mean "{minutes.upper()}" (the month)?',
        )

    def _check_date_common(self, gen, attrs: dict[str, str]) -> None:
        """The attributes every date-shaped generator shares: its format, locale and precision.

        Also reached from the pack templates ``date.range`` and ``person.b_day``, which are dates
        wearing a different address and would otherwise skip these checks entirely.
        """
        self._check_date_format(gen, attrs)
        local = attrs.get("local")
        fault = None if local is None else date_locales.fault_of(local)
        if fault is not None:
            line, column = _at(gen, "local")
            self._error("TDC170", fault, "", line, column)
        elif local is not None and not checks.is_known_date_locale(local):
            line, column = _at(gen, "local")
            self._error(
                "TDC153",
                f'unknown date locale "{local}"',
                f"Built-in date locales: {_candidates(list(date_locales.NAMES))} \u2014 and any "
                "locale whose data pack ships a DATE_LOCALE.json is known once its packs are "
                "installed.",
                line,
                column,
                _did_you_mean(closest_match(local, list(date_locales.NAMES))),
            )
        if attrs.get("precision") is not None:
            try:
                date_gen.parse_precision(attrs["precision"], Precision.DAY)
            except ValueError as e:
                line, column = _at(gen, "precision")
                self._error("TDC154", str(e), "", line, column)

    def _check_birth_ages(self, gen, attrs: dict[str, str]) -> None:
        """``oldest``/``youngest`` on a birth date: whole ages, and in that order."""
        try:
            date_gen.build_plan({**attrs, "value": "birth"}, self.locale, 0)
        except ValueError as e:
            # Whichever attribute the reader would look at first — the complaint is about the
            # span, and pointing at one of its two ends names only half of it.
            line, column = _at(gen, _primary_date_attr(attrs))
            self._error("TDC151", str(e), "", line, column)

    def _check_date_templates(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """``date.range`` and ``person.b_day``: pack addresses that are date generators.

        They take the same attributes and can be wrong in the same ways, so they are checked the
        same way rather than passing through as ordinary template lookups.
        """
        if type_ != "template":
            return
        path = trim(attrs.get("value", ""))
        if path == "date.range":
            range_attr = attrs.get("range")
            if range_attr is None:
                self._error(
                    "TDC072",
                    '<gen value="date.range"> requires a "range" attribute',
                    'Syntax: range="YYYY.MM.DD - YYYY.MM.DD".',
                    _line(gen),
                    _column(gen),
                )
                return
            try:
                bounds = date_parse.legacy_range(range_attr)
                self._check_date_common(gen, attrs)
                start = dataclasses.astuple(bounds.start.value)
                if start > dataclasses.astuple(bounds.end.value):
                    first, last = (trim(part) for part in range_attr.split("-"))
                    self._reversed_range(gen, "range", first, last, f'"{last} - {first}"')
            except ValueError as e:
                line, column = _at(gen, "range")
                self._error(
                    "TDC073",
                    str(e),
                    'Expected two valid dates in "YYYY.MM.DD - YYYY.MM.DD" form.',
                    line,
                    column,
                )
            return
        if path == "person.b_day":
            self._check_date_common(gen, attrs)
            self._check_birth_ages(gen, attrs)

    def _check_counter(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """``value=`` and ``step=`` on a counter have to be numbers."""
        if type_ not in ("increment", "decrement"):
            return
        # The generator's own reading, so `check` and the run cannot disagree about what a number
        # is. Blank is not one: a start that names nothing used to count 0 1 2.
        read = counter_gen.read_counter(attrs.get("value", "0"), attrs.get("step", "1"))
        if isinstance(read, counter_gen.Counter):
            return
        for fault in read:
            line, column = _at(gen, fault.attribute)
            self._error(
                "TDC090",
                fault.message,
                "A counter counts in units of its last decimal place — the longer of value= and "
                "step= — and that number has to fit a signed 64-bit integer: 9223372036854775807 "
                "for a whole counter, 92233720368547758.07 for one with two decimals."
                if fault.too_long
                else "",
                line,
                column,
            )

    def _check_accumulate(self, gen, attrs: dict[str, str], repeats: bool) -> None:
        """``accumulate=`` needs a list, and its op is one of a short closed set."""
        if attrs.get("accumulate") is None:
            return
        line, column = _at(gen, "accumulate")
        try:
            accumulate_gen.parse(attrs)
        except accumulate_gen.AccumulateError as e:
            self._error(
                "TDC238",
                str(e),
                "accumulate= keeps a running total across a repeat list. One of: "
                + ", ".join(accumulate_gen.OPS)
                + ".",
                line,
                column,
            )
        # `type="running"` accumulates down a COLUMN, so it carries the same word with no
        # list in sight. Only the list flavour needs `repeat`.
        if not repeats and attrs.get("type") != "running":
            self._error(
                "TDC237",
                '"accumulate" has no effect without "repeat"',
                "accumulate= turns the values of a repeat list into a running total, so there "
                'has to be a list. Add repeat="N", or drop accumulate=.',
                line,
                column,
            )

    def _check_repeat(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """``repeat=`` and the attributes that only mean something beside it.

        In the reference's order: the accumulate op, then ``distinct=`` — both judged whether or
        not the repeat itself parses, since a misspelling is worth naming even on a config with a
        second problem — then the repeat. Whether there IS a repeat is whether the attribute is
        written: a malformed one is TDC195's, not an absent one.
        """
        written = "repeat" in attrs
        self._check_accumulate(gen, attrs, written)
        self._check_distinct(gen, attrs, written, type_)

        if not written:
            # A separator with nothing to separate is a request that silently does nothing, and
            # `lengths=` shapes how many values a row gets — without a repeat every row gets one.
            if attrs.get("separator") is not None:
                line, column = _at(gen, "separator")
                self._error(
                    "TDC198",
                    '"separator" has no effect without "repeat"',
                    'separator joins the values a repeating gen produces. Add repeat="N" or '
                    'repeat="A..B".',
                    line,
                    column,
                )
            if attrs.get("lengths") is not None:
                line, column = _at(gen, "lengths")
                self._error(
                    "TDC198",
                    '"lengths" has no effect without "repeat"',
                    "lengths gives the share of rows that get each possible length, so it needs "
                    'a range to shape: repeat="0..5" lengths="40,25,15,10,7,3".',
                    line,
                    column,
                )
            return

        try:
            checks.has_repeat(attrs)
        except ValueError as e:
            line, column = _at(gen, "repeat")
            self._error(
                "TDC195",
                str(e),
                'Use repeat="3" for a fixed count or repeat="1..5" for a range (0 to 64).',
                line,
                column,
            )
            return

        reason = checks.repeat_unsupported_reason(type_)
        if reason is not None:
            line, column = _at(gen, "repeat")
            self._error(
                "TDC204",
                f'"repeat" is not supported on <gen type="{type_}"> — {reason}',
                "Only increment, decrement, timeseries and pattern refuse it, and all four "
                "for the same reason: their value is decided by the row index, which a list "
                "of unknown length leaves undecided. Every other generator repeats, text "
                "included.",
                line,
                column,
            )

    def _check_distinct(self, gen, attrs: dict[str, str], repeats: bool, type_: str | None) -> None:
        """``distinct="true"`` — the row's values are drawn without replacement.

        Four refusals, and each one is a proof rather than a guess. They exist because the
        alternative in every case is a config that says something and silently gets
        something else.
        """
        raw = attrs.get("distinct")
        if raw is None:
            return
        line, column = _at(gen, "distinct")
        if (
            not self._check_boolean_attr(
                gen.attr(), "distinct", lambda word: trim(word) in ("true", "false")
            )
            or trim(raw) == "false"
        ):
            return

        # One value cannot repeat itself, so the attribute would be read and then do
        # nothing — the accepted-and-ignored failure this project keeps closing.
        if not repeats:
            self._error(
                "TDC290",
                '"distinct" has no effect without "repeat"',
                "distinct= stops one cell holding the same value twice, so there has to be a "
                'list. Add repeat="N" or repeat="A..B", or drop distinct=.',
                line,
                column,
            )
            return

        # `percent` is an EXACT quota over the whole run; `distinct` is a guarantee inside
        # one row. Holding both would cost either streaming or the randomness of the
        # sample, so the pair is refused.
        if attrs.get("percent") is not None:
            p_line, p_column = _at(gen, "percent")
            self._error(
                "TDC291",
                '"percent" and "distinct" cannot both be on one <gen>',
                "percent= promises exact proportions across the whole run; distinct= trades "
                "that promise away for a guarantee inside each row, so the two cannot both "
                "hold. Drop one — or put the proportions on a <mix> or <switch> outside, "
                "with repeat= on the <gen> inside.",
                p_line,
                p_column,
            )

        # The pool is only knowable up front for the types that carry it in the config.
        # Where it is not — a pack file, a regex — the same refusal fires at run time.
        pool = checks.distinct_pool_size(type_, attrs)
        try:
            spec = repeat_gen.parse(attrs)
        except ValueError:
            return  # A malformed repeat= is already reported as TDC195.
        longest = spec.max if spec is not None else None
        if pool is not None and longest is not None and longest > pool:
            r_line, r_column = _at(gen, "repeat")
            self._error(
                "TDC292",
                f'"repeat" asks for up to {longest} different values, but the list holds '
                f"only {pool}",
                f'With distinct="true" a value cannot be used twice in one cell, so {longest} '
                "of them cannot be found. Lower repeat=, or widen value=.",
                r_line,
                r_column,
            )

    def _check_running(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """Everything a running total cannot do without.

        Two things have to hold before the engine sees it, and neither is discoverable from
        the row it stands on: it has to say WHAT to accumulate and HOW, and the column it
        reads has to be declared ABOVE it — the same rule ``parent=`` follows.
        """
        if type_ != "running":
            return
        line, column = _line(gen), _column(gen)
        if not trim(attrs.get("of") or ""):
            self._error(
                "TDC239",
                '<gen type="running"> does not say what to accumulate',
                'Name the column it adds up: of="Delta". A running total reads another '
                "sequence — it draws nothing of its own.",
                line,
                column,
            )
        if not trim(attrs.get("accumulate") or ""):
            self._error(
                "TDC239",
                '<gen type="running"> does not say how to accumulate',
                'Add accumulate="…" — one of: ' + ", ".join(accumulate_gen.OPS) + ".",
                line,
                column,
            )
        base = attrs.get("base") or ""
        if trim(base) and not accumulate_gen.is_number_text(base):
            at_line, at_column = _at(gen, "base")
            self._error(
                "TDC090", f'invalid base "{base}" — expected a number', "", at_line, at_column
            )
        # `of=` and `reset=` both read a column, so both take the declaration-order rule.
        # Reported separately: naming the wrong one would send the reader to the wrong
        # attribute.
        for name in ("of", "reset"):
            value = trim(attrs.get(name) or "")
            if not value or value in self.declared_order:
                continue
            at_line, at_column = _at(gen, name)
            self._error(
                "TDC240",
                f'{name}="{value}" is not a sequence declared above this one',
                "A running total is built from a column that already exists, so the column "
                "it reads has to come first."
                if not self.declared_order
                else "Declared above: " + _candidates(self.declared_order) + ".",
                at_line,
                at_column,
                _did_you_mean(closest_match(value, self.declared_order)),
            )

    def _expression_names(self, gen, attribute: str, source: str, place: str = "sequence") -> None:
        """Every column an expression-valued parameter names must be declared ABOVE it.

        The same rule `formula` follows, and for a sharper reason than a typo: a FORWARD reference
        makes the two engines disagree — the streaming registry answers it and the in-memory one
        does not — so one config would mean two datasets. TDC240 is shared with `running` on
        purpose; it is the same complaint about the same thing.
        """
        # The little language itself — its operators, its functions, its constructs. The name
        # loop below is about which COLUMNS the expression reads and says nothing about whether
        # it is one the evaluator can run, so a misspelled function used to pass `check` and kill
        # the run with a bare `unknown function`.
        line, column = _at(gen, attribute)
        kind = "expression" if attribute == "expr" else "parameter"
        article = "an" if attribute[0].lower() in "aeiou" else "a"
        self._check_if_expression(source, line, column, f"{attribute}= {kind}", article)

        try:
            parsed = expr_parse(source)
        except ValueError:
            return  # Already reported; there is no tree to walk.
        # `prev(RR, 700)` may name THIS column, and only there. Referring to your own
        # column in an ordinary formula is meaningless — the value being computed is the
        # one you are asking for — which is what the rule below refuses. Reading your own
        # PREVIOUS row is the opposite: a random walk, a Markov chain, an autoregression,
        # and the whole reason `mode="sequential"` exists.
        own_prev = _prev_targets(parsed) & {self.current_sequence or ""}
        # In a branch or a record TDC295 has the whole story, whatever the mode.
        own_column = attribute == "expr" and place == "sequence"
        if own_column and not self.sequential and _prev_calls(parsed):
            self._error("TDC331", expr_evaluate.PREV_NEEDS_ORDER, "", line, column)
        visible = expr_reads.VisibleNames(
            self.declared_order, self.valueless_names, self.finite_values
        )
        site = expr_reads.Site(attribute, line, column)
        names, words = expr_reads.reads_of(parsed)
        reported: set[str] = set()
        for read in names:
            name = read.root
            if checks.is_row_builtin(name) or name in own_prev:
                continue
            settled, complaint = expr_reads.settle_record(read, visible, site)
            if complaint is not None:
                self.diagnostics.append(complaint)
            if settled or name in self.declared_order or name in reported:
                continue
            reported.add(name)
            # The sentence follows what this attribute IS. `expr=` is the formula itself, and
            # calling it "a parameter" described something else entirely — the note is the half
            # a reader acts on, so it has to be about the thing in front of them.
            nothing_above = (
                "A formula is computed from columns that already exist, so the columns it "
                "reads have to come first."
                if attribute == "expr"
                else "A parameter reads columns that already exist, so the columns it reads "
                "have to come first."
            )
            self._error(
                "TDC240",
                f'"{name}" in {attribute}= is not a sequence declared above this one',
                nothing_above
                if not self.declared_order
                else "Declared above: " + _candidates(self.declared_order) + ".",
                line,
                column,
                _did_you_mean(closest_match(name, self.declared_order)),
            )
        for word in words:
            self._check_word(word, visible, site)

    def _check_word(
        self, word: expr_reads.Read, visible: expr_reads.VisibleNames, site: expr_reads.Site
    ) -> None:
        """A word that stands where text may be meant.

        A record's name or a field it lacks is refused there too, and a word one slip away from a
        column is worth a warning.
        """
        settled, complaint = expr_reads.settle_record(word, visible, site)
        if not settled:
            complaint = expr_reads.near_column_warning(word, visible, site)
        if complaint is not None:
            self.diagnostics.append(complaint)

    def _check_formula(self, gen, attrs: dict[str, str], type_: str | None, place: str) -> None:
        """`expr=` is what a formula IS, and every name in it must be a column declared above."""
        if type_ != "formula":
            return
        source = trim(attrs.get("expr") or "")
        if not source:
            # The fault is an ABSENT attribute, so there is no value to underline —
            # the tag itself is the target, as it is for every other missing-attribute
            # refusal. The reference does this; pointing at type= put the caret on the
            # one thing that was written correctly.
            line, column = _line(gen), _column(gen)
            self._error(
                "TDC294",
                '<gen type="formula"> does not say what to compute',
                'Add expr="…" — the arithmetic this column is, written the way an if= condition is '
                'written: expr="0.75 * Height - 58".',
                line,
                column,
            )
            return
        line, column = _at(gen, "expr")
        # Before the parser gets a chance to blame the "&": a config is XML-SHAPED and not XML,
        # so `&amp;&amp;` is five literal characters, not the operator it stands for.
        entity = _xml_entity(source)
        if entity is not None:
            found, means = entity
            self._error(
                "TDC294",
                f'expr="{source}": nothing is expanded here, so "{found}" is {len(found)} literal '
                f'characters, not "{means}"',
                f"Write {means} directly — TDC reads the characters as typed, and the raw "
                "character is what the expression parser reads.",
                line,
                column,
            )
            return
        # Text that is no expression at all is the formula's own refusal. Two shapes the
        # reference's parser accepts and its condition check refuses — two expressions side by
        # side, and nesting past the ceiling — are left to that check, as TDC100.
        try:
            expr_parse(source)
        except ValueError as e:
            if str(e) != NOT_ONE_EXPRESSION and "nests deeper than" not in str(e):
                self._error(
                    "TDC294",
                    f'expr="{source}" is not an expression: {e}',
                    "The same little language as if= — see the expressions reference.",
                    line,
                    column,
                )
                return
        decimals = trim(attrs.get("decimals") or "")
        if decimals:
            value = numbers.plain_whole(decimals)
            if not 0 <= value <= 10:
                d_line, d_column = _at(gen, "decimals")
                self._error(
                    "TDC294",
                    f'decimals="{decimals}" is not a whole number from 0 to 10',
                    "decimals= rounds the answer. Without it the value prints in full.",
                    d_line,
                    d_column,
                )
        self._expression_names(gen, "expr", source, place)

    def _check_derived_place(
        self, gen, attrs: dict[str, str], type_: str | None, place: str
    ) -> None:
        """A derived column in a place it cannot mean anything.

        ``running``, ``stat`` and a formula that reads ``prev()`` are WHOLE columns — the rows
        before this one, or all of them — so they must be a ``<sequence>`` of their own. A plain
        formula and a date offset read only their own row, so a branch (a ``<case>``, an ``if=``
        branch) can hold them. None of the four is a part or a field of a record: a record's
        parts are drawn and rearranged together, and a computed value moved to another row no
        longer describes it.
        """
        if place == "sequence":
            return
        if not _is_derived(type_, attrs):
            return
        whole_run = type_ in ("running", "stat") or (
            type_ == "formula" and _calls_prev(attrs.get("expr") or "")
        )
        in_record = place in ("part", "field")
        if not whole_run and not in_record:
            return
        carries_if = "if" in attrs
        line, column = _at(gen, "if" if place == "branch" and carries_if else "type")
        if type_ == "date":
            what = "a date measured from another column (of=)"
        elif type_ == "formula" and whole_run:
            what = 'a type="formula" column that reads prev()'
        else:
            what = f'a type="{type_}" column'
        where = "carry if=" if place == "branch" and carries_if else _PLACE_WHERE[place]
        if whole_run:
            message = f"{what} is built for the whole run, so it cannot {where}"
            if place == "branch" and carries_if:
                hint = (
                    "It reads other columns in declaration order and produces one column, not a "
                    "value chosen per row. Put the condition where the value is USED — "
                    '`<data if="…">` — or compute the column unconditionally and branch on it '
                    "afterwards."
                )
            else:
                hint = (
                    "It reads other columns in declaration order and produces one column. Declare "
                    "it as a <sequence> of its own, above this one, and use it here by name — "
                    "${{Total}} in a <data>, or Total inside a formula."
                )
        else:
            message = f"{what} is computed from other columns, so it cannot {where}"
            hint = (
                "Declare it as a <sequence> of its own and put it into the record where the record "
                "is printed: <data>ID-${{Total}}</data>."
            )
        self._error("TDC295", message, hint, line, column)

    def _check_one_value_reading_repeat(self, gen, attrs: dict[str, str]) -> None:
        """TDC328: ``repeat=`` beside a reading of the file that hands each row ONE value.

        ``read="quantile" sample="exact"`` deals each row one stratum of the distribution, which
        is how the column comes to cover it evenly; ``row="K"`` gives each row one line of the
        file, and every field on the link reads that same line. A repeating cell asks for
        several values, and neither reading has a second one to give. Left to the engines, the
        in-memory one repeated the single answer (or stopped on a link) while the streaming ones
        dropped ``repeat=``. It points at ``repeat=``: the reading is what the author chose the
        file for, and the drawn quantile and an unlinked file both repeat fine.
        """
        if "repeat" not in attrs:
            return
        repeat = trim(attrs["repeat"])
        if repeat == "":
            return
        line, column = _at(gen, "repeat")
        exact = (
            trim(attrs.get("read") or "") == "quantile"
            and trim(attrs.get("sample") or "") == "exact"
        )
        if exact:
            self._error(
                "TDC328",
                f'repeat="{repeat}" cannot be combined with read="quantile" sample="exact"',
                'sample="exact" deals each row one stratum of the distribution, so the column '
                "covers it evenly; a row holding several values has no stratum of its own for "
                'each. Drop sample="exact" to draw every value from the distribution, or drop '
                "repeat=.",
                line,
                column,
            )
        if trim(attrs.get("row") or ""):
            self._error(
                "TDC328",
                f'repeat="{repeat}" cannot be combined with row=',
                "row= gives each row one line of the file, and every field on the link reads "
                "that same line; a cell holding several values has no single line to share. "
                "Drop repeat= to keep the record together, or drop row= to repeat this column "
                "on its own.",
                line,
                column,
            )

    def _check_quantile_read(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """`read="quantile"` — the file as a sorted sample rather than a bag of values.

        Everything refused here asks for TWO readings of one file at once. `weight=` says the
        shares live in a second column; `read="quantile"` says the values ARE the distribution.
        `row=` links several columns to one LINE, and a quantile answer is a point between two of
        them. `order="sequential"` walks the list in order, which a distribution has no notion of.
        """
        if type_ != "file":
            return
        read = trim(attrs.get("read") or "")
        sample = trim(attrs.get("sample") or "")

        if "read" in attrs and read != "quantile":
            line, column = _at(gen, "read")
            self._error(
                "TDC297",
                f'read="{read}" is not a way of reading a file — the only one is "quantile"',
                "Leave read= off to pick one of the file's values at random, or write "
                'read="quantile" to read the file as a sorted sample and land anywhere on it.',
                line,
                column,
            )
            return

        if "sample" in attrs and sample != "exact":
            line, column = _at(gen, "sample")
            self._error(
                "TDC297",
                f'sample="{sample}" is not a sampling mode — the only one is "exact"',
                "Leave sample= off to draw from the distribution row by row, or write "
                'sample="exact" to sweep it evenly so the run reproduces the sample with no '
                "sampling noise.",
                line,
                column,
            )

        if "sample" in attrs and read != "quantile":
            line, column = _at(gen, "sample")
            self._error(
                "TDC297",
                'sample= only means something beside read="quantile"',
                "It chooses between drawing from the distribution and sweeping it evenly, and a "
                "file read as a plain list of values has no distribution to sweep.",
                line,
                column,
            )

        if read != "quantile":
            return

        self._check_decimals_attr(gen, attrs)

        for name, why in (
            (
                "weight",
                'weight= puts the shares in a COLUMN beside the values, and read="quantile" '
                "says the values are the distribution themselves — how often one appears in the "
                "file IS its share",
            ),
            (
                "row",
                "row= links several columns to one LINE of the file, and a quantile answer is not "
                "a line: it is a point between two of them",
            ),
        ):
            if not trim(attrs.get(name) or ""):
                continue
            line, column = _at(gen, name)
            self._error(
                "TDC297",
                f'{name}= cannot be combined with read="quantile": {why}',
                "Keep one of the two readings. A countable value — a city, a status, a number of "
                "orders — wants weight= and its exact quota; a measured one wants the quantile "
                "read, which also fills in the values "
                "between the observations."
                if name == "weight"
                else "To keep a record together, read the file as lines with row= and leave "
                "read= off.",
                line,
                column,
            )

        if trim(attrs.get("order") or "") == "sequential":
            line, column = _at(gen, "order")
            self._error(
                "TDC297",
                'order="sequential" cannot be combined with read="quantile"',
                "Walking a list in order and sampling a distribution are different jobs: one "
                "hands out the file's lines one after another, the other says where on the "
                "sorted sample a row lands.",
                line,
                column,
            )

    def _check_stat(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """Everything a statistic cannot do without.

        The same two things a running total needs, for the same two reasons: it has to say WHAT
        to summarise and WHICH statistic, and the column it reads has to be declared ABOVE it.
        The declaration-order complaint is TDC240, shared with ``running`` on purpose — the same
        rule with the same fix.
        """
        if type_ != "stat":
            return
        line, column = _line(gen), _column(gen)
        of = trim(attrs.get("of") or "")
        if not of:
            self._error(
                "TDC262",
                '<gen type="stat"> does not say what to summarise',
                'Name the column it reads: of="Price". A statistic reads another sequence — it '
                "draws nothing of its own.",
                line,
                column,
            )
        raw_op = trim(attrs.get("op") or "")
        if not raw_op:
            self._error(
                "TDC262",
                '<gen type="stat"> does not say which statistic',
                'Add op="…" — one of: ' + ", ".join(stat_gen.OPS) + ".",
                line,
                column,
            )
        else:
            try:
                stat_gen.parse_op(attrs)
            except stat_gen.StatError as err:
                at_line, at_column = _at(gen, "op")
                hint = "One of: " + ", ".join(stat_gen.OPS) + "."
                self._error(
                    "TDC262",
                    str(err),
                    hint,
                    at_line,
                    at_column,
                    _did_you_mean(closest_match(raw_op, list(stat_gen.OPS))),
                )
        try:
            stat_gen.parse_decimals(attrs)
        except stat_gen.StatError as err:
            at_line, at_column = _at(gen, "decimals")
            self._error(
                "TDC262",
                str(err),
                "decimals= rounds the answer. A mean, a median and a standard deviation are "
                "ratios and print in full without it; sum, min and max keep the exact scale of "
                "the column.",
                at_line,
                at_column,
            )
        if of and of not in self.declared_order:
            at_line, at_column = _at(gen, "of")
            self._error(
                "TDC240",
                f'of="{of}" is not a sequence declared above this one',
                "A statistic is built from a column that already exists, so the column it reads "
                "has to come first."
                if not self.declared_order
                else "Declared above: " + _candidates(self.declared_order) + ".",
                at_line,
                at_column,
                _did_you_mean(closest_match(of, self.declared_order)),
            )

    #: Attributes that place a date generator's OWN draw, and so say nothing once `of=` has
    #: placed it relative to another column. Listed by name because ignoring them is exactly the
    #: failure this exists to prevent — a config that says from="2026-06-01" and gets January
    #: dates is right about what it asked for and wrong about what it got.
    _DRAW_ATTRS = (
        "value",
        "from",
        "to",
        "range",
        "oldest",
        "youngest",
        "precision",
        "order",
        "step",
        "weekdays",
    )

    def _check_date_offset(self, gen, attrs: dict[str, str]) -> None:
        """Everything a date offset needs said, and nothing that contradicts it.

        The declaration-order complaint is TDC240, shared with ``running`` and ``stat`` — the
        same rule, the same fix, and the offset is built in declaration order for the same
        reason they are: it reads a column that has to exist already.
        """
        of = trim(attrs.get("of") or "")
        plus = trim(attrs.get("plus") or "")
        if not plus:
            self._error(
                "TDC264",
                f'<gen type="date" of="{of}"> does not say how far from it',
                f'Add plus="…" — {calendar.OFFSET_SYNTAX}. A range is drawn per row, so '
                'plus="3..10d" is the length of the stay; a single value is the same distance '
                "on every row.",
                _line(gen),
                _column(gen),
            )
        else:
            parsed = calendar.parse_offset(plus)
            by_column = None if parsed.ok else calendar.parse_column_offset(plus)
            if by_column is not None:
                self._check_distance_column(gen, by_column.column, plus)
            elif not parsed.ok:
                at_line, at_column = _at(gen, "plus")
                if parsed.reason == "order":
                    message = (
                        f'plus="{plus}" counts down, not up — the low bound is above the high one'
                    )
                    hint = (
                        "Write the smaller number first. To measure BACKWARDS, make both "
                        'negative: plus="-10..-3d".'
                    )
                else:
                    message = f'plus="{plus}" is not an offset'
                    hint = (
                        f"One of: {calendar.OFFSET_SYNTAX}. A bare number, or a bare column "
                        "name, means days."
                    )
                self._error("TDC264", message, hint, at_line, at_column)

        for name in self._DRAW_ATTRS:
            if attrs.get(name) is None:
                continue
            at_line, at_column = _at(gen, name)
            self._error(
                "TDC264",
                f'{name}= is not read when the date is measured from of="{of}"',
                f"An offset lands wherever {of} plus the offset lands — {name}= would have to "
                f"contradict that to mean anything. Drop it, or drop of= and bound the draw "
                f"itself.",
                at_line,
                at_column,
            )

        # A ``repeat=`` source is a LIST in one cell, and an offset measures from a DATE. The run
        # said so in the worst possible words — it quoted the joined text and blamed the format,
        # sending the reader to look for a ``format=`` mistake that was never there. The cause is
        # the repetition, so name it.
        if of and of in self.lists_in_reach:
            at_line, at_column = _at(gen, "of")
            self._error(
                "TDC240",
                f'of="{of}" repeats, so each cell holds a LIST of dates rather than one date',
                "An offset measures from a single date. Drop repeat= on that column, or measure "
                "from one that does not repeat.",
                at_line,
                at_column,
            )

        # So is a field of a pool the row builds, with one member as with ten. The run read the
        # first member's TEXT when there was one, and a date printed without its time was
        # measured from midnight.
        if self._is_row_pool_field(of):
            at_line, at_column = _at(gen, "of")
            self._error(
                "TDC240",
                f'of="{of}" is a field of a pool the row builds, so each cell holds a LIST of '
                "dates rather than one date",
                "Measure it inside the pool, where a member reads one date: "
                f'<gen type="date" of="{of.partition(".")[2]}" plus="…"/>.',
                at_line,
                at_column,
            )

        if of and of not in self.declared_order:
            at_line, at_column = _at(gen, "of")
            # The near name goes on its OWN line — `help:` above the `note:` — rather than being
            # folded into the front of the hint, where it read as part of the explanation.
            hint = (
                "A date is measured from a column that already exists, so the column it reads "
                "has to come first."
                if not self.declared_order
                else "Declared above: " + _candidates(self.declared_order) + "."
            )
            self._error(
                "TDC240",
                f'of="{of}" is not a sequence declared above this one',
                hint,
                at_line,
                at_column,
                _did_you_mean(closest_match(of, self.declared_order)),
            )

        # An offset prints through format= exactly as a drawn date does, and went unchecked:
        # format="YYY" printed 25Y on every row of a file `check` passed.
        self._check_date_format(gen, attrs)

    def _is_row_pool_field(self, name: str) -> bool:
        """Is ``name`` a field, declared above, of a pool built inside the rows?"""
        pool, _, field = name.partition(".")
        info = self.row_pools.get(pool)
        return info is not None and field in info.fields and name in self.declared_order

    def _check_distance_column(self, gen, column: str, plus: str) -> None:
        """``plus="Dur m"`` reads a column, and the same two rules hold for it as for ``of=``.

        It has to exist ABOVE this one, since the offset is built in declaration order, and it has
        to hold one number per row rather than a ``repeat=`` list. Both are TDC240, as for ``of=``.
        """
        at_line, at_column = _at(gen, "plus")
        if column in self.lists_in_reach:
            self._error(
                "TDC240",
                f'plus="{plus}" reads "{column}", which repeats — each cell holds a LIST of '
                "numbers",
                "A distance is one number per row. Drop repeat= on that column, or read another "
                "one.",
                at_line,
                at_column,
            )
            return
        if self._is_row_pool_field(column):
            self._error(
                "TDC240",
                f'plus="{plus}" reads "{column}", a field of a pool the row builds — each cell '
                "holds a LIST of numbers",
                "A distance is one number per row. Read a column of the row, or measure inside "
                "the pool, where a member reads one number.",
                at_line,
                at_column,
            )
            return
        if column in self.declared_order:
            return
        hint = (
            "plus= with a name reads how far from that column, row by row, so the column has to "
            'come first. A number is read as itself: plus="20m".'
        )
        if self.declared_order:
            hint += " Declared above: " + _candidates(self.declared_order) + "."
        self._error(
            "TDC240",
            f'plus="{plus}" reads "{column}", which is not a sequence declared above this one',
            hint,
            at_line,
            at_column,
            _did_you_mean(closest_match(column, self.declared_order)),
        )

    def _check_weight(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        weight = attrs.get("weight")
        if weight is None or not trim(weight):
            return
        line, column = _at(gen, "weight")
        if type_ != "file":
            self._error(
                "TDC211",
                f'"weight" applies to <gen type="file">, not type="{type_ or ""}"',
                "For inline values the equivalent is percent=. weight= reads the shares from a CSV "
                "column.",
                line,
                column,
            )
            return
        if not trim(attrs.get("column") or ""):
            self._error(
                "TDC212",
                '"weight" needs "column" — the weights live in a second CSV column',
                'Name both: column="name" weight="count".',
                line,
                column,
            )
        if attrs.get("order") is not None:
            self._error(
                "TDC213",
                '"weight" cannot be combined with "order" — that walks rows by position, not by '
                "share",
                "Drop one of them.",
                line,
                column,
            )

    def _check_imperfections(self, gen, attrs: dict[str, str], type_: str | None) -> None:
        """``missing="p"`` and ``anomaly="p"``: a probability, and something to spend it on.

        Both were parsed only where they are used, deep in the sequence builder, so ``check``
        called a config valid and the run then stopped on ``anomaly="10x"``. A check that passes
        what the very next command refuses is worse than no check. The generator keeps its own
        parse as a backstop, for callers who build a gen through the library without validating.

        The second half is a request that would be honoured and still do nothing. An anomaly
        multiplies the selected value by ``anomaly_factor``, so a ``value=`` list with no number
        anywhere in it has nothing to perturb and ten rows come back ordinary with no sign that
        30% of them were meant to be outliers. Only a ``type="text"`` list is judged: it is the
        only source whose whole candidate set is written in the config.
        """
        for key in ("anomaly", "missing"):
            raw = attrs.get(key)
            if raw is None or not trim(raw) or _is_probability(raw):
                continue
            line, column = _at(gen, key)
            self._error(
                "TDC242",
                f'{key}="{raw}" is not a probability — it must be a number in [0, 1]',
                'It is the share of values turned into outliers: anomaly="0.05" spikes one '
                "value in twenty."
                if key == "anomaly"
                else 'It is the share of values blanked: missing="0.1" empties one value in ten.',
                line,
                column,
            )

        self._check_factor_of_one(gen, attrs)

        raw = attrs.get("anomaly")
        if raw is None or not _is_probability(raw) or float(trim(raw)) == 0.0:
            return
        if ordering.prints_no_number(attrs):
            line, column = _at(gen, "anomaly")
            self._error(
                "TDC243",
                f'anomaly="{raw}" has nothing to perturb — a date printed as '
                f'"{attrs.get("format", "L")}" is not a number',
                "An anomaly multiplies a number by anomaly_factor, so a date comes back "
                "unchanged. For dates far from the others, give a <mix> a second range, or drop "
                "anomaly=.",
                line,
                column,
            )
            return
        if type_ != "text":
            return
        listed = attrs.get("value")
        if listed is None or not trim(listed):
            return
        # The one question every engine asks before it spikes, so the check cannot call a list
        # spikeable that the engines leave alone: `0x10`, `1e3` and `+7` are not.
        if any(imperfections.spikeable(trim(v)) is not None for v in listed.split(",")):
            return
        line, column = _at(gen, "anomaly")
        self._error(
            "TDC243",
            f'anomaly="{raw}" has nothing to perturb — no value in "{listed}" is a number',
            "An anomaly multiplies a numeric value by anomaly_factor, so a list of words comes "
            "back unchanged. Put the anomaly on a numeric generator, or drop it.",
            line,
            column,
        )

    def _check_factor_of_one(self, gen, attrs: dict[str, str]) -> None:
        """TDC329: ``anomaly_factor="1"`` multiplies every spiked value by one.

        No value moves, so the ``anomaly_flag`` column is ``false`` on every row: a column that
        looks dirtied and is not. A warning, not an error — the config runs, it just does nothing.
        Only 1 is named. Zero and a negative factor move every value but 0, so they are real
        anomalies however odd they look. The factor is read as a plain decimal, the one number
        shape all five implementations agree on, so ``1``, ``1.0`` and ``01`` are named and
        nothing that only one host's parser calls 1 is.
        """
        raw = attrs.get("anomaly_factor")
        if raw is None:
            return
        line, column = _at(gen, "anomaly_factor")
        if trim(raw) and not math.isfinite(numbers.plain_number(raw)):
            self._error(
                "TDC090",
                f'invalid anomaly_factor "{raw}" — expected a number',
                "",
                line,
                column,
            )
            return
        if imperfections.spikeable(trim(raw)) != 1:
            return
        self._warn(
            "TDC329",
            f'anomaly_factor="{raw}" leaves every value as it was',
            "A spike multiplies the value by anomaly_factor, so a factor of 1 changes nothing and "
            "anomaly_flag is false on every row. Use a factor other than 1, or drop anomaly=.",
            line,
            column,
        )

    def _check_case_and_order(self, gen, attrs: dict[str, str]) -> None:
        """``case=`` and ``order=`` take one of a short list, and nothing else."""
        transform = attrs.get("case")
        if transform is not None and not transforms.is_case_transform(transform):
            line, column = _at(gen, "case")
            self._error(
                "TDC190",
                f'unknown case "{transform}"',
                f"Supported: {', '.join(transforms.CASE_TRANSFORMS)}.",
                line,
                column,
            )
        order = attrs.get("order")
        if order is not None and order not in ("random", "sequential"):
            line, column = _at(gen, "order")
            self._error(
                "TDC191",
                f'unknown order "{order}"',
                "Supported: random (default), sequential.",
                line,
                column,
            )
        if order == "sequential":
            self._check_boolean_attr(gen.attr(), "cycle", lambda word: word in ("true", "false"))

    # ── shared shapes ───────────────────────────────────────────────────────────────────────

    def _check_all_unknown_attrs(self, elements, inside_compute: bool = False) -> None:
        """Every attribute on every tag below, against what that tag reads — in document order.

        A single pass rather than a call at each site the walk visits: a tag reached by a path
        nobody thought to hook kept its silence, which is the very failure being fixed.
        """
        for child in elements:
            data = child.dataElement()
            if data is not None:
                self._check_closed_tag_attrs("data", data.attr(), _line(data), _column(data))
                continue
            table = child.mapElement()
            if table is not None:
                self._check_closed_tag_attrs("map", table.attr(), _line(table), _column(table))
                continue
            node = child.openCloseElement() or child.selfClosingElement()
            if node is None:
                continue
            tag = node.name.text
            # `<group>` is two tags: lines repeated together in the output, and digits grouped
            # inside a `<compute>`, whose `size=`/`sep=` the compute check reads.
            compute = inside_compute or tag == "compute"
            if tag == "gen":
                self._check_gen_attributes(node)
            elif not (compute and tag == "group"):
                self._check_closed_tag_attrs(tag, node.attr(), _line(node), _column(node))
            if child.openCloseElement() is not None:
                self._check_all_unknown_attrs(_elements(node), compute)

    def _check_closed_tag_attrs(self, tag: str, attrs, line: int, column: int) -> None:
        """Every attribute on a closed tag, checked against what that tag actually reads."""
        known = CLOSED_TAG_ATTRIBUTES.get(tag)
        if known is None:
            return
        for key in _attrs(attrs):
            if key not in known:
                where = _at_attrs(attrs, key, line, column)
                # An attribute with a check of its OWN is not also an unknown one. `repeat=` on
                # a <mix> has TDC196, which says the useful thing -- a mix picks one BRANCH, so
                # there is no list for repeat= to make -- and this pass reported TDC015 ahead of
                # it. Both were emitted; only the first is read, and the first says "typo",
                # sending someone to look for the correct spelling of an attribute a <mix> is
                # never going to have.
                if f"{tag}:{key}" in _HAS_ITS_OWN_REFUSAL:
                    continue
                # An attribute written on the wrong TAG has a sentence of its own too, not only one
                # written on a <gen>: `percent=` on a <switch> is not a misspelling, and "Attributes
                # of <switch>: comment, name, on" leaves the reader to work out for themselves that
                # shares belong to a <mix>.
                misplaced = _MISPLACED.get(f"{tag}:{key}")
                self._error(
                    "TDC015",
                    f'<{tag}> has no "{key}" attribute',
                    misplaced or f"Attributes of <{tag}>: {_candidates(sorted(known))}.",
                    where[0],
                    where[1],
                    "" if misplaced else _did_you_mean(closest_match(key, known)),
                )

    def _check_case_gen_if(self, gen_el) -> None:
        """``if=`` on a ``<gen>`` inside a ``<case>`` — accepted by the grammar, read by nothing.

        A case body is several parts JOINED into one value, so a condition on one part has no
        answer to give: if it were false, the part would have to become something, and there is
        no honest candidate. Nor can the branch carry it: a ``<mix>`` picks its case by share and a
        ``<switch>`` by key (TDC128). It used to be accepted and ignored, so the value appeared on
        EVERY row — including the ones the condition excluded.
        """
        if _attrs(gen_el.attr()).get("if") is None:
            return
        line, column = _at(gen_el, "if")
        self._error(
            "TDC269",
            "if= is not read on a <gen> inside a <case>: a case body is several parts joined, "
            "so a condition on one part has no value to fall back to",
            "Move the <gen> into a <sequence> of its own, above this one, where a false condition "
            "falls through to the next <gen>, and name it in the case: <data>${{Name}}</data>.",
            line,
            column,
        )

    def _check_case_gen_flag(self, gen_el) -> None:
        """A ``<gen>`` written inside a ``<case>``.

        ``anomaly_flag="NAME"`` mints a ground-truth column beside a sequence's value. A case
        body is a CONCATENATION of parts, so a flag written on one part describes that part
        rather than the row, and there is no honest column to mint. ``<mix flag="NAME">`` asks
        the same question where it has an answer. Until this check the attribute was accepted
        here and did nothing, and the only sign was ``${{NAME}}`` reaching the data as literal
        characters.
        """
        flag = _attrs(gen_el.attr()).get("anomaly_flag")
        if flag is None:
            return
        # Declared even though it is refused, so `${{NAME}}` does not raise TDC193 on top of the
        # real error and send the reader after the wrong thing.
        if trim(flag):
            self._declare(trim(flag))
        line, column = _at(gen_el, "anomaly_flag")
        self._error(
            "TDC246",
            f'anomaly_flag="{trim(flag)}" is not read on a <gen> inside a <case>',
            "A case body is several parts joined, so a flag on one part does not describe the "
            'row. Put flag="NAME" on the <mix> instead, or move the <gen> into a <sequence> of '
            "its own.",
            line,
            column,
        )

    def _check_case_condition(self, case_el, in_switch: bool) -> None:
        """``if=`` or ``default=`` on a ``<case>`` reads as a condition, and nothing reads it.

        ``<case if="Age < 18">`` looks like if/elif/else and silently hands out cases by share (a
        ``<mix>``) or by key (a ``<switch>``) — wrong data that looks plausible. The reference has
        refused both since the trap was found; this port accepted them until 0.3.7.
        """
        attrs = _attrs(case_el.attr())
        for bad in ("if", "default"):
            if bad not in attrs:
                continue
            line, column = _at(case_el, bad)
            if in_switch:
                self._error(
                    "TDC128",
                    f'"{bad}" on <case> is not supported — <switch> selects by the "is" key, not '
                    "by condition",
                    'Match keys go in `is` (e.g. is="US|CA"). For condition-driven values use '
                    '<gen if="…"> in a <sequence>.',
                    line,
                    column,
                )
            else:
                self._error(
                    "TDC128",
                    f'"{bad}" on <case> is not supported — <mix> picks cases by percentage, not by '
                    "condition",
                    "Case selection is random (Hamilton distribution over `percent`), not "
                    'conditional. For condition-driven values use a <sequence> with <gen if="…"> '
                    "branches. See the <mix> page in the documentation.",
                    line,
                    column,
                )

    def _check_case_body(self, case_el) -> None:
        """What may sit inside a ``<case>``: literal text, one generator, or a nested mix.

        A nested mix is checked as a nested one — it contributes a value to the column around it
        and has nowhere of its own to put a flag.
        """
        for child in _elements(case_el):
            map_el = child.mapElement()
            if map_el is not None:
                # A <map> is a switch's, and inside a <case> it is misplaced — not unknown.
                self._error(
                    "TDC013",
                    "<map> is not allowed directly inside <case>",
                    f"{PLACEMENT_HINTS['map']} Allowed inside <case>: "
                    f"{_candidates(sorted(CASE_CHILDREN))}.",
                    _line(map_el),
                    _column(map_el),
                )
                continue
            data = child.dataElement()
            if data is not None:
                self._check_interpolation_filters(
                    _data_text(data), data.start.line, data.start.column
                )
                self._check_case_data_attrs(data)
                # A `${{Name}}` here reads the row the case is on.
                self.pending_case_data.append(
                    (
                        len(self.diagnostics),
                        _data_text(data),
                        _line(data),
                        _column(data),
                        self._names_here(),
                    )
                )
                continue
            # A generator is judged where it stands, as a whole: a later sibling's complaint comes
            # after this one's, as the reference walks the body.
            self_closing = child.selfClosingElement()
            if self_closing is not None and self_closing.name.text == "gen":
                self._check_gen(self_closing, "case")
                continue
            open_el = child.openCloseElement()
            if open_el is not None and open_el.name.text == "mix":
                self._check_mix(open_el, False)
                continue
            if open_el is not None and open_el.name.text == "switch":
                # A `<switch>` inside a `<case>` looks its subject up over the rows of that
                # branch. Held to every rule the env-level form is, except that it has no name.
                self._check_switch(open_el, named=False)
                continue
            if open_el is not None and open_el.name.text == "gen":
                self._check_gen(open_el, "case")
                continue
            node = open_el if open_el is not None else self_closing
            if node is None:
                continue
            name = node.name.text
            self._error(
                "TDC125",
                f'unknown child of <case>: "<{name}>"',
                f"Allowed inside <case>: {_candidates(sorted(CASE_CHILDREN))}.",
                _line(node),
                _column(node),
                _did_you_mean(f"<{near}>" if (near := closest_match(name, CASE_CHILDREN)) else ""),
            )

    def _warn_inferred_zeros(self, mask: str, value: str, line: int, column: int) -> None:
        """A value that is declared and can never be drawn.

        A warning rather than a refusal: the run is well defined and somebody may want exactly
        this. What is not acceptable is saying it in silence.
        """
        values = [trim(s) for s in value.split(",")]
        try:
            zeros = percent_mask.inferred_zeros(mask, len(values))
        except percent_mask.MaskError:
            return  # already reported by the check above
        if not zeros:
            return
        named = ", ".join(f'"{values[i]}"' for i in zeros)
        plural = "a value that is" if len(zeros) == 1 else "values that are"
        self._warn(
            "TDC301",
            f"percent leaves {named} at 0% — {plural} declared and never drawn",
            "A percent shorter than the list is fine: what is left over goes to the positions "
            "you did not write. Here the ones you did write already total 100, so there is "
            "nothing left. Give it the share you meant, drop it from value=, or write the 0 "
            "yourself to say you meant it.",
            line,
            column,
        )

    def _check_percent_mask(
        self,
        mask: str | None,
        value_count: int,
        codes: tuple[str, str, str],
        line: int,
        column: int,
    ) -> bool:
        """A percent mask, checked against how many things it is dividing. True when it holds.

        Three different mistakes get three different codes, because they call for three different
        fixes: the wrong number of entries, an entry that is not a share, and shares that do not
        add up. ``codes`` is the trio for length, number and sum, in that order — ``<gen>``,
        ``<mix>`` and ``<switch>`` each have their own.
        """
        if mask is None:
            return True
        try:
            percent_mask.expand(mask, value_count)
        except percent_mask.MaskError as e:
            code = {
                percent_mask.Kind.LENGTH: codes[0],
                percent_mask.Kind.NUMBER: codes[1],
                percent_mask.Kind.SUM: codes[2],
            }[e.kind]
            # The sentence follows the CODE, not the kind of mask error: a `<mix>` percent mask is
            # checked against its <case> children and a number's against its value list, so "filled
            # positions split the remaining percent" is an answer to the second question only. One
            # sentence for both told a reader with too many mix percentages about positions that are
            # not there.
            hint = {
                "TDC121": "The mix percent mask must have no more entries than there are "
                "<case> children.",
                "TDC051": "Percent masks may be shorter than value only when missing positions "
                "can be inferred. They may never be longer than value.",
            }.get(
                code,
                "Filled positions must be non-negative numbers. Empty positions split the "
                "remaining percent equally.",
            )
            self._error(code, str(e), hint, line, column)
            return False
        except ValueError as e:
            self._error(codes[2], str(e), "", line, column)
            return False
        return True

    def _check_map_rows(self, element, subject: list[str] | None = None) -> int:
        """A ``<map>`` body: one ``KEY:VALUE`` per row. Returns how many rows are entries.

        Entries are separated by commas, and a row with no colon is not a mapping — it would
        otherwise become a key with no value, silently absent from the table the switch reads. A
        warning rather than an error: the rest of the table still works, and the run is worth
        finishing.

        A key the subject never produces is the ``<map>`` half of the question ``<case is=>``
        answers: within an entry keys are split on ``|``, so ``a:1, zzz:2`` is two entries and
        ``zzz`` is the one no row reaches.
        """
        content = getattr(element, "mapContent", None)
        if content is None or not callable(content) or content() is None:
            return 0
        line = element.start.line
        column = element.start.column
        entries = 0
        for row in content().getText().split(","):
            trimmed = trim(row)
            if not trimmed:
                continue
            if ":" not in trimmed:
                self._warn(
                    "TDC136",
                    f'malformed <map> row "{trimmed}" — expected KEY:VALUE',
                    'Each entry is KEY:VALUE, entries separated by commas, multi-key via "|" '
                    "(US|CA:USD).",
                    line,
                    column,
                )
                continue
            entries += 1
            if not subject:
                continue
            known = set(subject)
            for key in (trim(k) for k in trimmed[: trimmed.index(":")].split("|")):
                if not key or key in known:
                    continue
                self._warn(
                    "TDC216",
                    f'<map> key "{key}" is not a value the subject produces — this entry is '
                    "never used",
                    f"The subject produces: {', '.join(sorted(known))}.",
                    line,
                    column,
                )
        return entries

    def _check_case_keys_reachable(self, case_el, raw: str, subject: list[str] | None) -> None:
        """A ``<case is="…">`` key the subject can never produce — a warning, as TDC216 is.

        Two shapes arrive here and they deserve different words. ``is="99"`` is a key outside the
        list, usually a typo. ``is="7,8"`` is a COMMA where the separator is ``|`` — not a typo
        at all, since every other list in the language is comma-separated, and every row falls
        through to ``<default>`` in a file that looks plausible. The comma is not quietly accepted
        as a second separator (a key may contain one), so it is named instead.
        """
        if not subject:
            return
        known = set(subject)
        line, column = _at(case_el, "is")
        for key in (trim(k) for k in raw.split("|")):
            if not key or key in known:
                continue
            parts = [trim(p) for p in key.split(",") if trim(p)]
            comma = len(parts) > 1 and all(p in known for p in parts)
            self._warn(
                "TDC216",
                f'is="{key}" separates its keys with a comma, and <case> separates them with '
                '"|" — this branch matches no row'
                if comma
                else f'is="{key}" is not a value the subject produces — this branch matches no row',
                f"The subject produces: {', '.join(sorted(known))}.",
                line,
                column,
                f'did you mean is="{"|".join(parts)}"?' if comma else "",
            )

    def _check_data_type(self, body, line: int, column: int) -> None:
        """``type=`` on a ``<data>``: parsable, and on a piece that is actually a column.

        A type on an unnamed ``<data>`` is a request that does nothing — only a named one becomes
        a column, so the declaration would be quietly dropped.
        """
        attrs = _attrs(body.attr())
        raw_type = attrs.get("type")
        if raw_type is None:
            return
        where = _at_attrs(body.attr(), "type", line, column)
        # The type itself first, as the reference reads it: a type no column can have is the
        # mistake whether or not the piece is named.
        try:
            column_type.parse_output(raw_type)
        except ValueError as e:
            self._error(
                "TDC194",
                str(e),
                "Supported: bool, int32, int64, double, string, date, timestamp, decimal(p,s), "
                "uuid, json — plus |null, and []T for a list (e.g. []int64, []string|null).",
                where[0],
                where[1],
            )
            return
        name = attrs.get("name")
        if name is None or not trim(name):
            self._error(
                "TDC194",
                f'type="{raw_type}" has no name — only a named <data> becomes a column',
                'Add name="…" to export this as a typed column, or drop type=.',
                where[0],
                where[1],
            )

    # ── block ───────────────────────────────────────────────────────────────────────────────

    def _check_fixtures(self, env) -> None:
        """The lines and groups of every fixture, checked as a block's are.

        Nothing did that before, in any of the five. A ``${{Missing}}`` in a header was printed as
        written, a condition that does not parse passed ``check``, and a name a condition misspelt
        read as a word. Run after ``<env>``, so every sequence a fixture may name is declared.
        """
        for child in _elements(env):
            fixture = child.openCloseElement()
            if fixture is not None and fixture.name.text in FIXTURE_TAGS:
                self._check_items(fixture, fixture.name.text, _OutputScope(fixture=True))

    def _check_block(self, block) -> None:
        self._check_items(block, "block", _OutputScope())

    def _check_items(self, container, parent: str, scope: _OutputScope) -> None:
        """The ``<line>``s and ``<group>``s of a block or a group; anything else is misplaced.

        Each child where it stands, as the reference walks them: a misplaced tag between two lines
        is reported between their complaints. A fixture's structure is the ``<env>`` walk's to
        judge, so inside one only its lines and groups are looked at.
        """
        for child in _elements(container):
            open_el = child.openCloseElement()
            tag = None if open_el is None else open_el.name.text
            if tag in ("line", "group"):
                # each= first, for a line and a group alike, then what the element itself says.
                each = _attrs(open_el.attr()).get("each")
                if each is not None:
                    self._check_each_attr(open_el, trim(each))
                if tag == "line":
                    self._check_line(open_el, scope)
                else:
                    self._check_group(open_el, scope)
                continue
            if not scope.fixture:
                # Everything else is misplaced, a self-closing <line/> and a <data> included.
                self._check_child(child, parent, frozenset(), "TDC013", shown=BLOCK_CHILDREN)

    def _check_group(self, group, scope: _OutputScope) -> None:
        """``<group each="…" if="…">`` — several lines as one unit.

        Its ``each=`` is checked as a line's is (TDC206, TDC207). Its ``if=`` reads the scope around
        it and the element it walks, but not its own positions, which count the elements that
        ``if=`` keeps. And no typed column may sit anywhere inside: a group repeats its lines or
        drops them as a whole, and a column has one cell per record either way (TDC209).
        """
        each = _attrs(group.attr()).get("each")
        each_name = None if each is None else trim(each)
        condition = _attrs(group.attr()).get("if")
        if condition is not None:
            where = _at_attrs(group.attr(), "if", _line(group), _column(group))
            self._check_if_expression(condition, where[0], where[1])
            self._defer_expression(
                condition,
                where[0],
                where[1],
                scope.each or each is not None,
                extra=scope.names | self._each_names(each_name, for_if=True),
                withheld=_position_names(each_name) - scope.names if each_name else frozenset(),
            )
        column_name = _first_named_data(group)
        if column_name is not None:
            self._error(
                "TDC209",
                f'a named <data name="{column_name}"> cannot sit inside a <group>',
                "A group prints its lines several times or drops them all, and a typed column has "
                "one cell per record either way. Keep typed columns on lines outside the group.",
                _line(group),
                _column(group),
            )
        self._check_items(
            group,
            "group",
            _OutputScope(
                scope.names | self._each_names(each_name, for_if=False),
                scope.walked + ((each_name,) if each_name else ()),
                scope.each or each is not None,
                scope.fixture,
            ),
        )

    def _check_line(self, line_el, scope: _OutputScope) -> None:
        """A ``<line>`` holds text, and only text.

        The block describes the shape of the output, not where values come from. A generator placed
        here would produce a value nothing else could reference, and a construct like a switch
        would be building a column in the middle of a layout.
        """
        # `if=` sits on the <line> as well as on each <data> inside it, and an unparsable one has
        # to be caught in both places or a whole line silently never renders.
        # `_item` and `_item_id` exist only while a line walks a list, and both the line's own
        # condition and every <data> inside it may name them.
        each = _attrs(line_el.attr()).get("each")
        each_name = None if each is None else trim(each)
        walks_a_list = each is not None or scope.each
        # What a walked pool or list publishes: every <data> may read the positions, and the
        # line's own if= may not, because the positions count the lines that if= lets through.
        # The groups around the line add what THEY walk.
        line_names = scope.names | self._each_names(each_name, for_if=False)
        if walks_a_list:
            line_names |= {"_item", "_item_id"}
        walked = scope.walked + ((each_name,) if each_name else ())
        line_condition = _attrs(line_el.attr()).get("if")
        if line_condition is not None:
            where = _at_attrs(line_el.attr(), "if", _line(line_el), _column(line_el))
            self._check_if_expression(line_condition, where[0], where[1])
            self._defer_expression(
                line_condition,
                where[0],
                where[1],
                walks_a_list,
                extra=scope.names | self._each_names(each_name, for_if=True),
                withheld=_position_names(each_name) - scope.names if each_name else frozenset(),
            )
            # The same rule as a <data if=>, one level up: a conditional <line> that holds a typed
            # column. The column is collected once per card either way, so the condition would
            # be dropped. Once per line, at the condition, not once per column.
            named = next(
                (
                    n
                    for c in _elements(line_el)
                    if (d := c.dataElement()) is not None
                    and (n := trim(_attrs(d.attr()).get("name") or ""))
                ),
                None,
            )
            if named is not None:
                self._error(
                    "TDC209",
                    f'<line if="\u2026"> holds the typed column <data name="{named}">, so '
                    "the condition cannot be honoured",
                    _CONDITIONAL_COLUMN_HINT,
                    where[0],
                    where[1],
                )

        for child in _elements(line_el):
            data = child.dataElement()
            if data is not None:
                if not _has_body(data):
                    continue
                self._check_data(data, walks_a_list, line_names, _line(line_el), _column(line_el))
                # The <data> element, not the <line> around it: several <data> pieces can share a
                # line, and pointing at the line would name the wrong one whenever they do.
                text = _data_text(data)
                for message, hint in json_lists.check(text, self.list_separators, walked):
                    self._warn("TDC312", message, hint, data.start.line, data.start.column)
                self.line_names = line_names
                try:
                    self._check_interpolation_refs(text, data.start.line, data.start.column)
                finally:
                    self.line_names = frozenset()
                self._check_row_pool_list_refs(text, walked, data)
                continue
            if scope.fixture:
                continue  # a fixture's structure is checked during the <env> walk
            node = child.openCloseElement() or child.selfClosingElement()
            tag = None if node is None else node.name.text
            if tag == "gen":
                self._error(
                    "TDC131",
                    "a <gen> is not allowed inside <line> — the output block is for formatting "
                    "only",
                    "Declare a named <sequence> in <env> and reference it here with ${{Name}}. "
                    "See https://nickliapin.github.io/tdcv2/docs/core-concepts/sequences",
                    _line(node),
                    _column(node),
                )
            elif tag in ("mix", "switch"):
                self._error(
                    "TDC132",
                    f"a <{tag}> is not allowed inside <line> — the output block is for formatting "
                    "only",
                    "Declare it in <env> and reference it here with ${{Name}}. See https://nickliapin.github.io/tdcv2/docs/constructs/mix",
                    _line(node),
                    _column(node),
                )
            else:
                # A <case>, a <map>, a <default>, or an invented tag: misplaced.
                self._check_child(child, "line", frozenset(), "TDC013", shown=LINE_CHILDREN)

    def _check_data(
        self, data, walks_a_list: bool, names: frozenset[str], line: int, column: int
    ) -> None:
        """What one ``<data>`` says about itself, wherever it stands — a line's, or a case's.

        Its filters, its declared column type, and its condition, in the reference's order. The
        names it reads are answered separately: inside ``<env>`` they may be declared below it.
        """
        self._check_interpolation_filters(_data_text(data), data.start.line, data.start.column)
        self._check_data_type(data, line, column)
        condition = _attrs(data.attr()).get("if")
        if condition is None:
            return
        where = _at_attrs(data.attr(), "if", line, column)
        # A named <data> declares a typed output COLUMN, and a column has one cell per card —
        # the columnar writer collects it whether or not the line was rendered, so the condition
        # was dropped and the typed file disagreed with the text rendering of the same config.
        column_name = trim(_attrs(data.attr()).get("name") or "")
        if column_name:
            self._error(
                "TDC209",
                f'<data name="{column_name}"> declares a typed column, so its if= cannot be '
                "honoured",
                _CONDITIONAL_COLUMN_HINT,
                where[0],
                where[1],
            )
        self._check_if_expression(condition, where[0], where[1])
        self._defer_expression(condition, where[0], where[1], walks_a_list, extra=names)

    def _not_a_list_hint(self, name: str) -> str:
        """What to do about a name that holds no list: the reason depends on what the name is."""
        for pool, info in self.row_pools.items():
            if any(f"{pool}.{field}" == name for field in info.fields):
                return (
                    f'It is a field of a pool. A line walks the pool itself, each="{pool}", and '
                    "prints its fields."
                )
        for field in self.lists_in_rows:
            if field.startswith(f"{name}."):
                return f'The list is in one of its fields: each="{field}".'
        if name in self.lists_in_text:
            return (
                "Its list stands beside other parts, and together they make one text. Leave the "
                "<gen> with repeat= alone in its <sequence> or <case>."
            )
        return 'Add repeat= to its <gen>, e.g. <gen … repeat="1..5"/>, or drop each=.'

    def _check_each_attr(self, element, each_name: str | None) -> None:
        """``each=`` on a line or a group: it has to name a list or a pool."""
        line, column = _at(element, "each")
        if not each_name:
            self._error(
                "TDC206",
                'each="" names no sequence',
                'Point it at a repeating sequence, <line each="Orders">, or at a pool, '
                '<line each="Doctors">.',
                line,
                column,
            )
        elif each_name not in self.declared_names and each_name not in self.pool_fields:
            # Nothing by that name: the line would print nothing at all, and an empty child
            # table is the quietest way a config can be wrong.
            self._error(
                "TDC206",
                f'each="{each_name}" — no sequence or pool with that name',
                'The name must match a repeating <sequence name="…"> declared in <env>, or a '
                '<pool name="…">.',
                line,
                column,
            )
        elif each_name in self.declared_names and each_name not in self.lists_in_rows:
            # Walking a scalar would emit one line and look like it worked, which is the kind
            # of near-miss that survives review.
            self._error(
                "TDC207",
                f'each="{each_name}" — that sequence holds one value, not a list',
                self._not_a_list_hint(each_name),
                line,
                column,
            )
        else:
            # A typed column is collected once per record, and an each= line emits several —
            # a list's elements or a pool's records alike. The two cannot both be true, so
            # the column would silently take whichever came last.
            for child in _elements(element):
                data = child.dataElement()
                if data is None or not _has_body(data):
                    continue
                column_name = _attrs(data.attr()).get("name")
                if column_name is not None and trim(column_name):
                    self._error(
                        "TDC209",
                        f'a named <data name="{column_name}"> cannot sit inside an each= line',
                        "Typed columns are collected once per card. For columnar output keep "
                        'the list as a list column (type="[]…"); each= is for text and SQL.',
                        line,
                        column,
                    )
                    break

    def _each_names(self, each_name: str | None, *, for_if: bool) -> frozenset[str]:
        """The names an ``each`` line may read besides the run's own.

        The walked name's positions (``Doctors._last``) and — walking a pool — every field of its
        records. The line's own ``if=`` gets the fields without the positions, which count the
        lines that ``if=`` lets through and so cannot be what decides them. ``_item`` and
        ``_item_id`` are not here: the ``each`` flag of a deferred condition already admits them.
        """
        if not each_name:
            return frozenset()
        names: set[str] = set()
        if not for_if:
            names |= _position_names(each_name)
        if each_name not in self.declared_names:
            names.update(f"{each_name}.{f}" for f in self.pool_fields.get(each_name, []))
        return frozenset(names)

    def _check_interpolation_refs(self, text: str, line: int, column: int) -> None:
        """Every ``${{…}}`` in a ``<data>``: the name has to exist.

        A name nobody declared is printed literally, so a typo reaches the output looking like
        data. Checked after the filters of the same ``<data>``, as the reference checks them — the
        filters while the walk passes, the names once every name is known.
        """
        if self.custom_inject:
            return
        for m in _INTERPOLATION.finditer(text):
            parts = m.group(1).split("|")
            name = trim(parts[0])
            if name in self.pool_references:
                # A reference draws a whole MEMBER, so it has no single value to print. Without
                # this it reached the output as literal text: a name that exists, resolves to
                # nothing, and says nothing.
                # Declaration order, as the reference lists a member's fields.
                fields = self._fields_of(name)
                shown = ", ".join(f"${{{{{name}.{f}}}}}" for f in fields)
                self._error(
                    "TDC229",
                    f'"{name}" draws a whole member from a pool — it has no value of its own to '
                    "print",
                    f"Read one of its fields: ${{{{{name}.field}}}}."
                    if not fields
                    else f"Read a field: {shown}.",
                    line,
                    column,
                )
                continue
            if (
                name
                and name not in self.declared_names
                and name not in self.line_names
                and not checks.is_row_builtin(name)
            ):
                # A dot with a KNOWN root is a field mistake, and saying so beats repeating the
                # whole reference back: the reader already knows the sequence exists. Collapsed
                # into "is not a declared sequence", the message sent someone to <env> to declare
                # a `P` that is declared right there — the field name is the typo, and it is the
                # likelier of the two, because a sequence name is written once in <env> while
                # field names are invented as you go.
                dot = name.find(".")
                root = name if dot < 0 else name[:dot]
                if dot >= 0 and (root in self.declared_names or checks.is_row_builtin(root)):
                    # Declaration order, not set order: the reference lists a compound's fields
                    # the way the config writes them, and a reader matching the note against the
                    # <sequence> above reads down the same list.
                    fields = [
                        n[len(root) + 1 :]
                        for n in self.declared_fields
                        if n.startswith(f"{root}.") and n in self.declared_names
                    ]
                    fields += [p for p in _POSITIONS if f"{root}.{p}" in self.line_names]
                    near = closest_match(name[dot + 1 :], fields)
                    self._error(
                        "TDC193",
                        f'"{name}" — "{root}" has no fields, so this would be printed literally'
                        if not fields
                        else f'"{name}" is not a field of "{root}" — it would be printed literally',
                        f"Reference it as ${{{{{root}}}}}. Only a compound or composed <sequence> "
                        "has fields to address after a dot — a <mix>, a <switch> and a built-in "
                        "have none."
                        if not fields
                        else f'Fields of "{root}": {", ".join(fields)}.',
                        line,
                        column,
                        _did_you_mean(f"{root}.{near}" if near else ""),
                    )
                else:
                    self._error(
                        "TDC193",
                        f'"{name}" is not a declared sequence — it would be printed literally',
                        "Declare it in <env>, or set a different inject= pattern if you really "
                        "want the text ${{…}} in the output.",
                        line,
                        column,
                        _did_you_mean(
                            closest_match(
                                root,
                                [
                                    *self.declared_names,
                                    *_ROW_BUILTIN_ORDER,
                                    *sorted(self.line_names),
                                ],
                            )
                        ),
                    )

    def _check_interpolation_filters(self, text: str, line: int, column: int) -> None:
        """Every ``${{…|filter}}`` in a ``<data>``: a filter that exists, and its argument.

        An unknown filter is simply ignored, so the value comes out unformatted and correct enough
        to pass a glance.
        """
        if self.custom_inject:
            return
        for m in _INTERPOLATION.finditer(text):
            for filter_text in interpolate.filter_texts(m.group(1)):
                colon = filter_text.find(":")
                kind = trim(filter_text if colon < 0 else filter_text[:colon])
                arg = None if colon < 0 else filter_text[colon + 1 :]
                # A mask with no pattern has nothing to keep, and the engine answered that
                # literally: it returned the empty string and the column came out blank. Every
                # other bare filter is a whole transform on its own — `upper`, `trim`, `csv` —
                # so this one reads like them and is not.
                if kind == "mask" and (arg is None or not trim(arg)):
                    self._error(
                        "TDC256",
                        'the "mask" filter needs a pattern — ${{X|mask}} empties the column',
                        "Write the pattern after a colon: ${{X|mask:xxx-xx}}. `x` keeps a "
                        "character, `w` keeps a whole word, `*` hides one — see the masks guide.",
                        line,
                        column,
                    )
                    continue
                # The same parse the `mask=` attribute gets. Written as a filter it was reaching
                # the renderer unchecked, which is how a bad index aborted a run with no position.
                if kind == "mask" and arg is not None:
                    try:
                        mask_mod.apply_mask(arg, "")
                    except ValueError as err:
                        self._error(
                            "TDC199",
                            str(err),
                            'Indices are 0-based; ranges use "..", e.g. mask:x[0..3] or '
                            "mask:w[-1], w[0].",
                            line,
                            column,
                        )
                    continue
                if kind and not checks.is_known_filter(kind):
                    self._error(
                        "TDC192",
                        f'unknown interpolation filter "{kind}"',
                        f"Supported: {', '.join(transforms.FILTER_NAMES)}.",
                        line,
                        column,
                    )
                    continue
                # The name is known. Now the part after the colon, which reached the renderer
                # unread until TDC273/TDC274/TDC275.
                self._check_filter_arg(kind, arg, line, column)

    # Filters whose whole job is the transform; an argument reaches nothing.
    _NO_ARGUMENT_FILTERS = ("trim", "sql", "upper", "lower", "capitalize", "title")

    @staticmethod
    def _whole_number(text: str) -> int | None:
        """``-3``, ``0``, ``12`` — nothing else. ``int()`` alone accepts ``1_0`` and ``+5``."""
        stripped = trim(text)
        body = stripped[1:] if stripped.startswith("-") else stripped
        return int(stripped) if body.isdigit() and body.isascii() else None

    def _check_filter_arg(self, kind: str, arg: str | None, line: int, column: int) -> None:
        """The ARGUMENT of an interpolation filter — the part after the colon.

        The filter NAME has been checked since TDC192, and a mask pattern since TDC199/TDC256.
        The argument of every other filter reached the renderer unread, and the renderer is
        lenient by design: ``apply_group`` returns the value untouched when the size is not a
        usable number, ``apply_compact`` when the base is outside 2..36. That leniency is right
        at render time — one bad row must not abort a million-row run — but it means the config
        says one thing and the output does another, with nothing said anywhere.

        Not refused, deliberately: ``group`` and ``compact`` with no argument (both have a
        documented default), ``csv:;`` (the delimiter is accepted and ignored on purpose), and a
        negative ``slice`` index. Only a from/to pair of the SAME sign can be proven empty; with
        mixed signs the answer depends on the value's length, and a refusal has to be a proof.
        """
        if kind in self._NO_ARGUMENT_FILTERS and arg is not None:
            self._error(
                "TDC274",
                f'the "{kind}" filter takes no argument — ":{arg}" is read by nothing',
                f"Write ${{{{X|{kind}}}}}. Chain filters with more pipes instead: "
                f"${{{{X|trim|{kind}}}}}.",
                line,
                column,
            )
            return
        # A list is split without its spaces, so `json: ` is as empty as `json:`.
        if kind == "json" and arg is not None and not trim(arg):
            self._error(
                "TDC273",
                'the "json" filter has a colon and no separator after it',
                "Write ${{X|json}} for one value — a quoted string, or null when empty — and "
                '${{X|json:;}} for a list joined with ";", which comes out as a JSON array.',
                line,
                column,
            )
            return
        if kind == "replace" and (arg is None or arg == "" or arg.startswith(",")):
            self._error(
                "TDC275",
                'the "replace" filter needs something to look for — ${{X|replace}} changes nothing',
                "Write both parts: ${{X|replace:from,to}}. Leave the second empty to delete: "
                "${{X|replace:-,}}.",
                line,
                column,
            )
            return
        if kind == "slice":
            if arg is None or not trim(arg):
                self._error(
                    "TDC273",
                    'the "slice" filter needs a start index — ${{X|slice}} keeps the whole value',
                    "Write ${{X|slice:0,4}} for the first four characters, or ${{X|slice:-3}} "
                    "for the last three. Indices are 0-based and the end is exclusive.",
                    line,
                    column,
                )
                return
            parts = arg.split(",")
            start = self._whole_number(parts[0])
            raw_to = parts[1] if len(parts) > 1 else None
            end = None if raw_to is None or not trim(raw_to) else self._whole_number(raw_to)
            if start is None or (raw_to is not None and trim(raw_to) and end is None):
                self._error(
                    "TDC273",
                    f'"slice:{arg}" is not a pair of indices — the value comes out unsliced',
                    "Indices are whole numbers, 0-based, end exclusive: ${{X|slice:0,4}}. A "
                    "negative index counts from the end: ${{X|slice:-3}}.",
                    line,
                    column,
                )
                return
            # Same sign, so the ORDER is decidable without knowing the value's length.
            if end is not None and (start >= 0) == (end >= 0) and start > end:
                self._error(
                    "TDC273",
                    f'"slice:{arg}" ends before it starts — the column comes out empty',
                    f"Swap them: ${{{{X|slice:{end},{start}}}}}. The end is exclusive, so 0,4 is "
                    "four characters.",
                    line,
                    column,
                )
            return
        if kind == "group" and arg:
            size = self._whole_number(arg.split(",")[0])
            if size is None or size <= 0:
                self._error(
                    "TDC273",
                    f'"group:{arg}" is not a group size — the value comes out ungrouped',
                    "The size is a whole number above zero, counted from the RIGHT: "
                    "${{X|group:3}} \u2192 1 234 567. A separator follows it: ${{X|group:4,-}}.",
                    line,
                    column,
                )
            return
        if kind == "compact" and arg:
            base = self._whole_number(arg)
            if base is None or base < 2 or base > 36:
                self._error(
                    "TDC273",
                    f'"compact:{arg}" is not a base between 2 and 36 — the number comes out '
                    "unchanged",
                    "The base is a whole number from 2 to 36; 36 is the default and the "
                    "shortest. Base 1 has no digits to write with, and there are only 36 "
                    "letters and digits.",
                    line,
                    column,
                )

    def _check_missing_when(self, gen, attrs: dict[str, str]) -> None:
        """``missing_when="…"`` — the condition that turns MCAR into MAR or MNAR.

        Only the two STRUCTURAL mistakes are raised here. The expression itself takes the road
        every other condition takes: the syntax check, then the deferred name pass that reports
        a word which looks like a column and is not. Writing a second name rule here would have
        been the easy thing and the wrong one — ``if="Tier == hi"`` proves a bare word is a legal
        literal, and a rule invented here would refuse configs the language accepts elsewhere.
        """
        when = attrs.get("missing_when")
        if when is None:
            return
        where = _at_attrs(gen.attr(), "missing_when", *_at(gen, "missing_when"))
        if not trim(when):
            self._error(
                "TDC303",
                'missing_when="" is empty — it decides which rows may go missing',
                'Give it a condition (missing_when="Age < 30"), or drop it: without one every '
                "row is eligible, which is MCAR.",
                where[0],
                where[1],
            )
            return
        if not trim(attrs.get("missing") or ""):
            self._error(
                "TDC303",
                "missing_when= without missing= — nothing can go missing, so the condition "
                "decides nothing",
                'Add the rate the eligible rows go missing at: missing="0.4".',
                where[0],
                where[1],
            )
        # A repeated cell holds SEVERAL values on one row, and the condition asks about one.
        # Both readings are defensible — test each element, or test the row — so the combination
        # is refused rather than guessed at. It used to be accepted and ignored.
        elif trim(attrs.get("repeat") or ""):
            self._error(
                "TDC303",
                "missing_when= is not read on a <gen> with repeat= — a repeated cell holds "
                "several values, and the condition asks about one",
                'Drop repeat=, or drop missing_when= and use plain missing="p", which does '
                "apply to every element of the cell.",
                where[0],
                where[1],
            )

    def _defer_build_condition(
        self,
        expression: str,
        line: int,
        column: int,
        attribute: str,
        extra: frozenset[str] | set[str] | None = None,
    ) -> None:
        """The same, for a condition that decides a column while that column is BUILT.

        It carries the names declared above it, because those are the only ones it can read — see
        ``declared_above`` for the two answers the engines gave before this existed. Snapshotted
        rather than read at the end: the declarations keep growing, and this sequence's own
        name is not among them yet, which is exactly the line the rule draws. Taken from the
        declaration ORDER, as the reference lists them in a "Declared above" note — a flag two
        gens mint under one name is listed twice there.
        """
        self._defer_expression(
            expression,
            line,
            column,
            False,
            attribute,
            extra=extra,
            above=tuple(self.declared_order),
        )

    def _defer_expression(
        self,
        expression: str,
        line: int,
        column: int,
        each: bool,
        attribute: str = "if",
        extra: frozenset[str] | set[str] | None = None,
        above: tuple[str, ...] | None = None,
        withheld: frozenset[str] = frozenset(),
    ) -> None:
        """Put an expression aside, together with the names it will be checked against.

        The scope is taken HERE rather than at the end: by then a pool's members have left the
        walk, and checking one of their conditions against the run's names got it wrong in both
        directions — a sibling field read as undeclared, and an env column read as fine.
        """
        self.pending_expressions.append(
            (
                len(self.diagnostics),
                expression,
                line,
                column,
                each,
                self.expr_scope,
                frozenset(extra or ()),
                above,
                withheld,
                attribute,
                # The set itself, not a copy: a pool's later members still join it, and it is
                # put away with the pool.
                self.valueless_names,
                self._row_pool_here(),
            )
        )

    def _row_pool_here(self) -> str | None:
        """The pool being walked, when its members read every column of the row above it."""
        return self.walked_pool if self.walked_pool in self.row_reading_pools else None

    def _check_expression_names(
        self, expression: str, each: bool, in_pool: bool, site: expr_reads.Site
    ) -> None:
        """The names an ``if=`` expression uses, checked against what exists.

        An identifier that names no sequence is not an error by itself — it is how a bare word
        works: ``if="Gender == Male"`` compares against the literal ``Male``, and the documentation
        is written that way throughout. What decides is WHERE the identifier sits:

        * the whole condition (``if="Ready"``, ``if="!Ready"``) — a name. An unknown one is its own
          name as a string, which is never empty, so the branch fires on every row.
        * the left of a comparison, and anything arithmetic — a name. An unknown one equals
          nothing, so the branch fires on no row.
        * the right of a comparison — left alone. ``A == B`` is a value comparison when B is
          declared and a bare word when it is not, and both are meant.

        A dot is read the same two ways the engine reads it: ``Person.FirstName`` is a field of a
        compound, ``Gender.Male`` asks whether Gender came out ``Male``. So the root must always
        exist, and the tail is checked only where the root is a compound.
        """
        try:
            parsed = expr_parse(expression)
        except ValueError:
            return  # Already reported as TDC100; there is no tree to walk.
        self.told_not_built = set()
        # What the place itself provides: a line's own names, `_value` in a missing_when.
        provided = self.expression_extra | (_ITEM_BUILTINS if each else frozenset())
        visible = expr_reads.VisibleNames(
            [
                *(n for n in self.declared_names if n not in self.expression_extra),
                *_ROW_BUILTIN_ORDER,
                *sorted(provided),
            ],
            self.valueless_names,
            self.finite_values,
        )
        tables = self._pool_tables()

        def check_word(node, beside: str | None = None) -> None:
            check_read(expr_reads.read_of(node, beside))

        def check_read(word: expr_reads.Read | None, listed: bool = False) -> None:
            if word is None or word.text in provided:
                return
            # The name of a record right of `==` is the word, wherever the record stands.
            if not (word.matched and word.root in self.valueless_names):
                missing = self._not_built_yet(word.root, word.text, each)
                if missing is not None:
                    self._say_not_built(missing, site, None if listed else word.text)
                    return
            settled, complaint = expr_reads.settle_record(word, visible, site)
            if not settled:
                complaint = pool_reads.table_read(
                    word, listed, tables, site
                ) or expr_reads.near_column_warning(word, visible, site)
            if complaint is not None:
                self.diagnostics.append(complaint)

        def walk(node, as_name: bool, beside: str | None = None) -> None:
            """``as_name`` says whether an identifier here is a reference or a bare word."""
            if isinstance(node, (Name, Member)):
                if not as_name:
                    check_word(node, beside)
                    return
                path = node.value if isinstance(node, Name) else node.dotted
                self._check_expression_name(path, site.line, site.column, each)
                # A record compared or tested on its own was its own name as text on every row.
                if path in self.valueless_names and (
                    self.declared_above is None or path in self.declared_above
                ):
                    check_word(node)
            elif isinstance(node, Call):
                subjects = pool_reads.list_subjects(node)
                for index, arg in enumerate(node.args):
                    listed = expr_reads.read_of(arg) if index < len(subjects) else None
                    if listed is None:
                        walk(arg, False)
                    else:
                        check_read(listed, True)
            elif isinstance(node, Conditional):
                arms, otherwise = arms_of(node)
                for arm in arms:
                    walk(arm.test, True)
                    walk(arm.consequent, False)
                walk(otherwise, False)
            elif isinstance(node, Unary):
                walk(node.operand, as_name)
            elif isinstance(node, Binary):
                # Each side of && or || is a condition in its own right; arithmetic on a bare word
                # is meaningless, so both sides are names there; on a comparison the right side
                # may be the word to match.
                first, operators = chain_of(node)
                walk(first, True)
                for operator in operators:
                    walk_right(operator)

        def walk_right(node: Binary) -> None:
            comparison = node.op in expr_reads.COMPARISONS
            self._check_equality_value(node, site.line, site.column, each)
            matched = expr_reads.matched_word(node)
            if matched is not None:
                check_read(matched)
                return
            walk(
                node.right,
                not comparison,
                expr_reads.compared_column(node.left) if comparison else None,
            )

        walk(parsed, True)

    def _check_equality_value(self, node, line: int, column: int, each: bool) -> None:
        """``Gender == Male`` where Gender never produces ``Male`` — TDC216, as ``Gender.Male``.

        The dotted spelling of the same question has warned for a while, and the documentation
        says the two readings are the same. Only equality, only against a BARE WORD (``A == B``
        with B declared compares two columns, and nothing is knowable), and only where the left
        column says outright what it produces.
        """
        if node.op not in ("==", "!=", "===", "!=="):
            return
        self._check_quoted_value(node, line, column)
        if not isinstance(node.left, Name) or not isinstance(node.right, Name):
            return
        subject, word = node.left.value, node.right.value
        if (
            word in self.declared_names
            or word in checks.ROW_BUILTINS
            or (each and word in ("_item", "_item_id"))
            or word in self.expression_extra
        ):
            return  # a column, not a word — nothing to say
        values = self.finite_values.get(subject)
        if values is None or word in values:
            return
        never = node.op in ("==", "===")
        self._warn(
            "TDC216",
            f'"{subject}" never produces "{word}", so this branch is taken on '
            f"{'no' if never else 'every'} row",
            f'"{subject}" produces: {", ".join(values)}.',
            line,
            column,
            _did_you_mean(closest_match(word, list(values))),
        )

    def _not_built_yet(self, root: str, path: str, each: bool) -> str | None:
        """A column that is not built yet when the condition is answered: declared below this one,
        or this very one. See ``declared_above``; ``None`` for everything read later."""
        if (
            self.declared_above is None
            or root in checks.ROW_BUILTINS
            or (each and root in _ITEM_BUILTINS)
        ):
            return None
        for name in (root, path):
            if name in self.declared_names or name in self.below_pool:
                return None if name in self.declared_above else name
        return None

    def _say_not_built(self, name: str, site: expr_reads.Site, word: str | None = None) -> None:
        """TDC308, once per name, however often the condition reads it."""
        if name in self.told_not_built:
            return
        self.told_not_built.add(name)
        if name not in self.declared_names:
            hint = read_above.move_above_pool(name)
        elif not self.declared_above_listed:
            hint = (
                "A condition decides this column while it is being built, so it can only "
                "read columns already built. Move the <sequence> it names above this one."
            )
        else:
            hint = f"Declared above: {_candidates(self.declared_above_listed)}."
        self._error(
            "TDC308",
            f'"{name}" is not declared above this one, and the condition is answered '
            "before it exists",
            hint if word is None else f"{hint} For the word itself, write '{word}' in quotes.",
            site.line,
            site.column,
        )

    def _check_expression_name(self, path: str, line: int, column: int, each: bool) -> None:
        root, _, tail = path.partition(".")
        # A whole path the line itself publishes — a pool record's field or a position on an
        # `each` line (`Doctors.dept.id`, `Doctors._last`) — whose root is a pool, not a sequence.
        if tail and path in self.expression_extra:
            return
        if path in self.expression_withheld:
            self._error(
                "TDC215",
                f'"{path}" cannot be read here — it counts the elements this if= lets through',
                "Read it in the <data> of the line, or in the if= of a <line> inside "
                f'<group each="{root}">.',
                line,
                column,
            )
            return
        known = (
            root in self.declared_names
            or root in checks.ROW_BUILTINS
            or (each and root in ("_item", "_item_id"))
        )
        missing = self._not_built_yet(root, path, each)
        if missing is not None:
            self._say_not_built(missing, expr_reads.Site("", line, column))
            return
        # A whole dotted name the run publishes under a pool's name — a per-row or group pool's
        # `Lines._length`, `Lines.qty`, `OnDuty._renewed`. The pool itself is no sequence, so its
        # root is not declared; the name is.
        if tail and not known and path in self.declared_names:
            return
        if not known:
            hint = (
                "A condition that is a bare word is always true. Name a sequence declared in "
                "<env>, or compare against the word: Gender == Male."
                if not tail
                else "Name a sequence declared in <env>. A word on the RIGHT of a comparison is "
                "a literal and needs no declaration."
            )
            self._error(
                "TDC215",
                f'"{path}" is not a declared sequence — the condition reads it as the literal '
                f'text "{path}"',
                hint,
                line,
                column,
                # The root, against every name in declaration order and the builtins after them,
                # as the reference asks it.
                _did_you_mean(
                    closest_match(
                        root,
                        [
                            *self.declared_names,
                            *_ROW_BUILTIN_ORDER,
                            *(("_item", "_item_id") if each else ()),
                        ],
                    )
                ),
            )
            return

        if not tail:
            return

        # On a plain sequence the tail is a VALUE — Gender.Male asks whether Gender came out Male
        # — and where the config says outright what it produces, a value that is not among them
        # makes a branch nothing can take.
        if root not in self.valueless_names:
            values = self.finite_values.get(root)
            if values is None or tail in values:
                return
            near = closest_match(tail, list(values))
            self._warn(
                "TDC216",
                f'"{path}" — "{root}" never produces "{tail}", so this branch can never be taken',
                f'"{root}" produces: {", ".join(values)}.',
                line,
                column,
                _did_you_mean(f"{root}.{near}" if near else ""),
            )
            return
        # The WHOLE tail is the field: a record drawn from a pool that holds another pool's record
        # publishes `D.room.dept.dep_id`, and asking for the first link alone (`D.room`) refused
        # every path through a nested record while a formula read the same path without complaint.
        if f"{root}.{tail}" in self.declared_names:
            return
        # Declaration order, not sorted: the reader matches the note against the <sequence> above.
        fields = self._fields_of(root)
        near = closest_match(tail, fields)
        self._error(
            "TDC215",
            f'"{path}" is not a field of "{root}" — the condition can never be true',
            f'Fields of "{root}": {", ".join(fields)}.' if fields else f'"{root}" has no fields.',
            line,
            column,
            _did_you_mean(f"{root}.{near}" if near else ""),
        )

    def _check_if_expression(
        self,
        expression: str,
        line: int,
        column: int,
        label: str = "if expression",
        article: str = "an",
    ) -> None:
        """The little language, wherever it is written.

        ``if=`` is the oldest home and its wording is quoted in the docs, so it stays the
        default. ``expr=``, ``filter=`` and a distribution parameter reach the same evaluator
        and so have to be refused by the same list — until they were wired in here, a
        misspelled function passed ``check`` and killed the run with a bare
        ``unknown function``.
        """
        try:
            parsed = expr_parse(expression)
        except ValueError as e:
            entity = _xml_entity(expression)
            if entity is None:
                # The reference checks the NESTING before it parses, so the two have separate
                # notes: a condition nested past the ceiling is a generated one, and a condition
                # that will not parse wants the operator table. Here both arrive as one parser
                # error, so they are told apart by what the parser said — one hint for both meant
                # the reader of a malformed `if=` was told their parentheses look generated.
                message = f'invalid {label} "{_clip(expression)}": {e}'
                if str(e) == NOT_ONE_EXPRESSION:
                    # An expression that is complete and then continues. One sentence for the
                    # shape, in all five — see the constant beside the parser.
                    hint = _word_operator_hint(expression) or (
                        'Write ONE condition. Two expressions side by side, or a stray ";" '
                        'or "," left after one, is not something TDC reads.'
                    )
                elif "nests deeper than" in str(e):
                    hint = "A real condition nests a handful of parentheses; this looks generated."
                else:
                    hint = (
                        "See the operator table: "
                        "https://nickliapin.github.io/tdcv2/docs/core-concepts/output-formatting"
                    )
            else:
                found, means = entity
                message = (
                    f'invalid {label} "{_clip(expression)}": nothing is expanded here, '
                    f'so "{found}" is {len(found)} literal characters, '
                    f'not "{means}"'
                )
                hint = (
                    f"write {means} directly — TDC reads the characters as typed, "
                    "and the raw character is what the expression parser reads"
                )
            self._error("TDC100", message, hint, line, column)
            return
        no_prev: str | None = expr_evaluate.PREV_NOT_IN_CONDITION
        if label.endswith("parameter"):
            no_prev = expr_evaluate.PREV_NOT_IN_PARAMETER
        elif label.startswith("expr="):
            no_prev = None
        self._check_expr_node(parsed, _ExprSite(label, article, line, column, no_prev))

    def _check_operator(self, node: Binary, site: _ExprSite) -> None:
        """One operator on its own; what stands on its sides is checked after it."""
        if node.op == "in":
            site.mark_list_place(node.right)
        if node.op not in SUPPORTED_BINARY:
            self._error(
                "TDC101",
                f'unsupported operator "{node.op}" in {site.article} {site.label}',
                f"Supported binary operators: {' '.join(SUPPORTED_BINARY)}. "
                f"Functions: {', '.join(EXPR_FUNCTION_NAMES)}. "
                "Anything an expression cannot say, a <compute> sequence can — it has "
                "integer division, remainders, string surgery and checksums — and the "
                "sequence it produces is what if= then compares.",
                site.line,
                site.column,
                _did_you_mean(closest_match(node.op, list(SUPPORTED_BINARY))),
            )
        self._check_ordering(node, site.line, site.column)

    def _check_expr_node(self, node, site: _ExprSite) -> None:
        """Every operator in a parsed condition, checked against the ones the engine implements.

        A parser that is more permissive than the evaluator is a trap: the config is accepted, and
        the operator it asked for is quietly not the operator it gets.
        """
        line, column = site.line, site.column
        if isinstance(node, Array):
            # Reached only when nothing marked it as an `in` right-hand side: the
            # Binary branch below checks its own right operand before recursing.
            self._error(
                "TDC259",
                'a [list] is only allowed on the right of "in"',
                "Write Country in [US, CA, MX]. A list has no meaning on its own.",
                line,
                column,
            )
            for item in node.items:
                self._check_expr_node(item, site)
            return
        if isinstance(node, Conditional):
            arms, otherwise = arms_of(node)
            for arm in arms:
                self._check_expr_node(arm.test, site)
                self._check_expr_node(arm.consequent, site)
            self._check_expr_node(otherwise, site)
            return
        if isinstance(node, Binary):
            first, operators = chain_of(node)
            for each in reversed(operators):
                self._check_operator(each, site)
            self._check_expr_node(first, site)
            for each in operators:
                if each.op == "in" and isinstance(each.right, Array):
                    # The one place a list belongs; check its items, not the list itself.
                    for item in each.right.items:
                        self._check_expr_node(item, site)
                else:
                    self._check_expr_node(each.right, site)
            return
        if isinstance(node, Call):
            spec = EXPR_FUNCTIONS.get(node.name)
            if spec is None:
                planned = node.name in PLANNED_EXPR_FUNCTIONS
                near = None if planned else _nearest(node.name, EXPR_FUNCTION_NAMES)
                self._error(
                    "TDC257",
                    (
                        f"{node.name}() is not available yet in {site.article} {site.label}"
                        if planned
                        else f'unknown function "{node.name}" in {site.article} {site.label}'
                    ),
                    (
                        "TDC computes its own mathematics rather than calling each language's, "
                        "because the libms disagree in the last bit and a comparison turns that "
                        f"bit into a different row. So {node.name} arrives once it has been built "
                        "and pinned to its bits in all five implementations, not before. "
                        f"Available today: {', '.join(EXPR_FUNCTION_NAMES)}."
                        if planned
                        else f"Available: {', '.join(EXPR_FUNCTION_NAMES)}."
                    ),
                    line,
                    column,
                    _did_you_mean(near or ""),
                )
                return
            low, high = spec
            n = len(node.args)
            if n < low or (high is not None and n > high):
                wants = (
                    f"at least {low}"
                    if high is None
                    else (f"exactly {low}" if low == high else f"{low} to {high}")
                )
                self._error(
                    "TDC258",
                    f"{node.name}() takes {wants} argument{'' if high == 1 else 's'}, got {n}",
                    "",
                    line,
                    column,
                )
            if node.name in LIST_RETURNING_FUNCTIONS and id(node) not in site.list_places:
                self._error(
                    "TDC259",
                    f"{node.name}() makes a list, and a single value is read here",
                    'Take one part with at(split(Items, ","), 0), count them with '
                    'count(split(Items, ",")), or write them back as text with '
                    'join(split(Items, ","), " "). On the right of "in" it is the list to look in.',
                    line,
                    column,
                )
            if node.name == "prev" and site.no_prev is not None:
                self._error("TDC331", site.no_prev, "", line, column)
            if node.name == "at":
                self._check_at_call(node, line, column)
            for subject in pool_reads.list_subjects(node):
                site.mark_list_place(subject)
            for arg in node.args:
                self._check_expr_node(arg, site)
            return
        if isinstance(node, Computed):
            self._error(
                "TDC103",
                f"computed member access is not supported in {site.article} {site.label}",
                "Use plain dotted access like Gender.Male or Person.FirstName.",
                line,
                column,
            )
            return
        if isinstance(node, Unary):
            if node.op not in SUPPORTED_UNARY:
                self._error(
                    "TDC102",
                    f'unsupported unary operator "{node.op}" in {site.article} {site.label}',
                    f"Supported unary operators: {' '.join(SUPPORTED_UNARY)}.",
                    line,
                    column,
                )
            self._check_expr_node(node.operand, site)

    def _check_ordering(self, node: Binary, line: int, column: int) -> None:
        said = ordering.complaint(node, self.date_columns.get)
        if said is None:
            return
        message, hint = said
        twice = any(
            d.code == "TDC344" and (d.message, d.line, d.column) == (message, line, column)
            for d in self.diagnostics
        )
        if not twice:
            self._error("TDC344", message, hint, line, column)

    def _check_at_call(self, node, line: int, column: int) -> None:
        """``at(subject, index)``, checked before the run rather than during it.

        Both halves are provable from the text alone. A name that no ``repeat=`` stands behind is
        one STRING on every row, so ``at(Items, 1)`` can only ever answer with nothing, and that
        nothing is indistinguishable from a legitimately short row. An index written out as ``-1``,
        ``1.5`` or ``"one"`` is the same kind of mistake one level down.

        The engine refuses both at run time as well; this is the earlier, better-placed half of the
        same rule, because ``check`` can point at the character.
        """
        subject = node.args[0] if node.args else None
        if subject is not None and _provably_not_a_list(subject, self.list_columns):
            self._error(
                "TDC260",
                "at() needs a list, and this argument is a single value",
                "Only what repeat= makes is a list. Cut a single value into one first: "
                'at(split(Items, ","), 1).',
                line,
                column,
            )
        index = node.args[1] if len(node.args) > 1 else None
        bad = _bad_index_literal(index) if index is not None else None
        if bad is not None:
            self._error(
                "TDC261",
                f"at() index must be a whole number of zero or more, not {bad}",
                "Elements count from zero: at(list, 0) is the first. Past the end is empty text "
                "— ask count(list) first.",
                line,
                column,
            )

    # ── placement ───────────────────────────────────────────────────────────────────────────

    def _check_children(
        self,
        content,
        parent: str,
        allowed: frozenset[str],
        code: str = "TDC010",
        shown: frozenset[str] | None = None,
        placement: bool = True,
        near_from: tuple[str, ...] | None = None,
    ) -> None:
        """``allowed`` is what passes; ``shown`` is what the note lists.

        They differ for ``<pool>``, where several tags are refused by a diagnostic of
        their own (TDC230) and so must not be reported here — but must not be offered
        as allowed either.

        ``placement`` off is a body that takes only what its list names, as a
        ``<distinct>``/``<uniq>`` wrapper does in the reference: every other tag, a known
        construct included, is an unknown child of it (TDC010), not a misplaced one.

        ``near_from`` is the list a did-you-mean is drawn from when it is not the sorted one —
        ``<env>``'s, which the reference offers in its own order.
        """
        if content is None:
            return
        for child in content.element() or []:
            self._check_child(child, parent, allowed, code, shown, placement, near_from)

    def _check_child(
        self,
        child,
        parent: str,
        allowed: frozenset[str],
        code: str = "TDC010",
        shown: frozenset[str] | None = None,
        placement: bool = True,
        near_from: tuple[str, ...] | None = None,
    ) -> None:
        """One child of a container, judged as ``_check_children`` judges each of them.

        On its own so a walk that reports its children where they stand — a ``<line>``'s, a
        ``<block>``'s — says it in the same words as one that reports them all up front.
        """
        offered = sorted(shown if shown is not None else allowed)
        listed = _candidates(offered)
        open_el = child.openCloseElement()
        self_closing = child.selfClosingElement()
        if open_el is not None:
            name, line, column = open_el.name.text, _line(open_el), _column(open_el)
        elif self_closing is not None:
            name, line, column = (
                self_closing.name.text,
                _line(self_closing),
                _column(self_closing),
            )
        elif child.mapElement() is not None:
            map_el = child.mapElement()
            name, line, column = "map", _line(map_el), _column(map_el)
        elif child.dataElement() is not None:
            # `<data>` is its own node in the grammar, so this walk used to step over it in
            # silence — which is how `<before><data>x</data></before>` came to validate and
            # render nothing at all. Parents that take a `<data>` have it on `allowed` and
            # pass the check below; the fixtures do not, and now say so.
            data_el = child.dataElement()
            name, line, column = "data", _line(data_el), _column(data_el)
        else:
            return
        if name in allowed:
            return
        # Two different mistakes, and two different fixes. A construct this language knows is
        # in the wrong place and needs moving; a tag nobody has heard of is a typo and needs
        # correcting. One code for both would tell the author neither.
        hint = PLACEMENT_HINTS.get(name) if placement else None
        if hint is not None:
            self._error(
                "TDC013",
                f"<{name}> is not allowed directly inside <{parent}>",
                f"{hint} Allowed inside <{parent}>: {listed}.",
                line,
                column,
            )
        elif code == "TDC013":
            # TDC013 means "a tag this language knows, in the wrong place" and
            # TDC010 "a tag nobody has heard of", so the sentence follows the
            # code rather than the call site.
            self._error(
                "TDC013",
                f"<{name}> is not allowed directly inside <{parent}>",
                f"Allowed inside <{parent}>: {listed}.",
                line,
                column,
            )
        else:
            self._error(
                code,
                f'unknown child of <{parent}>: "<{name}>"',
                # The note is what a reader acts on, so every container says it the
                # same way. Containers used to differ twice over: some stayed silent,
                # and the ones that spoke used three wordings for one mistake.
                f"Allowed inside <{parent}>: {listed}.",
                line,
                column,
                _did_you_mean(
                    f"<{near}>" if (near := closest_match(name, near_from or offered)) else ""
                ),
            )

    # ── reporting ───────────────────────────────────────────────────────────────────────────

    # ── words and names the run cannot use ──────────────────────────────────────────────────

    def _read_env_count(self, env, raw: str) -> int | None:
        """``<env count=>``, or None — said as TDC020 — when it is not a whole number."""
        whole = _WHOLE_COUNT.fullmatch(raw) is not None
        # int() itself stops at 4,300 digits, so the length is asked first.
        if whole and len(trim(raw).lstrip("+0")) <= 10 and int(trim(raw)) <= _MAX_COUNT:
            return int(trim(raw))
        line, column = _at(env, "count")
        self._error(
            "TDC020",
            f'count "{trim(raw)}" is more rows than a run can have — the most is {_MAX_COUNT}'
            if whole
            else f'invalid count "{raw}" — expected a non-negative integer',
            "",
            line,
            column,
        )
        return None

    def _check_env_engine(self, env) -> None:
        """TDC338 for a word ``engine=`` or ``mode=`` does not know, and for two that contradict.

        Both used to be read by the run alone, so ``engine="4"`` and ``mode="fast"`` were valid
        configs that stopped with a sentence carrying no code and no line. The run keeps its own
        check, for callers who render without validating.
        """
        if env is None:
            return
        attrs = _attrs(env.attr())
        engine, mode = attrs.get("engine") or "", attrs.get("mode") or ""

        # Blank is the same as not written, to the run as well.
        if mode and mode not in ("memory", "disk", "sequential", "stream"):
            line, column = _at(env, "mode")
            self._error(
                "TDC338",
                f'invalid mode "{mode}" — expected "memory", "disk" or "sequential"',
                "disk is the default and picks an engine from the config. memory holds the whole "
                "run at once; sequential computes rows strictly in order, which is what prev() "
                "needs.",
                line,
                column,
            )
        if engine and engine not in ("1", "2", "3"):
            line, column = _at(env, "engine")
            self._error(
                "TDC338",
                f'invalid engine "{engine}" — expected "1" (in-memory), "2" (streaming), or "3" '
                "(exact-on-disk)",
                "Leave engine= out and the run picks one from the config.",
                line,
                column,
            )
        elif engine and mode == "sequential" and engine != "1":
            line, column = _at(env, "engine")
            self._error(
                "TDC338",
                f'engine="{engine}" contradicts mode="sequential"',
                "Rows must be computed in order, and only engine 1 does that. Drop one of the two.",
                line,
                column,
            )
        self.sequential = mode == "sequential"
        # `engine=` is read before `mode=`, as the run reads it.
        self.in_memory = engine == "1" if engine else mode in ("memory", "sequential")

    def _check_one_tdc(self, document, tdc) -> None:
        """Anything beside the one ``<tdc>`` a file holds.

        The run takes one ``<tdc>`` and looks no further, so a second one — two configs pasted into
        one file — was dropped whole, and so was an ``<env>`` left outside the tag, both from a
        file ``check`` called valid.
        """
        for child in document.element() or []:
            node = (
                child.openCloseElement()
                or child.selfClosingElement()
                or child.dataElement()
                or child.mapElement()
            )
            if node is None or node is tdc:
                continue
            tag = child.openCloseElement() or child.selfClosingElement()
            if tag is not None:
                name = tag.name.text
            else:
                name = "data" if child.dataElement() is not None else "map"
            if name == "tdc":
                self._error(
                    "TDC270",
                    "the file holds more than one <tdc> — only one is read, and this one is "
                    "discarded whole",
                    "Put it in a file of its own, or move its columns and lines into the other "
                    "<tdc>.",
                    _line(node),
                    _column(node),
                )
            else:
                self._error(
                    "TDC013",
                    f"<{name}> stands outside <tdc>, where nothing reads it",
                    f"A file holds one <tdc>, with everything inside it. Move <{name}> into it.",
                    _line(node),
                    _column(node),
                )

    def _check_boolean_attr(self, attrs, name: str, accepts=None) -> bool:
        """TDC289 when the attribute is written and its value is not one the run knows.

        ``uniq="yes"`` used to pass ``check`` and do nothing: the run looks for ``true``, found
        another word and printed a column full of repeats, from a config that asked for none.
        ``cycle="no"`` was the mirror of it. ``accepts`` says which words the run reads; without it
        ``true`` or ``false`` in any case, with spaces around it, which is how ``uniq=`` and a
        case's ``anomaly=`` are read.
        """
        raw = _attrs(attrs).get(name)
        if raw is None:
            return True
        if trim(raw).lower() in ("true", "false") if accepts is None else accepts(raw):
            return True
        line, column = _at_attrs(attrs, name, 0, 0)
        self._error(
            "TDC289",
            f'"{name}" takes true or false, not "{trim(raw)}"',
            _BOOLEAN_HINTS[name],
            line,
            column,
        )
        return False

    def _check_levels(self, gen, attrs: dict[str, str]) -> None:
        """``base``, ``trend``, ``noise``, ``period`` and ``amplitude`` are numbers.

        Read only where the series is drawn, so ``base="x"`` was a valid config that stopped the run
        with a sentence carrying no line. The last two hold one number per wave. Blank is left
        alone: every one of them has a default, and the run reads an empty attribute as an absent
        one.
        """
        for name in ("base", "trend", "noise", "period", "amplitude"):
            raw = attrs.get(name) or ""
            if not trim(raw):
                continue
            values = _wave_entries(raw) if name in ("period", "amplitude") else [raw]
            negative = name in ("noise", "period") and any(
                numbers.plain_number(v) < 0 for v in values
            )
            if _all_numbers(values) and not negative:
                continue
            wanted = "numbers separated by commas" if len(values) > 1 else "a number"
            line, column = _at(gen, name)
            self._error(
                "TDC090",
                f'invalid {name} "{raw}" — expected {wanted}{", zero or more" if negative else ""}',
                "",
                line,
                column,
            )

    def _check_address_names(self, gen, address: str) -> None:
        """The columns named inside an address: declared above, as a formula's are.

        A name that is no column used to pass, and then the run looked for a pack called
        ``common.vehicle.model.${{Brand}}``. A column declared below had two answers: the streaming
        engine found it and the in-memory one did not.
        """
        line, column = _at(gen, "value")
        for name in read_above.address_columns(address):
            is_above = name in self.declared_order
            if is_above and name in self.valueless_names:
                fields = [
                    f"${{{{{field}}}}}"
                    for field in self.declared_order
                    if field.startswith(f"{name}.")
                ]
                self._error(
                    "TDC229",
                    f'"{name}" in value= is a record of several fields — it has no value of its '
                    "own to put in an address",
                    f"Name one of its fields: {', '.join(fields)}.",
                    line,
                    column,
                )
                continue
            if is_above or checks.is_row_builtin(name):
                continue
            self._error(
                "TDC240",
                f'"{name}" in value= is not a sequence declared above this one',
                f"Declared above: {_candidates(self.declared_order)}."
                if self.declared_order
                else "An address is looked up with the values of columns that already exist, so "
                "the columns it reads have to come first.",
                line,
                column,
                _did_you_mean(closest_match(name, self.declared_order)),
            )

    def _check_prev_in_pool(
        self, gen, attrs: dict[str, str], type_: str | None, place: str
    ) -> None:
        """``prev()`` in a formula inside a ``<pool>``.

        It reads a column one row back, and a member of a pool is not a row: the pool is a table of
        its own, filled before the rows or inside one. The run said ``add mode="sequential" to
        <env>`` — to a config that had it, because no mode gives a member a row before it. Asked
        only where the mode IS sequential: without it the ordinary answer is already the right one,
        and one mistake is worth one message. Inside a branch or a record TDC295 has the whole
        story.
        """
        if (
            type_ != "formula"
            or place != "sequence"
            or not self.sequential
            or self.expr_scope is None
            or not _calls_prev(attrs.get("expr") or "")
        ):
            return
        line, column = _at(gen, "expr")
        self._error(
            "TDC331",
            "prev() cannot be read inside a <pool> — a member of a pool has no row before it",
            "Compute the lookback in a <sequence> of <env>, outside the pool, where "
            'mode="sequential" gives every row the one before it.',
            line,
            column,
        )

    def _check_assert_body(self, assertion) -> None:
        """Nothing goes inside an ``<assert>``: the condition and the message are attributes."""
        for child in _elements(assertion):
            tag = child.openCloseElement() or child.selfClosingElement()
            if tag is not None:
                name = tag.name.text
            else:
                name = "map" if child.mapElement() is not None else "data"
            self._error(
                "TDC010",
                f'unknown child of <assert>: "<{name}>"',
                "<assert> holds nothing: its condition goes in that= or each=, its message in "
                "says=.",
                _line(child),
                _column(child),
            )

    def _check_quoted_value(self, node, line: int, column: int) -> None:
        """``Gender == 'Mal'`` — TDC216 with the word in quotes, on either side.

        Quotes settle that a word is meant and not a column, so nothing has to be declared or not:
        only the values are asked. They are compared as the operator compares them — ``==`` reads
        ``'01'`` and ``1`` as one number, ``===`` does not. An empty pair of quotes asks whether the
        cell is blank, which ``missing=`` may make it.
        """
        named, literal = (
            (node.left, node.right) if isinstance(node.left, Name) else (node.right, node.left)
        )
        if not isinstance(named, Name) or not isinstance(literal, Str) or not literal.value:
            return
        values = self.finite_values.get(named.value)
        if values is None:
            return
        word = literal.value
        if len(node.op) == 3:
            if word in values:
                return
        elif match_key(word) in {match_key(v) for v in values}:
            return
        never = node.op in ("==", "===")
        self._warn(
            "TDC216",
            f'"{named.value}" never produces "{word}", so this branch is taken on '
            f"{'no' if never else 'every'} row",
            f'"{named.value}" produces: {", ".join(values)}.',
            line,
            column,
            _did_you_mean(closest_match(word, list(values))),
        )

    # ── more rows than there are values ─────────────────────────────────────────────────────
    #
    # Two constructs promise that nothing comes twice and can be counted before the run: a list
    # walked with cycle="false", and a <uniq> group. A count past what they hold stopped the run —
    # after three rows of two hundred thousand, or before the first — from a config `check` had
    # called valid. Both are asked with the engine's own arithmetic, and only where the answer is
    # certain: a file, a pack or a branch taken on some rows is left to the run.

    def _check_walk_is_long_enough(self, sequence) -> None:
        """TDC340: ``cycle="false"`` over a list with fewer values than the column has rows."""
        # A parent or a condition gives the column some of the rows, and which ones is the run's
        # to say.
        if "parent" in _attrs(sequence.attr()):
            return
        gens = [(g, _attrs(g.attr())) for g in _sequence_gens(sequence)]
        if any("if" in attrs for _, attrs in gens):
            return
        # The run's rows, or the members of the pool the sequence stands in.
        pool = self.pool_member_pool.get(id(sequence))
        size = self.rows if pool is None else self.pool_sizes.get(pool, 0)
        for gen, attrs in gens:
            if attrs.get("order") != "sequential" or attrs.get("cycle") != "false":
                continue
            values = self._walk_length(attrs)
            each = _values_per_row(attrs)
            if values is None or each is None or values >= size * each:
                continue
            whole = values // each
            line, column = _at(gen, "cycle")
            self._error(
                "TDC340",
                f'cycle="false" ends the walk after {values} value{"" if values == 1 else "s"}, '
                f"so {'row' if pool is None else 'member'} {whole + 1} of {size} has none",
                f"Ask for {whole} with count=, lengthen the "
                f'{"range" if attrs.get("type") == "date" else "list"}, or drop cycle="false" and '
                "the walk starts again from the first value.",
                line,
                column,
            )

    def _walk_length(self, attrs: dict[str, str]) -> int | None:
        """The number of values the walk holds, or None where only the run can tell."""
        if attrs.get("type") == "text":
            listed = attrs.get("value") or ""
            return len(listed.split(",")) if trim(listed) else None
        if attrs.get("type") != "date":
            return None
        try:
            # None for a range with no end, which never runs out.
            return date_gen.date_axis(attrs, self.locale, int(time.time() * 1000)).size
        except ValueError:
            return None  # a range that does not read is another check's to report

    def _check_uniq_groups_fit(self, document, env) -> None:
        """TDC341: a ``<uniq>`` group whose members cannot make ``count`` different rows."""
        groups = [
            el
            for child in _elements(env)
            if (el := child.openCloseElement()) is not None and el.name.text == "uniq"
        ]
        if not groups:
            return
        config = config_builder.build(document)
        for group in groups:
            members = [
                name
                for child in _elements(group)
                if (el := child.openCloseElement()) is not None
                and el.name.text in ("sequence", "mix", "switch")
                and (name := _attrs(el.attr()).get("name") or "")
            ]
            message = memory.uniq_group_shortfall(config, members, self.rows)
            if message is not None:
                self._error("TDC341", message, "", _line(group), _column(group))

    def _error(
        self,
        code: str,
        message: str,
        hint: str,
        line: int,
        column: int,
        suggestion: str = "",
    ) -> None:
        self.diagnostics.append(Diagnostic.error(code, message, hint, line, column, suggestion))

    def _warn(
        self,
        code: str,
        message: str,
        hint: str,
        line: int,
        column: int,
        suggestion: str = "",
    ) -> None:
        """Worth saying, not worth stopping for: the run still produces usable data."""
        self.diagnostics.append(Diagnostic.warning(code, message, hint, line, column, suggestion))


# ── plumbing ────────────────────────────────────────────────────────────────────────────────


def _compare_versions(a: str, b: str) -> int:
    x = a.split(".")
    y = b.split(".")
    for i in range(max(len(x), len(y))):
        xi = int(x[i]) if i < len(x) else 0
        yi = int(y[i]) if i < len(y) else 0
        if xi != yi:
            return -1 if xi < yi else 1
    return 0


def _is_http_url(value: str) -> bool:
    try:
        parsed = urlparse(value)
    except ValueError:
        return False
    # A backslash before the path: the reference's URL parser reads it as `/`, so the
    # signed path would not be the one sent. Refused in all five.
    return (
        parsed.scheme in ("http", "https") and bool(parsed.hostname) and "\\" not in parsed.netloc
    )


def _primary_date_attr(attrs: dict[str, str]) -> str:
    """The attribute a date complaint points at, in the order the reference tries them."""
    for name in ("value", "range", "from", "to", "oldest", "youngest"):
        if attrs.get(name) is not None:
            return name
    return "value"


def _wave_entries(raw: str | None) -> list[str]:
    """The entries of a comma-separated attribute, or [] when it is absent or blank."""
    text = trim(raw or "")
    return [] if not text else [trim(piece) for piece in text.split(",")]


def _all_numbers(entries: list[str]) -> bool:
    for piece in entries:
        if not piece:
            return False
        try:
            value = numbers.decimal(piece)
        except ValueError:
            return False
        if value != value or value in (float("inf"), float("-inf")):
            return False
    return True


def _split_count(value: str) -> int:
    """How many entries a comma-separated attribute holds."""
    return len(value.split(","))


def _at_attrs(attrs, name: str, line: int, column: int) -> tuple[int, int]:
    """Where an attribute's value sits, for a complaint that is about that value.

    An editor underlines what a diagnostic points at, and a whole tag is not what is wrong when one
    attribute is. The position is the first character INSIDE the quotes, which is where the value
    the message quotes actually begins.

    Falls back to the element when the attribute is absent — a complaint about a missing attribute
    has nowhere better to point.
    """
    for attr in attrs:
        if attr.attrName is not None and attr.attrName.text == name and attr.attrValue is not None:
            text = attr.attrValue.text
            quoted = attr_quote.is_quoted(text)
            return attr.attrValue.line, attr.attrValue.column + (1 if quoted else 0)
    return line, column


def _at(element, name: str) -> tuple[int, int]:
    return _at_attrs(element.attr(), name, _line(element), _column(element))


def _attrs(attrs) -> dict[str, str]:
    out: dict[str, str] = {}
    for attr in attrs:
        raw = attr.attrValue.text
        out[attr.attrName.text] = raw[1:-1]
    return out


def _child_elements(element) -> list:
    """Every child that is a tag — open-close or self-closing — with `<data>` left out."""
    out: list = []
    for child in _elements(element):
        node = child.openCloseElement() or child.selfClosingElement()
        if node is not None:
            out.append(node)
    return out


def _element_name(node) -> str:
    return node.name.text


def _two_places(value: float) -> str:
    """Two decimals at most, and no trailing zeros — `0.5`, not `0.50`."""
    rounded = round(value, 2)
    return str(int(rounded)) if rounded == int(rounded) else str(rounded)


def _elements(element) -> list:
    content = element.content()
    return [] if content is None else list(content.element() or [])


def _pool_member_nodes(pool) -> list:
    """Every declaration inside a pool, flattened out of any group wrapper."""
    out: list = []
    for member_el in _elements(pool):
        member = member_el.openCloseElement()
        if member is None:
            continue
        tag = member.name.text
        if tag in ("sequence", "mix", "switch"):
            out.append(member)
        elif tag in ("uniq", "distinct"):
            for wrapped_el in _elements(member):
                wrapped = wrapped_el.openCloseElement()
                if wrapped is not None:
                    out.append(wrapped)
    return out


@dataclasses.dataclass(frozen=True)
class _RowPoolInfo:
    """The row's view of one per-row pool, for the checks that run after it is declared."""

    #: Every field, dotted ones included: ``qty``, ``product.sku``.
    fields: tuple[str, ...]
    #: Fields that can be a list on one member (``repeat=``) — a list of lists outside ``each``.
    list_fields: frozenset[str]
    #: Shared by a group of rows (``per="Day"``, ``renew=``) rather than built per row. Such a
    #: pool may be drawn from by a ``<gen type="pool">`` below it, and has ``_renewed``.
    group: bool = False


@dataclasses.dataclass(frozen=True)
class _PoolMark:
    """Where a pool stands among the declarations: before its members, and after them.

    A pool's members are its own columns, declared while the walk passes them and gone after
    it. A per-row pool (``row``) is built inside a row, too, so what it may read depends on what
    the row has declared by then — known only while the walk is passing it, not in the pre-pass
    that lists the declarations.
    """

    node: object
    start: bool
    row: bool


@dataclasses.dataclass(frozen=True)
class _GroupMark:
    """Where a ``<uniq>``/``<distinct>`` group stands among the declarations, before its members.

    The group as a whole — what it holds, how many members, what they draw — is judged when the
    walk reaches it, as the reference judges it: after everything declared above it, and before
    its own members. ``in_pool`` is a group inside a ``<pool>``, which is judged for its size
    alone, as the reference's pool walk judges it.
    """

    node: object
    tag: str
    in_pool: bool


@dataclasses.dataclass(frozen=True)
class _Stray:
    """A child of a container that is not a declaration, kept in the walk at its place.

    The reference judges a pool's children in the order they are written, members and
    strays alike, so a refusal of one lands between the members around it.
    """

    child: object
    parent: str


def _is_self_closing_sequence(child) -> bool:
    node = child.selfClosingElement()
    return node is not None and node.name.text == "sequence"


def _is_row_pool(node) -> bool:
    """A ``<pool>`` element that declares how long it lives — ``per=`` or ``renew=``."""
    return declares_lifetime(_attrs(node.attr()))


def _gens_within(element) -> list:
    """Every ``<gen>`` inside an element, at any depth."""
    out: list = []
    for child in _child_elements(element):
        if _element_name(child) == "gen":
            out.append(child)
        if hasattr(child, "content"):
            out.extend(_gens_within(child))
    return out


def _half_printed_date(env, name: str) -> str | None:
    """The ``format=`` of the date column ``name``, when it leaves out the year or a part of the
    date."""
    for child in _elements(env):
        seq = child.openCloseElement()
        if seq is None or seq.name.text != "sequence":
            continue
        if trim(_attrs(seq.attr()).get("name") or "") != name:
            continue
        # A value put together from several parts is text, and is read as text.
        gens = _gens_within(seq)
        if len(gens) != 1 or _has_data_literal(seq):
            return None
        attrs = _attrs(gens[0].attr())
        fmt = trim(attrs.get("format") or "")
        half = attrs.get("type") == "date" and fmt and date_formatter.printed_parts(fmt) == 0
        return fmt if half else None
    return None


def _group_column(attrs: dict[str, str]) -> str | None:
    """The column a ``per="Day"`` pool shares its table by; ``None`` for ``per="row"`` and
    ``renew=``."""
    per = trim(attrs.get("per") or "")
    return per if "renew" not in attrs and per not in ("", "row") else None


def _visible_row_columns(attrs: dict[str, str], declared: list[str]) -> list[str]:
    """The row's columns a pool with a lifetime may read: every column declared above it, except
    under ``per="Day"``, where a table is shared by rows that differ in everything but Day — so
    its members see Day alone. A Day that is not declared above leaves nothing; TDC317 says why.
    """
    per = _group_column(attrs)
    if per is not None:
        return [per] if per in declared else []
    return list(declared)


# The names an expression's list functions read as elements, so ``at(Prices, 0)`` is a question
# with an answer rather than TDC260. The rule is the engine's own (``sequence/list_items.py``): a
# value is a list when the one ``<gen>`` that made the whole of it repeats. A name is here when
# SOME row of it can hold a list — one branch, one ``<case>`` — because the other rows are then
# lists of one.


def _collect_pool_list_fields(env) -> dict[str, list[str]]:
    """Per pool, the fields that hold a list on one member: ``tags``, ``product.tags``.

    Pools stand in declaration order and a member draws from a pool above, so one pass settles
    what each pool hands to a reference.
    """
    by_pool: dict[str, list[str]] = {}
    for child in _elements(env):
        pool = child.openCloseElement()
        if pool is None or pool.name.text != "pool":
            continue
        name = trim(_attrs(pool.attr()).get("name") or "")
        by_pool[name] = [
            field
            for member in _pool_member_nodes(pool)
            for field in _names_of_lists(member, by_pool)
        ]
    return by_pool


class _ListNames:
    """The names that are lists, by who reads them."""

    __slots__ = ("by_pool", "in_rows", "in_text")

    def __init__(self, env) -> None:
        #: What each pool hands to a reference.
        self.by_pool = _collect_pool_list_fields(env)
        self.in_rows = [
            name
            for column in _pool_member_nodes(env)
            for name in _names_of_lists(column, self.by_pool)
        ]
        #: The columns with a list beside other text, which makes it a part of that text.
        self.in_text = [
            trim(_attrs(column.attr()).get("name") or "")
            for column in _pool_member_nodes(env)
            if _joins_list_with_text(column)
        ]

    def anywhere(self, row_pools: dict[str, _RowPoolInfo]) -> frozenset[str]:
        """Every name in the config that is a list, read from the row, from a pool or inside one."""
        lists = {f"{pool}.{f}" for pool, info in row_pools.items() for f in info.fields}
        # A member is read by its bare name inside the pool and in a filter, and as `Pool.member`
        # inside an `each` over it.
        for pool, fields in self.by_pool.items():
            lists.update(fields, (f"{pool}.{f}" for f in fields))
        lists.update(self.in_rows)
        return frozenset(lists)

    def in_reach(self, pool: str | None, sees_row: bool) -> frozenset[str]:
        """The lists a gen can name from where it stands: in the rows, or among the members of
        ``pool`` — which see the row's own only when it has one.

        Exact, where :meth:`anywhere` only lets a name through: outside its pool, the bare name
        of a member that repeats is another column's.
        """
        if pool is None:
            return frozenset(self.in_rows)
        members = self.by_pool.get(pool, [])
        return frozenset([*members, *self.in_rows] if sees_row else members)


def _names_of_lists(column, by_pool: dict[str, list[str]]) -> list[str]:
    """The names of one column that are lists, the record of a pool it draws included."""
    name = trim(_attrs(column.attr()).get("name") or "")
    if not name:
        return []
    drawn = _member_pool_ref(column) if column.name.text == "sequence" else None
    paths = _list_paths(column) if drawn is None else by_pool.get(drawn, [])
    return [f"{name}.{path}" if path else name for path in paths]


def _list_paths(column) -> list[str]:
    """Which of a column's own value (``""``) and named fields can be a list."""
    if column.name.text in ("mix", "switch"):
        return [""] if _choice_holds_list(column) else []
    paths: list[str] = []
    parts = 0
    own_repeats = False
    branches = False
    for attrs, _node in _body_parts(column):
        field = trim(attrs.get("name") or "")
        repeats = bool(trim(attrs.get("repeat") or ""))
        if field:
            if repeats:
                paths.append(field)
            continue
        parts += 1
        branches = branches or "if" in attrs
        own_repeats = own_repeats or repeats
    # One part makes the value alone, and so does the one branch of several a row takes.
    if own_repeats and (branches or parts == 1):
        paths.append("")
    return paths


def _choice_holds_list(choice) -> bool:
    """Can some ``<case>`` of a ``<mix>`` or ``<switch>`` fill a row with a list?"""
    for child in _elements(choice):
        case = child.openCloseElement()
        parts = [] if case is None else _body_parts(case)
        if len(parts) != 1:
            continue
        attrs, node = parts[0]
        if trim(attrs.get("repeat") or ""):
            return True
        nested = node is not None and node.name.text in ("mix", "switch")
        if nested and _choice_holds_list(node):
            return True
    return False


def _joins_list_with_text(column) -> bool:
    """Does a ``repeat=`` stand beside other parts of the value, in the column's body or in a
    case?"""
    if column.name.text in ("mix", "switch"):
        cases = [child.openCloseElement() for child in _elements(column)]
        return any(case is not None and _joins_list_with_text(case) for case in cases)
    parts = [part for part in _body_parts(column) if not trim(part[0].get("name") or "")]
    if len(parts) > 1 and any(trim(attrs.get("repeat") or "") for attrs, _node in parts):
        return True
    return any(
        node is not None and node.name.text != "gen" and _joins_list_with_text(node)
        for _attrs_of, node in parts
    )


def _body_parts(node) -> list[tuple[dict[str, str], object]]:
    """The gens and literals of a body, ``<distinct>`` looked through: the attributes of each and,
    for a paired tag, the tag. A literal has neither."""
    out: list[tuple[dict[str, str], object]] = []
    for child in _elements(node):
        data = child.dataElement()
        if data is not None:
            # A constant field makes no part of the value and is never a list; neither is empty
            # text.
            if constant_field_name(data) is None and _data_text(data) != "":
                out.append(({}, None))
            continue
        paired = child.openCloseElement()
        if paired is not None and paired.name.text == "distinct":
            out.extend(_body_parts(paired))
            continue
        tag = paired or child.selfClosingElement()
        if tag is not None:
            out.append((_attrs(tag.attr()), paired))
    return out


def _collect_date_columns(env, locale: str) -> ordering.DateColumns:
    """Every column of the config that prints dates, read from the row, from a pool or inside
    one."""
    columns = ordering.DateColumns()
    by_pool: dict[str, list[ordering.Named]] = {}
    for child in _elements(env):
        pool = child.openCloseElement()
        if pool is None or pool.name.text != "pool":
            continue
        name = trim(_attrs(pool.attr()).get("name") or "")
        by_pool[name] = [
            named
            for member in _pool_member_nodes(pool)
            for named in _dates_of(member, by_pool, locale)
        ]
        for field, date in by_pool[name]:
            columns.add(field, date)
            columns.add(f"{name}.{field}", date)
    for column in _pool_member_nodes(env):
        for name, date in _dates_of(column, by_pool, locale):
            columns.add(name, date)
    return columns


def _dates_of(
    column, by_pool: dict[str, list[ordering.Named]], locale: str
) -> list[ordering.Named]:
    name = trim(_attrs(column.attr()).get("name") or "")
    if not name:
        return []
    if column.name.text != "sequence":
        return [(name, None)]
    drawn = _member_pool_ref(column)
    if drawn is not None:
        fields = by_pool.get(drawn, [])
        return [(name, None), *((f"{name}.{field}", date) for field, date in fields)]
    return ordering.dates_of(name, [attrs for attrs, _ in _body_parts(column)], locale)


def _is_counter_type(type_: str | None) -> bool:
    return type_ in ("increment", "decrement")


def _draws_counter(sequence) -> bool:
    """Is the sequence's own value a counter? It never repeats, so ``uniq`` on it holds no column:
    no row has to remember what another one printed."""
    drawn = [
        a for a in (_attrs(tag.attr()) for tag in _child_elements(sequence)) if "name" not in a
    ]
    return len(drawn) == 1 and _is_counter_type(drawn[0].get("type"))


_INTERPOLATED = re.compile(r"\$\{\{([^}]*)\}\}")


def _member_pool_ref(node) -> str | None:
    """The pool a member draws from, when the member is a ``<gen type="pool">``."""
    for child in _elements(node):
        gen = child.openCloseElement() or child.selfClosingElement()
        if gen is None or gen.name.text != "gen":
            continue
        attrs = _attrs(gen.attr())
        if attrs.get("type") != "pool":
            continue
        return trim(attrs.get("value") or "")
    return None


def _has_body(data) -> bool:
    content = getattr(data, "dataContent", None)
    return callable(content) and content() is not None


_ENTITY = re.compile(r"&(?:quot|lt|gt|amp|apos|#[0-9]+|#[xX][0-9a-fA-F]+);")

# A name a column could have — what `per=` reads as a group key, and not a typo of `row`.
_IDENTIFIER = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")

# The code a run takes back: a seed given from outside fixes the file, and a run without one
# prints the seed it drew. `check` and an editor are where it is shown.
NO_SEED_CODE = "TDC309"


def _data_text(data) -> str:
    """A ``<data>`` body as the user wrote it — the paired-tag pre-pass left a sentinel in it.

    A self-closing ``<data/>`` has no body, and so the empty text.
    """
    if not _has_body(data):
        return ""
    return paired_data.restore(data.dataContent().getText())


def _line(element) -> int:
    return element.start.line


def _column(element) -> int:
    return element.start.column


def _each_pools(block) -> set[str]:
    """The names a ``<line each="…">`` or ``<group each="…">`` walks, at any depth — a pool among
    them is read by being printed."""
    out: set[str] = set()
    for child in _elements(block) if block is not None else []:
        item = child.openCloseElement()
        if item is None or item.name.text not in ("line", "group"):
            continue
        each = trim(_attrs(item.attr()).get("each") or "")
        if each:
            out.add(each)
        if item.name.text == "group":
            out |= _each_pools(item)
    return out


@dataclasses.dataclass(frozen=True)
class _OutputScope:
    """What the groups around a line publish: names, the lists they walk, and whether any walks.

    A ``<group each="Depts">`` puts its element in scope for every line inside it, nested groups
    included, so ``${{Depts.name}}`` and ``if="Doctors.dept.id == Depts.id"`` are names there.
    """

    names: frozenset[str] = frozenset()
    walked: tuple[str, ...] = ()
    each: bool = False
    #: Inside a fixture. Its structure is checked during the ``<env>`` walk; here only what the
    #: lines SAY is checked, once every sequence is declared.
    fixture: bool = False


def _first_named_data(container) -> str | None:
    """The first ``<data name="…">`` anywhere inside, or None."""
    for child in _elements(container):
        data = child.dataElement()
        if data is not None:
            name = trim(_attrs(data.attr()).get("name") or "")
            if name:
                return name
            continue
        inner = child.openCloseElement()
        if inner is not None:
            found = _first_named_data(inner)
            if found is not None:
                return found
    return None


def _list_separators(env) -> dict[str, str]:
    """Every list a ``${{…}}`` can name, by the path it is named with, and its separator.

    Only lists whose separator the config states plainly are known: a ``<sequence>`` whose single
    ``<gen>`` repeats, a pool field of that shape, and the same field read through a reference to
    the pool (``D.languages``) or on a line walking it (``Doctors.languages``), one nested level
    included (``Doctors.dept.tags``).
    """
    lists: dict[str, str] = {}
    if env is None:
        return lists
    pool_lists: dict[str, dict[str, str]] = {}

    def sequences_of(container) -> list:
        out: list = []
        for child in _elements(container):
            node = child.openCloseElement()
            if node is None:
                continue
            if node.name.text == "sequence":
                out.append(node)
            elif node.name.text in ("uniq", "distinct"):
                out.extend(sequences_of(node))
        return out

    def lists_of(sequences: list) -> dict[str, str]:
        own: dict[str, str] = {}
        for seq in sequences:
            name = trim(_attrs(seq.attr()).get("name") or "")
            gens = [g for g in _child_elements(seq) if g.name.text == "gen"]
            if not name or len(gens) != 1:
                continue
            gen = _attrs(gens[0].attr())
            if trim(gen.get("repeat") or ""):
                own[name] = gen.get("separator", repeat_gen.DEFAULT_SEPARATOR)
            elif gen.get("type") == "pool":
                # A record drawn from another pool carries that pool's lists one level down.
                for field, sep in pool_lists.get(trim(gen.get("value") or ""), {}).items():
                    own[f"{name}.{field}"] = sep
        return own

    for child in _elements(env):
        pool = child.openCloseElement()
        if pool is None or pool.name.text != "pool":
            continue
        pool_name = trim(_attrs(pool.attr()).get("name") or "")
        if not pool_name:
            continue
        own = lists_of(sequences_of(pool))
        pool_lists[pool_name] = own
        for field, sep in own.items():
            lists[f"{pool_name}.{field}"] = sep
    lists.update(lists_of(sequences_of(env)))
    return lists


def _find(parent, name: str):
    """The first child element with this tag name, at one level down."""
    if parent is None:
        return None
    for child in parent.element() if hasattr(parent, "element") else []:
        open_el = child.openCloseElement()
        if open_el is not None and open_el.name.text == name:
            return open_el
    return None


_PLAIN_NAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")


def _literal_text_values(member) -> list[str] | None:
    """The literal ``value=`` list of a member whose body is a single plain text gen."""
    gens = []
    for child in _elements(member):
        gen = child.selfClosingElement() or child.openCloseElement()
        if gen is not None and gen.name.text == "gen":
            gens.append(gen)
    if len(gens) != 1:
        return None
    attrs = _attrs(gens[0].attr())
    if "name" in attrs:
        return None
    return _finite_text_values(attrs)


def _is_number(raw: str) -> bool:
    """True when the text is a finite number — the same test the generators apply."""
    try:
        return math.isfinite(numbers.decimal(raw))
    except ValueError:
        return False


def _is_probability(raw: str) -> bool:
    """True when the text is a probability the generators will accept."""
    return _is_number(raw) and 0.0 <= float(trim(raw)) <= 1.0


def _finite_text_values(attrs: dict[str, str], drawn: bool = False) -> list[str] | None:
    """The values a sequence will actually produce, when the config says so outright.

    Only one unnamed ``<gen type="text" value="a,b,c">`` qualifies — a text generator's list is
    always literal, never a file or a pack, so what is written is what comes out.

    Unless something rewrites it. ``case="upper"`` turns ``Male`` into ``MALE`` and
    ``mask="xxxx"`` turns ``Female`` into ``Fema``, so a comparison against the written word would
    then be wrong in both directions — flagging a config that works and accepting one that never
    matches. ``repeat=`` makes the value a list rather than a word. Any of the three, and the
    values stop being knowable from here.

    ``drawn`` asks what the generator draws instead of what the cell prints, which is what
    ``parent=`` compares: there ``case=`` and ``mask=`` change nothing.
    """
    if attrs.get("type") != "text":
        return None
    if any(key in attrs for key in (("repeat",) if drawn else ("case", "mask", "repeat"))):
        return None
    raw = attrs.get("value")
    if raw is None or not trim(raw):
        return None
    return [trim(v) for v in raw.split(",")]


# The most of an attribute value a message will quote. The full text is in the
# config the position already points at; a message quoting 100 KB of it buries
# every other diagnostic in the report. The same limit lives in the other four
# implementations; change them together.
_MESSAGE_ECHO_LIMIT = 120


def _clip(value: str) -> str:
    """An attribute value, cut to fit inside a one-line message."""
    if len(value) <= _MESSAGE_ECHO_LIMIT:
        return value
    hidden = len(value) - _MESSAGE_ECHO_LIMIT
    return f"{value[:_MESSAGE_ECHO_LIMIT]}\u2026 ({hidden} more chars)"


_MAX_SAFE_INTEGER = 2**53 - 1
"""The largest whole number the reference reads exactly — past it, TypeScript refuses `batch=`."""


def _positive_seconds(raw: str) -> bool:
    """A timeout the engine can actually use: a positive number of seconds."""
    seconds = numbers.plain_number(raw)
    return math.isfinite(seconds) and seconds > 0


def _check_parent_on_whole_column(v, open_el, parent: str, line: int, column: int) -> None:
    """``parent=`` on a column built for the whole run — ``running``, ``stat``, or a formula
    that reads ``prev()`` (TDC315).

    The four derived columns used to skip the parent filter altogether: the column came out on
    every row and ``check`` called the config valid. A plain formula and a date offset read only
    their own row, so they now follow the parent. These three read the rows around this one, and
    "only the rows the parent picked" could mean two different columns — so it is refused rather
    than guessed, with the form that says which.
    """
    gens = []
    for child in _elements(open_el):
        for el in (child.selfClosingElement(), child.openCloseElement()):
            if el is not None and el.name.text == "gen":
                gens.append(el)
    # Only the whole-sequence form: a branch or a part already meets TDC295.
    if len(gens) != 1:
        return
    attrs = _attrs(gens[0].attr())
    if "if" in attrs or "name" in attrs:
        return
    type_ = attrs.get("type")
    prev = type_ == "formula" and _calls_prev(attrs.get("expr") or "")
    if type_ not in ("running", "stat") and not prev:
        return
    what = "a formula that reads prev()" if prev else f'a type="{type_}" column'
    reads = "every row of the run" if type_ == "stat" else "the rows before this one"
    if prev:
        hint = (
            "Write the condition into the expression instead: expr=\"Status == 'paid' ? "
            'prev(Total, 0) + Amount : prev(Total, 0)" carries the total over the rows it skips.'
        )
    else:
        kind = "statistic" if type_ == "stat" else "running total"
        hint = (
            f'Put parent="{parent}" on the column it reads (of=) instead: a {kind} skips an '
            "empty cell, so it then covers exactly the rows the parent picked."
        )
    v._error(
        "TDC315",
        f'parent="{parent}" cannot filter {what}: it reads {reads}, not one row',
        hint,
        line,
        column,
    )


def _first_http_gen(node):
    """The first ``<gen type="http">`` anywhere under ``node``, or None."""
    for child in _elements(node):
        for el in (child.selfClosingElement(), child.openCloseElement()):
            if el is None:
                continue
            if el.name.text == "gen" and _attrs(el.attr()).get("type") == "http":
                return el
            if el is child.openCloseElement():
                found = _first_http_gen(el)
                if found is not None:
                    return found
    return None


def _spread_for_mode(attrs: dict[str, str]) -> None:
    """``spread=`` as the run reads it: a width, and refused beside a drawing read as a density."""
    spread = curve.parse_spread(attrs)
    if trim(attrs.get("mode") or "").lower() == "density":
        pattern_gen.refuse_spread_in_density(spread)
