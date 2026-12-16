namespace Tdcv2.Tests;

/// <summary>
/// Two <c>anomaly_flag</c> answers the shared cases do not reach, pinned on all three engines.
/// </summary>
/// <remarks>
/// The expected rows are the reference's own output for the same config and seed, on every
/// engine. A rendering fixture could hold them too; they live here because each is the edge of a
/// rule a shared case already pins — the flag says what HAPPENED, and a listed repeat's flag is a
/// list parallel to its values — reached by a road no shared case takes.
/// </remarks>
public class LaidOutColumnsTest
{
    private static string[] Rows(string config, int engine)
    {
        var tdc = new Tdc(new Tdc.Options { ConfigString = config, Engine = engine });
        return tdc.ToString().TrimEnd('\n').Split('\n');
    }

    /// <summary>
    /// A drawn word that <c>anomaly=</c> selects is left alone, so its flag is <c>false</c>.
    /// </summary>
    /// <remarks>
    /// Built a row at a time, the column took its flag from the selection rather than from the
    /// spike, and half the rows of a column that cannot hold a number came out labelled outliers.
    /// </remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ASelectedWordIsNotFlagged(int engine)
    {
        const string config =
            "<tdc><env count=\"12\" seed=\"word-flag\" local=\"en\"><sequence name=\"R\">"
            + "<gen type=\"regex\" value=\"[a-c]{2}\" anomaly=\"0.5\" anomaly_factor=\"10\""
            + " anomaly_flag=\"F\"/></sequence></env>"
            + "<block><line><data>${{R}}|${{F}}</data></line></block></tdc>";
        Assert.Equal(
            new[]
            {
                "bb|false", "cc|false", "aa|false", "ac|false", "ca|false", "ab|false",
                "cc|false", "ba|false", "cb|false", "bb|false", "ca|false", "ba|false",
            },
            Rows(config, engine));
    }

    /// <summary>
    /// A repeating listed column under <c>distinct="true"</c> labels each element it CHOSE.
    /// </summary>
    /// <remarks>
    /// Under <c>distinct</c> a row picks from the pool rather than reading its dealt slots, so the
    /// flag has to be decided on the picked values. The in-memory engine printed one
    /// <c>false</c> a row, and the streaming ones decided on the dealt slots and ignored
    /// <c>missing=</c>: a blanked element came out <c>true</c>.
    /// </remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ADistinctListedRepeatLabelsTheElementsItChose(int engine)
    {
        const string config =
            "<tdc><env count=\"10\" seed=\"distinct-flag\" local=\"en\"><sequence name=\"T\">"
            + "<gen type=\"text\" value=\"10,20,30,40\" repeat=\"2..3\" distinct=\"true\""
            + " anomaly=\"0.4\" anomaly_factor=\"10\" anomaly_flag=\"TF\" missing=\"0.2\"/>"
            + "</sequence></env><block><line><data>${{T}}|${{TF}}</data></line></block></tdc>";
        Assert.Equal(
            new[]
            {
                "100,20|true,false",
                "30,40,|false,false,false",
                "20,300,40|false,true,false",
                "400,300,20|true,true,false",
                "20,40,30|false,false,false",
                "20,,10|false,false,false",
                "40,300|false,true",
                "40,10,30|false,false,false",
                "10,200|false,true",
                "200,|true,false",
            },
            Rows(config, engine));
    }
}
