using System.Collections.Concurrent;
using System.Text.Json;
using Tdcv2.Date;
using Tdcv2.Errors;

namespace Tdcv2.Packs;

/// <summary>
/// Reads data packs off disk.
/// </summary>
/// <remarks>
/// A pack is a text file: an optional <c>---</c> header, then one value per line. With
/// <c>weighted: true</c> each line is <c>value,count</c> instead, and the counts become exact
/// proportions rather than probabilities — the same machinery <c>percent=</c> uses. That is why a run
/// of 30,000 rows from the SSA name file contains precisely as many Jameses as the census says, not
/// approximately.
/// </remarks>
public sealed class DataPacks
{
    /// <summary>The address found a file, and the file cannot be used.</summary>
    /// <remarks>
    /// Its own type because <see cref="Exists"/> has to tell it apart from "no such address". The
    /// address RESOLVES; reporting it as a misspelling sends the reader hunting for a typo that is
    /// not there, while the file it should be looking at sits in the folder.
    /// </remarks>
    internal sealed class EmptyPackException : ArgumentException
    {
        internal EmptyPackException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// A loaded pack.
    /// </summary>
    /// <remarks>
    /// <c>Percents</c> is null unless the pack is weighted. <c>Generator</c> is null unless the pack
    /// is a generator rather than a list — some packs describe how to build a value instead of
    /// listing values, because listing every UUID is not a thing anyone can do.
    /// </remarks>
    public sealed record Entry(
        IReadOnlyList<string> Values, double[]? Percents, string? Generator, double[]? Weights = null)
    {
        public bool Weighted => Percents is not null;

        public bool IsGenerator => Generator is not null;

        /// <summary>The generator, read and checked. Present exactly when <c>Generator</c> is.</summary>
        internal PackBody? Body { get; init; }

        /// <summary>The address the file answers to, whichever way it was asked for.</summary>
        internal string Address { get; init; } = "";

        /// <summary>
        /// Why the file cannot be used, or <c>null</c>: an empty list, a body that does not parse,
        /// a weight that is not a count, two files at one address.
        /// </summary>
        /// <remarks>
        /// Kept beside the address instead of thrown at the scan, because it is a complaint about
        /// the config that asks for the pack. A broken file nobody uses stops nobody.
        /// </remarks>
        internal string? Unusable { get; init; }

        internal static Entry Broken(string address, string sentence) =>
            new(Array.Empty<string>(), null, null) { Address = address, Unusable = sentence };
    }

    /// <summary>
    /// Where the files come from.
    /// </summary>
    /// <remarks>
    /// Exposed so a caller can layer another folder on top without losing this one — replacing the
    /// source would silently drop every bundled locale.
    /// </remarks>
    public IPackSource Source { get; }

    /// <summary>The folders behind <see cref="Source"/>, lowest priority first.</summary>
    private readonly IReadOnlyList<PackLayer> _layers;

    /// <summary>What each request resolved to, and what each address holds. Runs may share a loader.</summary>
    private readonly ConcurrentDictionary<string, string> _resolved = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Entry?> _entries = new(StringComparer.Ordinal);
    private readonly PackReach _reach;

    /// <summary>
    /// Folders searched by <c>src="@data/…"</c>, and by a relative <c>src=</c> the config's own
    /// folder does not hold. Highest priority last, as the layers are.
    /// </summary>
    public IReadOnlyList<string> DataRoots { get; }

    public DataPacks(IPackSource source, IReadOnlyList<string>? dataRoots = null)
    {
        Source = source;
        DataRoots = dataRoots?.ToArray() ?? Array.Empty<string>();
        _layers = (source is LayeredSource layered ? layered.Sources : new[] { source })
            .Select(folder => new PackLayer(folder, IsShipped(folder))).ToList();
        _reach = new PackReach(this);
        RegisterDateLocales(source);
    }

    /// <summary>
    /// The packs that came with this build, whose files stand where their addresses say.
    /// </summary>
    /// <remarks>
    /// Never the folder <c>TDCV2_PACKS</c> names: that one is somebody's own, and its headers are
    /// read like any other's.
    /// </remarks>
    private static bool IsShipped(IPackSource source) =>
        source is EmbeddedSource
        || (source is DirectorySource folder && Path.GetFullPath(folder.Root) == ShippedPacks.Value);

