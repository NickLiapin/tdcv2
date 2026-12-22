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
/// column has no array, so it answers row by row: a drawn date rebuilds the row's draw with the
/// dates kept, a walked axis reads its own step, and an offset keeps the date it landed on. A cell
/// <c>missing=</c> blanked has no date, as in memory.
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
    /// A column replaced after it registered here — an env-level group repairing it — loses its
    /// entry (see <see cref="Put"/>): its text is then the repair's, and an offset reads that.
    /// </remarks>
    private readonly Dictionary<string, Func<int, long?>> _instants = new(StringComparer.Ordinal);

    /// <summary>Columns some date offset measures from, wherever the offset stands.</summary>
    private HashSet<string> _offsetSources = new(StringComparer.Ordinal);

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
        Put(spec.Name, offset.Resolve);
        _instants[spec.Name] = offset.InstantAt;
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
    private Column BranchDateOffset(string streamId, IReadOnlyDictionary<string, string> attrs, Domain domain)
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
        return row =>
        {
            if (!domain.Has(row))
            {
                return null;
            }

            // An unknown column or a bad plus= is a diagnostic, not a crash.
            if (!reads.Has(of)
                || (!parsed.Ok && byColumn is null)
                || (byColumn is not null && !reads.Has(byColumn.Column)))
            {
                return "";
            }

            string? text = reads.ValueAt(of, row);
            if (string.IsNullOrWhiteSpace(text)
                || DateOffset.StartOfRow(column, attrs, reads.InstantsOf(of), row, text) is not { } start)
            {
                return "";
            }

            PlainDateTime landed;
            if (byColumn is not null)
            {
                if (DateOffset.StepsFromColumn(column, byColumn, reads.ValueAt(byColumn.Column, row), row)
                    is not { } steps)
                {
                    return "";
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
                return "";
            }

            if (!Calendar.InPrintableYears(landed))
            {
                throw DateOffset.OutsideTheCalendar(column, row);
            }

            return DateFormatter.Format(landed, format, printIn);
        };
    }

    /// <summary>
    /// The instants of a plain date column that some offset measures from, row by row.
    /// </summary>
    /// <remarks>
    /// A walked axis reads its own step; a drawn date rebuilds the row's draw — same stream, same
    /// row — with the dates kept, so the instant is the date whose text the row printed. A blank
    /// cell, outside the parent or blanked by <c>missing=</c>, has none. A repeating column keeps
    /// none in memory either, so an offset reads its text there as here.
    /// </remarks>
    private void LazyInstants(SequenceSpec spec, Domain domain)
    {
        Gen? gen = spec.Gen;
        if (gen is null
            || gen.Type != "date"
            || !_offsetSources.Contains(spec.Name)
            || _instants.ContainsKey(spec.Name)
            || Repeat.Parse(gen.Attrs) is not null)
        {
            return;
        }

        string name = spec.Name;
        bool Blank(int row) => string.IsNullOrEmpty(ValueAt(name, row));
        if (gen.Attrs.GetValueOrDefault("order") == "sequential")
        {
            DateGen.Axis axis = DateGen.DateAxis(gen.Attrs, LocaleOf(gen.Attrs), _nowMillis);
            bool cycle = gen.Attrs.GetValueOrDefault("cycle") != "false";
            _instants[name] = row =>
            {
                int r = Blank(row) ? -1 : domain.PopIndexAt(row);
                if (r < 0)
                {
                    return null;
                }

                long k = axis.Size is long size ? MemoryEngine.SequentialIndex(size, r, cycle) : r;
                return Calendar.ToEpochMillis(axis.ValueAt(k));
            };
            return;
        }

        Reads reads = _reads;
        _instants[name] = row => Blank(row) ? null : DrawnInstantAt(reads, gen, row, name);
    }

    /// <summary>
    /// The date behind row <paramref name="row"/> of a drawn date column, from the very build the
    /// column's value came out of.
    /// </summary>
    private long? DrawnInstantAt(Reads reads, Gen gen, int row, string streamId)
    {
        MemoryEngine.Ctx ctx = OneRowCtx(reads, row, streamId);
        Sfc32 prng = Seekable.Generator(_seed, streamId, row);
        var instants = new List<long?>(1);
        MemoryEngine.Finish(
            MemoryEngine.Generate(gen, 1, prng, ctx, instants, _ => row),
            gen.Attrs, prng, new bool[1], instants, ctx, _ => row);
        return instants.Count > 0 ? instants[0] : null;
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
            Http: _http);
        Put(name, row =>
            domain.Has(row)
                ? MemoryEngine.DynamicTemplateAt(
                    gen, name, row, new StreamLookup(this, row, reads), ctx)
                : null);
    }

    /// <summary>Whether this is a template whose address interpolates a field.</summary>
    private static bool IsDynamicTemplate(Gen gen) =>
        gen.Type == "template" && (gen.Attr("value") ?? "").Contains("${{");
}
