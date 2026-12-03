using Confluent.Kafka;
using Npgsql;
using TxnWatch.Monitor.Configuration;
using TxnWatch.Monitor.Consumer;
using TxnWatch.Monitor.Processing;

namespace TxnWatch.UnitTests.Monitor;

/// <summary>Consumer configuration and the small helpers around the consume loop.</summary>
public class MonitorConsumerTests
{
    [Fact]
    public void ConsumerConfig_Offsets_StoreAfterProcessingCommitEveryFiveSeconds()
    {
        var config = MonitorWorker.CreateConsumerConfig(MonitorOptionsValidatorTests.Valid(), "txnwatch-monitor-123");

        Assert.False(config.EnableAutoOffsetStore);
        Assert.True(config.EnableAutoCommit);
        Assert.Equal(5_000, config.AutoCommitIntervalMs);
        Assert.Equal(AutoOffsetReset.Earliest, config.AutoOffsetReset);
        Assert.Equal(300_000, config.MaxPollIntervalMs);
        Assert.False(config.AllowAutoCreateTopics);
        Assert.Equal("aml-monitor", config.GroupId);
        Assert.Equal("txnwatch-monitor-123", config.ClientId);
        Assert.Equal("127.0.0.1:9092", config.BootstrapServers);
    }

    [Fact]
    public void ConsumerConfig_ConsumerProtocol_SetsNoClientSideGroupSettings()
    {
        var config = MonitorWorker.CreateConsumerConfig(MonitorOptionsValidatorTests.Valid(), "c");

        Assert.Equal(GroupProtocol.Consumer, config.GroupProtocol);
        Assert.Null(config.PartitionAssignmentStrategy); // librdkafka rejects these with group.protocol=consumer
        Assert.Null(config.SessionTimeoutMs);
        Assert.Null(config.GroupInstanceId);
    }

    [Fact]
    public void ConsumerConfig_Classic_UsesCooperativeStickyAndTheSessionTimeout()
    {
        var options = MonitorOptionsValidatorTests.Valid();
        options.GroupProtocol = MonitorGroupProtocol.Classic;
        options.SessionTimeout = TimeSpan.FromSeconds(10);

        var config = MonitorWorker.CreateConsumerConfig(options, "c");

        Assert.Equal(GroupProtocol.Classic, config.GroupProtocol);
        Assert.Equal(PartitionAssignmentStrategy.CooperativeSticky, config.PartitionAssignmentStrategy);
        Assert.Equal(10_000, config.SessionTimeoutMs);
    }

    [Fact]
    public void ConsumerConfig_StaticMembership_SetsGroupInstanceId()
    {
        var options = MonitorOptionsValidatorTests.Valid();
        options.GroupInstanceId = "monitor-a";

        Assert.Equal("monitor-a", MonitorWorker.CreateConsumerConfig(options, "c").GroupInstanceId);
    }

    [Fact]
    public void Format_Partitions_SortedDistinctNumbers()
    {
        var partitions = new[] { new TopicPartition("transactions", 2), new TopicPartition("transactions", 0), new TopicPartition("transactions", 2) };

        Assert.Equal("0,2", MonitorWorker.Format(partitions));
        Assert.Equal(string.Empty, MonitorWorker.Format([]));
    }

    [Fact]
    public void FormatOffsets_ByPartition()
    {
        var offsets = new[] { new TopicPartitionOffset("transactions", 1, 120), new TopicPartitionOffset("transactions", 0, 7) };

        Assert.Equal("p0@7, p1@120", MonitorWorker.FormatOffsets(offsets));
    }

    [Fact]
    public void MessageLogScope_FullContext_RendersOneSuffix()
    {
        var id = Guid.Parse("0193a5b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b");

        var scope = MessageLogScope.Create(2, 41, "ACC-000042", id, "4bf92f3577b34da6a3ce929d0e0e4736");

        var context = Assert.Single(scope, p => p.Key == "MessageContext").Value;
        Assert.Equal(" [p2@41 ACC-000042 tx 0193a5b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b trace 4bf92f3577b34da6a3ce929d0e0e4736]", context);
        Assert.Equal(2, Assert.Single(scope, p => p.Key == "Partition").Value);
        Assert.Equal(41L, Assert.Single(scope, p => p.Key == "Offset").Value);
        Assert.Equal(id, Assert.Single(scope, p => p.Key == "TransactionId").Value);
    }

    [Fact]
    public void MessageLogScope_UnparseableMessage_RendersWhatIsKnown()
    {
        var scope = MessageLogScope.Create(0, 5, null, null, null);

        Assert.Equal(" [p0@5]", Assert.Single(scope, p => p.Key == "MessageContext").Value);
    }

    [Fact]
    public void MonitorStats_CountsAndPausedFlag()
    {
        var stats = new MonitorStats();

        stats.RecordProcessed(alerts: 2);
        stats.RecordProcessed(alerts: 0);
        stats.RecordRedelivered();
        stats.RecordDeadLettered();
        stats.SetPaused(true);

        Assert.Equal(new MonitorStatsSnapshot(Processed: 2, Redelivered: 1, AlertsRaised: 2, DeadLettered: 1, Paused: true), stats.Snapshot());
    }

    [Theory]
    [InlineData("Processed", true)]
    [InlineData("AlreadyProcessed", true)]
    [InlineData("DeadLettered", true)]
    [InlineData("RetryMessage", false)]
    [InlineData("Outage", false)]
    public void HandleResult_OnlySettledOutcomesRecordTheOffset(string status, bool settled) =>
        Assert.Equal(settled, new HandleResult(Enum.Parse<HandleStatus>(status)).IsSettled);

    [Fact]
    public void ExceptionText_MostSpecific_PrefersThePostgresError()
    {
        var pg = new PostgresException("numeric field overflow", "ERROR", "ERROR", "22003");
        var wrapped = new InvalidOperationException("outer", new Microsoft.EntityFrameworkCore.DbUpdateException("update failed", pg));

        Assert.Same(pg, ExceptionText.MostSpecific(wrapped));
        Assert.Contains("22003", ExceptionText.Describe(wrapped), StringComparison.Ordinal);
    }

    [Fact]
    public void ExceptionText_NoPostgresError_IsTheInnermost()
    {
        var inner = new FormatException("inner");

        Assert.Same(inner, ExceptionText.MostSpecific(new InvalidOperationException("outer", inner)));
        Assert.Equal("InvalidOperationException: same", ExceptionText.Describe(new InvalidOperationException("same")));
    }

    [Fact]
    public void ExceptionText_Describe_IsOneLine_EvenWhenPostgresAddsADetail()
    {
        // Npgsql appends the DETAIL after a blank line inside the message; a log event must stay on one line.
        var pg = new PostgresException("numeric field overflow", "ERROR", "ERROR", "22003",
            detail: "A field with precision 18, scale 2 must round to an absolute value less than 10^16.");
        var wrapped = new Microsoft.EntityFrameworkCore.DbUpdateException("update failed", pg);

        var text = ExceptionText.Describe(wrapped);

        Assert.DoesNotContain('\n', text);
        Assert.DoesNotContain('\r', text);
        Assert.Contains("22003: numeric field overflow", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("one line", "one line")]
    [InlineData("22003: numeric field overflow\n\nDETAIL: redacted", "22003: numeric field overflow DETAIL: redacted")]
    [InlineData("  first  \r\n   second  \n", "first second")]
    public void ExceptionText_OneLine_JoinsLinesWithOneSpace(string text, string expected) =>
        Assert.Equal(expected, ExceptionText.OneLine(text));
}
