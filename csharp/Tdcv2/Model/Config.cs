using Tdcv2.Prng;

namespace Tdcv2.Model;

/// <summary>A single <c>&lt;gen&gt;</c>: its type plus every attribute, unparsed.</summary>
public sealed record Gen(string Type, IReadOnlyDictionary<string, string> Attrs)
{
    /// <summary>
    /// What each element of the cell was dealt, when the cell is drawn again: the new draw keeps it.
    /// Null in a config, where every generator deals for itself.
    /// </summary>
    internal IReadOnlyList<HeldElement>? Held { get; init; }

    /// <summary>What a value is TURNED INTO after it is drawn: spiked, blanked, re-spelled.</summary>
    private static readonly HashSet<string> ValueModifiers = new(StringComparer.Ordinal)
    {
        "anomaly", "anomaly_factor", "missing", "missing_as", "missing_when", "mask", "case",
    };

    // A box of its own, so that it is no part of what makes two gens equal, and a copy made by
    // `with` does not take the answer of the gen it was made from.
    private readonly Once _bare = new();

    /// <summary>A copy of the same gen, which works its bare form out again.</summary>
    /// <remarks>A copy constructor of a record runs no field initializer.</remarks>
    private Gen(Gen other)
    {
        _bare = new Once();
        Type = other.Type;
        Attrs = other.Attrs;
        Held = other.Held;
    }

    /// <summary>
    /// The same gen, its value left as it is drawn: nothing spikes, blanks or spells it. One object
    /// for each gen, because a run keeps what a gen was answered by the gen itself.
    /// </summary>
    internal Gen Bare
    {
        get
        {
            if (_bare.Value is { } found)
            {
                return found;
            }

            lock (_bare)
            {
                return _bare.Value ??= Attrs.Keys.Any(ValueModifiers.Contains)
                    ? new Gen(
                        Type,
                        Attrs.Where(attr => !ValueModifiers.Contains(attr.Key))
                            .ToDictionary(attr => attr.Key, attr => attr.Value, StringComparer.Ordinal))
                    {
                        Held = Held,
                    }
                    : this;
            }
        }
    }

    public bool Equals(Gen? other) =>
        other is not null
        && Type == other.Type
        && ReferenceEquals(Attrs, other.Attrs)
        && ReferenceEquals(Held, other.Held);

    public override int GetHashCode() => HashCode.Combine(Type, Attrs, Held);

    private sealed class Once
    {
        internal Gen? Value { get; set; }
    }

    public string? Attr(string name, string? fallback = null) =>
        Attrs.TryGetValue(name, out string? value) ? value : fallback;
}

/// <summary>What one element of a cell was dealt by a share of its generator.</summary>
/// <param name="Gen">The number, held to the length group the element was dealt; or null.</param>
/// <param name="Walk">
/// The way of a pattern along the branches the element was dealt; or null.
/// </param>
/// <param name="Key">The same for elements that were dealt the same.</param>
/// <param name="Body">
/// The cell of a pack that keeps a share, drawn again on the stream given with the share in place; it
/// answers null when the pack turns down whatever the share allows. Null for any other element.
/// </param>
/// <param name="Fate">
/// Whether <c>anomaly=</c> spiked the element and <c>missing=</c> blanked it; or null.
/// </param>
internal sealed record HeldElement(
    Gen? Gen, IElementWalk? Walk, string Key, Func<string, DrawnText?>? Body = null,
    Fate? Fate = null)
{
    /// <summary>An element with nothing but a fate.</summary>
    internal static HeldElement Of(Fate fate) => new(null, null, fate.Key, null, fate);

    /// <summary>The same element with its fate beside what it was dealt.</summary>
    internal HeldElement With(Fate fate) => this with { Fate = fate, Key = $"{Key}|{fate.Key}" };
}

/// <summary>What <c>anomaly=</c> and <c>missing=</c> dealt to one value.</summary>
/// <param name="Eligible">
/// Did <c>missing_when="_value &gt; 5"</c> pick the value? Noted where the condition asks about the
/// value itself: another one drawn in its place has to be answered the same, or the share would be a
/// share of other rows. Null anywhere else.
/// </param>
internal readonly record struct Fate(bool Spiked, bool Blank, bool? Eligible = null)
{
    internal string Key => $"{Spiked},{Blank},{Eligible}";
}

