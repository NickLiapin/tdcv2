"""What an expression reads: which of its words are columns, and which are just words.

TDC lets a bare word stand for its own text — ``if="Gender == Male"``,
``expr="BMI > 25 ? over : normal"`` — so an unknown name is not an error everywhere. WHERE it
stands decides:

* arithmetic, a function's argument, the left of a comparison, the test of a ternary: a NAME.
  One that is no column is a typo;
* the right of a comparison and the branches of a ternary: a WORD, when no column has that name.

The second half is what the checks here watch. ``N > 5 ? Pricee : 0`` prints the word "Pricee" on
half the rows, which is right if it is a label and wrong if it is a typo for ``Price``; TDC330
says which reading the run takes. And a record — a compound, a pool reference, a pool with a
lifetime — is never a word: ``LP.zz`` where LP has no such field used to be read as the five
characters "LP.zz", and ``count()`` of them is one.
"""

from __future__ import annotations

from collections.abc import Collection, Mapping, Sequence
from dataclasses import dataclass

from ..errors import Diagnostic
from ..errors.diagnostic import closest_match, did_you_mean
from ..expr.chain import arms_of, chain_of
from ..expr.parse import Binary, Call, Conditional, Member, Name, Node, Unary
from .checks import ROW_BUILTIN_ORDER

#: Operators whose right side may be a bare word rather than a name.
COMPARISONS = ("==", "!=", "===", "!==", "<", ">", "<=", ">=")


@dataclass(frozen=True, slots=True)
class Read:
    """One name or word of an expression."""

    #: As it is written: ``Price``, ``Lines.total``.
    text: str
    #: The column this word is compared with, when there is exactly that on the other side.
    beside: str | None = None
    #: A bare word right of ``==`` or ``!=``: the text to match, whatever else has that name.
    matched: bool = False

    @property
    def root(self) -> str:
        """The part before the first dot."""
        return self.text.partition(".")[0]


@dataclass(frozen=True, slots=True)
class VisibleNames:
    """The names an expression can see, and what is known about them."""

    #: Every declared name, fields included, in the order declared.
    declared: Sequence[str]
    #: Of those, the records — a compound, a pool reference — which have fields and no value.
    records: Collection[str]
    #: The columns whose values the config writes down.
    finite_values: Mapping[str, list[str]]

    def fields_of(self, root: str) -> list[str]:
        """The fields of ``root`` when it is a record; none for anything else."""
        # A pool with a lifetime is no sequence: only its fields are declared, never its own name.
        if root in self.declared and root not in self.records:
            return []
        prefix = f"{root}."
        return list(dict.fromkeys(n[len(prefix) :] for n in self.declared if n.startswith(prefix)))


@dataclass(frozen=True, slots=True)
class Site:
    """Where a complaint about a read goes, and the attribute as the message names it."""

    attribute: str
    line: int
    column: int


def read_of(node: Node, beside: str | None = None) -> Read | None:
    """The name a node spells, or None when it spells none (``a.b[0]`` is TDC103's business)."""
    if isinstance(node, Name):
        return Read(node.value, beside)
    return Read(node.dotted, beside) if isinstance(node, Member) else None


def compared_column(node: Node) -> str | None:
    """The plain column name on the other side of a comparison."""
    return node.value if isinstance(node, Name) else None


def matched_word(node: Binary) -> Read | None:
    """The bare word an equality matches a value of the row with, or None when there is none."""
    if node.op not in ("==", "!=", "===", "!==") or not isinstance(node.right, Name):
        return None
    if not isinstance(node.left, (Name, Member, Call)):
        return None  # a number written out is never equal to a word
    return Read(node.right.value, compared_column(node.left), matched=True)


