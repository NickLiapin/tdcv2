namespace Tdcv2.Distribution;

/// <summary>
/// The rows of a <see cref="JointDeal"/> worked out as one: the cards every member was dealt there,
/// and their exchange. Settled once built, and never written to after that.
/// </summary>
internal sealed class JointBlock
{
    /// <summary>Said of a place that is in another block.</summary>
    internal const int Elsewhere = -1;

    /// <summary>Times a block is gone over for the rows that found no trade before.</summary>
    private const int Passes = 3;

    /// <summary>Rows asked to give a text away for the rest of their kind.</summary>
    private const int Asked = 40;

    /// <summary>The exchanges tried for each of them.</summary>
    private const int RoomTries = 10;

    /// <summary>
    /// The reach that stays in the ten and the hundred of a row: <c>RowNear</c> leaves them after.
    /// </summary>
    private const int Near = 10 + (2 * 100);

    /// <summary>
    /// Rows on end that find no trade for a text before the rest of their kind stop looking.
    /// </summary>
    private const int GiveUp = 10;

    /// <summary>No member.</summary>
    private const int None = -1;

    private readonly IReadOnlyList<IReadOnlyList<JointDeal.Member>> _members;
    private readonly int _rows;
    private readonly int[][] _cards;

    /// <summary>The rows of each deck of a member in the block, and the place of the first.</summary>
    private readonly Placed[][] _placed;

    internal JointBlock(
        IReadOnlyList<IReadOnlyList<JointDeal.Member>> members, long first, int rows, int block)
    {
        _members = members;
        First = first;
        _rows = rows;
        _cards = members.Select(_ => new int[rows]).ToArray();
        _placed = new Placed[members.Count][];
        new Exchange(this, block).Settle();
    }

    internal long First { get; }

    internal long End => First + _rows;

    /// <summary>The card of a member that stands on every row.</summary>
    internal int CardOn(int m, long idx) => _cards[m][idx - First];

    /// <summary>
    /// The card a deck of a member gives this place, or <see cref="Elsewhere"/>.
    /// </summary>
    internal int CardAt(int m, int d, long place)
    {
        Placed held = _placed[m][d];
        long n = place - held.Place;
        return n >= 0 && n < held.Count ? _cards[m][held.At[n]] : Elsewhere;
    }

    /// <summary>
    /// The rows of one deck in the block, in order, and the place of the first of them.
    /// </summary>
    private sealed class Placed
    {
        internal Placed(int rows) => At = new int[rows];

        internal long Place { get; private set; }

        internal int Count { get; private set; }

        internal int[] At { get; }

        internal void Add(long number, int row)
        {
            Place = Count == 0 ? number : Place;
            At[Count++] = row;
        }
    }

    /// <summary>
    /// What a search was for: a row to trade with, one to clear the way, room among a kind of rows.
    /// </summary>
    private enum What
    {
        Row,
        Clear,
        Room,
    }

    private readonly record struct Search(What What, int Reach, int Member, int Kind, string Text);

    /// <summary>How many rows there are of a kind, and how often they hold each text.</summary>
    private sealed class Kind
    {
        private readonly Dictionary<string, int> _held = new(StringComparer.Ordinal);

        internal int Rows { get; set; }

        /// <summary>Do all the rows of this kind hold the text?</summary>
        internal bool IsFull(string text) => _held.GetValueOrDefault(text) >= Rows;

        internal void Count(string? text, int by)
        {
            if (text is not null)
            {
                _held[text] = _held.GetValueOrDefault(text) + by;
            }
        }
    }

    /// <summary>The exchange of the cards, and what it needs to know while it lasts.</summary>
    private sealed class Exchange
    {
        private readonly JointBlock _block;
        private readonly IReadOnlyList<IReadOnlyList<JointDeal.Member>> _members;
        private readonly int _rows;
        private readonly string?[][] _texts;

