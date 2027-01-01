using Tdcv2.Date;
using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Packs;
using Tdcv2.Parser;

namespace Tdcv2.Engine;

/// <summary>Which generators of a body are drawn again, and where.</summary>
/// <param name="Stream">
/// The redraw: a generator drawn again takes a stream of its own with this name in it.
/// </param>
/// <param name="From">Only generators this loose, or looser, are drawn again.</param>
/// <param name="Met">Told how loose each generator is that a cell was made by.</param>
internal sealed record DrawnAgain(string Stream, Firmness From, Action<Firmness> Met);

/// <summary>
/// A cell of a generator pack drawn again, with the shares of the pack's body where they were dealt.
/// </summary>
/// <remarks>
/// <para>
/// A pack may keep a share and draw a number beside it: a country of 70/20/10 and then five digits.
/// When a <c>&lt;distinct&gt;</c> or a <c>&lt;uniq&gt;</c> finds the text of such a cell taken, other
/// digits are as good and another country is not. So the body is built a second time off the SAME
/// seed: every list, every case and every length comes off the deck that dealt it the first time,
/// and only the generators that are loose on their rows draw off a stream of their own, named for
/// the redraw. The builder of the streaming engines answers a row at a time, so a redraw costs one
/// row in either engine.
/// </para>
/// <para>
/// Two kinds of the body's sequences stand firm. One that decides which rows another stands on — an
/// <c>if=</c>, the subject of a <c>&lt;switch&gt;</c>, a <c>parent=</c> — for a row that moved to
/// another branch would take a card its deck did not give it. And one whose value decides by itself
/// whether it goes missing, for another value may be answered otherwise.
/// </para>
/// <para>The port of the reference's <c>sequence/pack-redraw.ts</c>.</para>
/// </remarks>
internal static class PackRedraw
{
    /// <summary>
    /// Attempts a body with a <c>&lt;valid&gt;</c> is given before its shares are dealt again too.
    /// </summary>
    private const int ValidAttempts = 50;

    /// <summary>The body of a pack that apportions a share over the whole column.</summary>
    /// <param name="Sequences">With the parameters of the caller put in.</param>
    /// <param name="Guard">Its <c>&lt;valid&gt;</c>, or null.</param>
    internal sealed record Body(
        IReadOnlyList<SequenceSpec> Sequences, string Output, string Inject,
        TDCParser.OpenCloseElementContext? Guard)
    {
        /// <summary>
        /// The run the body is built over: the rows of <paramref name="config"/>, under the seed of
        /// the column that names the pack.
        /// </summary>
        internal Config Over(Config config, string seed, string streamId) =>
            new(
                config.Count, seed + "|" + streamId, config.Locale, Inject, config.RegexMaxLength,
                Sequences, config.Block, config.Fixtures, config.Mode, config.Engine);
    }

    /// <summary>
    /// The body of a pack that keeps a share; null when <paramref name="gen"/> is no such pack.
    /// </summary>
    internal static Body? BodyOf(Gen gen, MemoryEngine.Ctx ctx)
    {
        if (!MemoryEngine.PackNeedsWholeColumn(gen, ctx))
        {
            return null;
        }

        PackBody body = ctx.Packs.Load(gen.Attr("value") ?? "", MemoryEngine.PackLocale(gen, ctx)).Body!;
        if (body.Single is not { } single)
        {
            return new Body(
                PackGenerator.Pin(body.Sequences, gen.Attrs).Specs, body.Output, body.Inject,
                body.Validate);
        }

        // A lone <gen> is the one-sequence body `value` with one unnamed part, keyed `value#p0` on
        // every engine.
        var value = new SequenceSpec(
            PackGenerator.SingleName, null, null, Items: new[] { new Item(Gen: single) });
        return new Body(
            new[] { value }, "${{" + PackGenerator.SingleName + "}}", body.Inject, body.Validate);
    }

    /// <summary>
    /// Is this a pack whose body is laid out over the column, a share of it on every cell?
    /// </summary>
    /// <remarks>
    /// Under <c>distinct="true"</c> a cell chooses its values and is dealt none.
    /// </remarks>
    internal static bool LaysOutBody(Gen gen, MemoryEngine.Ctx ctx) =>
        MemoryEngine.PackNeedsWholeColumn(gen, ctx)
        && Repeat.Parse(gen.Attrs) is not { Distinct: true };

