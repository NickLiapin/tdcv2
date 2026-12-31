"""The tiny expression language behind ``if="..."``.

Comparison (``== != < > <= >=``), logic (``&& || !``) and arithmetic (``+ - * /``) over sequence
values, numbers and quoted strings.

The reference parses these with jsep, a JavaScript expression parser, so the precedence table
below is jsep's rather than one chosen here. Reproducing it matters: ``a == b && c`` has to bind
the same way in every implementation, or two engines disagree about which rows appear — the kind of
difference no test of a single value would catch.

A bare word that names no sequence is its own value: ``Gender == Male`` works without quoting
"Male", which is how configs have always been written.
"""

from __future__ import annotations

from dataclasses import dataclass

from ..lib import text
from ..lib.int64 import is_int64
from ..lib.text import trim

#: What the parser says when an expression is complete and the input is not — `A B`,
#: `A , B`, `A ;`. Agreed beside the only place that writes it, so the validator can
#: give the same sentence the other four implementations give without matching prose.
NOT_ONE_EXPRESSION = "this is not a single expression"

# jsep's binary precedence, verbatim. Higher binds tighter.
#
# The bitwise and shift operators are here even though the engine implements none of them, and
# that is the point: the reference parses whatever jsep parses and then refuses the operator BY
# NAME. A port whose table stopped at the supported set answered `x & 1` with a syntax error
# pointing at the ampersand, which tells the reader nothing about what to write instead.
PRECEDENCE = {
    "||": 1,
    "&&": 2,
    "|": 3,
    "^": 4,
    "&": 5,
    "==": 6,
    "!=": 6,
    "===": 6,
    "!==": 6,
    "<": 7,
    ">": 7,
    "<=": 7,
    ">=": 7,
    "<<": 8,
    ">>": 8,
    ">>>": 8,
    "+": 9,
    "-": 9,
    "*": 10,
    "/": 10,
    "%": 10,
    # A word operator rather than a symbol; the tokenizer keeps it from swallowing
    # a sequence called "index".
    "in": 7,
}

#: What ``\\c`` writes inside a string: a tab, a line break and the rest of the reference's list.
#: Any other character stands for itself.
_ESCAPED = {"n": "\n", "r": "\r", "t": "\t", "b": "\b", "f": "\f", "v": "\v"}

# Longest first, so `<=` is never read as `<` followed by a stray `=`, and `&&` never as two `&`.
_OPERATORS = (
    ">>>",
    "===",
    "!==",
    "==",
    "!=",
    "<=",
    ">=",
    "&&",
    "||",
    "<<",
    ">>",
    "<",
    ">",
    "+",
    "-",
    "*",
    "/",
    "%",
    "&",
    "|",
    "^",
)


def _is_digit(c: str) -> bool:
    """0 to 9. ``isdigit`` also takes the digits of other scripts, which no number here has."""
    return "0" <= c <= "9"


def _begins_name(c: str) -> bool:
    """A letter, ``_``, ``$``, or anything outside ASCII that is no space.

    Every script's letters and the marks written on them, without asking a table of letters that
    each language keeps its own edition of.
    """
    return c.isalpha() or c in ("_", "$") if c.isascii() else not text.is_space(c)


def _in_name(c: str) -> bool:
    return _begins_name(c) or _is_digit(c)


class Node:
    __slots__ = ()


def _whole_or_float(text: str):
    """A literal's own text as an exact whole number where it is one.

    Digits and an optional sign, nothing else: a point or an exponent means the
    author wrote a fraction and meant one.
    """
    body = text[1:] if text[:1] in "+-" else text
    if body.isdigit():
        v = int(text)
        if is_int64(v):
            return v
    return float(text)


@dataclass(frozen=True, slots=True)
class Num(Node):
    # int when the literal was written as a whole number that fits the signed
    # 64-bit domain, float otherwise. The distinction has to survive parsing:
    # forcing float here loses the argument before anything can protect it —
    # 9007199254740993 arrives as 9007199254740992 and no later care puts the
    # digit back.
    value: float | int