/// <summary>A text drawn for one cell.</summary>
/// <param name="Instant">The date it was printed from, or null when it is none.</param>
internal sealed record DrawnText(string Value, long? Instant);

/// <summary>
/// Writes one element of a pattern with weighted choices: the first draw is dealt its branches, and
/// every later one keeps them.
/// </summary>
internal interface IElementWalk
{
    /// <summary>The branches the element was dealt.</summary>
    string Path { get; }

    string Draw(Sfc32 prng);
}

/// <summary>
/// One piece of a <c>&lt;case&gt;</c> body: literal text, a generator, or a nested mix.
/// </summary>
/// <remarks>
/// A case concatenates its pieces, which is what lets a branch read as <c>A-</c> followed by a
/// pattern rather than as a separate prefix column.
/// </remarks>
/// <summary>
/// One piece of a <c>&lt;case&gt;</c> body: literal text, a generator, a nested mix, or a nested
/// switch.
/// </summary>
/// <remarks>
/// A nested <c>&lt;switch&gt;</c> contributes a value only — it has no <c>name</c>, so nothing can
/// interpolate it — and it looks its subject up over the rows of the branch it sits in.
/// </remarks>
public sealed record CasePart(string? Text, Gen? Gen, Mix? Mix, Switch? SwitchSpec = null);

/// <summary>One branch of a <c>&lt;mix&gt;</c> or <c>&lt;switch&gt;</c>.</summary>
/// <param name="Anomaly">
/// <c>&lt;case anomaly="true"&gt;</c> — a label only. It injects nothing; the branch's own
/// generator produces the outlier, and the flag column marks who chose it.
/// </param>
public sealed record Case(IReadOnlyList<CasePart> Parts, bool Anomaly);

/// <summary>
/// <c>&lt;mix name="X" percent="80,20"&gt;</c> — several ways to build one value, apportioned
/// exactly.
/// </summary>
/// <remarks>
/// Different from a conditional sequence: a conditional asks about another column, a mix asks for
/// a share of the run. It is how a column gets a rare shape — 2% malformed addresses, 5%
/// legacy-format ids — in a stated proportion rather than an approximate one.
/// </remarks>
/// <param name="Flag">
/// The name of a companion column marking the rows that took an anomalous case.
/// </param>
public sealed record Mix(string? Percent, string? Flag, IReadOnlyList<Case> Cases);

/// <summary>One <c>&lt;switch&gt;</c> entry: keys, and how to build the value when one matches.</summary>
public sealed record SwitchEntry(IReadOnlyList<string> Keys, Case Value);

/// <summary>
/// <c>&lt;switch name="X" on="Subject"&gt;</c> — a lookup table.
/// </summary>
/// <remarks>
/// A pure function of the subject's value, so unlike everything else here it consumes no
/// randomness of its own beyond what its cases' generators use. Currency from country, tax rate
/// from region: the pairing is a fact, not a choice.
/// </remarks>
public sealed record Switch(string On, IReadOnlyList<SwitchEntry> Entries, Case? Fallback);

/// <summary>One field of a compound sequence: a <c>&lt;gen name="X"&gt;</c> inside a sequence.</summary>
public sealed record Field(string Name, Gen Gen);

/// <summary>
/// One item of a composed sequence's body, in source order.
/// </summary>
/// <remarks>
/// A named <c>&lt;gen&gt;</c> or <c>&lt;data&gt;</c> is a field; an unnamed one is part of the
/// sequence's own value. Exactly one of the three is set.
/// </remarks>
/// <param name="Field">A named <c>&lt;gen&gt;</c> — a field, reached as <c>Name.Field</c>.</param>
/// <param name="Gen">An unnamed <c>&lt;gen&gt;</c> — drawn, and concatenated into the value.</param>
/// <param name="Text">A <c>&lt;data&gt;</c> literal between the gens.</param>
/// <param name="ConstantName">
/// Set beside <c>Text</c> for a named <c>&lt;data&gt;</c> — a constant field, and the only one that
/// costs no draw.
/// </param>
public sealed record Item(
    Field? Field = null, Gen? Gen = null, string? Text = null, string? ConstantName = null);

