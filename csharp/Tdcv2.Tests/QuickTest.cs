using System.Collections.Generic;
using System.Linq;
using Tdcv2.Packs;
using Tdcv2.Quick;
using Xunit;

namespace Tdcv2.Tests;

/// <summary>
/// The quick API: one value, one call, no config.
/// </summary>
/// <remarks>
/// The values are pinned to the TypeScript implementation's, not merely to themselves. That is
/// the point of the feature existing here at all — a name in a C# unit test and a name in a
/// TypeScript fixture should come from the same list, in the same order, under the same seed.
/// The constants below were read out of the published npm package.
/// </remarks>
public class QuickTest
{
    private static dynamic Demo() => Quick.Quick.Seed("demo").locale("en");

    [Fact]
    public void AgreesWithTheTypeScriptImplementation()
    {
        dynamic demo = Demo();
        Assert.Equal("Harris", demo.person.lastName());
        Assert.Equal("Arthur", demo.person.male.firstName());
        Assert.Equal("Logistics", demo.company.industry());
        Assert.Equal("3ff6ff76-6ea7-4fad-8b99-3075a14cc7e9", demo.common.id.uuid());
        Assert.Equal("DE62299399441396459682", demo.common.finance.iban());
        Assert.Equal("699209702", demo.country.usa.docs.ssn());
    }

    [Fact]
    public void ACallTakesTheNextValueRatherThanReRenderingRowOne()
    {
        // The bug this prevents: a call that means "render one row" returns the same value
        // forever, so a loop of calls produces one name repeated.
        dynamic demo = Demo();
        var drawn = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            drawn.Add(demo.person.lastName());
        }