    /// <summary>How firmly a cell of such a pack stands.</summary>
    /// <remarks>
    /// Where the pack turns values down, a redraw may have to deal the shares again: the last resort.
    /// </remarks>
    internal static Firmness FirmnessOf(Gen gen, MemoryEngine.Ctx ctx) =>
        BodyOf(gen, ctx) is { Guard: not null } ? Firmness.Dealt : LoosestInBody(gen, ctx);

    /// <summary>
    /// How loose the loosest generator is that such a body draws again; <c>Dealt</c> when there is
    /// none, or when the body holds what has no form a row at a time.
    /// </summary>
    private static Firmness LoosestInBody(Gen gen, MemoryEngine.Ctx ctx)
    {
        if (!LaysOutBody(gen, ctx)
            || BodyOf(gen, ctx) is not { } body
            || !body.Sequences.All(spec => BuiltByRow(spec, ctx)))
        {
            return Firmness.Dealt;
        }

        IReadOnlySet<SequenceSpec> firm = RowDeciders(body.Sequences);
        // A pack in the body that keeps a share of its own is as loose as what is loose in it.
        return body.Sequences
            .Where(spec => !firm.Contains(spec))
            .SelectMany(BodyWalk.GensOf)
            // A value that decides by itself whether it goes missing stands as it was drawn.
            .Where(one => !BoundColumns.ReadsOwnValue(one.Attr("missing_when")))
            .Select(one => LaysOutBody(one, ctx) ? LoosestInBody(one, ctx) : LoosenessOf(one, ctx))
            .Aggregate(Firmness.Dealt, DistinctShares.Least);
    }

    /// <summary>
    /// How loose a generator of a body is; <c>Fixed</c> for one that the body's own builder looks
    /// into.
    /// </summary>
    internal static Firmness LoosenessOf(Gen gen, MemoryEngine.Ctx ctx) =>
        LaysOutBody(gen, ctx) ? Firmness.Fixed
        : DateOffset.IsOffset(gen.Type, gen.Attrs) ? OffsetLooseness(gen)
        : DistinctShares.FirmnessOf(gen, ctx);

    /// <summary>
    /// A date measured from another one draws its distance only when that is a range.
    /// </summary>
    internal static Firmness OffsetLooseness(Gen gen) =>
        DateStep.ParseOffset(gen.Attr("plus")).Offset is { } offset && offset.Lo != offset.Hi
            ? Firmness.Drawn
            : Firmness.Fixed;

    /// <summary>Can the builder of the streaming engines make this sequence?</summary>
    private static bool BuiltByRow(SequenceSpec spec, MemoryEngine.Ctx ctx) =>
        !UniqShape.NeedsColumn(spec)
        && !BodyWalk.GensOf(spec).Any(
            gen => StreamRefusals.RejectsAndApportions(gen, ctx.Packs, ctx.Config.Locale));

    /// <summary>
    /// The sequences of a body that decide which rows another one stands on, and those they read.
    /// </summary>
    internal static IReadOnlySet<SequenceSpec> RowDeciders(IReadOnlyList<SequenceSpec> specs) =>
        BodyReads.ReadBy(
            specs.SelectMany(spec => new[] { spec.Parent }
                    .Concat((spec.Branches ?? Array.Empty<Branch>()).Select(branch => branch.IfExpr))
                    .Concat(BodyWalk.SwitchesOf(spec).Select(body => (string?)body.On))
                    .Concat(BodyWalk.GensOf(spec).Select(gen => gen.Attr("missing_when"))))
                .OfType<string>()
                .ToList(),
            specs);

    /// <summary>
    /// What draws a pack's column again: the cell at a place among the cells of the column, drawn on
    /// the stream given; null when the <c>&lt;valid&gt;</c> of the pack turned down whatever the
    /// shares of the cell allow. Null itself for a column with nothing to hold or nothing to draw.
    /// </summary>
    internal static Func<int, string, DrawnText?>? RedrawsOfBody(
        Gen gen, string seed, string streamId, MemoryEngine.Ctx ctx)
    {
        if (LoosestInBody(gen, ctx) == Firmness.Dealt || BodyOf(gen, ctx) is not { } body)
        {
            return null;
        }

        MemoryEngine.Ctx inner = ctx with { Config = body.Over(ctx.Config, seed, streamId) };
        var cells = new Dictionary<string, BodyCells>(StringComparer.Ordinal);
        Made MadeAt(string stream, int place)
        {
            if (!cells.TryGetValue(stream, out BodyCells? made))
            {
                cells[stream] = made = new BodyCells(body, inner, stream);
            }

            return made.At(place);
        }

        return (place, stream) =>
        {
            // The builds are shared by the threads of a run, and one cell is made at a time.
            lock (cells)
            {
                if (body.Guard is not { } guard)
                {
                    return MadeAt(stream, place).Cell;
                }

                for (int attempt = 1; attempt <= ValidAttempts; attempt++)
                {
                    Made made = MadeAt($"{stream}|valid|{attempt}", place);
                    if (Compute.Compute.EvaluatePredicate(guard, made.Engine.FieldsOf(place)))
                    {
                        return made.Cell;
                    }
                }

                return null;
            }
        };
    }

