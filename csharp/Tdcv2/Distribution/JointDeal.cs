namespace Tdcv2.Distribution;

/// <summary>
/// Several decks dealt together, so that no row is dealt one text twice. The port of the
/// reference's <c>distribution/joint-deal.ts</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the decks have to know of each other.</b> The members of a <c>&lt;distinct&gt;</c> are
/// dealt each from a deck of its own, and on some rows two of them are dealt the same text. Drawing
/// one of the two again puts a card on the table that no deck held: over a thousand rows a list of
/// 50/30/20 came out 337/370/293. So nothing is drawn again here. The member TRADES its card with
/// another row of the same block, and every deck still holds exactly the cards it held.
/// </para>
/// <para>
/// <b>One trade.</b> Row <c>o</c> is dealt <c>v</c> twice. Take a row <c>j</c> with no <c>v</c> on
/// it and let the two rows exchange the member's cards. Row <c>j</c> is glad of <c>v</c>. Row
/// <c>o</c> gets <c>j</c>'s card <c>w</c>; if another member of <c>o</c> already holds a <c>w</c>,
/// that member exchanges too, and so on along the members. The walk ends: it never comes back to a
/// member, and <c>v</c> cannot come up in it, since <c>j</c> has none. Afterwards row <c>o</c>
/// repeats one text less and row <c>j</c> repeats nothing new. When the member finds no such row,
/// the other one that holds <c>v</c> looks for its own.
/// </para>
/// <para>
/// A row without <c>v</c> is there to be found exactly when the block holds <c>v</c> no more times
/// than it has rows. Hence the whole rule about what a <c>&lt;distinct&gt;</c> can keep: <b>the
/// shares of one text, added up over the members, must not pass 100%.</b> Below that every share
/// stays exact; above it no arrangement exists, and the rows left over keep their repeat for the
/// caller to deal with.
/// </para>
/// <para>
/// <b>A member on some of the rows.</b> Under <c>parent="G.M"</c>, or in a <c>&lt;case&gt;</c>, a
/// deck is dealt over the rows of its own, numbered on their own. It takes part with those:
/// <see cref="Standing"/> says which rows of the run they are, and a card of it changes places only
/// with another row it stands on. A <c>&lt;switch&gt;</c> is one member with a deck for every case.
/// </para>
/// <para>
/// The rule holds there for the rows of each kind, the ones the same decks stand on. Where a text is
/// dealt to more of them than there are, no trade among them helps: a member that stands on other
/// rows too has to give that text away there, for one these rows have room for
/// (<c>JointBlock.MakeRoom</c>). It is tried within a hundred rows before the whole block is asked,
/// so a short file is even too.
/// </para>
/// <para>
/// <b>The block.</b> Cards are exchanged inside a block of rows that is a whole number of windows of
/// every deck, so a share that was exact in every window is exact in every block: a hundred rows for
/// whole-number percents, ten for shares in 10%. The nearest rows are asked first, those of the same
/// ten before any, so the run stays as even as it was dealt. A block reads nothing but the decks,
/// and never the length of the run: a longer run still begins with the shorter one.
/// </para>
/// <para>
/// Windows that only come together after <see cref="BlockLimit"/> rows — a list of names weighted by
/// a census beside a list of three — are exchanged in blocks of <see cref="LongBlock"/> rows
/// instead, and a card then stays inside the window it was dealt from, which keeps that window
/// whole.
/// </para>
/// <para>
/// <b>The part of a block.</b> Most groups never need the whole block. A deck gives out one card of
/// each tenth in every ten rows, so its weights alone say how many rows of ten can hold one text
/// (<see cref="CrowdOf"/>). Where all the members together cannot crowd ten rows with a text, those
/// ten rows can always be settled among themselves, and they are a block of their own: every ten
/// rows then keep the cards they were dealt, and three rows cost ten rows of work, not a thousand.
/// Failing that, a hundred rows are asked the same.
/// </para>
/// <para>
/// With a member on some of the rows there are no parts, and the block is never shorter than
/// <see cref="LongBlock"/>: how many rows of ten the member stands on is as even as the column that
/// decides it, and a wider block has room for the uneven tens. Only a pool built again on every row
/// is worked out ten or a hundred rows at a time, when it can never have more members than that.
/// </para>
/// </remarks>
internal sealed class JointDeal
{
    /// <summary>The longest block worked out as one.</summary>
    private const int BlockLimit = 10_000;

