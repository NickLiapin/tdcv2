using Tdcv2.Distribution;
using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Packs;

namespace Tdcv2.Engine;

/// <summary>
/// A <c>&lt;gen type="template"&gt;</c> whose <c>value</c> interpolates a column —
/// <c>value="common.vehicle.model.${{Brand}}"</c>: the row's own Brand says which pack it draws
/// from.
/// </summary>
/// <remarks>
/// <para>
/// One rule on every engine: the rows whose address comes out the same are a column of their own,
/// built as a template with that address written out is built. They are numbered as they stand in
/// the file and drawn on a stream of their own, the way the rows of a <c>&lt;switch&gt;</c> case
/// are. So the shares a pack keeps are exact on every hundred of the rows that read it, and whatever
/// a template takes works here because the same code applies it.
/// </para>
/// <para>
/// The stream is named for the first row of the address, not for its text. The text is data: in
/// another language <c>medical.diagnosisByAncestry.${{Ancestry}}</c> ends in another word, and one
/// seed has to land on the same condition there.
/// </para>
/// <para>Each row used to draw for itself, and a weighted pack came out near its shares, not on them.</para>
/// <para>
/// <c>repeat=</c> belongs to the whole column: <c>lengths=</c> is a share of ITS rows, so the
/// lengths are dealt over them and only the elements are counted address by address.
/// </para>
/// </remarks>
internal static class DynamicTemplate
{
    /// <summary>The addresses one generator comes to, numbered in the order they are met.</summary>
    /// <remarks>A finished run may be read by several threads, so the list is kept under a lock.</remarks>
    internal sealed class Addresses
    {
        private readonly Gen _gen;
        private readonly string? _locale;
        private readonly DataPacks _packs;
        private readonly Func<int, Interpolate.ILookup> _cells;
        private readonly string _template;
        private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);
        private readonly List<string> _known = new();

        /// <param name="gen">The generator as it is written.</param>
        /// <param name="locale">The run's locale.</param>
        /// <param name="packs">The packs the addresses name.</param>
        /// <param name="cells">What the address reads on a row.</param>
        internal Addresses(
            Gen gen, string? locale, DataPacks packs, Func<int, Interpolate.ILookup> cells)
        {
            _gen = gen;
            _locale = locale;
            _packs = packs;
            _cells = cells;
            _template = gen.Attr("value") ?? "";
        }

        internal int Count
        {
            get
            {
                lock (_known)
                {
                    return _known.Count;
                }
            }
        }

        /// <summary>The columns the address reads, each once.</summary>
        internal List<string> Names() =>
            Interpolate.NamesIn(_template, PackBody.DefaultInject).Distinct(StringComparer.Ordinal).ToList();

        /// <summary>The number of the address row <paramref name="row"/> comes to.</summary>
        internal int At(int row) => MadeOf(_cells(row));

        /// <summary>
        /// The number of the address made with <paramref name="value"/> in the place of its column.
        /// </summary>
        internal int With(string value) => MadeOf(new OneValue(value));

        private int MadeOf(Interpolate.ILookup cells)
        {
            // An attribute names a column with ${{…}} whatever marker the printed text uses.
            string address = Interpolate.Apply(_template, PackBody.DefaultInject, cells);
            lock (_known)
            {
                if (!_numbers.TryGetValue(address, out int number))
                {
                    number = _known.Count;
                    _numbers[address] = number;
                    _known.Add(address);
                }

                return number;
            }
        }

