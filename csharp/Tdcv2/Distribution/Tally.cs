namespace Tdcv2.Distribution;

/// <summary>
/// Counting rows in the order of the file, without holding the file.
/// </summary>
/// <remarks>
/// <para>
/// A share inside a group — <c>parent="City.Moscow"</c>, a <c>&lt;mix&gt;</c> or
/// <c>&lt;switch&gt;</c> case, an <c>if=</c> branch — is dealt from a deck of its own, and a deck
/// is exact on every full window of the rows it is dealt over. Which rows those are is decided by
/// how the group's rows are NUMBERED. Numbered 0, 1, 2 … as they stand in the file, the first
/// hundred Moscow rows are the first hundred cards, so 33/33/34 is 33/33/34 on every hundred of
/// them. Numbered by anything else — a row's place in its parent's deck, say — each hundred of the
/// FILE is a mix of cards from several windows, and 33/33/34 comes out as 29/39/32.
/// </para>
/// <para>
/// So the number a row needs is a count: how many rows above it are in the same group. The deck
/// helps — a full window holds each value exactly <c>q_v</c> times, so only the row's own window
/// has to be walked. A group decided by something that is not a deck (a formula, a condition on
/// two columns) has no window, and is counted from the first row.
/// </para>
/// <para>
/// Read forward, each row is worked out once and remembered for a stretch of 4,096 rows; a few
/// stretches are kept, so a reader that looks ahead and comes back finds its place. Of a longer
/// window only one running total per stretch and lane is kept, and a jump lands on the nearest one.
/// A row's number never depends on the rows below it, so a longer run numbers the same rows the
/// same way.
/// </para>
/// <para>
/// What has been counted is remembered per thread. A worker of a split run builds its own columns and
/// its own tallies with them, but a finished run may be read by several threads at once, and each
/// then keeps a place of its own in the file. The thread that asks first — in a run or a worker of
/// one, the only one — finds its place with one comparison, so nothing on the way to a row takes a
/// lock.
/// </para>
/// </remarks>
internal sealed class Tally
{
    /// <summary>Rows worked out and remembered together.</summary>
    private const int StretchRows = 4096;

    /// <summary>Stretches kept at once.</summary>
    private const int Kept = 4;

    private readonly int _lanes;
    private readonly Func<long, int> _cardAt;
    private readonly int[]? _laneOf;
    private readonly int[]? _stepOf;
    private readonly long[]? _adds;
    /// <summary>
    /// How many cards one lane has, when a card is a lane and a step together
    /// (<see cref="Adding"/>); 0 otherwise.
    /// </summary>
    private readonly int _width;
    private readonly long _rows;
    private readonly long _perWindow;

    /// <summary>The place of the thread that asked first.</summary>
    private Place? _first;

    /// <summary>The places of every other thread; made when a second one asks.</summary>
    private ThreadLocal<Walk>? _others;

    /// <param name="lanes">
    /// How many separate counts are kept; more are made when a row names one.
    /// </param>
    /// <param name="cardAt">What a row holds: a card, or −1 when the row counts nowhere.</param>
    /// <param name="laneOf">
    /// The lane each card counts in, −1 for none. A card is its own lane when this is null.
    /// </param>
    /// <param name="stepOf">How much each card adds to its lane; 1 when null.</param>
    /// <param name="windowRows">Rows per window, 0 when there is no window.</param>
    /// <param name="adds">What one full window adds to each lane.</param>
    /// <param name="width">See <see cref="Adding"/>.</param>
    internal Tally(
        int lanes,
        Func<long, int> cardAt,
        int[]? laneOf = null,
        int[]? stepOf = null,
        long windowRows = 0,
        long[]? adds = null,
        int width = 0)
    {
        _lanes = lanes;
        _cardAt = cardAt;
        _laneOf = laneOf;
        _stepOf = stepOf;
        _adds = adds;
        _width = width;
        _rows = windowRows > 0 ? windowRows : long.MaxValue;
        _perWindow = windowRows > 0 ? (windowRows + StretchRows - 1) / StretchRows : 0;
    }

    /// <summary>
    /// Rows counted from the first one, each adding a number of its own to its lane.
    /// </summary>
    /// <param name="width">One more than the largest number a row adds.</param>
    /// <param name="cardAt">
    /// <c>lane * width + number</c> for a row, −1 when it counts nowhere.
    /// </param>
    internal static Tally Adding(int width, Func<long, int> cardAt) => new(1, cardAt, width: width);