        /// <summary>
        /// The deck each row of a member was dealt from, <see cref="None"/> where it does not stand.
        /// </summary>
        private readonly int[][] _from;

        /// <summary>
        /// The window a member's card may not leave; 0 when the block is made of whole windows.
        /// </summary>
        private readonly int[] _bounds;

        /// <summary>
        /// The kind of each row: which members stand on it, and with which of their decks.
        /// </summary>
        private readonly int[] _kindOf;

        private readonly List<Kind> _kinds = new();

        /// <summary>The texts of each member in the block.</summary>
        private readonly List<HashSet<string>> _printed = new();

        /// <summary>Searches that came to nothing since the last one that did not.</summary>
        private readonly Dictionary<Search, int> _failed = new();

        /// <summary>The reach that asks every row of the block.</summary>
        private readonly int _farthest;

        internal Exchange(JointBlock block, int size)
        {
            _block = block;
            _members = block._members;
            _rows = block._rows;
            _texts = _members.Select(_ => new string?[_rows]).ToArray();
            _from = _members.Select(_ => new int[_rows]).ToArray();
            _bounds = new int[_members.Count];
            _kindOf = new int[_rows];
            _farthest = Near + (2 * _rows);
            for (int m = 0; m < _members.Count; m++)
            {
                JointDeal.Member one = _members[m][0];
                _bounds[m] = one.Stands is not null || size % one.Deck.W == 0 ? 0 : one.Deck.W;
                Deal(m);
            }
        }

        private void Deal(int m)
        {
            IReadOnlyList<JointDeal.Member> decks = _members[m];
            Placed[] placed = decks
                .Select(one => new Placed(one.Stands is null ? 0 : _rows))
                .ToArray();
            _block._placed[m] = placed;
            for (int o = 0; o < _rows; o++)
            {
                _from[m][o] = None;
                for (int d = 0; d < decks.Count && _from[m][o] == None; d++)
                {
                    JointDeal.Member one = decks[d];
                    long place = _block.First + o;
                    if (one.Stands is { } stands)
                    {
                        place = stands.PlaceOf(place);
                        if (place < 0)
                        {
                            continue;
                        }

                        placed[d].Add(place, o);
                    }

                    int card = one.Deck.CategoryAt(place);
                    _from[m][o] = d;
                    _block._cards[m][o] = card;
                    _texts[m][o] = one.TextOf(card);
                }
            }
        }

        /// <summary>Trade until no row repeats a text, or nothing more can be traded.</summary>
        internal void Settle()
        {
            List<int> repeating = Enumerable.Range(0, _rows).Where(Repeats).ToList();
            if (repeating.Count == 0)
            {
                return;
            }

            CountKinds();

            // The trades of the others may have made room for a row that found none.
            for (int pass = 0; pass < Passes && repeating.Count > 0; pass++)
            {
                _failed.Clear();
                repeating.RemoveAll(SettleRow);
            }
        }

        /// <summary>Do two members hold one text on this row?</summary>
        private bool Repeats(int o)
        {
            for (int m = 1; m < _texts.Length; m++)
            {
                if (_texts[m][o] is { } text && HolderOf(text, o, m) != None)
                {
                    return true;
                }
            }

            return false;
        }

        private void CountKinds()
        {
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int o = 0; o < _rows; o++)
            {
                string on = string.Join(' ', _from.Select(decks => decks[o]));
                if (!ids.TryGetValue(on, out int id))
                {
                    id = ids.Count;
                    ids[on] = id;
                    _kinds.Add(new Kind());
                }

                _kindOf[o] = id;
                Kind kind = _kinds[id];
                kind.Rows++;
                foreach (string?[] column in _texts)
                {
                    kind.Count(column[o], 1);
                }
            }

            _printed.AddRange(_texts.Select(column => new HashSet<string>(
                column.Where(text => text is not null)!, StringComparer.Ordinal)));
        }

