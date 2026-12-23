using Tdcv2.Date;
using Tdcv2.Engine;
using Tdcv2.Expr;
using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Stats;

namespace Tdcv2.Output;

/// <summary>
/// Which columns can be empty on some row — asked of the config, before a row exists.
/// </summary>
/// <remarks>
/// <para>
/// A typed column is required or nullable, and that is written in the file's header, so it cannot
/// wait for the first blank to turn up. A blank travels: it starts where a value goes missing, a
/// <c>parent=</c> leaves a row out or a list holds an empty item, and passes through every column
/// computed from that one — a formula, a running total, a date measured from it, a branch of a
/// <c>&lt;mix&gt;</c>. Each construct's rule below is the one its engine follows.
/// </para>
/// <para>A column that only MAY be blank as far as the config can tell counts as one that can.</para>
/// </remarks>
internal sealed class BlankCells
{
    /// <summary>
    /// What is being asked about now: a column that reads itself (<c>prev</c>) adds no blank of its
    /// own.
    /// </summary>
    private readonly HashSet<object> _asking = new(ReferenceEqualityComparer.Instance);

    private readonly string? _inject;

    internal BlankCells(IReadOnlyList<PoolSpec> pools, string? inject)
    {
        Pools = pools;
        _inject = inject;
    }

    internal IReadOnlyList<PoolSpec> Pools { get; }

    /// <summary>Can a <c>&lt;data&gt;</c> text print nothing at all on some row?</summary>
    internal bool Template(string text, IReadOnlyList<SequenceSpec> specs) =>
        Interpolate.CanPrintNothing(text, _inject, name => Column(name, specs));

    /// <summary>Can <c>${{name}}</c> be empty on some row?</summary>
    internal bool Column(string name, IReadOnlyList<SequenceSpec> specs)
    {
        ColumnSource? source = ColumnSource.Resolve(name, specs, Pools);
        return source is not null && (source.Via.Any(WithoutRecord) || Value(source));
    }

    /// <summary>
    /// The same with the way there taken as open: can ONE element of a per-row pool's list be?
    /// </summary>
    internal bool Value(ColumnSource source)
    {
        if (source.Made is not null)
        {
            return false;
        }

        return source.Spec is { } spec
            ? Sequence(spec, source.Specs)
            : ColumnSource.FlagOwner(source.Name, source.Specs) is { } owner
                && Flag(source.Name, owner);
    }

    /// <summary>
    /// A flag is written for every row its column has, a row whose value went missing included.
    /// </summary>
    private static bool Flag(string name, SequenceSpec owner)
    {
        IEnumerable<Gen> gens = owner.Gen is { } gen
            ? new[] { gen }
            : owner.Branches?.Select(branch => branch.Gen) ?? Enumerable.Empty<Gen>();
        return owner.Parent is not null
            || owner.Branches?.All(branch => branch.IfExpr is not null) == true
            // `repeat="0..2"` may make no element at all, and then there is nothing to label.
            || gens.Any(one =>
                ColumnSource.WritesFlag(one, name) && Repeat.Parse(one.Attrs)?.Min == 0);
    }

    /// <summary>Can one element of the list a <c>repeat=</c> makes be empty?</summary>
    internal bool Element(ColumnSource source) =>
        source.Spec?.Gen is { } gen && Drawn(gen, source.Specs);

    /// <summary>
    /// Can this row have no record at the step: outside <c>parent=</c>, or a pool with no members?
    /// </summary>
    private bool WithoutRecord(ColumnSource.Step step) =>
        step.Spec.Parent is not null || (step.Pool is not null && NoMembers(step.Pool, step.Specs));

    private bool NoMembers(RowPoolSpec pool, IReadOnlyList<SequenceSpec> specs)
    {
        // `per="Day"` on a row whose Day is blank is no group at all.
        if (pool.Lifetime is GroupLifetime.Per per && Column(per.Column, specs))
        {
            return true;
        }

        return pool.Count switch
        {
            RowPoolCount.Fixed count => count.N < 1,
            RowPoolCount.Range count => count.Lo < 1,
            RowPoolCount.Column count =>
                Column(count.Name, specs) || !AtLeastOne(count.Name, specs),
            _ => true,
        };
    }

    private bool Sequence(SequenceSpec spec, IReadOnlyList<SequenceSpec> specs)
    {
        object key = (object?)spec.Gen ?? spec;
        if (!_asking.Add(key))
        {
            return false;
        }

        bool blank = spec.Parent is not null || Body(spec, specs);
        _asking.Remove(key);
        return blank;
    }

    private bool Body(SequenceSpec spec, IReadOnlyList<SequenceSpec> specs)
    {
        if (spec.Gen is not null)
        {
            return Generator(spec.Gen, specs);
        }

        if (spec.Branches is not null)
        {
            return spec.Branches.All(branch => branch.IfExpr is not null)
                || spec.Branches.Any(branch => Generator(branch.Gen, specs));
        }

        if (spec.Mix is not null)
        {
            return spec.Mix.Cases.Any(body => Case(body, specs));
        }

        if (spec.SwitchSpec is not null)
        {
            return Switch(spec.SwitchSpec, specs);
        }

        if (spec.Compute is TDCParser.OpenCloseElementContext compute)
        {
            return Compute.Compute.CanBeBlank(compute, name => Column(name, specs));
        }

        // Parts written one after another are empty only when every one of them is.
        return spec.Items?.All(item =>
            item.Field is not null
            || item.ConstantName is not null
            || (item.Gen is not null ? Generator(item.Gen, specs) : (item.Text ?? "").Length == 0)) == true;
    }