@dataclass(frozen=True, slots=True)
class Str(Node):
    value: str


@dataclass(frozen=True, slots=True)
class Bool(Node):
    value: bool


@dataclass(frozen=True, slots=True)
class Null(Node):
    pass


@dataclass(frozen=True, slots=True)
class Name(Node):
    value: str


@dataclass(frozen=True, slots=True)
class Member(Node):
    """A dotted reference: a compound field, a value test, or a literal — resolved at evaluation."""

    dotted: str


@dataclass(frozen=True, slots=True)
class Binary(Node):
    op: str
    left: Node
    right: Node


@dataclass(frozen=True, slots=True)
class Unary(Node):
    op: str
    operand: Node


@dataclass(frozen=True, slots=True)
class Array(Node):
    """``[US, CA, MX]`` — only ever the right side of ``in``."""

    items: tuple[Node, ...]


@dataclass(frozen=True, slots=True)
class Conditional(Node):
    """``a ? b : c`` — picks a VALUE, which is then compared like any other."""

    test: Node
    consequent: Node
    alternate: Node


@dataclass(frozen=True, slots=True)
class Call(Node):
    """``abs(x)`` — a call on a bare name, with its arguments already parsed."""

    name: str
    args: tuple[Node, ...]


@dataclass(frozen=True, slots=True)
class Computed(Node):
    """``x[0]`` — subscripting, which the evaluator does not implement.

    Parsed rather than rejected so the complaint can name what is unsupported. A parser stricter
    than the reference's turns "computed member access is not supported" into "syntax error", and
    the second says nothing about what to write instead.
    """

    obj: Node


# A hard ceiling on nesting. The parser recurses per "(", so a generated "((((...))))" is a stack
# overflow for the price of a text file. Real expressions nest a handful. The scan is linear and
# quote-aware; the same ceiling lives in every implementation.
_MAX_EXPR_NESTING = 32

_SIGNS = "!-+~"


def _nesting_of(source: str) -> int:
    """How deep the expression goes.

    A level is a bracket, the middle of ``? :``, and every sign after the first in a row of them,
    ``!!!V``. Terms side by side are not nested, however many there are, and neither is a ``? :``
    after another one's colon.
    """
    # The levels each bracket and each "?" still open has added.
    opened: list[int] = []
    depth = 0
    deepest = 0
    signs = 0
    in_string: str | None = None
    escaped = False
    for ch in source:
        if escaped:
            escaped = False
            continue
        if in_string is not None:
            if ch == "\\":
                escaped = True
            elif ch == in_string:
                in_string = None
            continue
        if text.is_space(ch):
            continue
        if ch in _SIGNS:
            signs += 1
            deepest = max(deepest, depth + signs - 1)
            continue
        if ch in ("'", '"'):
            in_string = ch
        elif ch in ("(", "[", "?"):
            levels = max(1, signs)
            opened.append(levels)
            depth += levels
            deepest = max(deepest, depth)
        elif ch in (")", "]", ":"):
            depth -= opened.pop() if opened else 0
        signs = 0
    return deepest


def parse(source: str) -> Node:
    """One expression, as a tree. ``ValueError`` on text that is none, and on what nests past the
    ceiling."""
    if _nesting_of(source) > _MAX_EXPR_NESTING:
        raise ValueError(f"nests deeper than {_MAX_EXPR_NESTING} levels")
    if not trim(source):
        # Nothing at all is not one expression either. The reference's parser reads an empty
        # condition as a list of none, and says of it what it says of `A B`.
        raise ValueError(NOT_ONE_EXPRESSION)
    parser = _Parser(source)
    result = parser.ternary(0)
    parser.skip_space()
    if not parser.done():
        # More text after a complete expression. The reference's parser reads on, expression
        # after expression, skipping `;` and `,` between them, and fails on whatever it cannot
        # read — a stray character is named as one. Only when the rest reads too is it "not one
        # expression".
        while not parser.done():
            if parser.src[parser.pos] in ";,":
                parser.pos += 1
            else:
                at = parser.pos
                try:
                    parser.ternary(0)
                except _UnreadableError as e:
                    if e.at != at:
                        raise
                    raise ValueError(f'Unexpected "{parser.src[at]}" at character {at}') from None
            parser.skip_space()
        raise ValueError(NOT_ONE_EXPRESSION)
    return result