    /// <summary>The rows of a deck, counted by the lane each card belongs to.</summary>
    internal static Tally OfDeck(Deck deck, int lanes, int[]? laneOf = null, int[]? stepOf = null)
    {
        var adds = new long[lanes];
        for (int card = 0; card < deck.Q.Length; card++)
        {
            int lane = deck.Q[card] == 0 ? -1 : laneOf is null ? card : laneOf[card];
            if (lane >= 0)
            {
                adds[lane] += (long)deck.Q[card] * (stepOf is null ? 1 : stepOf[card]);
            }
        }

        return new Tally(lanes, deck.CategoryAt, laneOf, stepOf, deck.W, adds);
    }

    /// <summary>
    /// What row <paramref name="idx"/> holds. Never walks: a row far from the last one is worked
    /// out alone.
    /// </summary>
    internal int Card(long idx) => Mine().Card(idx);

    /// <summary>
    /// What row <paramref name="idx"/>'s lane holds before it, or −1 when the row counts nowhere.
    /// </summary>
    internal long Before(long idx) => Mine().Before(idx);

    /// <summary>What each lane holds before row <paramref name="idx"/> — over the rows above it.</summary>
    internal long[] Totals(long idx) => Mine().Totals(idx);

    /// <summary>
    /// The row for which <see cref="Before"/> answers <paramref name="held"/> in this lane. For the
    /// rows of a deck whose cards add 1 each.
    /// </summary>
    internal long RowOf(int lane, long held)
    {
        long low = held / _adds![lane] * _rows;
        long high = low + _rows - 1;
        while (low < high)
        {
            long mid = low + ((high - low) / 2);
            if (Totals(mid + 1)[lane] > held)
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }

        return low;
    }

    private Walk Mine()
    {
        Place? first = Volatile.Read(ref _first);
        return first is not null && first.Thread == Environment.CurrentManagedThreadId
            ? first.Walk
            : Elsewhere();
    }

    private Walk Elsewhere()
    {
        if (Volatile.Read(ref _first) is null)
        {
            var mine = new Place(Environment.CurrentManagedThreadId, new Walk(this));
            if (Interlocked.CompareExchange(ref _first, mine, null) is null)
            {
                return mine.Walk;
            }
        }

        return LazyInitializer.EnsureInitialized(
            ref _others, () => new ThreadLocal<Walk>(() => new Walk(this))).Value!;
    }

    private int LaneOf(int card) =>
        card < 0 ? card : _width > 0 ? card / _width : _laneOf is null ? card : _laneOf[card];

    private int StepOf(int card) => _width > 0 ? card % _width : _stepOf is null ? 1 : _stepOf[card];

    /// <summary><paramref name="totals"/> with room for a lane a row was the first to name.</summary>
    private static long[] WithLane(long[] totals, int lane)
    {
        if (lane >= totals.Length)
        {
            Array.Resize(ref totals, Math.Max(lane + 1, 2 * totals.Length));
        }

        return totals;
    }

    /// <summary>Whose place it is.</summary>
    private sealed record Place(int Thread, Walk Walk);

    /// <summary>What one thread has counted, and where it stands.</summary>
    private sealed class Walk
    {
        private readonly Tally _tally;
        private readonly Stretch?[] _kept = new Stretch?[Kept];
        private readonly Ledger?[] _ledgers = new Ledger?[2];

        internal Walk(Tally tally) => _tally = tally;

        /// <summary>
        /// What row <paramref name="idx"/> holds. Never walks: a row far from the last one is worked
        /// out alone.
        /// </summary>
        internal int Card(long idx)
        {
            if (Held(idx) is { } held)
            {
                int o = (int)(idx - held.Start);
                if (o == held.Filled)
                {
                    Fill(held, o);
                }

                if (o < held.Filled)
                {
                    return held.Cards[o];
                }
            }

            return _tally._cardAt(idx);
        }

        /// <summary>
        /// What row <paramref name="idx"/>'s lane holds before it, or −1 when the row counts nowhere.
        /// </summary>
        internal long Before(long idx)
        {
            if (idx == 0)
            {
                return _tally.LaneOf(Card(0)) < 0 ? -1 : 0;
            }

            Stretch at = Reach(idx);
            int o = (int)(idx - at.Start);
            return _tally.LaneOf(at.Cards[o]) < 0 ? -1 : at.Before[o];
        }

        /// <summary>What each lane holds before row <paramref name="idx"/> — over the rows above it.</summary>
        internal long[] Totals(long idx)
        {
            if (idx <= 0)
            {
                return new long[_tally._lanes];
            }

            Stretch at = Reach(idx - 1);
            var totals = (long[])at.Running.Clone();

            // Rows past the last one asked for are already counted in; take them back off.
            for (int o = (int)(idx - at.Start); o < at.Filled; o++)
            {
                totals = Add(totals, at.Cards[o], -1);
            }

            return totals;
        }

