namespace Tdcv2.Engine;

/// <summary>
/// A run of 0 rows, as <c>&lt;before&gt;</c>, <c>&lt;after&gt;</c> and <c>&lt;assert that=&gt;</c>
/// read it.
/// </summary>
/// <remarks>
/// Those are the only readers such a run has, and there is no row for them to read: every column
/// is blank. Without this a streaming column answered for row 1, which the run does not have, and
/// a column held in memory had no cell to give at all.
/// </remarks>
internal static class NoRows
{
    /// <summary>
    /// The cell a column shows where a fixture or an assertion asks for one. The built-ins say
    /// that nothing was counted and that no row is the first.
    /// </summary>
    public static string? Cell(string name) => name switch
    {
        "_count" or "_total" => "0",
        "_first" or "_last" => "false",
        _ => null,
    };

    /// <summary>The columns of the in-memory engine; none of them is a list.</summary>
    public static RunColumns Cells(IEnumerable<string> names)
    {
        var columns = new RunColumns();
        foreach (string name in names)
        {
            columns[name] = new[] { Cell(name)! };
        }

        return columns;
    }
}
