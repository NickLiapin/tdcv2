using System.Text.RegularExpressions;
using Tdcv2.Model;
using Tdcv2.Parser;

namespace Tdcv2.Packs;

/// <summary>
/// What a pack generator's body holds: every <c>&lt;gen&gt;</c> and <c>&lt;mix&gt;</c> in it,
/// wherever it is written, every text it interpolates, and every name such a text may use.
/// </summary>
/// <remarks>
/// A <c>&lt;gen type="template"&gt;</c> inside a <c>&lt;case&gt;</c> draws from the very same list
/// as one at the top of a sequence, and a <c>percent=</c> there keeps a share all the same. Each
/// rule that used to walk the body for itself missed a different shape, so there is one walk and
/// every rule reads it.
/// </remarks>
internal static class BodyWalk
{
    /// <summary>Every <c>&lt;gen&gt;</c>: a sequence's own, a field, a joined part, an <c>if=</c> branch, one in a case.</summary>
    internal static IEnumerable<Gen> GensOf(SequenceSpec spec)
    {
        if (spec.Gen is not null)
        {
            yield return spec.Gen;
        }

        foreach (Field field in spec.Fields ?? Array.Empty<Field>())
        {
            yield return field.Gen;
        }

        foreach (Item item in spec.Items ?? Array.Empty<Item>())
        {
            if ((item.Gen ?? item.Field?.Gen) is { } gen)
            {
                yield return gen;
            }
        }

        foreach (Branch branch in spec.Branches ?? Array.Empty<Branch>())
        {
            yield return branch.Gen;
        }

        foreach (CasePart part in PartsOf(spec))
        {
            if (part.Gen is not null)
            {
                yield return part.Gen;
            }
        }
    }

    /// <summary>Every <c>&lt;mix&gt;</c>: the sequence itself, and one inside a case.</summary>
    internal static IEnumerable<Mix> MixesOf(SequenceSpec spec) =>
        new[] { spec.Mix }.Concat(PartsOf(spec).Select(part => part.Mix)).OfType<Mix>();

    /// <summary>Every <c>&lt;switch&gt;</c>: the sequence itself, and one inside a case.</summary>
    internal static IEnumerable<Switch> SwitchesOf(SequenceSpec spec) =>
        new[] { spec.SwitchSpec }.Concat(PartsOf(spec).Select(part => part.SwitchSpec)).OfType<Switch>();

    /// <summary>Every <c>&lt;data&gt;</c> text written in a case, which interpolates as the output does.</summary>
    internal static IEnumerable<string> CaseTextsOf(SequenceSpec spec) =>
        PartsOf(spec).Select(part => part.Text).OfType<string>();

    /// <summary>
    /// The attributes of a <c>&lt;gen&gt;</c> that never name a column. Any other may:
    /// <c>missing_when=</c>, <c>of=</c>, <c>plus=</c>, and every parameter of a distribution, which
    /// takes an expression.
    /// </summary>
    private static bool IsOwn(string attribute) => attribute is "type" or "name" or "value" or "comment";

    /// <summary>Every name a <c>&lt;compute&gt;</c> or a <c>&lt;valid&gt;</c> tree asks for with <c>&lt;field name="…"&gt;</c>.</summary>
    internal static IEnumerable<string> FieldNamesIn(TDCParser.OpenCloseElementContext node)
    {
        foreach (TDCParser.ElementContext child in node.content().element())
        {
            TDCParser.OpenCloseElementContext? open = child.openCloseElement();
            TDCParser.SelfClosingElementContext? closed = child.selfClosingElement();
            string? tag = open?.name.Text ?? closed?.name.Text;
            if (tag == "field"
                && ConfigBuilder.Attributes(open?.attr() ?? closed!.attr())
                    .TryGetValue("name", out string? name))
            {
                yield return name;
            }

            foreach (string inner in open is null ? Enumerable.Empty<string>() : FieldNamesIn(open))
            {
                yield return inner;
            }
        }
    }

