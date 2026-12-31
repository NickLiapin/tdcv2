using Tdcv2.Date;
using Tdcv2.Expr;
using Tdcv2.Generators;

namespace Tdcv2.Validation;

/// <summary>
/// TDC344: <c>&lt;</c>, <c>&gt;</c>, <c>&lt;=</c> or <c>&gt;=</c> between values that have no order.
/// </summary>
/// <remarks>
/// The four compare numbers, and dates written year first (<see cref="Moment"/>). Between anything
/// else they are false on every row, and nothing in the output says why: <c>Paid &gt; Ordered</c>
/// over dates printed as <c>05/13/2024</c> marked no order as paid. What the config shows of that is
/// said here — the format a column prints its dates in, and a value written into the expression
/// itself.
/// </remarks>
internal sealed class Ordering
{
    /// <summary>Every part of it is told apart from every other, so a day in the month's place shows.</summary>
    private static readonly PlainDateTime Sample = new(2034, 11, 25, 13, 46, 58, 0);

    /// <summary>The two template paths the engine draws a date for itself.</summary>
    private static readonly string[] DateTemplates = { "person.b_day", "date.range" };

    /// <summary>A date printed with anything but digits in it.</summary>
    /// <remarks>
    /// <c>YYYY</c> and <c>YYYYMMDD</c> print numbers, and an anomaly multiplies those. A date
    /// measured with <c>of=</c> refuses <c>anomaly=</c> for its own reason.
    /// </remarks>
    internal static bool PrintsNoNumber(IReadOnlyDictionary<string, string> attrs)
    {
        bool drawn = attrs.GetValueOrDefault("type") switch
        {
            "date" => string.IsNullOrWhiteSpace(attrs.GetValueOrDefault("of")),
            "template" => DateTemplates.Contains(attrs.GetValueOrDefault("value")),
            _ => false,
        };
        string format = attrs.GetValueOrDefault("format", "L");
        if (!drawn || string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        try
        {
            return !Imperfections.IsSpikeable(DateFormatter.Format(Sample, format, "en"));
        }
        catch (ArgumentException)
        {
            return false; // a format nobody can print has a diagnostic of its own
        }
    }

    /// <summary>
    /// A column that prints dates: what one looks like, and whether dates like it can be compared.
    /// </summary>
    private sealed record PrintedDate(string Sample, bool YearFirst);

    /// <summary>
    /// The columns that print dates, by every name an expression can read them under. Null is a name
    /// that says nothing: it prints something else, or two columns have it.
    /// </summary>
    private readonly Dictionary<string, PrintedDate?> _dates = new(StringComparer.Ordinal);

    /// <summary>Knows no columns, until the <c>&lt;env&gt;</c> is reached.</summary>
    internal Ordering()
    {
    }

    /// <summary>
    /// Every column of the config that prints dates, read from the row, from a pool or inside one.
    /// </summary>
    internal Ordering(TDCParser.OpenCloseElementContext env, string locale)
    {
        var byPool = new Dictionary<string, List<(string Name, PrintedDate? Date)>>(StringComparer.Ordinal);
        foreach (TDCParser.ElementContext child in env.content().element())
        {
            if (child.openCloseElement() is not { } pool || pool.name.Text != "pool")
            {
                continue;
            }

            string name = ListNames.NameOf(pool);
            List<(string Name, PrintedDate? Date)> fields = Validator.PoolMemberNodes(pool)
                .SelectMany(member => DatesOf(member, byPool, locale))
                .ToList();
            byPool[name] = fields;
            foreach ((string field, PrintedDate? date) in fields)
            {
                Add(field, date);
                Add($"{name}.{field}", date);
            }
        }

        foreach (TDCParser.OpenCloseElementContext column in Validator.PoolMemberNodes(env))
        {
            foreach ((string name, PrintedDate? date) in DatesOf(column, byPool, locale))
            {
                Add(name, date);
            }
        }
    }

    /// <summary>One name for two columns, a pool's field and the row's own, says nothing about either.</summary>
    private void Add(string name, PrintedDate? date) =>
        _dates[name] = _dates.ContainsKey(name) ? null : date;

    /// <summary>The names one column is read by: its own, and one for each field.</summary>
    private static List<(string Name, PrintedDate? Date)> DatesOf(
        TDCParser.OpenCloseElementContext column,
        IReadOnlyDictionary<string, List<(string Name, PrintedDate? Date)>> byPool,
        string locale)
    {
        var names = new List<(string Name, PrintedDate? Date)>();
        string name = ListNames.NameOf(column);
        if (name.Length == 0)
        {
            return names;
        }

        if (column.name.Text != "sequence")
        {
            names.Add((name, null));
            return names;
        }

        if (Validator.MemberPoolRef(column) is { } drawn)
        {
            names.Add((name, null));
            if (byPool.TryGetValue(drawn, out List<(string Name, PrintedDate? Date)>? fields))
            {
                names.AddRange(fields.Select(field => ($"{name}.{field.Name}", field.Date)));
            }

            return names;
        }

        var own = new List<IReadOnlyDictionary<string, string>>();
        foreach (TDCParser.ElementContext part in ListNames.BodyOf(column))
        {
            IReadOnlyDictionary<string, string> attrs = ListNames.AttributesOf(part);
            string field = Text(attrs, "name");
            if (field.Length == 0)
            {
                own.Add(attrs);
            }
            else
            {
                names.Add(($"{name}.{field}", PrintedBy(attrs, locale)));
            }
        }

        // Several parts are written one after another, and what they make is a text.
        bool whole = own.Count == 1 && !own[0].ContainsKey("if");
        names.Add((name, whole ? PrintedBy(own[0], locale) : null));
        return names;
    }

    /// <summary>What one date generator prints; null when it is no date, or prints one as a number.</summary>
    private static PrintedDate? PrintedBy(IReadOnlyDictionary<string, string> attrs, string envLocale)
    {
        if (attrs.GetValueOrDefault("type") != "date" || attrs.ContainsKey("mask")
            || Text(attrs, "repeat").Length > 0)
        {
            return null;
        }

        string format = Text(attrs, "format");
        string local = Text(attrs, "local");
        string sample;
        try
        {
            sample = DateFormatter.Format(
                Sample, format.Length == 0 ? "L" : format, local.Length == 0 ? envLocale : local);
        }
        catch (ArgumentException)
        {
            return null; // a format nobody can print has a diagnostic of its own
        }

        // `YYYYMMDD`, `M` and `HH` print numbers, and numbers they are to a comparison.
        if (!double.IsNaN(Stats.Numbers.Parse(sample)))
        {
            return null;
        }

        long second = Calendar.ToEpochMillis(Sample) / 1000;
        long minute = second - Sample.Second;
        long day = minute - (Sample.Minute * 60) - (Sample.Hour * 3600);
        bool yearFirst = Moment.Of(sample) is Moment moment
            && (moment.Seconds == day || moment.Seconds == minute || moment.Seconds == second);
        return new PrintedDate(sample, yearFirst);
    }

    private static string Text(IReadOnlyDictionary<string, string> attrs, string name) =>
        (attrs.GetValueOrDefault(name) ?? "").Trim();

    /// <summary>
    /// What TDC344 says of one comparison: the first thing in it that has no order, or null.
    /// </summary>
    internal (string Message, string Hint)? Complaint(Expr.Expr.Binary comparison)
    {
        (string op, Expr.Expr left, Expr.Expr right) =
            (comparison.Op, comparison.Left, comparison.Right);
        return op is "<" or ">" or "<=" or ">="
            ? ColumnComplaint(op, left, right) ?? ColumnComplaint(op, right, left)
                ?? WordComplaint(op, left) ?? WordComplaint(op, right)
            : null;
    }

    /// <summary>A column whose dates cannot be compared, or that is compared with a number.</summary>
    private (string Message, string Hint)? ColumnComplaint(string op, Expr.Expr side, Expr.Expr other)
    {
        string? column = side switch
        {
            Expr.Expr.Name n => n.Value,
            Expr.Expr.Member m => m.Dotted,
            _ => null,
        };
        if (column is null || _dates.GetValueOrDefault(column) is not { } date)
        {
            return null;
        }

        if (!date.YearFirst)
        {
            return (
                $"\"{column}\" prints dates like {date.Sample}, and \"{op}\" cannot put them in order",
                $"Dates are compared when they are written year first: give \"{column}\" "
                + "format=\"YYYY-MM-DD\", or \"YYYY-MM-DD HH:mm\" to keep the time. To print it as it "
                + $"is, compare a second column: <gen type=\"date\" of=\"{column}\" plus=\"0d\" "
                + "format=\"YYYY-MM-DD\"/>.");
        }

        return IsNumber(other)
            ? ($"\"{column}\" prints dates, and here \"{op}\" compares it with a number",
                $"Put the date in quotes: {column} {op} '2024-07-01'. Without them 2024-07-01 is a "
                + "subtraction.")
            : null;
    }

    /// <summary>A quoted text that is neither a number nor a date.</summary>
    private static (string Message, string Hint)? WordComplaint(string op, Expr.Expr side) =>
        side is Expr.Expr.Str word && double.IsNaN(Stats.Numbers.Parse(word.Value))
            && Moment.Of(word.Value) is null
            ? ($"\"{word.Value}\" is neither a number nor a date, so \"{op}\" is false on every row",
                "\"<\", \">\", \"<=\" and \">=\" compare numbers, and dates written year first: "
                + "'2024-07-01' or '2024-07-01 10:30'. To compare texts, use \"==\" or \"===\".")
            : null;

    /// <summary>A number written out, or arithmetic over nothing but such numbers.</summary>
    private static bool IsNumber(Expr.Expr node) => node switch
    {
        Expr.Expr.Num or Expr.Expr.Int => true,
        Expr.Expr.Unary u => IsNumber(u.Operand),
        Expr.Expr.Binary b => IsNumber(Expr.Chain.Of(b)),
        _ => false,
    };

    private static bool IsNumber(Expr.Chain chain) =>
        IsNumber(chain.First) && chain.Operators.All(next => IsNumber(next.Right));
}
