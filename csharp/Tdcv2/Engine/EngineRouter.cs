using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Packs;

namespace Tdcv2.Engine;

/// <summary>
/// Which engine a config gets.
/// </summary>
/// <remarks>
/// <para>
/// The engines are not interchangeable. They draw in different orders, so the same seed lands on
/// different values — that is documented behaviour, not a defect. Which means routing is part of
/// the contract: rendering a config on engine 1 when the reference would have used engine 2
/// produces output that is wrong in every row while looking perfectly plausible.
/// </para>
/// <para>
/// A config does not name an engine — it states a constraint, and the router picks the fastest
/// engine that can honour it. <c>mode="memory"</c> means the whole run may be held at once;
/// <c>mode="disk"</c> means it may not. Naming an engine outright with <c>engine="1|2|3"</c> skips
/// all of this, which is what makes it useful for a benchmark and a poor default for everything
/// else.
/// </para>
/// <para>
/// The interesting decisions are the ones that route a disk-mode config back to memory. Each marks
/// something whose answer depends on the whole column — an interpolated pack address, a pack that
/// keeps a share and rejects values, a weighted draw of a linked row. Answered a row at a time they do not
/// fail; they quietly produce data that is wrong in a way nobody notices, which is the worst outcome
/// available and the reason these checks exist.
/// </para>
/// </remarks>
public static class EngineRouter
{
    public static int Resolve(Config config) => Resolve(config, null);

    /// <summary>Whether the config named an engine outright instead of describing its constraint.</summary>
    /// <remarks>
    /// <para>
    /// The distinction decides what happens when the streaming engine meets a config it cannot
    /// answer a row at a time. Named outright — <c>engine="2"</c>, <c>--engine 2</c>, or the older
    /// <c>mode="stream"</c> — the refusal IS the answer: running the config somewhere else would
    /// hide exactly what its author asked to be told, which is what forcing an engine is for.
    /// </para>
    /// <para>
    /// Described as a constraint — <c>mode="disk"</c>, or nothing at all — the router chose, so the
    /// router may choose again. Correct data then matters more than the memory profile.
    /// </para>
    /// </remarks>
    public static bool Forced(Config config) =>
        TrimToNull(config.Engine) is not null || TrimToNull(config.Mode) == "stream";

    /// <summary>The engine a config runs on: 1 in memory, 2 streaming, 3 exact on disk.</summary>
    public static int Resolve(Config config, DataPacks? packs) => Explain(config, packs).Engine;

    /// <summary>How each engine is named next to its number.</summary>
    public static string Label(int engine) => engine switch
    {
        1 => "in memory",
        2 => "streaming",
        _ => "exact, on disk",
    };

    /// <summary>The engine a run uses, and why — what <c>check</c> prints.</summary>
    /// <param name="Engine">1 in memory, 2 streaming, 3 exact on disk.</param>
    /// <param name="Why">The reason, in words.</param>
    /// <param name="Downgraded">Engine 3 was asked for and engine 1 runs the config instead.</param>
    public sealed record Choice(int Engine, string Why, bool Downgraded = false)
    {
        /// <summary>One line for <c>check</c>: the engine, its name, and the reason.</summary>
        public string Describe()
        {
            string named = $"engine {Engine} ({Label(Engine)})";
            return Downgraded ? $"runs on {named}, not engine 3: {Why}" : $"runs on {named}: {Why}";
        }
    }