def reads_of(root: Node) -> tuple[list[Read], list[Read]]:
    """Every name and every word of an expression whose VALUE is wanted, in the order written.

    ``expr=`` and a distribution's parameters. A condition sorts its own: there
    ``starts_with(Name, Pan)`` has a word in it.
    """
    # Each spelling once, where it first stood and beside what it last did.
    names: dict[str, Read] = {}
    words: dict[str, Read] = {}

    def walk(node: Node, word: bool, beside: str | None = None) -> None:
        read = read_of(node, beside)
        if read is not None:
            (words if word else names)[read.text] = read
        elif isinstance(node, Binary):
            first, operators = chain_of(node)
            walk(first, False)
            for each in operators:
                compare = each.op in COMPARISONS
                matched = matched_word(each)
                if matched is not None:
                    words[matched.text] = matched
                    continue
                # What stands on the left of an operator is a value, even where a word is wanted.
                as_word = compare or (word and each is node)
                walk(each.right, as_word, compared_column(each.left) if compare else None)
        elif isinstance(node, Unary):
            walk(node.operand, word)
        elif isinstance(node, Conditional):
            arms, otherwise = arms_of(node)
            for arm in arms:
                walk(arm.test, False)
                walk(arm.consequent, True)
            walk(otherwise, True)
        elif isinstance(node, Call):
            for arg in node.args:
                walk(arg, False)
        # The elements of a [list] are values by definition, so nothing in one is a typo.

    walk(root, False)
    return list(names.values()), list(words.values())


def settle_record(read: Read, names: VisibleNames, site: Site) -> tuple[bool, Diagnostic | None]:
    """TDC215 for a record read as if it were a value, or by a field it does not have.

    Whether the read is settled — a record's own field included — so that nothing else is asked
    about it, and the complaint if there is one.
    """
    if read.text in names.declared and read.text not in names.records:
        return True, None
    fields = names.fields_of(read.root)
    if not fields:
        return False, None
    if read.text == read.root:
        # ``Gender == Male`` beside a record called Male asks about the word, and reads it. Only a
        # column known never to hold it leaves the record as what was meant.
        held = names.finite_values.get(read.beside or "")
        if read.matched and (held is None or read.text in held):
            return True, None
        listed = ", ".join(f"{read.root}.{f}" for f in fields)
        return True, Diagnostic.error(
            "TDC215",
            f'"{read.text}" in {site.attribute}= has no value of its own — it is a group of fields',
            f"Read one of them: {listed}.",
            site.line,
            site.column,
        )
    near = closest_match(read.text[len(read.root) + 1 :], fields)
    return True, Diagnostic.error(
        "TDC215",
        f'"{read.text}" in {site.attribute}= is not a field of "{read.root}"',
        f'Fields of "{read.root}": {", ".join(fields)}.',
        site.line,
        site.column,
        did_you_mean(f"{read.root}.{near}" if near else ""),
    )


def near_column_warning(read: Read, names: VisibleNames, site: Site) -> Diagnostic | None:
    """TDC330: a word read as text that looks like a column misspelled. It may be a label."""
    # Where the other side's values are written down they answer the question: the word is one of
    # them, or TDC216 says it never comes up.
    if read.beside is not None and read.beside in names.finite_values:
        return None
    near = _near_column(read.text, names)
    if not near:
        return None
    return Diagnostic.warning(
        "TDC330",
        f'"{read.text}" in {site.attribute}= names no column, so it is read as the text '
        f'"{read.text}"',
        f"For the column, write {near}. If the word itself is meant, quote it — '{read.text}' — "
        "and this warning goes away.",
        site.line,
        site.column,
        did_you_mean(near),
    )


def _near_column(word: str, names: VisibleNames) -> str:
    """The column a word is one slip away from, or "".

    Closer than the usual "did you mean", which is asked about a name already known to be wrong
    and may guess freely. Here the word is probably right: three edits turn ``Male`` into ``Age``,
    and one turns ``Mc`` into nothing like ``N``. So one slip for a short word — a letter too many,
    too few or wrong, or two neighbours swapped — two for a longer one, and in a word of one or
    two letters only the case.
    """
    known = [*names.declared, *ROW_BUILTIN_ORDER]
    if word in known:
        return ""
    columns = [n for n in known if ("." in n) == ("." in word) and n not in names.records]
    if len(word) < 3:
        return next((n for n in columns if n.lower() == word.lower()), "")
    swapped = next((n for n in columns if _neighbours_swapped(word, n)), "")
    return swapped or closest_match(word, columns, 1 if len(word) < 5 else 2)


def _neighbours_swapped(a: str, b: str) -> bool:
    return len(a) == len(b) and any(
        a[i] != a[i + 1] and a == b[:i] + b[i + 1] + b[i] + b[i + 2 :] for i in range(len(b) - 1)
    )
