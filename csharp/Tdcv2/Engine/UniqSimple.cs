using System.Numerics;
using System.Text.RegularExpressions;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Packs;

namespace Tdcv2.Engine;

/// <summary>
/// <c>uniq="true"</c> on a SIMPLE sequence: every row gets a different value.
/// </summary>
/// <remarks>
/// <para>
/// A compound's uniq rearranges what was already drawn — it can keep the per-value proportions
/// because a tuple has room to vary. A single column has no such room: proportions and uniqueness
/// contradict each other the moment any value's share exceeds one row. So here uniq changes the
/// DRAW itself: values are sampled WITHOUT REPLACEMENT. A weighted pool keeps its meaning —
/// frequent values are more likely to make the cut — but nothing appears twice.
/// </para>
/// <para>
/// Draw budget: exactly one PRNG draw per pick, whatever the pool. The reference is
/// <c>typescript/src/sequence/uniq-simple.ts</c>; the numbers here must match it byte for byte.
/// </para>
/// </remarks>
internal static class UniqSimple
{
    private static readonly Regex IntRange = new(@"^\s*(-?[0-9]+)\s*\.\.\s*(-?[0-9]+)\s*$");

    /// <summary>Pairwise-different values, or a refusal that names both numbers.</summary>
    internal static IReadOnlyList<string> Build(
        string name,
        Gen gen,
        int count,
        Prng.Sfc32 prng,
        DataPacks packs,
        string? locale,
        string? baseDir,
        int regexMaxLength,
        PerRow.Stream? stream = null)
    {
        if (gen.Type == "number")
        {
            return UniqueNumbers(name, gen, count, prng);
        }

        if (gen.Type == "regex")
        {
            return UniqueRegex(name, gen, count, prng, regexMaxLength);
        }

        if (gen.Type == "advanced_regex")
        {
            return UniqueAdvancedRegex(name, gen, count, prng, regexMaxLength, stream);
        }

        (List<string> values, List<double> weights) = PoolOf(name, gen, packs, locale, baseDir);
        if (values.Count < count)
        {
            throw new InvalidOperationException(
                $"uniq: sequence \"{name}\" cannot produce {count} unique values — its source "
                + $"holds only {values.Count} distinct values. Add more values, or lower the "
                + "count.");
        }

        return SampleWithoutReplacement(values, weights, count, prng);
    }

    /// <summary>One draw per pick: a point in the remaining total weight, walked in order.</summary>
    private static List<string> SampleWithoutReplacement(
        List<string> values, List<double> weights, int count, Prng.Sfc32 prng)
    {
        double total = 0.0;
        foreach (double w in weights)
        {
            total += w;
        }

        var taken = new bool[weights.Count];
        var outValues = new List<string>(count);
        for (int k = 0; k < count; k++)
        {
            double target = prng.Next() * total;
            double acc = 0.0;
            int picked = -1;
            for (int i = 0; i < weights.Count; i++)
            {
                if (taken[i])
                {
                    continue;
                }
                acc += weights[i];
                if (target < acc)
                {
                    picked = i;
                    break;
                }
            }

            // Floating summation can leave the target a hair past the last value's edge; the
            // last remaining value is the only honest answer then.
            if (picked < 0)
            {
                for (int i = weights.Count - 1; i >= 0; i--)
                {
                    if (!taken[i])
                    {
                        picked = i;
                        break;
                    }
                }
            }

            if (picked < 0)
            {
                break;
            }
            taken[picked] = true;
            total -= weights[picked];
            outValues.Add(values[picked]);
        }

        return outValues;
    }

