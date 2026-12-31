using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Tdcv2.Distribution;
using Tdcv2.Prng;
using Tdcv2.Stats;
using Tdcv2.Unicode;

namespace Tdcv2.Generators;

/// <summary>
/// <c>&lt;gen type="advanced_regex" .../&gt;</c> — the same finite subset, plus exact shares.
/// </summary>
/// <remarks>
/// <para><c>(?%{70:RU;20:US;10:DE})</c></para>
/// <para>
/// Seventy per cent of the column reads <c>RU</c>, exactly — not "seventy per cent on average".
/// Branches are themselves full patterns, so a weighted choice can hold a weighted choice.
/// </para>
/// <para>
/// It lives beside the plain <c>regex</c> generator rather than inside it, because an exact share is
/// only meaningful over a whole column. That forces a different way of generating: every row is
/// built <b>together</b>, level by level, with rows bucketed by the branch they were assigned. The
/// plain generator builds one value at a time and never has to know how many rows there are.
/// </para>
/// <para>
/// A consequence worth stating: the two dialects consume the generator in different orders, so the
/// same pattern produces different data under <c>regex</c> and <c>advanced_regex</c>. That is not a
/// defect to be reconciled — it follows from what an exact share requires.
/// </para>
/// </remarks>
public static class AdvancedRegexGen
{
    /// <summary>Inside a weighted branch these end it, on top of the usual <c>)</c> and <c>|</c>.</summary>
    private static readonly HashSet<string> BranchStop = new(StringComparer.Ordinal) { ";", "}" };

    private static readonly Regex AlphabetName = new("^[A-Za-z0-9._-]+$", RegexOptions.Compiled);

    private static readonly HashSet<string> NoStop = new(StringComparer.Ordinal);

    public abstract record Node
    {
        public sealed record Empty : Node;

        public sealed record Literal(string Value) : Node;

        public sealed record Chars(IReadOnlyList<string> Values) : Node;

        public sealed record Sequence(IReadOnlyList<Node> Parts) : Node;

        public sealed record Alternation(IReadOnlyList<Node> Choices) : Node;

        public sealed record Repeat(Node Inner, int Min, int Max) : Node;

        public sealed record Capture(int Index, Node Inner, long MaxLength) : Node;

        public sealed record Backref(int Index) : Node;

        public sealed record Weighted(IReadOnlyList<Branch> Choices) : Node;

        /// <summary>
        /// <c>(?if{sex=male:MR;sex=female:MS})</c> — pick a branch from what an EARLIER named
        /// group produced on this row.
        /// </summary>
        /// <remarks>
        /// The one construct here that reads rather than draws. Everything else decides a row
        /// from randomness alone, which is why a pattern could describe an address or an
        /// identifier but never a title that agrees with a sex chosen two characters earlier.
        /// Branches are tried in the order written and the first match wins, so a <c>*</c> is an
        /// "otherwise" wherever it stands — and a row matching NO branch produces nothing at all,
        /// which is what <c>*</c> exists to prevent.
        /// </remarks>
        public sealed record Conditional(IReadOnlyList<CondBranch> Branches) : Node;
    }

    public sealed record Branch(double Percent, Node Inner);

    /// <summary>One branch of <c>(?if{…})</c>; <c>Test</c> is null for the <c>*</c> branch.</summary>
    public sealed record CondBranch(CondTest? Test, Node Inner);

    /// <summary>Which capture a branch reads, and the text it must equal.</summary>
    public sealed record CondTest(int Capture, string Value);

    /// <summary>One row under construction: what it has so far, and what its groups captured.</summary>
    internal sealed class RowState
    {
        internal readonly StringBuilder Out = new();
        internal readonly Dictionary<int, string> Captures = new();

        /// <summary>
        /// Every weighted branch this row was dealt, in the order it met them — kept only when a
        /// unique column asks, so it can redraw the row along the SAME branches. <c>null</c>
        /// otherwise.
        /// </summary>
        internal List<(Node.Weighted Node, int Branch)>? Dealt;
    }

    /// <summary>
    /// An <c>advanced_regex</c> column, walked one row at a time in row order when it has a column
    /// of its own.
    /// </summary>
    /// <remarks>
    /// Every draw a row makes comes from its own seekable stream, and every weighted choice
    /// <c>(?%{70:RU;30:US})</c> keeps a deck of its own, keyed <c>{streamId}#arx{k}</c> with
    /// <c>k</c> the choice's place in the pattern, and deals its next card to the next row that
    /// REACHES it. Which rows reach a choice nested under another, or under a repeat, is decided by
    /// the rows before them — never by the rows after — so a longer run deals the same branches to
    /// the same rows. Without a column (<paramref name="seed"/> null), the rows are walked as one
    /// bucket and each choice is dealt from a deck keyed by a draw.
    /// </remarks>
    public static IReadOnlyList<string> Column(
        IReadOnlyDictionary<string, string> attrs,
        int count,
        int documentMaxLength,
        Sfc32 prng,
        string? seed,
        string? streamId,
        Func<int, int> rowAt)
    {
        Node root = CompiledFor(
            attrs.GetValueOrDefault("value", ""), RegexGen.LimitOf(attrs, documentMaxLength));
        var rows = new List<RowState>(count);
        for (int i = 0; i < count; i++)
        {
            rows.Add(new RowState());
        }

        DealRows(root, rows, prng, seed, streamId, rowAt);
        return rows.Select(r => r.Out.ToString()).ToArray();
    }

    /// <summary>
    /// Fills <paramref name="rows"/> the way <see cref="Column"/> deals them — shared with a
    /// <c>uniq="true"</c> column, so it plans from exactly the values the plain column would have
    /// written.
    /// </summary>
    internal static void DealRows(
        Node root,
        List<RowState> rows,
        Sfc32 prng,
        string? seed,
        string? streamId,
        Func<int, int> rowAt)
    {
        if (seed is null || streamId is null)
        {
            GenerateInto(root, rows, prng, null);
            return;
        }

        Func<Node.Weighted, int> deal = ChoiceDealer(root, seed, streamId);
        for (int i = 0; i < rows.Count; i++)
        {
            Sfc32 draw = Seekable.Generator(seed, streamId, rowAt(i));
            GenerateInto(root, new List<RowState> { rows[i] }, draw, deal);
        }
    }

