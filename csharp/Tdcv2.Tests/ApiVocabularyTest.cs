using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Tdcv2;
using Xunit;

namespace Tdcv2.Tests;

/// <summary>
/// The object a finished run hands back answers to the SAME names in all five implementations.
/// </summary>
/// <remarks>
/// There was no guard on this surface and it drifted: Python had no <c>to_string</c>, Java no
/// <c>toArray</c>, C# neither <c>GetAt</c> nor <c>Iterate</c>, Rust neither <c>to_array</c> nor
/// <c>get_at</c>. Each was reasonable in its own language and wrong for a reader crossing between
/// them — which is the only way this library is ever read, because it exists to be used beside
/// the generator. The fixture is the vocabulary; this asks C# to answer to it.
/// </remarks>
public class ApiVocabularyTest
{
    private static readonly Lazy<JsonDocument> Fixture = new(() =>
        JsonDocument.Parse(
            File.ReadAllText(Path.Combine(PrngVectorsTest.FixturesDir(), "api.json"))));

    public static IEnumerable<object[]> Members()
    {
        foreach (JsonElement m in Fixture.Value.RootElement.GetProperty("members").EnumerateArray())
        {
            yield return new object[]
            {
                m.GetProperty("csharp").GetString()!,
                m.GetProperty("concept").GetString()!,
            };
        }
    }

    [Theory]
    [MemberData(nameof(Members))]
    public void TheSharedNameExists(string name, string concept)
    {
        MemberInfo[] found = typeof(Tdc).GetMember(
            name, BindingFlags.Public | BindingFlags.Instance);
        Assert.True(found.Length > 0, $"Tdc has no public member named {name} — {concept}");
    }

    [Fact]
    public void TheVocabularyIsNotEmpty()
    {
        // A fixture that says nothing would let every name above pass by saying nothing.
        Assert.True(Fixture.Value.RootElement.GetProperty("members").GetArrayLength() > 5);
    }

    /// <summary>Each reader, read to the end — an iterator that is never drained checks nothing.</summary>
    private static readonly Dictionary<string, Action<Tdc, int>> Readers = new()
    {
        ["the whole run as text"] = (tdc, index) => _ = tdc.ToString(),
        ["every record, materialised"] = (tdc, index) => _ = tdc.ToArray(),
        ["every record, one at a time"] = (tdc, index) => _ = tdc.Iterate().Count(),
        ["one record by position"] = (tdc, index) => _ = tdc.GetAt(index),
        ["the run as columns rather than rows"] = (tdc, index) => _ = tdc.ToColumns(),
    };

    private static JsonElement Rule =>
        Fixture.Value.RootElement.GetProperty("everyReaderKeepsEachAssert");

    public static IEnumerable<object[]> ReadersOfTheRule()
    {
        foreach (JsonElement r in Rule.GetProperty("readers").EnumerateArray())
        {
            yield return new object[]
            {
                r.GetProperty("concept").GetString()!,
                r.TryGetProperty("index", out JsonElement index) ? index.GetInt32() : 0,
            };
        }
    }

    [Theory]
    [MemberData(nameof(ReadersOfTheRule))]
    public void AFailingEachAssertionStopsEveryReader(string concept, int index)
    {
        Assert.True(Readers.TryGetValue(concept, out Action<Tdc, int>? read), $"no reader mapped for {concept}");
        var tdc = new Tdc(new Tdc.Options { ConfigString = Rule.GetProperty("config").GetString()! });
        Exception thrown = Assert.ThrowsAny<Exception>(() => read!(tdc, index));
        Assert.Contains(Rule.GetProperty("message").GetString()!, thrown.Message);
    }

