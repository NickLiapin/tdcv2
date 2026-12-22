using System.Text.Json;

namespace Tdcv2.Packs;

/// <summary>
/// Which files of a pack folder have the address their path says, so that the scan has nothing to
/// read in them.
/// </summary>
/// <remarks>
/// A header may give a file any address, and in a folder a person fills by hand it often does. A
/// bundle <c>tdcv2 pack add</c> unpacked never does that: it is made of the packs this build ships.
/// The books it keeps, <c>.tdcv2-installed.json</c>, say which bundle owns which paths and how many
/// files it had. A bundle with another number of files has been added to or edited by hand, so all
/// of it is read the way a hand-filled folder is.
/// </remarks>
internal static class InstalledBundles
{
    private sealed record Bundle(IReadOnlyList<string> Paths, int Files);

    /// <summary>The files of <paramref name="root"/> that need no reading to know their address.</summary>
    internal static IReadOnlySet<string> PlacedByPath(string root)
    {
        var trusted = new HashSet<string>(StringComparer.Ordinal);
        var ownerOf = new Dictionary<string, Bundle>(StringComparer.Ordinal);
        foreach (Bundle bundle in Read(Path.Combine(root, PackStore.InstalledFile)))
        {
            foreach (string path in bundle.Paths)
            {
                ownerOf[path] = bundle;
            }
        }

        if (ownerOf.Count == 0)
        {
            return trusted;
        }

        var found = new Dictionary<Bundle, List<string>>(ReferenceEqualityComparer.Instance);
        foreach (string full in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string file = Path.GetRelativePath(root, full).Replace(Path.DirectorySeparatorChar, '/');
            if (file.Split('/').Any(part => part.StartsWith('.')))
            {
                continue;
            }

            if (OwnerAbove(file, ownerOf) is { } owner)
            {
                if (!found.TryGetValue(owner, out List<string>? mine))
                {
                    found[owner] = mine = new List<string>();
                }

                mine.Add(file);
            }
        }

        foreach ((Bundle bundle, List<string> mine) in found)
        {
            if (mine.Count == bundle.Files)
            {
                trusted.UnionWith(mine.Where(IsPlaced));
            }
        }

        return trusted;
    }

    /// <summary>Under a locale, a reserved root or a country: the places a path alone gives an address.</summary>
    private static bool IsPlaced(string file)
    {
        string[] parts = file.Split('/');
        return parts[0] == "countries"
            ? parts.Length > 2
            : parts.Length > 1 && Locales.Opens(parts[0]);
    }

    /// <summary>The bundle owning a file: owned paths are files or folders, so the file, then each folder.</summary>
    private static Bundle? OwnerAbove(string file, IReadOnlyDictionary<string, Bundle> ownerOf)
    {
        for (string path = file; ;)
        {
            if (ownerOf.TryGetValue(path, out Bundle? owner))
            {
                return owner;
            }

            int cut = path.LastIndexOf('/');
            if (cut < 0)
            {
                return null;
            }

            path = path[..cut];
        }
    }

    /// <summary>
    /// The bundles the books list, or none. Broken books are the pack commands' to complain about;
    /// here they only mean that every file is read during the scan.
    /// </summary>
    private static IReadOnlyList<Bundle> Read(string books)
    {
        var bundles = new List<Bundle>();
        if (!File.Exists(books))
        {
            return bundles;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(books));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("bundles", out JsonElement listed)
                || listed.ValueKind != JsonValueKind.Array)
            {
                return bundles;
            }

            foreach (JsonElement item in listed.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("files", out JsonElement files)
                    && files.ValueKind == JsonValueKind.Number
                    && files.TryGetInt32(out int count)
                    && item.TryGetProperty("paths", out JsonElement paths)
                    && paths.ValueKind == JsonValueKind.Array
                    && paths.EnumerateArray().All(p => p.ValueKind == JsonValueKind.String))
                {
                    bundles.Add(new Bundle(
                        paths.EnumerateArray().Select(p => p.GetString()!).ToList(), count));
                }
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return Array.Empty<Bundle>();
        }

        return bundles;
    }
}