    private bool Case(Case body, IReadOnlyList<SequenceSpec> specs) =>
        body.Parts.All(part =>
            part.Gen is not null ? Generator(part.Gen, specs)
            : part.Mix is not null ? part.Mix.Cases.Any(inner => Case(inner, specs))
            : part.SwitchSpec is not null ? Switch(part.SwitchSpec, specs)
            : Template(part.Text ?? "", specs));

    private bool Switch(Switch table, IReadOnlyList<SequenceSpec> specs)
    {
        bool unmatched = table.Fallback is not null
            ? Case(table.Fallback, specs)
            : !AnswersEverything(table, specs) || Column(table.On, specs);
        return unmatched || table.Entries.Any(entry => Case(entry.Value, specs));
    }

    private bool Generator(Gen gen, IReadOnlyList<SequenceSpec> specs) =>
        Repeat.Parse(gen.Attrs)?.Min == 0 || Drawn(gen, specs);

    /// <summary>
    /// One value of a generator, after <c>missing=</c>, <c>mask=</c> and <c>case=</c> had their say.
    /// </summary>
    private bool Drawn(Gen gen, IReadOnlyList<SequenceSpec> specs)
    {
        if (Imperfections.ParseMissing(gen.Attrs) is { Probability: > 0, Token: "" })
        {
            return true;
        }

        // The shortest value there is, one character: does the mask leave anything of it?
        string? mask = gen.Attr("mask");
        return Transforms.FormatCell(mask, gen.Attr("case"), "x").Length == 0 || Generated(gen, specs);
    }

    private bool Generated(Gen gen, IReadOnlyList<SequenceSpec> specs)
    {
        bool Reads(string? name) => Column((name ?? "").Trim(), specs);
        var columns = new BlankExpr.Columns(
            name => Column(name, specs), name => HoldsList(name, specs));
        string value = gen.Attr("value") ?? "";
        switch (gen.Type)
        {
            case "text":
                return value.Split(',').Any(item => item.Trim().Length == 0);
            case "regex":
                return RegexGen.CanBeEmpty(value);
            case "advanced_regex":
                return AdvancedRegexGen.CanBeEmpty(value);
            case "formula":
                return BlankExpr.CanBeBlank(gen.Attr("expr") ?? "", columns);
            case "number":
                // A distribution whose parameter reads an empty cell has nothing to draw from.
                return !string.IsNullOrWhiteSpace(gen.Attr("distribution"))
                    && DistParams.ExpressionParams(gen.Attrs)
                        .Any(name => BlankExpr.ReadsBlank(gen.Attrs[name], columns));
            case "running":
                return Reads(gen.Attr("of"));
            case "stat":
                // A statistic of no values at all is no value; a count of them is 0.
                return (gen.Attr("op") ?? "").Trim() != "count" && Reads(gen.Attr("of"));
            case "date":
                return Reads(gen.Attr("of"))
                    || Reads(DateStep.ParseColumnOffset(gen.Attr("plus"))?.Column);
            case "file":
                // `row=` reads whatever the CSV line has there; a plain read refuses a blank cell.
                return !string.IsNullOrWhiteSpace(gen.Attr("row"));
            case "http":
                return true; // the service decides what a line holds
            default:
                return false;
        }
    }

    private bool HoldsList(string name, IReadOnlyList<SequenceSpec> specs)
    {
        ColumnSource? source = ColumnSource.Resolve(name, specs, Pools);
        return source is not null
            && (source.List || (source.Spec is { } spec && ListItems.SpecHoldsList(spec)));
    }

    /// <summary>Is the column a count that is never 0 — a <c>number</c> whose every value is above it?</summary>
    private static bool AtLeastOne(string name, IReadOnlyList<SequenceSpec> specs) =>
        ColumnSource.SpecNamed(name, specs)?.Gen is { Type: "number" } gen
        && gen.Attr("distribution") is null
        && NumberGen.EveryValueAbove(gen.Attrs, 0);

    /// <summary>
    /// Has a <c>&lt;switch&gt;</c> with no <c>&lt;default&gt;</c> an entry for every value its
    /// subject takes?
    /// </summary>
    /// <remarks>
    /// Known for a plain list; any other subject may hold a value nobody wrote down.
    /// </remarks>
    private static bool AnswersEverything(Switch table, IReadOnlyList<SequenceSpec> specs)
    {
        if (ColumnSource.SpecNamed(table.On, specs)?.Gen is not { Type: "text" } gen
            || gen.Attr("mask") is not null
            || Transforms.IsCaseTransform(gen.Attr("case") ?? ""))
        {
            return false;
        }

        var keys = table.Entries.SelectMany(entry => entry.Keys).ToHashSet(StringComparer.Ordinal);
        return (gen.Attr("value") ?? "").Split(',').All(item => keys.Contains(item.Trim()));
    }
}
