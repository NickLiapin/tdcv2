using Tdcv2.Format;
using System.Globalization;
using System.Text.RegularExpressions;
using Tdcv2.Errors;

namespace Tdcv2.Validation;

/// <summary>What <c>&lt;env&gt;</c> says about the run as a whole, and what a file may hold at all.</summary>
/// <remarks>
/// <c>engine=</c> and <c>mode=</c> used to be read by the run alone, so <c>engine="4"</c> and
/// <c>mode="fast"</c> were valid configs that stopped with a sentence carrying no code and no line.
/// The run keeps its own check, for callers who render without validating.
/// </remarks>
public sealed partial class Validator
{
    private static readonly string[] EngineWords = { "1", "2", "3" };

    private static readonly string[] ModeWords = { "memory", "disk", "sequential", "stream" };

    /// <summary>How many rows a config without <c>count=</c> makes.</summary>
    private const int DefaultCount = 10;

    /// <summary>Digits, with spaces around them if the author left some: no other script's, no sign but <c>+</c>.</summary>
    private static readonly Regex WholeCount = Whitespace.Pattern(@"^\s*\+?[0-9]+\s*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// How many rows the run makes, whoever says so: <c>--count</c>, <c>&lt;env count=&gt;</c> or neither.
    /// </summary>
    private long _rows = DefaultCount;

    /// <summary><c>&lt;env mode="sequential"&gt;</c> — the one mode <c>prev()</c> works in.</summary>
    private bool _sequential;

    /// <summary><c>&lt;env&gt;</c> names the in-memory engine, by mode or by number.</summary>
    private bool _inMemory;

    /// <summary><c>&lt;env count=&gt;</c>, or null — said as TDC020 — when it is not a whole number.</summary>
    private int? ReadEnvCount(TDCParser.OpenCloseElementContext env, string raw)
    {
        bool whole = WholeCount.IsMatch(raw);
        if (whole
            && int.TryParse(raw.Trimmed(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int count))
        {
            return count;
        }

        (int line, int column) = At(env, "count");
        Error(
            "TDC020",
            whole
                ? $"count \"{raw.Trimmed()}\" is more rows than a run can have — the most is {int.MaxValue}"
                : $"invalid count \"{raw}\" — expected a non-negative integer",
            "",
            line,
            column);
        return null;
    }

    /// <summary>
    /// TDC338 for a word neither attribute knows, and for two attributes that contradict each other.
    /// </summary>
    private void CheckEnvEngine(TDCParser.OpenCloseElementContext? env)
    {
        if (env is null)
        {
            return;
        }

        IReadOnlyDictionary<string, string> attrs = Attributes(env.attr());
        string engine = attrs.GetValueOrDefault("engine") ?? "";
        string mode = attrs.GetValueOrDefault("mode") ?? "";

        // Blank is the same as not written, to the run as well.
        if (mode.Length > 0 && !ModeWords.Contains(mode))
        {
            (int line, int column) = At(env, "mode");
            Error(
                "TDC338",
                $"invalid mode \"{mode}\" — expected \"memory\", \"disk\" or \"sequential\"",
                "disk is the default and picks an engine from the config. memory holds the whole "
                + "run at once; sequential computes rows strictly in order, which is what prev() "
                + "needs.",
                line, column);
        }

        if (engine.Length > 0 && !EngineWords.Contains(engine))
        {
            (int line, int column) = At(env, "engine");
            Error(
                "TDC338",
                $"invalid engine \"{engine}\" — expected \"1\" (in-memory), \"2\" (streaming), "
                + "or \"3\" (exact-on-disk)",
                "Leave engine= out and the run picks one from the config.",
                line, column);
        }
        else if (engine.Length > 0 && mode == "sequential" && engine != "1")
        {
            (int line, int column) = At(env, "engine");
            Error(
                "TDC338",
                $"engine=\"{engine}\" contradicts mode=\"sequential\"",
                "Rows must be computed in order, and only engine 1 does that. Drop one of the two.",
                line, column);
        }

        _sequential = mode == "sequential";
        // `engine=` is read before `mode=`, as the run reads it.
        _inMemory = engine.Length > 0 ? engine == "1" : mode is "memory" or "sequential";
    }

    /// <summary>
    /// The TDC342 of a named engine that cannot build the config, at the attribute that named it.
    /// </summary>
    internal static Diagnostic NamedEngineRefuses(TDCParser.DocumentContext document, string message)
    {
        TDCParser.OpenCloseElementContext tdc = FindElement(document, "tdc")!;
        TDCParser.OpenCloseElementContext env = FindElement(tdc.content(), "env") ?? tdc;
        string by = string.IsNullOrEmpty(Attributes(env.attr()).GetValueOrDefault("engine"))
            ? "mode"
            : "engine";
        (int line, int column) = At(env, by);
        return Diagnostic.Error(
            "TDC342", message,
            $"Leave {by}= out, and the run picks an engine that can build every column.",
            line, column);
    }

    /// <summary>Anything beside the one <c>&lt;tdc&gt;</c> a file holds.</summary>
    /// <remarks>
    /// The run takes one <c>&lt;tdc&gt;</c> and looks no further, so a second one — two configs
    /// pasted into one file — was dropped whole, and so was an <c>&lt;env&gt;</c> left outside the
    /// tag, both from a file <c>check</c> called valid.
    /// </remarks>
    private void CheckOneTdc(
        TDCParser.DocumentContext document, TDCParser.OpenCloseElementContext tdc)
    {
        foreach (TDCParser.ElementContext child in document.element())
        {
            Antlr4.Runtime.ParserRuleContext? node = child.openCloseElement()
                ?? (Antlr4.Runtime.ParserRuleContext?)child.selfClosingElement()
                ?? child.dataElement() ?? (Antlr4.Runtime.ParserRuleContext?)child.mapElement();
            if (node is null || ReferenceEquals(node, tdc))
            {
                continue;
            }

            string name = child.openCloseElement()?.name?.Text
                ?? child.selfClosingElement()?.name?.Text
                ?? (child.dataElement() is not null ? "data" : "map");
            if (name == "tdc")
            {
                Error(
                    "TDC270",
                    "the file holds more than one <tdc> — only one is read, and this one is "
                    + "discarded whole",
                    "Put it in a file of its own, or move its columns and lines into the other "
                    + "<tdc>.",
                    node.Start.Line, node.Start.Column);
            }
            else
            {
                Error(
                    "TDC013",
                    $"<{name}> stands outside <tdc>, where nothing reads it",
                    $"A file holds one <tdc>, with everything inside it. Move <{name}> into it.",
                    node.Start.Line, node.Start.Column);
            }
        }
    }
}