        /// <summary>
        /// Trade until row <paramref name="o"/> repeats nothing; false when a repeat is left.
        /// </summary>
        private bool SettleRow(int o)
        {
            bool settled = true;
            int m = 1;
            while (m < _texts.Length)
            {
                if (_texts[m][o] is not { } text || HolderOf(text, o, m) is not (>= 0 and var other))
                {
                    m++;
                    continue;
                }

                // What the hundred rows around can settle stays there.
                settled = SettlePair(o, m, other, text, Near)
                    || SettlePair(o, m, other, text, _farthest);

                // Each trade takes one repeat off the row, so starting over comes to an end.
                m = settled ? 1 : m + 1;
            }

            return settled;
        }

        /// <summary>
        /// Take the text off one of the two members, asking the rows within
        /// <paramref name="reach"/>.
        /// </summary>
        private bool SettlePair(int o, int m, int other, string text, int reach)
        {
            if (Trade(o, m, text, reach, None) || Trade(o, other, text, reach, None))
            {
                return true;
            }

            var room = new Search(What.Room, reach, 0, _kindOf[o], text);
            if (!Look(room, () => MakeRoom(o, text, reach)))
            {
                return false;
            }

            // It may have been this row that gave it away.
            if (_texts[m][o] != text || _texts[other][o] != text)
            {
                return true;
            }

            _failed.Remove(new Search(What.Row, reach, m, _kindOf[o], text));
            _failed.Remove(new Search(What.Row, reach, other, _kindOf[o], text));
            return Trade(o, m, text, reach, None) || Trade(o, other, text, reach, None);
        }

        /// <summary>
        /// The first member below <paramref name="upTo"/> that holds the text on row
        /// <paramref name="o"/>.
        /// </summary>
        private int HolderOf(string text, int o, int upTo)
        {
            for (int m = 0; m < upTo; m++)
            {
                if (_texts[m][o] == text)
                {
                    return m;
                }
            }

            return None;
        }

        /// <summary>
        /// Give member <paramref name="m"/> of row <paramref name="o"/> another card for its text;
        /// false when no row can take it. Member <paramref name="keep"/> holds on to its own card.
        /// </summary>
        private bool Trade(int o, int m, string text, int reach, int keep)
        {
            What what = keep == None ? What.Row : What.Clear;
            return Look(new Search(what, reach, m, _kindOf[o], text), () =>
            {
                for (int k = 1; k < reach; k++)
                {
                    if (Swap(o, m, text, RowNear(o, k), keep))
                    {
                        return true;
                    }
                }

                return false;
            });
        }

        /// <summary>
        /// Look for something, unless the last rows of this kind looked in vain.
        /// </summary>
        private bool Look(Search search, Func<bool> look)
        {
            int before = _failed.GetValueOrDefault(search);
            if (before >= GiveUp)
            {
                return false;
            }

            bool found = look();
            _failed[search] = found ? 0 : before + 1;
            return found;
        }

        /// <summary>
        /// Take the text off one of the rows of this kind, all of which hold it: a member that stands
        /// on others too gives it away there, for a text these rows have room for.
        /// </summary>
        private bool MakeRoom(int o, string text, int reach)
        {
            bool[] giving = Enumerable.Range(0, _members.Count)
                .Select(m => CanGiveAway(_kindOf[o], m, text))
                .ToArray();
            if (!Array.Exists(giving, can => can))
            {
                return false;
            }

            // First where nothing is in the way of the card coming in.
            foreach (bool clearing in new[] { false, true })
            {
                int tries = Asked;
                for (int k = 0; k < reach && tries > 0; k++)
                {
                    int at = RowNear(o, k);
                    int m = at < 0 || _kindOf[at] != _kindOf[o]
                        ? None
                        : HolderOf(text, at, giving.Length);
                    if (m == None || !giving[m])
                    {
                        continue;
                    }

                    if (GiveAway(at, m, text, clearing, reach))
                    {
                        return true;
                    }

                    tries--;
                }
            }

            return false;
        }

