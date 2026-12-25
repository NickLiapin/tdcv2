using System.Globalization;
using Tdcv2.Engine;
using Tdcv2.Packs;
using Tdcv2.Parser;

namespace Tdcv2.Tests;

/// <summary>
/// A list stays a list wherever it comes from, on every engine and from every thread.
/// </summary>
/// <remarks>
/// What each shape prints and what the list functions answer over it is in the shared fixtures.
/// Here are the parts they do not reach: which sequences <c>each=</c> walks and how it numbers them,
/// a list joined with nothing, and the elements read by several threads at once.
/// </remarks>
public class ListColumnsTest
{
    private static string Rendered(string env, string block, int count, string seed, string mode) =>
        new Tdc(new Tdc.Options
        {
            ConfigString =
                $"<tdc><env count=\"{count}\" seed=\"{seed}\" local=\"en\" mode=\"{mode}\">{env}</env>"
                + $"<block>{block}</block></tdc>",
        }).ToString();

    /// <summary>
    /// A branch that repeats makes the sequence a list, cut by that branch's own separator. Its lane
    /// of <c>_item_id</c> keys fits the longest branch, so the keys of two lists never meet.
    /// </summary>
    [Theory]
    [InlineData("memory")]
    [InlineData("disk")]
    public void AListMadeByOneBranchIsWalkedElementByElement(string mode)
    {
        const string env =
            "<sequence name=\"Tier\"><gen type=\"text\" value=\"gold,plain\" order=\"sequential\"/></sequence>"
            + "<sequence name=\"Tag\"><gen type=\"text\" value=\"a,b,c\" repeat=\"1..2\"/></sequence>"
            + "<sequence name=\"Order\"><gen if=\"Tier == gold\" type=\"number\" value=\"10..99\" repeat=\"3\" separator=\";\"/>"
            + "<gen type=\"number\" value=\"1..9\"/></sequence>";
        const string block =
            "<line each=\"Tag\"><data>tag ${{_count}} ${{Tag}} ${{_item_id}}</data></line>"
            + "<line each=\"Order\"><data>order ${{_count}} ${{Order}} ${{_item_id}} ${{Order._last}}</data></line>";
        string[] want =
        {
            "tag 1 b 1",
            "tag 1 c 2",
            "order 1 92 3 false",
            "order 1 68 4 false",
            "order 1 45 5 true",
            "tag 2 b 6",
            "tag 2 a 7",
            "order 2 5 8 true",
            "tag 3 c 11",
            "order 3 83 13 false",
            "order 3 16 14 false",
            "order 3 49 15 true",
            "tag 4 b 16",
            "order 4 1 18 true",
        };

        Assert.Equal(string.Join("\n", want) + "\n", Rendered(env, block, 4, "branches", mode));
    }

    /// <summary>With <c>separator=""</c> no seam is left, so the elements are the characters.</summary>
    [Theory]
    [InlineData("memory")]
    [InlineData("disk")]
    public void AListJoinedWithNothingIsItsCharacters(string mode)
    {
        const string env =
            "<sequence name=\"Code\"><gen type=\"text\" value=\"a,b,c\" repeat=\"2..3\" separator=\"\"/></sequence>"
            + "<sequence name=\"N\"><gen type=\"formula\" expr=\"count(Code)\"/></sequence>";
        const string block =
            "<line each=\"Code\"><data>${{_count}} ${{Code}} ${{N}} ${{_item}}</data></line>";
        string[] want =
        {
            "1 a 3 1",
            "1 b 3 2",
            "1 b 3 3",
            "2 c 2 1",
            "2 b 2 2",
            "3 a 3 1",
            "3 c 3 2",
            "3 c 3 3",
        };

        Assert.Equal(string.Join("\n", want) + "\n", Rendered(env, block, 3, "joined", mode));
    }

    private const string Pool =
        "<pool name=\"Shop\" count=\"5\">"
        + "<sequence name=\"city\"><gen type=\"text\" value=\"p,q,r,s,t\" order=\"sequential\"/></sequence>"
        + "<sequence name=\"tag\"><gen type=\"text\" value=\"u,v,w\" repeat=\"0..3\"/></sequence></pool>";

    private const string Kind = "<sequence name=\"Kind\"><gen type=\"text\" value=\"x,y\"/></sequence>";
    private const string List = "<gen type=\"number\" value=\"1..9\" repeat=\"1..4\"/>";

