using System.Text.RegularExpressions;
using Tdcv2.Engine;
using Tdcv2.Model;
using Tdcv2.Parser;

namespace Tdcv2.Packs;

/// <summary>
/// Which sequences of a pack body a rule reads, and which sequences those read in turn.
/// </summary>
/// <remarks>
/// A <c>&lt;valid&gt;</c> guard that turns a row down can only be answered by drawing again something
/// it reads. Everything else in the body has to stay as it was laid out: a share spread over a
/// hundred rows is exact because of where each value stands, and a value drawn again on its own lands
/// wherever chance puts it.
/// </remarks>
internal static class BodyReads
{
    /// <summary>
    /// The attributes of a <c>&lt;gen&gt;</c> that never name another column. Any other may:
    /// <c>missing_when=</c>, <c>of=</c>, <c>plus=</c>, and every parameter of a distribution, which
    /// takes an expression.
    /// </summary>
    private static bool IsOwn(string attribute) => attribute is "type" or "name" or "value";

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

    /// <summary>Every text of a sequence that may name another one.</summary>
    private static IEnumerable<string> ReadingTexts(SequenceSpec spec) =>
        new[] { spec.Parent }
            .Concat(spec.Compute is TDCParser.OpenCloseElementContext tree
                ? FieldNamesIn(tree)
                : Enumerable.Empty<string>())
            .Concat((spec.Branches ?? Array.Empty<Branch>()).Select(branch => branch.IfExpr))
            .Concat(BodyWalk.SwitchesOf(spec).Select(body => body.On))
            .Concat(BodyWalk.CaseTextsOf(spec))
            .Concat(BodyWalk.GensOf(spec).SelectMany(gen =>
                gen.Attrs.Where(attr => !IsOwn(attr.Key)).Select(attr => attr.Value)))
            .OfType<string>();

    /// <summary>Is <paramref name="name"/> written in <paramref name="text"/> as a word of its own?</summary>
    private static bool Mentions(string text, string name) =>
        name.Length > 0
        && Regex.IsMatch(
            text, @"(?<![\p{L}\p{N}_])" + Regex.Escape(name) + @"(?![\p{L}\p{N}_])",
            RegexOptions.CultureInvariant);

    /// <summary>The names a sequence is read by: its own, and the flag columns written inside it.</summary>
    private static IEnumerable<string> NamesOf(SequenceSpec spec) =>
        BodyWalk.GensOf(spec).Select(gen => gen.Attr("anomaly_flag")).Append(spec.Mix?.Flag)
            .Select(flag => (flag ?? "").Trim()).Where(flag => flag.Length > 0).Prepend(spec.Name);

    /// <summary>Is this column one the sequence builds: its value, a field, a flag, what it drew?</summary>
    internal static bool OwnsColumn(SequenceSpec spec, string column) =>
        column == DrawnValues.Name(spec.Name)
        || NamesOf(spec).Any(name =>
            column == name || column.StartsWith(name + ".", StringComparison.Ordinal));

    private static bool ReadsAny(IReadOnlyList<string> texts, SequenceSpec spec) =>
        NamesOf(spec).Any(name => texts.Any(text => Mentions(text, name)));

    /// <summary>The sequences the texts read, and those they read, however many steps away.</summary>
    internal static IReadOnlySet<SequenceSpec> ReadBy(
        IEnumerable<string> texts, IReadOnlyList<SequenceSpec> specs)
    {
        var read = new HashSet<SequenceSpec>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<IReadOnlyList<string>>();
        pending.Enqueue(texts.ToList());
        while (pending.TryDequeue(out IReadOnlyList<string>? from))
        {
            foreach (SequenceSpec spec in specs)
            {
                if (!read.Contains(spec) && ReadsAny(from, spec))
                {
                    read.Add(spec);
                    pending.Enqueue(ReadingTexts(spec).ToList());
                }
            }
        }

        return read;
    }

    /// <summary>The sequences that read any of the sources, however many steps away: one of them may be there.</summary>
    internal static IReadOnlySet<SequenceSpec> ReadersOf(
        IReadOnlyList<SequenceSpec> sources, IReadOnlyList<SequenceSpec> specs)
    {
        var reached = new HashSet<SequenceSpec>(sources, ReferenceEqualityComparer.Instance);
        var readers = new HashSet<SequenceSpec>(ReferenceEqualityComparer.Instance);

        // One pass is enough: a sequence reads only what is declared above it.
        foreach (SequenceSpec spec in specs)
        {
            List<string> texts = ReadingTexts(spec).ToList();
            if (reached.Any(source => ReadsAny(texts, source)))
            {
                reached.Add(spec);
                readers.Add(spec);
            }
        }

        return readers;
    }
}
