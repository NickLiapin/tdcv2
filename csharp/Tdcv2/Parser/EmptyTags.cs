using Antlr4.Runtime;
using Antlr4.Runtime.Tree;

namespace Tdcv2.Parser;

/// <summary>
/// <c>&lt;line/&gt;</c> is <c>&lt;line&gt;&lt;/line&gt;</c>: a tag that holds other tags and holds none.
/// </summary>
/// <remarks>
/// <para>
/// The grammar has two productions for an element, with a body and without one, and everything after
/// the parser asks for the one with a body — so an empty container written the short way was
/// nobody's. In <c>&lt;block&gt;</c> it was refused beside a note that says a <c>&lt;line&gt;</c>
/// belongs there; in a fixture, or as a <c>&lt;mix/&gt;</c> or a <c>&lt;pool/&gt;</c> under
/// <c>&lt;env&gt;</c>, it vanished without a word. Rewriting it once, right after the parse, is what
/// keeps every later reader from having to know that there are two spellings.
/// </para>
/// <para>
/// Not rewritten, because they have an answer of their own: <c>&lt;env/&gt;</c> and
/// <c>&lt;block/&gt;</c> (TDC014), <c>&lt;sequence/&gt;</c> (TDC036), and <c>&lt;gen/&gt;</c>, which
/// is a leaf. A <c>&lt;compute&gt;</c> is not entered — its tags are a language of their own. The
/// formatter reads tokens and prints the spelling the author chose.
/// </para>
/// </remarks>
internal static class EmptyTags
{
    /// <summary>The tags whose self-closing form means the same as an empty body.</summary>
    private static readonly HashSet<string> Containers = new(StringComparer.Ordinal)
    {
        "line", "group", "case", "default", "mix", "switch", "pool", "uniq", "distinct",
    };

    /// <summary>Give every self-closed container under <paramref name="root"/> an empty body.</summary>
    internal static void Open(ParserRuleContext root)
    {
        if (root.children is null)
        {
            return;
        }

        for (int i = 0; i < root.children.Count; i++)
        {
            IParseTree child = root.children[i];
            if (child is TDCParser.SelfClosingElementContext tag
                && root is TDCParser.ElementContext parent)
            {
                if (Containers.Contains(tag.name?.Text ?? ""))
                {
                    root.children[i] = Opened(tag, parent);
                }
            }
            else if (child is ParserRuleContext inner
                && !(child is TDCParser.OpenCloseElementContext open && open.name?.Text == "compute"))
            {
                Open(inner);
            }
        }
    }

    /// <summary>The same tag at the same place in the source, as an element with nothing in it.</summary>
    private static TDCParser.OpenCloseElementContext Opened(
        TDCParser.SelfClosingElementContext tag, TDCParser.ElementContext parent)
    {
        var open = new TDCParser.OpenCloseElementContext(parent, tag.invokingState)
        {
            name = tag.name,
            Start = tag.Start,
            Stop = tag.Stop,
            children = new List<IParseTree>(tag.children),
        };
        open.AddChild(new TDCParser.ContentContext(open, tag.invokingState)
        {
            Start = tag.Stop,
            Stop = tag.Stop,
        });
        return open;
    }
}