        Assert.Equal(new[] { "Harris", "Hall", "Matthews", "Mathews", "Snyder" }, drawn);
    }

    [Fact]
    public void ManyIsTheSameStreamAsRepeatedCalls()
    {
        dynamic demo = Demo();
        IReadOnlyList<string> five = demo.person.lastName.many(5);
        Assert.Equal(new[] { "Harris", "Hall", "Matthews", "Mathews", "Snyder" }, five);
    }

    [Fact]
    public void AddressesDrawIndependentlyOfEachOther()
    {
        // Two addresses are two streams: reading one must not advance the other.
        dynamic demo = Demo();
        demo.company.industry();
        demo.company.industry();
        Assert.Equal("Harris", demo.person.lastName());
    }

    [Fact]
    public void TheStreamContinuesPastOneBatch()
    {
        // BatchRows values come from one underlying run; the next batch reopens under a derived
        // seed. That boundary is where two implementations drift, so these four straddle it and
        // are pinned to the TypeScript output.
        dynamic batch = Quick.Quick.Seed("batch").locale("en");
        IReadOnlyList<string> many = batch.person.lastName.many(QuickDraw.BatchRows + 88);
        Assert.Equal(QuickDraw.BatchRows + 88, many.Count);
        Assert.Equal(new[] { "Middleton", "Jordan", "Villegas", "Brown" }, many.Skip(510).Take(4));
    }

    [Fact]
    public void SeedAndLocaleReturnANewObject()
    {
        // Two tests must be able to hold two seeds at once without either leaking into the other.
        dynamic one = Quick.Quick.Seed("a").locale("en");
        dynamic two = Quick.Quick.Seed("b").locale("en");
        string firstOfOne = one.person.lastName();
        Assert.NotEqual(firstOfOne, (string)two.person.lastName());

        // The stream belongs to the OBJECT, not to the seed.
        Assert.NotEqual(firstOfOne, (string)one.person.lastName());
        Assert.Equal(firstOfOne, (string)Quick.Quick.Seed("a").locale("en").person.lastName());
    }

    [Fact]
    public void TheLocaleDecidesWhatABareAddressMeans()
    {
        string english = Quick.Quick.Seed("l").locale("en").person.lastName();
        Assert.All(english, c => Assert.True(c < 128));
    }

    [Fact]
    public void AGeneratorTakesABareValueString()
    {
        Assert.Equal("66", Quick.Quick.Seed("demo").gen.number("18..80"));
        Assert.Equal(
            new[] { "332", "591", "349", "665" },
            (IReadOnlyList<string>)Quick.Quick.Seed("x").gen.number.many(4, "1..1000"));
    }

    [Fact]
    public void AMisspelledAddressNamesTheNearestOne()
    {
        var draw = new QuickDraw("e", "en");
        var caught = Assert.Throws<TdcQuickException>(() =>
            draw.Draw("template", new Dictionary<string, string> { ["value"] = "usa.docs.sn" }, 1));
        Assert.Contains("Did you mean \"usa.docs.ssn\"", caught.Message);
    }

    [Fact]
    public void AMissingPackSaysSoInsteadOfProposingAnotherLanguage()
    {
        // A build carries common/en/usa; the rest are downloaded. Answering
        // `x-pseudo.person.lastName` with "did you mean en.person.lastName?" offers English to
        // someone who asked for a language nobody has installed.
        var draw = new QuickDraw("m", "en");
        var caught = Assert.Throws<TdcQuickException>(() =>
            draw.Draw(
                "template",
                new Dictionary<string, string> { ["value"] = "x-pseudo.person.lastName" },
                1));
        Assert.Contains("\"x-pseudo\" pack is not installed", caught.Message);
        Assert.Contains("tdcv2 pack add x-pseudo", caught.Message);
        Assert.DoesNotContain("Did you mean", caught.Message);
    }

    [Fact]
    public void ACountThatIsNotAPositiveWholeNumber()
    {
        var draw = new QuickDraw("c", "en");
        Assert.Throws<TdcQuickException>(() =>
            draw.Draw("template", new Dictionary<string, string> { ["value"] = "person.lastName" }, 0));
    }

    [Fact]
    public void NoBundledAddressCollidesWithAReservedName()
    {
        // The API answers to these words, so a pack category called one of them would be
        // unreachable. This says so when the pack is added rather than when a user cannot
        // reach it.
        IReadOnlyCollection<string> addresses = DataPacks.Discover().AddressList();
        var roots = addresses.Select(a => a.Split('.')[0]).ToHashSet();
        foreach (string reserved in Quick.Quick.ReservedRootNames)
        {
            if (reserved is "lang" or "country")
            {
                continue;
            }

            Assert.DoesNotContain(reserved, roots);
        }

        var segments = addresses.SelectMany(a => a.Split('.')).ToHashSet();
        foreach (string reserved in Quick.Quick.ReservedPathNames)
        {
            Assert.DoesNotContain(reserved, segments);
        }
    }

    /// <summary>
    /// The one file all five implementations answer to.
    /// </summary>
    /// <remarks>
    /// The constants above say what the values are; this says that the OTHER FOUR agree, because
    /// every implementation reads this same file. It is generated from the reference, so a change
    /// to the batch size, the derived seed or the synthesised config shows up here in whichever
    /// implementation made it — rather than in a user's diff six months later.
    /// </remarks>
    [Fact]
    public void MatchesTheSharedQuickVectors()
    {
        string path = System.IO.Path.Combine(PrngVectorsTest.FixturesDir(), "quick-vectors.json");
        using System.Text.Json.JsonDocument document =
            System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(path));
        System.Text.Json.JsonElement root = document.RootElement;

        Assert.Equal(QuickDraw.BatchRows, root.GetProperty("batchRows").GetInt32());

        foreach (System.Text.Json.JsonElement c in root.GetProperty("addresses").EnumerateArray())
        {
            string seed = c.GetProperty("seed").GetString()!;
            string locale = c.GetProperty("locale").GetString()!;
            string address = c.GetProperty("address").GetString()!;
            int count = c.GetProperty("count").GetInt32();
            var expected = c.GetProperty("expected").EnumerateArray()
                .Select(v => v.GetString()!).ToList();

            var draw = new QuickDraw(seed, locale);
            IReadOnlyList<string> drawn = draw.Draw(
                "template",
                new Dictionary<string, string> { ["value"] = address },
                count);
            Assert.Equal(expected, drawn);
        }

        // Walked one member at a time, the way a caller writes it: where an address starts is
        // decided by the root of the API, which the address vectors never go through.
        foreach (System.Text.Json.JsonElement c in root.GetProperty("paths").EnumerateArray())
        {
            var expected = c.GetProperty("expected").EnumerateArray()
                .Select(v => v.GetString()!).ToList();
            dynamic node = Walk(c);
            Assert.Equal(expected, (IReadOnlyList<string>)node.many(c.GetProperty("count").GetInt32()));
        }

        foreach (System.Text.Json.JsonElement c in root.GetProperty("pathDiagnostics").EnumerateArray())
        {
            dynamic node = Walk(c);
            TdcQuickException caught = Assert.Throws<TdcQuickException>(() => { _ = node.many(1); });
            Assert.Equal(c.GetProperty("message").GetString(), caught.Message);
        }

        foreach (System.Text.Json.JsonElement c in root.GetProperty("diagnostics").EnumerateArray())
        {
            string name = c.GetProperty("name").GetString()!;
            var attrs = new Dictionary<string, string>(System.StringComparer.Ordinal)
            {
                ["value"] = c.GetProperty("address").GetString()!,
            };
            if (c.TryGetProperty("attrs", out System.Text.Json.JsonElement given))
            {
                foreach (System.Text.Json.JsonProperty a in given.EnumerateObject())
                {
                    attrs[a.Name] = a.Value.GetString()!;
                }
            }

            var draw = new QuickDraw(
                c.GetProperty("seed").GetString()!, c.GetProperty("locale").GetString());
            string message = Assert.ThrowsAny<Exception>(() => draw.Draw("template", attrs, 1)).Message;
            if (c.GetProperty("verbatim").GetBoolean())
            {
                Assert.True(c.GetProperty("message").GetString() == message, $"{name}: {message}");
                continue;
            }

            foreach (System.Text.Json.JsonElement part in c.GetProperty("contains").EnumerateArray())
            {
                Assert.True(message.Contains(part.GetString()!), $"{name}: {message}");
            }

            foreach (System.Text.Json.JsonElement part in c.GetProperty("absent").EnumerateArray())
            {
                Assert.False(message.Contains(part.GetString()!), $"{name}: {message}");
            }
        }

        foreach (System.Text.Json.JsonElement c in root.GetProperty("generators").EnumerateArray())
        {
            string seed = c.GetProperty("seed").GetString()!;
            string type = c.GetProperty("type").GetString()!;
            int count = c.GetProperty("count").GetInt32();
            var attrs = new Dictionary<string, string>(System.StringComparer.Ordinal);
            foreach (System.Text.Json.JsonProperty a in c.GetProperty("attrs").EnumerateObject())
            {
                attrs[a.Name] = a.Value.GetString()!;
            }

            var expected = c.GetProperty("expected").EnumerateArray()
                .Select(v => v.GetString()!).ToList();
            Assert.Equal(expected, new QuickDraw(seed, null).Draw(type, attrs, count));
        }
    }

    private static System.Text.Json.JsonElement Vectors(string name) => System.Text.Json.JsonDocument
        .Parse(System.IO.File.ReadAllText(
            System.IO.Path.Combine(PrngVectorsTest.FixturesDir(), "quick-vectors.json")))
        .RootElement.GetProperty(name);

    /// <summary>A number of the fixture as a number, a boolean as a boolean.</summary>
    private static object Written(System.Text.Json.JsonElement value) => value.ValueKind switch
    {
        System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonValueKind.False => false,
        System.Text.Json.JsonValueKind.Number => value.TryGetInt32(out int whole) ? whole : value.GetDouble(),
        _ => value.GetString()!,
    };

    [Fact]
    public void ANumberAndABooleanAreTheTextAConfigHas()
    {
        foreach (System.Text.Json.JsonElement c in Vectors("written").EnumerateArray())
        {
            object argument = c.TryGetProperty("attrs", out System.Text.Json.JsonElement attrs)
                ? attrs.EnumerateObject().ToDictionary(a => a.Name, a => Written(a.Value))
                : Written(c.GetProperty("value"));
            dynamic seeded = Quick.Quick.Tdc.seed(Written(c.GetProperty("seed")));
            int count = c.GetProperty("count").GetInt32();
            IReadOnlyList<string> drawn = c.GetProperty("type").GetString() switch
            {
                "number" => seeded.gen.number.many(count, argument),
                "increment" => seeded.gen.increment.many(count, argument),
                _ => seeded.gen.text.many(count, argument),
            };
            Assert.Equal(c.GetProperty("expected").EnumerateArray().Select(v => v.GetString()!), drawn);
        }
    }

    [Fact]
    public void AValueNoConfigCanHoldIsRefusedByName()
    {
        dynamic tdc = Quick.Quick.Tdc;
        TdcQuickException list = Assert.Throws<TdcQuickException>(
            () => { _ = tdc.gen.number(new[] { 1, 2 }); });
        Assert.Contains("value takes text, a number, true or false, not a", list.Message);
        var given = new Dictionary<string, object?> { ["value"] = "1..9", ["length"] = double.NaN };
        TdcQuickException none = Assert.Throws<TdcQuickException>(() => { _ = tdc.gen.number(given); });
        Assert.Contains("length takes text, a number, true or false, not NaN", none.Message);
        given["length"] = null;
        Assert.NotEmpty((string)tdc.gen.number(given));
    }

    [Fact]
    public void TheAdviceNamesThePackThatHoldsTheLanguage()
    {
        System.Text.Json.JsonElement rule = Vectors("missingPacks");
        List<string> known = rule.GetProperty("known").EnumerateArray().Select(v => v.GetString()!).ToList();
        foreach (System.Text.Json.JsonElement c in rule.GetProperty("cases").EnumerateArray())
        {
            Assert.Equal(
                c.GetProperty("pack").GetString(),
                QuickDraw.UninstalledPack(
                    c.GetProperty("address").GetString()!, c.GetProperty("locale").GetString()!, known));
        }
    }

    private static object Walk(System.Text.Json.JsonElement c)
    {
        object node = Quick.Quick.Seed(c.GetProperty("seed").GetString()!)
            .locale(c.GetProperty("locale").GetString()!);
        foreach (string segment in c.GetProperty("path").GetString()!.Split('.'))
        {
            var binder = Microsoft.CSharp.RuntimeBinder.Binder.GetMember(
                Microsoft.CSharp.RuntimeBinder.CSharpBinderFlags.None,
                segment,
                typeof(QuickTest),
                new[]
                {
                    Microsoft.CSharp.RuntimeBinder.CSharpArgumentInfo.Create(
                        Microsoft.CSharp.RuntimeBinder.CSharpArgumentInfoFlags.None, null),
                });
            var site = System.Runtime.CompilerServices.CallSite<
                System.Func<System.Runtime.CompilerServices.CallSite, object, object>>.Create(binder);
            node = site.Target(site, node);
        }

        return node;
    }

    [Fact]
    public void AnEmptySeedIsNoSeed()
    {
        dynamic one = Quick.Quick.Seed(""), two = Quick.Quick.Tdc.seed("");
        Assert.NotEqual((string)one.gen.number("1..1000000000"), (string)two.gen.number("1..1000000000"));
    }

    [Fact]
    public void ThreadsThatShareAStreamGetEveryValueOnce()
    {
        var draw = new QuickDraw("threads", null);
        var one = new Dictionary<string, string> { ["value"] = "1" };
        var got = new System.Collections.Concurrent.ConcurrentBag<int>();
        System.Threading.Tasks.Parallel.For(
            0, 20_000, _ => got.Add(int.Parse(draw.Draw("increment", one, 1)[0])));
        Assert.Equal(Enumerable.Range(1, 20_000), got.OrderBy(value => value));
    }
}
