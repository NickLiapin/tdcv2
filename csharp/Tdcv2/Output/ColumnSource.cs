using Tdcv2.Model;

namespace Tdcv2.Output;

/// <summary>
/// Where a <c>${{…}}</c> name gets its value: the sequence that makes it, and what is stepped
/// through on the way there — a pool reference, a compound sequence, a pool built for the row.
/// </summary>
/// <param name="Name">The name to type.</param>
/// <param name="Specs">The sequences <c>Name</c> stands among.</param>
/// <param name="Via">The steps taken to get to them, outermost first.</param>
/// <param name="List">A per-row pool's field: the column is a LIST of what <c>Name</c> would be.</param>
/// <param name="Made">The type of a column the engine itself makes, which no sequence declares.</param>
internal sealed record ColumnSource(
    string Name,
    IReadOnlyList<SequenceSpec> Specs,
    IReadOnlyList<ColumnSource.Step> Via,
    bool List = false,
    string? Made = null)
{
    /// <summary>A sequence that hands a row a record rather than a value.</summary>
    /// <param name="Spec">The sequence stepped through.</param>
    /// <param name="Specs">The sequences it stands among.</param>
    /// <param name="Pool">
    /// The pool with a lifetime its record comes from: on some rows that pool may have no members.
    /// </param>
    internal sealed record Step(
        SequenceSpec Spec, IReadOnlyList<SequenceSpec> Specs, RowPoolSpec? Pool = null);

    private static readonly IReadOnlyList<Step> Nowhere = Array.Empty<Step>();

    /// <summary>
    /// Follow <paramref name="name"/> to the sequence that feeds it.
    /// </summary>
    /// <remarks>
    /// A plain name is itself; <c>Ref.field</c> steps through a pool reference into the pool's own
    /// sequences (and on, for <c>Seen.at.city</c>), or into a compound sequence's named field.
    /// <c>null</c> when a step leads nowhere — the caller then falls back to text.
    /// </remarks>
    internal static ColumnSource? Resolve(
        string name, IReadOnlyList<SequenceSpec> specs, IReadOnlyList<PoolSpec> pools)
    {
        int dot = name.IndexOf('.');
        if (dot < 0 || SpecNamed(name, specs) is not null)
        {
            return new ColumnSource(name, specs, Nowhere);
        }

        SequenceSpec? spec = SpecNamed(name[..dot], specs);
        string rest = name[(dot + 1)..];
        if (spec is null)
        {
            return null;
        }

        // `Lines.qty` reads one value per member of the row's own pool: a list of whatever `qty` is.
        if (spec.RowPool is not null)
        {
            // What a pool with a lifetime says about its table: how many members, and is it new.
            string? made = rest switch { "_length" => "int64", "_renewed" => "bool", _ => null };
            if (made is not null)
            {
                return new ColumnSource(rest, Array.Empty<SequenceSpec>(), Nowhere, Made: made);
            }

            ColumnSource? member = Resolve(rest, MembersOf(spec.RowPool, specs), pools);
            return member is null
                ? null
                : member.After(new Step(spec, specs, spec.RowPool)) with { List = true };
        }

        if (spec.Gen is { Type: "pool" } reference)
        {
            string wanted = (reference.Attr("value") ?? "").Trimmed();
            RowPoolSpec? pool = SpecNamed(wanted, specs)?.RowPool;
            IReadOnlyList<SequenceSpec>? members = pool is not null
                ? MembersOf(pool, specs)
                : pools.FirstOrDefault(p => p.Name == wanted)?.Sequences;
            return members is null
                ? null
                : Resolve(rest, members, pools)?.After(new Step(spec, specs, pool));
        }

        SequenceSpec? own = FieldSpec(spec, rest);
        // The field is read as a sequence of its own, beside the ones it may read.
        return own is null
            ? null
            : new ColumnSource(rest, specs.Prepend(own).ToList(), new[] { new Step(spec, specs) });
    }

    /// <summary>The sequence <see cref="Name"/> is, or <c>null</c> for a name declared as none.</summary>
    internal SequenceSpec? Spec => SpecNamed(Name, Specs);

    internal static SequenceSpec? SpecNamed(string name, IReadOnlyList<SequenceSpec> specs) =>
        specs.FirstOrDefault(spec => spec.Name == name);

    private ColumnSource After(Step step) => this with { Via = Via.Prepend(step).ToList() };

    /// <summary>What a member of a pool built inside the rows can read: its fellows, then the row's columns.</summary>
    private static IReadOnlyList<SequenceSpec> MembersOf(
        RowPoolSpec pool, IReadOnlyList<SequenceSpec> specs) =>
        pool.Body.Sequences.Concat(specs).ToList();

    /// <summary>A compound sequence's named field, as a sequence on its own.</summary>
    private static SequenceSpec? FieldSpec(SequenceSpec spec, string name)
    {
        Gen? gen = spec.Fields?.FirstOrDefault(f => f.Name == name)?.Gen
            ?? spec.Items?.FirstOrDefault(i => i.Field?.Name == name)?.Field!.Gen;
        if (gen is not null)
        {
            return new SequenceSpec(name, null, gen);
        }

        string? constant = spec.Items?.FirstOrDefault(i => i.ConstantName == name)?.Text
            ?? spec.Constants?.FirstOrDefault(c => c.Name == name)?.Text;
        return constant is null
            ? null
            : new SequenceSpec(name, null, null, Items: new[] { new Item(Text: constant) });
    }

    /// <summary>
    /// The sequence whose generator mints the ground-truth column <paramref name="name"/> — an
    /// <c>anomaly_flag</c> or a <c>&lt;mix flag="…"&gt;</c> — which is declared nowhere as a
    /// sequence of its own.
    /// </summary>
    internal static SequenceSpec? FlagOwner(string name, IReadOnlyList<SequenceSpec> specs)
    {
        return specs.FirstOrDefault(spec =>
            spec.Mix?.Flag?.Trimmed() == name
            || WritesFlag(spec.Gen, name)
            || spec.Branches?.Any(branch => WritesFlag(branch.Gen, name)) == true
            || spec.Fields?.Any(field => WritesFlag(field.Gen, name)) == true);
    }

    /// <summary>Does this generator label its anomalies in the column <paramref name="name"/>?</summary>
    internal static bool WritesFlag(Gen? gen, string name) =>
        gen?.Attr("anomaly_flag")?.Trimmed() == name;
}