    /// <summary>The block when the windows never line up within the limit.</summary>
    private const int LongBlock = 1_000;

    /// <summary>The parts a block may be cut into.</summary>
    private static readonly int[] Parts = { 10, 100 };

    /// <summary>The decks of each member: one, or several that stand on different rows.</summary>
    private readonly IReadOnlyList<IReadOnlyList<Member>> _members;

    /// <summary>Does some deck stand on some of the rows only?</summary>
    private readonly bool _standing;

    /// <summary>The rows after which the block starts anew.</summary>
    private readonly int _block;

    /// <summary>The rows of a part, or 0 when the block is worked out whole.</summary>
    private readonly int _part;

    /// <summary>The windows that would cut a part in two where they end inside the block.</summary>
    private readonly int[] _uneven;

    /// <summary>
    /// The blocks kept: the members are read together, and a group's rows run ahead. A finished one
    /// is never written to, so several threads may read a plan.
    /// </summary>
    private readonly JointBlock?[] _kept = new JointBlock?[4];
    private int _settled = -1;

    private JointDeal(IReadOnlyList<IReadOnlyList<Member>> members, long mostRows)
    {
        _members = members;
        _standing = members.Any(decks => decks.Any(one => one.Stands is not null));

        // Cards dealt to rows nobody reads need not be traded: a pool of three on every row.
        int few = Array.Find(Parts, n => mostRows <= n);
        _block = few > 0 ? few : WholeWindows();
        _part = _standing
            ? 0
            : Array.Find(Parts, n => 2 * n <= _block && Settles(n) && Settles(n + (_block % n)));
        _uneven = Everywhere()
            .Select(one => one.Deck.W)
            .Where(w => _part != 0 && w % _part != 0 && (_block % w != 0 || w % 10 != 0))
            .ToArray();
    }

    /// <summary>The rows of the run a deck is dealt over, when they are not all of them.</summary>
    /// <param name="PlaceOf">
    /// The number of a row among them, negative for a row that is not one of them.
    /// </param>
    /// <param name="RowOf">The row of this number.</param>
    /// <param name="Window">The window of the deck that decides which rows they are.</param>
    internal sealed record Standing(Func<long, long> PlaceOf, Func<long, long> RowOf, int Window);

    /// <summary>A deck of a member.</summary>
    /// <param name="Deck">The deck it is dealt from.</param>
    /// <param name="TextOf">
    /// What a card prints: null for a blank and for a value still to be drawn, which repeat nothing.
    /// </param>
    /// <param name="Crowd"><see cref="CrowdOf"/> the deck and its texts.</param>
    /// <param name="Stands">Null when it is dealt over every row.</param>
    /// <param name="Still">Its cards stay where they were dealt: another column counts them.</param>
    internal sealed record Member(
        Deck Deck, Func<int, string?> TextOf, long Crowd, Standing? Stands = null, bool Still = false);

    /// <summary>The decks dealt over every row.</summary>
    private IEnumerable<Member> Everywhere() =>
        _members.SelectMany(decks => decks).Where(one => one.Stands is null);

    /// <summary>
    /// The decks of one group as decks that agree on every row, in the same order.
    /// </summary>
    /// <param name="members">
    /// The decks of each member: one, or several that stand on different rows.
    /// </param>
    /// <param name="mostRows">
    /// The most rows anybody can ever read, <see cref="long.MaxValue"/> when a longer run may follow.
    /// </param>
    internal static List<List<Deck>> DealTogether(
        IReadOnlyList<IReadOnlyList<Member>> members, long mostRows)
    {
        var group = new JointDeal(members, mostRows);
        return members
            .Select((decks, m) => decks.Select((one, d) => group.Dealt(one, m, d)).ToList())
            .ToList();
    }

    private Deck Dealt(Member one, int m, int d)
    {
        if (one.Stands is { } stands)
        {
            return one.Deck.DealtAs(1, place => CardAt(m, d, place, stands));
        }

        // A block of several windows is the member's window now; a longer window stays its own.
        int times = _block % one.Deck.W == 0 ? _block / one.Deck.W : 1;
        return one.Deck.DealtAs(times, idx => BlockAt(idx).CardOn(m, idx));
    }

