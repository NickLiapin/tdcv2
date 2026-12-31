using Tdcv2.Format;
using System.Globalization;
using System.Text;

namespace Tdcv2.Expr;

/// <summary>
/// The tiny expression language behind <c>if="..."</c>.
/// </summary>
/// <remarks>
/// <para>
/// Comparison (<c>== != &lt; &gt; &lt;= &gt;=</c>), logic (<c>&amp;&amp; || !</c>) and arithmetic
/// (<c>+ - * /</c>) over sequence values, numbers and quoted strings.
/// </para>
/// <para>
/// The reference parses these with jsep, a JavaScript expression parser, so the precedence table
/// below is jsep's rather than one chosen here. Reproducing it matters: an expression like
/// <c>a == b &amp;&amp; c</c> has to bind the same way in every implementation or the engines
/// disagree about which rows appear — the kind of difference no test of a single value would
/// catch.
/// </para>
/// <para>
/// A bare word that names no sequence is its own value: <c>Gender == Male</c> works without
/// quoting "Male", which is how configs have always been written.
/// </para>
/// </remarks>
public abstract record Expr
{
    /// <summary>What the parser says when an expression is complete and the input is
    /// not — <c>A B</c>, <c>A , B</c>, <c>A ;</c>. Agreed beside the only place that
    /// writes it, so the validator gives the same sentence the other four
    /// implementations give without matching prose.</summary>
    public const string NotOneExpression = "this is not a single expression";

    public sealed record Num(double Value) : Expr;

    /// <summary>
    /// A literal written as a whole number, kept as one.
    ///
    /// <para>Forcing it to double at parse time would lose the argument before anything could
    /// protect it: 9007199254740993 becomes 9007199254740992, and no later care puts the digit
    /// back.</para>
    /// </summary>
    public sealed record Int(long Value) : Expr;

    public sealed record Str(string Value) : Expr;

    public sealed record Bool(bool Value) : Expr;

    public sealed record Null : Expr;

    public sealed record Name(string Value) : Expr;

    /// <summary>A dotted reference: a compound field, a value test, or a literal — resolved later.</summary>
    public sealed record Member(string Dotted) : Expr;

    public sealed record Binary(string Op, Expr Left, Expr Right) : Expr;

    public sealed record Unary(string Op, Expr Operand) : Expr;

    /// <summary><c>abs(x)</c> — a call on a bare name, with its arguments already parsed.</summary>
    public sealed record Call(string Callee, IReadOnlyList<Expr> Args) : Expr;

    /// <summary><c>[US, CA, MX]</c> — only ever the right side of <c>in</c>.</summary>
    public sealed record Arr(IReadOnlyList<Expr> Items) : Expr;

    /// <summary><c>a ? b : c</c> — picks a VALUE, which is then compared like any other.</summary>
    public sealed record Conditional(Expr Test, Expr Consequent, Expr Alternate) : Expr;

    /// <summary>
    /// <c>x[0]</c> — subscripting, which the evaluator does not implement.
    /// </summary>
    /// <remarks>
    /// Parsed rather than rejected so the complaint can name what is unsupported. A parser
    /// stricter than the reference's turns "computed member access is not supported" into "syntax
    /// error", and the second says nothing about what to write instead.
    /// </remarks>
    public sealed record Computed(Expr Object) : Expr;

    /// <summary>jsep's binary precedence, verbatim. Higher binds tighter.</summary>
    public static IReadOnlyDictionary<string, int> Precedence { get; } = new Dictionary<string, int>
    {
        ["||"] = 1,
        ["&&"] = 2,
        ["|"] = 3,
        ["^"] = 4,
        ["&"] = 5,
        ["=="] = 6,
        ["!="] = 6,
        ["==="] = 6,
        ["!=="] = 6,
        ["<"] = 7,
        [">"] = 7,
        ["<="] = 7,
        [">="] = 7,
        ["<<"] = 8,
        [">>"] = 8,
        [">>>"] = 8,
        ["+"] = 9,
        ["-"] = 9,
        ["*"] = 10,
        ["/"] = 10,
        ["%"] = 10,
        // A word operator rather than a symbol; PeekOperator keeps it from
        // swallowing a sequence called "index".
        ["in"] = 7,
    };

    /// <summary>
    /// A hard ceiling on nesting. The parser recurses per '(', so a generated "((((...))))" is a
    /// stack overflow — which kills a .NET process outright — for the price of a text file. Real
    /// expressions nest a handful. The scan is linear and quote-aware; the same ceiling lives in
    /// every implementation.
    /// </summary>
    private const int MaxExprNesting = 32;

