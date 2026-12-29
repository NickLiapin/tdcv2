using System.Text.Json;
using Tdcv2.Errors;
using Tdcv2.Packs;
using Tdcv2.Parser;
using Tdcv2.Validation;

namespace Tdcv2.Tests;

/// <summary>
/// The shared diagnostic cases, held to their words: what each diagnostic says, in report order.
/// </summary>
/// <remarks>
/// <see cref="DiagnosticsTest"/> pins severity, code and position. This pins the message, the hint
/// and the did-you-mean, word for word, from <c>diagnostic-text.json</c>. The words were once left
/// free so they could improve; in practice the implementations drifted apart one sentence at a
/// time and nothing noticed. A config that does not parse has no entry to compare: the parser
/// runtime words a syntax error its own way, so only its position is shared.
/// </remarks>
public class DiagnosticTextTest
{
    private static readonly Lazy<JsonDocument> Texts = new(() => JsonDocument.Parse(
        File.ReadAllText(Path.Combine(PrngVectorsTest.FixturesDir(), "diagnostic-text.json"))));

    public static TheoryData<string, string> Cases()
    {
        string dir = Path.Combine(PrngVectorsTest.FixturesDir(), "diagnostics");
        var data = new TheoryData<string, string>();
        foreach (string file in Directory.GetFiles(dir, "*.json")
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            string group = Path.GetFileName(file);
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
            foreach (JsonElement node in document.RootElement.GetProperty("cases").EnumerateArray())
            {
                data.Add(group + "/" + node.GetProperty("name").GetString(), node.GetRawText());
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void SaysExactlyWhatTheReferenceSays(string key, string raw)
    {
        using JsonDocument node = JsonDocument.Parse(raw);
        Assert.Equal(Expected(key, node.RootElement), Actual(node.RootElement));
    }

    /// <summary>Every mismatch at once, with the key, the expected words and the actual ones.</summary>
    [Fact]
    public void ReportsProgress()
    {
        int matched = 0;
        var wrong = new List<string>();

        foreach (object[] row in Cases())
        {
            string key = (string)row[0];
            using JsonDocument node = JsonDocument.Parse((string)row[1]);
            try
            {
                IReadOnlyList<string> want = Expected(key, node.RootElement);
                IReadOnlyList<string> got = Actual(node.RootElement);
                if (want.SequenceEqual(got))
                {
                    matched++;
                }
                else
                {
                    wrong.Add(
                        $"{key}:\n    want [{string.Join("\n          ", want)}]"
                        + $"\n    got  [{string.Join("\n          ", got)}]");
                }
            }
            catch (Exception e)
            {
                wrong.Add($"{key}: {e.GetType().Name} {e.Message}");
            }
        }

        Console.WriteLine($"diagnostic text: {matched} match the reference, {wrong.Count} do not");
        foreach (string w in wrong)
        {
            Console.WriteLine("  " + w);
        }

        Assert.True(
            wrong.Count == 0,
            $"diagnostic text: {matched} match the reference, {wrong.Count} do not\n"
            + string.Join("\n", wrong));
    }

    private static string BaseDir(JsonElement root) =>
        root.TryGetProperty("dataPath", out JsonElement dataPath)
            ? Path.Combine(PrngVectorsTest.FixturesDir(), "diagnostics", dataPath.GetString()!)
            : PrngVectorsTest.FixturesDir();

    /// <summary>
    /// The recorded words, each diagnostic as one line of JSON, with the placeholders put back.
    /// </summary>
    /// <remarks>
    /// <c>{data}</c> is the case's data folder; <c>{cwd}</c> is where the reference looked when the
    /// case named none — here, the fixtures root this harness hands the validator instead.
    /// </remarks>
    private static IReadOnlyList<string> Expected(string key, JsonElement root)
    {
        string baseDir = BaseDir(root);
        string Fill(string text) => text.Replace("{data}", baseDir).Replace("{cwd}", baseDir);

        if (!Texts.Value.RootElement.GetProperty("cases").TryGetProperty(key, out JsonElement list))
        {
            throw new InvalidOperationException($"diagnostic-text.json has no entry for {key}");
        }

        return list.EnumerateArray()
            .Select(d => Line(
                d.GetProperty("code").GetString()!,
                Fill(d.GetProperty("message").GetString()!),
                d.TryGetProperty("hint", out JsonElement h) ? Fill(h.GetString()!) : null,
                d.TryGetProperty("suggestion", out JsonElement s) ? Fill(s.GetString()!) : null))
            .ToArray();
    }

    private static IReadOnlyList<string> Actual(JsonElement root)
    {
        TdcParserFacade.Result parsed = TdcParserFacade.Parse(root.GetProperty("config").GetString()!);
        if (!parsed.Ok)
        {
            return Array.Empty<string>();
        }

        return Validator
            .Validate(parsed.Tree, BaseDir(root), DataPacks.Discover())
            .Select(d => Line(
                d.Code,
                d.Message,
                string.IsNullOrEmpty(d.Hint) ? null : d.Hint,
                string.IsNullOrEmpty(d.Suggestion) ? null : d.Suggestion))
            .ToArray();
    }

    /// <summary>One diagnostic as a line of JSON, absent fields absent.</summary>
    private static string Line(string code, string message, string? hint, string? suggestion)
    {
        // A path in the words, written on Windows as the other systems write it.
        static string Slashes(string text) =>
            OperatingSystem.IsWindows() ? text.Replace('\\', '/') : text;

        var fields = new Dictionary<string, string>
        {
            ["code"] = code, ["message"] = Slashes(message),
        };
        if (hint is not null)
        {
            fields["hint"] = Slashes(hint);
        }

        if (suggestion is not null)
        {
            fields["suggestion"] = suggestion;
        }

        return JsonSerializer.Serialize(fields, Json);
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
