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
        return TryDecode(bytes, out string text) ? Of(text) : throw new ArgumentException(NotUtf8(path));
    }

    /// <summary>The text, and whether the bytes are UTF-8. Where they are not, letters are lost.</summary>
    internal static bool TryDecode(byte[] bytes, out string text)
    {
        try
        {
            text = Strict.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = Encoding.UTF8.GetString(bytes);
            return false;
        }
    }

    /// <summary>The same words in all five implementations.</summary>
    internal static string NotUtf8(string path) =>
        $"\"{path}\" is not UTF-8 text — save it as UTF-8 and run again";

    public static string Of(string raw)
    {
        string text = raw.StartsWith('\uFEFF') ? raw[1..] : raw;
        return text.Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
