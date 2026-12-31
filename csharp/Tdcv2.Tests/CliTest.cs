using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tdcv2.Cli;

namespace Tdcv2.Tests;

/// <summary>
/// The command line's contract, as data.
/// </summary>
/// <remarks>
/// <para>
/// Every implementation runs the same file and must agree — exit code first, then what reached
/// stdout and stderr. A CLI is the surface most users touch, and two implementations that generate
/// identical data while disagreeing about an exit code are still not interchangeable in a script.
/// </para>
/// <para>
/// `init` and `pack` act on a working DIRECTORY rather than on a named file, so they are handed the
/// temp directory instead of chdir-ing the whole test process into it — a process-wide cd is a race
/// as soon as two tests run at once.
/// </para>
/// </remarks>
public class CliTest
{
    private static readonly Lazy<JsonDocument> Fixture = new(() =>
        JsonDocument.Parse(
            File.ReadAllText(Path.Combine(PrngVectorsTest.FixturesDir(), "cli.json"))));

    /// <summary>
    /// A case runs here unless it names the implementations it runs in and this is not one
    /// of them. The fixture documents the key as understood by all five; this port used to
    /// read every case regardless, so a declared gap would have failed here rather than
    /// being recorded as a gap.
    /// </summary>
    private static bool AppliesHere(JsonElement node)
    {
        if (OperatingSystem.IsWindows() && node.TryGetProperty("posix", out _))
        {
            return false;
        }

        if (!node.TryGetProperty("only", out JsonElement only))
        {
            return true;
        }

        foreach (JsonElement name in only.EnumerateArray())
        {
            if (name.GetString() == "csharp")
            {
                return true;
            }
        }

        return false;
    }

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (JsonElement node in Fixture.Value.RootElement.GetProperty("cases").EnumerateArray())
        {
            if (!AppliesHere(node))
            {
                continue;
            }

            data.Add(node.GetProperty("name").GetString()!, node.GetRawText());
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void BehavesAsTheContractSays(string name, string raw)
    {
        using JsonDocument node = JsonDocument.Parse(raw);
        JsonElement root = node.RootElement;

        string dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tdcv2-cli-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string? registry =
                root.TryGetProperty("registry", out JsonElement r) && r.GetBoolean()
                    ? BuildRegistry(Path.Combine(dir, "registry"))
                    : null;

            WriteInputs(root, dir);

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            string[] argv = root.GetProperty("argv").EnumerateArray()
                .Select(a => Resolve(a.GetString()!, dir, registry))
                .ToArray();

            string command = root.TryGetProperty("command", out JsonElement c)
                ? c.GetString()!
                : "main";
            // A case that names its environment gets exactly that: every proxy variable is cleared
            // first, so the machine running the tests cannot lend the case a proxy it did not name.
            var saved = new Dictionary<string, string?>();
            if (root.TryGetProperty("env", out JsonElement env))
            {
                var vars = env.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
                foreach (string variable in ProxyVariables.Concat(vars.Keys))
                {
                    saved.TryAdd(variable, Environment.GetEnvironmentVariable(variable));
                    Environment.SetEnvironmentVariable(variable, null);
                }

                foreach ((string variable, string? value) in vars)
                {
                    Environment.SetEnvironmentVariable(variable, value);
                }
            }

            int exit;
            try
            {
                exit = command switch
                {
                    "init" => Init.Run(argv, dir, stdout, stderr),
                    "pack" => Pack.Run(argv, dir, stdout, stderr),
                    _ => Main.Run(argv, stdout, stderr),
                };
            }
            finally
            {
                foreach ((string variable, string? value) in saved)
                {
                    Environment.SetEnvironmentVariable(variable, value);
                }
            }

            Assert.Equal(root.GetProperty("exit").GetInt32(), exit);
            Check(root, "stdout", Said(stdout.ToString()), dir, registry);
            Check(root, "stderr", Said(stderr.ToString()), dir, registry);

            if (root.TryGetProperty("wrote", out JsonElement wrote))
            {
                foreach (JsonProperty file in wrote.EnumerateObject())
                {
                    Assert.Equal(
                        Resolve(file.Value.GetString()!, dir, registry),
                        File.ReadAllText(Path.Combine(dir, file.Name)));
                }
            }

            if (root.TryGetProperty("wroteContains", out JsonElement partial))
            {
                foreach (JsonProperty file in partial.EnumerateObject())
                {
                    string written = File.ReadAllText(Path.Combine(dir, file.Name));
                    foreach (JsonElement fragment in file.Value.EnumerateArray())
                    {
                        Assert.Contains(Resolve(fragment.GetString()!, dir, registry), written);
                    }
                }
            }

            foreach (JsonProperty link in Listed(root, "links"))
            {
                Assert.True(
                    new FileInfo(Path.Combine(dir, link.Name)).LinkTarget is not null,
                    $"{link.Name} must stay a link");
            }

            foreach (JsonProperty file in Listed(root, "modes"))
            {
                Assert.Equal(file.Value.GetString(), Mode(Path.Combine(dir, file.Name)));
            }

            if (root.TryGetProperty("absent", out JsonElement absent))
            {
                foreach (JsonElement missing in absent.EnumerateArray())
                {
                    // A folder as well as a file: File.Exists answers false for a
                    // directory, so a case naming one passed here whatever was there.
                    string path = Path.Combine(dir, missing.GetString()!);
                    Assert.False(
                        File.Exists(path) || Directory.Exists(path),
                        $"{missing.GetString()} must not exist");
                }
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>The named configs live once in the fixture; a case refers to one with `@name`.</summary>
    private static void WriteInputs(JsonElement root, string dir)
    {
        JsonElement configs = Fixture.Value.RootElement.GetProperty("configs");
        foreach (JsonProperty file in Listed(root, "files"))
        {
            string contents = file.Value.GetString()!;
            if (contents.StartsWith('@'))
            {
                contents = configs.GetProperty(contents[1..]).GetString()!;
            }

            string target = Path.Combine(dir, file.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, contents.Replace("{dir}", dir));
        }

        foreach (JsonProperty file in Listed(root, "latin1"))
        {
            string target = Path.Combine(dir, file.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, file.Value.GetString()!, Encoding.Latin1);
        }

        foreach (JsonProperty link in Listed(root, "links"))
        {
            File.CreateSymbolicLink(Path.Combine(dir, link.Name), link.Value.GetString()!);
        }

        foreach (JsonProperty file in Listed(root, "modes"))
        {
            Ran("chmod", file.Value.GetString()!, Path.Combine(dir, file.Name));
        }
    }

    /// <summary>The files a case lists under <paramref name="key"/>, or none.</summary>
    private static IEnumerable<JsonProperty> Listed(JsonElement root, string key) =>
        root.TryGetProperty(key, out JsonElement listed)
            ? listed.EnumerateObject()
            : Enumerable.Empty<JsonProperty>();

    /// <summary>A file's permissions as three octal digits: .NET 6 has no call for them.</summary>
    private static string Mode(string path)
    {
        string shown = Ran("ls", "-l", path);
        IEnumerable<int> digits = Enumerable.Range(0, 3).Select(who =>
            (shown[1 + (3 * who)] == 'r' ? 4 : 0)
            + (shown[2 + (3 * who)] == 'w' ? 2 : 0)
            + (shown[3 + (3 * who)] == 'x' ? 1 : 0));
        return string.Concat(digits);
    }

    private static string Ran(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    /// <summary>What the CLI said, with the paths of Windows as the other systems write them.</summary>
    private static string Said(string text) =>
        OperatingSystem.IsWindows() ? text.Replace('\\', '/').Replace("\r\n", "\n") : text;

    private static string Resolve(string text, string dir, string? registry)
    {
        string result = text.Replace("{dir}", dir).Replace("{version}", Tdcv2.Cli.Main.Version);
        return registry is null ? result : result.Replace("{registry}", registry);
    }

    /// <summary>
    /// The demo registry every implementation's runner builds, byte for byte the same.
    /// </summary>
    /// <remarks>
    /// Served over <c>file:</c> rather than a local HTTP server: the layout is what is under test,
    /// not the transport, and a socket in a unit test is a flake waiting for a busy machine.
    /// </remarks>
    private static string BuildRegistry(string root)
    {
        var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            // The zip nests everything under the bundle's own id, so it unpacks into the STORE and
            // lands at <store>/<id>/packs. That layout is the registry's, shared by every
            // implementation, so building it differently here would test the wrong thing.
            //
            // NoCompression is asked for rather than assumed. The archive's LENGTH is part of the
            // contract now — `pack list` prints a real size and a fixture case compares that line
            // byte for byte — and all five runners land on 182 bytes only while the entry is
            // stored. Leaving it to the default made that depend on what this runtime does with a
            // fourteen-byte payload.
            ZipArchiveEntry entry = archive.CreateEntry(
                "demo/packs/demo/person/lastName.txt", CompressionLevel.NoCompression);
            using var writer = new StreamWriter(entry.Open());
            writer.Write("Ivanov\nPetrov\n");
        }

        byte[] data = buffer.ToArray();
        string digest = System.Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        Directory.CreateDirectory(Path.Combine(root, "bundles"));
        File.WriteAllBytes(Path.Combine(root, "bundles", "demo.zip"), data);
        File.WriteAllText(Path.Combine(root, "index.json"), IndexJson(data.Length, digest));

        // A second, deliberately broken registry beside the honest one: the same archive, advertised
        // at a size it does not have. It lives under its own path so the honest catalogue — which
        // cases assert byte for byte — keeps listing exactly one bundle.
        Directory.CreateDirectory(Path.Combine(root, "broken", "bundles"));
        File.WriteAllBytes(Path.Combine(root, "broken", "bundles", "demo.zip"), data);
        File.WriteAllText(
            Path.Combine(root, "broken", "index.json"), IndexJson(data.Length + 999, digest));

        return new Uri(root + Path.DirectorySeparatorChar).AbsoluteUri.TrimEnd('/');
    }

    private static string IndexJson(int bytes, string digest) =>
        "{\"schemaVersion\": 1, \"bundles\": [{\"id\": \"demo\", \"name\": \"Demo pack\", "
        + "\"description\": \"two surnames\", \"file\": \"bundles/demo.zip\", "
        + $"\"bytes\": {bytes}, \"sha256\": \"{digest}\", \"locale\": \"demo\"}}]}}";

    /// <summary>The variables a proxy is read from, cleared for a case that names its environment.</summary>
    private static readonly string[] ProxyVariables =
    {
        "http_proxy", "HTTP_PROXY", "https_proxy", "HTTPS_PROXY", "all_proxy", "ALL_PROXY",
        "no_proxy", "NO_PROXY",
    };

    private static void Check(
        JsonElement root, string stream, string actual, string dir, string? registry)
    {
        if (root.TryGetProperty(stream, out JsonElement exact))
        {
            Assert.Equal(Said(Resolve(exact.GetString()!, dir, registry)), actual);
        }

        if (root.TryGetProperty(stream + "Contains", out JsonElement contains))
        {
            foreach (JsonElement fragment in contains.EnumerateArray())
            {
                Assert.Contains(Said(Resolve(fragment.GetString()!, dir, registry)), actual);
            }
        }

        if (root.TryGetProperty(stream + "Excludes", out JsonElement excludes))
        {
            foreach (JsonElement fragment in excludes.EnumerateArray())
            {
                Assert.DoesNotContain(Said(Resolve(fragment.GetString()!, dir, registry)), actual);
            }
        }

        if (root.TryGetProperty(stream + "Matches", out JsonElement pattern))
        {
            Assert.Matches(pattern.GetString()!, actual);
        }
    }

    /// <summary>How much of the shared CLI contract this port answers to, as a number.</summary>
    [Fact]
    public void ReportsProgress()
    {
        int total = Fixture.Value.RootElement.GetProperty("cases").GetArrayLength();
        var skipped = new List<string>();
        foreach (JsonElement node in Fixture.Value.RootElement.GetProperty("cases").EnumerateArray())
        {
            if (!AppliesHere(node))
            {
                skipped.Add(node.GetProperty("name").GetString()!);
            }
        }

        Console.WriteLine($"cli: {Cases().Count()} of {total} shared cases run here");
        foreach (string name in skipped)
        {
            Console.WriteLine($"cli: not here yet — {name}");
        }

        // Every case that is not a declared gap runs. Named, so a gap cannot be silent.
        Assert.Equal(total - skipped.Count, Cases().Count());
    }
}
