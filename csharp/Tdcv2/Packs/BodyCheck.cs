using System;
using System.Collections.Generic;
using System.Linq;
using Tdcv2.Errors;
using Tdcv2.Parser;

namespace Tdcv2.Packs;

/// <summary>A pack body held to the rules of a config.</summary>
/// <remarks>
/// A body is read by the same engine as the <c>&lt;env&gt;</c> of a config, and a mistake in it
/// costs the same: <c>lenght="4"</c> was dropped without a word, and <c>value="9..x"</c> stopped the
/// run with a message that did not say which file to open. So the body is checked as the config it
/// would be.
/// </remarks>
internal static class BodyCheck
{
    /// <summary>A body is not a whole config, and these say only that.</summary>
    private static readonly IReadOnlySet<string> NotAboutABody = new HashSet<string>(StringComparer.Ordinal)
    {
        "<data> is not allowed directly inside <env>",
        "unknown child of <env>: \"<valid>\"",
    };

    /// <summary>What a pack draws from is followed by PackReach, which names the chain of packs.</summary>
    private static readonly IReadOnlySet<string> AboutAnotherPack =
        new HashSet<string>(StringComparer.Ordinal) { "TDC071", "TDC170", "TDC217" };

    /// <summary>The first thing a config with this body in it would be refused for.</summary>
    internal static string? Fault(DataPacks packs, DataPacks.Entry entry, string? locale)
    {
        if (entry.Body is not { } body)
        {
            return null;
        }

        string config = body.Single is not null
            ? $"<env count=\"1\"><sequence name=\"value\">{entry.Generator}</sequence></env>{Block("")}"
            : $"<env count=\"1\" inject={Quoted(body.Inject)}>{entry.Generator}</env>{Block(body.Output)}";
        Diagnostic? first = Validation.Validator
            .Validate(TdcParserFacade.Parse($"<tdc>{config}</tdc>").Tree, null, packs, null, locale, null)
            .Where(d => d.Severity == Severity.Error
                && !AboutAnotherPack.Contains(d.Code)
                && !NotAboutABody.Contains(d.Message))
            .OrderBy(d => d.Line)
            .ThenBy(d => d.Column)
            .FirstOrDefault();
        if (first is null)
        {
            return null;
        }

        string near = string.IsNullOrEmpty(first.Suggestion) ? "" : ": " + first.Suggestion;
        return $"generator \"{entry.Address}\" ({entry.File}): {first.Message}{near}";
    }

    private static string Block(string output) => $"<block><line><data>{output}</data></line></block>";

    private static string Quoted(string text) => text.Contains('"') ? $"'{text}'" : $"\"{text}\"";
}