    private static readonly Lazy<string?> ShippedPacks = new(() =>
        (SourceCheckoutPacks(AppContext.BaseDirectory)
            ?? Path.Combine(AppContext.BaseDirectory, "packs")) is { } folder
        && Directory.Exists(folder)
            ? Path.GetFullPath(folder)
            : null);

    /// <summary>
    /// The date words each locale ships — <c>DATE_LOCALE.json</c> beside its name lists.
    /// </summary>
    /// <remarks>
    /// Months (with the in-a-date form every shipped file carries), weekdays, and the
    /// <c>L</c>/<c>LL</c> layouts. <c>LLL</c>/<c>LLLL</c> are taken when the file writes them
    /// and derived otherwise — <c>LL</c> plus the time, the weekday in front — because a
    /// derived long form in the right language beats the fully English date these locales
    /// rendered before this loader existed. A file that cannot be parsed registers nothing:
    /// the built-in fallback to English then stands, and the validator's warning says so.
    /// </remarks>
    /// <summary>Sources already harvested, by their own description — see the note inside.</summary>
    private static readonly ConcurrentDictionary<string, bool>
        DateLocaleSources = new(StringComparer.Ordinal);

    private static void RegisterDateLocales(IPackSource source)
    {
        // Once per SOURCE IDENTITY, not per construction: tests build thousands of DataPacks
        // over the same folder, and re-reading seventy files each time is a visible slowdown.
        if (!DateLocaleSources.TryAdd(source.ToString() ?? "", true))
        {
            return;
        }

        foreach (string name in source.ListTopLevelNames())
        {
            string relative = name + "/DATE_LOCALE.json";
            if (!source.Has(relative))
            {
                continue;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(string.Join("\n", source.ReadLines(relative)));
            }
            catch (JsonException)
            {
                continue;
            }

            using (document)
            {
                JsonElement rootElement = document.RootElement;
                IReadOnlyList<string>? months = Strings(rootElement, "months", 12);
                IReadOnlyList<string>? monthsShort = Strings(rootElement, "monthsShort", 12);
                IReadOnlyList<string>? weekdays = Strings(rootElement, "weekdays", 7);
                IReadOnlyList<string>? weekdaysShort = Strings(rootElement, "weekdaysShort", 7);
                string? l = Format(rootElement, "L");
                string? ll = Format(rootElement, "LL");
                if (months is null
                    || monthsShort is null
                    || weekdays is null
                    || weekdaysShort is null
                    || l is null
                    || ll is null)
                {
                    continue;
                }

                string lll = Format(rootElement, "LLL") ?? ll + " HH:mm";
                string llll = Format(rootElement, "LLLL") ?? "dddd, " + ll + " HH:mm";
                DateLocales.RegisterPackLocale(
                    name,
                    new DateLocale(
                        months,
                        monthsShort,
                        weekdays,
                        weekdaysShort,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["L"] = l,
                            ["LL"] = ll,
                            ["LLL"] = lll,
                            ["LLLL"] = llll,
                        },
                        Strings(rootElement, "monthsInDate", 12)));
            }
        }
    }

    private static IReadOnlyList<string>? Strings(JsonElement rootElement, string key, int length)
    {
        if (!rootElement.TryGetProperty(key, out JsonElement value)
            || value.ValueKind != JsonValueKind.Array
            || value.GetArrayLength() != length)
        {
            return null;
        }

        var outp = new List<string>(length);
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            outp.Add(item.GetString() ?? "");
        }

