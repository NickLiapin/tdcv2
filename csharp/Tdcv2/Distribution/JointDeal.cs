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
/// repeats one text less and row <c>j</c> repeats nothing new.
/// </para>
/// <para>
/// A row without <c>v</c> is there to be found exactly when the block holds <c>v</c> no more times
/// than it has rows. Hence the whole rule about what a <c>&lt;distinct&gt;</c> can keep: <b>the
/// shares of one text, added up over the members, must not pass 100%.</b> Below that every share
/// stays exact; above it no arrangement exists, and the rows left over keep their repeat for the
/// caller to deal with.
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
/// </remarks>
internal sealed class JointDeal
{
    /// <summary>The longest block worked out as one.</summary>
    private const int BlockLimit = 10_000;

    /// <summary>The block when the windows never line up within the limit.</summary>
    private const int LongBlock = 1_000;

    /// <summary>The parts a block may be cut into.</summary>
    private static readonly int[] Parts = { 10, 100 };

    private readonly IReadOnlyList<Member> _members;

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
    private readonly Settled?[] _kept = new Settled?[4];
    private int _settled = -1;

    private JointDeal(IReadOnlyList<Member> members)
    {
        _members = members;
        _block = BlockOf(members);
        _part = Array.Find(
            Parts, n => 2 * n <= _block && Settles(n) && Settles(n + (_block % n)));
        _uneven = members
            .Select(member => member.Deck.W)
            .Where(w => _part != 0 && w % _part != 0 && (_block % w != 0 || w % 10 != 0))
            .ToArray();
    }

    /// <summary>One member of a group.</summary>
    /// <param name="Deck">The deck it is dealt from.</param>
    /// <param name="TextOf">
    /// What a card prints: null for a blank and for a value still to be drawn, which repeat nothing.
    /// </param>
    /// <param name="Crowd"><see cref="CrowdOf"/> the deck and its texts.</param>
    internal sealed record Member(Deck Deck, Func<int, string?> TextOf, long Crowd);

    /// <summary>The rows worked out as one, up to <c>End</c>: the cards of every member there.</summary>
    private sealed record Settled(long First, long End, int[][] Cards);