    /// <summary>
    /// Deals every weighted choice of a pattern from a deck of its own, keyed
    /// <c>{streamId}#arx{k}</c> with <c>k</c> the choice's place in the pattern: its next card goes
    /// to whoever reaches it next.
    /// </summary>
    internal static Func<Node.Weighted, int> ChoiceDealer(Node root, string seed, string streamId)
    {
        var ids = new Dictionary<Node.Weighted, int>(ReferenceEqualityComparer.Instance);
        NumberWeighted(root, ids);
        var decks = new Dictionary<Node.Weighted, (Deck Deck, long Reached)>(
            ReferenceEqualityComparer.Instance);
        return node =>
        {
            if (!decks.TryGetValue(node, out (Deck Deck, long Reached) at))
            {
                int key = Permute.Key(
                    seed, $"{streamId}#arx{ids.GetValueOrDefault(node)}");
                at = (Deck.Of(WeightedChoiceWeights(node), key), 0);
            }

            decks[node] = (at.Deck, at.Reached + 1);
            return at.Deck.CategoryAt(at.Reached);
        };
    }

    /// <summary>One value of a pattern, its weighted branches dealt by the column and remembered.</summary>
    internal static RowState DealtRow(Node root, Sfc32 prng, Func<Node.Weighted, int> deal)
    {
        var row = new RowState { Dealt = new List<(Node.Weighted, int)>() };
        GenerateInto(root, new List<RowState> { row }, prng, deal);
        return row;
    }

    /// <summary>
    /// A weighted choice's shares as a deck's integer weights — one array per node, so the deck's
    /// shape is worked out once however many buckets or rows deal from it.
    /// </summary>
    private static readonly ConditionalWeakTable<Node.Weighted, double[]> ChoiceWeights = new();

    internal static double[] WeightedChoiceWeights(Node.Weighted node) =>
        ChoiceWeights.GetValue(
            node, w => Deck.DecimalWeights(w.Choices.Select(c => c.Percent).ToArray()));

    // Keyed by the limit, a colon, then the pattern: the limit is digits only, so the first colon
    // always ends it, whatever the pattern holds. See TextMemo for why a parse is kept.
    // Only for drawing; a planned column compiles its own tree, because it tells weighted choices
    // apart by identity.
    private static readonly TextMemo<Node> Compiled = new(key =>
    {
        int colon = key.IndexOf(':');
        return Compile(key[(colon + 1)..], int.Parse(key[..colon], System.Globalization.CultureInfo.InvariantCulture));
    });

    private static Node CompiledFor(string pattern, int regexMaxLength) =>
        Compiled.Get($"{regexMaxLength}:{pattern}");

    public static Node Compile(string pattern, int regexMaxLength)
    {
        var parser = new Parser(pattern);
        Node root = parser.Parse();
        long max = MaxLength(root, parser.CaptureMaxLengths);
        if (max > regexMaxLength)
        {
            throw new ArgumentException(
                $"advanced_regex can produce {max} characters, which exceeds "
                + $"regex_max_length={regexMaxLength}");
        }

        return root;
    }

    /// <summary>Can the pattern make an empty text? See <see cref="RegexGen.CanBeEmpty(string)"/>.</summary>
    internal static bool CanBeEmpty(string pattern) => CanBeEmpty(CompiledFor(pattern, int.MaxValue));

    private static bool CanBeEmpty(Node node) => node switch
    {
        Node.Literal l => l.Value.Length == 0,
        Node.Chars => false,
        Node.Empty or Node.Backref => true,
        Node.Sequence s => s.Parts.All(CanBeEmpty),
        Node.Alternation a => a.Choices.Any(CanBeEmpty),
        Node.Capture c => CanBeEmpty(c.Inner),
        Node.Weighted w => w.Choices.Any(choice => choice.Percent > 0 && CanBeEmpty(choice.Inner)),
        // A row no branch answers for gets nothing, which is what a `*` branch prevents.
        Node.Conditional c => c.Branches.All(branch => branch.Test is not null)
            || c.Branches.Any(branch => CanBeEmpty(branch.Inner)),
        Node.Repeat r => r.Min == 0 || CanBeEmpty(r.Inner),
        _ => throw new InvalidOperationException($"unknown regex node {node.GetType().Name}"),
    };

