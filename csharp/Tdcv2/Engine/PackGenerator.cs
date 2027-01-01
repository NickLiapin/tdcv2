using System.Globalization;
using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Packs;
using Tdcv2.Prng;
using Tdcv2.Sequence;

namespace Tdcv2.Engine;

/// <summary>
/// The body of a pack generator, built for a column: one value per position.
/// </summary>
/// <remarks>
/// <para>
/// A body is a small config, so its sequences go through the very builder a config's go through. It
/// used to have a builder of its own that knew four shapes of seven: a <c>&lt;switch&gt;</c>, an
/// <c>if=</c> or a value joined of parts stopped the run with an error about nothing the author had
/// written.
/// </para>
/// <para>
/// The streaming engine resolves a body's own sequences at the cell's number in its group, which is
/// the position here.
/// </para>
/// </remarks>
internal static class PackGenerator
{
    /// <summary>The name a lone <c>&lt;gen&gt;</c> gets when it has to be built as a column.</summary>
    internal const string SingleName = "value";

    internal static IReadOnlyList<string> Values(
        DataPacks.Entry entry, int count, Sfc32 prng, MemoryEngine.Ctx ctx,
        IReadOnlyDictionary<string, string>? callerAttrs, Gen gen, List<long?>? instants)
    {
        PackBody body = entry.Body!;
        // A body that prints one column and nothing else prints that column's date.
        string? printed =
            instants is null ? null : Interpolate.SoleReference(body.Output, body.Inject);
        int runTotal = ctx.Total ?? count;

        // The body gets a SEED and a stream identity, like every other sequence. Without them a
        // weighted pack column MOVED when an unrelated sequence was added in front of it, and the
        // same pack in two columns drew alike.
        //
        // The ROW is part of the seed when the body is being built for ONE row: a pack that does
        // not need the whole column is built per row, and handed a column-wide seed at count 1 the
        // body's own layouts plan one slot and give it to one value, so every row would draw the
        // same.
        string seed = ctx.Config.Seed + "|" + (ctx.ColumnStreamId ?? string.Empty)
            + (ctx.OneRow && count == 1 && ctx.ColumnRow is int only
                ? "|" + only.ToString(CultureInfo.InvariantCulture)
                : string.Empty);

        // The body is a build of its own: no column identity, no subset, no uniq group. What it
        // interpolates is marked the way ITS file says, never the way the config does.
        ctx = ctx with
        {
            Config = new Config(
                count, seed, ctx.Config.Locale, body.Inject, ctx.Config.RegexMaxLength,
                body.Sequences, Array.Empty<Line>(), Fixtures.Empty),
            ColumnStreamId = null,
            ColumnRow = null,
            WholeRun = false,
            Outer = null,
            OuterInstants = null,
            OuterLists = null,
            MostRows = null,
            Eligible = null,
            Total = runTotal,
            Measured = printed is null ? null : new HashSet<string>(StringComparer.Ordinal) { printed },
        };

        if (body.Single is { } single)
        {
            // It reads no column: there is none beside it.
            ctx = ctx with { HasSibling = null, SiblingAt = null, ItemsOf = null, InstantsOf = null };

            // One that keeps a share over the whole column is the one-sequence body the streaming
            // engine builds from it: a sequence whose one unnamed part composes its value, so the
            // part is keyed `value#p0` as any first part is. Any other is built with no stream at
            // all, so what it lays out is dealt under a key drawn from the generator.
            return MemoryEngine.PackNeedsWholeColumn(gen, ctx)
                ? MemoryEngine.ColumnValues(
                    single, count, prng, ctx, new PerRow.Stream(seed, SingleName + "#p0", null), null,
                    instants)
                : MemoryEngine.ColumnValues(
                    single, count, prng, ctx with { Total = null }, null, null, instants);
        }

        Pinned pinned = Pin(body.Sequences, callerAttrs);
        var build = new MemoryEngine.BodyBuild(
            prng, runTotal, pinned.Specs, new Dictionary<string, long?[]>(StringComparer.Ordinal));
        RunColumns columns = MemoryEngine.BuildColumns(
            ctx with { Config = ctx.Config.WithSequences(pinned.Specs), Body = build }, NoPools);
        PackValid.Enforce(body, pinned, columns, build, count, ctx);
        if (printed is not null && build.Instants.TryGetValue(printed, out long?[]? dates))
        {
            instants!.AddRange(dates);
        }

        var rendered = new List<string>(count);
        for (int row = 0; row < count; row++)
        {
            rendered.Add(Interpolate.Apply(
                body.Output, body.Inject, new MemoryEngine.RowLookup(columns, row)));
        }

        return rendered;
    }

    private static readonly IReadOnlyDictionary<string, PoolTable> NoPools =
        new Dictionary<string, PoolTable>(StringComparer.Ordinal);

    /// <summary>The body's sequences under the caller's parameters.</summary>
    /// <param name="Values">The parameters that replaced something, by the name they replaced.</param>
    internal sealed record Pinned(
        IReadOnlyList<SequenceSpec> Specs, IReadOnlyDictionary<string, string> Values);

    /// <summary>
    /// A caller attribute named after a sequence of the pack replaces it with a constant:
    /// <c>&lt;gen type="template" value="common.internet.email" domain="example.test"/&gt;</c>.
    /// </summary>
    /// <remarks>
    /// The constant is a plain text, which draws nothing, so the rest of the body stays exactly
    /// where it would otherwise be.
    /// </remarks>
    internal static Pinned Pin(
        IReadOnlyList<SequenceSpec> specs, IReadOnlyDictionary<string, string>? callerAttrs)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (SequenceSpec spec in specs)
        {
            if (callerAttrs is not null
                && !PackBody.EngineAttributes.Contains(spec.Name)
                && callerAttrs.TryGetValue(spec.Name, out string? given))
            {
                values[spec.Name] = given;
            }
        }

        return new Pinned(
            values.Count == 0
                ? specs
                : specs.Select(spec => values.TryGetValue(spec.Name, out string? given)
                    ? new SequenceSpec(spec.Name, null, null, Items: new[] { new Item(Text: given) })
                    : spec).ToList(),
            values);
    }
}
