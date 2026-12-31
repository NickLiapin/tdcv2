using System;
using System.Collections.Generic;
using System.Linq;
using Tdcv2.Engine;
using Xunit;

namespace Tdcv2.Tests;

/// <summary>A row of a <c>&lt;distinct&gt;</c> that repeats a value.</summary>
public class SettleRowTest
{
    private static RowCell Cell(string value, Firmness firmness, params string[] next) =>
        Cell(value, firmness, Keep.Nothing, next, next);

    /// <summary>
    /// A cell that prints <c>next[attempt - 1]</c> when it is drawn again, and the last of them from
    /// then on; <paramref name="free"/> is what it prints once it keeps nothing.
    /// </summary>
    private static RowCell Cell(
        string value, Firmness firmness, Keep keeps, string[] next, string[] free) =>
        new(
            value,
            firmness,
            text => text == "missing",
            keeps,
            (attempt, keep) =>
            {
                string[] from = keep == Keep.Nothing ? free : next;
                return new DrawnCell(
                    from.Length == 0 ? value : from[Math.Min(attempt, from.Length) - 1], null, null);
            },
            attempts => new InvalidOperationException($"{value} after {attempts}"));

    private static string[] Settled(params RowCell[] cells)
    {
        DrawnCell?[] drawn = DistinctRepair.SettleRow(cells);
        return cells.Select((cell, m) => drawn[m]?.Value ?? cell.Value).ToArray();
    }

    [Fact]
    public void Sees_a_repeat_and_none_between_blanks()
    {
        Assert.True(DistinctRepair.RepeatsOnRow(new[] { "a", "b", "a" }));
        Assert.False(DistinctRepair.RepeatsOnRow(new[] { "", "b", "", null, null }));
    }

    [Fact]
    public void Draws_the_least_firm_cell_again_wherever_it_is_written()
    {
        Assert.Equal(
            new[] { "b", "a" },
            Settled(Cell("a", Firmness.Drawn, "b"), Cell("a", Firmness.Dealt, "c")));
        Assert.Equal(
            new[] { "b", "a" },
            Settled(Cell("a", Firmness.Dealt, "b"), Cell("a", Firmness.Fixed, "c")));
    }

    [Fact]
    public void Draws_the_later_one_again_when_both_stand_alike() =>
        Assert.Equal(
            new[] { "a", "c" },
            Settled(Cell("a", Firmness.Dealt, "b"), Cell("a", Firmness.Dealt, "c")));

    [Fact]
    public void Asks_the_others_to_make_way_for_a_cell_that_has_one_value() =>
        Assert.Equal(
            new[] { "b", "a" },
            Settled(Cell("a", Firmness.Dealt, "b"), Cell("a", Firmness.Drawn, "a")));

    [Fact]
    public void Leaves_the_case_of_a_cell_only_when_nothing_else_is_left() =>
        Assert.Equal(
            new[] { "a", "d" },
            Settled(
                Cell("a", Firmness.Fixed, "a"),
                Cell("a", Firmness.Drawn, Keep.Pick, new[] { "a" }, new[] { "d" })));

    [Fact]
    public void Keeps_less_a_step_at_a_time_and_does_not_wait_long_for_a_text_that_never_comes()
    {
        var asked = new List<Keep>();
        var stuck = new RowCell(
            "a",
            Firmness.Drawn,
            text => text == "missing",
            Keep.Dealt,
            (_, keep) =>
            {
                asked.Add(keep);
                return new DrawnCell(keep == Keep.Nothing ? "d" : "a", null, null);
            },
            attempts => new InvalidOperationException($"a after {attempts}"));
        Assert.Equal(new[] { "a", "d" }, Settled(Cell("a", Firmness.Fixed, "a"), stuck));
        Assert.Equal(new[] { Keep.Dealt, Keep.Pick, Keep.Nothing }, asked.Distinct());
        Assert.True(asked.Count < 200);
    }

    [Fact]
    public void Does_not_move_a_fixed_cell_for_one_that_can_be_moved()
    {
        var refused = Assert.Throws<InvalidOperationException>(
            () => Settled(Cell("a", Firmness.Fixed, "b"), Cell("a", Firmness.Drawn, "a")));
        Assert.Equal("a after 1000", refused.Message);
    }

    [Fact]
    public void Passes_over_a_redraw_that_missing_left_blank() =>
        Assert.Equal(
            new[] { "a", "c" },
            Settled(Cell("a", Firmness.Dealt), Cell("a", Firmness.Dealt, "missing", "a", "c")));
}