        private long[] Add(long[] totals, int card, int times)
        {
            int lane = _tally.LaneOf(card);
            if (lane >= 0)
            {
                totals = WithLane(totals, lane);
                totals[lane] += (long)times * _tally.StepOf(card);
            }

            return totals;
        }

        /// <summary>The stretch holding a row, if it is one of the kept ones.</summary>
        private Stretch? Held(long idx)
        {
            foreach (Stretch? s in _kept)
            {
                if (s is not null && idx >= s.Start && idx < s.End)
                {
                    return s;
                }
            }

            return null;
        }

        /// <summary>The stretch holding a row, worked out at least that far.</summary>
        private Stretch Reach(long idx)
        {
            Stretch at = Held(idx) ?? Open(idx);
            Fill(at, (int)(idx - at.Start));
            return at;
        }

        private Stretch Open(long idx)
        {
            long window = _tally._perWindow == 0 ? 0 : idx / _tally._rows;
            long first = _tally._perWindow == 0 ? 0 : window * _tally._rows;
            int at = (int)((idx - first) / StretchRows);
            long start = first + ((long)at * StretchRows);
            var running = (long[])StartOf(window, first, at).Clone();
            if (_tally._adds is not null)
            {
                for (int lane = 0; lane < running.Length; lane++)
                {
                    running[lane] += window * _tally._adds[lane];
                }
            }

            int slot = (int)(((window * _tally._perWindow) + at) % Kept);
            Stretch? old = _kept[slot];
            int size = (int)Math.Min(StretchRows, _tally._rows);
            var stretch = new Stretch(
                start,
                _tally._perWindow == 0
                    ? start + StretchRows
                    : Math.Min(start + StretchRows, first + _tally._rows),
                old?.Cards ?? new int[size],
                old?.Before ?? new long[size],
                running);
            _kept[slot] = stretch;
            return stretch;
        }

        /// <summary>
        /// The lane totals at the start of stretch <paramref name="at"/> of a window, within that
        /// window.
        /// </summary>
        private long[] StartOf(long window, long first, int at)
        {
            if (at == 0)
            {
                return new long[_tally._lanes];
            }

            Ledger? ledger = _ledgers[window % 2];
            if (ledger is null || ledger.Window != window)
            {
                ledger = new Ledger(window, new List<long[]> { new long[_tally._lanes] });
                _ledgers[window % 2] = ledger;
            }

            while (ledger.Starts.Count <= at)
            {
                int last = ledger.Starts.Count - 1;
                var totals = (long[])ledger.Starts[last].Clone();
                long from = first + ((long)last * StretchRows);
                for (long i = from; i < from + StretchRows; i++)
                {
                    totals = Add(totals, Card(i), 1);
                }

                ledger.Starts.Add(totals);
            }

            return ledger.Starts[at];
        }

        private void Fill(Stretch s, int to)
        {
            for (int o = s.Filled; o <= to; o++)
            {
                int card = _tally._cardAt(s.Start + o);
                s.Cards[o] = card;
                int lane = _tally.LaneOf(card);
                if (lane >= 0)
                {
                    s.Running = WithLane(s.Running, lane);
                    s.Before[o] = s.Running[lane];
                    s.Running[lane] += _tally.StepOf(card);
                }

                s.Filled = o + 1;
            }
        }
    }

    /// <summary>A run of consecutive rows, worked out from its first row on.</summary>
    private sealed class Stretch
    {
        internal Stretch(long start, long end, int[] cards, long[] before, long[] running)
        {
            Start = start;
            End = end;
            Cards = cards;
            Before = before;
            Running = running;
        }

        /// <summary>The absolute index of its first row.</summary>
        internal long Start { get; }

        /// <summary>The first row it does not hold.</summary>
        internal long End { get; }

        internal int[] Cards { get; }

        /// <summary>What each row's lane held before the row.</summary>
        internal long[] Before { get; }

        /// <summary>What every lane holds before the first row not worked out yet.</summary>
        internal long[] Running { get; set; }

        /// <summary>How many of its rows are worked out.</summary>
        internal int Filled { get; set; }
    }

    /// <summary>
    /// The lane totals at the start of each stretch of one window, as far as it was walked.
    /// </summary>
    private sealed record Ledger(long Window, List<long[]> Starts);
}
