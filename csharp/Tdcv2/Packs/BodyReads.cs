using Tdcv2.Engine;
using Tdcv2.Model;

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
    /// <summary>Every text of a sequence that may name another one.</summary>
    private static IEnumerable<string> ReadingTexts(SequenceSpec spec) =>
        BodyWalk.ColumnTextsOf(spec).Concat(BodyWalk.CaseTextsOf(spec));

    /// <summary>The names a sequence is read by: its own, and the flag columns written inside it.</summary>
    private static IEnumerable<string> NamesOf(SequenceSpec spec) =>
        BodyWalk.GensOf(spec).Select(gen => gen.Attr("anomaly_flag")).Append(spec.Mix?.Flag)
            .Select(flag => (flag ?? "").Trimmed()).Where(flag => flag.Length > 0).Prepend(spec.Name);

    /// <summary>Is this column one the sequence builds: its value, a field, a flag, what it drew?</summary>
    internal static bool OwnsColumn(SequenceSpec spec, string column) =>
        column == DrawnValues.Name(spec.Name)
        || NamesOf(spec).Any(name =>
            column == name || column.StartsWith(name + ".", StringComparison.Ordinal));

    private static bool ReadsAny(IReadOnlyList<string> texts, SequenceSpec spec) =>
        NamesOf(spec).Any(name => texts.Any(text => BodyWalk.Mentions(text, name)));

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