    /// <summary>
    /// How deep the expression goes. A level is a bracket, the middle of <c>? :</c>, and every sign
    /// after the first in a row of them, <c>!!!V</c>. Terms side by side are not nested, however
    /// many there are, and neither is a <c>? :</c> after another one's colon.
    /// </summary>
    private static int NestingOf(string source)
    {
        // The levels each bracket and each '?' still open has added.
        var open = new Stack<int>();
        int depth = 0;
        int deepest = 0;
        int signs = 0;
        char inString = '\0';
        bool escaped = false;
        foreach (char ch in source)
        {
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (inString != '\0')
            {
                if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == inString)
                {
                    inString = '\0';
                }

                continue;
            }

            if (Whitespace.IsSpace(ch))
            {
                continue;
            }

            if (ch is '!' or '-' or '+' or '~')
            {
                signs++;
                deepest = Math.Max(deepest, depth + signs - 1);
                continue;
            }

            if (ch is '\'' or '"')
            {
                inString = ch;
            }
            else if (ch is '(' or '[' or '?')
            {
                int levels = Math.Max(1, signs);
                open.Push(levels);
                depth += levels;
                deepest = Math.Max(deepest, depth);
            }
            else if (ch is ')' or ']' or ':')
            {
                depth -= open.TryPop(out int added) ? added : 0;
            }

            signs = 0;
        }

