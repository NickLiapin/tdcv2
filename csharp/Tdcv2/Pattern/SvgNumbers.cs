using System.Globalization;
using System.Text;

namespace Tdcv2.Pattern;

/// <summary>
/// Numbers as SVG writes them inside an attribute: in a path, a list of points, a transform, a
/// <c>viewBox</c>, a length.
/// </summary>
/// <remarks>
/// Read one character at a time, because the grammar leans on it: <c>10-5</c> is two numbers,
/// <c>.5.5</c> is two, and the flags of an arc are one character each and need nothing after them,
/// so <c>01100</c> is <c>0</c>, <c>1</c>, <c>100</c> there. What does not fit is refused with the
/// place it was met at.
/// </remarks>
internal sealed class SvgNumbers
{
    /// <summary>How much of the text an error quotes.</summary>
    private const int Quoted = 20;

    private readonly string _text;

    /// <summary>What the text is, for an error.</summary>
    private readonly string _what;

    public SvgNumbers(string text, string what)
    {
        _text = text;
        _what = what;
    }

    /// <summary>Where the reading stands.</summary>
    public int At { get; private set; }

    public bool Done => At >= _text.Length;

    public bool AtNumber => End() >= 0;

    public static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    public static bool IsLetter(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    /// <summary>
    /// The text without the spaces around it. The spaces are the ones SVG knows: what else a
    /// language's own trim removes differs from one to the next.
    /// </summary>
    public static string Trimmed(string text) => text.Trim(' ', '\t', '\n', '\r', '\f');

    public void Space()
    {
        while (!Done && IsSpace(_text[At]))
        {
            At++;
        }
    }

    /// <summary>Spaces with at most one comma among them; whether the comma was there.</summary>
    public bool Comma()
    {
        Space();
        if (!Take(','))
        {
            return false;
        }

        Space();
        return true;
    }

    public bool Take(char c)
    {
        if (Done || _text[At] != c)
        {
            return false;
        }

        At++;
        return true;
    }

    /// <summary>The next character when it is one of these.</summary>
    public char? OneOf(string chars) => Done || !chars.Contains(_text[At]) ? null : _text[At++];

    /// <summary>Latin letters, as many as follow.</summary>
    public string Word()
    {
        int from = At;
        while (!Done && IsLetter(_text[At]))
        {
            At++;
        }

        return _text[from..At];
    }

    /// <summary>
    /// The number that begins here; null when none does or it is too large to hold.
    /// </summary>
    public double? TryNumber()
    {
        int end = End();
        if (end < 0)
        {
            return null;
        }

        double value = double.Parse(
            _text.AsSpan(At, end - At), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!double.IsFinite(value))
        {
            return null;
        }

        At = end;
        return value;
    }

    public double Number() => TryNumber() ?? throw Broken();

    /// <summary>A flag of an arc: one character, <c>0</c> or <c>1</c>.</summary>
    public bool Flag() => (OneOf("01") ?? throw Broken()) == '1';

    public ArgumentException Broken() => Broken(At);

    /// <summary>The error for text that cannot be read from <paramref name="from"/> on.</summary>
    public ArgumentException Broken(int from)
    {
        var rest = new StringBuilder();
        int length = 0;
        bool spaced = false;
        for (int i = from; i < _text.Length && length <= Quoted;)
        {
            int size = char.IsSurrogatePair(_text, i) ? 2 : 1;
            bool space = IsSpace(_text[i]);
            if (!space || !spaced)
            {
                length++;
                if (length <= Quoted)
                {
                    rest.Append(space ? " " : _text.Substring(i, size));
                }
            }

            spaced = space;
            i += size;
        }

        if (length == 0)
        {
            return new ArgumentException($"pattern: the {_what} of the SVG ends too early");
        }

        string cut = length > Quoted ? "…" : string.Empty;
        return new ArgumentException(
            $"pattern: the {_what} of the SVG cannot be read from \"{rest}{cut}\" on");
    }

    private bool DigitAt(int i) => i < _text.Length && _text[i] is >= '0' and <= '9';

    private bool SignAt(int i) => i < _text.Length && _text[i] is '+' or '-';

    /// <summary>Where the number that begins here ends, or −1 when none does.</summary>
    private int End()
    {
        int i = SignAt(At) ? At + 1 : At;
        int whole = i;
        while (DigitAt(i))
        {
            i++;
        }

        int digits = i - whole;
        if (i < _text.Length && _text[i] == '.')
        {
            int fraction = ++i;
            while (DigitAt(i))
            {
                i++;
            }

            digits += i - fraction;
        }

        if (digits == 0)
        {
            return -1;
        }

        if (i < _text.Length && _text[i] is 'e' or 'E')
        {
            int k = SignAt(i + 1) ? i + 2 : i + 1;
            if (DigitAt(k))
            {
                i = k;
                while (DigitAt(i))
                {
                    i++;
                }
            }
        }

        return i;
    }
}