    /// <summary>The engine a config runs on, and the reason in words.</summary>
    /// <remarks>
    /// Engine 3 asked for by name runs a config the disk route sends to engine 1 on engine 1, and
    /// says so. It always did that, silently, at the last moment — the lazy build refused and the
    /// in-memory engine took over — which left nothing for <c>check</c> to report and, past the
    /// row count where a run splits itself into threads, handed each worker a refusal it could not
    /// take over from: this implementation exited 1 there. Deciding it here, before the run, is
    /// the same answer every implementation gives.
    /// </remarks>
    public static Choice Explain(Config config, DataPacks? packs)
    {
        string? forced = TrimToNull(config.Engine);
        // engine= wins over mode= — except when the two contradict each other. mode="sequential"
        // is not a preference about speed, it is a promise that row N is computed after row N-1,
        // which only engine 1 keeps. Letting engine="2" quietly override it produced the worst
        // possible message: a run failing with "add mode=sequential" against a config that
        // already said it. Naming both attributes is the whole fix.
        if (config.InOrder && forced is not null && forced != "1")
        {
            throw new ArgumentException(
                $"engine=\"{forced}\" contradicts mode=\"sequential\": rows must be computed in "
                + "order, and only engine 1 does that. Drop one of the two.");
        }

        if (forced is not null)
        {
            if (forced != "1" && forced != "2" && forced != "3")
            {
                throw new ArgumentException(
                    $"invalid engine \"{forced}\" — expected \"1\" (in-memory), \"2\" (streaming), "
                    + "or \"3\" (exact-on-disk)");
            }

            if (forced == "3")
            {
                Choice disk = DiskRoute(config, packs);
                if (disk.Engine == 1)
                {
                    return disk with { Downgraded = true };
                }
            }

            return new Choice(
                int.Parse(forced, System.Globalization.CultureInfo.InvariantCulture),
                $"engine=\"{forced}\" on <env>");
        }

        string? mode = TrimToNull(config.Mode);
        if (mode == "memory")
        {
            return new Choice(1, "mode=\"memory\" on <env>");
        }

        // "stream" is the old name for asking for Engine 2 outright, from before mode described
        // the constraint rather than the engine. Kept working; the router is not consulted.
        if (mode == "stream")
        {
            return new Choice(2, "mode=\"stream\" on <env>");
        }

        // "sequential" computes rows strictly in order, which is what prev() needs and what the
        // streaming engines cannot promise: engine 2 resolves ANY row in O(1) without touching
        // the one before it, and that is its whole design. So the mode forces engine 1, which
        // materialises in order. The cost is engine 1's — the run is held in memory — and it is
        // paid only by a config that asked for it.
        if (mode == "sequential")
        {
            return new Choice(1, "mode=\"sequential\" on <env>");
        }

        if (mode is not null && mode != "disk")
        {
            throw new ArgumentException(
                $"invalid mode \"{mode}\" — expected \"memory\", \"disk\" or \"sequential\"");
        }

        return DiskRoute(config, packs);
    }

    /// <summary><c>mode="disk"</c>, the default: the fastest engine the config allows, and why.</summary>
    private static Choice DiskRoute(Config config, DataPacks? packs)
    {
        // No mode at all means disk: a config says how big its run is, not how to hold it, and the
        // engine that can stream is the right default for a generator whose whole point is volume.

        // A compound FIELD whose template address names a field. A whole column of that shape
        // streams — each row resolves its own address and draws keyed by the row — but a field of
        // a compound is built with its record, on the in-memory engine's path.
        string? dynamic = config.Sequences.FirstOrDefault(spec => FieldsOf(spec).Any(
            f => f.Gen is not null
                && f.Gen.Type == "template"
                && IsDynamic(f.Gen.Attr("value") ?? "")))?.Name;
        if (dynamic is not null)
        {
            return new Choice(1, $"\"{dynamic}\" picks its pack per row");
        }

        // weight= with row= draws a linked record to an exact quota, which needs the global total.
        string? weightedRow = GenAnywhere(config, LinksWeightedRow);
        if (weightedRow is not null)
        {
            return new Choice(
                1, $"\"{weightedRow}\" draws a weighted row of a file (weight= with row=)");
        }

        // A pack generator that declares its own shares used to be routed here, and for
        // a real reason: resolved a row at a time the quota was computed over a single
        // row and every row went to the largest share. The streaming builder plans such
        // a body over the COLUMN now, so the reason is gone — and keeping the rule after
        // the refusal went was worse than nothing, because the config still landed on
        // the engine that holds the whole table. Measured on a 5,000,000-row
        // `hu.person.male.fullName` column: the in-memory engine wanted 2 GB and died
        // under a 512 MB cap, while the streaming path finished it inside 512 MB.
        //
        // One shape still belongs here: a body that declares such a share AND carries its own
        // <valid>. It used to be left to the streaming builder's refusal, which came at the first
        // row, after every fallback had been passed: the run stopped on a config the in-memory
        // engine renders.
        string? rejecting = GenAnywhere(config, gen => RejectsAndApportions(gen, config, packs));
        if (rejecting is not null)
        {
            return new Choice(
                1, $"\"{rejecting}\" uses a pack that keeps a share and rejects values (<valid>)");
        }

        // uniq="true" on a drawn value takes WITHOUT REPLACEMENT: the pool and the taken-set span
        // the whole column, which only the in-memory engine holds.
        string? uniq = MemoryUniq(config);
        if (uniq is not null)
        {
            return new Choice(1, uniq);
        }

        string? pooled = PooledUniqGroup(config);
        if (pooled is not null)
        {
            return new Choice(1, pooled);
        }

        // A `type="http"` column streams: the session fetches it batch by batch as the rows are
        // written, so it stays out of this list — the column is never held whole.

        // A column derived from other rows — a running total, a statistic — is refused by name by
        // the streaming builder. Deciding it here keeps that refusal from reaching a parallel
        // worker, which has nothing to fall back to. A date offset and a formula read only their
        // own row, so they stream.
        string? running = GenOwner(config, gen => gen.Type == "running");
        if (running is not null)
        {
            return new Choice(1, $"\"{running}\" adds up the rows before it");
        }

        string? stat = GenOwner(config, gen => gen.Type == "stat");
        if (stat is not null)
        {
            return new Choice(1, $"\"{stat}\" is computed over every row");
        }

        // A weighted choice inside an advanced_regex is a quota over the rows that REACH it, and
        // which rows those are is known only as the pattern is walked. No engine builds that a row
        // at a time. It used to be routed to engine 3, whose lazy build refused it and handed the
        // run to the in-memory engine every time: `check` named an engine that never ran, and under
        // --jobs the refusal reached workers that had nowhere to fall back to (#67).
        string? weightedChoice = GenAnywhere(config, gen => HasWeightedChoice(gen, config, packs));
        if (weightedChoice is not null)
        {
            return new Choice(1, $"\"{weightedChoice}\" has a weighted choice in advanced_regex");
        }

        string? exact = ExactReason(config);
        return exact is not null
            ? new Choice(3, exact)
            : new Choice(2, "every column can be built one row at a time");
    }