    /// <summary>The decks of one group as decks that agree on every row.</summary>
    internal static List<Deck> DealTogether(IReadOnlyList<Member> members)
    {
        var group = new JointDeal(members);
        return members
            .Select((member, m) => member.Deck.DealtAs(
                // A block of several windows is the member's window now; a longer one stays its own.
                group._block % member.Deck.W == 0 ? group._block / member.Deck.W : 1,
                idx => group.Card(m, idx)))
            .ToList();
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
    private static int BlockOf(IReadOnlyList<Member> members)
    {
        long rows = 1;
        foreach (Member member in members)
        {
            int w = member.Deck.W;
            rows *= w / (long)System.Numerics.BigInteger.GreatestCommonDivisor(rows, w);
            if (rows > BlockLimit)
            {
                return LongBlock;
            }
        }

        return (int)rows;
    }

    /// <summary>
    /// Is no text on more of <paramref name="n"/> rows in a row than there are? They touch one ten of
    /// a window more where its tens do not start with the block's.
    /// </summary>
    private bool Settles(int n) =>
        _members.Sum(member =>
        {
            bool aligned = member.Deck.W % 10 == 0 || member.Deck.W == _block;
            return member.Crowd * (((n + 9) / 10) + (aligned ? 0 : 1));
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

    /// <summary>The card member <paramref name="m"/> is dealt on row <paramref name="idx"/>.</summary>
    private int Card(int m, long idx)
    {
        Settled rows = SettledAt(idx);
        return rows.Cards[m][idx - rows.First];
    }

    private Settled SettledAt(long idx)
    {
        for (int k = 0; k < _kept.Length; k++)
        {
            Settled? rows = Volatile.Read(ref _kept[k]);
            if (rows is not null && rows.First <= idx && idx < rows.End)
            {
                return rows;
            }
        }

        (long first, long end) = RowsOf(idx);
        var now = new Settled(first, end, new Block(this, first, (int)(end - first)).Cards);
        uint at = unchecked((uint)Interlocked.Increment(ref _settled));
        Volatile.Write(ref _kept[at % (uint)_kept.Length], now);
        return now;
    }

    /// <summary>The cards every member was dealt on some rows, and their exchange.</summary>
    private sealed class Block
    {
        private readonly long _first;
        private readonly int _rows;
        private readonly string?[][] _texts;

        /// <summary>
        /// The window a member's card may not leave; 0 when the block is made of whole windows.
        /// </summary>
        private readonly int[] _bounds;

        internal Block(JointDeal group, long first, int rows)
        {
            IReadOnlyList<Member> members = group._members;
            _first = first;
            _rows = rows;
            Cards = new int[members.Count][];
            _texts = new string?[members.Count][];
            _bounds = new int[members.Count];
            for (int m = 0; m < members.Count; m++)
            {
                Member member = members[m];
                Cards[m] = new int[rows];
                _texts[m] = new string?[rows];
                for (int o = 0; o < rows; o++)
                {
                    Cards[m][o] = member.Deck.CategoryAt(first + o);
                    _texts[m][o] = member.TextOf(Cards[m][o]);
                }

                _bounds[m] = group._block % member.Deck.W == 0 ? 0 : member.Deck.W;
            }

            for (int o = 0; o < rows; o++)
            {
                Settle(o);
            }
        }

        internal int[][] Cards { get; }

        /// <summary>Trade until row <paramref name="o"/> repeats nothing, or nothing more can be traded.</summary>
        private void Settle(int o)
        {
            int m = 1;
            while (m < _texts.Length)
            {
                // Each trade takes one repeat off the row, so starting over comes to an end.
                m = _texts[m][o] is { } text && Held(text, o, m) && Trade(o, m, text) ? 1 : m + 1;
            }
        }

        /// <summary>Does a member below <paramref name="upTo"/> hold the text on row <paramref name="o"/>?</summary>
        private bool Held(string text, int o, int upTo)
        {
            for (int m = 0; m < upTo; m++)
            {
                if (_texts[m][o] == text)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Give member <paramref name="m"/> of row <paramref name="o"/> another card; false when no
        /// row can take its own.
        /// </summary>
        private bool Trade(int o, int m, string text)
        {
            int ten = o - (o % 10);
            for (int d = 1; d < 10; d++)
            {
                if (Exchange(o, m, text, ten + ((o - ten + d) % 10)))
                {
                    return true;
                }
            }

            for (int d = 1; d < _rows; d++)
            {
                if ((o + d >= ten + 10 && Exchange(o, m, text, o + d))
                    || (o - d < ten && Exchange(o, m, text, o - d)))
                {
                    return true;
                }
            }

            return false;
        }

        private bool Exchange(int o, int m, string text, int j)
        {
            if (j < 0 || j >= _rows || Held(text, j, _texts.Length) || Along(o, m, j) is not { } along)
            {
                return false;
            }

            foreach (int n in along)
            {
                (Cards[n][o], Cards[n][j]) = (Cards[n][j], Cards[n][o]);
                (_texts[n][o], _texts[n][j]) = (_texts[n][j], _texts[n][o]);
            }

            return true;
        }

        /// <summary>
        /// The members that exchange with row <paramref name="j"/> for <paramref name="m"/> to; null
        /// when one may not.
        /// </summary>
        private List<int>? Along(int o, int m, int j)
        {
            var along = new List<int>();
            int at = m;
            while (at >= 0)
            {
                int window = _bounds[at];
                if (window != 0 && (_first + o) / window != (_first + j) / window)
                {
                    return null;
                }

                along.Add(at);
                at = HolderOf(_texts[at][j], o, along);
            }

            return along;
        }

        /// <summary>
        /// The member outside <paramref name="but"/> that holds the text on row <paramref name="o"/>,
        /// or −1.
        /// </summary>
        private int HolderOf(string? text, int o, List<int> but)
        {
            for (int n = 0; text is not null && n < _texts.Length; n++)
            {
                if (_texts[n][o] == text && !but.Contains(n))
                {
                    return n;
                }
            }

            return -1;
        }
    }
}
