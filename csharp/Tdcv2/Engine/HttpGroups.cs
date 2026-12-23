using Tdcv2.Format;
using Tdcv2.Model;
using Tdcv2.Packs;

namespace Tdcv2.Engine;

/// <summary>
/// Can workers of a <c>--jobs</c> run share a config that calls a web service without asking twice?
/// </summary>
/// <remarks>
/// A group's rows are numbered from the first row of the run (<see cref="Domain"/>). Where a plain
/// list decides the group, a worker starting at row 50,000 knows how many came before from the
/// list's deck. Where anything else does — a condition, a subject that is a number or a service's
/// answer — it works the rows above out again. That costs time and nothing else, until one of the
/// columns it reads is a service's: then every worker would ask the service for every batch above
/// its own. Such a run stays on one thread.
/// </remarks>
internal static class HttpGroups
{
    /// <summary>
    /// Does a sequence count a group's rows from the first one, in a config with an http column?
    /// </summary>
    internal static bool CountsRowsBesideHttp(Config config)
    {
        IReadOnlyList<SequenceSpec> specs = config.Sequences;
        if (!specs.Any(spec => GensOf(spec).Any(gen => gen.Type == "http")))
        {
            return false;
        }

        // One unfiltered list: the column whose deck says how many rows of a value came before.
        var lists = new HashSet<string>(
            specs.Where(spec => spec.Gen?.Type == "text" && spec.Parent is null)
                .Select(spec => spec.Name),
            StringComparer.Ordinal);
        bool Counted(string on) => !lists.Contains(on);
        return specs.Any(spec =>
            (spec.Parent is not null && Counted(spec.Parent.Split('.')[0]))
            || spec.Branches?.Any(branch => branch.IfExpr is not null) == true
            || (spec.SwitchSpec is not null && Counted(spec.SwitchSpec.On))
            || CasesOf(spec).Any(body => body.Parts.Any(part => part.SwitchSpec is not null))
            || GensOf(spec).Any(gen =>
                DynamicAddress.IsDynamicTemplate(gen) && CountsAddresses(spec, gen, lists)));
    }

    /// <summary>
    /// Are the rows of each address of a <c>${{…}}</c> template counted from the first row?
    /// </summary>
    /// <remarks>
    /// A plain list that is all the address reads answers for the whole run; it says nothing about
    /// the rows of a group, or about how many elements the rows of a repeating column hold.
    /// </remarks>
    private static bool CountsAddresses(SequenceSpec spec, Gen gen, HashSet<string> lists)
    {
        List<string> names = Interpolate.NamesIn(gen.Attr("value") ?? "", PackBody.DefaultInject)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        bool wholeRun = spec.Parent is null && spec.Branches is null && spec.Mix is null
            && spec.SwitchSpec is null;
        return !wholeRun
            || !string.IsNullOrWhiteSpace(gen.Attr("repeat"))
            || names.Count != 1
            || !lists.Contains(names[0]);
    }

    /// <summary>Every <c>&lt;case&gt;</c> body of a sequence, nested ones included.</summary>
    private static List<Case> CasesOf(SequenceSpec spec)
    {
        var found = new List<Case>();
        void Walk(Case body)
        {
            found.Add(body);
            foreach (CasePart part in body.Parts)
            {
                foreach (Case inner in part.Mix?.Cases ?? Array.Empty<Case>())
                {
                    Walk(inner);
                }

                WalkSwitch(part.SwitchSpec);
            }
        }

        void WalkSwitch(Switch? sw)
        {
            for (int k = 0; sw is not null && k < SwitchBranches.Count(sw); k++)
            {
                Walk(SwitchBranches.Body(sw, k));
            }
        }

        foreach (Case body in spec.Mix?.Cases ?? Array.Empty<Case>())
        {
            Walk(body);
        }

        WalkSwitch(spec.SwitchSpec);
        return found;
    }

    /// <summary>Every generator of a sequence, wherever it is written.</summary>
    private static IEnumerable<Gen> GensOf(SequenceSpec spec)
    {
        IEnumerable<Gen?> gens = new[] { spec.Gen }
            .Concat((spec.Fields ?? Array.Empty<Field>()).Select(field => (Gen?)field.Gen))
            .Concat((spec.Items ?? Array.Empty<Item>()).Select(item => item.Gen ?? item.Field?.Gen))
            .Concat((spec.Branches ?? Array.Empty<Branch>()).Select(branch => (Gen?)branch.Gen))
            .Concat(CasesOf(spec).SelectMany(body => body.Parts).Select(part => part.Gen));
        return gens.OfType<Gen>();
    }
}