/// <summary>One branch of a conditional sequence; <c>IfExpr</c> is null on the fallback branch.</summary>
public sealed record Branch(string? IfExpr, Gen Gen);

/// <summary>A named <c>&lt;data&gt;</c> beside <c>&lt;gen if&gt;</c> branches: a field whose text never changes.</summary>
public sealed record ConstantField(string Name, string Text);

/// <summary>
/// One declared column.
/// </summary>
/// <remarks>
/// <para>Three shapes, and exactly one of the three is set:</para>
/// <list type="bullet">
///   <item><c>Gen</c> — a single value per row.</item>
///   <item>
///     <c>Fields</c> — a compound: several named values that belong together, each registered
///     under <c>Name.Field</c>. A generated address is one thing, not four unrelated columns that
///     happen to sit next to each other.
///   </item>
///   <item>
///     <c>Branches</c> — a conditional: the first branch whose condition holds produces the value,
///     so a column can depend on another column's value.
///   </item>
/// </list>
/// </remarks>
/// <param name="Parent">
/// <c>null</c>, <c>"Name"</c> or <c>"Name.value"</c> — the rows this column applies to.
/// Declaration order matters: a child may only name a parent declared before it.
/// </param>
/// <param name="Compute">
/// A <c>&lt;compute&gt;</c> tree instead of a <c>&lt;gen&gt;</c>. Held as <c>object</c> so the
/// model does not depend on the parser's generated classes.
/// </param>
/// <param name="RowPool">
/// A <c>&lt;pool per="row"&gt;</c> standing at this place among the sequences: built again for
/// every row, after the columns above it and before the ones below. It has no value of its own;
/// the rows below read it by its fields.
/// </param>
/// <param name="Constants">
/// Named <c>&lt;data&gt;</c> beside the <c>&lt;gen if&gt;</c> branches: constant fields of a
/// conditional sequence, read as <c>Name.field</c>. The same text on every row, whichever branch
/// fired or none, and no draw. Only alongside <c>Branches</c>.
/// </param>
public sealed record SequenceSpec(
    string Name,
    string? Parent,
    Gen? Gen,
    IReadOnlyList<Field>? Fields = null,
    IReadOnlyList<Item>? Items = null,
    IReadOnlyList<Branch>? Branches = null,
    object? Compute = null,
    Mix? Mix = null,
    Switch? SwitchSpec = null,
    IReadOnlyList<IReadOnlyList<string>>? DistinctGroups = null,
    bool Uniq = false,
    RowPoolSpec? RowPool = null,
    IReadOnlyList<ConstantField>? Constants = null)
{
    public bool IsMix => Mix is not null;

    public bool IsSwitch => SwitchSpec is not null;

    /// <summary>A sequence whose value is derived rather than drawn.</summary>
    public bool IsComputed => Compute is not null;

    public bool IsCompound => Fields is not null;

    /// <summary>
    /// A body read as ONE ordered list: unnamed items concatenate into the sequence's own value,
    /// named ones are fields beside it.
    /// </summary>
    /// <remarks>
    /// One list rather than two, because a sequence's gens draw in declaration order and that order
    /// is part of the cross-language contract. Splitting the body into "fields" and "parts" would
    /// make the draw order something to remember instead of something the shape guarantees.
    /// </remarks>
    public bool IsComposed => Items is not null;

    public bool IsConditional => Branches is not null;
}

/// <summary>
/// One <c>&lt;data&gt;</c> piece of a line.
/// </summary>
/// <param name="IfExpr">
/// The <c>if</c> attribute, or <c>null</c>. A part whose condition is false contributes nothing —
/// which is how a trailing comma is omitted on the last record.
/// </param>
/// <param name="Name">
/// <c>name="…"</c> — present when the piece is a COLUMN rather than decoration. Text output
/// ignores it; a columnar format uses it as the column's name.
/// </param>
/// <param name="Type">
/// <c>type="…"</c> — a declared column type, or <c>null</c> to let the generator feeding it decide.
/// </param>
public sealed record DataPart(string Text, string? IfExpr, string? Name = null, string? Type = null);

