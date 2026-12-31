using Tdcv2.Format;
using System;
using System.Collections.Generic;
using System.Numerics;
using Tdcv2.Date;
using Tdcv2.Engine;
using Tdcv2.Prng;

namespace Tdcv2.Generators;

/// <summary>
/// <c>&lt;gen type="date" of="Admitted" plus="3..10d"&gt;</c> — a date measured from another date.
/// </summary>
/// <remarks>
/// The interval is in almost every real record — admitted and discharged, ordered and shipped,
/// issued and expires, the start and end of a shift — and it could not be said at all. Two
/// independent date columns put the discharge BEFORE the admission on a third of the rows, and the
/// workaround people reach for, non-overlapping windows ("admitted in January, discharged April to
/// June"), throws away exactly what the interval is for: its length, and how that length is
/// distributed. "Most stay a week, a few stay months" had no way to be written.
/// <para>
/// A generator sees no other column, by design — that is what makes a column's values a function
/// of the seed and the row index alone. This reads a sibling, so it is resolved in the engine
/// beside <c>running</c> and <c>stat</c>, in declaration order, which is also why <c>of=</c> must
/// name a column declared ABOVE it.
/// </para>
/// </remarks>
public static class DateOffset
{
    /// <summary>The column this date is measured from, or <c>""</c> when the generator did not say.</summary>
    public static string SourceOf(IReadOnlyDictionary<string, string> attrs) =>
        (attrs.GetValueOrDefault("of") ?? string.Empty).Trimmed();

    /// <summary>True when this <c>&lt;gen type="date"&gt;</c> is an offset rather than a draw.</summary>
    public static bool IsOffset(string type, IReadOnlyDictionary<string, string> attrs) =>
        type == "date" && SourceOf(attrs).Length > 0;

    /// <summary>The offset column, and its own instants when a third column measures from it.</summary>
    /// <remarks>
    /// One draw per row, and only when the offset is a RANGE: <c>plus="7d"</c> is a fixed distance
    /// and consumes no randomness at all. A ranged one draws from the column's own stream keyed by
    /// the row (see <see cref="OffsetSteps"/>), so no other column moves it and the streaming
    /// engines build the same row the same way.
    /// <para>
    /// A row whose source is empty — outside a parent filter, or a source that was itself filtered
    /// — stays empty. There is no date to measure from, and inventing one would put a value in a
    /// cell the config said should have none.
    /// </para>
    /// </remarks>
    /// <param name="kept">
    /// Which rows <c>parent=</c> keeps, or null for every row. The caller blanks the others after
    /// the build; here they only excuse a row whose date leaves the calendar, since a cell that
    /// will be blank has no date to refuse.
    /// </param>
    public static (string[] Values, long?[]? Instants) Build(
        string name,
        IReadOnlyDictionary<string, string> attrs,
        IReadOnlyList<string> source,
        long?[]? instants,
        int count,
        string seed,
        string? locale,
        bool keepInstants,
        IReadOnlyDictionary<string, string[]> columns,
        bool[]? kept = null)
    {
        var values = new string[count];
        DateStep.OffsetResult parsed = DateStep.ParseOffset(attrs.GetValueOrDefault("plus"));
        DateStep.ColumnOffset? byColumn =
            parsed.Ok ? null : DateStep.ParseColumnOffset(attrs.GetValueOrDefault("plus"));
        string[]? distance = byColumn is not null && columns.TryGetValue(byColumn.Column, out string[]? found)
            ? found
            : null;

        // A bad plus=, or a column nobody declared, is a diagnostic, not a crash.
        if ((!parsed.Ok && byColumn is null) || (byColumn is not null && distance is null))
        {
            return (values, null);
        }

        string format = (attrs.GetValueOrDefault("format") ?? string.Empty).Trimmed();
        if (format.Length == 0)
        {
            format = "L";
        }

        // Its own `local=` first, as on any other date: the offset is a date this column prints,
        // and the language it prints in is the column's to choose, not the environment's.
        string? printIn = attrs.GetValueOrDefault("local") ?? locale;

        // An offset is itself a date this engine produced, so it keeps its own value when a THIRD
        // column measures from it — signed, expires a year later, remind a month before that.
        long?[]? own = keepInstants ? new long?[count] : null;
        int parts = keepInstants ? KeptDate.PartsOf(format) : 0;

        for (int i = 0; i < count; i++)
        {
            string? text = i < source.Count ? source[i] : null;
            if (Whitespace.IsBlank(text))
            {
                continue;
            }

            PlainDateTime? start = StartOfRow(name, attrs, ReaderOf(instants), i, text);
            if (start is not { } from)
            {
                continue;
            }

            PlainDateTime landed;
            if (byColumn is not null && distance is not null)
            {
                long? steps = StepsFromColumn(name, byColumn, i < distance.Length ? distance[i] : null, i);
                if (steps is not { } n)
                {
                    continue;
                }

                landed = DateStep.AddStep(from, byColumn.Unit, n);
            }
            else if (parsed.Offset is { } offset)
            {
                landed = DateStep.ApplyOffset(from, offset, OffsetSteps(offset, seed, name, i));
            }
            else
            {
                continue;
            }

            if (!Calendar.InPrintableYears(landed))
            {
                // A row the parent filter blanks after the build has no date to refuse.
                if (kept is not null && i < kept.Length && !kept[i])
                {
                    continue;
                }

                throw OutsideTheCalendar(name, i);
            }

            if (own is not null)
            {
                own[i] = KeptDate.Of(landed, parts);
            }

            values[i] = DateFormatter.Format(landed, format, printIn);
        }

        return (values, own);
    }

