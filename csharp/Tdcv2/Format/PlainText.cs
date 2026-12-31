using System;
using System.IO;
using System.Text;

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
    private static readonly UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    /// <summary>The text of a file in the one encoding TDC reads.</summary>
    /// <remarks>
    /// Decoded anyway, a file in another encoding loses every letter outside ASCII, so it is
    /// refused by name, in the same words in all five implementations.
    /// </remarks>
    public static string Read(string path) => Decode(File.ReadAllBytes(path), path);

    /// <summary>The same for a file that has been read already.</summary>
    public static string Decode(byte[] bytes, string path)
    {
        try
        {
            return Of(Strict.GetString(bytes));
        }
        catch (DecoderFallbackException e)
        {
            throw new ArgumentException(
                $"\"{path}\" is not UTF-8 text — save it as UTF-8 and run again", e);
        }
    }

    public static string Of(string raw)
    {
        string text = raw.StartsWith('\uFEFF') ? raw[1..] : raw;
        return text.Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
