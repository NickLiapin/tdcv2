using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>Which branch of a <c>&lt;switch&gt;</c> a row takes — one answer for every engine.</summary>
internal static class SwitchBranches
{
    /// <summary>
    /// The entry a subject's value falls to: the first whose keys hold it, then
    /// <c>&lt;default&gt;</c>, else −1.
    /// </summary>
    internal static Func<string, int> Of(Switch spec)
    {
        var entryOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int k = 0; k < spec.Entries.Count; k++)
        {
            foreach (string key in spec.Entries[k].Keys)
            {
                entryOf.TryAdd(key, k);
            }
        }

        int none = spec.Fallback is null ? -1 : spec.Entries.Count;
        return value => entryOf.TryGetValue(value, out int entry) ? entry : none;
    }

    /// <summary>How many branches a switch has, <c>&lt;default&gt;</c> being the last.</summary>
    internal static int Count(Switch spec) => spec.Entries.Count + (spec.Fallback is null ? 0 : 1);

    /// <summary>What branch <paramref name="k"/> builds.</summary>
    internal static Case Body(Switch spec, int k) =>
        k < spec.Entries.Count ? spec.Entries[k].Value : spec.Fallback!;

    /// <summary>The stream branch <paramref name="k"/> draws from, under the switch's own.</summary>
    internal static string StreamId(Switch spec, string streamId, int k) =>
        k < spec.Entries.Count ? $"{streamId}#sw{k}" : $"{streamId}#swdef";
}