/// <summary>
/// One <c>&lt;line&gt;</c> of output: its <c>&lt;data&gt;</c> children, in order.
/// </summary>
/// <param name="IfExpr">
/// The <c>if</c> attribute, or <c>null</c>. A line whose condition is false is dropped whole — and
/// it is dropped before the delimiters are placed, so the line above it does not keep a separator
/// pointing at nothing.
/// </param>
/// <param name="Items">
/// Non-null for a <c>&lt;group&gt;</c>: the lines and groups it holds, printed together — once per
/// element with <c>Each</c>, or all or none by <c>IfExpr</c>. A group has no data parts of its own.
/// </param>
public sealed record Line(
    IReadOnlyList<DataPart> Parts, string? IfExpr, string? Each = null, IReadOnlyList<Line>? Items = null)
{
    /// <summary>True for a <c>&lt;group&gt;</c>.</summary>
    public bool IsGroup => Items is not null;
}

/// <summary>
/// Text emitted around the repeating body.
/// </summary>
/// <remarks>
/// Each is a list of lines, empty when the config does not declare that block. The three scopes
/// nest: the <c>*Block</c> pair wraps one record, the <c>*Line</c> pair wraps every line inside it,
/// and the two delimiters go only <em>between</em> records and between lines, never after the last
/// one. That last distinction is the whole reason a JSON config can be written at all — it is what
/// keeps a trailing comma off the final record.
/// </remarks>
public sealed record Fixtures(
    IReadOnlyList<Line> Before,
    IReadOnlyList<Line> After,
    IReadOnlyList<Line> BeforeBlock,
    IReadOnlyList<Line> AfterBlock,
    IReadOnlyList<Line> DelimiterBlock,
    IReadOnlyList<Line> BeforeLine,
    IReadOnlyList<Line> AfterLine,
    IReadOnlyList<Line> DelimiterLine)
{
    public static Fixtures Empty { get; } = new(
        Array.Empty<Line>(), Array.Empty<Line>(), Array.Empty<Line>(), Array.Empty<Line>(),
        Array.Empty<Line>(), Array.Empty<Line>(), Array.Empty<Line>(), Array.Empty<Line>());
}

/// <summary>
/// The parts of a config the engine works from.
/// </summary>
/// <remarks>
/// A deliberately small model: only what the golden fixtures exercise. Growing it one verified
/// fixture at a time is the point — a wider model with nothing checking it would just be a guess
/// about the reference implementation's behaviour.
/// </remarks>
/// <summary>
/// A <c>&lt;pool&gt;</c>: a small table computed once, before the rows.
///
/// A pool is a miniature <c>&lt;env&gt;</c> — its body holds the same
/// <c>&lt;sequence&gt;</c>, <c>&lt;mix&gt;</c>, <c>&lt;switch&gt;</c>, <c>&lt;uniq&gt;</c>
/// and <c>&lt;distinct&gt;</c>, and means the same thing by them. So it carries the fields
/// an <c>&lt;env&gt;</c> does, and the engine builds it with the ordinary machinery, handed
/// the member count where it usually gets the row count.
/// </summary>
public sealed class PoolSpec
{
    public PoolSpec(
        string name,
        int count,
        IReadOnlyList<SequenceSpec> sequences,
        IReadOnlyList<IReadOnlyList<string>> uniqGroups,
        IReadOnlyList<IReadOnlyList<string>> distinctGroups)
    {
        Name = name;
        Count = count;
        Sequences = sequences.ToArray();
        UniqGroups = uniqGroups.Select(g => (IReadOnlyList<string>)g.ToArray()).ToArray();
        DistinctGroups = distinctGroups.Select(g => (IReadOnlyList<string>)g.ToArray()).ToArray();
    }

    public string Name { get; }

    /// <summary>How many members. Separate from <c>&lt;env count&gt;</c>.</summary>
    public int Count { get; }