        /// <summary>The gen with address <paramref name="number"/> written out.</summary>
        /// <remarks>
        /// An address nothing answers to stops the run: the config never wrote it, so the refusal
        /// names the template it came from.
        /// </remarks>
        internal Gen GenOf(int number)
        {
            string address;
            lock (_known)
            {
                address = _known[number];
            }

            if (!MemoryEngine.IsBuiltinTemplate(address))
            {
                string? own = _gen.Attr("local");
                string? packLocale = string.IsNullOrWhiteSpace(own) ? _locale : own;
                // One that is right with a broken file behind it is told that file's own fault.
                string? fault = _packs.Exists(address, packLocale)
                    ? _packs.Fault(address, packLocale, _locale)
                    : $"sequence: template value \"{_template}\" resolved to unknown address \"{address}\"";
                if (fault is not null)
                {
                    throw new ArgumentException(fault);
                }
            }

            return StreamRefusals.WithAddress(_gen, address);
        }
    }

    /// <summary>One value, whatever column is asked for.</summary>
    private sealed class OneValue : Interpolate.ILookup
    {
        private readonly string _value;

        internal OneValue(string value) => _value = value;

        public bool Has(string name) => true;

        public string Value(string name) => _value;
    }

    /// <summary>The stream the rows of one address are drawn on: the column's own, and the first of them.</summary>
    private static string StreamOf(string column, int firstRow) =>
        column + "#at" + firstRow.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // ── in memory ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The rows of one address: their positions in the column, the rows of the run behind them, and
    /// the build that makes them.
    /// </summary>
    internal sealed record Part(
        IReadOnlyList<int> Positions, IReadOnlyList<int> Rows, Gen Gen, PerRow.Stream? Stream);

    /// <summary>The column in memory: the rows are in hand, so each address gets its own.</summary>
    /// <param name="gen">The generator as it is written.</param>
    /// <param name="count">How many positions the column has.</param>
    /// <param name="addresses">The addresses it comes to.</param>
    /// <param name="rowAt">The row of the run behind a position.</param>
    /// <param name="stream">The column's own stream, or null.</param>
    /// <param name="oneRow">This build is one row of a bigger one.</param>
    internal static List<Part> Parts(
        Gen gen, int count, Addresses addresses, Func<int, int> rowAt, PerRow.Stream? stream,
        bool oneRow)
    {
        var positions = new List<List<int>>();
        for (int i = 0; i < count; i++)
        {
            int part = addresses.At(rowAt(i));
            if (part == positions.Count)
            {
                positions.Add(new List<int>());
            }

            positions[part].Add(i);
        }

        // The lengths of the whole column; none without repeat=, and none for a row drawn alone.
        Repeat.ILengths? lengths =
            stream is not null && !(oneRow && count == 1) && Repeat.Parse(gen.Attrs) is { } repeat
                ? Repeat.DealOf(repeat, stream.Seed, stream.Id)
                : null;
        return positions.Select((own, part) =>
        {
            List<int> rows = own.Select(rowAt).ToList();
            PerRow.Stream? over = stream is null
                ? null
                : stream with
                {
                    Id = StreamOf(stream.Id, rows[0]),
                    Rows = rows,
                    Lengths = lengths is null ? null : new LengthsAt(own, lengths),
                };
            return new Part(own, rows, addresses.GenOf(part), over);
        }).ToList();
    }

    /// <summary>
    /// The lengths of the rows at some positions, their elements numbered from the first of them.
    /// </summary>
    private sealed class LengthsAt : Repeat.ILengths
    {
        private readonly IReadOnlyList<int> _positions;
        private readonly Repeat.ILengths _lengths;
        private readonly long[] _starts;

        internal LengthsAt(IReadOnlyList<int> positions, Repeat.ILengths lengths)
        {
            _positions = positions;
            _lengths = lengths;
            _starts = new long[positions.Count];
            long start = 0;
            for (int k = 0; k < _starts.Length; k++)
            {
                _starts[k] = start;
                start += lengths.KeepAt(positions[k]);
            }
        }

        public (int Keep, long Start) At(long p) => (KeepAt(p), _starts[p]);

        public int KeepAt(long p) => _lengths.KeepAt(_positions[(int)p]);
    }

    // ── streaming ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The column for the streaming engines. An address is built when the first row that reads it
    /// is.
    /// </summary>
    /// <param name="streamId">The column's own stream.</param>
    /// <param name="gen">The generator as it is written.</param>
    /// <param name="domain">The rows the column stands on.</param>
    /// <param name="seed">The run's seed.</param>
    /// <param name="count">The run's rows.</param>
    /// <param name="addresses">The addresses it comes to.</param>
    /// <param name="dealt">The column of this name when it is dealt from a list.</param>
    /// <param name="buildPart">Builds the rows of one address, given the stream they are drawn on.</param>
    internal static StreamEngine.Built Streamed(
        string streamId,
        Gen gen,
        Domain domain,
        string seed,
        int count,
        Addresses addresses,
        Func<string, ParentCapable?> dealt,
        Func<string, Gen, Domain, StreamEngine.Built> buildPart)
    {
        int AddressAt(int row) => domain.Has(row) ? addresses.At(row) : -1;
        Partition rows = Repeat.Parse(gen.Attrs) is { } repeat
            ? ElementsByAddress(
                AddressAt, domain, repeat, Repeat.DealOf(repeat, seed, streamId), count)
            : DealtRows(addresses, domain, dealt)
                ?? Partition.Counted(AddressAt, 1, count, domain.WholeRun);
        var parts = new PartsMet(streamId, addresses, rows, buildPart);
        string? flagName = gen.Attr("anomaly_flag")?.Trim();
        if (string.IsNullOrEmpty(flagName))
        {
            flagName = null;
        }

        return new StreamEngine.Built(
            row => parts.At(row)?.Column(row),
            null,
            flagName,
            flagName is null
                ? null
                : row => parts.At(row) is { } part
                    ? (part.Flag is null ? "false" : part.Flag(row))
                    : null,
            Dates: row => parts.At(row)?.Dates?.Invoke(row));
    }

    /// <summary>The columns of the addresses met so far, each built once.</summary>
    private sealed class PartsMet
    {
        private readonly string _streamId;
        private readonly Addresses _addresses;
        private readonly Partition _rows;
        private readonly Func<string, Gen, Domain, StreamEngine.Built> _buildPart;
        private readonly Dictionary<int, StreamEngine.Built> _built = new();

        /// <summary>
        /// The first row of each address. A run read from its top meets every row once, in order; a
        /// worker that starts further down looks for the first row of an address when it meets one.
        /// </summary>
        private readonly Dictionary<int, int> _firsts = new();

        private int _next;

        internal PartsMet(
            string streamId, Addresses addresses, Partition rows,
            Func<string, Gen, Domain, StreamEngine.Built> buildPart)
        {
            _streamId = streamId;
            _addresses = addresses;
            _rows = rows;
            _buildPart = buildPart;
        }

        /// <summary>The column a row is read from, or null for a row outside the domain.</summary>
        internal StreamEngine.Built? At(int row)
        {
            lock (_built)
            {
                if (row == _next)
                {
                    MeetNext();
                }

                int part = _rows.PartAt(row);
                if (part < 0)
                {
                    return null;
                }

                if (!_built.TryGetValue(part, out StreamEngine.Built? found))
                {
                    found = _buildPart(
                        StreamOf(_streamId, FirstRowOf(part)), _addresses.GenOf(part),
                        _rows.Domain(part));
                    _built[part] = found;
                }

                return found;
            }
        }

        private void MeetNext()
        {
            int part = _rows.PartAt(_next);
            if (part >= 0)
            {
                _firsts.TryAdd(part, _next);
            }

            _next++;
        }

        private int FirstRowOf(int part)
        {
            int first;
            while (!_firsts.TryGetValue(part, out first))
            {
                MeetNext();
            }

            return first;
        }
    }

    /// <summary>
    /// The rows of each address read off the deck of the one column that decides it, or null.
    /// </summary>
    /// <remarks>
    /// The numbers are the ones counting gives; this only spares a run split over threads the count
    /// from its first row.
    /// </remarks>
    private static Partition? DealtRows(
        Addresses addresses, Domain domain, Func<string, ParentCapable?> dealt)
    {
        List<string> names = addresses.Names();
        if (!domain.Full || names.Count != 1 || dealt(names[0]) is not { Plain: true } subject)
        {
            return null;
        }

        foreach (string value in subject.Values)
        {
            addresses.With(value);
        }

        Partition rows = subject.Split(addresses.With, addresses.Count);
        return rows with { Domain = part => rows.Domain(part) with { WholeRun = domain.WholeRun } };
    }

    /// <summary>
    /// The rows of a repeating column by address, with the elements of each address numbered down
    /// the file.
    /// </summary>
    /// <remarks>
    /// A list is read by the place of its elements, never by the row's number, so a row's number
    /// here is the row, and the lengths turn it into that place.
    /// </remarks>
    private static Partition ElementsByAddress(
        Func<int, int> addressAt, Domain domain, Repeat.Spec repeat, Repeat.ILengths lengths,
        int count)
    {
        // One row is asked about several times in a row, which this partition remembers.
        Partition whose = Partition.Counted(addressAt, 1, count, domain.WholeRun);
        var places = new Places(whose, domain, lengths, repeat.Max + 1);
        return new Partition(whose.PartAt, part => new Domain(
            row => whose.PartAt(row) == part,
            row => whose.PartAt(row) == part ? row : -1,
            domain.Size,
            false,
            domain.WholeRun,
            places));
    }

    /// <summary>The lengths of a repeating column by row, and where the elements of a row start.</summary>
    private sealed class Places : Repeat.ILengths
    {
        private readonly Domain _domain;
        private readonly Repeat.ILengths _lengths;
        private readonly Tally _elements;

        internal Places(Partition whose, Domain domain, Repeat.ILengths lengths, int width)
        {
            _domain = domain;
            _lengths = lengths;
            _elements = Tally.Adding(width, row =>
            {
                int part = whose.PartAt((int)row);
                return part < 0 ? -1 : (part * width) + KeepAt(row);
            });
        }

        public (int Keep, long Start) At(long row) => (KeepAt(row), _elements.Before(row));

        public int KeepAt(long row) => _lengths.KeepAt(Math.Max(0, _domain.PopIndexAt((int)row)));
    }
}
