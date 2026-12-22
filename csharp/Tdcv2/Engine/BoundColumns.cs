using Tdcv2.Format;
using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// The columns a cell answers to: move the cell to another row and it no longer fits there.
/// </summary>
/// <remarks>
/// A config-level <c>&lt;uniq&gt;</c> makes its records unique by trading values between rows. A
/// <c>&lt;switch&gt;</c> answers the subject of its own row, so it may only trade with rows of the
/// same subject — and so does a <c>&lt;switch&gt;</c> nested in a <c>&lt;case&gt;</c>, a
/// <c>&lt;data&gt;</c> there that prints a column, and a pack address that names one:
/// <c>person.${{Gender}}.firstName</c> moved to another row is a man's name beside <c>female</c>.
/// Only the first of the four used to be asked about.
/// </remarks>
internal static class BoundColumns
{
    /// <summary>The names, in the order the spec reads them, without repeats.</summary>
    internal static IReadOnlyList<string> Of(SequenceSpec? spec, string? inject)
    {
        var found = new List<string>();
        void Add(string name)
        {
            if (!found.Contains(name, StringComparer.Ordinal))
            {
                found.Add(name);
            }
        }

        void InGen(Gen? gen)
        {
            if (gen?.Type == "template")
            {
                foreach (string name in Interpolate.NamesIn(gen.Attr("value") ?? "", null))
                {
                    Add(name);
                }
            }
        }

        void InMix(Mix? mix)
        {
            foreach (Case body in mix?.Cases ?? Array.Empty<Case>())
            {
                InCase(body);
            }
        }

        void InSwitch(Switch? sw)
        {
            if (sw is null)
            {
                return;
            }

            Add(sw.On);
            foreach (SwitchEntry entry in sw.Entries)
            {
                InCase(entry.Value);
            }

            InCase(sw.Fallback);
        }

        void InCase(Case? body)
        {
            foreach (CasePart part in body?.Parts ?? Array.Empty<CasePart>())
            {
                InGen(part.Gen);
                InMix(part.Mix);
                InSwitch(part.SwitchSpec);
                foreach (string name in Interpolate.NamesIn(part.Text ?? "", inject))
                {
                    Add(name);
                }
            }
        }

        if (spec is not null)
        {
            InSwitch(spec.SwitchSpec);
            InMix(spec.Mix);
            InGen(spec.Gen);
            foreach (Item item in spec.Items ?? Array.Empty<Item>())
            {
                InGen(item.Gen);
            }

            foreach (Branch branch in spec.Branches ?? Array.Empty<Branch>())
            {
                InGen(branch.Gen);
            }
        }

        return found;
    }

    /// <summary>
    /// The columns a <c>&lt;uniq&gt;</c> group's members answer to. Empty when every member is a
    /// plain draw, and then every row may trade with every other.
    /// </summary>
    internal static List<string> OfGroup(
        IEnumerable<string> members,
        IReadOnlyDictionary<string, SequenceSpec> byName,
        Func<string, bool> isColumn,
        string? inject) =>
        members
            .SelectMany(name => Of(byName.GetValueOrDefault(name), inject))
            .Distinct(StringComparer.Ordinal)
            .Where(isColumn)
            .ToList();
}
