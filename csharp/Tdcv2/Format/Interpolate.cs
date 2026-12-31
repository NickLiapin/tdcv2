using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Tdcv2.Format;

/// <summary>
/// <c>${{Name}}</c> and <c>${{Name|upper|mask:xxx}}</c> inside a <c>&lt;data&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// The marker itself is configurable through <c>&lt;env inject="..."&gt;</c>: the <c>%</c> in it
/// stands for the name, and everything around it is the delimiter. A config generating shell
/// scripts can set <c>inject="&lt;&lt;%&gt;&gt;"</c> and stop fighting with dollar signs.
/// </para>
/// <para>
/// A name that matches no sequence is left exactly as it was written, marker and all. Replacing it
/// with an empty string would hide a typo inside data that still looks well-formed; leaving
/// <c>${{Gendre}}</c> in the output makes it obvious on the first row.
/// </para>
/// </remarks>
public static class Interpolate
{
    /// <summary>Reads the <c>inject</c> attribute; the greedy group picks the rightmost usable <c>%</c>.</summary>
    private static readonly Regex InjectShape = new("(.+)%(.+)", RegexOptions.Compiled);

    // Null is a value here, not an absence: the cache has to remember "this inject has no slot" or
    // it would try to recompile that pattern on every single line.
    private static readonly ConcurrentDictionary<string, Regex?> PatternCache = new();

    /// <summary>What a name resolves to on the row being rendered.</summary>
    public interface ILookup
    {
        bool Has(string name);

        string Value(string name);
    }

    public static string Apply(string text, string? inject, ILookup lookup)
    {
        Regex? pattern = PatternFor(inject);
        if (pattern is null)
        {
            // An inject with no `%` names nothing, so there is nothing to substitute.
            return text;
        }

        var result = new StringBuilder();
        int last = 0;
        foreach (Match m in pattern.Matches(text))
        {
            result.Append(text, last, m.Index - last);
            Reference reference = ParseReference(m.Groups[1].Value);
            if (!lookup.Has(reference.Name))
            {
                result.Append(m.Value);
            }
            else
            {
                // A cell with no value on this row prints as empty text, and so a filter reads it.
                string value = lookup.Value(reference.Name) ?? "";
                foreach (Filter f in reference.Filters)
                {
                    value = Transforms.ApplyFilter(f.Kind, f.Arg, value);
                }

                result.Append(value);
            }

            last = m.Index + m.Length;
        }

        result.Append(text[last..]);
        return result.ToString();
    }

    /// <summary>The names a text refers to, in the order it reads, for a check that they exist.</summary>
    public static IEnumerable<string> NamesIn(string text, string? inject) =>
        PatternFor(inject) is { } pattern
            ? pattern.Matches(text).Select(m => ParseReference(m.Groups[1].Value).Name)
            : Array.Empty<string>();

    /// <summary>
    /// What is wrong with an <c>inject</c> pattern, in words, or <c>null</c> when it can be used.
    /// </summary>
    /// <remarks>
    /// The renderer splits it on <c>(.+)%(.+)</c>, so it needs one <c>%</c> with text on BOTH
    /// sides. A pattern that cannot be split stops interpolation altogether, and every reference
    /// reaches the output as it is written. Asked of <c>&lt;env inject=&gt;</c> and of a pack
    /// header's <c>inject:</c> alike.
    /// </remarks>
    public static string? InjectFault(string pattern)
    {
        int holes = 0;
        for (int i = 1; i + 1 < pattern.Length; i++)
        {
            if (pattern[i] == '%')
            {
                holes++;
            }
        }

        return holes switch
        {
            1 => null,
            > 1 => $"inject pattern \"{pattern}\" marks {holes} holes — one marker has room for one",
            _ => pattern.Contains('%')
                ? $"inject pattern \"{pattern}\" has nothing on both sides of its \"%\" — "
                    + "interpolation will never match"
                : $"inject pattern \"{pattern}\" has no \"%\" placeholder — interpolation will "
                    + "never match",
        };
    }


