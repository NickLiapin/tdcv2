using Tdcv2.Format;
using System.Collections.Concurrent;

namespace Tdcv2.Packs;

/// <summary>
/// What a generator pack reaches: every pack its body draws from, and every pack behind those.
/// </summary>
/// <remarks>
/// <para>
/// Two questions need that walk. Can the pack run at all — does each address exist, and does none
/// of them lead back to where the walk started? And does its value belong to a whole column — a
/// share is declared, or a weighted list is drawn, however many packs away?
/// </para>
/// <para>
/// Both depend on the run's LOCALE: a body that draws <c>person.lastName</c> draws another file
/// under <c>ru</c> than under <c>en</c>. The question that a guess got wrong before: twelve shipped
/// full-name packs printed "Nagy László" on every row, because a body that says
/// <c>value="hu.person.lastName"</c> does not say the list on the other end carries weights.
/// </para>
/// </remarks>
internal sealed class PackReach
{
    private readonly DataPacks _packs;
    private readonly ConcurrentDictionary<string, string> _faults = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string?> _bodies = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _reached = new(StringComparer.Ordinal);

    internal PackReach(DataPacks packs) => _packs = packs;

    /// <summary>
    /// Why the pack at a whole address cannot be used, or <c>null</c>. An address with nothing
    /// behind it is no fault of a pack.
    /// </summary>
    internal string? Fault(string address, string? locale)
    {
        string key = address + "|" + locale;
        if (!_faults.TryGetValue(key, out string? fault))
        {
            DataPacks.Entry? entry = _packs.Find(address);
            fault = (entry is null ? null : FaultOf(entry, locale, new List<string>())) ?? "";
            _faults[key] = fault;
        }

        return fault.Length == 0 ? null : fault;
    }

    private string? FaultInBody(DataPacks.Entry entry, string? locale)
    {
        string key = entry.Address + "|" + locale;
        if (!_bodies.TryGetValue(key, out string? fault))
        {
            // Answered first: two packs that draw from each other ask about each other.
            _bodies[key] = null;
            fault = BodyCheck.Fault(_packs, entry, locale);
            _bodies[key] = fault;
        }

        return fault;
    }

    private string? FaultOf(DataPacks.Entry entry, string? locale, IReadOnlyList<string> path)
    {
        if (entry.Unusable is not null)
        {
            return entry.Unusable;
        }

        if (FaultInBody(entry, locale) is { } own)
        {
            return own;
        }

        List<string> trail = path.Append(entry.Address).ToList();
        foreach (PackBody.Draw draw in DrawsOf(entry))
        {
            string? inside = LocaleOf(draw, locale);
            string target = _packs.Resolve(draw.Address, inside);
            int back = trail.IndexOf(target);
            if (back >= 0)
            {
                return "generator reference cycle: "
                    + string.Join(" → ", trail.Skip(back).Append(target));
            }

            if (_packs.Find(target) is not { } next)
            {
                if (TemplatePaths.IsBuiltin(draw.Address))
                {
                    continue;
                }

                return TemplatePaths.IsKnown(draw.Address, _packs)
                    ? $"generator \"{entry.Address}\" references \"{draw.Address}\", which has no "
                        + $"data for locale \"{inside}\""
                    : $"generator \"{entry.Address}\" references unknown address \"{draw.Address}\"";
            }

            if (FaultOf(next, locale, trail) is { } fault)
            {
                return fault;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the pack at a whole address is a generator that keeps a share, its own or that of a
    /// weighted list it draws.
    /// </summary>
    /// <remarks>
    /// A share is a plan for a COLUMN. Asked for one row, the plan covers a column of one and the
    /// row goes to the largest share, every time and for every seed. A plain LIST answers no even
    /// when it is weighted: whoever draws one lays its quota out already.
    /// </remarks>
    internal bool NeedsWholeColumn(string address, string? locale) =>
        FromGenerator(address, locale, "share", e => e.Weighted || e.Body?.DeclaresShare == true);

    /// <summary>
    /// Whether the pack at a whole address reaches a weighted choice in an advanced_regex,
    /// <c>(?%{70:RU;30:US})</c>. Which rows reach the choice is known only as the pattern is
    /// walked, so no engine but the in-memory one can keep its shares, in a pack as outside one.
    /// </summary>
    internal bool HasWeightedChoice(string address, string? locale) =>
        FromGenerator(address, locale, "choice", e => e.Body?.WeightedChoice == true);

    private bool FromGenerator(
        string address, string? locale, string name, Func<DataPacks.Entry, bool> sought) =>
        _packs.Find(address) is { Body: not null } entry
        && Reaches(entry, locale, name, sought, new HashSet<string>(StringComparer.Ordinal));

    private bool Reaches(
        DataPacks.Entry entry, string? locale, string name, Func<DataPacks.Entry, bool> sought,
        HashSet<string> visiting)
    {
        if (sought(entry))
        {
            return true;
        }

        string key = name + "|" + entry.Address + "|" + locale;
        if (_reached.TryGetValue(key, out bool known))
        {
            return known;
        }

        // A circle is reported on its own, so here it only has to end.
        if (!visiting.Add(key))
        {
            return false;
        }

        bool answer = DrawsOf(entry).Any(draw =>
            _packs.Find(_packs.Resolve(draw.Address, LocaleOf(draw, locale))) is { } next
            && Reaches(next, locale, name, sought, visiting));
        visiting.Remove(key);
        _reached[key] = answer;
        return answer;
    }

    private static IReadOnlyList<PackBody.Draw> DrawsOf(DataPacks.Entry entry) =>
        entry.Body?.Draws ?? Array.Empty<PackBody.Draw>();

    /// <summary>The locale one draw is read in: its own <c>local=</c>, or the run's.</summary>
    private static string? LocaleOf(PackBody.Draw draw, string? locale) =>
        Whitespace.IsBlank(draw.Local) ? locale : draw.Local.Trimmed();
}