    /// <summary>A cell drawn again, and the build of the body it was made from.</summary>
    private sealed record Made(DrawnText Cell, StreamEngine Engine);

    /// <summary>One redraw of a body.</summary>
    /// <remarks>
    /// <para>
    /// The loosest generators the cell was made by are drawn again, and the rest stand: where a
    /// number is beside a list of names, each name as frequent as the next, the names stay. Which
    /// generators a cell is made by is known once it was made, so a cell without a number is made
    /// twice.
    /// </para>
    /// <para>
    /// What <c>missing=</c> left blank goes last of all, as <c>Dealt</c>: only a cell with nothing
    /// else to draw has its blanks filled.
    /// </para>
    /// </remarks>
    private sealed class BodyCells
    {
        private readonly Body _body;
        private readonly MemoryEngine.Ctx _ctx;
        private readonly string _stream;

        /// <summary>The column whose date the cell prints, or null.</summary>
        private readonly string? _dated;
        private readonly Dictionary<Firmness, StreamEngine> _builds = new();
        private Firmness _loosest = Firmness.Fixed;
        private int _lastPlace = -1;
        private Made? _last;

        internal BodyCells(Body body, MemoryEngine.Ctx ctx, string stream)
        {
            _body = body;
            _ctx = ctx;
            _stream = stream;
            _dated = Interpolate.SoleReference(body.Output, body.Inject);
        }

        internal Made At(int place)
        {
            if (_last is null || place != _lastPlace)
            {
                _loosest = Firmness.Fixed;
                _last = MadeFrom(Firmness.Drawn, place);
                Firmness found = _loosest;
                if (found is not (Firmness.Drawn or Firmness.Fixed))
                {
                    _last = MadeFrom(found, place);
                }

                _lastPlace = place;
            }

            return _last;
        }

        private Made MadeFrom(Firmness from, int place)
        {
            if (!_builds.TryGetValue(from, out StreamEngine? engine))
            {
                _builds[from] = engine = StreamEngine.OfBody(
                    _ctx,
                    new DrawnAgain(
                        _stream, from, met => _loosest = DistinctShares.Least(_loosest, met)),
                    true);
            }

            string value = Interpolate.Apply(_body.Output, _body.Inject, engine.RowOfBody(place));
            long? date = _dated is null ? null : engine.InstantAt(_dated, place);
            return new Made(new DrawnText(value, date), engine);
        }
    }

    /// <summary>
    /// A column of a body with <c>missing=</c>, its values drawn again.
    /// </summary>
    /// <remarks>
    /// No cell becomes blank, and one that is stays so while the cell of the pack has anything else
    /// to draw.
    /// </remarks>
    /// <param name="gen">The generator as it is written.</param>
    /// <param name="was">The column as it was drawn first.</param>
    /// <param name="again">The redraw.</param>
    /// <param name="redrawn">
    /// Finishes the values drawn again with the modifiers of the generator it is given.
    /// </param>
    internal static FinishedColumn BlanksLast(
        Gen gen, FinishedColumn was, DrawnAgain again, Func<Gen, FinishedColumn> redrawn)
    {
        FinishedColumn drawn = redrawn(gen);

        // The blanks of a list belong to its elements, and stay where they were dealt.
        if (Repeat.Parse(gen.Attrs) is not null)
        {
            return drawn;
        }

        Func<string, bool> missed = DistinctRepair.MissingTextOf(gen);
        FinishedColumn filled = redrawn(
            new Gen(gen.Type, NumberGen.WithoutMissing(gen.Attrs)) { Held = gen.Held });
        return StreamModifiers.Printing(drawn, row =>
        {
            if (was.Column(row) is not { } text || !missed(text))
            {
                return drawn;
            }

            // Left blank by a condition, it is blank whatever is drawn.
            if (gen.Attrs.ContainsKey("missing_when"))
            {
                return was;
            }

            again.Met(Firmness.Dealt);
            return again.From > Firmness.Dealt ? was : filled;
        });
    }
}