    /// <summary>The refusal for an offset that carries row <c>i</c> past year 1 or year 9999.</summary>
    /// <remarks>
    /// Refused rather than printed: a four-digit year has no spelling for year 0 or year 10000, and
    /// the calendar has no agreed day before year 1, so the answers that came out there —
    /// <c>0000</c>, <c>00-1</c>, <c>10002</c>, a day apart between two implementations, and here a
    /// .NET message naming no column — were not dates anyone could use.
    /// </remarks>
    internal static DateOffsetException OutsideTheCalendar(string name, int i) =>
        new(
            $"date offset (\"{name}\"): on row {i + 1} the date lands outside the years 1 to 9999, "
            + "and a date prints with a four-digit year. Shorten plus=, or keep the column it is "
            + "measured from further from the edge of the calendar.",
            null);

    /// <summary>The largest whole number every implementation reads exactly — JavaScript's safe integer.</summary>
    private const long MaxSafe = 9_007_199_254_740_991L;

    private static readonly System.Text.RegularExpressions.Regex Whole =
        new("^-?[0-9]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// How many steps row <c>i</c> moves when <c>plus=</c> names a column, or null when its cell is
    /// empty — <c>missing=</c> blanked it, or a parent filter left the row without one — and the
    /// date stays empty with it, as it does when the date it is measured from is missing.
    /// </summary>
    /// <remarks>
    /// Only a whole number is a distance. A decimal is refused rather than rounded: <c>1.5</c> hours
    /// is ninety minutes, and silently landing on one or two hours would put a wrong time in a
    /// column that looks right. No draw is taken, so adding such a column moves no other value.
    /// </remarks>
    public static long? StepsFromColumn(string name, DateStep.ColumnOffset offset, string? cell, int i)
    {
        string text = (cell ?? string.Empty).Trimmed();
        if (text.Length == 0)
        {
            return null;
        }

        if (Whole.IsMatch(text)
            && long.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out long n)
            && n >= -MaxSafe && n <= MaxSafe)
        {
            return offset.Sign * n;
        }

        throw new DateOffsetException(
            $"date offset (\"{name}\"): \"{text}\" in column \"{offset.Column}\" on row {i + 1} is not a "
            + "whole number. plus= reads the distance from that column, so it has to hold one — 15, -3, "
            + "120; for a fraction of an hour, count in minutes.",
            null);
    }

