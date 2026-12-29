using System;

namespace Tdcv2.Format;

/// <summary>
/// A text the way it reads, whichever editor saved it: no byte order mark, lines ending in
/// <c>\n</c>.
/// </summary>
/// <remarks>
/// One config and one seed are one output. An editor on Windows ends lines with <c>\r\n</c> and may
/// put a byte order mark in front, neither of which anybody typed or can see. The <c>\r</c> went
/// into the output wherever a <c>&lt;data&gt;</c> or a quoted CSV field spanned lines.
/// </remarks>
internal static class PlainText
{
    public static string Of(string raw)
    {
        string text = raw.StartsWith('\uFEFF') ? raw[1..] : raw;
        return text.Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
