using Tdcv2.Generators;

namespace Tdcv2.Validation;

/// <summary>
/// The ways a <c>row=</c> link stops linking anything: a mixed <c>order=</c>, members reading
/// different files, and members reading one file two ways.
/// </summary>
/// <remarks>
/// <c>row="k"</c> exists to keep a record together: every generator carrying the key reads the SAME
/// line of the CSV, so <c>first_name</c> and <c>last_name</c> belong to one person. The members are
/// free to stand in different sequences and in the cases of a <c>&lt;mix&gt;</c> or a
/// <c>&lt;switch&gt;</c>, so all of this is asked once the whole <c>&lt;env&gt;</c> has been walked.
/// The order used to be asked of one sequence at a time, and the same link written over two of them
/// passed.
/// </remarks>
internal static class RowLinks
{
    /// <summary>A <c>&lt;gen&gt;</c> carrying a <c>row=</c>, and the table its rows are.</summary>
    /// <param name="Table">
    /// A <c>&lt;pool&gt;</c> by name, or null for the run's own rows. A pool numbers its members
    /// apart from the run's rows, so one key in both is two links.
    /// </param>
    /// <param name="Gen">The generator, for where to point.</param>
    /// <param name="Attrs">Its attributes.</param>
    internal sealed record Member(
        string? Table,
        TDCParser.SelfClosingElementContext Gen,
        IReadOnlyDictionary<string, string> Attrs)
    {
        internal string Key => Text("row");

        internal string Text(string name) => (Attrs.GetValueOrDefault(name) ?? string.Empty).Trimmed();
    }

    /// <summary>One complaint, and the attribute of <paramref name="Gen"/> it is about.</summary>
    internal sealed record Problem(
        string Code, string Message, string Hint, TDCParser.SelfClosingElementContext Gen, string Attr);

    internal static IEnumerable<Problem> Check(IEnumerable<Member> members)
    {
        // A link is a key with more than one member, in the order the keys are met.
        List<List<Member>> links = members
            .GroupBy(m => (m.Table, m.Key))
            .Select(g => g.ToList())
            .Where(g => g.Count > 1)
            .ToList();
        return links.SelectMany(Order).Concat(links.SelectMany(Source));
    }

    /// <summary><c>order="sequential"</c> on SOME members of a link.</summary>
    /// <remarks>
    /// It picks a line too — by the row's position. Two rules choosing the same line, and only one
    /// can win: measured on the files guide's own users.csv, John was paired with Johnson when John
    /// is Smith. Narrow on purpose: when EVERY member is sequential they agree and the records hold.
    /// </remarks>
    private static IEnumerable<Problem> Order(List<Member> group)
    {
        List<Member> walking = group.Where(m => m.Text("order") == "sequential").ToList();
        if (walking.Count == 0 || walking.Count == group.Count)
        {
            yield break;
        }

        yield return new Problem(
            "TDC282",
            $"order=\"sequential\" on part of the row=\"{group[0].Key}\" link: {walking.Count} of "
                + $"{group.Count} members walk the file in order and {group.Count - walking.Count} "
                + "pick a line per record, so they stop reading the same line",
            "row= exists to keep the fields of one record together. Either give every member of the "
                + "link order=\"sequential\", so they walk in step, or drop it from this one.",
            walking[0].Gen, "order");
    }

    /// <summary>Members of one link that read DIFFERENT files, or one file two ways.</summary>
    /// <remarks>
    /// One line of one file is what a link is, so two files under one key is not a request the
    /// engine can grant — and the two engines did not agree on how to fail it. The in-memory engine
    /// threw <c>row link "k" cannot mix different file sources</c>: no code, no line, no file. The
    /// streaming engine granted it, pairing the two files by proportion, which for a 3-row file and
    /// a 2-row file gave ann/10, ann/10, ann/10, cal/20 — a join nobody asked for, printed as data.
    /// Two members legitimately read different columns of one file; that is what makes it a record.
    /// </remarks>
    private static IEnumerable<Problem> Source(List<Member> group)
    {
        Member first = group[0];
        foreach (Member member in group.Skip(1))
        {
            if (member.Text("src") == first.Text("src"))
            {
                foreach (Problem problem in Reading(first, member))
                {
                    yield return problem;
                }

                continue;
            }

            if (member.Attrs.ContainsKey("src"))
            {
                yield return new Problem(
                    "TDC298",
                    $"row=\"{member.Key}\" links two different files: this one reads "
                        + $"\"{member.Text("src")}\" and another member reads \"{first.Text("src")}\"",
                    "A link is one LINE of one file, so there is no line that belongs to both. Point "
                        + "every member of the link at the same src=, or give this one its own row= "
                        + "key.",
                    member.Gen, "src");
            }
        }
    }

    /// <summary>Members of one link that read ONE file two ways.</summary>
    /// <remarks>
    /// <c>column="first_name"</c> always skips the heading line, and <c>column="2"</c> counts it as
    /// data unless <c>header="true"</c> says otherwise — so line 3 of one is line 4 of the other, and
    /// James was printed beside Smith of the next record. Two delimiters cut the same line into
    /// different cells. What is compared is what the run will do, not the attributes: a named column
    /// agrees with a numbered one that has <c>header="true"</c>, and <c>delimiter="comma"</c> with
    /// no delimiter at all.
    /// </remarks>
    private static IEnumerable<Problem> Reading(Member first, Member member)
    {
        if (FileGen.CsvReading(first.Attrs) is not { } one
            || FileGen.CsvReading(member.Attrs) is not { } other)
        {
            yield break;
        }

        string Attr(string name) => member.Attrs.ContainsKey(name) ? name : "row";
        string intro = $"row=\"{member.Key}\" reads one file two ways: ";
        if (one.SkipHeader != other.SkipHeader)
        {
            (string here, string there) = other.SkipHeader ? ("skips", "reads") : ("reads", "skips");
            yield return new Problem(
                "TDC298",
                $"{intro}this member {here} the first line and another member {there} it",
                "A link is one LINE of one file, and these two count the lines differently, so a "
                    + "record would be made of two. A column named by its heading always skips the "
                    + "first line; give every numbered one in the link header=\"true\", or number "
                    + "them all.",
                member.Gen, Attr("header"));
        }

        if (one.Delimiter != other.Delimiter)
        {
            yield return new Problem(
                "TDC298",
                $"{intro}this member splits a line at \"{Shown(other.Delimiter)}\" and another "
                    + $"member at \"{Shown(one.Delimiter)}\"",
                "A link is one LINE of one file, cut into cells one way. Give every member of the "
                    + "link the same delimiter=.",
                member.Gen, Attr("delimiter"));
        }
    }

    /// <summary>A tab is printed the way <c>delimiter=</c> writes it.</summary>
    private static string Shown(char delimiter) => delimiter == '\t' ? "\\t" : delimiter.ToString();
}
