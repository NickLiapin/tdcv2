using Tdcv2.Format;

// The root namespace, so every file of the engine sees it without a `using` of its own.
namespace Tdcv2;

/// <summary><see cref="Whitespace.Trim"/>, written where .NET's own <c>Trim</c> would be.</summary>
internal static class Trimming
{
    internal static string Trimmed(this string s) => Whitespace.Trim(s);
}
