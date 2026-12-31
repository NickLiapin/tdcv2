using Tdcv2.Format;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Tdcv2.Output;

/// <summary>Everything a column may be declared as.</summary>
public enum ColumnKind
{
    Bool,
    Int32,
    Int64,

    // Unsigned integers store the same bytes and are annotated so a reader knows the top bit is
    // magnitude rather than sign.
    UInt8,
    UInt16,
    UInt32,
    UInt64,
    Float,
    Float16,
    Double,
    String,
    Enum,
    Date,
    Timestamp,
    Decimal,
    Uuid,
    Json,

    /// <summary>A list of the element type — <c>type="[]int64"</c>.</summary>
    List,

    /// <summary>
    /// A map from text to the value type — <c>type="{}int64"</c>. The KEY is always text: Parquet
    /// forbids a null key, a cell arrives here as text anyway, and a second type parameter would
    /// double the syntax to buy a conversion nobody asked for.
    /// </summary>
    Map,
}

/// <summary>
/// The declared type of an output column: <c>type="int64"</c>, <c>type="double|null"</c>,
/// <c>type="decimal(18,2)|null"</c> on a named <c>&lt;data&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// Every text output is a string, which means whoever reads the file has to guess all over again
/// which column is a number and which only looks like one — and guesses wrong, turning <c>007</c>
/// into <c>7</c>. A declared type says it once, in the config, where the person who knows the answer
/// is already writing.
/// </para>
/// <para>
/// Only parsing lives here. What a type becomes on disk belongs to the writer, so a second format
/// could reuse this without inheriting Parquet's opinions.
/// </para>
/// </remarks>
public sealed class ColumnType
{
    /// <summary>The widest decimal an int64 can hold; 10^19 overflows a signed 64-bit integer.</summary>
    private const int MaxDecimalPrecision = 18;

    private static readonly Regex Head =
        Whitespace.Pattern(@"^([a-zA-Z0-9_]+)\s*(?:\(([^)]*)\))?$", RegexOptions.Compiled);

    private ColumnType(
        ColumnKind kind, bool nullable, int precision, int scale, ColumnType? element)
    {
        Kind = kind;
        Nullable = nullable;
        Precision = precision;
        Scale = scale;
        Element = element;
    }

    public ColumnKind Kind { get; }

    /// <summary><c>|null</c> — the column may hold a real NULL rather than an empty string.</summary>
    public bool Nullable { get; }

    /// <summary>decimal only: total digits.</summary>
    public int Precision { get; }

    /// <summary>decimal only: digits after the point.</summary>
    public int Scale { get; }

    /// <summary>A list's element type or a map's VALUE type; <c>null</c> when neither.</summary>
    public ColumnType? Element { get; }

    public bool IsList => Kind == ColumnKind.List;

    public bool IsMap => Kind == ColumnKind.Map;

    /// <summary>A list or a map — the shapes that hold several values in one cell.</summary>
    public bool IsRepeated => IsList || IsMap;

    /// <summary>
    /// Parse a <c>type="…"</c> that may be a list.
    /// </summary>
    /// <remarks>
    /// In <c>[]int64|null</c> the <c>|null</c> binds to the ELEMENT — read left to right, "a list of
    /// (int64 or nothing)". That is what <c>missing=</c> on a repeating generator needs: it blanks
    /// individual elements, never the list itself. There is no nullable list, because an empty cell
    /// is an empty list and there is no way to say "no list at all".
    /// </remarks>
    public static ColumnType ParseOutput(string raw)
    {
        string text = raw.Trimmed();
        if (text.StartsWith("{}", StringComparison.Ordinal))
        {
            string value = text[2..].Trimmed();
            if (value.Length == 0)
            {
                throw new ArgumentException("map type needs a value type, e.g. {}int64");
            }

            if (value.StartsWith("[]", StringComparison.Ordinal)
                || value.StartsWith("{}", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"a map value cannot itself be a list or a map, got \"{text}\"");
            }

            return new ColumnType(ColumnKind.Map, false, 0, 0, Parse(value));
        }

        if (!text.StartsWith("[]", StringComparison.Ordinal))
        {
            return Parse(text);
        }

        string inner = text[2..].Trimmed();
        if (inner.Length == 0)
        {
            throw new ArgumentException("list type needs an element type, e.g. []int64");
        }

        if (inner.StartsWith("[]", StringComparison.Ordinal))
        {
            throw new ArgumentException($"nested lists are not supported, got \"{text}\"");
        }

        if (inner.StartsWith("{}", StringComparison.Ordinal))
        {
            throw new ArgumentException($"a list of maps is not supported, got \"{text}\"");
        }

        return new ColumnType(ColumnKind.List, false, 0, 0, Parse(inner));
    }

    /// <summary>Parse a scalar <c>type="…"</c>. Throws with a message meant for whoever wrote it.</summary>
    public static ColumnType Parse(string raw)
    {
        string[] segments = raw.Split('|');
        string head = segments[0].Trimmed();
        if (head.Length == 0)
        {
            throw new ArgumentException("column type must not be empty");
        }

        bool nullable = false;
        foreach (string segment in segments.Skip(1))
        {
            if (segment.Trimmed().ToLowerInvariant() == "null")
            {
                nullable = true;
            }
            else
            {
                throw new ArgumentException(
                    $"unknown type modifier \"{segment.Trimmed()}\" (only \"null\" is supported)");
            }
        }

        Match match = Head.Match(head);
        ColumnKind? kind = match.Success ? KindOf(match.Groups[1].Value) : null;
        if (kind is null or ColumnKind.List or ColumnKind.Map)
        {
            throw new ArgumentException($"unknown column type \"{head}\"");
        }

        string? parameters = match.Groups[2].Success ? match.Groups[2].Value : null;

        if (kind != ColumnKind.Decimal)
        {
            if (parameters is not null)
            {
                throw new ArgumentException($"only decimal takes parameters, got \"{head}\"");
            }

            return new ColumnType(kind.Value, nullable, 0, 0, null);
        }

        if (parameters is null)
        {
            throw new ArgumentException("decimal requires (precision,scale), e.g. decimal(18,2)");
        }

        string[] parts = parameters.Split(',');
        if (parts.Length != 2)
        {
            throw new ArgumentException($"decimal requires (precision,scale), got \"{head}\"");
        }

        int precision = IntegerOr(parts[0].Trimmed(), int.MinValue);
        int scale = IntegerOr(parts[1].Trimmed(), int.MinValue);
        if (precision < 1 || precision > MaxDecimalPrecision)
        {
            throw new ArgumentException(
                $"decimal precision must be an integer 1..{MaxDecimalPrecision}, "
                + $"got \"{parts[0].Trimmed()}\"");
        }

        if (scale < 0 || scale > precision)
        {
            throw new ArgumentException(
                $"decimal scale must be an integer 0..precision ({precision}), "
                + $"got \"{parts[1].Trimmed()}\"");
        }

        return new ColumnType(ColumnKind.Decimal, nullable, precision, scale, null);
    }

    private static ColumnKind? KindOf(string name) =>
        Enum.TryParse(name, ignoreCase: true, out ColumnKind kind) ? kind : null;

    private static int IntegerOr(string raw, int fallback) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value
            : fallback;
}
