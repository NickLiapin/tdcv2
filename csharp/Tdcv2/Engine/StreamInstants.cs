using Tdcv2.Date;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Engine;

/// <summary>
/// The streaming engine's date offsets, the instants they measure from, and templates whose
/// address names another column.
/// </summary>
/// <remarks>
/// <para>
/// The in-memory engine keeps a date column's instants in an array beside the text. A streaming
/// column has no array, so it answers row by row and only when asked: a drawn date rebuilds the
/// row's draw with the date kept, a walked axis reads its own step, a pack body asks the column it
/// prints, and an offset keeps the date it landed on. A cell <c>missing=</c> blanked has no date, as
/// in memory.
/// </para>
/// <para>
/// Every one of these draws from the column's own stream keyed by the row — the draw the in-memory
/// engine makes for the same row — so the bytes are the in-memory engine's.
/// </para>
/// </remarks>
public sealed partial class StreamEngine
{
    /// <summary>The instants of the columns that answer them, by column name.</summary>
    /// <remarks>
    /// A column replaced after it registered here loses its entry (see <c>Put</c>); an env-level
    /// group puts back the dates of the cells it settled.
    /// </remarks>
    private readonly Dictionary<string, Func<int, long?>> _instants = new(StringComparer.Ordinal);

    /// <summary>A column's instants, row by row, or null when it keeps none.</summary>
    private Func<int, long?>? InstantsOf(string name) =>
        _instants.TryGetValue(name, out Func<int, long?>? reader) ? reader : null;

    /// <summary><c>parent=</c> as a question about one row, or null when there is no parent.</summary>
    /// <remarks>
    /// For the columns that need no number inside the parent's rows. The parent drew exactly this
    /// value or, for a bare <c>parent="Name"</c>, any value at all.
    /// </remarks>
    private static Func<int, bool>? ParentFilter(SequenceSpec spec, Reads reads)
    {
        string parentRef = spec.Parent?.Trim() ?? "";
        if (parentRef.Length == 0)
        {
            return null;
        }

        int dot = parentRef.IndexOf('.');
        string parentName = dot < 0 ? parentRef : parentRef[..dot];
        string? wanted = dot < 0 ? null : parentRef[(dot + 1)..];
        Func<int, string?> cellAt = reads.ParentCell(parentName);
        return row =>
        {
            string? parentValue = cellAt(row);
            return wanted is null ? parentValue is not null : wanted == parentValue;
        };
    }

    /// <summary>A whole column of <c>&lt;gen type="date" of="…"&gt;</c>, measured a row at a time.</summary>
    private void BuildDateOffset(SequenceSpec spec)
    {
        var offset = new LazyDateOffset(
            spec.Name,
            spec.Gen!.Attrs,
            _seed,
            _config.Locale,
            _reads.Has,
            _reads.ValueAt,
            _reads.InstantsOf,
            ParentFilter(spec, _reads));
        Put(spec.Name, offset.Resolve, null, offset.InstantAt);
    }

    /// <summary>
    /// A date offset standing in a branch — a <c>&lt;case&gt;</c>, an <c>if=</c> branch, a field —
    /// for the rows of <paramref name="domain"/>.
    /// </summary>
    /// <remarks>
    /// The same measurement the in-memory engine's branch makes (see <see cref="BranchDerived"/>):
    /// a ranged <c>plus=</c> draws from <c>(seed, stream, row)</c>, and the column it is named by
    /// in a refusal is the stream's own column. A row it cannot measure is an empty part.
    /// </remarks>
    private Built BranchDateOffset(string streamId, IReadOnlyDictionary<string, string> attrs, Domain domain)
    {
        string column = streamId.Split('#')[0];
        string of = DateOffset.SourceOf(attrs);
        DateStep.OffsetResult parsed = DateStep.ParseOffset(attrs.GetValueOrDefault("plus"));
        DateStep.ColumnOffset? byColumn =
            parsed.Ok ? null : DateStep.ParseColumnOffset(attrs.GetValueOrDefault("plus"));
        string format = (attrs.GetValueOrDefault("format") ?? string.Empty).Trim();
        if (format.Length == 0)
        {
            format = "L";
        }

        string? printIn = attrs.GetValueOrDefault("local") ?? _config.Locale;
        Reads reads = _reads;
        PlainDateTime? LandedAt(int row)
        {
            // An unknown column or a bad plus= is a diagnostic, not a crash.
            if (!reads.Has(of)
                || (!parsed.Ok && byColumn is null)
                || (byColumn is not null && !reads.Has(byColumn.Column)))
            {
                return null;
            }

            string? text = reads.ValueAt(of, row);
            if (string.IsNullOrWhiteSpace(text)
                || DateOffset.StartOfRow(column, attrs, reads.InstantsOf(of), row, text) is not { } start)
            {
                return null;
            }

            PlainDateTime landed;
            if (byColumn is not null)
            {
                if (DateOffset.StepsFromColumn(column, byColumn, reads.ValueAt(byColumn.Column, row), row)
                    is not { } steps)
                {
                    return null;
                }

                landed = DateStep.AddStep(start, byColumn.Unit, steps);
            }
            else if (parsed.Offset is { } offset)
            {
                landed = DateStep.ApplyOffset(
                    start,
                    offset,
                    DateOffset.DrawSteps(offset, Seekable.Generator(_seed, streamId, row)));
            }
            else
            {
                return null;
            }

            if (!Calendar.InPrintableYears(landed))
            {
                throw DateOffset.OutsideTheCalendar(column, row);
            }

            return landed;
        }

        return new Built(
            row => !domain.Has(row) ? null
                : LandedAt(row) is { } landed ? DateFormatter.Format(landed, format, printIn)
                : "",
            Dates: row => domain.Has(row) && LandedAt(row) is { } landed
                ? Calendar.ToEpochMillis(landed)
                : null);
    }