    /// <summary>The date row <c>i</c> is measured FROM, or null when the row has none.</summary>
    /// <remarks>
    /// Three readings, in this order:
    /// <list type="number">
    /// <item>
    /// <b>The instant the cell was printed from.</b> A date this engine generated is remembered, so
    /// the offset works from the value and <c>format=</c> is free to be anything at all — the cell
    /// may read <c>March 2</c> or <c>02.03.2026</c> and the arithmetic is the same either way.
    /// </item>
    /// <item>
    /// <b>A date generator's cell with no date in it.</b> <c>missing="0.1"</c> blanked it, perhaps
    /// with a word (<c>missing_as="N/A"</c>). The offset has nothing to measure and the cell stays
    /// empty.
    /// </item>
    /// <item>
    /// <b>The text, read as ISO.</b> A cell no date generator made — a line of a file, a word of a
    /// list — has only its spelling. The ISO form has one reading in every locale, so it is accepted;
    /// anything else is refused rather than guessed at, because <c>02/03/2026</c> is the 2nd of March
    /// in one locale and the 3rd of February in another.
    /// </item>
    /// </list>
    /// Asked cell by cell, because one column can hold both kinds: one <c>&lt;case&gt;</c> draws a
    /// date and the other prints a fixed one.
    /// </remarks>
    internal static PlainDateTime? StartOfRow(
        string name,
        IReadOnlyDictionary<string, string> attrs,
        Func<int, long?>? instantAt,
        int i,
        string text)
    {
        if (instantAt?.Invoke(i) is { } millis)
        {
            return millis == Instants.NoDate ? null : KeptDate.Drawn(millis);
        }

        try
        {
            return DateParse.DateTime(text.Trimmed()).Value;
        }
        catch (Exception error) when (error is not DateOffsetException)
        {
            throw new DateOffsetException(
                $"date offset (\"{name}\"): \"{text}\" in column \"{SourceOf(attrs)}\" is not a "
                + "date this can measure from. A date TDC generated carries its own value and any "
                + "format= works; one read from a file or a pack has only its text, and only the "
                + "ISO form (YYYY-MM-DD) means the same thing in every locale.",
                error);
        }
    }

    /// <summary>Row <c>i</c>'s instant out of a column's kept array — the first reading <see cref="StartOfRow"/> tries.</summary>
    internal static Func<int, long?>? ReaderOf(long?[]? instants) =>
        instants is null ? null : i => i >= 0 && i < instants.Length ? instants[i] : null;

    /// <summary>How many steps row <c>i</c> of the offset column <c>column</c> moves under a ranged <c>plus=</c>.</summary>
    /// <remarks>
    /// The draw comes from the column's own stream keyed by the row — the scheme every other drawn
    /// column uses. It used to come from the one stream the in-memory engine threads through the
    /// whole config, in declaration order, which had two costs: another ranged offset added ABOVE
    /// moved every value here, and row 5,000,000 could not be computed without the 4,999,999
    /// before it, so a config holding a date offset could not stream at all.
    /// </remarks>
    internal static long OffsetSteps(DateStep.OffsetSpec offset, string seed, string column, int i) =>
        DrawSteps(offset, Seekable.Generator(seed, column, i));

    /// <summary>How many steps this row moves.</summary>
    /// <remarks>
    /// A fixed offset takes no draw, which is what lets <c>plus="7d"</c> be added to a config
    /// without shifting any other column. A range takes one, or two when it holds more steps than
    /// one draw can name (see <see cref="Offsets"/>).
    /// </remarks>
    internal static long DrawSteps(DateStep.OffsetSpec offset, Sfc32 prng)
    {
        if (offset.Lo == offset.Hi)
        {
            return offset.Lo;
        }

        // Wide enough for any two bounds `plus=` parses: `-9e18..9e18` spans more than a long
        // holds, and the step drawn from it is still one.
        BigInteger size = (BigInteger)offset.Hi - offset.Lo + 1;
        return (long)(offset.Lo + Offsets.Draw(prng, size));
    }
}

