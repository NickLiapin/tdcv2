using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// Which rows each branch of a <c>&lt;switch&gt;</c> or an <c>if=</c> sequence takes, for the
/// streaming engines.
/// </summary>
/// <remarks>
/// A branch's rows are counted from the subject's deck when one plain list decides them, and from
/// the first row of the run when anything else does. The numbers are the same either way — see
/// <see cref="Domain"/> — so this class only picks the cheaper road.
/// </remarks>
internal static class StreamPartitions
{
    /// <summary>The rows of a top-level <c>&lt;switch&gt;</c>, by branch.</summary>
    internal static Partition OfSwitch(
        Switch spec,
        Func<string, int, string?> valueAt,
        IReadOnlyDictionary<string, ParentCapable> parents,
        int count,
        bool wholeRun)
    {
        Func<string, int> branch = SwitchBranches.Of(spec);
        int parts = SwitchBranches.Count(spec);
        if (parents.TryGetValue(spec.On, out ParentCapable? subject) && subject.Plain)
        {
            Partition rows = subject.Split(branch, parts);
            return rows with { Domain = part => rows.Domain(part) with { WholeRun = wholeRun } };
        }

        return Partition.Counted(row => branch(valueAt(spec.On, row) ?? ""), parts, count, wholeRun);
    }

    /// <summary>
    /// The rows of a <c>&lt;switch&gt;</c> written inside a <c>&lt;case&gt;</c>: the case's own,
    /// split by its subject.
    /// </summary>
    internal static Partition OfNestedSwitch(
        Switch spec, Domain over, Func<string, int, string?> valueAt, int count)
    {
        Func<string, int> branch = SwitchBranches.Of(spec);
        return Partition.Counted(
            row => over.Has(row) ? branch(valueAt(spec.On, row) ?? "") : -1,
            SwitchBranches.Count(spec),
            count,
            over.WholeRun);
    }

    /// <summary>The branch each row of an <c>if=</c> sequence takes, and the rows of each branch.</summary>
    /// <param name="branches">The branches, in order.</param>
    /// <param name="keep">The rows the sequence's <c>parent=</c> lets through, null for all.</param>
    /// <param name="holds">Does this condition hold on this row?</param>
    /// <param name="isColumn">Is a column of this name declared above?</param>
    /// <param name="parents">The columns above that are dealt from a list.</param>
    /// <param name="count">The run's rows.</param>
    /// <param name="wholeRun">The column takes part in a uniq.</param>
    internal static Partition OfConditional(
        IReadOnlyList<Branch> branches,
        Func<int, bool>? keep,
        Func<string, int, bool> holds,
        Func<string, bool> isColumn,
        IReadOnlyDictionary<string, ParentCapable> parents,
        int count,
        bool wholeRun)
    {
        int WinnerAt(int row)
        {
            if (keep is not null && !keep(row))
            {
                return -1;
            }

            for (int b = 0; b < branches.Count; b++)
            {
                if (branches[b].IfExpr is not { } condition || holds(condition, row))
                {
                    return b;
                }
            }

            return -1;
        }

        IReadOnlyList<string>? PlainValues(string name) =>
            parents.TryGetValue(name, out ParentCapable? subject) && subject.Plain
                ? subject.Values
                : null;

        Partition rows = Partition.Counted(WinnerAt, branches.Count, count, wholeRun);
        return rows with
        {
            Domain = b =>
            {
                IfBranchValues.Taken? taken = keep is null
                    ? IfBranchValues.Of(branches, b, PlainValues, isColumn)
                    : null;
                return taken is null
                    ? rows.Domain(b)
                    : parents[taken.On].Split(value => taken.Values.Contains(value) ? 0 : -1, 1)
                        .Domain(0) with { WholeRun = wholeRun };
            },
        };
    }
}