    /// <summary>Unique integers from a plain a..b range: draw normally, redraw on a repeat.</summary>
    private static List<string> UniqueNumbers(string name, Gen gen, int count, Prng.Sfc32 prng)
    {
        (long lo, long hi)? bounds = PlainIntRange(gen);
        if (bounds is null)
        {
            throw new InvalidOperationException(
                $"uniq: sequence \"{name}\" — {UnsupportedReason(gen)}");
        }

        (long lo, long hi) = bounds.Value;
        BigInteger size = (BigInteger)hi - lo + 1;
        if (size < count)
        {
            throw new InvalidOperationException(
                $"uniq: sequence \"{name}\" cannot produce {count} unique values — the range "
                + $"{lo}..{hi} holds only {size} integers. Widen the range, or lower the count.");
        }

        var seen = new HashSet<long>();
        var outValues = new List<string>(count);
        while (outValues.Count < count)
        {
            long n = (long)(lo + Prng.Offsets.Draw(prng, size));
            if (!seen.Add(n))
            {
                continue;
            }
            outValues.Add(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return outValues;
    }

    /// <summary>
    /// Unique strings from a <c>type="regex"</c> pattern: redraw on a repeat, as the range above
    /// does.
    /// </summary>
    /// <remarks>
    /// What uniqueness needs from a source is its size, so a count it cannot meet is refused
    /// before drawing — and a finite pattern knows its size (<see cref="RegexGen.SpaceSize"/>).
    /// Each value is one walk of the pattern from the unique stream, a repeat costs one more walk,
    /// and a run of repeats longer than <see cref="StallLimit"/> is refused rather than looped on.
    /// </remarks>
    private static List<string> UniqueRegex(
        string name, Gen gen, int count, Prng.Sfc32 prng, int regexMaxLength)
    {
        string pattern = gen.Attrs.GetValueOrDefault("value", "");
        long space = RegexGen.SpaceSize(pattern, RegexGen.LimitOf(gen.Attrs, regexMaxLength));
        if (space < count)
        {
            throw new InvalidOperationException(
                $"uniq: sequence \"{name}\" cannot produce {count} unique values — the pattern "
                + $"\"{pattern}\" makes at most {space} different strings. Widen the pattern, or "
                + "lower the count.");
        }

        Func<Prng.Sfc32, string> draw = RegexGen.Drawer(gen.Attrs, regexMaxLength);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>(count);
        long repeats = 0;
        while (output.Count < count)
        {
            string value = draw(prng);
            if (!seen.Add(value))
            {
                repeats += 1;
                if (repeats > StallLimit(space, output.Count))
                {
                    throw new InvalidOperationException(
                        $"uniq: sequence \"{name}\" — after {output.Count} unique values the pattern "
                        + $"\"{pattern}\" produced only ones already drawn, {repeats} in a row. Its "
                        + $"space of at most {space} strings is nearly used up, or fewer of them "
                        + "differ than its shape suggests. Widen the pattern, or lower the count.");
                }

                continue;
            }

            repeats = 0;
            output.Add(value);
        }

        return output;
    }

    /// <summary>
    /// Unique strings from an <c>advanced_regex</c> pattern, with every weighted share kept exact.
    /// </summary>
    /// <remarks>
    /// The column is dealt as it would be without <c>uniq</c>; a value that repeats is redrawn
    /// along the branches its row was dealt. Three refusals, in the order a reader meets them: the
    /// whole pattern too small, one share too small (named by its percentage, before any redraw,
    /// wherever the shares can be counted apart), and a run of repeats too long. See the
    /// TypeScript reference, <c>uniqueAdvancedRegexValues</c>, for the why.
    /// </remarks>
    private static List<string> UniqueAdvancedRegex(
        string name, Gen gen, int count, Prng.Sfc32 prng, int regexMaxLength, PerRow.Stream? stream)
    {
        string pattern = gen.Attrs.GetValueOrDefault("value", "");
        // Dealt exactly as the plain column would be — row by row off the column's own streams,
        // with a deck per weighted choice — so the plan starts from the values `uniq` would
        // otherwise have written.
        AdvancedRegexGen.Planned column = AdvancedRegexGen.Plan(
            gen.Attrs, count, regexMaxLength, prng, stream?.Seed, stream?.Id,
            stream is null ? null : stream.RowAt);
        if (column.TotalSpace < count)
        {
            throw new InvalidOperationException(
                $"uniq: sequence \"{name}\" cannot produce {count} unique values — the pattern "
                + $"\"{pattern}\" makes at most {column.TotalSpace} different strings. Widen the "
                + "pattern, or lower the count.");
        }

        // Rows per share, in the order the shares first appear in the column.
        var order = new List<string>();
        var rowsIn = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string key in column.PathKeys)
        {
            if (!rowsIn.ContainsKey(key))
            {
                order.Add(key);
                rowsIn[key] = 0;
            }

            rowsIn[key] += 1;
        }

        foreach (string key in order)
        {
            long? space = column.PathSpace(key);
            string path = column.DescribePath(key);
            if (space is not null && path.Length > 0 && space < rowsIn[key])
            {
                throw new InvalidOperationException(
                    $"uniq: sequence \"{name}\" — the {path} share of the pattern \"{pattern}\" is "
                    + $"{rowsIn[key]} rows, and it can make at most {space} different strings. Give "
                    + "that branch a smaller share, widen it, or lower the count.");
            }
        }

        List<string> values = column.Values;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var takenIn = new Dictionary<string, long>(StringComparer.Ordinal);
        var redo = new List<int>();
        for (int row = 0; row < values.Count; row++)
        {
            if (!seen.Add(values[row]))
            {
                redo.Add(row);
                continue;
            }

            string key = column.PathKeys[row];
            takenIn[key] = takenIn.GetValueOrDefault(key) + 1;
        }

        foreach (int row in redo)
        {
            string key = column.PathKeys[row];
            long space = column.PathSpace(key) ?? column.TotalSpace;
            string path = column.DescribePath(key);
            long repeats = 0;
            while (true)
            {
                string? candidate = column.Redraw(row, prng);
                if (candidate is not null && seen.Add(candidate))
                {
                    values[row] = candidate;
                    takenIn[key] = takenIn.GetValueOrDefault(key) + 1;
                    break;
                }

                repeats += 1;
                if (repeats > StallLimit(space, takenIn.GetValueOrDefault(key)))
                {
                    string whose = path.Length == 0 ? "the pattern" : $"the {path} share of the pattern";
                    throw new InvalidOperationException(
                        $"uniq: sequence \"{name}\" — after {seen.Count} unique values {whose} "
                        + $"\"{pattern}\" produced only ones already drawn, {repeats} in a row. Its "
                        + $"space of at most {space} strings is nearly used up, or fewer of them "
                        + "differ than its shape suggests. Widen the pattern, or lower the count.");
                }
            }
        }

        return values;
    }

    /// <summary>
    /// Repeats in a row tolerated: at least 100 000, and twenty times the wait for a fresh value.
    /// Integer ceiling division, so five languages stop on the same draw.
    /// </summary>
    internal static long StallLimit(long space, long produced)
    {
        long remaining = Math.Max(1, space - produced);
        long wait = (space + remaining - 1) / remaining;
        return Math.Max(100_000L, 20 * wait);
    }

    /// <summary>
    /// Why this gen cannot take the without-replacement path, or <c>null</c> when it can.
    /// </summary>
    /// <remarks>
    /// The validator asks this before the run and the run refuses on the same answer, so
    /// <c>check</c> and a run cannot disagree about which draws can be unique. A template is
    /// judged later, by its pack: whether the address names a list is a question for the
    /// registry.
    /// </remarks>
    internal static string? Unsupported(Gen gen)
    {
        bool supported = gen.Type switch
        {
            "increment" or "decrement" or "regex" or "advanced_regex" or "template" => true,
            "number" => PlainIntRange(gen) is not null,
            "text" => (gen.Attr("percent") ?? "").Trim().Length == 0,
            "file" => (gen.Attr("row") ?? "").Trim().Length == 0,
            _ => false,
        };
        return supported ? null : UnsupportedReason(gen);
    }

    /// <summary>A builtin template that computes a date rather than listing values.</summary>
    internal static bool IsGeneratorTemplate(string path) => path is "person.b_day" or "date.range";

    /// <summary>Why this gen cannot take the without-replacement path, for the refusal.</summary>
    private static string UnsupportedReason(Gen gen) =>
        gen.Type == "number"
            ? "its values are not a plain integer range — uniq supports value=\"a..b\" without "
              + "decimals=, distribution=, include=, exclude= or first_zero="
            : $"its values cannot be enumerated (type=\"{gen.Type}\") — uniq on a simple "
              + "sequence supports text lists, template packs, file columns, plain integer ranges, "
              + "regex and advanced_regex patterns";

    private static (long, long)? PlainIntRange(Gen gen)
    {
        foreach (string blocked in new[] { "distribution", "decimals", "include", "exclude", "first_zero" })
        {
            if (!string.IsNullOrWhiteSpace(gen.Attr(blocked)))
            {
                return null;
            }
        }

        Match m = IntRange.Match(gen.Attr("value") ?? "");
        if (!m.Success)
        {
            return null;
        }

        // A bound outside 64 bits is the validator's to report.
        return Whole(m.Groups[1].Value) is long lo && Whole(m.Groups[2].Value) is long hi && lo <= hi
            ? (lo, hi)
            : null;

        static long? Whole(string text) =>
            long.TryParse(
                text, System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out long value)
                ? value
                : null;
    }

    /// <summary>The distinct values a gen can produce, with weights; duplicate strings merge.</summary>
    private static (List<string>, List<double>) PoolOf(
        string name, Gen gen, DataPacks packs, string? locale, string? baseDir)
    {
        if (gen.Type == "text" && string.IsNullOrWhiteSpace(gen.Attr("percent")))
        {
            return MergeDuplicates(MemoryEngine.SplitText(gen.Attr("value") ?? "").ToList(), null);
        }

        if (gen.Type == "template")
        {
            string path = gen.Attr("value") ?? "";
            if (IsGeneratorTemplate(path))
            {
                throw NotAList(name, path);
            }
            // `local=` on the <gen> picks the pack here too — a unique draw over a German
            // surname list must enumerate the German file, not the English one.
            string? packLocal = gen.Attr("local");
            DataPacks.Entry entry =
                packs.Load(path, string.IsNullOrWhiteSpace(packLocal) ? locale : packLocal);
            if (entry.IsGenerator || entry.Values.Count == 0)
            {
                throw NotAList(name, path);
            }
            List<double>? weights = entry.Weighted ? entry.Percents!.ToList() : null;
            return MergeDuplicates(entry.Values.ToList(), weights);
        }

        if (gen.Type == "file" && string.IsNullOrWhiteSpace(gen.Attr("row")))
        {
            FileGen.Weighted? weighted = FileGen.LoadWeighted(gen.Attrs, baseDir, packs.DataRoots);
            if (weighted is not null)
            {
                return MergeDuplicates(weighted.Values.ToList(), weighted.Percents.ToList());
            }
            return MergeDuplicates(
                FileGen.Load(gen.Attrs, baseDir, packs.DataRoots).ToList(), null);
        }

        throw new InvalidOperationException(
            $"uniq: sequence \"{name}\" — {UnsupportedReason(gen)}");
    }

    private static InvalidOperationException NotAList(string name, string path) =>
        new(
            $"uniq: sequence \"{name}\" — template \"{path}\" does not resolve to a value "
            + "list, so its values cannot be enumerated for a unique draw");

    /// <summary>Merge duplicate strings, summing weights (missing weights count as 1).</summary>
    private static (List<string>, List<double>) MergeDuplicates(
        List<string> values, List<double>? weights)
    {
        var index = new Dictionary<string, int>();
        var outValues = new List<string>();
        var outWeights = new List<double>();
        for (int i = 0; i < values.Count; i++)
        {
            string value = values[i];
            double weight = weights?[i] ?? 1.0;
            if (index.TryGetValue(value, out int at))
            {
                outWeights[at] += weight;
            }
            else
            {
                index[value] = outValues.Count;
                outValues.Add(value);
                outWeights.Add(weight);
            }
        }

        return (outValues, outWeights);
    }
}
