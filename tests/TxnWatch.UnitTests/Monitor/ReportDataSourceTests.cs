using Confluent.Kafka;
using TxnWatch.Monitor.Report;

namespace TxnWatch.UnitTests.Monitor;

/// <summary>How the report turns the admin API's committed offsets into partition positions.</summary>
public class ReportDataSourceTests
{
    [Fact]
    public void Position_NeverCommitted_IsNone_AndLagStartsAtTheLowWatermark()
    {
        // Retention has deleted offsets 0-4; the group has never committed on this partition.
        var position = ReportDataSource.Position(1, new WatermarkOffsets(5, 9), new Dictionary<int, long>());

        Assert.Null(position.Committed);
        Assert.Equal(4, position.Lag);
    }

    [Fact]
    public void Position_Committed_IsTheCommittedOffset()
    {
        var committed = new Dictionary<int, long> { [0] = 3, [1] = 7 };

        var position = ReportDataSource.Position(1, new WatermarkOffsets(5, 9), committed);

        Assert.Equal(7, position.Committed);
        Assert.Equal(2, position.Lag);
    }

    [Fact]
    public void Position_CommittedAtZero_IsZero_NotNone()
    {
        var position = ReportDataSource.Position(0, new WatermarkOffsets(0, 4), new Dictionary<int, long> { [0] = 0 });

        Assert.Equal(0, position.Committed);
        Assert.Equal(4, position.Lag);
    }
}
