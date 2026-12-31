using Tdcv2.Errors;

namespace Tdcv2.Packs;

/// <summary>
/// One pack folder, asked by address: which file answers, and what is wrong with the folder.
/// </summary>
/// <remarks>
/// <para>
/// The packs this build ships are never scanned. A test holds each of them to its path, there are
/// thirty-three thousand, and a run asks for a handful, so an address is turned back into a path.
/// </para>
/// <para>
/// A folder a person fills by hand is read once, whole, before the first answer, because only the
/// headers say where its files belong: <c>address:</c> puts a file anywhere, over a shipped pack
/// too, and two files may claim one address. Asking the paths first and the headers only on a miss
/// got both wrong: the shipped pack answered for the address the user had taken over, and one of
/// two files was lost without a word.
/// </para>
/// </remarks>
internal sealed class PackLayer
{
    /// <summary>The extensions a dotted address is tried against in a shipped folder.</summary>
    /// <remarks>
    /// The reference walks a folder in order, so of two files that differ by the extension it names
    /// the <c>.tdc</c> first.
    /// </remarks>
    private static readonly string[] Extensions = { ".tdc", ".txt" };

    /// <summary>The file at an address.</summary>
    /// <param name="File">Its path inside the folder.</param>
    /// <param name="Read">What is in it, when the scan had to look.</param>
    /// <param name="Unusable">Why no single file answers for the address, or <c>null</c>.</param>
    internal sealed record Placed(string File, PackFile? Read = null, string? Unusable = null);

    private sealed record Index(
        IReadOnlyDictionary<string, Placed> Files,
        IReadOnlySet<string> Heads,
        IReadOnlyList<Diagnostic> Problems);

    private readonly bool _shipped;
    private readonly Lazy<Index> _index;

    internal PackLayer(IPackSource source, bool shipped)
    {
        Source = source;
        _shipped = shipped;
        _index = new Lazy<Index>(Scan);
    }

    internal IPackSource Source { get; }

    /// <summary>What the scan has to say about files nothing can reach. Empty for a shipped folder.</summary>
    internal IReadOnlyList<Diagnostic> Problems =>
        _shipped ? Array.Empty<Diagnostic>() : _index.Value.Problems;

    /// <summary>Does an address beginning with this segment belong to a namespace of this folder?</summary>
    internal bool Opens(string head) =>
        _shipped
            ? Source.HasTopLevel(head) || Source.HasCountry(head)
            : _index.Value.Heads.Contains(head);

    internal Placed? Find(string address)
    {
        if (!_shipped)
        {
            return _index.Value.Files.GetValueOrDefault(address);
        }

        string path = address.Replace('.', '/');
        List<string> files = new[] { "countries/" + path, path }
            .SelectMany(p => Extensions.Select(extension => p + extension))
            .Where(file => AddressOf(file) == address && Source.Has(file))
            .ToList();
        return files.Count switch
        {
            0 => null,
            1 => new Placed(files[0]),
            _ => new Placed(files[0], Unusable: Duplicate(address, files[0], files[1])),
        };
    }

    internal IEnumerable<string> Addresses() =>
        _shipped ? Source.ListFiles().Select(AddressOf) : _index.Value.Files.Keys;

    /// <summary>Where a file is on disk when the source can say, and its relative path when it cannot.</summary>
    internal string Locate(string file) => Source.Locate(file) ?? file;

    /// <summary>
    /// The address a path gives: folders are dotted segments, the extension is no part of it, and
    /// neither is the <c>countries/</c> grouping.
    /// </summary>
    private static string AddressOf(string file)
    {
        int name = file.LastIndexOf('/') + 1;
        int dot = file.LastIndexOf('.');
        string address = (dot > name ? file[..dot] : file).Replace('/', '.');
        return address.StartsWith("countries.", StringComparison.Ordinal)
            ? address["countries.".Length..]
            : address;
    }

    private Index Scan()
    {
        var files = new Dictionary<string, Placed>(StringComparer.Ordinal);
        var problems = new List<Diagnostic>();
        IReadOnlySet<string> trusted = Source is DirectorySource folder
            ? InstalledBundles.PlacedByPath(folder.Root)
            : new HashSet<string>();
        foreach (string file in Source.ListFiles())
        {
            PackFile? read = null;
            string? address = AddressOf(file);
            if (!trusted.Contains(file))
            {
                try
                {
                    read = PackFile.Parse(Source.ReadBytes(file));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    problems.Add(Broken($"cannot read data-pack file \"{Locate(file)}\"", file));
                    continue;
                }

                address = Place(file, address, read, problems);
            }

            if (address is null)
            {
                continue;
            }

            if (!files.TryGetValue(address, out Placed? first))
            {
                files[address] = new Placed(file, read);
            }
            else if (first.Unusable is null)
            {
                // Neither file answers for the address: picking one would make the other dead
                // weight its author cannot see.
                files[address] = first with { Unusable = Duplicate(address, first.File, file) };
            }
        }

        return new Index(
            files,
            files.Keys.Select(a => a.Split('.', 2)[0]).ToHashSet(StringComparer.Ordinal),
            problems);
    }

    /// <summary>
    /// The address of a file whose header has been read, or <c>null</c> for one that has none.
    /// </summary>
    /// <remarks>
    /// An <c>address:</c> is the author's to choose and always wins. Without it the folder decides:
    /// any folder opens a namespace, as <c>countries/</c> does for the ones below it. A
    /// <c>locale:</c> on a file that stands under no locale puts it under that one, which is how
    /// somebody keeps a flat folder of their own lists.
    /// </remarks>
    private string? Place(string file, string path, PackFile read, List<Diagnostic> problems)
    {
        if (read.Key("address") is { } declared)
        {
            if (declared.Length > 0)
            {
                return declared;
            }

            problems.Add(
                Broken($"data-pack file \"{Locate(file)}\" resolves to an empty address", file));
            return null;
        }

        if (Locales.Opens(path.Split('.', 2)[0])
            || file.StartsWith("countries/", StringComparison.Ordinal))
        {
            return path;
        }

        string locale = read.Key("locale") ?? "";
        if (Locales.Canonical.Contains(locale))
        {
            return locale + "." + path;
        }

        if (file.Contains('/'))
        {
            return path;
        }

        // A file with no header at all stays silent: it is probably a raw `@data` source that
        // happens to stand in a pack folder, not a pack somebody meant to publish.
        if (read.HasHeader)
        {
            problems.Add(Diagnostic.Warning(
                "TDC171",
                $"data-pack file \"{Locate(file)}\" is not addressable: \"{path}\" does not match "
                + "where the file is, and its first segment is not a known locale. A folder opens "
                + "a namespace of its own — move the file into one, or give it an `address:` or a "
                + "`locale:` that says where it belongs.",
                $"Data pack file: {Locate(file)}",
                1,
                0));
        }

        return null;
    }

    private Diagnostic Broken(string message, string file) =>
        Diagnostic.Error("TDC170", message, $"Data pack file: {Locate(file)}", 1, 0);

    private string Duplicate(string address, string first, string second) =>
        $"duplicate data-pack address \"{address}\" declared by both \"{Locate(first)}\" and "
        + $"\"{Locate(second)}\" — rename or move one";
}
