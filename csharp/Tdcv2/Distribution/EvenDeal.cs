namespace Tdcv2.Distribution;

/// <summary>
/// The order a window is dealt in: even from its first row, not only at its end.
/// </summary>
/// <remarks>
/// <para>
/// A window of 100 cards shuffled as a whole holds 50/30/20 exactly at row 100 and nowhere before
/// it. Its first twenty rows are twenty cards drawn blind: 10/6/4 came out for one seed in twenty,
/// and the worst seeds were nine rows off. A file of twenty rows IS those first twenty rows.
/// </para>
/// <para>
/// So the cards, which lie sorted by value, are cut into tenths, and every ten rows take one card
/// from each. A value that owns three tenths of the cards then gets three rows of every ten. Each
/// tenth is cut into tenths again, and those once more; the tenths of a tenth are taken from its two
/// halves in turn. Hence every 10 rows hold one card of each tenth (shares in 10% are exact), every
/// 20 rows one of each half of a tenth (shares in 5%), every 100 one of each hundredth (shares in
/// 1%), every 1,000 one of each thousandth.
/// </para>
/// <para>
/// What is left after three cuts, or sooner when there are fewer than ten cards, is walked by one
/// step close to the golden section of its size: however many of those cards are out, they lie
/// evenly over it. In a long window two or three more levels of tenths would do the same at twice
/// the price.
/// </para>
/// <para>
/// Any other share ends inside a tenth, a hundredth and so on, and can miss by the card or two
/// dealt from there. Within ten rows the order is a shuffle, so nothing shows a pattern. What the
/// window holds in full does not change: this is still a bijection of its cards.
/// </para>
/// <para>
/// When the cards do not divide — <c>n = 10·F + T</c> — <c>T</c> of the tenths are one card longer.
/// The first <c>10·F</c> rows take <c>F</c> cards from every tenth, and the last <c>T</c> rows take
/// the odd ones. Which cards are odd would then be fixed by arithmetic, and those cards would never
/// come early, so the whole circle of cards is turned by a keyed step — once, at the first level
/// that does not divide: under a turned circle no card has a fixed place at any level below.
/// </para>
/// <para>
/// All of it is integer arithmetic on 32-bit keys, shared with the other four implementations and
/// pinned in <c>fixtures/cross-language/deck-vectors.json</c>.
/// </para>
/// </remarks>
internal sealed class EvenDeal
{
    // Set apart the draws that one key serves.
    private const uint Tenth = 0x5bd1e995u;
    private const uint Turn = 0x27d4eb2fu;
    private const uint Odd = 0x165667b1u;

    /// <summary>How many times the cards are cut into tenths.</summary>
    private const int Levels = 3;

    /// <summary>
    /// The steps at most ten cards are walked by, by their number. None is written for four and
    /// six: every step that visits them all goes from a card to its neighbour, so they are shuffled.
    /// </summary>
    private static readonly int[] FewSteps = { 0, 1, 1, 1, 0, 3, 0, 4, 5, 5, 7 };

    /// <summary>Cards in the window.</summary>
    private readonly int _n;

    /// <summary>The smaller of the two sizes a thousandth may have; the other is one card more.</summary>
    private readonly int _least;

    /// <summary>The step each of the two sizes is walked by.</summary>
    private readonly int _leastStep;

    private readonly int _longerStep;

    /// <summary>Even deals of a window of <paramref name="n"/> cards, at most 2^30.</summary>
    internal EvenDeal(int n)
    {
        _n = n;
        _least = n / 1000;
        _leastStep = GoldenStep(_least);
        _longerStep = GoldenStep(_least + 1);
    }

    /// <summary>
    /// The first number from the golden section of <paramref name="m"/> up that shares no divisor
    /// with it.
    /// </summary>
    private static int GoldenStep(int m)
    {
        if (m <= 10)
        {
            return 1; // FewSteps has theirs
        }

        int step = (int)(m * 618034L / 1000000L);
        while (Gcd(m, step) != 1)
        {
            step++;
        }

        return step;
    }

    private static int Gcd(int x, int y)
    {
        while (y != 0)
        {
            (x, y) = (y, x % y);
        }

        return x;
    }

    /// <summary>
    /// The key window <paramref name="w"/> is dealt with: a 32-bit avalanche of the deck's key and
    /// the window number, so consecutive windows are shuffled independently.
    /// </summary>
    /// <remarks>
    /// Unsigned arithmetic throughout, and <c>w + 1</c> taken modulo 2^32, because that is what the
    /// reference's <c>Math.imul</c> does; a signed shift here would deal a different order.
    /// </remarks>
    internal static uint WindowKey(uint key, long w)
    {
        unchecked
        {
            uint h = key ^ ((uint)(w + 1) * 0x9e3779b1u);
            h = (h ^ (h >> 16)) * 0x85ebca6bu;
            h = (h ^ (h >> 13)) * 0xc2b2ae35u;
            return h ^ (h >> 16);
        }
    }