    public IReadOnlyList<SequenceSpec> Sequences { get; }

    public IReadOnlyList<IReadOnlyList<string>> UniqGroups { get; }

    public IReadOnlyList<IReadOnlyList<string>> DistinctGroups { get; }
}

/// <summary>
/// <c>count=</c> of a per-row pool — how many members ONE row's table holds.
/// </summary>
/// <remarks>
/// <para>
/// Kept beside the model so the validator and the engines read the attribute with the same
/// function: three spellings, and anything else is not a count.
/// </para>
/// <code>
/// count="3"      every row three members
/// count="1..4"   each row draws its own size, both ends included
/// count="Size"   the whole number the row holds in its column Size
/// </code>
/// <para>
/// Zero is a size like any other — an order with no lines, a customer with no address — so a
/// per-row pool, unlike a run-wide one, may be empty.
/// </para>
/// </remarks>
public abstract record RowPoolCount
{
    /// <summary>The most members one row's pool may hold. Only that row's table is in memory at a time.</summary>
    public const int MaxMembers = 10_000;

    private RowPoolCount()
    {
    }

    /// <summary>Every row the same number of members.</summary>
    public sealed record Fixed(int N) : RowPoolCount;

    /// <summary>Each row draws its own size from <c>Lo..Hi</c>.</summary>
    public sealed record Range(int Lo, int Hi) : RowPoolCount;

    /// <summary>The whole number the row holds in a column declared above the pool.</summary>
    public sealed record Column(string Name) : RowPoolCount;

    /// <summary>
    /// Read <c>count=</c> as one of the three spellings, or <c>null</c> when it is none of them —
    /// a fraction, a range that counts down, a size past <see cref="MaxMembers"/>, or anything
    /// that is not a number and not a name. Whether a name is a column declared above is the
    /// validator's question, not this one's.
    /// </summary>
    public static RowPoolCount? Parse(string? raw)
    {
        string text = (raw ?? "").Trimmed();
        if (Whole(text, out int n))
        {
            return n <= MaxMembers ? new Fixed(n) : null;
        }

        int dots = text.IndexOf("..", StringComparison.Ordinal);
        if (dots > 0 && Whole(text[..dots], out int lo) && Whole(text[(dots + 2)..], out int hi))
        {
            return lo <= hi && hi <= MaxMembers ? new Range(lo, hi) : null;
        }

        return IsName(text) ? new Column(text) : null;
    }

    /// <summary>
    /// True when a <c>&lt;pool&gt;</c> says how long its table lasts — <c>per=</c> (a row, or a
    /// column's value) or <c>renew=</c> (until the next row where a condition holds). Without
    /// either it is built once.
    /// </summary>
    public static bool DeclaresLifetime(IReadOnlyDictionary<string, string> attrs) =>
        attrs.ContainsKey("per") || attrs.ContainsKey("renew");

    /// <summary>Digits only — no sign, no point, no spaces — and small enough to compare with the limit.</summary>
    private static bool Whole(string text, out int value)
    {
        value = 0;
        if (text.Length == 0 || !text.All(c => c >= '0' && c <= '9'))
        {
            return false;
        }

        // Past the limit by any number of digits is still past it; saturate rather than overflow.
        value = text.TrimStart('0').Length > 9
            ? int.MaxValue
            : int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    private static bool IsName(string text) =>
        text.Length > 0
        && (Letter(text[0]) || text[0] == '_')
        && text.All(c => Letter(c) || (c >= '0' && c <= '9') || c == '_');

    private static bool Letter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
}

/// <summary>
/// A <c>&lt;pool per="row"&gt;</c>: a pool body exactly as a run-wide pool's, and a count read
/// per row.
/// </summary>
/// <param name="Body">The members, built by the same machinery a run-wide pool's are.</param>
/// <param name="Count">
/// <c>null</c> when the validator refused the count (TDC318): every row then has none, rather
/// than a guessed size.
/// </param>
/// <param name="Lifetime">
/// How long one table lasts when it is shared by a group of rows (<c>per="Day"</c>,
/// <c>renew=</c>); <c>null</c> for a table per row (<c>per="row"</c>). See <c>GroupPool</c>.
/// </param>
public sealed record RowPoolSpec(PoolSpec Body, RowPoolCount? Count, GroupLifetime? Lifetime = null)
{
    public string Name => Body.Name;
}

/// <summary>How long a group pool's table lasts.</summary>
public abstract record GroupLifetime
{
    private GroupLifetime()
    {
    }