    /// <summary>
    /// The dates behind an independently drawn column, or null when its cells are never dates.
    /// </summary>
    /// <remarks>
    /// Row <c>i</c> comes from the very build the column's value came out of — same stream, same row
    /// — so the instant is the date whose text the row printed. A template is asked as well: a pack
    /// may print a date, and only its build knows.
    /// </remarks>
    private Func<int, long?>? DrawnDates(Reads reads, Gen gen, string streamId, Domain domain) =>
        gen.Type is not ("date" or "template")
            ? null
            : row =>
            {
                if (!domain.Has(row))
                {
                    return null;
                }

                var dates = new List<long?>(1);
                GenValues(
                    reads, gen, Seekable.Generator(_seed, streamId, row), null, row, streamId, dates);
                return dates.Count > 0 ? dates[0] : null;
            };

    /// <summary>
    /// An inline column whose rows read their value by population index, with the date of its
    /// <c>r</c>-th value beside it, blanked where <c>missing=</c> blanks the cell.
    /// </summary>
    private Built DatedBuilt(
        Modifier? mod, Func<int, string?> valueOf, Func<int, long?>? dateOf, string streamId, Gen gen,
        Domain domain)
    {
        Column raw = row =>
        {
            int r = domain.PopIndexAt(row);
            return r < 0 ? null : valueOf(r);
        };
        Built built = InlineBuilt(mod, raw, streamId, gen, domain);
        if (dateOf is null)
        {
            return built;
        }

        Func<int, string, bool>? blanked = BlankedRow(streamId, gen);
        return built with
        {
            Dates = row =>
            {
                int r = domain.PopIndexAt(row);
                long? date = r < 0 ? null : dateOf(r);
                return date is not null && blanked?.Invoke(row, raw(row) ?? "") == true
                    ? Instants.NoDate
                    : date;
            },
        };
    }

    /// <summary>
    /// What <c>anomaly=</c> made of a row's value, off the keyed draw; null when it made nothing.
    /// </summary>
    /// <remarks>
    /// The one helper every road spikes by, so a label agrees with the spike: a host parser read
    /// <c>1e3</c> and <c> 5</c> as numbers, and a selected <c>0</c> that printed <c>0</c> again was
    /// labelled an outlier.
    /// </remarks>
    private Func<int, string, string?> SpikedRow(string streamId, Gen gen) =>
        Imperfections.ParseAnomaly(gen.Attrs) is not { } anomaly
            ? (_, _) => null
            : (row, raw) =>
                Seekable.Uniforms(_seed, streamId + "#anom", row, 1)[0] < anomaly.Probability
                    ? Imperfections.SpikeOf(raw, anomaly.Factor)
                    : null;

    /// <summary>
    /// Whether <c>missing=</c> blanked a row whose generator made the given value, off the same draws
    /// the column's modifier makes. Null when the generator has no <c>missing=</c>.
    /// </summary>
    /// <remarks>
    /// <c>missing_when=</c> narrows WHICH rows can be blanked, and reads the value the blanking pass
    /// would see — after the spike, exactly as the in-memory pass does.
    /// </remarks>
    private Func<int, string, bool>? BlankedRow(string streamId, Gen gen)
    {
        if (Imperfections.ParseMissing(gen.Attrs) is not { Probability: > 0 } missing)
        {
            return null;
        }

        Func<int, string, string?> spike = SpikedRow(streamId, gen);
        Reads reads = _reads;
        return (row, raw) =>
            MissingEligible(reads, missing, row, spike(row, raw) ?? raw)
            && Seekable.Uniforms(_seed, streamId + "#miss", row, 1)[0] < missing.Probability;
    }

    /// <summary>
    /// A whole column of templates whose address names another column, row by row.
    /// </summary>
    /// <remarks>
    /// Row <c>i</c> resolves its own address and draws from the stream keyed by the row — the call
    /// the in-memory engine makes for the same row, so the bytes are the same. A row outside the
    /// column's parent has no value. A FIELD of a compound holding one is still built with its
    /// record, on the in-memory engine's path; <see cref="BuildGen"/> refuses it.
    /// </remarks>
    private void BuildDynamicTemplate(SequenceSpec spec, Domain domain)
    {
        Gen gen = spec.Gen!;
        string name = spec.Name;
        Reads reads = _reads;
        var ctx = new MemoryEngine.Ctx(
            _config,
            _packs,
            _nowMillis,
            _baseDir,
            new Dictionary<string, MemoryEngine.RowLinkPlan>(StringComparer.Ordinal),
            null,
            reads.Has,
            reads.ValueAt,
            reads.ItemsAt,
            Total: _count,
            Http: _http);
        string? ValueOf(int row, List<long?>? dates) =>
            domain.Has(row)
                ? MemoryEngine.DynamicTemplateAt(
                    gen, name, row, new StreamLookup(this, row, reads), ctx, dates)
                : null;
        Put(
            name,
            row => ValueOf(row, null),
            null,
            row =>
            {
                var dates = new List<long?>(1);
                ValueOf(row, dates);
                return dates.Count > 0 ? dates[0] : null;
            });
    }

    /// <summary>Whether this is a template whose address interpolates a field.</summary>
    private static bool IsDynamicTemplate(Gen gen) =>
        gen.Type == "template" && (gen.Attr("value") ?? "").Contains("${{");
}
