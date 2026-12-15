using System.Text.Json;
using Tdcv2.Engine;

namespace Tdcv2.Tests;

/// <summary>
/// How a split run is cut into blocks: <c>fixtures/cross-language/block-plan.json</c>.
/// </summary>
/// <remarks>
/// The cut decides nothing about the bytes, which are the same at any worker count. It is pinned
/// because it decides how much a run holds while it waits for a slow block, and because one rule in
/// every implementation keeps a measurement taken on one of them true of the others.
/// </remarks>
public class BlockPlanTest
{
    private static List<(int Start, int End)> Spans(int count, int jobs, int align = 1)
    {
        ParallelWrite.BlockPlan plan = ParallelWrite.PlanBlocks(count, jobs, align);
        return Enumerable.Range(0, plan.Blocks)
            .Select(b => ParallelWrite.BlockSpan(plan, count, b))
            .ToList();
    }

    [Fact]
    public void CutsEveryRunInTheSharedFileExactlyAsTheReferenceDoes()
    {
        using JsonDocument fixture = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(PrngVectorsTest.FixturesDir(), "block-plan.json")));
        JsonElement[] vectors = fixture.RootElement.GetProperty("vectors").EnumerateArray().ToArray();
        Assert.True(vectors.Length > 10);
        foreach (JsonElement v in vectors)
        {
            ParallelWrite.BlockPlan plan = ParallelWrite.PlanBlocks(
                v.GetProperty("count").GetInt32(),
                v.GetProperty("jobs").GetInt32(),
                v.GetProperty("align").GetInt32());
            Assert.Equal(
                (v.GetProperty("size").GetInt32(), v.GetProperty("blocks").GetInt32()),
                (plan.Size, plan.Blocks));
        }
    }

    [Theory]
    [InlineData(100, 4)]
    [InlineData(10, 3)]
    [InlineData(7, 7)]
    [InlineData(1_000_003, 12)]
    [InlineData(10_000_000, 8)]
    public void TheBlocksCoverEveryRowOnceInOrder(int count, int jobs)
    {
        int next = 0;
        foreach ((int start, int end) in Spans(count, jobs))
        {
            Assert.Equal(next, start);
            Assert.True(end > start);
            next = end;
        }

        Assert.Equal(count, next);
    }

    [Theory]
    [InlineData(100, 3, 10)]
    [InlineData(95, 2, 10)]
    [InlineData(25, 8, 10)]
    [InlineData(5_000_000, 8, 4_096)]
    public void EverySeamFallsOnABatchBoundarySoNoBatchIsFetchedTwice(int count, int jobs, int align)
    {
        Assert.Equal(0, ParallelWrite.PlanBlocks(count, jobs, align).Size % align);
        Assert.All(Spans(count, jobs, align), span => Assert.Equal(0, span.Start % align));
    }

    [Fact]
    public void NoRowsIsOneEmptyBlockSoTheOpeningAndClosingStillPrint() =>
        Assert.Equal(new[] { (0, 0) }, Spans(0, 4));
}