        /// <summary>
        /// Does the member stand on other rows, which lack the text, and has it one these rows lack?
        /// </summary>
        private bool CanGiveAway(int kind, int m, string text) =>
            _members[m][0].Stands is null
            && _kinds.Where((other, k) => k != kind && !other.IsFull(text)).Any()
            && _printed[m].Any(one => one != text && !_kinds[kind].IsFull(one));

        /// <summary>
        /// Exchange the text for one from a row of another kind; <paramref name="clearing"/> for one
        /// this row holds too.
        /// </summary>
        private bool GiveAway(int o, int m, string text, bool clearing, int reach)
        {
            Kind here = _kinds[_kindOf[o]];
            int tries = RoomTries;
            for (int k = 1; k < reach && tries > 0; k++)
            {
                int j = RowNear(o, k);
                if (j < 0 || _kindOf[j] == _kindOf[o] || !MayTrade(m, o, j))
                {
                    continue;
                }

                string? incoming = _texts[m][j];
                if (incoming == text
                    || (incoming is not null && here.IsFull(incoming))
                    || _kinds[_kindOf[j]].IsFull(text))
                {
                    continue;
                }

                int inTheWay = incoming is null ? None : HolderOf(incoming, o, _texts.Length);
                if ((inTheWay != None) != clearing)
                {
                    continue;
                }

                tries--;
                int holder = HolderOf(text, j, _texts.Length);
                if ((holder == None || Trade(j, holder, text, reach, None))
                    && (inTheWay == None || Trade(o, inTheWay, incoming!, reach, m))
                    && Swap(o, m, text, j, None))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The <paramref name="k"/>-th row to ask, row <paramref name="o"/> itself being the first:
        /// those of the same ten, of the same hundred, then the rest, the nearest first; −1 for none.
        /// </summary>
        private int RowNear(int o, int k)
        {
            int ten = o - (o % 10);
            if (k < 10)
            {
                int same = ten + ((o - ten + k) % 10);
                return same < _rows ? same : -1;
            }

            bool near = k < Near;
            int d = ((near ? k - 10 : k - Near) / 2) + 1;
            int j = k % 2 == 0 ? o + d : o - d;
            if (j < 0 || j >= _rows || (j >= ten && j < ten + 10))
            {
                return -1;
            }

            return (j / 100 == o / 100) == near ? j : -1;
        }

        /// <summary>
        /// Exchange the cards of member <paramref name="m"/>, and of those that have to go along,
        /// with row <paramref name="j"/>.
        /// </summary>
        private bool Swap(int o, int m, string text, int j, int keep)
        {
            if (j < 0
                || HolderOf(text, j, _texts.Length) != None
                || Along(o, m, j) is not { } along
                || along.Contains(keep))
            {
                return false;
            }

            Kind here = _kinds[_kindOf[o]];
            Kind there = _kinds[_kindOf[j]];
            foreach (int n in along)
            {
                here.Count(_texts[n][o], -1);
                there.Count(_texts[n][o], 1);
                there.Count(_texts[n][j], -1);
                here.Count(_texts[n][j], 1);
                int[] cards = _block._cards[n];
                (cards[o], cards[j]) = (cards[j], cards[o]);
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
            while (at != None)
            {
                if (!MayTrade(at, o, j))
                {
                    return null;
                }

                along.Add(at);
                at = HolderOf(_texts[at][j], o, along);
            }

            return along;
        }

        /// <summary>
        /// The member outside <paramref name="but"/> that holds the text on row <paramref name="o"/>.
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

            return None;
        }

        /// <summary>May a member's cards on these two rows change places?</summary>
        private bool MayTrade(int m, int o, int j)
        {
            int d = _from[m][o];
            if (d == None || _from[m][j] != d || _members[m][d].Still)
            {
                return false;
            }

            int window = _bounds[m];
            return window == 0 || (_block.First + o) / window == (_block.First + j) / window;
        }
    }
}