    [Fact]
    public void AnExceptionNamesTheFirstError()
    {
        JsonElement rule = Fixture.Value.RootElement.GetProperty("anExceptionNamesTheFirstError");
        string config = rule.GetProperty("config").GetString()!;
        Exception thrown = Assert.ThrowsAny<Exception>(
            () => new Tdc(new Tdc.Options { ConfigString = config }).ToString());
        Assert.Contains(rule.GetProperty("message").GetString()!, thrown.Message);
        Assert.DoesNotContain(rule.GetProperty("notInTheMessage").GetString()!, thrown.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void EveryColumnReachesEveryReader(int at)
    {
        JsonElement rule = Fixture.Value.RootElement.GetProperty("everyColumnReachesEveryReader");
        var tdc = new Tdc(new Tdc.Options { ConfigString = rule.GetProperty("configs")[at].GetString()! });

        AssertColumns(rule, tdc);

        Dictionary<string, string>[] rows = rule.GetProperty("rows").EnumerateArray()
            .Select(row => row.EnumerateObject().ToDictionary(cell => cell.Name, cell => cell.Value.GetString()!))
            .ToArray();
        Assert.Equal(rows, tdc.ToArray().Select(row => new Dictionary<string, string>(row.ToDictionary())));
        Assert.Equal(rows, tdc.Iterate().Select(row => new Dictionary<string, string>(row.ToDictionary())));
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.Equal(rows[i], new Dictionary<string, string>(tdc.GetAt(i).ToDictionary()));
        }
    }

    [Fact]
    public void AColumnIsNumbersByOneRuleInEveryLanguage()
    {
        JsonElement rule = Fixture.Value.RootElement.GetProperty("whatAColumnCountsAsANumber");
        AssertColumns(rule, new Tdc(new Tdc.Options { ConfigString = rule.GetProperty("config").GetString()! }));
    }

    private static void AssertColumns(JsonElement rule, Tdc tdc)
    {
        Dictionary<string, object?[]> columns = rule.GetProperty("columns").EnumerateObject().ToDictionary(
            column => column.Name,
            column => column.Value.EnumerateArray()
                .Select(cell => cell.ValueKind == JsonValueKind.Number ? (object?)cell.GetDouble() : cell.GetString())
                .ToArray());
        IReadOnlyDictionary<string, object> read = tdc.ToColumns();
        Assert.Equal(columns.Keys.OrderBy(n => n, StringComparer.Ordinal), read.Keys.OrderBy(n => n, StringComparer.Ordinal));
        foreach ((string name, object?[] cells) in columns)
        {
            Assert.Equal(cells, ((System.Collections.IEnumerable)read[name]).Cast<object?>().ToArray());
        }
    }

    [Theory]
    [InlineData("aNestedRowLosesNothing", 0)]
    [InlineData("aNestedRowLosesNothing", 1)]
    [InlineData("aCellWithoutAValueIsLeftOut", 0)]
    [InlineData("aCellWithoutAValueIsLeftOut", 1)]
    public void ARowReadAsAnObject(string name, int at)
    {
        JsonElement rule = Fixture.Value.RootElement.GetProperty(name);
        var tdc = new Tdc(new Tdc.Options { ConfigString = rule.GetProperty("configs")[at].GetString()! });

        IEnumerable<string> expected = rule.GetProperty("rows").EnumerateArray()
            .Select(row => string.Join(", ", row.EnumerateObject().SelectMany(CellsOf).OrderBy(c => c, StringComparer.Ordinal)));
        IEnumerable<string> read = tdc.ToArray()
            .Select(row => string.Join(", ", row.Nested().SelectMany(CellsOf).OrderBy(c => c, StringComparer.Ordinal)));
        Assert.Equal(expected, read);
    }

    /// <summary>A cell as <c>name=text</c>, a part inside a sequence as <c>name[part]=text</c>.</summary>
    private static IEnumerable<string> CellsOf(JsonProperty cell) => cell.Value.ValueKind == JsonValueKind.Object
        ? cell.Value.EnumerateObject().Select(part => $"{cell.Name}[{part.Name}]={part.Value.GetString()}")
        : new[] { $"{cell.Name}={cell.Value.GetString()}" };

    private static IEnumerable<string> CellsOf(KeyValuePair<string, object> cell) =>
        cell.Value is IReadOnlyDictionary<string, string> parts
            ? parts.Select(part => $"{cell.Key}[{part.Key}]={part.Value}")
            : new[] { $"{cell.Key}={cell.Value}" };

    [Fact]
    public void ColumnsComeInTheOrderOfDeclaration()
    {
        JsonElement rule = Fixture.Value.RootElement.GetProperty("columnsComeInTheOrderOfDeclaration");
        foreach (JsonElement run in rule.GetProperty("runs").EnumerateArray())
        {
            foreach (JsonElement engine in run.GetProperty("engines").EnumerateArray())
            {
                var tdc = new Tdc(new Tdc.Options
                {
                    ConfigString = run.GetProperty("config").GetString()!,
                    Engine = engine.GetInt32(),
                });
                Assert.Equal(
                    run.GetProperty("columns").EnumerateArray().Select(name => name.GetString()!),
                    tdc.ToColumns().Keys);
            }
        }
    }

    [Fact]
    public void TheProjectIsTheOneOfBaseDir()
    {
        JsonElement rule = Fixture.Value.RootElement.GetProperty("theProjectIsTheOneOfBaseDir");
        string config = rule.GetProperty("config").GetString()!;
        string root = Path.Combine(Path.GetTempPath(), "tdcv2-base-dir-" + Guid.NewGuid().ToString("N"));
        string configFile = Path.Combine(root, rule.GetProperty("configFile").GetString()!);
        void Put(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        try
        {
            Put(configFile, config);
            foreach (JsonProperty file in rule.GetProperty("files").EnumerateObject())
            {
                Put(Path.Combine(root, file.Name), file.Value.GetString()!);
            }

            string baseDir = Path.Combine(root, rule.GetProperty("baseDir").GetString()!);
            string expected = rule.GetProperty("expected").GetString()!;
            Assert.Equal(
                expected,
                new Tdc(new Tdc.Options { ConfigString = config, BaseDir = baseDir }).ToString());
            Assert.Equal(
                expected,
                new Tdc(new Tdc.Options { ConfigFile = configFile, BaseDir = baseDir }).ToString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ABadOptionIsRefusedByName()
    {
        JsonElement rule = Fixture.Value.RootElement.GetProperty("aBadOptionIsRefusedByName");
        foreach (JsonElement refused in rule.GetProperty("refused").EnumerateArray())
        {
            JsonElement value = refused.GetProperty("value");
            int number = 0;
            if (value.ValueKind == JsonValueKind.Number && !value.TryGetInt32(out number))
            {
                continue;
            }

            var options = new Tdc.Options { ConfigString = rule.GetProperty("config").GetString()! };
            switch (refused.GetProperty("option").GetString())
            {
                case "count":
                    options.Count = number;
                    break;
                case "engine":
                    options.Engine = number;
                    break;
                default:
                    options.Mode = value.GetString();
                    break;
            }

            Exception thrown = Assert.Throws<ArgumentException>(() => new Tdc(options));
            Assert.Equal(refused.GetProperty("message").GetString(), thrown.Message);
        }
    }
}
