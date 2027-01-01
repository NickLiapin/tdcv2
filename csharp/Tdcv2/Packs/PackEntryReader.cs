using Tdcv2.Format;
using Tdcv2.Generators;

namespace Tdcv2.Packs;

/// <summary>
/// Makes what a run draws from out of one pack file: a list, a weighted list, or a generator.
/// </summary>
/// <remarks>
/// Whatever is wrong with the file goes on the entry, as the sentence the config that asks for the
/// address is told, in the words the reference uses.
/// </remarks>
internal static class PackEntryReader
{
    internal static DataPacks.Entry Read(PackLayer layer, string address, PackLayer.Placed placed)
    {
        if (placed.Unusable is not null)
        {
            return DataPacks.Entry.Broken(address, placed.Unusable);
        }

        string file = layer.Locate(placed.File);
        PackFile read;
        if (placed.Read is not null)
        {
            read = placed.Read;
        }
        else
        {
            try
            {
                read = PackFile.Parse(layer.Source.ReadBytes(placed.File));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return DataPacks.Entry.Broken(address, $"cannot read data-pack file \"{file}\"");
            }

            // Its address came from its path, unread. A header that names another one would have
            // been obeyed in a folder somebody fills by hand.
            if (read.Key("address") is { } declared && declared != address)
            {
                return DataPacks.Entry.Broken(
                    address,
                    $"data-pack file \"{file}\" is found at \"{address}\" but its header says "
                    + $"\"address: {declared}\" — in an installed pack a file sits where its "
                    + "address says");
            }
        }

        if (HeaderFault.Of(file, read) is { } fault)
        {
            return DataPacks.Entry.Broken(address, fault);
        }

        if (read.Key("generator") is not null)
        {
            return Generator(address, file, read);
        }

        DataPacks.Entry entry = read.Key("file") is { } external
            ? External(address, file, read, external)
            : HeaderFault.WeightedFlag(read.Key("weighted")) == true
                ? Weighted(address, file, read)
                : new DataPacks.Entry(read.Values, null, null) { Address = address };
        return entry.Unusable is null && entry.Values.Count == 0
            ? DataPacks.Entry.Broken(address, $"data-pack address \"{address}\" ({file}) has no values")
            : entry;
    }

    private static DataPacks.Entry Generator(string address, string file, PackFile read)
    {
        string body = string.Join("\n", read.Values).Trimmed();
        if (body.Length == 0)
        {
            return DataPacks.Entry.Broken(
                address, $"generator \"{address}\" ({file}) has an empty body");
        }

        (PackBody? compiled, string? error) = PackBody.Read(body, read.Key("inject"));
        return compiled is null
            ? DataPacks.Entry.Broken(address, $"generator \"{address}\" ({file}): {error}")
            : new DataPacks.Entry(Array.Empty<string>(), null, body)
            {
                Address = address,
                Body = compiled,
                File = file,
            };
    }

    /// <summary>
    /// <c>file:</c> — the values stand in a file of their own beside the pack, a list or one column
    /// of a table, with <c>weight:</c> naming the column of counts.
    /// </summary>
    private static DataPacks.Entry External(string address, string file, PackFile read, string external)
    {
        string path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file) ?? "", external));
        var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string key in new[] { "column", "header", "delimiter" })
        {
            if (read.Key(key) is { } value)
            {
                attrs[key] = value;
            }
        }

        try
        {
            if (Whitespace.IsBlank(read.Key("weight")))
            {
                return new DataPacks.Entry(FileGen.ValuesOf(path, attrs), null, null)
                {
                    Address = address,
                };
            }

            attrs["weight"] = read.Key("weight")!.Trimmed();
            FileGen.Weighted weighted = FileGen.WeightedValuesOf(path, attrs);
            return new DataPacks.Entry(weighted.Values, weighted.Percents, null, weighted.Weights)
            {
                Address = address,
            };
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // What the reader itself says is worth passing on. What the operating system says is
            // worded by the platform, and adds nothing to "unreadable".
            string said = e is ArgumentException ? $": {e.Message}" : "";
            return DataPacks.Entry.Broken(
                address,
                $"data-pack file \"{file}\" references unreadable data file \"{path}\"{said}");
        }
    }

    /// <summary>
    /// <c>weighted: true</c> — each line is a value, a delimiter and a count.
    /// </summary>
    /// <remarks>
    /// Cut at the LAST delimiter, so a value may hold one. An empty count is refused and not taken
    /// for a zero, which would delete the value without a word; a written 0 means "never drawn",
    /// and census files are full of them.
    /// </remarks>
    private static DataPacks.Entry Weighted(string address, string file, PackFile read)
    {
        DataPacks.Entry Broken(string sentence) =>
            DataPacks.Entry.Broken(address, $"weighted pack \"{address}\" ({file}){sentence}");

        char delimiter;
        try
        {
            delimiter = FileGen.ParseDelimiter(read.Key("delimiter"));
        }
        catch (ArgumentException)
        {
            return Broken(
                $": delimiter \"{read.Key("delimiter")}\" must be one character or an alias "
                + "(comma, semicolon, tab, pipe)");
        }

        string shown = delimiter == '\t' ? "tab" : delimiter.ToString();
        var values = new List<string>(read.Values.Count);
        var counts = new List<double>(read.Values.Count);
        double total = 0;
        foreach (string line in read.Values)
        {
            int cut = line.LastIndexOf(delimiter);
            if (cut < 0)
            {
                return Broken(
                    $": line \"{line}\" has no \"{shown}count\" — each line of a weighted pack is "
                    + $"\"value{shown}count\"");
            }

            string value = line[..cut].Trimmed();
            string raw = line[(cut + 1)..].Trimmed();
            if (value.Length == 0)
            {
                continue;
            }

            if (raw.Length == 0)
            {
                return Broken(
                    $": value \"{value}\" has an empty count — write 0 to exclude it, or give a number");
            }

            double weight = Stats.Numbers.Plain(raw);
            if (!double.IsFinite(weight) || weight < 0)
            {
                return Broken($": count \"{raw}\" for \"{value}\" is not a non-negative number");
            }

            if (weight == 0)
            {
                continue;
            }

            values.Add(value);
            counts.Add(weight);
            total += weight;
        }

        // Written exactly as the reference computes it: another order of these operations changes
        // the last bits of the double, which moves a bound a weighted pick compares against. The
        // counts as written are the deck's weights, one array for the life of the entry, so the
        // deck's shape is worked out once.
        return values.Count == 0
            ? Broken(" has no values with a positive count")
            : new DataPacks.Entry(
                values, counts.Select(c => c / total * 100).ToArray(), null,
                Distribution.Deck.DecimalWeights(counts))
            {
                Address = address,
            };
    }
}