    /// <summary>
    /// Can the template come out with nothing in it, when <paramref name="blank"/> says which
    /// columns can be empty?
    /// </summary>
    /// <remarks>
    /// Any text outside a reference is there on every row. A filter may turn an empty cell into
    /// something (<c>csv</c> prints its quotes, a mask its own characters) and a value into nothing:
    /// a <c>slice</c> past its end, a <c>replace</c> that takes a word away.
    /// </remarks>
    internal static bool CanPrintNothing(string text, string? inject, Func<string, bool> blank)
    {
        Regex? pattern = PatternFor(inject);
        if (pattern is null)
        {
            return text.Length == 0;
        }

        int last = 0;
        foreach (Match m in pattern.Matches(text))
        {
            Reference reference = ParseReference(m.Groups[1].Value);
            string Filtered(string value) => reference.Filters.Aggregate(
                value, (v, f) => Transforms.ApplyFilter(f.Kind, f.Arg, v));
            bool nothing = m.Index == last
                && ((blank(reference.Name) && Filtered("").Length == 0)
                    || Filtered("x").Length == 0
                    || reference.Filters.Any(f => f.Kind == "replace" && Erases(f.Arg ?? "")));
            if (!nothing)
            {
                return false;
            }

            last = m.Index + m.Length;
        }

        return last == text.Length;
    }

    /// <summary>A <c>replace:from,to</c> with nothing after the comma, or no comma at all.</summary>
    private static bool Erases(string arg) => !arg.Contains(',') || arg.EndsWith(',');

    /// <summary>
    /// The one column <paramref name="text"/> prints and nothing else — <c>${{Name}}</c>, filters and
    /// all — or <c>null</c> when it holds anything more.
    /// </summary>
    internal static string? SoleReference(string text, string? inject)
    {
        Match? only = PatternFor(inject)?.Match(text);
        return only is { Success: true, Index: 0 } && only.Length == text.Length
            ? ParseReference(only.Groups[1].Value).Name
            : null;
    }

    private sealed record Filter(string Kind, string? Arg);

    private sealed record Reference(string Name, IReadOnlyList<Filter> Filters);

    /// <summary>
    /// <c>NAME ( "|" filter )*</c>, where a filter is a bare word or <c>word:arg</c>.
    /// </summary>
    /// <remarks>
    /// The argument runs to the next <c>|</c>, which is why a mask pattern may contain anything but
    /// a pipe.
    /// </remarks>
    private static Reference ParseReference(string raw)
    {
        int bar = raw.IndexOf('|');
        string name = (bar < 0 ? raw : raw[..bar]).Trimmed();
        var filters = new List<Filter>();
        foreach (string piece in FilterTexts(raw))
        {
            int colon = piece.IndexOf(':');
            if (colon < 0)
            {
                string bare = piece.Trimmed();
                if (bare.Length > 0)
                {
                    filters.Add(new Filter(bare, null));
                }
            }
            else
            {
                string kind = piece[..colon].Trimmed();
                if (kind.Length > 0)
                {
                    string arg = piece[(colon + 1)..];
                    filters.Add(new Filter(kind, TextArgument.Contains(kind) ? arg : arg.Trimmed()));
                }
            }
        }

        return new Reference(name, filters);
    }

    /// <summary>
    /// The filters of a reference as they are written, for the renderer and the validator alike.
    /// </summary>
    /// <remarks>
    /// A space is part of an argument — <c>replace:_, </c> puts one in — except the one that only
    /// lays the reference out: one before the next <c>|</c>, and one before the closing braces
    /// when the reference opens with a space too, as <c>${{ Name | upper }}</c> does.
    /// </remarks>
    internal static List<string> FilterTexts(string raw)
    {
        string[] parts = raw.Split('|');
        bool padded = raw.StartsWith(' ');
        var texts = new List<string>();
        for (int i = 1; i < parts.Length; i++)
        {
            bool spaced = i < parts.Length - 1 || padded;
            texts.Add(spaced && parts[i].EndsWith(' ') ? parts[i][..^1] : parts[i]);
        }

        return texts;
    }

    /// <summary>Filters whose argument is text, where a space is a character like any other.</summary>
    private static readonly HashSet<string> TextArgument = new() { "mask", "replace", "group" };

    /// <summary>Null when the inject has no <c>%</c> slot at all.</summary>
    private static Regex? PatternFor(string? inject)
    {
        string key = string.IsNullOrEmpty(inject) ? "${{%}}" : inject!;
        return PatternCache.GetOrAdd(key, k =>
        {
            Match shape = InjectShape.Match(k);
            if (!shape.Success || shape.Length != k.Length)
            {
                return null;
            }

            // JavaScript's `.`: it counts four characters as line breaks, and .NET one.
            return new Regex(
                Regex.Escape(shape.Groups[1].Value) + @"([^\n\r\u2028\u2029]+?)" + Regex.Escape(shape.Groups[2].Value),
                RegexOptions.Compiled);
        });
    }
}