        return outp;
    }

    private static string? Format(JsonElement rootElement, string key)
    {
        return rootElement.TryGetProperty("formats", out JsonElement formats)
                && formats.ValueKind == JsonValueKind.Object
                && formats.TryGetProperty(key, out JsonElement value)
                && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    /// <summary>
    /// The pack folder is a pack SOURCE, not a <c>src=</c> data root.
    ///
    /// Registered as both, a <c>src="x.txt"</c> that the config's own folder does not hold went
    /// looking inside <c>data/packs</c> — so a mistyped path could quietly find a pack file, and
    /// the refusal that names what it searched listed a folder the reference never looks in.
    /// Packs are addressed by <c>template value=</c>; <c>src=</c> is a file path.
    /// </summary>
    public DataPacks(string root)
        : this(new DirectorySource(root), Array.Empty<string>())
    {
    }

    /// <summary>
    /// The packs found without being told where they are.
    /// </summary>
    /// <remarks>
    /// The same three questions, in the same order, in all five implementations:
    /// <c>TDCV2_PACKS</c> when it names a folder, then the source checkout this build came from
    /// (see <see cref="SourceCheckoutPacks"/>), then the starter set shipped inside the package.
    /// </remarks>
    public static DataPacks Discover()
    {
        string? fromEnv = Environment.GetEnvironmentVariable("TDCV2_PACKS");
        if (!string.IsNullOrWhiteSpace(fromEnv) && Directory.Exists(fromEnv))
        {
            return new DataPacks(fromEnv);
        }

        string? checkout = SourceCheckoutPacks(AppContext.BaseDirectory);
        if (checkout is not null)
        {
            return new DataPacks(checkout);
        }

        string beside = Path.Combine(AppContext.BaseDirectory, "packs");
        if (Directory.Exists(beside))
        {
            return new DataPacks(beside);
        }

        // The starter set compiled into this assembly, which is what a package installed from
        // NuGet has: there is nothing above ~/.nuget/packages to walk up to, and without this
        // every type="template" answered "no data packs found".
        if (!EmbeddedSource.IsEmpty)
        {
            return new DataPacks(new EmbeddedSource());
        }

        throw new DirectoryNotFoundException(
            "no data packs found; set TDCV2_PACKS to a pack folder");
    }

    /// <summary>
    /// <c>&lt;repo&gt;/data/packs</c>, if this code is running out of a TDC source checkout.
    /// </summary>
    /// <remarks>
    /// In a checkout that folder is the copy every implementation reads and the one a contributor
    /// edits, so finding it is what keeps all five seeing the same data rather than five copies
    /// free to drift.
    /// <para>
    /// Walking up for a bare <c>data/packs</c> is not enough: the name is ordinary enough that an
    /// unrelated folder above an installed package could answer, and then the same config would
    /// read different data depending on where the user happened to install it. A directory only
    /// counts when it ALSO holds <c>fixtures/cross-language</c> — the folder holding the contract
    /// all five implementations are tested against, which exists in this repository and nowhere
    /// else.
    /// </para>
    /// </remarks>
    public static string? SourceCheckoutPacks(string startFrom)
    {
        var dir = new DirectoryInfo(startFrom);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "fixtures", "cross-language")))
            {
                string candidate = Path.Combine(dir.FullName, "data", "packs");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            dir = dir.Parent;
        }

        return null;
    }

    /// <summary>
    /// The discovered packs plus whatever <c>tdcv2.config.json</c> adds, searched from here upward.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A pack downloaded into a project belongs to the project, not to whichever runtime happens to
    /// read it. Honouring the same config file the command-line tool writes is what keeps a config
    /// that uses a downloaded pack working in every implementation rather than only in the one that
    /// fetched it.
    /// </para>
    /// <para>
    /// <paramref name="extraRoots"/> are named at the call site — the command line's
    /// <c>--data-path</c> — and go on last, so they shadow both the config's roots and the
    /// discovered packs. Something typed for this one run should beat something written down for
    /// every run.
    /// </para>
    /// <para>
    /// The pack STORE is deliberately not a scan root. Bundles land in <c>&lt;store&gt;/&lt;id&gt;/</c>
    /// and each registers its own <c>packs</c> folder in <c>dataPaths</c>; scanning the store as
    /// well would make every installed bundle's id look like a top-level namespace, so
    /// <c>france.docs.nir</c> would be looked up as <c>france/docs/nir.txt</c> instead of
    /// <c>countries/france/docs/nir.txt</c> and a country pack would stop resolving the moment it
    /// was installed.
    /// </para>
    /// </remarks>
    public static DataPacks ForProject(string? searchFrom, IReadOnlyList<string>? extraRoots = null)
    {
        DataPacks discovered = Discover();
        ProjectConfig.Resolved config = ProjectConfig.Load(searchFrom);

        var layers = new List<IPackSource> { discovered.Source };
        var roots = new List<string>(discovered.DataRoots);
        foreach (string dir in config.DataPaths.Concat(extraRoots ?? Array.Empty<string>()))
        {
            if (Directory.Exists(dir))
            {
                layers.Add(new DirectorySource(dir));
            }

            roots.Add(dir);
        }

        return layers.Count == 1
            ? new DataPacks(discovered.Source, roots)
            : new DataPacks(new LayeredSource(layers), roots);
    }

    /// <summary>The base language of a regional variant — <c>en-gb</c> to <c>en</c>.</summary>
    /// <remarks>
    /// One step, deliberately. A variant defers to the language it is a variant OF and to nothing
    /// else; falling all the way back to English would hand a reader silently correct-looking
    /// output in the wrong language, which is the failure this project exists to prevent.
    /// </remarks>
    public static string? BaseLocale(string? locale)
    {
        if (locale is null)
        {
            return null;
        }

        int dash = locale.IndexOf('-');
        return dash > 0 ? locale[..dash] : null;
    }

    /// <summary>
    /// The names a locale is looked up by, in order: as written, in lower case, its base language.
    /// </summary>
    /// <remarks>
    /// A language tag means the same in any case. The standard writes <c>zh-CN</c> and the pack is
    /// called <c>zh-cn</c>; taken letter for letter, the standard spelling of Simplified Chinese
    /// missed its own pack and stepped down to <c>zh</c>, which is Traditional.
    /// </remarks>
    public static IReadOnlyList<string> LocaleSteps(string? locale)
    {
        string? lower = locale?.ToLowerInvariant();
        return new[] { locale, lower, BaseLocale(lower) }.OfType<string>().Distinct().ToList();
    }

    /// <summary>
    /// The address a path is found at, asked in a locale.
    /// </summary>
    /// <remarks>
    /// If the first segment names a locale, a reserved root, or a namespace some folder opens, the
    /// path is already whole. Otherwise the locale goes in front, so <c>person.lastName</c> under
    /// <c>ru</c> is a Russian surname. A regional variant answers for itself where it ships
    /// something and defers to its base language everywhere else, one step and never a chain:
    /// <c>zh-tw</c> does not walk on to <c>zh-cn</c> and hand Traditional readers Simplified data.
    /// </remarks>
    internal string Resolve(string dottedPath, string? locale)
    {
        string request = dottedPath + "|" + locale;
        if (_resolved.TryGetValue(request, out string? known))
        {
            return known;
        }

        string head = dottedPath.Split('.', 2)[0];
        string address = dottedPath;
        if (!Locales.Opens(head) && !_layers.Any(layer => layer.Opens(head)))
        {
            address = LocaleSteps(locale).Select(step => step + "." + dottedPath).FirstOrDefault(Has)
                ?? locale + "." + dottedPath;
        }

        return _resolved[request] = address;
    }

    /// <summary>Does any file answer to this whole address, usable or not?</summary>
    private bool Has(string address) => _layers.Any(layer => layer.Find(address) is not null);

    /// <summary>What stands at a whole address, or <c>null</c>. A later folder shadows an earlier one.</summary>
    internal Entry? Find(string address) => _entries.GetOrAdd(address, wanted =>
    {
        for (int i = _layers.Count - 1; i >= 0; i--)
        {
            if (_layers[i].Find(wanted) is { } placed)
            {
                return PackEntryReader.Read(_layers[i], wanted, placed);
            }
        }

        return null;
    });

    /// <summary>Whether any file answers this path, usable or not.</summary>
    /// <remarks>
    /// A file that is there and broken is a complaint about the file, never about the address, so
    /// it counts as found: see <see cref="Fault"/>.
    /// </remarks>
    public bool Exists(string dottedPath, string? locale) =>
        Find(Resolve(dottedPath, locale)) is not null;

    /// <summary>
    /// Why the pack a path leads to cannot be used, or <c>null</c>: its own file is broken, or it
    /// draws from a pack that is broken, absent, or itself.
    /// </summary>
    /// <param name="runLocale">
    /// The locale of the run. A <c>local=</c> on the calling <c>&lt;gen&gt;</c> picks the pack and
    /// is not handed on to what the pack's body draws.
    /// </param>
    internal string? Fault(string dottedPath, string? locale, string? runLocale) =>
        _reach.Fault(Resolve(dottedPath, locale), runLocale);

    /// <summary>
    /// Whether a path leads to a generator whose value is only right across a whole column.
    /// </summary>
    /// <remarks>See <see cref="PackReach.NeedsWholeColumn"/>. A plain list answers no.</remarks>
    internal bool NeedsWholeColumn(string dottedPath, string? locale, string? runLocale) =>
        _reach.NeedsWholeColumn(Resolve(dottedPath, locale), runLocale);

    /// <summary>
    /// Whether a path leads to a generator that reaches a weighted choice in an advanced_regex.
    /// </summary>
    internal bool HasWeightedChoice(string dottedPath, string? locale, string? runLocale) =>
        _reach.HasWeightedChoice(Resolve(dottedPath, locale), runLocale);

    /// <summary>
    /// Whether a pack generator both keeps a share over the whole column and rejects values with a
    /// <c>&lt;valid&gt;</c> of its own.
    /// </summary>
    /// <remarks>
    /// An address with no pack behind it — a synthetic one, or one that does not resolve — is
    /// neither: the validator speaks about the second.
    /// </remarks>
    internal bool RejectsAndApportions(string dottedPath, string? locale, string? runLocale) =>
        NeedsWholeColumn(dottedPath, locale, runLocale)
        && Find(Resolve(dottedPath, locale))?.Body?.Validate is not null;

    /// <summary>
    /// Resolve a dotted path against a locale and load it.
    /// </summary>
    public Entry Load(string dottedPath, string? locale)
    {
        string address = Resolve(dottedPath, locale);
        Entry entry = Find(address)
            ?? throw new ArgumentException(
                $"unknown template path \"{dottedPath}\" "
                    + $"(looked for {address.Replace('.', '/')}.txt in {Source})");
        return entry.Unusable is null ? entry : throw new EmptyPackException(entry.Unusable);
    }

    /// <summary>
    /// The parameters a pack accepts, in the order it declares them, or <c>null</c> when nothing is
    /// known about the path.
    /// </summary>
    /// <remarks>
    /// A pack's parameters ARE the names its body declares: writing <c>domain="example.test"</c> on
    /// the calling <c>&lt;gen&gt;</c> replaces the sequence called <c>domain</c> with that constant.
    /// A single-<c>&lt;gen&gt;</c> pack declares none, and a plain list of values is not a generator
    /// at all — passing anything to either is always a no-op, so both return an empty list.
    /// </remarks>
    public IReadOnlyList<string>? ParameterNames(string dottedPath, string? locale) =>
        Find(Resolve(dottedPath, locale)) is { Unusable: null } entry
            ? (entry.Body?.Sequences ?? Array.Empty<Model.SequenceSpec>())
                .Select(spec => spec.Name).Distinct().ToList()
            : null;

    /// <summary>
    /// How many characters each parameter's own sequence produces, where that is a FACT.
    /// </summary>
    /// <remarks>
    /// A pinned parameter replaces the pack's own sequence for the run, and the packs that
    /// carry a check digit compute it over a fixed layout — see <see cref="ParamWidth"/> for
    /// what counts as provable.
    /// </remarks>
    public IReadOnlyDictionary<string, int> ParameterWidths(string dottedPath, string? locale) =>
        Find(Resolve(dottedPath, locale)) is { Generator: { } body, Unusable: null }
            ? ParamWidth.ParameterWidths(body)
            : new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>Every address these packs can answer to, in no particular order.</summary>
    /// <remarks>
    /// The quick API needs the whole list rather than a yes-or-no about one address: to say "did
    /// you mean" it has to compare what was typed against all of them.
    /// </remarks>
    public IReadOnlyCollection<string> AddressList() => _addresses ??=
        _layers.SelectMany(layer => layer.Addresses()).ToHashSet(StringComparer.Ordinal);

    private IReadOnlyCollection<string>? _addresses;

    /// <summary>What is wrong with the folders themselves: a file that lands at no address.</summary>
    /// <remarks>
    /// Said before a run whichever packs it uses, because the author of such a file has no other
    /// way to learn that it was read and dropped.
    /// </remarks>
    public IReadOnlyList<Diagnostic> HeaderWarnings() =>
        _layers.SelectMany(layer => layer.Problems).ToList();
}
