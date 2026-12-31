using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// What a column DREW, kept beside what its cells print, for the children that name it.
/// </summary>
/// <remarks>
/// <c>parent="City.Moscow"</c> picks the rows where the draw came out Moscow. <c>missing=</c> can
/// then blank the cell, <c>case="upper"</c> print it MOSCOW, <c>anomaly=</c> spike it — and the row
/// is a Moscow row all the same. So a column with one of those that some <c>parent=</c> names is
/// kept twice, the second time under a name no config can write (<see cref="Name"/>).
/// </remarks>
internal static class DrawnValues
{
    /// <summary>The attributes that change a cell after its value is drawn.</summary>
    private static readonly HashSet<string> AfterTheDraw = new(StringComparer.Ordinal)
    {
        "missing", "missing_as", "missing_when", "anomaly", "anomaly_factor", "anomaly_flag",
        "mask", "case",
    };

    /// <summary>Where the value a column DREW is kept when the cell prints something else.</summary>
    internal static string Name(string column) => column + "#drawn";

    /// <summary>Is this the engine's own copy of a column rather than one a config can name?</summary>
    internal static bool IsDrawnName(string column) => column.Contains('#');

    /// <summary>
    /// The column <c>parent=</c> is asked about: what the parent drew, before <c>missing=</c>,
    /// <c>anomaly=</c>, <c>mask=</c> and <c>case=</c> changed the cell, or the cell itself when
    /// nothing did.
    /// </summary>
    internal static bool TryParentColumn<T>(
        IReadOnlyDictionary<string, T> columns, string name, out T? column) =>
        columns.TryGetValue(Name(name), out column) || columns.TryGetValue(name, out column);

    /// <summary>
    /// The generator without what happens after the draw, or null when the column needs no second
    /// copy: no <c>parent=</c> names it, or its cells print exactly what they drew.
    /// </summary>
    internal static Gen? KeptBeside(SequenceSpec spec, IReadOnlyList<SequenceSpec> specs)
    {
        if (spec.Gen is not { } gen
            || !PrintsAnother(gen)
            || !IsNamedParent(spec.Name, specs))
        {
            return null;
        }

        return gen with
        {
            Attrs = gen.Attrs
                .Where(attr => !AfterTheDraw.Contains(attr.Key))
                .ToDictionary(attr => attr.Key, attr => attr.Value, StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// Does some <c>parent=</c> name this column? A member of a pool built inside the rows
    /// (<c>per=</c>, <c>renew=</c>) may name a column of the row too.
    /// </summary>
    private static bool IsNamedParent(string name, IReadOnlyList<SequenceSpec> specs) =>
        specs.Any(s =>
            s.Parent?.Split('.')[0] == name
            || (s.RowPool is not null && IsNamedParent(name, s.RowPool.Body.Sequences)));

    /// <summary>Does this generator print anything but what it drew?</summary>
    /// <remarks>
    /// A repeating column has no one value, and an <c>http</c> answer is what the service sent:
    /// asking twice for it would call the service twice.
    /// </remarks>
    private static bool PrintsAnother(Gen gen)
    {
        if (gen.Type == "http" || !Whitespace.IsBlank(gen.Attr("repeat")))
        {
            return false;
        }

        return Imperfections.ParseMissing(gen.Attrs) is not null
            || Imperfections.ParseAnomaly(gen.Attrs) is not null
            || !string.IsNullOrEmpty(gen.Attr("mask"))
            || !string.IsNullOrEmpty(gen.Attr("case"));
    }

    /// <summary>
    /// Forgets what each member of an env-level <c>&lt;distinct&gt;</c> or <c>&lt;uniq&gt;</c> group
    /// drew, once the column being built stands below the whole group.
    /// </summary>
    /// <remarks>
    /// The group moved or redrew the members' values, so what a member drew is no longer what its
    /// row holds, and the cell itself is what a later column reads.
    /// </remarks>
    internal sealed class Settler
    {
        private readonly Action<string> _forget;
        private List<(IReadOnlyList<string> Members, int Last)> _pending;

        internal Settler(Config config, Action<string> forget)
        {
            _forget = forget;
            var at = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < config.Sequences.Count; i++)
            {
                at[config.Sequences[i].Name] = i;
            }

            _pending = config.EnvDistinctGroups
                .Concat(config.EnvUniqGroups)
                .Select(members => (
                    members,
                    members.Select(name => at.GetValueOrDefault(name, -1)).DefaultIfEmpty(-1).Max()))
                .ToList();
        }

        /// <summary>Settle every group whose last member stands above column <paramref name="index"/>.</summary>
        internal void Reach(int index)
        {
            foreach ((IReadOnlyList<string> members, int last) in _pending)
            {
                if (last >= index)
                {
                    continue;
                }

                foreach (string name in members)
                {
                    _forget(name);
                }
            }

            _pending = _pending.Where(group => group.Last >= index).ToList();
        }
    }
}