    /// <summary><c>per="Day"</c>: one table for every value of the column, shared by the rows that hold it.</summary>
    public sealed record Per(string Column) : GroupLifetime;

    /// <summary><c>renew="…"</c>: a new table on row 1 and on every row where the condition holds.</summary>
    public sealed record Renew(string Expression) : GroupLifetime;

    /// <summary>
    /// The lifetime a pool's attributes declare, or <c>null</c> for a table per row.
    /// </summary>
    /// <remarks>
    /// <c>renew=</c> first: with both written the validator refuses the pool (TDC322), and a
    /// refused config never reaches an engine.
    /// </remarks>
    public static GroupLifetime? Of(IReadOnlyDictionary<string, string> attrs)
    {
        if (attrs.TryGetValue("renew", out string? renew))
        {
            return new Renew(renew.Trimmed());
        }

        string per = (attrs.GetValueOrDefault("per") ?? "").Trimmed();
        return per.Length > 0 && per != "row" ? new Per(per) : null;
    }
}

/// <summary>
/// One <c>&lt;assert that="…" says="…"/&gt;</c> as written.
/// </summary>
/// <remarks>
/// A statement about the whole run, like <c>&lt;uniq&gt;</c> and <c>&lt;distinct&gt;</c>, which is
/// why it sits in <c>&lt;env&gt;</c> rather than beside a column.
/// </remarks>
/// <summary>
/// One <c>&lt;assert that="…"/&gt;</c> or <c>&lt;assert each="…"/&gt;</c> as written.
/// </summary>
/// <remarks>
/// Exactly one of the two conditions is filled: <c>That</c> is read ONCE over whole-run values,
/// <c>Each</c> on every row.
/// </remarks>
public sealed record AssertSpec(string That, string Says, string Each = "");

public sealed class Config
{
    public Config(
        int count,
        string seed,
        string? locale,
        string? inject,
        int regexMaxLength,
        IReadOnlyList<SequenceSpec> sequences,
        IReadOnlyList<Line> block,
        Fixtures fixtures,
        string? mode = null,
        string? engine = null,
        IReadOnlyList<IReadOnlyList<string>>? envUniqGroups = null,
        IReadOnlyList<IReadOnlyList<string>>? envDistinctGroups = null,
        IReadOnlyList<PoolSpec>? pools = null,
        IReadOnlyList<AssertSpec>? asserts = null)
    {
        Count = count;
        Seed = seed;
        Locale = locale;
        Inject = inject;
        RegexMaxLength = regexMaxLength;
        Sequences = sequences.ToArray();
        Block = block.ToArray();
        Fixtures = fixtures;
        Mode = mode;
        Engine = engine;
        EnvUniqGroups = DeepCopy(envUniqGroups);
        EnvDistinctGroups = DeepCopy(envDistinctGroups);
        Pools = pools is null ? Array.Empty<PoolSpec>() : pools.ToArray();
        Asserts = asserts is null ? Array.Empty<AssertSpec>() : asserts.ToArray();
    }

    public int Count { get; }

    public string Seed { get; }

    public string? Locale { get; }

    public string? Inject { get; }

    public int RegexMaxLength { get; }

    public IReadOnlyList<SequenceSpec> Sequences { get; }

    public IReadOnlyList<Line> Block { get; }

    /// <summary>Every <c>&lt;pool&gt;</c> declared in <c>&lt;env&gt;</c>.</summary>
    public IReadOnlyList<PoolSpec> Pools { get; }

    public Fixtures Fixtures { get; }

    /// <summary>
    /// <c>&lt;env mode="memory"|"disk"&gt;</c> — how much of a run may be held at once, or
    /// <c>null</c> when the config does not say.
    /// </summary>
    public string? Mode { get; }

