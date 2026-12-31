using System.Collections.Concurrent;
using System.Text.Json;
using Tdcv2.Date;
using Tdcv2.Format;

namespace Tdcv2.Packs;

/// <summary>
/// The date words each locale ships — <c>DATE_LOCALE.json</c> beside its name lists.
/// </summary>
/// <remarks>
/// Months (with the in-a-date form every shipped file carries), weekdays, and the <c>L</c>/<c>LL</c>
/// layouts. <c>LLL</c>/<c>LLLL</c> are taken when the file writes them and derived otherwise —
/// <c>LL</c> plus the time, the weekday in front — because a derived long form in the right language
/// beats a fully English date.
/// </remarks>
internal static class DateTables
{
    private static readonly (string Key, int Length)[] Lists =
    {
        ("months", 12),
        ("monthsShort", 12),
        ("weekdays", 7),
        ("weekdaysShort", 7),
        ("monthsInDate", 12),
    };

    /// <summary>Sources already harvested, by their own description — see the note inside.</summary>
    private static readonly ConcurrentDictionary<string, bool> Sources = new(StringComparer.Ordinal);

    /// <summary>
    /// What is wrong with a file is kept for a date that needs its table. Said here, while the packs
    /// are listed, it would stop runs that print no date at all.
    /// </summary>
    internal static void Register(IPackSource source)
    {
        // Once per SOURCE IDENTITY, not per construction: tests build thousands of DataPacks
        // over the same folder, and re-reading seventy files each time is a visible slowdown.
        if (!Sources.TryAdd(source.ToString() ?? "", true))
        {
            return;
        }

        foreach (string name in source.ListTopLevelNames())
        {
            string file = name + "/DATE_LOCALE.json";
            if (source.Has(file))
            {
                Register(source, file, name);
            }
        }
    }

    private static void Register(IPackSource source, string file, string name)
    {
        byte[] bytes;
        try
        {
            bytes = source.ReadBytes(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        string path = source.Locate(file) ?? file;
        if (!PlainText.TryDecode(bytes, out string text))
        {
            DateLocales.RegisterFault(name, $"data-pack file {PlainText.NotUtf8(path)}");
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(PlainText.Of(text));
        }
        catch (JsonException)
        {
            DateLocales.RegisterFault(name, $"data-pack file \"{path}\" is not valid JSON");
            return;
        }

        using (document)
        {
            JsonElement table = document.RootElement;
            if (Fault(table) is { } fault)
            {
                DateLocales.RegisterFault(name, $"data-pack file \"{path}\" has no {fault}");
                return;
            }

            string ll = Layout(table, "LL")!;
            DateLocales.RegisterPackLocale(
                name,
                new DateLocale(
                    Names(table, "months", 12)!,
                    Names(table, "monthsShort", 12)!,
                    Names(table, "weekdays", 7)!,
                    Names(table, "weekdaysShort", 7)!,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["L"] = Layout(table, "L")!,
                        ["LL"] = ll,
                        ["LLL"] = Layout(table, "LLL") ?? ll + " HH:mm",
                        ["LLLL"] = Layout(table, "LLLL") ?? "dddd, " + ll + " HH:mm",
                    },
                    Names(table, "monthsInDate", 12)));
        }
    }

    /// <summary>The first field the table cannot do without, or that is there and unreadable.</summary>
    private static string? Fault(JsonElement table)
    {
        foreach ((string key, int length) in Lists)
        {
            if (key == "monthsInDate" && Field(table, key) is null)
            {
                continue;
            }

            if (Names(table, key, length) is null)
            {
                return $"list of {length} names in \"{key}\"";
            }
        }

        string? missing = new[] { "L", "LL" }.FirstOrDefault(key => Layout(table, key) is null);
        return missing is null ? null : $"\"{missing}\" in \"formats\"";
    }

    private static IReadOnlyList<string>? Names(JsonElement table, string key, int length)
    {
        if (Field(table, key) is not { ValueKind: JsonValueKind.Array } value
            || value.GetArrayLength() != length
            || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
        {
            return null;
        }

        return value.EnumerateArray().Select(item => item.GetString() ?? "").ToList();
    }

    private static string? Layout(JsonElement table, string key) =>
        Field(table, "formats") is { } formats
        && Field(formats, key) is { ValueKind: JsonValueKind.String } value
            ? value.GetString()
            : null;

    private static JsonElement? Field(JsonElement owner, string key) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(key, out JsonElement value)
            ? value
            : null;
}