    /// <summary>
    /// Whether disk mode needs the exact engine rather than the streaming one.
    /// </summary>
    /// <remarks>
    /// Everything here is a case where a per-row answer and a whole-column answer differ, which is
    /// any uniqueness but a counter's. Exact percentages, switch, distinct and parent-child all stream. A weighted
    /// choice inside a pattern is not here: engine 3 cannot build it lazily either, so the disk
    /// route sends it to engine 1 before this is asked.
    /// </remarks>
    public static bool NeedsExact(Config config) => ExactReason(config) is not null;

    /// <summary>Why disk mode needs the exact engine, in words; null when it does not.</summary>
    private static string? ExactReason(Config config)
    {
        SequenceSpec? uniq = config.Sequences.FirstOrDefault(UniqShape.NeedsColumn);
        if (uniq is not null)
        {
            return $"uniq=\"true\" on \"{uniq.Name}\"";
        }

        // A group REARRANGES the columns it covers — every column keeps its multiset, so every
        // declared share survives — and that cannot be decided a row at a time. The streaming
        // engine could only offer a different answer, and two answers from one seed is the thing
        // this whole design exists to prevent.
        return config.EnvUniqGroups.Count > 0
            ? "a <uniq> group over " + string.Join(", ", config.EnvUniqGroups[0].Select(n => $"\"{n}\""))
            : null;
    }

    /// <summary>
    /// A weighted choice in an advanced_regex, the config's own or one inside a pack it draws.
    /// </summary>
    private static bool HasWeightedChoice(Gen gen, Config config, DataPacks? packs)
    {
        string value = gen.Attr("value") ?? "";
        return gen.Type == "advanced_regex"
            ? AdvancedRegexGen.HasWeightedChoice(value)
            : gen.Type == "template"
                && packs?.HasWeightedChoice(
                    value, gen.Attr("local") ?? config.Locale, config.Locale) == true;
    }

    /// <summary>A <c>&lt;gen type="file"&gt;</c> that combines <c>weight=</c> and <c>row=</c>.</summary>
    private static bool LinksWeightedRow(Gen gen) =>
        gen.Type == "file"
        && TrimToNull(gen.Attr("weight")) is not null
        && TrimToNull(gen.Attr("row")) is not null;

    /// <summary>
    /// A pack whose body both rejects values with a <c>&lt;valid&gt;</c> of its own and has a share
    /// to keep.
    /// </summary>
    /// <remarks>
    /// The share is planned over the whole column and a rejected row is drawn again after it, and
    /// that order has no form a row at a time.
    /// </remarks>
    private static bool RejectsAndApportions(Gen gen, Config config, DataPacks? packs)
    {
        string address = gen.Type == "template" ? gen.Attr("value") ?? "" : "";
        return packs is not null
            && address.Length > 0
            && !IsDynamic(address)
            && packs.RejectsAndApportions(
                address, gen.Attr("local") ?? config.Locale, config.Locale);
    }