    /// <summary>The most rows of ten on which this deck prints one text.</summary>
    internal static long CrowdOf(Deck.Shape deck, Func<int, string?> textOf)
    {
        int tenth = deck.W / 10;
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        long most = 0;
        for (int card = 0; card < deck.Q.Length; card++)
        {
            int cards = deck.Q[card];
            if (cards > 0 && textOf(card) is { } text)
            {
                // So many cards lie side by side, in this many tenths at most, wherever they start.
                long touched = Math.Min(cards, ((cards + tenth - 1) / tenth) + 1);
                rows[text] = rows.GetValueOrDefault(text) + touched;
                most = Math.Max(most, rows[text]);
            }
        }

        return most;
    }

    /// <summary>
    /// The rows after which every window ends at once, or <see cref="LongBlock"/> when that is too
    /// far.
    /// </summary>
    private int WholeWindows()
    {
        long rows = 1;
        foreach (Member one in Everywhere())
        {
            rows = Lcm(rows, one.Deck.W);
            if (rows > BlockLimit)
            {
                return LongBlock;
            }
        }

        if (!_standing)
        {
            return (int)rows;
        }

        // The windows that say where the members on some of the rows stand.
        foreach (Member one in _members.SelectMany(decks => decks))
        {
            long both = one.Stands is null ? rows : Lcm(rows, one.Stands.Window);
            rows = both <= BlockLimit ? both : rows;
        }

        return (int)(rows * ((LongBlock + rows - 1) / rows));
    }

    private static long Lcm(long rows, int window) =>
        rows * (window / (long)System.Numerics.BigInteger.GreatestCommonDivisor(rows, window));

    /// <summary>
    /// Is no text on more of <paramref name="n"/> rows in a row than there are? They touch one ten of
    /// a window more where its tens do not start with the block's.
    /// </summary>
    private bool Settles(int n) =>
        Everywhere().Sum(one =>
        {
            bool aligned = one.Deck.W % 10 == 0 || one.Deck.W == _block;
            return one.Crowd * (((n + 9) / 10) + (aligned ? 0 : 1));
        }) <= n;

    /// <summary>
    /// Which rows are worked out together with a row, up to the second number: a part of its block,
    /// or all of the block.
    /// </summary>
    private (long First, long End) RowsOf(long idx)
    {
        long first = idx - (idx % _block);
        long end = first + _block;
        if (_part == 0 || Array.Exists(_uneven, w => first / w != (end - 1) / w))
        {
            return (first, end);
        }

        long last = (_block / _part) - 1;
        long k = Math.Min((idx - first) / _part, last);
        long from = first + (k * _part);
        return (from, k == last ? end : from + _part);
    }

    /// <summary>The card a deck that stands on some of the rows gives this place among them.</summary>
    private int CardAt(int m, int d, long place, Standing stands)
    {
        for (int k = 0; k < _kept.Length; k++)
        {
            if (Volatile.Read(ref _kept[k])?.CardAt(m, d, place) is { } card and >= 0)
            {
                return card;
            }
        }

        // Read forward, the next place is in the next block.
        uint last = unchecked((uint)Volatile.Read(ref _settled));
        if (Volatile.Read(ref _kept[last % (uint)_kept.Length]) is { } before
            && BlockAt(before.End).CardAt(m, d, place) is >= 0 and var next)
        {
            return next;
        }

        return Math.Max(0, BlockAt(stands.RowOf(place)).CardAt(m, d, place));
    }

    private JointBlock BlockAt(long idx)
    {
        for (int k = 0; k < _kept.Length; k++)
        {
            JointBlock? rows = Volatile.Read(ref _kept[k]);
            if (rows is not null && rows.First <= idx && idx < rows.End)
            {
                return rows;
            }
        }

        (long first, long end) = RowsOf(idx);
        var now = new JointBlock(_members, first, (int)(end - first), _block);
        uint at = unchecked((uint)Interlocked.Increment(ref _settled));
        Volatile.Write(ref _kept[at % (uint)_kept.Length], now);
        return now;
    }
}