/// <summary>
/// The offset column for the streaming engines: row <c>i</c> is measured from row <c>i</c> of its
/// source and nothing else, with the same keyed draw the in-memory engine makes — so the bytes are
/// the in-memory engine's, row by row.
/// </summary>
/// <remarks>
/// The landed date is kept for the last row asked, so the text and the instant a later offset
/// reads cost one measurement between them. One record, swapped whole, so a reader on another
/// thread sees a row's number beside that row's date or misses.
/// </remarks>
internal sealed class LazyDateOffset
{
    private readonly string _name;
    private readonly string _of;
    private readonly string _seed;
    private readonly string _format;
    private readonly string? _printIn;
    private readonly DateStep.OffsetResult _parsed;
    private readonly DateStep.ColumnOffset? _byColumn;
    private readonly IReadOnlyDictionary<string, string> _attrs;
    private readonly Func<string, int, string?> _valueAt;
    private readonly Func<string, bool> _has;
    private readonly Func<string, Func<int, long?>?> _instantsOf;
    private readonly Func<int, bool>? _keep;
    private Landed? _last;

    /// <param name="has">Whether a column of that name exists — read when a row is asked for.</param>
    /// <param name="valueAt">A sibling column's text on a row.</param>
    /// <param name="instantsOf">A sibling column's instants, when it keeps them.</param>
    /// <param name="keep">Which rows <c>parent=</c> keeps, or null for every row.</param>
    public LazyDateOffset(
        string name,
        IReadOnlyDictionary<string, string> attrs,
        string seed,
        string? locale,
        Func<string, bool> has,
        Func<string, int, string?> valueAt,
        Func<string, Func<int, long?>?> instantsOf,
        Func<int, bool>? keep)
    {
        _name = name;
        _attrs = attrs;
        _of = DateOffset.SourceOf(attrs);
        _seed = seed;
        _parsed = DateStep.ParseOffset(attrs.GetValueOrDefault("plus"));
        _byColumn = _parsed.Ok ? null : DateStep.ParseColumnOffset(attrs.GetValueOrDefault("plus"));
        string format = (attrs.GetValueOrDefault("format") ?? string.Empty).Trimmed();
        _format = format.Length == 0 ? "L" : format;
        _printIn = attrs.GetValueOrDefault("local") ?? locale;
        _has = has;
        _valueAt = valueAt;
        _instantsOf = instantsOf;
        _keep = keep;
    }

    /// <summary>Row <c>i</c>'s text, or null when the row has no date.</summary>
    public string? Resolve(int i) =>
        LandedAt(i) is { } landed ? DateFormatter.Format(landed, _format, _printIn) : null;

    /// <summary>Row <c>i</c>'s instant — what a third column measuring from this one reads.</summary>
    public long? InstantAt(int i) =>
        LandedAt(i) is { } landed ? KeptDate.Of(landed, KeptDate.PartsOf(_format)) : null;

    private PlainDateTime? LandedAt(int i)
    {
        Landed? seen = System.Threading.Volatile.Read(ref _last);
        if (seen is not null && seen.Row == i)
        {
            return seen.Date;
        }

        PlainDateTime? landed = Measure(i);
        System.Threading.Volatile.Write(ref _last, new Landed(i, landed));
        return landed;
    }

    private PlainDateTime? Measure(int i)
    {
        if (!_has(_of) || (_keep is not null && !_keep(i)))
        {
            return null;
        }

        string? from = _valueAt(_of, i);
        if (Whitespace.IsBlank(from))
        {
            return null;
        }

        if (DateOffset.StartOfRow(_name, _attrs, _instantsOf(_of), i, from) is not { } start)
        {
            return null;
        }

        PlainDateTime landed;
        if (_byColumn is not null)
        {
            if (!_has(_byColumn.Column)
                || DateOffset.StepsFromColumn(_name, _byColumn, _valueAt(_byColumn.Column, i), i)
                    is not { } steps)
            {
                return null;
            }

            landed = DateStep.AddStep(start, _byColumn.Unit, steps);
        }
        else if (_parsed.Offset is { } offset)
        {
            landed = DateStep.ApplyOffset(start, offset, DateOffset.OffsetSteps(offset, _seed, _name, i));
        }
        else
        {
            return null;
        }

        if (!Calendar.InPrintableYears(landed))
        {
            throw DateOffset.OutsideTheCalendar(_name, i);
        }

        return landed;
    }

    private sealed record Landed(int Row, PlainDateTime? Date);
}

/// <summary>A source column an offset cannot read.</summary>
internal sealed class DateOffsetException : InvalidOperationException
{
    public DateOffsetException(string message, Exception? inner)
        : base(message, inner)
    {
    }
}