    /// <summary>Any <c>uniq="true"</c> the exact engine cannot lay out, in words.</summary>
    /// <remarks>
    /// A single drawn value — alone or with literals glued to it — is taken from a pool without
    /// replacement, and the pool and the taken-set span the whole column. A compound is laid out on
    /// disk from its lists of values, so a field that is not a <c>text</c> list and a compound under
    /// a <c>parent=</c> have nothing to lay out from. Both used to be named for the exact engine,
    /// whose build refused them and handed the run to this one in silence — and past the row count
    /// where a run splits into parts, the refusal reached a worker with nothing to fall back to.
    /// </remarks>
    private static string? MemoryUniq(Config config)
    {
        foreach (SequenceSpec spec in config.Sequences.Where(UniqShape.NeedsColumn))
        {
            IReadOnlyList<Field> fields = UniqShape.Fields(spec);
            if (fields.Count == 0)
            {
                return $"uniq=\"true\" on \"{spec.Name}\"";
            }

            if (spec.Parent is not null)
            {
                return $"uniq=\"true\" on \"{spec.Name}\", which has a parent=";
            }

            Field? other = fields.FirstOrDefault(field => field.Gen.Type != "text");
            if (other is not null)
            {
                return $"uniq=\"true\" on \"{spec.Name}\", whose field \"{other.Name}\" is not a "
                    + "text list";
            }
        }

        return null;
    }

    /// <summary>
    /// A <c>&lt;uniq&gt;</c> group over references to a pool. The group rearranges which member each
    /// row takes, and every row's pick has to be known for that.
    /// </summary>
    private static string? PooledUniqGroup(Config config)
    {
        var references = config.Sequences
            .Where(spec => spec.Gen is { Type: "pool" })
            .Select(spec => spec.Name)
            .ToHashSet(StringComparer.Ordinal);
        string? member = config.EnvUniqGroups
            .SelectMany(group => group)
            .FirstOrDefault(references.Contains);
        return member is null
            ? null
            : $"a <uniq> group over \"{member}\", which takes members of a pool";
    }

    /// <summary>
    /// The first sequence holding a <c>&lt;gen&gt;</c> that passes, wherever in it the
    /// <c>&lt;gen&gt;</c> is written: its own gen, a compound's fields and parts, an <c>if=</c>
    /// branch, and every case of a <c>&lt;mix&gt;</c> or a <c>&lt;switch&gt;</c> at any depth.
    /// </summary>
    /// <remarks>
    /// Every place, because every place is built the same way — the lazy builder refuses the
    /// generator wherever it meets it. Checking only the column's own gen and a compound's fields
    /// left a weighted choice inside a <c>&lt;mix&gt;</c> case routed to engine 2, where it failed
    /// under --jobs exactly as the top-level one did.
    /// </remarks>
    private static string? GenAnywhere(Config config, Func<Gen, bool> test)
    {
        bool Holds(Gen? gen) => gen is not null && test(gen);
        bool InMix(Mix? mix) => mix is not null && mix.Cases.Any(InCase);
        bool InSwitch(Switch? sw) =>
            sw is not null && (sw.Entries.Any(entry => InCase(entry.Value)) || InCase(sw.Fallback));
        bool InCase(Case? body) =>
            body is not null
            && body.Parts.Any(part => Holds(part.Gen) || InMix(part.Mix) || InSwitch(part.SwitchSpec));

        return config.Sequences.FirstOrDefault(spec =>
            Holds(spec.Gen)
            || (spec.Fields ?? Array.Empty<Field>()).Any(field => Holds(field.Gen))
            || (spec.Items ?? Array.Empty<Item>()).Any(item => Holds(item.Gen) || Holds(item.Field?.Gen))
            || (spec.Branches ?? Array.Empty<Branch>()).Any(branch => Holds(branch.Gen))
            || InMix(spec.Mix)
            || InSwitch(spec.SwitchSpec))?.Name;
    }

    /// <summary><c>common.vehicle.model.${{Brand}}</c> — an address not known until the row is.</summary>
    private static bool IsDynamic(string value) => value.Contains("${{");

    /// <summary>
    /// The first sequence holding a <c>&lt;gen&gt;</c> — simple or a compound's field — that passes.
    /// </summary>
    private static string? GenOwner(Config config, Func<Gen, bool> test)
    {
        foreach (SequenceSpec spec in config.Sequences)
        {
            if (spec.Gen is not null && test(spec.Gen))
            {
                return spec.Name;
            }

            if (FieldsOf(spec).Any(f => f.Gen is not null && test(f.Gen)))
            {
                return spec.Name;
            }
        }

        return null;
    }

    /// <summary>A compound's fields, or nothing — a simple sequence has none rather than an empty list.</summary>
    private static IReadOnlyList<Field> FieldsOf(SequenceSpec spec) =>
        spec.IsCompound ? spec.Fields! : Array.Empty<Field>();

    private static string? TrimToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
