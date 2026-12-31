using Attrs = System.Collections.Generic.IReadOnlyDictionary<string, string>;

namespace Tdcv2.Validation;

/// <summary>
/// An attribute that says something about another one, written without that other one.
/// </summary>
/// <remarks>
/// <c>missing_as="N/A"</c> is what an empty cell prints, and with no <c>missing=</c> no cell is
/// empty; <c>oldest="30"</c> bounds the age of a birthday, and no birthday is drawn beside
/// <c>from=</c> and <c>to=</c>. Each of these was accepted by <c>check</c> and read by nobody, so
/// the column came out as if it had not been written. They are refused with the attribute they wait
/// for.
/// </remarks>
internal static class Companions
{
    /// <summary>
    /// Where the values of a generator come from, for the types that do not read <c>value=</c>.
    /// </summary>
    private static readonly Attrs ValueComesFrom = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["file"] = "The values are the lines of the file src= names.",
        ["formula"] = "The value is what expr= computes.",
        ["http"] = "The values are what the service at src= answers.",
        ["pattern"] = "The shape is drawn by points=, src=, or upper= and lower=.",
        ["running"] = "The total is built from the column of= names.",
        ["stat"] = "The statistic is taken over the column of= names.",
        ["timeseries"] =
            "The series is built from base=, trend=, period=, amplitude= and noise=.",
    };

    private static readonly Companion Birth = new(
        "date",

        // Beside `of=` TDC264 refuses both ages with the rest of what bounds a draw.
        attrs => Text(attrs, "value") == "birth" || Written(attrs, "of"),
        "has no value=\"birth\" on the same <gen> — no birthday is drawn",
        "oldest= and youngest= bound the age in value=\"birth\". The bounds of any other date are "
        + "from= and to=.");

    private static readonly IReadOnlyDictionary<string, Companion> All =
        new Dictionary<string, Companion>(StringComparer.Ordinal)
        {
            ["missing_as"] = new(
                null,
                attrs => Written(attrs, "missing"),
                "has no missing= on the same <gen> — no cell is left empty",
                "missing_as= is what an empty cell prints. Add missing=\"0.1\" to empty one cell in "
                + "ten, or remove missing_as=."),
            ["anomaly_factor"] = new(
                null,
                attrs => Written(attrs, "anomaly"),
                "has no anomaly= on the same <gen> — no value becomes an outlier",
                "anomaly_factor= is how far an outlier is pushed. Add anomaly=\"0.05\" to push one "
                + "value in twenty, or remove anomaly_factor=."),
            ["oldest"] = Birth,
            ["youngest"] = Birth,
            ["precision"] = new(
                "date",
                IsDrawnDate,
                "has nothing to round — this date is not drawn from a range",
                "precision= is the step of a date drawn from a range. One fixed date is printed as "
                + "it is, and a range walked by order=\"sequential\" moves by step=."),
            ["decimals"] = new(
                "file",
                attrs => Text(attrs, "read") == "quantile",
                "has no read=\"quantile\" on the same <gen> — a line is printed as the file has it",
                "decimals= rounds the numbers read=\"quantile\" computes between the lines of the "
                + "file. Add read=\"quantile\", or remove decimals=."),
            ["delimiter"] = new(
                "file",
                attrs => Written(attrs, "column"),
                "has no column= on the same <gen> — every line is one whole value",
                "delimiter= splits a line of a CSV file into columns. Add column= to read one of "
                + "them, or remove delimiter=."),
            ["period"] = new(
                "timeseries",
                attrs => Written(attrs, "amplitude") || !HasWave(attrs, "period"),
                "has no amplitude= on the same <gen> — the wave has no height",
                "Add amplitude= (how far the wave rises above the level), or remove period=."),

            // Beside `peak_at=` TDC253 already asks for the period.
            ["amplitude"] = new(
                "timeseries",
                attrs => Written(attrs, "period") || Written(attrs, "peak_at")
                    || !HasWave(attrs, "amplitude"),
                "has no period= on the same <gen> — the wave has no length",
                "Add period= (the length of one season, in rows), or remove amplitude=."),
        };

    /// <param name="Type">The one type the rule is about; every type when it is null.</param>
    /// <param name="Holds">Whether the attribute it waits for is there.</param>
    /// <param name="Why">What is said after the attribute.</param>
    /// <param name="Hint">What to write.</param>
    private sealed record Companion(string? Type, Func<Attrs, bool> Holds, string Why, string Hint);

    /// <summary>
    /// Why nobody reads <paramref name="name"/> on a <c>&lt;gen&gt;</c> of this type, or null when
    /// somebody does.
    /// </summary>
    internal static (string Message, string Hint)? Unread(string name, string? type, Attrs attrs)
    {
        if (name == "value")
        {
            return ValueComesFrom.TryGetValue(type ?? "", out string? source)
                ? ($"a type=\"{type}\" generator does not read value=", source)
                : null;
        }

        if (!All.TryGetValue(name, out Companion? rule)
            || (rule.Type is not null && rule.Type != type)
            || rule.Holds(attrs))
        {
            return null;
        }

        return ($"{name}=\"{attrs[name]}\" {rule.Why}", rule.Hint);
    }

    private static string Text(Attrs attrs, string name) =>
        (attrs.GetValueOrDefault(name) ?? "").Trimmed();

    private static bool Written(Attrs attrs, string name) => Text(attrs, name).Length > 0;

    /// <summary>A date the run draws: not one fixed day or moment, and not a range it walks.</summary>
    private static bool IsDrawnDate(Attrs attrs)
    {
        if (Text(attrs, "order") == "sequential")
        {
            return false;
        }

        string value = Text(attrs, "value");
        return value is "" or "birth"
            || value.Contains("..", StringComparison.Ordinal)
            || attrs.ContainsKey("from") || attrs.ContainsKey("to") || attrs.ContainsKey("range");
    }

    /// <summary>Blank reads as absent, and <c>0</c> on its own says "no wave" outright.</summary>
    private static bool HasWave(Attrs attrs, string name) =>
        Text(attrs, name).Split(',').Any(entry => entry.Trimmed() is not ("" or "0"));
}