        return deepest;
    }

    public static Expr Parse(string source)
    {
        if (NestingOf(source) > MaxExprNesting)
        {
            throw new ArgumentException(
                $"nests deeper than {MaxExprNesting} levels");
        }

        // Exactly one, with no separator left hanging after it, is a condition; none (`if=""`)
        // or two (`A B`, `A , B`) is not.
        List<Expr> found = ReadAll(source);
        string trimmed = source.Trimmed();
        if (found.Count != 1 || trimmed.EndsWith(';') || trimmed.EndsWith(','))
        {
            throw new ArgumentException(NotOneExpression);
        }

        return found[0];
    }

    /// <summary>
    /// The tree the reference's parser hands its NAME checks, or null when it hands back none.
    /// </summary>
    /// <remarks>
    /// jsep returns the one expression of <c>A ;</c>, so the reference still names an undeclared
    /// <c>A</c> beside the TDC100 that refuses the shape. <see cref="Parse"/> refuses it outright,
    /// which is right for running a condition and wrong for asking what it reads. Two expressions
    /// side by side read nothing, as in the reference, and neither does one past the ceiling.
    /// Throws, like <see cref="Parse"/>, on text that is not an expression at all.
    /// </remarks>
    public static Expr? ParseForNames(string source)
    {
        if (NestingOf(source) > MaxExprNesting)
        {
            return null;
        }

        List<Expr> found = ReadAll(source);
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>
    /// Every top-level expression, read the way jsep's top level reads them: one after another,
    /// a <c>;</c> or <c>,</c> between them skipped.
    /// </summary>
    /// <remarks>
    /// Reading on past the first is what lets <c>A #</c> be refused for the character it cannot
    /// read, as the reference refuses it, rather than for the shape.
    /// </remarks>
    private static List<Expr> ReadAll(string source)
    {
        // A separator before the first expression has nothing to separate.
        string body = Whitespace.Trim(source);
        if (body.StartsWith(',') || body.StartsWith(';'))
        {
            throw new ArgumentException(
                $"Unexpected \"{body[0]}\" at character {source.IndexOf(body[0])}");
        }

        var parser = new Parser(source);
        var found = new List<Expr>();
        while (true)
        {
            parser.SkipSpace();
            if (parser.Done)
            {
                return found;
            }

            if (parser.AtSeparator)
            {
                parser.Skip();
                continue;
            }

            found.Add(parser.Ternary(0));
        }
    }

    /// <summary>Precedence climbing over a hand-written tokenizer.</summary>
    private sealed class Parser
    {
        private static readonly string[] Operators =
        {
            // Longest first, so `<=` is never read as `<` followed by a stray `=`, and `&&`
            // never as two `&`. The bitwise and shift operators are here even though the engine
            // implements none of them: the reference parses whatever jsep parses and then refuses
            // the operator BY NAME, and a tokenizer that stopped at the supported set answered
            // `x & 1` with a syntax error pointing at the ampersand.
            ">>>", "===", "!==", "==", "!=", "<=", ">=", "&&", "||", "<<", ">>", "<", ">",
            "+", "-", "*", "/", "%", "&", "|", "^",
        };

        private readonly string _src;
        private int _pos;

        internal Parser(string src) => _src = src;

        internal bool Done => _pos >= _src.Length;

        internal string Rest => _src[_pos..];

        /// <summary>A <c>;</c> or <c>,</c> between two top-level expressions.</summary>
        internal bool AtSeparator => !Done && _src[_pos] is ';' or ',';

        internal void Skip() => _pos++;

        internal void SkipSpace()
        {
            while (_pos < _src.Length && Whitespace.IsSpace(_src[_pos]))
            {
                _pos++;
            }
        }

        /// <summary><c>a ? b : c</c>, which binds looser than every binary operator.</summary>
        /// <remarks>
        /// Wrapping the binary loop rather than living inside it is what makes
        /// <c>x > 1 ? a : b</c> read as <c>(x > 1) ? a : b</c>.
        /// </remarks>
        internal Expr Ternary(int minPrecedence)
        {
            Expr last = Expression(minPrecedence);
            // One arm after another: a ladder of `? :` is as long as its writer needs, and a call
            // per arm would end the process on a long one.
            var arms = new List<(Expr Test, Expr Consequent)>();
            SkipSpace();
            while (!Done && _src[_pos] == '?')
            {
                _pos++;
                Expr consequent = Ternary(0);
                SkipSpace();
                if (Done || _src[_pos] != ':')
                {
                    // Named by what is missing and where, like every other parse failure.
                    throw new ArgumentException($"Expected : at character {_pos}");
                }

                _pos++;
                arms.Add((last, consequent));
                last = Expression(0);
                SkipSpace();
            }

            for (int i = arms.Count - 1; i >= 0; i--)
            {
                last = new Conditional(arms[i].Test, arms[i].Consequent, last);
            }

            return last;
        }

        internal Expr Expression(int minPrecedence)
        {
            Expr left = UnaryExpr();
            while (true)
            {
                SkipSpace();
                string? op = PeekOperator();
                if (op is null)
                {
                    return left;
                }

                int precedence = Precedence[op];
                if (precedence < minPrecedence)
                {
                    return left;
                }

                _pos += op.Length;
                // Left-associative: the right operand stops at anything this loop can handle.
                //
                // A missing right operand is named by the OPERATOR it is missing after: a reader
                // with `if="A >= "` needs to know which half is gone, not merely that it ended.
                Expr right;
                try
                {
                    right = Expression(precedence + 1);
                }
                catch (RanOutException e)
                {
                    throw new ArgumentException(
                        $"Expected expression after {op} at character {e.At}");
                }
                catch (NoTokenException e)
                {
                    // `A ==== a`: the fourth `=` begins no value, so what is missing is the
                    // operand of the `===` before it — the reference's wording, and its position.
                    throw new ArgumentException(
                        $"Expected expression after {op} at character {e.At}");
                }
                left = new Binary(op, left, right);
            }
        }

        private Expr UnaryExpr()
        {
            SkipSpace();
            if (_pos < _src.Length)
            {
                char c = _src[_pos];
                if (c == '!' && !_src.AsSpan(_pos).StartsWith("!=".AsSpan(), StringComparison.Ordinal))
                {
                    _pos++;
                    return new Unary("!", UnaryExpr());
                }

                if (c == '+' || (c == '-' && !IsNumberStart()))
                {
                    _pos++;
                    return new Unary(c.ToString(), UnaryExpr());
                }

                // `~` parses and then fails validation, rather than failing to parse. The
                // reference's expression library accepts it too, and both have to refuse the same
                // configs for the same stated reason — "unsupported operator" says more than
                // "syntax error" does.
                if (c == '~')
                {
                    _pos++;
                    return new Unary("~", UnaryExpr());
                }
            }

            return Primary();
        }

        /// <summary>A leading <c>-</c> belongs to the number when a digit follows it directly.</summary>
        private bool IsNumberStart() => _pos + 1 < _src.Length && IsDigit(_src[_pos + 1]);

        /// <summary>0 to 9: <c>char.IsDigit</c> also takes the digits of other scripts.</summary>
        private static bool IsDigit(char c) => c is >= '0' and <= '9';

        /// <summary>
        /// A letter, <c>_</c>, <c>$</c>, or anything outside ASCII that is no space: every script's
        /// letters and the marks written on them, without asking a table of letters that each
        /// language keeps its own edition of.
        /// </summary>
        private static bool BeginsName(char c) =>
            c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_' or '$'
            || (c >= '\u0080' && !Whitespace.IsSpace(c));

        private static bool IsWord(char c) => BeginsName(c) || IsDigit(c);

        /// <summary>
        /// The expression ended where a value was expected, and WHERE it ended.
        /// </summary>
        /// <remarks>
        /// An <see cref="ArgumentException"/> like every other parse failure, so nothing above the
        /// parser has to know about it: escaping uncaught still produces the same diagnostic.
        /// Callers that know what the value was missing after — a binary operator, an open paren —
        /// catch it and say so; on its own it is still an answer.
        /// </remarks>
        private sealed class RanOutException : ArgumentException
        {
            internal RanOutException(int at)
                : base($"Expected expression at character {at}")
            {
                At = at;
            }

            internal int At { get; }
        }

        /// <summary>
        /// A value was expected and the next character begins none — <c>=</c>, <c>)</c>, <c>#</c>.
        /// </summary>
        /// <remarks>
        /// Its own message stands wherever it escapes; after a binary operator it is the operand
        /// of that operator that is missing, and the operator's loop says so.
        /// </remarks>
        private sealed class NoTokenException : ArgumentException
        {
            internal NoTokenException(string message, int at)
                : base(message)
            {
                At = at;
            }

            internal int At { get; }
        }

        private Expr Primary()
        {
            SkipSpace();
            if (Done)
            {
                throw new RanOutException(_pos);
            }

            char c = _src[_pos];

            if (c == '(')
            {
                _pos++;
                Expr inner;
                try
                {
                    inner = Ternary(0);
                }
                catch (RanOutException)
                {
                    throw new ArgumentException($"Unclosed ( at character {_src.Length}");
                }

                SkipSpace();
                if (Done)
                {
                    throw new ArgumentException($"Unclosed ( at character {_src.Length}");
                }

                if (_src[_pos] != ')')
                {
                    throw new ArgumentException($"Expected ) at character {_pos}");
                }

                _pos++;
                return inner;
            }

            if (c == '[')
            {
                _pos++;
                return new Arr(Listed(']'));
            }

            if (c == '\'' || c == '"')
            {
                return StringLiteral(c);
            }

            if (IsDigit(c) || c == '.' || (c == '-' && IsNumberStart()))
            {
                return NumberLiteral();
            }

            if (BeginsName(c))
            {
                Expr value = Word();
                SkipSpace();
                // A call, but only on a bare name: `abs(x)` and never `obj.method(x)`. The
                // reference restricts it the same way, and the validator says so with a position.
                if (value is Name named && !Done && _src[_pos] == '(')
                {
                    _pos++;
                    List<Expr> args = Listed(')');
                    SkipSpace();
                    return new Call(named.Value, args);
                }

                // A subscript parses and then fails validation, so the complaint can say which
                // construct is unsupported rather than only where the parser stopped.
                while (!Done && _src[_pos] == '[')
                {
                    _pos++;
                    Expression(0);
                    SkipSpace();
                    if (Done || _src[_pos] != ']')
                    {
                        throw new ArgumentException($"Unclosed [ at character {_pos}");
                    }

                    _pos++;
                    SkipSpace();
                    value = new Computed(value);
                }

                return value;
            }

            // jsep's words for a character that begins no value, so a port answers a garbled
            // condition with the sentence the reference gives.
            throw new NoTokenException($"Unexpected \"{c}\" at character {_pos}", _pos);
        }

        /// <summary>
        /// The character <c>\c</c> writes inside a string: a tab, a line break and the rest of the
        /// reference's list, and any other character for itself.
        /// </summary>
        private static char Escaped(char c) => c switch
        {
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            'b' => '\b',
            'f' => '\f',
            'v' => '\v',
            _ => c,
        };

        private Expr StringLiteral(char quote)
        {
            _pos++;
            var result = new StringBuilder();
            while (_pos < _src.Length && _src[_pos] != quote)
            {
                char c = _src[_pos];
                if (c == '\\' && _pos + 1 < _src.Length)
                {
                    _pos++;
                    c = Escaped(_src[_pos]);
                }

                result.Append(c);
                _pos++;
            }

            if (Done)
            {
                throw new ArgumentException($"Unclosed quote after \"{result}\" at character {_pos}");
            }

            _pos++;
            return new Str(result.ToString());
        }

        /// <summary>The values up to <paramref name="close"/>, a comma between every two.</summary>
        private List<Expr> Listed(char close)
        {
            List<Expr> values = new();
            SkipSpace();
            if (At(close))
            {
                _pos++;
                return values;
            }

            while (true)
            {
                SkipSpace();
                if (Done)
                {
                    throw new ArgumentException($"Expected {close} at character {_pos}");
                }

                int first = _pos;
                try
                {
                    values.Add(Ternary(0));
                }
                catch (NoTokenException e) when (e.At == first)
                {
                    throw new ArgumentException($"Unexpected \"{_src[first]}\" at character {first}");
                }

                SkipSpace();
                if (Done)
                {
                    throw new ArgumentException($"Expected {close} at character {_pos}");
                }

                if (!At(',') && !At(close))
                {
                    throw new ArgumentException($"Expected comma at character {_pos}");
                }

                _pos++;
                if (_src[_pos - 1] == close)
                {
                    return values;
                }
            }
        }

        private bool At(char c) => _pos < _src.Length && _src[_pos] == c;

        private void Digits()
        {
            while (_pos < _src.Length && IsDigit(_src[_pos]))
            {
                _pos++;
            }
        }

        /// <summary>The text from <paramref name="start"/> to the character that could not be read, with it.</summary>
        private string UpToHere(int start) => _src[start..Math.Min(_src.Length, _pos + 1)];

        /// <summary>A number: digits, one point, an exponent. What stands against it has to be no name.</summary>
        private Expr NumberLiteral()
        {
            int start = _pos;
            if (At('-'))
            {
                _pos++;
            }

            int digitsFrom = _pos;
            Digits();
            if (At('.'))
            {
                _pos++;
                Digits();
            }

            if (_src[digitsFrom.._pos] == ".")
            {
                throw new ArgumentException($"Unexpected period at character {_pos}");
            }

            if (At('e') || At('E'))
            {
                _pos++;
                if (At('+') || At('-'))
                {
                    _pos++;
                }

                int exponentFrom = _pos;
                Digits();
                if (_pos == exponentFrom)
                {
                    throw new ArgumentException(
                        $"Expected exponent ({UpToHere(digitsFrom)}) at character {_pos}");
                }
            }

            if (!Done && BeginsName(_src[_pos]))
            {
                throw new ArgumentException(
                    $"Variable names cannot start with a number ({UpToHere(digitsFrom)}) at character {_pos}");
            }

            if (At('.'))
            {
                throw new ArgumentException($"Unexpected period at character {_pos}");
            }

            string literal = _src[start.._pos];
            // Digits and an optional sign, nothing else: a point or an exponent
            // means the author wrote a fraction and meant one.
            string body = literal.Length > 0 && (literal[0] == '+' || literal[0] == '-')
                ? literal[1..]
                : literal;
            if (body.Length > 0 && body.All(c => c >= '0' && c <= '9')
                && long.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out long whole))
            {
                return new Int(whole);
            }
            return new Num(double.Parse(literal, CultureInfo.InvariantCulture));
        }

        private Expr Word()
        {
            var parts = new List<string> { Identifier() };
            while (_pos < _src.Length && _src[_pos] == '.')
            {
                _pos++;
                parts.Add(Identifier());
            }

            if (parts.Count == 1)
            {
                return parts[0] switch
                {
                    "true" => new Bool(true),
                    "false" => new Bool(false),
                    "null" => new Null(),
                    _ => new Name(parts[0]),
                };
            }

            return new Member(string.Join(".", parts));
        }

        private string Identifier()
        {
            int start = _pos;
            if (Done || !BeginsName(_src[_pos]))
            {
                throw new ArgumentException($"Unexpected {UpToHere(start)} at character {_pos}");
            }

            while (_pos < _src.Length && IsWord(_src[_pos]))
            {
                _pos++;
            }

            return _src[start.._pos];
        }

        private string? PeekOperator()
        {
            // `in` is a WORD, so it counts only when what surrounds it cannot continue an
            // identifier — otherwise a sequence called "index" would be read as the operator
            // followed by "dex".
            if (_src.AsSpan(_pos).StartsWith("in".AsSpan(), StringComparison.Ordinal))
            {
                bool afterOk = _pos + 2 >= _src.Length || !IsWord(_src[_pos + 2]);
                bool beforeOk = _pos == 0 || !IsWord(_src[_pos - 1]);
                if (afterOk && beforeOk)
                {
                    return "in";
                }
            }

            foreach (string op in Operators)
            {
                if (_src.AsSpan(_pos).StartsWith(op.AsSpan(), StringComparison.Ordinal))
                {
                    return op;
                }
            }

            return null;
        }
    }
}