    /// <summary>One pass over ten places seen as two halves of five: swap, turn each half, swap.</summary>
    private static int Stir(int x, uint k)
    {
        int half = x < 5 ? 0 : 1;
        int place = x - (5 * half);
        half ^= (int)((k >> place) & 1);
        int step = 1 + (int)((k >> (5 + (2 * half))) & 3);
        int from = (int)((k >> (9 + (9 * half))) & 511);
        place = (from + (step * place)) % 5;
        half ^= (int)((k >> (27 + place)) & 1);
        return (5 * half) + place;
    }

    /// <summary>A shuffle of <c>0 … 9</c>.</summary>
    /// <remarks>
    /// The Feistel walk of <c>Permute</c> is not used here: on a domain this small it favours some
    /// orders, and it costs ten times as much.
    /// </remarks>
    private static int ShuffleTen(int x, uint key) =>
        Stir(((3 * Stir(x, key)) + 1) % 10, unchecked((key ^ (key >> 15)) * 0x2c1b3c6du));

    /// <summary>A shuffle of <c>0 … n−1</c>, for <c>n ≤ 10</c>.</summary>
    private static int ShuffleFew(int i, int n, uint key)
    {
        if (n <= 1)
        {
            return 0;
        }

        int x = i;
        do
        {
            x = ShuffleTen(x, key);
        }
        while (x >= n);
        return x;
    }

    /// <summary>
    /// The order <c>0 … 9</c> in which a tenth gives out its own tenths: every two in a row come
    /// from different halves, and each half is walked in steps of two or three, so that no stretch
    /// of it waits long.
    /// </summary>
    private static int Alternate(int m, uint key)
    {
        int pair = m >> 1;
        int upper = (m & 1) ^ (int)((key >> (25 + pair)) & 1);
        uint from = upper == 1 ? key >> 12 : key;
        int step = 2 + (int)((key >> (upper == 1 ? 30 : 24)) & 1);
        return (5 * upper) + (((int)(from & 4095) + (step * pair)) % 5);
    }

    /// <summary>
    /// Of the tenths that are one card longer, <paramref name="odd"/> out of ten, the
    /// <paramref name="t"/>-th.
    /// </summary>
    private static int LongerTenth(int t, int odd) => ((((t + 1) * 10) + odd - 1) / odd) - 1;

    /// <summary>
    /// The card position <paramref name="o"/> of a window is dealt, under the window's key.
    /// </summary>
    internal int Slot(int o, uint key)
    {
        int place = o;
        int size = _n;
        uint k = key;
        int first = 0; // the first of the cards still in question
        int circle = 0; // the size of the circle that is turned, its first card and by how much
        int start = 0;
        int turn = 0;
        for (int level = 0; level < Levels && size >= 10; level++)
        {
            int each = size / 10;
            int odd = size - (10 * each);
            int round = Math.Min(place / 10, each);
            int at = place - (10 * round);

            // The tenth this place takes its card from.
            int j = round == each ? LongerTenth(ShuffleFew(at, odd, k ^ Odd), odd)
                : level == 0 ? ShuffleTen(at, WindowKey(k, round))
                : Alternate(at, WindowKey(k, round));
            if (odd != 0 && circle == 0)
            {
                circle = size;
                start = first;
                turn = (int)(WindowKey(k ^ Turn, 0) % (uint)size);
            }

            int before = j * odd / 10;
            first += (j * each) + before;
            place = round;
            size = each + ((j + 1) * odd / 10) - before;
            k = WindowKey(k ^ Tenth, j);
        }

        int card = first + Walk(place, size, k);

        // A window holds at most 2^30 cards, so the sum of two of its places fits an int.
        return circle == 0 ? card : start + ((card - start + turn) % circle);
    }

    /// <summary>
    /// The card a place takes of the last few: a keyed start, one step, one of two directions.
    /// </summary>
    private int Walk(int o, int size, uint key)
    {
        long step = size <= 10 ? FewSteps[size] : size == _least ? _leastStep : _longerStep;
        if (step == 0)
        {
            return ShuffleFew(o, size, key);
        }

        int card = (int)(((key % (uint)size) + (o * step)) % size);
        return key >> 31 == 0 ? card : size - 1 - card;
    }

    /// <summary>
    /// The card row <paramref name="idx"/> is dealt from windows of <c>n</c> cards, each under a key
    /// of its own.
    /// </summary>
    internal int SlotAt(long idx, uint key)
    {
        long w = idx / _n;
        return Slot((int)(idx - (w * _n)), WindowKey(key, w));
    }
}
