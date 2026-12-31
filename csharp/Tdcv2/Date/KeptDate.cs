namespace Tdcv2.Date;

/// <summary>
/// The date behind a cell, in one number: the instant that was drawn, and how much of it the cell
/// prints.
/// </summary>
/// <remarks>
/// A column that another one measures from keeps this beside its text. Most readers want the
/// instant. A <c>per="Day"</c> pool wants what the cell prints and nothing it does not, and only
/// the generator that made the cell knows its format: a template, a branch and a pool's member
/// each have one of their own, so the answer travels with the date.
/// </remarks>
internal static class KeptDate
{
    /// <summary>
    /// <see cref="DateFormatter.PrintedParts"/> answers 0 to 7. The years 1 to 9999 in
    /// milliseconds leave room for it.
    /// </summary>
    private const long Parts = 8;

    /// <summary>How much of a date a cell with this <c>format=</c> prints; without one it is <c>L</c>.</summary>
    public static int PartsOf(string? format)
    {
        string written = (format ?? string.Empty).Trimmed();
        return DateFormatter.PrintedParts(written.Length == 0 ? "L" : written);
    }

    /// <summary>What a cell keeps of a date when it prints the first <paramref name="parts"/> parts of it.</summary>
    public static long Of(PlainDateTime value, int parts) => (Calendar.ToEpochMillis(value) * Parts) + parts;

    /// <summary>The date that was drawn, whole.</summary>
    public static PlainDateTime Drawn(long kept) => Calendar.FromEpochMillis((kept - PartsIn(kept)) / Parts);

    /// <summary>
    /// The same cell keeping only what it prints: midnight for <c>YYYY-MM-DD</c>, the first of the
    /// month for <c>YYYY-MM</c>. Null when what it prints names no one date, as <c>DD.MM</c> does
    /// not.
    /// </summary>
    public static long? AsPrinted(long kept)
    {
        int parts = PartsIn(kept);
        return parts == 0 ? null : Of(Drawn(kept).KeepParts(parts), parts);
    }

    private static int PartsIn(long kept) => (int)(((kept % Parts) + Parts) % Parts);
}
