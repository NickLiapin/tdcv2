using Tdcv2.Format;

namespace Tdcv2.Compute;

/// <summary>
/// Can a <c>&lt;compute&gt;</c> tree come out as an empty text on some row? Asked by a typed output,
/// which has to know before the first row whether the column holds blanks.
/// </summary>
public static partial class Compute
{
    /// <summary>
    /// Tags that never hand on an empty text: a number, and the two that only choose — a
    /// <c>&lt;test&gt;</c> between branches, an <c>&lt;index&gt;</c> into a list.
    /// </summary>
    private static readonly HashSet<string> NeverBlank = new(StringComparer.Ordinal)
    {
        "int", "current_index", "length", "add", "multiply", "subtract", "mod", "divide",
        "to_number", "test", "index",
    };

    /// <summary>
    /// Answered from the tree alone: <paramref name="blank"/> says which columns can be empty.
    /// </summary>
    internal static bool CanBeBlank(
        TDCParser.OpenCloseElementContext computeEl, Func<string, bool> blank) =>
        SlotCanBeBlank(Elements(computeEl.content()), blank, new Dictionary<string, bool>());

    /// <summary>
    /// What a tag holds: <c>&lt;let&gt;</c> bindings, then the expression that is its value, or its
    /// branches.
    /// </summary>
    private static bool SlotCanBeBlank(
        IReadOnlyList<TDCParser.ElementContext> children,
        Func<string, bool> blank,
        IReadOnlyDictionary<string, bool> outer)
    {
        var vars = new Dictionary<string, bool>(outer, StringComparer.Ordinal);
        bool result = false;
        foreach (TDCParser.ElementContext child in children)
        {
            if (NodeName(child) == "let")
            {
                Node let = ToNode(child);
                vars[let.Attrs.GetValueOrDefault("name", "")] =
                    SlotCanBeBlank(let.Children, blank, vars);
            }
            else
            {
                result |= TagCanBeBlank(child, blank, vars);
            }
        }

        return result;
    }

    private static bool TagCanBeBlank(
        TDCParser.ElementContext element,
        Func<string, bool> blank,
        IReadOnlyDictionary<string, bool> vars)
    {
        string name = NodeName(element);
        if (name.Length == 0 || NeverBlank.Contains(name))
        {
            return false;
        }

        Node n = ToNode(element);
        bool Inside() => SlotCanBeBlank(n.Children, blank, vars);
        switch (name)
        {
            case "str":
                return n.Attrs.GetValueOrDefault("v", "").Length == 0;
            case "field":
                return blank(n.Attrs.GetValueOrDefault("name", ""));
            case "use":
                return vars.GetValueOrDefault(n.Attrs.GetValueOrDefault("name", ""));
            case "concat":
                return n.Children.All(child => TagCanBeBlank(child, blank, vars));
            case "pad":
                return IntAttr(n, "width", 0) < 1 && Inside();
            case "mask":
            {
                string pattern = n.Attrs.GetValueOrDefault("pattern", "");
                return (Inside() && Mask.Apply(pattern, "").Length == 0)
                    || Mask.Apply(pattern, "x").Length == 0;
            }

            case "slice":
            {
                int? to = n.Attrs.ContainsKey("to") ? IntAttr(n, "to", 0) : null;
                return Inside() || Transforms.Slice("x", IntAttr(n, "from", 0), to).Length == 0;
            }

            case "replace":
                return Inside() || n.Attrs.GetValueOrDefault("to", "").Length == 0;
            // Everything else hands on what is inside it: a case, a list, a branch of a <choose>.
            default:
                return Inside();
        }
    }
}
