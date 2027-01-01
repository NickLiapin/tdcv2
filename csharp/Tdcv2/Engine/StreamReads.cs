using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// What a streaming column reads of the columns beside it.
/// </summary>
public sealed partial class StreamEngine
{
    /// <summary>The run's columns as they stand, for everything outside a group.</summary>
    private readonly Reads _run;

    /// <summary>
    /// What the column being built reads. A builder takes it once, while the column is constructed,
    /// and every row reads through the one it took.
    /// </summary>
    private Reads _reads;

    /// <summary>
    /// The columns by name, as one column reads them: the run's own, or — for a member of an
    /// env-level <c>&lt;distinct&gt;</c> or <c>&lt;uniq&gt;</c> — its fellow members as they stood
    /// before the group moved or repaired them, and every other column as it is.
    /// </summary>
    /// <remarks>
    /// A settled cell is worked out from all the members, so a member that read a settled one would
    /// wait for itself.
    /// </remarks>
    internal sealed class Reads
    {
        private readonly StreamEngine _engine;
        private readonly Dictionary<string, Fellow>? _before;

        /// <summary>A fellow member before its group settled it: its cells, instants and elements.</summary>
        private sealed record Fellow(
            Column Column, Func<int, long?>? Instants, Func<int, IReadOnlyList<string>>? Items);

        internal Reads(StreamEngine engine, IReadOnlyList<string>? fellows = null)
        {
            _engine = engine;
            if (fellows is null)
            {
                return;
            }

            _before = new Dictionary<string, Fellow>(StringComparer.Ordinal);
            foreach (string name in fellows.SelectMany(name => new[] { name, DrawnValues.Name(name) }))
            {
                if (engine._columns.TryGetValue(name, out Column? column))
                {
                    _before[name] = new Fellow(
                        column, engine.InstantsOf(name), engine._lists.GetValueOrDefault(name));
                }
            }
        }

        internal bool Has(string name) =>
            _before?.ContainsKey(name) == true || _engine._columns.ContainsKey(name);

        internal string? ValueAt(string name, int row) => Find(name)?.Invoke(row);

        /// <summary>A row's elements of a column that can hold a list, or null when it cannot.</summary>
        internal IReadOnlyList<string>? ItemsAt(string name, int row) =>
            _before is not null && _before.TryGetValue(name, out Fellow? kept)
                ? kept.Items?.Invoke(row)
                : _engine.ListAt(name, row);

        /// <summary>A column's instants, row by row, or null when it keeps none.</summary>
        internal Func<int, long?>? InstantsOf(string name) =>
            _before is not null && _before.TryGetValue(name, out Fellow? kept)
                ? kept.Instants
                : _engine.InstantsOf(name);

        /// <summary>
        /// The column <c>parent=</c> is asked about: what the parent drew, or the cell itself when
        /// nothing changed it after the draw — see <see cref="DrawnValues"/>.
        /// </summary>
        internal Func<int, string?> ParentCell(string name)
        {
            string drawn = DrawnValues.Name(name);
            return row => (Find(drawn) ?? Find(name))?.Invoke(row);
        }

        private Column? Find(string name) =>
            _before is not null && _before.TryGetValue(name, out Fellow? kept)
                ? kept.Column
                : _engine._columns.GetValueOrDefault(name);
    }
}