    /// <summary>Every worker builds its own columns, and the elements of a cell must not depend on it.</summary>
    [Fact]
    public void ASplitRunReadsTheListsOneThreadReads()
    {
        const int count = 120_000;
        const int workers = 4;
        string text =
            $"<tdc><env count=\"{count}\" seed=\"split\" local=\"en\">{Pool}{Kind}"
            + $"<mix name=\"M\" percent=\"60,40\"><case>{List}</case><case><data>7,7</data></case></mix>"
            + $"<switch name=\"S\" on=\"Kind\"><case is=\"x\">{List}</case><default><data>0</data></default></switch>"
            + $"<sequence name=\"B\"><gen if=\"Kind == x\" type=\"number\" value=\"1..9\" repeat=\"2\"/>{List}</sequence>"
            + "<sequence name=\"R\" parent=\"Kind.x\"><gen type=\"pool\" value=\"Shop\"/></sequence>"
            + $"<distinct><sequence name=\"D\">{List}</sequence><sequence name=\"E\">{List}</sequence></distinct>"
            + "<sequence name=\"N\"><gen type=\"formula\" expr=\"count(M) + sum(S) + at(B, 0) + sum(D) - sum(E)\"/></sequence>"
            + "</env><block><line><data>${{M}}|${{S}}|${{B}}|${{R.city}}|${{R.tag}}|${{D}}|${{E}}|${{N}}</data></line></block></tdc>";
        Assert.True(ParallelWrite.PlanBlocks(count, workers).Blocks >= 3 * workers);
        Assert.True(ParallelWrite.CanSplit(
            ConfigBuilder.Build(TdcParserFacade.Parse(text).Tree), DataPacks.Discover()));

        byte[] Written(int threads)
        {
            using var output = new MemoryStream();
            new Tdc(new Tdc.Options { ConfigString = text }).WriteTo(output, threads);
            return output.ToArray();
        }

        byte[] one = Written(1);
        Assert.Equal(count, one.Count(b => b == (byte)'\n'));
        Assert.True(one.AsSpan().SequenceEqual(Written(workers)), "the split run differs");
    }

    /// <summary>
    /// A <c>&lt;uniq&gt;</c> group moves cells between rows, and the elements move with the text —
    /// whichever of several threads is the first to ask where they went.
    /// </summary>
    [Fact]
    public void TheElementsFollowACellThatAUniqGroupMoved()
    {
        const int rows = 400;
        const string text =
            "<tdc><env count=\"400\" seed=\"moved\" local=\"en\" mode=\"disk\"><uniq>"
            + "<sequence name=\"A\"><gen type=\"number\" value=\"1..9\" repeat=\"1..3\"/></sequence>"
            + "<sequence name=\"B\"><gen type=\"text\" value=\"a,b,c,d,e,f,g,h,i,j,k,l,m,n,o,p,q,r,s,t,u,v,w,x,y,z\"/></sequence>"
            + "</uniq><sequence name=\"Sum\"><gen type=\"formula\" expr=\"sum(A)\"/></sequence></env>"
            + "<block><line><data>x</data></line></block></tdc>";
        IRowSource Run(string source) => StreamEngine.Rows(
            ConfigBuilder.Build(TdcParserFacade.Parse(source).Tree), DataPacks.Discover(), 0L, null, true);

        // The group has work to do here: without it the column reads differently.
        IRowSource loose = Run(text.Replace("<uniq>", "").Replace("</uniq>", ""));
        IRowSource shared = Run(text);
        Assert.Contains(
            Enumerable.Range(0, rows),
            row => loose.Value("A", row) != shared.Value("A", row) || loose.Value("B", row) != shared.Value("B", row));

        var wrong = new int[4];
        Thread[] readers = Enumerable.Range(0, wrong.Length).Select(k => new Thread(() =>
        {
            for (int i = 0; i < rows; i++)
            {
                int row = (i + (k * 100)) % rows;
                int sum = shared.Value("A", row)!.Split(',')
                    .Sum(element => int.Parse(element, CultureInfo.InvariantCulture));
                if (shared.Value("Sum", row) != sum.ToString(CultureInfo.InvariantCulture))
                {
                    wrong[k]++;
                }
            }
        })).ToArray();
        Array.ForEach(readers, reader => reader.Start());
        Array.ForEach(readers, reader => reader.Join());
        Assert.All(wrong, count => Assert.Equal(0, count));
    }

    /// <summary>
    /// A row whose text did not change keeps its own cell; a row whose text came from elsewhere
    /// reads the elements of the row that lost it.
    /// </summary>
    [Fact]
    public void AMovedCellTakesTheRowItCameFrom()
    {
        string[] before = { "1,2", "3", "1,2", "4" };
        string[] after = { "4", "3", "1,2", "1,2" };
        IReadOnlyDictionary<int, int> from =
            SettledCells.SourceRows(row => before[row], row => after[row], new[] { 0, 2, 3 });

        Assert.Equal(3, from[0]);
        Assert.Equal(0, from[3]);
        Assert.False(from.ContainsKey(1));
        Assert.False(from.ContainsKey(2));
    }
}