    /// <summary>Every text of a sequence that names columns as an expression does, without a marker.</summary>
    internal static IEnumerable<string> ColumnTextsOf(SequenceSpec spec) =>
        new[] { spec.Parent }
            .Concat(spec.Compute is TDCParser.OpenCloseElementContext tree
                ? FieldNamesIn(tree)
                : Enumerable.Empty<string>())
            .Concat((spec.Branches ?? Array.Empty<Branch>()).Select(branch => branch.IfExpr))
            .Concat(SwitchesOf(spec).Select(body => body.On))
            .Concat(GensOf(spec).SelectMany(gen =>
                gen.Attrs.Where(attr => !IsOwn(attr.Key)).Select(attr => attr.Value)))
            .OfType<string>();

    /// <summary>Is <paramref name="name"/> written in <paramref name="text"/> as a word of its own?</summary>
    internal static bool Mentions(string text, string name) =>
        name.Length > 0
        && Regex.IsMatch(
            text, @"(?<![\p{L}\p{N}_])" + Regex.Escape(name) + @"(?![\p{L}\p{N}_])",
            RegexOptions.CultureInvariant);

    /// <summary>The names an interpolation may use, and the fields of the sequences that are only fields.</summary>
    /// <param name="Known">Every name a text may print.</param>
    /// <param name="Valueless">
    /// A compound sequence has no value of its own: <c>${{Person}}</c> names it and prints nothing.
    /// </param>
    internal sealed record Names(
        IReadOnlySet<string> Known, IReadOnlyDictionary<string, IReadOnlyList<string>> Valueless);

    internal static Names NamesOf(IReadOnlyList<SequenceSpec> specs)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        var valueless = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (SequenceSpec spec in specs)
        {
            List<string> fields = (spec.Fields ?? Array.Empty<Field>()).Select(f => f.Name)
                .Concat((spec.Items ?? Array.Empty<Item>())
                    .Select(i => i.Field?.Name ?? i.ConstantName).OfType<string>())
                .Concat((spec.Constants ?? Array.Empty<ConstantField>()).Select(c => c.Name))
                .ToList();
            known.UnionWith(fields.Select(field => spec.Name + "." + field));
            if (spec.Fields is not null
                || (spec.Items is not null && !spec.Items.Any(IsPartOfTheValue)))
            {
                valueless[spec.Name] = fields;
            }
            else
            {
                known.Add(spec.Name);
            }

            // A column of its own, saying which rows were made anomalous.
            known.UnionWith(GensOf(spec).Select(gen => gen.Attr("anomaly_flag"))
                .Concat(MixesOf(spec).Select(mix => mix.Flag))
                .Select(flag => (flag ?? "").Trimmed())
                .Where(flag => flag.Length > 0));
        }

        return new Names(known, valueless);
    }

    /// <summary>A part with no name: it is joined into the sequence's own value.</summary>
    private static bool IsPartOfTheValue(Item item) =>
        item.Field is null && item.ConstantName is null;

    /// <summary>Every part of every case of the sequence, at any depth.</summary>
    private static IEnumerable<CasePart> PartsOf(SequenceSpec spec) =>
        PartsOf(spec.Mix).Concat(PartsOf(spec.SwitchSpec));

    private static IEnumerable<CasePart> PartsOf(Mix? mix) =>
        (mix?.Cases ?? Array.Empty<Case>()).SelectMany(PartsOf);

    private static IEnumerable<CasePart> PartsOf(Switch? body) =>
        (body?.Entries ?? Array.Empty<SwitchEntry>()).Select(entry => entry.Value)
        .Concat(new[] { body?.Fallback }.OfType<Case>())
        .SelectMany(PartsOf);

    private static IEnumerable<CasePart> PartsOf(Case body)
    {
        foreach (CasePart part in body.Parts)
        {
            yield return part;
            foreach (CasePart inner in PartsOf(part.Mix).Concat(PartsOf(part.SwitchSpec)))
            {
                yield return inner;
            }
        }
    }
}
