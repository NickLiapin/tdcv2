namespace Tdcv2.Tests;

/// <summary>
/// A pack body's <c>_total</c> and <c>_last</c> under a subset speak for the run, on every engine.
/// </summary>
/// <remarks>
/// A body that apportions a share is built over every population index its column reaches. Under a
/// subset that span is neither the run nor the subset, and the in-memory engine used to report it
/// as <c>_total</c> where the streaming engines, which build the body over the run, reported the
/// run's count. This cannot be a shared case — it needs a pack written for it — so it is the C#
/// port of the block in <c>typescript/test/data-pack/generator.test.ts</c>.
/// </remarks>
public sealed class PackBodyBuiltinsTest : IDisposable
{
    private const string Subject =
        "<sequence name=\"G\"><gen type=\"text\" value=\"a,b\" percent=\"50,50\"/></sequence>";

    private const string Tick = "<gen type=\"template\" value=\"common.demo.tick\"/>";

    private static readonly Dictionary<string, string> Shapes = new(StringComparer.Ordinal)
    {
        ["a parent= child"] = $"{Subject}<sequence name=\"T\" parent=\"G.a\">{Tick}</sequence>",
        ["a switch case"] =
            $"{Subject}<switch name=\"T\" on=\"G\"><case is=\"a\">{Tick}</case>"
            + "<default><gen type=\"text\" value=\"-\"/></default></switch>",
        ["a mix case"] =
            $"{Subject}<mix name=\"T\" percent=\"30,70\"><case>{Tick}</case>"
            + "<case><gen type=\"text\" value=\"-\"/></case></mix>",
        ["an if= branch"] =
            $"{Subject}<sequence name=\"T\"><gen if=\"G == 'a'\" type=\"template\" value=\"common.demo.tick\"/>"
            + "<gen type=\"text\" value=\"-\"/></sequence>",
        ["the whole run"] = $"{Subject}<sequence name=\"T\">{Tick}</sequence>",
    };

    private readonly string _root;

    public PackBodyBuiltinsTest()
    {
        _root = Path.Combine(Path.GetTempPath(), "tdc-gen-builtins-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "common", "demo"));
        File.WriteAllText(
            Path.Combine(_root, "common", "demo", "tick.tdc"),
            string.Join(
                "\n",
                "---",
                "address: common.demo.tick",
                "generator: tdc",
                "---",
                "<sequence name=\"s\"><gen type=\"text\" value=\"x,y\" percent=\"50,50\"/></sequence>",
                "<data>${{s}}${{_count}}/${{_total}}:${{_last}}</data>"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind costs nothing; failing the test over it would.
        }
    }

    public static IEnumerable<object[]> ShapeNames() => Shapes.Keys.Select(k => new object[] { k });

    private string[] Render(string body, string mode) =>
        new Tdc(new Tdc.Options
        {
            ConfigString =
                $"<tdc><env count=\"20\" seed=\"d5\" local=\"en\" inject=\"${{{{%}}}}\" {mode}>{body}</env>"
                + "<block><line><data>${{T}}</data></line></block></tdc>",
            DataPaths = new[] { _root },
        }).ToString().Split('\n').Where(l => l.Length > 0).ToArray();

    [Theory]
    [MemberData(nameof(ShapeNames))]
    public void EveryEnginePrintsTheRunsTotal(string name)
    {
        string body = Shapes[name];
        string[] memory = Render(body, "mode=\"memory\"");
        Assert.Equal(memory, Render(body, "mode=\"stream\""));
        Assert.Equal(memory, Render(body, "engine=\"3\""));
        string[] ticks = memory.Where(v => v != "-").ToArray();
        Assert.NotEmpty(ticks);
        foreach (string tick in ticks)
        {
            Assert.Matches(@"^[xy]\d+/20:(true|false)$", tick);
        }
    }
}
