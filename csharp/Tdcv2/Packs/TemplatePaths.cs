namespace Tdcv2.Packs;

/// <summary>
/// The template paths that mean something before any pack is asked, for a pack body that draws one.
/// </summary>
internal static class TemplatePaths
{
    /// <summary>A path the engine answers itself, with no pack behind it.</summary>
    internal static bool IsBuiltin(string path) =>
        Validation.Validator.BuiltinTemplatePaths.Contains(path);

    /// <summary>
    /// Is this a path some locale ships? The difference between a typing mistake and data the
    /// locale at hand does not have.
    /// </summary>
    internal static bool IsKnown(string path, DataPacks packs) =>
        Validation.Validator.KnownTemplatePaths.Contains(path)
        || packs.AddressList().Any(address =>
            address == path
            || (address.EndsWith("." + path, StringComparison.Ordinal)
                && address.IndexOf('.', StringComparison.Ordinal) == address.Length - path.Length - 1));
}