class _RanOutError(ValueError):
    """The expression ended where a value was expected, and WHERE it ended.

    Its own type rather than a message: the caller knows which operator the value was missing
    after, and only the caller can say so. A subclass of ValueError, not a bare Exception —
    nothing catches it above the parser, so escaping uncaught it would leave the run with no
    diagnostic at all where it used to have one.
    """

    def __init__(self, at: int) -> None:
        super().__init__(f"Expected expression at character {at}")
        self.at = at


class _UnreadableError(ValueError):
    """A character no token can start with, and WHERE it stands.

    Its own type for the same reason as ``_RanOutError``: straight after a binary operator the
    reference names the operator the value is missing after — ``A ==== a`` is "Expected
    expression after === at character 5" — and only the operator's caller can say so.
    Anywhere else it reads as the plain sentence it carries.
    """

    def __init__(self, message: str, at: int) -> None:
        super().__init__(message)
        self.at = at


class _Parser:
    """Precedence climbing over a hand-written tokenizer."""

    __slots__ = ("pos", "src")

    def __init__(self, src: str) -> None:
        self.src = src
        self.pos = 0

    def done(self) -> bool:
        return self.pos >= len(self.src)

    def rest(self) -> str:
        return self.src[self.pos :]

    def skip_space(self) -> None:
        while self.pos < len(self.src) and text.is_space(self.src[self.pos]):
            self.pos += 1

    def ternary(self, min_precedence: int) -> Node:
        """``a ? b : c``, which binds looser than every binary operator.

        Wrapping the binary loop rather than living inside it is what makes
        ``x > 1 ? a : b`` read as ``(x > 1) ? a : b`` and not ``x > (1 ? a : b)``.
        """
        last = self.expression(min_precedence)
        # One arm after another: a ladder of `? :` is as long as its writer needs, and a call per
        # arm would end the run at a few hundred.
        arms: list[tuple[Node, Node]] = []
        while True:
            self.skip_space()
            if self.done() or self.src[self.pos] != "?":
                break
            self.pos += 1
            consequent = self._operand("Expected expression")
            self.skip_space()
            if self.done() or self.src[self.pos] != ":":
                # Named by what is missing and where, like every other parse failure.
                raise ValueError(f"Expected : at character {self.pos}")
            self.pos += 1
            arms.append((last, consequent))
            last = self._operand("Expected expression", lambda: self.expression(0))
        for test, consequent in reversed(arms):
            last = Conditional(test, consequent, last)
        return last

    def _operand(self, missing: str, read=None, ran_out: str | None = None) -> Node:
        """A part the construct around it cannot do without — named by that construct.

        When nothing readable starts where the part should, the reference's parser says what is
        missing in the construct's own words — a branch of ``? :``, an argument, a unary operand —
        and where. ``ran_out`` is the words for the text ending there instead, where they differ:
        an argument list that stops is missing its closing bracket. Anything wrong deeper inside
        the part is the part's own failure.
        """
        self.skip_space()
        at = self.pos
        try:
            return (read or (lambda: self.ternary(0)))()
        except (_RanOutError, _UnreadableError) as e:
            if e.at != at:
                raise
            words = ran_out if ran_out is not None and isinstance(e, _RanOutError) else missing
            raise ValueError(f"{words} at character {at}") from None

    def expression(self, min_precedence: int) -> Node:
        left = self._unary()
        while True:
            self.skip_space()
            op = self._peek_operator()
            if op is None or PRECEDENCE[op] < min_precedence:
                return left
            self.pos += len(op)
            # Left-associative: the right operand stops at anything this loop can handle itself.
            #
            # A missing right operand is named by the OPERATOR it is missing after, and by where
            # the expression ran out: "Expected expression after >= at character 4" rather than
            # one sentence for every way a parse can end early. The reference says it that way
            # and a reader with `if="A >= "` needs to know which half is missing.
            self.skip_space()
            operand_at = self.pos
            try:
                right = self.expression(PRECEDENCE[op] + 1)
            except _RanOutError as e:
                raise ValueError(f"Expected expression after {op} at character {e.at}") from None
            except _UnreadableError as e:
                # Only when the operand's FIRST character is the one nothing can read: deeper
                # in, the failure belongs to whatever was being read there.
                if e.at != operand_at:
                    raise
                raise ValueError(f"Expected expression after {op} at character {e.at}") from None
            left = Binary(op, left, right)

    def _unary(self) -> Node:
        self.skip_space()
        if self.pos < len(self.src):
            c = self.src[self.pos]
            if c == "!" and not self.src.startswith("!=", self.pos):
                self.pos += 1
                return Unary("!", self._operand("missing unaryOp argument", self._unary))
            if c == "+" or (c == "-" and not self._number_starts()):
                self.pos += 1
                return Unary(c, self._operand("missing unaryOp argument", self._unary))
            if c == "~":
                # Parsed, then refused by the evaluator. The reference's expression library
                # accepts it too, and both have to refuse the same configs for the same stated
                # reason — "unsupported operator" says more than "syntax error" does.
                self.pos += 1
                return Unary("~", self._operand("missing unaryOp argument", self._unary))
        return self._primary()

    def _number_starts(self) -> bool:
        """A leading ``-`` belongs to the number when a digit follows it directly."""
        return self.pos + 1 < len(self.src) and _is_digit(self.src[self.pos + 1])

    def _primary(self) -> Node:
        self.skip_space()
        if self.done():
            raise _RanOutError(self.pos)
        c = self.src[self.pos]

        if c == "(":
            opened = self.pos
            self.pos += 1
            try:
                inner = self.ternary(0)
            except _RanOutError:
                raise ValueError(f"Unclosed ( at character {len(self.src)}") from None
            self.skip_space()
            if self.done() or self.src[self.pos] != ")":
                if self.done():
                    raise ValueError(f"Unclosed ( at character {len(self.src)}")
                raise ValueError(f"Expected ) at character {self.pos}")
            del opened
            self.pos += 1
            return inner

        if c == "[":
            self.pos += 1
            return Array(self._listed("]"))

        if c in ("'", '"'):
            return self._string(c)

        if _is_digit(c) or c == "." or (c == "-" and self._number_starts()):
            return self._number()

        if _begins_name(c):
            value = self._word()
            self.skip_space()
            # A call, but only on a bare name: ``abs(x)`` and never ``obj.method(x)``. The
            # reference restricts it the same way, and the validator says so with a position.
            if isinstance(value, Name) and not self.done() and self.src[self.pos] == "(":
                self.pos += 1
                args = self._listed(")")
                self.skip_space()
                return Call(value.value, args)
            while not self.done() and self.src[self.pos] == "[":
                self.pos += 1
                self.expression(0)
                self.skip_space()
                if self.done() or self.src[self.pos] != "]":
                    raise ValueError(f"Unclosed [ at character {self.pos}")
                self.pos += 1
                self.skip_space()
                value = Computed(value)
            return value

        # Named by the one character nothing can start with, and where it stands — the
        # reference's parser words it this way, and the validator quotes the sentence.
        raise _UnreadableError(f'Unexpected "{c}" at character {self.pos}', self.pos)

    def _listed(self, close: str) -> tuple[Node, ...]:
        """The values up to ``close``, a comma between every two."""
        values: list[Node] = []
        self.skip_space()
        if not self.done() and self.src[self.pos] == close:
            self.pos += 1
            return ()
        while True:
            self.skip_space()
            if self.done():
                raise ValueError(f"Expected {close} at character {self.pos}")
            at = self.pos
            try:
                values.append(self.ternary(0))
            except _UnreadableError as e:
                if e.at != at:
                    raise
                raise ValueError(f'Unexpected "{self.src[at]}" at character {at}') from None
            self.skip_space()
            if self.done():
                raise ValueError(f"Expected {close} at character {self.pos}")
            c = self.src[self.pos]
            if c not in (",", close):
                raise ValueError(f"Expected comma at character {self.pos}")
            self.pos += 1
            if c == close:
                return tuple(values)

    def _string(self, quote: str) -> Node:
        self.pos += 1
        out: list[str] = []
        while self.pos < len(self.src) and self.src[self.pos] != quote:
            c = self.src[self.pos]
            if c == "\\" and self.pos + 1 < len(self.src):
                self.pos += 1
                c = _ESCAPED.get(self.src[self.pos], self.src[self.pos])
            out.append(c)
            self.pos += 1
        if self.done():
            raise ValueError(f'Unclosed quote after "{"".join(out)}" at character {self.pos}')
        self.pos += 1
        return Str("".join(out))

    def _number(self) -> Node:
        """A number: digits, one point, an exponent. What stands against it has to be no name."""
        start = self.pos
        if self.src[self.pos] == "-":
            self.pos += 1
        digits_from = self.pos
        self._digits()
        if self._at("."):
            self.pos += 1
            self._digits()
        if self.src[digits_from : self.pos] == ".":
            raise ValueError(f"Unexpected period at character {self.pos}")
        if self.src[self.pos : self.pos + 1] in ("e", "E"):
            self.pos += 1
            if self.src[self.pos : self.pos + 1] in ("+", "-"):
                self.pos += 1
            exponent_from = self.pos
            self._digits()
            if self.pos == exponent_from:
                shown = self.src[digits_from : self.pos + 1]
                raise ValueError(f"Expected exponent ({shown}) at character {self.pos}")
        if not self.done() and _begins_name(self.src[self.pos]):
            shown = self.src[digits_from : self.pos + 1]
            raise ValueError(
                f"Variable names cannot start with a number ({shown}) at character {self.pos}"
            )
        if self._at("."):
            raise ValueError(f"Unexpected period at character {self.pos}")
        return Num(_whole_or_float(self.src[start : self.pos]))

    def _digits(self) -> None:
        while self.pos < len(self.src) and _is_digit(self.src[self.pos]):
            self.pos += 1

    def _at(self, c: str) -> bool:
        return self.src[self.pos : self.pos + 1] == c

    def _word(self) -> Node:
        parts = [self._identifier()]
        while self.pos < len(self.src) and self.src[self.pos] == ".":
            self.pos += 1
            parts.append(self._identifier())
        if len(parts) == 1:
            name = parts[0]
            if name == "true":
                return Bool(True)
            if name == "false":
                return Bool(False)
            if name == "null":
                return Null()
            return Name(name)
        return Member(".".join(parts))

    def _identifier(self) -> str:
        start = self.pos
        if self.done() or not _begins_name(self.src[self.pos]):
            shown = self.src[self.pos : self.pos + 1]
            raise ValueError(f"Unexpected {shown} at character {self.pos}")
        while self.pos < len(self.src) and _in_name(self.src[self.pos]):
            self.pos += 1
        return self.src[start : self.pos]

    def _peek_operator(self) -> str | None:
        # `in` is a WORD, so it only counts when what follows cannot continue an
        # identifier — otherwise a sequence called "index" would be read as the
        # operator followed by "dex".
        if self.src.startswith("in", self.pos):
            after = self.pos + 2
            if after >= len(self.src) or not _in_name(self.src[after]):
                before = self.src[self.pos - 1] if self.pos > 0 else " "
                if not _in_name(before):
                    return "in"
        for op in _OPERATORS:
            if self.src.startswith(op, self.pos):
                return op
        return None