    /// <summary><c>&lt;env engine="1"|"2"|"3"&gt;</c> — an engine asked for outright.</summary>
    public string? Engine { get; }

    public IReadOnlyList<IReadOnlyList<string>> EnvUniqGroups { get; }

    public IReadOnlyList<IReadOnlyList<string>> EnvDistinctGroups { get; }

    /// <summary>Every <c>&lt;assert&gt;</c> declared in <c>&lt;env&gt;</c>.</summary>
    public IReadOnlyList<AssertSpec> Asserts { get; }

    /// <summary>
    /// A copy with the runtime parameters replaced; a <c>null</c> argument keeps what
    /// <c>&lt;env&gt;</c> declared.
    /// </summary>
    /// <remarks>
    /// Code wins over the file. A test that pins <c>seed</c> needs that value to hold even when the
    /// config it borrowed carries a seed of its own — otherwise the override would be advice rather
    /// than a setting.
    /// </remarks>
    public Config Override(int? newCount, string? newSeed, string? newLocale) =>
        new(
            newCount ?? Count,
            newSeed ?? Seed,
            newLocale ?? Locale,
            Inject,
            RegexMaxLength,
            Sequences,
            Block,
            Fixtures,
            Mode,
            Engine,
            EnvUniqGroups,
            EnvDistinctGroups,
            Pools,
            Asserts);

    /// <summary>
    /// A copy whose engine selection comes from the caller rather than from <c>&lt;env&gt;</c>.
    /// </summary>
    /// <remarks>
    /// The two settings replace each other rather than layering, because they answer the same
    /// question at different levels of detail: naming an engine says which one, naming a mode says
    /// what the run may cost. Keeping the file's <c>engine="1"</c> alongside a caller's
    /// <c>mode="disk"</c> would let the more specific of the two win from the wrong source — the
    /// router reads the engine first, so the config would quietly beat the command line.
    ///
    /// <c>mode="sequential"</c> stays, whatever the caller asks. It is not a cost but the order the
    /// rows are computed in, and a config whose <c>prev()</c> lost it was told to add the attribute
    /// it carries. Beside another engine the router names the two that contradict.
    /// </remarks>
    public Config WithEngineSelection(string? newEngine, string? newMode) =>
        newEngine is null && (newMode is null || InOrder)
            ? this
            : new Config(
                Count,
                Seed,
                Locale,
                Inject,
                RegexMaxLength,
                Sequences,
                Block,
                Fixtures,
                newEngine is null ? newMode : InOrder ? Mode : null,
                newEngine,
                EnvUniqGroups,
                EnvDistinctGroups,
                Pools,
                Asserts);

    /// <summary>Whether rows are computed one after another, so <c>prev()</c> has a row to read.</summary>
    public bool InOrder => Mode?.Trimmed() == "sequential";

    /// <summary>The same config under a different seed.</summary>
    /// <remarks>
    /// One caller: a pack generator, whose body is seeded from the column that draws it rather
    /// than from the run, so the same pack in two columns is two draws instead of one repeated.
    /// </remarks>
    public Config WithSeed(string newSeed) =>
        new(
            Count,
            newSeed,
            Locale,
            Inject,
            RegexMaxLength,
            Sequences,
            Block,
            Fixtures,
            Mode,
            Engine,
            EnvUniqGroups,
            EnvDistinctGroups,
            Pools,
            Asserts);

    /// <summary>The same config with another set of sequences: a pack body's, in place of the run's.</summary>
    public Config WithSequences(IReadOnlyList<SequenceSpec> newSequences) =>
        new(
            Count,
            Seed,
            Locale,
            Inject,
            RegexMaxLength,
            newSequences,
            Block,
            Fixtures,
            Mode,
            Engine,
            EnvUniqGroups,
            EnvDistinctGroups,
            Pools,
            Asserts);

    private static IReadOnlyList<IReadOnlyList<string>> DeepCopy(
        IReadOnlyList<IReadOnlyList<string>>? groups) =>
        groups is null
            ? Array.Empty<IReadOnlyList<string>>()
            : groups.Select(g => (IReadOnlyList<string>)g.ToArray()).ToArray();
}