    /// <summary>Does the pattern draw anything beside its weighted choices?</summary>
    public static bool DrawsFreely(string pattern)
    {
        try
        {
            return DrawsFreely(new Parser(pattern).Parse());
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool DrawsFreely(Node node) => node switch
    {
        Node.Chars c => c.Values.Distinct(StringComparer.Ordinal).Skip(1).Any(),
        Node.Alternation a => a.Choices.Count > 1 || a.Choices.Any(DrawsFreely),
        Node.Repeat r => r.Max > r.Min || (r.Max > 0 && DrawsFreely(r.Inner)),
        Node.Sequence s => s.Parts.Any(DrawsFreely),
        Node.Capture c => DrawsFreely(c.Inner),
        Node.Weighted w => w.Choices.Any(branch => DrawsFreely(branch.Inner)),
        Node.Conditional c => c.Branches.Any(branch => DrawsFreely(branch.Inner)),
        _ => false,
    };

    /// <summary>Whether a pattern uses a weighted choice — the thing that needs a whole column at once.</summary>
    public static bool HasWeightedChoice(string pattern)
    {
        try
        {
            var parser = new Parser(pattern);
            parser.Parse();
            return parser.WeightedChoiceCount > 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            // A malformed pattern is not this question's business; the real parse error surfaces
            // when the generator runs.
            return false;
        }
    }

    // ── generating, a level at a time across every row ────────────────────────────────────────

    private static void GenerateInto(
        Node node, List<RowState> rows, Sfc32 prng, Func<Node.Weighted, int>? deal)
    {
        if (rows.Count == 0)
        {
            return;
        }

        switch (node)
        {
            case Node.Empty:
                return;
            case Node.Literal l:
                foreach (RowState row in rows)
                {
                    row.Out.Append(l.Value);
                }

                return;
            case Node.Chars c:
                foreach (RowState row in rows)
                {
                    row.Out.Append(Rand.Pick(prng, c.Values));
                }

                return;
            case Node.Sequence s:
                foreach (Node part in s.Parts)
                {
                    GenerateInto(part, rows, prng, deal);
                }

                return;
            case Node.Alternation a:
            {
                // Assign every row a branch first, then run each branch once over its own rows.
                List<List<RowState>> buckets = Buckets(a.Choices.Count);
                foreach (RowState row in rows)
                {
                    buckets[Rand.NextInt(prng, 0, a.Choices.Count)].Add(row);
                }

                for (int i = 0; i < a.Choices.Count; i++)
                {
                    if (buckets[i].Count > 0)
                    {
                        GenerateInto(a.Choices[i], buckets[i], prng, deal);
                    }
                }

                return;
            }

            case Node.Repeat r:
            {
                var counts = new int[rows.Count];
                for (int i = 0; i < rows.Count; i++)
                {
                    counts[i] = Rand.NextInt(prng, r.Min, r.Max + 1);
                }

                // One pass per repetition, over the rows still repeating — so every row's first
                // repetition is drawn before any row's second.
                for (int step = 0; step < r.Max; step++)
                {
                    var active = new List<RowState>();
                    for (int i = 0; i < rows.Count; i++)
                    {
                        if (counts[i] > step)
                        {
                            active.Add(rows[i]);
                        }
                    }

                    GenerateInto(r.Inner, active, prng, deal);
                }

                return;
            }

            case Node.Capture c:
            {
                var starts = new int[rows.Count];
                for (int i = 0; i < rows.Count; i++)
                {
                    starts[i] = rows[i].Out.Length;
                }

                GenerateInto(c.Inner, rows, prng, deal);
                for (int i = 0; i < rows.Count; i++)
                {
                    rows[i].Captures[c.Index] =
                        rows[i].Out.ToString(starts[i], rows[i].Out.Length - starts[i]);
                }

                return;
            }

            case Node.Backref b:
                foreach (RowState row in rows)
                {
                    row.Out.Append(row.Captures.GetValueOrDefault(b.Index, ""));
                }

                return;
            case Node.Weighted w:
            {
                // The reason this generator exists: shares dealt from a deck, exact in every full
                // window of the rows that reach the choice, rather than an independent draw per
                // row. Handed a dealer, the column is being built row by row and the dealer keeps
                // the deck; without one, this bucket is dealt from a deck keyed by a draw, card i to
                // the i-th row in it.
                Deck? deck = deal is null
                    ? Deck.Of(
                        WeightedChoiceWeights(w),
                        unchecked((int)(uint)(prng.Next() * 4294967296.0)))
                    : null;
                List<List<RowState>> buckets = Buckets(w.Choices.Count);
                for (int i = 0; i < rows.Count; i++)
                {
                    int index = deck is not null ? deck.CategoryAt(i) : deal!(w);
                    buckets[index].Add(rows[i]);
                    rows[i].Dealt?.Add((w, index));
                }

                for (int i = 0; i < w.Choices.Count; i++)
                {
                    if (buckets[i].Count > 0)
                    {
                        GenerateInto(w.Choices[i].Inner, buckets[i], prng, deal);
                    }
                }

                return;
            }

            case Node.Conditional c:
            {
                // Each row to the FIRST branch it passes, then the branches in the order
                // written. Rows that pass no branch are left untouched — nothing is appended —
                // which is the only honest answer when the pattern says nothing about the value
                // the row actually holds.
                List<List<RowState>> buckets = Buckets(c.Branches.Count);
                foreach (RowState row in rows)
                {
                    for (int i = 0; i < c.Branches.Count; i++)
                    {
                        CondTest? test = c.Branches[i].Test;
                        string held = row.Captures.GetValueOrDefault(test?.Capture ?? 0, string.Empty);
                        if (test is null || held == test.Value)
                        {
                            buckets[i].Add(row);
                            break;
                        }
                    }
                }

                for (int i = 0; i < c.Branches.Count; i++)
                {
                    if (buckets[i].Count > 0)
                    {
                        GenerateInto(c.Branches[i].Inner, buckets[i], prng, deal);
                    }
                }

                return;
            }

            default:
                throw new InvalidOperationException($"advanced_regex: unhandled node {node}");
        }
    }

    // ── uniq="true" over a pattern ──────────────────────────────────────────────────────────

    /// <summary>
    /// The most different strings a pattern can make — counted as <see cref="RegexGen.SpaceSize"/>
    /// counts, with a weighted choice adding its branches and a conditional adding its branches
    /// plus the empty string a row that matches none contributes (unless a <c>*</c> branch leaves
    /// no such row).
    /// </summary>
    public static long SpaceSize(string pattern, int regexMaxLength) =>
        Space(Compile(pattern, regexMaxLength), null);

    /// <summary>Deal a column exactly as <see cref="Column"/> would, remembering each row's weighted branches.</summary>
    /// <remarks>
    /// <paramref name="seed"/> and <paramref name="streamId"/> are the column's, when it has one:
    /// the plain column is then the row-by-row walk with a deck per weighted choice, and the plan
    /// has to start from the very same values.
    /// </remarks>
    public static Planned Plan(
        IReadOnlyDictionary<string, string> attrs, int count, int documentMaxLength, Sfc32 prng,
        string? seed = null, string? streamId = null, Func<int, int>? rowAt = null)
    {
        Node root = Compile(attrs.GetValueOrDefault("value", ""), RegexGen.LimitOf(attrs, documentMaxLength));
        var rows = new List<RowState>(count);
        for (int i = 0; i < count; i++)
        {
            rows.Add(new RowState { Dealt = new List<(Node.Weighted, int)>() });
        }

        DealRows(root, rows, prng, seed, streamId, rowAt ?? (i => i));
        return new Planned(root, rows);
    }

    /// <summary>
    /// A column dealt exactly as <see cref="Column"/> deals it, able to redraw one row without
    /// moving a single exact share. See the TypeScript reference, <c>PlannedAdvancedColumn</c>,
    /// for the why.
    /// </summary>
    /// <remarks>
    /// Weighted choices are told apart by REFERENCE: nodes are records, so two written the same
    /// way are <c>Equals</c>, and a row dealt the first would be read as having been dealt the
    /// second.
    /// </remarks>
    public sealed class Planned
    {
        private readonly Node root;
        private readonly List<RowState> rows;
        private readonly bool spine;
        private readonly Dictionary<string, List<(Node.Weighted Node, int Branch)>> first = new();
        private readonly Dictionary<string, long> spaces = new();

        internal Planned(Node root, List<RowState> rows)
        {
            this.root = root;
            this.rows = rows;
            Values = rows.Select(r => r.Out.ToString()).ToList();
            TotalSpace = Space(root, null);
            var ids = new Dictionary<Node.Weighted, int>(ReferenceEqualityComparer.Instance);
            NumberWeighted(root, ids);
            spine = OnSpine(root, false);
            var keys = new List<string>(rows.Count);
            foreach (RowState row in rows)
            {
                List<(Node.Weighted Node, int Branch)> dealt = row.Dealt!;
                string key = spine
                    ? string.Join("/", dealt.Select(d => $"{ids[d.Node]}.{d.Branch}"))
                    : string.Empty;
                keys.Add(key);
                first.TryAdd(key, dealt);
            }

            PathKeys = keys;
        }

        /// <summary>The column as dealt — the same values <see cref="Column"/> deals.</summary>
        public List<string> Values { get; }

        public long TotalSpace { get; }

        /// <summary>One key per row; rows with the same key were dealt the same branches.</summary>
        public IReadOnlyList<string> PathKeys { get; }

        /// <summary>The strings a path can make, or <c>null</c> when the shares cannot be counted apart.</summary>
        public long? PathSpace(string key)
        {
            if (!spine)
            {
                return null;
            }

            if (spaces.TryGetValue(key, out long known))
            {
                return known;
            }

            var along = new Dictionary<Node.Weighted, int>(ReferenceEqualityComparer.Instance);
            foreach ((Node.Weighted node, int branch) in first.GetValueOrDefault(key) ?? new())
            {
                along[node] = branch;
            }

            long counted = Space(root, along);
            spaces[key] = counted;
            return counted;
        }

        /// <summary><c>70% (branch 1 of 2)</c>, joined by <c> → </c>, for a refusal.</summary>
        public string DescribePath(string key)
        {
            // Empty where the shares are not counted apart: every row is then in one group, and
            // naming the branches its first row happened to take would describe a share nobody is
            // held to.
            if (!spine)
            {
                return string.Empty;
            }

            return string.Join(
                " → ",
                (first.GetValueOrDefault(key) ?? new()).Select(d =>
                    $"{Numbers.ToText(d.Node.Choices[d.Branch].Percent)}% (branch {d.Branch + 1} of {d.Node.Choices.Count})"));
        }

        /// <summary>One more value for <paramref name="row"/> along its dealt branches, or <c>null</c> if it strayed.</summary>
        public string? Redraw(int row, Sfc32 prng) => WalkAlong(root, rows[row].Dealt!, prng);
    }

    /// <summary>
    /// One more value along the branches in <paramref name="dealt"/>, or <c>null</c> when a draw led
    /// the walk off them.
    /// </summary>
    internal static string? WalkAlong(
        Node root, List<(Node.Weighted Node, int Branch)> dealt, Sfc32 prng)
    {
        var fresh = new RowState();
        int cursor = 0;
        if (!DrawAlong(root, fresh, dealt, ref cursor, prng))
        {
            return null;
        }

        return cursor == dealt.Count ? fresh.Out.ToString() : null;
    }

    /// <summary>
    /// One row walked as <see cref="GenerateInto"/> walks a bucket of one — except that a weighted
    /// choice takes the branch the row was dealt. <c>false</c> as soon as it meets a weighted
    /// choice the row did not meet at this point the first time.
    /// </summary>
    private static bool DrawAlong(
        Node node, RowState row, List<(Node.Weighted Node, int Branch)> dealt, ref int cursor, Sfc32 prng)
    {
        switch (node)
        {
            case Node.Empty:
                return true;
            case Node.Literal l:
                row.Out.Append(l.Value);
                return true;
            case Node.Chars c:
                row.Out.Append(Rand.Pick(prng, c.Values));
                return true;
            case Node.Sequence s:
                foreach (Node part in s.Parts)
                {
                    if (!DrawAlong(part, row, dealt, ref cursor, prng))
                    {
                        return false;
                    }
                }

                return true;
            case Node.Alternation a:
                return DrawAlong(a.Choices[Rand.NextInt(prng, 0, a.Choices.Count)], row, dealt, ref cursor, prng);
            case Node.Repeat r:
            {
                int times = Rand.NextInt(prng, r.Min, r.Max + 1);
                for (int step = 0; step < times; step++)
                {
                    if (!DrawAlong(r.Inner, row, dealt, ref cursor, prng))
                    {
                        return false;
                    }
                }

                return true;
            }

            case Node.Capture c:
            {
                int start = row.Out.Length;
                if (!DrawAlong(c.Inner, row, dealt, ref cursor, prng))
                {
                    return false;
                }

                row.Captures[c.Index] = row.Out.ToString(start, row.Out.Length - start);
                return true;
            }

            case Node.Backref b:
                row.Out.Append(row.Captures.GetValueOrDefault(b.Index, ""));
                return true;
            case Node.Weighted w:
            {
                if (cursor >= dealt.Count || !ReferenceEquals(dealt[cursor].Node, w))
                {
                    return false;
                }

                int branch = dealt[cursor].Branch;
                cursor += 1;
                return DrawAlong(w.Choices[branch].Inner, row, dealt, ref cursor, prng);
            }

            case Node.Conditional c:
                foreach (CondBranch branch in c.Branches)
                {
                    CondTest? test = branch.Test;
                    string held = row.Captures.GetValueOrDefault(test?.Capture ?? 0, string.Empty);
                    if (test is null || held == test.Value)
                    {
                        return DrawAlong(branch.Inner, row, dealt, ref cursor, prng);
                    }
                }

                return true;
            default:
                throw new InvalidOperationException($"advanced_regex: unhandled node {node}");
        }
    }

    /// <summary>Number every weighted choice in the order it is written — a name that is not object identity.</summary>
    internal static void NumberWeighted(Node node, Dictionary<Node.Weighted, int> ids)
    {
        switch (node)
        {
            case Node.Sequence s:
                foreach (Node part in s.Parts)
                {
                    NumberWeighted(part, ids);
                }

                break;
            case Node.Alternation a:
                foreach (Node choice in a.Choices)
                {
                    NumberWeighted(choice, ids);
                }

                break;
            case Node.Repeat r:
                NumberWeighted(r.Inner, ids);
                break;
            case Node.Capture c:
                NumberWeighted(c.Inner, ids);
                break;
            case Node.Weighted w:
                ids[w] = ids.Count;
                foreach (Branch b in w.Choices)
                {
                    NumberWeighted(b.Inner, ids);
                }

                break;
            case Node.Conditional c:
                foreach (CondBranch b in c.Branches)
                {
                    NumberWeighted(b.Inner, ids);
                }

                break;
        }
    }

    /// <summary>Every weighted choice passed exactly once by each row reaching its parent.</summary>
    private static bool OnSpine(Node node, bool underDraw) => node switch
    {
        Node.Weighted w => !underDraw && w.Choices.All(b => OnSpine(b.Inner, false)),
        Node.Sequence s => s.Parts.All(p => OnSpine(p, underDraw)),
        Node.Capture c => OnSpine(c.Inner, underDraw),
        Node.Alternation a => a.Choices.All(c => OnSpine(c, true)),
        Node.Repeat r => OnSpine(r.Inner, true),
        Node.Conditional c => c.Branches.All(b => OnSpine(b.Inner, true)),
        _ => true,
    };

    private static long Times(long a, long b)
    {
        if (a == 0 || b == 0)
        {
            return 0;
        }

        return a > RegexGen.SpaceCap / b ? RegexGen.SpaceCap : Math.Min(a * b, RegexGen.SpaceCap);
    }

    private static long Plus(long a, long b) => Math.Min(a + b, RegexGen.SpaceCap);

    /// <summary>Strings <paramref name="node"/> can make — along <paramref name="along"/>'s branches where it names a weighted choice.</summary>
    private static long Space(Node node, Dictionary<Node.Weighted, int>? along)
    {
        switch (node)
        {
            case Node.Empty:
            case Node.Literal:
            case Node.Backref:
                return 1;
            case Node.Chars c:
                return new HashSet<string>(c.Values).Count;
            case Node.Sequence s:
            {
                long total = 1;
                foreach (Node part in s.Parts)
                {
                    total = Times(total, Space(part, along));
                }

                return total;
            }

            case Node.Alternation a:
            {
                long total = 0;
                foreach (Node choice in a.Choices)
                {
                    total = Plus(total, Space(choice, along));
                }

                return total;
            }

            case Node.Capture c:
                return Space(c.Inner, along);
            case Node.Repeat r:
            {
                long each = Space(r.Inner, along);
                long term = 1;
                for (int i = 0; i < r.Min; i++)
                {
                    term = Times(term, each);
                }

                long total = 0;
                for (int i = r.Min; i <= r.Max; i++)
                {
                    total = Plus(total, term);
                    term = Times(term, each);
                }

                return total;
            }

            case Node.Weighted w:
            {
                if (along != null && along.TryGetValue(w, out int forced))
                {
                    return Space(w.Choices[forced].Inner, along);
                }

                long total = 0;
                foreach (Branch b in w.Choices)
                {
                    total = Plus(total, Space(b.Inner, along));
                }

                return total;
            }

            case Node.Conditional c:
            {
                long total = 0;
                foreach (CondBranch b in c.Branches)
                {
                    total = Plus(total, Space(b.Inner, along));
                }

                // A row that matches no branch appends nothing: one more outcome, unless `*` catches it.
                return c.Branches.Any(b => b.Test is null) ? total : Plus(total, 1);
            }

            default:
                throw new InvalidOperationException($"advanced_regex: unhandled node {node}");
        }
    }

    private static List<List<RowState>> Buckets(int size)
    {
        var result = new List<List<RowState>>(size);
        for (int i = 0; i < size; i++)
        {
            result.Add(new List<RowState>());
        }

        return result;
    }

    private static long MaxLength(Node node, IReadOnlyDictionary<int, long> captureMaxLengths)
    {
        switch (node)
        {
            case Node.Empty:
                return 0;
            case Node.Literal:
            case Node.Chars:
                return 1;
            case Node.Sequence s:
            {
                long total = 0;
                foreach (Node part in s.Parts)
                {
                    total = Guard(total + MaxLength(part, captureMaxLengths));
                }

                return total;
            }

            case Node.Alternation a:
            {
                long best = 0;
                foreach (Node choice in a.Choices)
                {
                    best = Math.Max(best, MaxLength(choice, captureMaxLengths));
                }

                return best;
            }

            case Node.Repeat r:
                return Guard(MaxLength(r.Inner, captureMaxLengths) * r.Max);
            case Node.Capture c:
                return c.MaxLength;
            case Node.Backref b:
                return captureMaxLengths.TryGetValue(b.Index, out long len) ? len : 0;
            case Node.Weighted w:
            {
                long best = 0;
                foreach (Branch branch in w.Choices)
                {
                    best = Math.Max(best, MaxLength(branch.Inner, captureMaxLengths));
                }

                return best;
            }

            case Node.Conditional c:
            {
                // The longest branch: a row takes exactly one of them, so the widest the
                // conditional can be is the widest branch — never their sum.
                long best = 0;
                foreach (CondBranch branch in c.Branches)
                {
                    best = Math.Max(best, MaxLength(branch.Inner, captureMaxLengths));
                }

                return best;
            }

            default:
                throw new InvalidOperationException($"advanced_regex: unhandled node {node}");
        }
    }

    private static long Guard(long value)
    {
        if (value < 0 || value > int.MaxValue)
        {
            throw new ArgumentException("advanced_regex: maximum length is too large");
        }

        return value;
    }

    // ── parsing ──────────────────────────────────────────────────────────────────────────────

    internal sealed class Parser
    {
        /// <summary>
        /// The pattern by character, not by UTF-16 unit: 😀 is one of them, to a class and a
        /// quantifier.
        /// </summary>
        private readonly IReadOnlyList<string> _chars;
        private int _pos;
        private int _openGroups;
        private int _captureCount;
        private int _closedCaptureCount;

        internal int WeightedChoiceCount;

        internal readonly Dictionary<int, long> CaptureMaxLengths = new();

        /// <summary><c>(?&lt;name&gt;…)</c> → its capture index, filled as each named group CLOSES.</summary>
        /// <remarks>
        /// Closing rather than opening, so <c>(?&lt;a&gt;(?if{a=x:y}))</c> cannot read the group
        /// it is inside: at that point the group has produced nothing, and the condition would
        /// compare against the empty string on every row.
        /// </remarks>
        private readonly Dictionary<string, int> _groupNames = new(StringComparer.Ordinal);

        /// <summary>Every name written down, closed or not.</summary>
        /// <remarks>
        /// The map above only learns a name when its group closes, so checking THAT for a repeat
        /// misses the nested spelling — <c>(?&lt;a&gt;(?&lt;a&gt;x))</c> — where the inner group
        /// closes first and the outer then overwrites it. Which of the two <c>(?if{a=…})</c>
        /// reads would be decided by parse order, so both spellings are refused here instead.
        /// </remarks>
        private readonly HashSet<string> _declaredNames = new(StringComparer.Ordinal);

        internal Parser(string pattern) => _chars = RegexEscape.Characters(pattern);

        internal Node Parse()
        {
            Node node = Alternation(NoStop);
            if (!AtEnd)
            {
                throw Error($"unexpected \"{Peek}\"");
            }

            return node;
        }

        private Node Alternation(HashSet<string> stop)
        {
            var choices = new List<Node> { Sequence(stop) };
            while (Peek == "|")
            {
                _pos++;
                choices.Add(Sequence(stop));
            }

            return choices.Count == 1 ? choices[0] : new Node.Alternation(choices);
        }

        private Node Sequence(HashSet<string> stop)
        {
            var parts = new List<Node>();
            while (!AtEnd)
            {
                string ch = Peek!;
                if (ch == ")" || ch == "|" || stop.Contains(ch))
                {
                    break;
                }

                parts.Add(RepeatedAtom());
            }

            if (parts.Count == 0)
            {
                return new Node.Empty();
            }

            return parts.Count == 1 ? parts[0] : new Node.Sequence(parts);
        }

        private Node RepeatedAtom()
        {
            Node atom = Atom();
            switch (Peek)
            {
                case null:
                    return atom;
                case "?":
                    _pos++;
                    return FinishRepeat(atom, 0, 1);
                case "*":
                    throw Error("unbounded \"*\" quantifier is not allowed; use \"{0,n}\"");
                case "+":
                    throw Error("unbounded \"+\" quantifier is not allowed; use \"{1,n}\"");
                case "{":
                    return BoundedRepeat(atom);
                default:
                    return atom;
            }
        }

        private Node FinishRepeat(Node node, int min, int max)
        {
            if (max < min)
            {
                throw Error($"invalid quantifier bounds {{{min},{max}}}");
            }

            string? next = Peek;
            if (next == "?")
            {
                throw Error("lazy quantifiers are not supported");
            }

            if (next == "*" || next == "+" || next == "{")
            {
                throw Error("stacked quantifiers are not supported");
            }

            return new Node.Repeat(node, min, max);
        }

        private Node BoundedRepeat(Node node)
        {
            Expect("{");
            string minText = DigitRun();
            if (minText.Length == 0)
            {
                throw Error("quantifier must start with a number");
            }

            int min = SafeInt(minText);
            if (Peek == "}")
            {
                _pos++;
                return FinishRepeat(node, min, min);
            }

            Expect(",");
            string maxText = DigitRun();
            if (maxText.Length == 0)
            {
                throw Error("unbounded \"{n,}\" quantifier is not allowed; use \"{n,m}\"");
            }

            int max = SafeInt(maxText);
            Expect("}");
            return FinishRepeat(node, min, max);
        }

        private Node Atom()
        {
            string? ch = Peek;
            switch (ch)
            {
                case null:
                    return new Node.Empty();
                case "(":
                    if (_openGroups == RegexGen.MaxGroupNesting)
                    {
                        throw Error($"groups nest deeper than {RegexGen.MaxGroupNesting} levels");
                    }

                    _openGroups++;
                    Node group = Group();
                    _openGroups--;
                    return group;
                case "[":
                    return CharClass();
                case "\\":
                    return Escape();
                case ".":
                    _pos++;
                    return Chars(RegexGen.PrintableAscii);
                case "^":
                case "$":
                    _pos++;
                    return new Node.Empty();
                case "*":
                case "+":
                case "?":
                case "{":
                    throw Error($"quantifier \"{ch}\" has no target");
                default:
                    _pos++;
                    return new Node.Literal(ch);
            }
        }

        private Node Group()
        {
            Expect("(");
            if (Peek == "?" && StartsHere("?%{"))
            {
                _pos += 3;
                Node weighted = WeightedChoice();
                Expect(")");
                return weighted;
            }

            if (Peek == "?" && StartsHere("?if{"))
            {
                _pos += 4;
                Node conditional = Conditional();
                Expect(")");
                return conditional;
            }

            bool capturing = true;
            string? name = null;
            if (Peek == "?")
            {
                if (StartsHere("?:"))
                {
                    _pos += 2;
                    capturing = false;
                }
                else if (StartsHere("?<") && !IsLookbehind())
                {
                    _pos += 2;
                    name = GroupName();
                }
                else
                {
                    throw Error(
                        "this group is not supported — advanced_regex has (?:…), (?<name>…), "
                        + "(?%{…}) and (?if{…}). Lookaround and numbered conditionals decide "
                        + "what a pattern MATCHES, and nothing here is matching anything");
                }
            }

            int index = 0;
            if (capturing)
            {
                index = ++_captureCount;
            }

            Node node = Alternation(NoStop);
            Expect(")");
            if (!capturing)
            {
                return node;
            }

            _closedCaptureCount = Math.Max(_closedCaptureCount, index);
            long groupMax = MaxLength(node, CaptureMaxLengths);
            CaptureMaxLengths[index] = groupMax;
            if (name is not null)
            {
                _groupNames[name] = index;
            }

            return new Node.Capture(index, node, groupMax);
        }

        /// <summary><c>(?&lt;=…)</c> and <c>(?&lt;!…)</c> are LOOKBEHIND, not a group named "=".</summary>
        private bool IsLookbehind()
        {
            return StartsHere("?<=") || StartsHere("?<!");
        }

        /// <summary>The <c>name</c> of <c>(?&lt;name&gt;…)</c>, up to the closing <c>&gt;</c>.</summary>
        private string GroupName()
        {
            int start = _pos;
            while (!AtEnd && Peek != ">")
            {
                _pos++;
            }

            string name = TextFrom(start);
            Expect(">");
            if (name.Length == 0)
            {
                throw Error("a named group needs a name: (?<sex>…)");
            }

            // Spelled out rather than char.IsAsciiLetter: this targets net6.0, where that
            // helper does not exist, and "letter" here means ASCII in all five implementations.
            static bool IsLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
            static bool IsLetterOrDigit(char c) => IsLetter(c) || (c >= '0' && c <= '9');
            bool headOk = IsLetter(name[0]) || name[0] == '_';
            if (!headOk || !name.All(c => IsLetterOrDigit(c) || c == '_'))
            {
                throw Error(
                    $"group name \"{name}\" must start with a letter or \"_\" and hold only "
                    + "letters, digits and \"_\"");
            }

            // Two groups under one name would make `(?if{name=…})` a coin toss between them,
            // decided by whichever the parser happened to record last.
            if (_declaredNames.Contains(name))
            {
                throw Error($"group name \"{name}\" is already used");
            }

            _declaredNames.Add(name);
            return name;
        }

        /// <summary>
        /// <c>?if{sex=male:MR;sex=female:MS}</c> — the <c>(?if{</c> is already consumed.
        /// </summary>
        /// <remarks>
        /// Each branch is a full pattern, so weighted choices and further conditionals nest
        /// inside them exactly as they do inside a weighted branch.
        /// </remarks>
        private Node Conditional()
        {
            var branches = new List<CondBranch>();
            while (!AtEnd)
            {
                SkipSpaces();
                if (Peek == "}")
                {
                    throw Error("conditional must contain at least one branch");
                }

                CondTest? test = ConditionalTest();
                Node node = Alternation(BranchStop);
                branches.Add(new CondBranch(test, node));

                string? ch = Peek;
                if (ch == ";")
                {
                    _pos++;
                    continue;
                }

                if (ch == "}")
                {
                    _pos++;
                    return new Node.Conditional(branches);
                }

                throw Error("expected \";\" or \"}\" in conditional");
            }

            throw Error("unterminated conditional");
        }

        /// <summary><c>name=value</c> before a branch's <c>:</c>, or <c>*</c> for every other row.</summary>
        private CondTest? ConditionalTest()
        {
            int start = _pos;
            while (!AtEnd && Peek != ":" && Peek != "}")
            {
                _pos++;
            }

            string raw = TextFrom(start);
            Expect(":");
            if (raw == "*")
            {
                return null;
            }

            int split = raw.IndexOf('=', StringComparison.Ordinal);
            if (split < 0)
            {
                throw Error(
                    $"conditional branch \"{raw}\" must read a group: name=value, or \"*\" "
                    + "for every other row");
            }

            string name = raw[..split].Trimmed();
            if (!_groupNames.TryGetValue(name, out int capture))
            {
                // Declared LATER is the same as not declared at all here: the pattern is
                // generated left to right, so a group further along has produced nothing to
                // compare against and the branch could never be taken.
                throw Error(
                    $"conditional reads \"{name}\", which no (?<{name}>…) group before it "
                    + "declares");
            }

            return new CondTest(capture, raw[(split + 1)..]);
        }

        private Node WeightedChoice()
        {
            var choices = new List<Branch>();
            while (!AtEnd)
            {
                SkipSpaces();
                if (Peek == "}")
                {
                    throw Error("weighted choice must contain at least one branch");
                }

                double percent = Weight();
                SkipSpaces();
                Expect(":");
                Node node = Alternation(BranchStop);
                choices.Add(new Branch(percent, node));

                string? ch = Peek;
                if (ch == ";")
                {
                    _pos++;
                    continue;
                }

                if (ch == "}")
                {
                    _pos++;
                    double sum = choices.Sum(b => b.Percent);
                    if (Math.Abs(sum - 100) > 0.0001)
                    {
                        throw Error(
                            $"weighted choice percentages sum to {Text(sum)}, expected 100");
                    }

                    WeightedChoiceCount++;
                    return new Node.Weighted(choices);
                }

                throw Error("expected \";\" or \"}\" in weighted choice");
            }

            throw Error("unterminated weighted choice");
        }

        private double Weight()
        {
            int start = _pos;
            while (!AtEnd && (RegexGen.IsDigit(Peek) || Peek == "."))
            {
                _pos++;
            }

            string raw = TextFrom(start);
            if (raw.Length == 0
                || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                || !double.IsFinite(value)
                || value < 0)
            {
                throw Error($"invalid weighted choice percent \"{raw}\"");
            }

            return value;
        }

        private Node CharClass()
        {
            Expect("[");
            bool negated = Peek == "^";
            if (negated)
            {
                _pos++;
            }

            var collected = new List<string>();
            bool sawAtom = false;
            while (!AtEnd && Peek != "]")
            {
                sawAtom = true;
                ClassAtom start = ReadClassAtom();
                if (Peek == "-" && PeekNext is not null && PeekNext != "]")
                {
                    _pos++;
                    ClassAtom end = ReadClassAtom();
                    if (start.Single is null || end.Single is null)
                    {
                        throw Error("character class ranges must use single-character endpoints");
                    }

                    int lo = char.ConvertToUtf32(start.Single, 0);
                    int hi = char.ConvertToUtf32(end.Single, 0);
                    if (lo > hi)
                    {
                        throw Error($"invalid character range \"{start.Single}-{end.Single}\"");
                    }

                    collected.AddRange(Alphabets.Between(lo, hi));
                }
                else
                {
                    collected.AddRange(start.Values);
                }
            }

            Expect("]");
            if (!sawAtom)
            {
                throw Error("empty character classes are not supported");
            }

            var unique = new HashSet<string>(collected, StringComparer.Ordinal);
            List<string> final;
            if (negated)
            {
                final = new List<string>();
                foreach (string ch in RegexGen.PrintableAscii)
                {
                    if (!unique.Contains(ch))
                    {
                        final.Add(ch);
                    }
                }
            }
            else
            {
                final = Distinct(collected);
            }

            if (final.Count == 0)
            {
                throw Error("character class has no available characters");
            }

            return Chars(final);
        }

        private readonly record struct ClassAtom(IReadOnlyList<string> Values, string? Single);

        private ClassAtom ReadClassAtom()
        {
            string? ch = Peek;
            if (ch is null)
            {
                throw Error("unterminated character class");
            }

            if (ch == "\\")
            {
                return ClassEscape();
            }

            _pos++;
            return new ClassAtom(new[] { ch }, ch);
        }

        private ClassAtom ClassEscape()
        {
            Expect("\\");
            string ch = EscapedChar();
            switch (ch)
            {
                case "d":
                    return new ClassAtom(RegexGen.Digits, null);
                case "D":
                    return new ClassAtom(RegexGen.Inverse(RegexGen.Digits), null);
                case "w":
                    return new ClassAtom(RegexGen.Word, null);
                case "W":
                    return new ClassAtom(RegexGen.Inverse(RegexGen.Word), null);
                case "s":
                    return new ClassAtom(RegexGen.Spaces, null);
                case "S":
                    return new ClassAtom(RegexGen.Inverse(RegexGen.Spaces), null);
                case "a":
                    return new ClassAtom(NamedAlphabet(), null);
                case "n":
                case "r":
                    throw Error("multiline escapes are not supported");
                case "t":
                    return new ClassAtom(new[] { "\t" }, "\t");
                case "p":
                case "P":
                    throw Error("Unicode property classes are not supported");
                case "x":
                case "u":
                {
                    string code = RegexEscape.HexEscape(ch, NextRaw, Error);
                    return new ClassAtom(new[] { code }, code);
                }

                default:
                {
                    string literal = RegexEscape.EscapedLiteral(ch, Error);
                    return new ClassAtom(new[] { literal }, literal);
                }
            }
        }

        private Node Escape()
        {
            Expect("\\");
            string ch = EscapedChar();
            if (RegexGen.IsDigit(ch))
            {
                string indexText = ch + DigitRun();
                int index = SafeInt(indexText);
                if (index <= 0 || index > _closedCaptureCount)
                {
                    throw Error(
                        $"backreference \"\\{indexText}\" points to a group that is not generated yet");
                }

                return new Node.Backref(index);
            }

            switch (ch)
            {
                case "k":
                    return NamedBackref();
                case "d":
                    return Chars(RegexGen.Digits);
                case "D":
                    return Chars(RegexGen.Inverse(RegexGen.Digits));
                case "w":
                    return Chars(RegexGen.Word);
                case "W":
                    return Chars(RegexGen.Inverse(RegexGen.Word));
                case "s":
                    return Chars(RegexGen.Spaces);
                case "S":
                    return Chars(RegexGen.Inverse(RegexGen.Spaces));
                case "a":
                    return Chars(NamedAlphabet());
                case "n":
                case "r":
                    throw Error("multiline escapes are not supported");
                case "t":
                    return new Node.Literal("\t");
                case "p":
                case "P":
                    throw Error("Unicode property classes are not supported");
                case "x":
                case "u":
                    return new Node.Literal(RegexEscape.HexEscape(ch, NextRaw, Error));
                default:
                    return new Node.Literal(RegexEscape.EscapedLiteral(ch, Error));
            }
        }

        /// <summary><c>\k&lt;area&gt;</c> — the <c>\k</c> is already consumed.</summary>
        /// <remarks>
        /// <para>
        /// Missing until now, and missing SILENTLY: <c>\k</c> fell to the <c>default</c> arm,
        /// which returns the letter as a literal, so <c>(?&lt;a&gt;[A-Z]{2})-\k&lt;a&gt;</c>
        /// produced <c>RI-k&lt;a&gt;</c> while <c>type="regex"</c> produced <c>RI-RI</c> from the
        /// same pattern and seed. A value that looks plausible, passes every format check and
        /// reaches the file is the worst way for a generator to be wrong, and this was the only
        /// construct here that failed that way — a numbered <c>\1</c> already worked, and every
        /// other unsupported construct is refused by name.
        /// </para>
        /// <para>
        /// The <c>default</c> arm is not at fault and is left alone: "an unknown escape is the
        /// character itself" is a deliberate rule shared with <c>regex</c> (<c>\q</c> is
        /// <c>q</c> in both). <c>\k</c> simply inherited it instead of reaching a branch of its
        /// own. <c>_groupNames</c> is keyed on the group CLOSING, so it already carries the rule
        /// this needs: a name further along the pattern has produced nothing to repeat.
        /// </para>
        /// </remarks>
        private Node NamedBackref()
        {
            if (Peek != "<")
            {
                throw Error("a named backreference is written \"\\k<area>\"");
            }

            _pos++;
            int start = _pos;
            while (!AtEnd && Peek != ">")
            {
                _pos++;
            }

            string name = TextFrom(start);
            Expect(">");
            if (!_groupNames.TryGetValue(name, out int index))
            {
                throw Error(
                    $"named backreference \"\\k<{name}>\" points to a group that is not "
                    + "generated yet");
            }

            return new Node.Backref(index);
        }

        private IReadOnlyList<string> NamedAlphabet()
        {
            // `\a` on its own is a letter with a backslash, and is refused as every other one is.
            if (Peek != "{")
            {
                RegexEscape.EscapedLiteral("a", Error);
            }

            Expect("{");
            var name = new StringBuilder();
            while (!AtEnd && Peek != "}")
            {
                name.Append(Peek);
                _pos++;
            }

            Expect("}");
            if (name.Length == 0)
            {
                throw Error("alphabet escape \"\\a{...}\" requires a non-empty name");
            }

            if (!AlphabetName.IsMatch(name.ToString()))
            {
                throw Error($"invalid alphabet name \"{name}\"");
            }

            IReadOnlyList<string>? resolved = Alphabets.Chars(name.ToString());
            if (resolved is null)
            {
                throw Error($"unknown alphabet \"{name}\"");
            }

            return resolved;
        }

        /// <summary>One character of the pattern, consumed — null at the end.</summary>
        private string? NextRaw()
        {
            string? ch = Peek;
            if (ch is not null)
            {
                _pos++;
            }

            return ch;
        }

        private string EscapedChar()
        {
            string? ch = Peek;
            if (ch is null)
            {
                throw Error("dangling escape at end of pattern");
            }

            _pos++;
            return ch;
        }

        private string DigitRun()
        {
            var text = new StringBuilder();
            while (!AtEnd && RegexGen.IsDigit(Peek))
            {
                text.Append(Peek);
                _pos++;
            }

            return text.ToString();
        }

        private void SkipSpaces()
        {
            while (Peek == " " || Peek == "\t")
            {
                _pos++;
            }
        }

        private void Expect(string expected)
        {
            string? actual = Peek;
            if (actual != expected)
            {
                throw Error($"expected \"{expected}\" but found \"{actual ?? "end of pattern"}\"");
            }

            _pos++;
        }

        private bool StartsHere(string text) =>
            RegexEscape.StandsAt(_chars, _pos, text);

        private string TextFrom(int start) => string.Concat(_chars.Skip(start).Take(_pos - start));

        private bool AtEnd => _pos >= _chars.Count;

        private string? Peek => AtEnd ? null : _chars[_pos];

        private string? PeekNext =>
            _pos + 1 >= _chars.Count ? null : _chars[_pos + 1];

        private int SafeInt(string text)
        {
            if (!int.TryParse(text, out int value) || value < 0)
            {
                throw Error($"invalid quantifier number \"{text}\"");
            }

            return value;
        }

        private ArgumentException Error(string message) =>
            new($"advanced_regex: {message} at offset {_pos}");

        /// <summary>A whole number prints without a decimal point, as the other three do.</summary>
        private static string Text(double v) =>
            Numbers.ToText(v);
    }

    private static Node Chars(IReadOnlyList<string> values) => new Node.Chars(Distinct(values));

    private static List<string> Distinct(IReadOnlyList<string> values)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(values.Count);
        foreach (string v in values)
        {
            if (seen.Add(v))
            {
                result.Add(v);
            }
        }

        return result;
    }
}
