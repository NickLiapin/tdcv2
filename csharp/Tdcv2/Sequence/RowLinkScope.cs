using Tdcv2.Model;

namespace Tdcv2.Sequence;

/// <summary>Over which rows a <c>row="K"</c> link counts its lines.</summary>
/// <remarks>
/// Every field of a link reads one line on one output row, so a link that reaches over the whole
/// run is counted over the run. A link whose fields all stand on the same group of rows — under
/// one <c>parent=</c>, or in one <c>&lt;case&gt;</c> or <c>if=</c> branch — is counted over that
/// group, as any other list there is: its lines come up equally often among the rows that read
/// them. Counted over the run it would read whichever cards fell on the group's rows, and the
/// shares would drift.
/// </remarks>
internal static class RowLinkScope
{
    /// <summary>
    /// The mark of a link counted over its group. Kept among the attributes, under a name no
    /// config can write, because a generator is rebuilt in places with only its attributes
    /// carried over.
    /// </summary>
    private const string ByGroup = "#by-group";

    /// <summary>Is this linked generator's file line asked by the row's number in its group?</summary>
    internal static bool CountsByGroup(IReadOnlyDictionary<string, string> attrs) =>
        attrs.ContainsKey(ByGroup);

    /// <summary>
    /// Marks every link of one table — the run's columns, or a pool's — that stays in one group.
    /// </summary>
    internal static void MarkGroupLinks(IReadOnlyList<SequenceSpec> specs)
    {
        IEnumerable<IGrouping<string, (Gen Gen, string Scope)>> links = specs
            .SelectMany(ScopedGens)
            .Where(seen => seen.Gen.Type == "file" && LinkOf(seen.Gen).Length > 0)
            .GroupBy(seen => LinkOf(seen.Gen), StringComparer.Ordinal);
        foreach (IGrouping<string, (Gen Gen, string Scope)> link in links)
        {
            List<string> scopes =
                link.Select(seen => seen.Scope).Distinct(StringComparer.Ordinal).ToList();
            bool oneGroup = scopes.Count == 1 && scopes[0].Length > 0;
            foreach ((Gen gen, _) in link)
            {
                // The parser reads every tag's attributes into a dictionary of its own.
                var attrs = (Dictionary<string, string>)gen.Attrs;
                if (oneGroup)
                {
                    attrs[ByGroup] = "true";
                }
                else
                {
                    attrs.Remove(ByGroup);
                }
            }
        }
    }

    private static string LinkOf(Gen gen) => (gen.Attr("row") ?? "").Trimmed();

    /// <summary>
    /// Every generator of a sequence beside the name of the group of rows it stands on.
    /// </summary>
    /// <remarks>
    /// The columns of one <c>parent=</c> stand on the same rows whichever sequence they are in; a
    /// branch's rows are its own.
    /// </remarks>
    private static IEnumerable<(Gen Gen, string Scope)> ScopedGens(SequenceSpec spec)
    {
        string shared = (spec.Parent ?? "").Trimmed();
        string own = spec.Name + "/";
        IEnumerable<Gen?> outright = new[] { spec.Gen }
            .Concat((spec.Fields ?? Array.Empty<Field>()).Select(field => (Gen?)field.Gen))
            .Concat((spec.Items ?? Array.Empty<Item>()).Select(item => item.Gen ?? item.Field?.Gen));
        return outright.OfType<Gen>().Select(gen => (gen, shared))
            .Concat((spec.Branches ?? Array.Empty<Branch>())
                .Select((branch, b) => (branch.Gen, $"{own}/{b}")))
            .Concat(InMix(spec.Mix, own))
            .Concat(InSwitch(spec.SwitchSpec, own));
    }

    private static IEnumerable<(Gen Gen, string Scope)> InMix(Mix? mix, string scope) =>
        mix is null
            ? Array.Empty<(Gen, string)>()
            : mix.Cases.SelectMany((body, c) => InCase(body, $"{scope}/{c}"));

    private static IEnumerable<(Gen Gen, string Scope)> InSwitch(Switch? body, string scope) =>
        body is null
            ? Array.Empty<(Gen, string)>()
            : body.Entries.SelectMany((entry, e) => InCase(entry.Value, $"{scope}/{e}"))
                .Concat(body.Fallback is null
                    ? Array.Empty<(Gen, string)>()
                    : InCase(body.Fallback, $"{scope}/-1"));

    private static IEnumerable<(Gen Gen, string Scope)> InCase(Case body, string scope) =>
        body.Parts.SelectMany((part, p) =>
            (part.Gen is null ? Array.Empty<(Gen, string)>() : new[] { (part.Gen, scope) })
                .Concat(InMix(part.Mix, $"{scope}/{p}"))
                .Concat(InSwitch(part.SwitchSpec, $"{scope}/{p}")));
}
